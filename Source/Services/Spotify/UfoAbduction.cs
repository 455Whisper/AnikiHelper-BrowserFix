using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AnikiHelper.Services.Spotify
{
    /// <summary>
    /// The occasional UFO-abducts-a-cow animation that plays on top of the visualizer's
    /// now-playing card. Frames come from ufo_abduction.zip in the Spotify data folder (kept out of
    /// the repo): PNG frames + manifest.json with each frame's offset and duration, plus a UFO
    /// sprite that swoops in from off-screen before the abduction frames take over.
    /// </summary>
    internal sealed class UfoAbduction
    {
        private sealed class Frame
        {
            public BitmapSource Image;
            public double X;
            public double Y;
        }

        private sealed class Data
        {
            public double Width;
            public double Height;
            public double CowFeetX;
            public double CowFeetY;
            public List<Frame> Frames = new List<Frame>();
            public List<KeyValuePair<int, double>> Sequence = new List<KeyValuePair<int, double>>();
            public int FlyAt = -1;
            public int FlyBackground;
            public double FlyMs;
            public BitmapSource Ufo;
            public double UfoX, UfoY, FromX, FromY, FromAngle;
            public double EndVX, EndVY; // the UFO's speed (px per ms) in the frame it hands over to
            public double TotalMs;
        }

        private static Data cached;
        private static string cachedPath;
        private static Task<Data> loading;

        private readonly Canvas layer;
        private readonly Image frameImage = new Image { IsHitTestVisible = false };
        private readonly Image ufoImage = new Image { IsHitTestVisible = false };
        private readonly TranslateTransform ufoMove = new TranslateTransform();
        private readonly RotateTransform ufoTilt = new RotateTransform();
        private Data data;
        private Stopwatch clock;
        private int shownFrame = -2;

        public event Action Finished;

        public bool IsPlaying => clock != null;

        public double DurationMs => data?.TotalMs ?? 0;

        public double RemainingMs => clock == null || data == null ? 0 : Math.Max(0, data.TotalMs - clock.Elapsed.TotalMilliseconds);

        /// <param name="layer">Canvas the animation is drawn in (scaled/positioned by the caller).</param>
        public UfoAbduction(Canvas layer)
        {
            this.layer = layer;
            RenderOptions.SetBitmapScalingMode(frameImage, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(ufoImage, BitmapScalingMode.HighQuality);
            var group = new TransformGroup();
            group.Children.Add(ufoTilt);
            group.Children.Add(ufoMove);
            ufoImage.RenderTransform = group;
        }

        /// <summary>Where the cow's feet are in the animation (to stand it on the card).</summary>
        public static Point? CowFeet => cached == null ? (Point?)null : new Point(cached.CowFeetX, cached.CowFeetY);

        /// <summary>Loads (once, in the background) and returns the animation, or null.</summary>
        public static Task<bool> PrepareAsync(string zipPath)
        {
            if (cached != null && string.Equals(cachedPath, zipPath, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(true);
            }

            if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
            {
                return Task.FromResult(false);
            }

            if (loading == null || !string.Equals(cachedPath, zipPath, StringComparison.OrdinalIgnoreCase))
            {
                cachedPath = zipPath;
                loading = Task.Run(() => Load(zipPath));
            }

            return loading.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                {
                    cached = t.Result;
                    return true;
                }

                loading = null; // try again next time (file fixed / replaced)
                return false;
            });
        }

        private static Data Load(string zipPath)
        {
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var manifest = JObject.Parse(ReadText(archive, "manifest.json"));
                var data = new Data
                {
                    Width = (double)manifest["width"],
                    Height = (double)manifest["height"],
                    CowFeetX = (double)manifest["cowFeetX"],
                    CowFeetY = (double)manifest["cowFeetY"]
                };

                foreach (var f in (JArray)manifest["frames"])
                {
                    data.Frames.Add(new Frame
                    {
                        Image = ReadImage(archive, (string)f["file"]),
                        X = (double)f["x"],
                        Y = (double)f["y"]
                    });
                }

                foreach (JArray step in (JArray)manifest["sequence"])
                {
                    data.Sequence.Add(new KeyValuePair<int, double>((int)step[0], Math.Max(20, (double)step[1])));
                }

                var fly = manifest["flyIn"] as JObject;
                if (fly != null)
                {
                    data.FlyAt = (int)fly["atSequence"];
                    data.FlyBackground = (int)fly["backgroundFrame"];
                    data.FlyMs = (double)fly["durationMs"];
                    data.Ufo = ReadImage(archive, (string)fly["sprite"]);
                    data.UfoX = (double)fly["x"];
                    data.UfoY = (double)fly["y"];
                    data.FromX = (double)fly["fromX"];
                    data.FromY = (double)fly["fromY"];
                    data.FromAngle = fly["fromAngle"] != null ? (double)fly["fromAngle"] : 0;
                    data.EndVX = fly["endVX"] != null ? (double)fly["endVX"] : 0;
                    data.EndVY = fly["endVY"] != null ? (double)fly["endVY"] : 0;
                }

                data.TotalMs = data.Sequence.Sum(s => s.Value) + (data.FlyAt >= 0 ? data.FlyMs : 0);
                return data;
            }
        }

        private static string ReadText(ZipArchive archive, string name)
        {
            using (var reader = new StreamReader(archive.GetEntry(name).Open()))
            {
                return reader.ReadToEnd();
            }
        }

        private static BitmapSource ReadImage(ZipArchive archive, string name)
        {
            using (var entry = archive.GetEntry(name).Open())
            using (var memory = new MemoryStream())
            {
                entry.CopyTo(memory);
                memory.Position = 0;
                // 8-bit frames stay 8-bit in memory (about a quarter of full colour).
                var decoder = new PngBitmapDecoder(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                frame.Freeze();
                return frame;
            }
        }

        private double flyFromX;
        private double flyFromY;

        /// <summary>
        /// Starts playing (the data must be prepared). Returns false if it can't.
        /// <paramref name="originX"/>/<paramref name="originY"/>: where the layer's top-left sits on
        /// screen, and <paramref name="unitsToScreen"/> how big one animation pixel is there, so
        /// the UFO's swoop can start fully off-screen whatever size it's drawn at.
        /// </summary>
        public bool Play(double originX, double originY, double unitsToScreen)
        {
            data = cached;
            if (data == null || data.Sequence.Count == 0)
            {
                return false;
            }

            flyFromX = data.FromX;
            flyFromY = data.FromY;
            if (data.Ufo != null && unitsToScreen > 0 && data.FromX < 0 && data.FromY < 0)
            {
                // Distance (in animation pixels) to get the whole UFO past the left / top edge.
                var needX = originX / unitsToScreen + data.UfoX + data.Ufo.PixelWidth + 40;
                var needY = originY / unitsToScreen + data.UfoY + data.Ufo.PixelHeight + 40;
                var stretch = Math.Max(1, Math.Max(needX / -data.FromX, needY / -data.FromY));
                flyFromX = data.FromX * stretch;
                flyFromY = data.FromY * stretch;
            }

            layer.Children.Clear();
            layer.Width = data.Width;
            layer.Height = data.Height;
            layer.Children.Add(frameImage);
            ufoImage.Source = data.Ufo;
            ufoImage.Visibility = Visibility.Collapsed;
            if (data.Ufo != null)
            {
                ufoImage.Width = data.Ufo.PixelWidth;
                ufoImage.Height = data.Ufo.PixelHeight;
                ufoTilt.CenterX = data.Ufo.PixelWidth / 2.0;
                ufoTilt.CenterY = data.Ufo.PixelHeight / 2.0;
                Canvas.SetLeft(ufoImage, data.UfoX);
                Canvas.SetTop(ufoImage, data.UfoY);
                layer.Children.Add(ufoImage);
            }

            layer.Visibility = Visibility.Visible;
            shownFrame = -2;
            clock = Stopwatch.StartNew();
            Render();
            return true;
        }

        public void Stop()
        {
            if (clock == null)
            {
                return;
            }

            clock = null;
            layer.Visibility = Visibility.Collapsed;
            frameImage.Source = null;
            ufoImage.Source = null;
            layer.Children.Clear();
        }

        /// <summary>Call every rendered frame while playing.</summary>
        public void Render()
        {
            if (clock == null || data == null)
            {
                return;
            }

            var t = clock.Elapsed.TotalMilliseconds;
            if (t >= data.TotalMs)
            {
                Stop();
                try { Finished?.Invoke(); } catch { }
                return;
            }

            var elapsed = 0.0;
            for (var i = 0; i < data.Sequence.Count; i++)
            {
                if (i == data.FlyAt)
                {
                    if (t < elapsed + data.FlyMs)
                    {
                        ShowFrame(data.FlyBackground);
                        ShowUfo((t - elapsed) / data.FlyMs);
                        return;
                    }

                    elapsed += data.FlyMs;
                }

                var step = data.Sequence[i];
                if (t < elapsed + step.Value)
                {
                    ufoImage.Visibility = Visibility.Collapsed;
                    ShowFrame(step.Key);
                    return;
                }

                elapsed += step.Value;
            }
        }

        private void ShowFrame(int index)
        {
            if (index == shownFrame || index < 0 || index >= data.Frames.Count)
            {
                return;
            }

            shownFrame = index;
            var frame = data.Frames[index];
            frameImage.Source = frame.Image;
            frameImage.Width = frame.Image.PixelWidth;
            frameImage.Height = frame.Image.PixelHeight;
            Canvas.SetLeft(frameImage, frame.X);
            Canvas.SetTop(frameImage, frame.Y);
        }

        private void ShowUfo(double progress)
        {
            // Swoops in from off-screen top-left along a curve that arrives at the same speed and
            // direction the GIF's own UFO is moving in the frame it hands over to, so the swoop
            // flows straight into the rest of the animation instead of stopping and restarting.
            var s = Math.Max(0, Math.Min(1, progress));
            var d = data.FlyMs;
            var s2 = s * s;
            var s3 = s2 * s;
            var h00 = 2 * s3 - 3 * s2 + 1; // start position
            var h10 = s3 - 2 * s2 + s;     // start velocity
            var h11 = s3 - s2;             // end velocity
            // Start fast enough to cover the distance, ending at the GIF's speed.
            var startVX = -2 * flyFromX / d - data.EndVX;
            var startVY = -2 * flyFromY / d - data.EndVY;
            ufoImage.Visibility = Visibility.Visible;
            ufoMove.X = h00 * flyFromX + h10 * d * startVX + h11 * d * data.EndVX;
            ufoMove.Y = h00 * flyFromY + h10 * d * startVY + h11 * d * data.EndVY;
            var ease = 1 - Math.Pow(1 - s, 3);
            ufoTilt.Angle = data.FromAngle * (1 - ease);
        }
    }
}
