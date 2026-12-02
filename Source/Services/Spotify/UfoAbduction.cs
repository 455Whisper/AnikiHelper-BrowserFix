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
    /// the repo): PNG frames + manifest.json with each frame's offset and duration.
    ///
    /// The GIF's own entry happens at the GIF's edge (mid-screen here), so that part is replaced:
    /// the UFO sprite flies in a straight line from past the screen edge at the GIF's entry speed
    /// and angle, then follows the GIF's own entry path and banking (measured from its frames)
    /// into the frame where the GIF takes over again, at the same speed.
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
            public readonly List<Frame> Frames = new List<Frame>();
            public readonly List<KeyValuePair<int, double>> Sequence = new List<KeyValuePair<int, double>>();
            public double SequenceMs;

            public int FlyAt = -1;
            public BitmapSource Ufo;
            public double UfoX, UfoY;
            public double[] PathT, PathX, PathY, PathA; // ms, offset from hand-over spot, tilt (deg, clockwise)
            public double PathMs;
            public double EntryVX, EntryVY;             // px per ms where the path starts
            public readonly List<KeyValuePair<int, double>> Idle = new List<KeyValuePair<int, double>>();
            public readonly List<KeyValuePair<double, int>> CowFrames = new List<KeyValuePair<double, int>>();
            public int IdleFallback;
            // Frame index -> same frame with a green beam instead of blue.
            public readonly Dictionary<int, int> GreenBeam = new Dictionary<int, int>();
        }

        private static Data cached;
        private static string cachedPath;
        private static Task<bool> loading;
        private static readonly Random Coin = new Random();
        private bool greenBeam;

        private readonly Canvas layer;
        private readonly Image frameImage = new Image { IsHitTestVisible = false };
        private readonly Image ufoImage = new Image { IsHitTestVisible = false };
        private readonly TranslateTransform ufoMove = new TranslateTransform();
        private readonly RotateTransform ufoTilt = new RotateTransform();
        private Data data;
        private Stopwatch clock;
        private int shownFrame = -2;
        private double leadInMs;
        private double flyMs;
        private double totalMs;

        public event Action Finished;

        public bool IsPlaying => clock != null;

        public double DurationMs => totalMs;

        public double RemainingMs => clock == null ? 0 : Math.Max(0, totalMs - clock.Elapsed.TotalMilliseconds);

        /// <summary>True once the animation file is loaded, so it can start instantly.</summary>
        public static bool IsReady => cached != null;

        /// <summary>Where the cow's feet are in the animation (to stand it on the card).</summary>
        public static Point? CowFeet => cached == null ? (Point?)null : new Point(cached.CowFeetX, cached.CowFeetY);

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

        /// <summary>Loads the animation in the background (once). True when it's ready.</summary>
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
                loading = Task.Run(() =>
                {
                    try
                    {
                        cached = Load(zipPath);
                        return true;
                    }
                    catch
                    {
                        loading = null; // try again later (file fixed / replaced)
                        return false;
                    }
                });
            }

            return loading;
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

                data.SequenceMs = data.Sequence.Sum(s => s.Value);

                var green = manifest["greenBeamFrames"] as JObject;
                if (green != null)
                {
                    foreach (var pair in green)
                    {
                        int from;
                        if (int.TryParse(pair.Key, out from))
                        {
                            data.GreenBeam[from] = (int)pair.Value;
                        }
                    }
                }

                var fly = manifest["flyIn"] as JObject;
                var path = fly?["path"] as JArray;
                if (fly != null && path != null && path.Count > 1)
                {
                    data.FlyAt = (int)fly["atSequence"];
                    data.IdleFallback = (int)fly["backgroundFrame"];
                    data.Ufo = ReadImage(archive, (string)fly["sprite"]);
                    data.UfoX = (double)fly["x"];
                    data.UfoY = (double)fly["y"];
                    data.PathT = path.Select(v => (double)v[0]).ToArray();
                    data.PathX = path.Select(v => (double)v[1]).ToArray();
                    data.PathY = path.Select(v => (double)v[2]).ToArray();
                    data.PathA = path.Select(v => (double)v[3]).ToArray();
                    data.PathMs = data.PathT[data.PathT.Length - 1];
                    data.EntryVX = (double)fly["entryVX"];
                    data.EntryVY = (double)fly["entryVY"];

                    var idle = fly["idle"] as JArray;
                    if (idle != null)
                    {
                        foreach (JArray step in idle)
                        {
                            data.Idle.Add(new KeyValuePair<int, double>((int)step[0], Math.Max(20, (double)step[1])));
                        }
                    }

                    var cows = fly["cowFrames"] as JArray;
                    if (cows != null)
                    {
                        foreach (JArray step in cows)
                        {
                            data.CowFrames.Add(new KeyValuePair<double, int>((double)step[0], (int)step[1]));
                        }
                    }
                }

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

        /// <summary>
        /// Starts playing (the data must be loaded). <paramref name="originX"/>/<paramref name="originY"/>:
        /// where the layer's top-left is on screen; <paramref name="unitsToScreen"/>: size of one
        /// animation pixel there. Used to start the UFO just past the screen edge.
        /// </summary>
        public bool Play(double originX, double originY, double unitsToScreen)
        {
            data = cached;
            if (data == null || data.Sequence.Count == 0)
            {
                return false;
            }

            // Straight lead-in at the GIF's entry speed/angle, long enough to start off-screen
            // (past either the left or the top edge).
            leadInMs = 0;
            var hasPath = data.FlyAt >= 0 && data.PathX != null && data.Ufo != null;
            if (hasPath && unitsToScreen > 0 && data.EntryVX > 0 && data.EntryVY > 0)
            {
                var needX = originX / unitsToScreen + data.UfoX + data.Ufo.PixelWidth + data.PathX[0] + 30;
                var needY = originY / unitsToScreen + data.UfoY + data.Ufo.PixelHeight + data.PathY[0] + 30;
                leadInMs = Math.Max(0, Math.Min(needX / data.EntryVX, needY / data.EntryVY));
                leadInMs = Math.Min(leadInMs, 4000);
            }

            flyMs = hasPath ? leadInMs + data.PathMs : 0;

            // Equal chance of a blue or a green beam.
            lock (Coin)
            {
                greenBeam = data.GreenBeam.Count > 0 && Coin.Next(2) == 1;
            }

            totalMs = data.SequenceMs + flyMs;

            layer.Children.Clear();
            layer.Width = data.Width;
            layer.Height = data.Height;
            layer.Children.Add(frameImage);
            ufoImage.Visibility = Visibility.Collapsed;
            if (hasPath)
            {
                ufoImage.Source = data.Ufo;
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
            if (t >= totalMs)
            {
                Stop();
                try { Finished?.Invoke(); } catch { }
                return;
            }

            var elapsed = 0.0;
            for (var i = 0; i < data.Sequence.Count; i++)
            {
                if (i == data.FlyAt && flyMs > 0)
                {
                    if (t < elapsed + flyMs)
                    {
                        ShowFly(t - elapsed);
                        return;
                    }

                    elapsed += flyMs;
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

        private void ShowFly(double t)
        {
            double x, y, angle;
            if (t < leadInMs)
            {
                // Straight in from off-screen at the speed the GIF's own entry starts with.
                var before = leadInMs - t;
                x = data.PathX[0] - data.EntryVX * before;
                y = data.PathY[0] - data.EntryVY * before;
                angle = data.PathA[0];
                ShowFrame(IdleFrameAt(t));
            }
            else
            {
                // The GIF's own curve and banking, ending exactly where (and as fast as) the GIF
                // carries on.
                var p = t - leadInMs;
                Sample(p, out x, out y, out angle);
                ShowFrame(CowFrameAt(p, t));
            }

            ufoImage.Visibility = Visibility.Visible;
            ufoMove.X = x;
            ufoMove.Y = y;
            ufoTilt.Angle = angle;
        }

        private void Sample(double p, out double x, out double y, out double angle)
        {
            var times = data.PathT;
            var last = times.Length - 1;
            if (p <= times[0])
            {
                x = data.PathX[0]; y = data.PathY[0]; angle = data.PathA[0];
                return;
            }

            if (p >= times[last])
            {
                x = data.PathX[last]; y = data.PathY[last]; angle = data.PathA[last];
                return;
            }

            var i = 0;
            while (i < last - 1 && times[i + 1] < p)
            {
                i++;
            }

            var f = (p - times[i]) / Math.Max(0.001, times[i + 1] - times[i]);
            x = data.PathX[i] + (data.PathX[i + 1] - data.PathX[i]) * f;
            y = data.PathY[i] + (data.PathY[i + 1] - data.PathY[i]) * f;
            angle = data.PathA[i] + (data.PathA[i + 1] - data.PathA[i]) * f;
        }

        /// <summary>The cow keeps chewing (its idle loop) while the UFO is still far away.</summary>
        private int IdleFrameAt(double t)
        {
            if (data.Idle.Count == 0)
            {
                return data.IdleFallback;
            }

            var cycle = data.Idle.Sum(s => s.Value);
            var into = t % cycle;
            foreach (var step in data.Idle)
            {
                if (into < step.Value)
                {
                    return step.Key;
                }

                into -= step.Value;
            }

            return data.Idle[0].Key;
        }

        /// <summary>The cow's own frames as the UFO arrives (it looks up), from the GIF.</summary>
        private int CowFrameAt(double pathTime, double flyTime)
        {
            var frame = -1;
            foreach (var step in data.CowFrames)
            {
                if (pathTime >= step.Key)
                {
                    frame = step.Value;
                }
            }

            return frame >= 0 ? frame : IdleFrameAt(flyTime);
        }

        private void ShowFrame(int index)
        {
            int green;
            if (greenBeam && data.GreenBeam.TryGetValue(index, out green))
            {
                index = green;
            }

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
    }
}
