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
    /// The occasional UFO-abducts-a-cow (or an alien on a smoke break) animation that plays on top
    /// of the visualizer's now-playing card. Frames come from ufo_abduction.zip / ufo_alien.zip in
    /// the Spotify data folder (kept out of the repo): PNG frames + manifest.json with each frame's
    /// offset and duration.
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
            // Frames with a beam: drawn as the frame without its beam + the beam on its own
            // 8-bit layer, so the beam can be recoloured with a palette swap.
            public readonly Dictionary<int, BeamLayer> Beams = new Dictionary<int, BeamLayer>();
            public double BeamHue = 197;

            // Card effects (the flames): drawn around the card itself instead of standing on it.
            public bool CardEffect;
            public double CardX, CardY, PxPerUnit = 1;
            public double FlameHue = 28;
            public bool WaterTint;                      // recolour as water (waterfall) instead of fire
            public double WaterHue = 211;

            // Waterfall: the falling stream, drawn live from the top of the screen down into the pool
            // (cartoon shapes, so there's no join between a top and a bottom half).
            public bool HasStream;
            public double StreamX, StreamSpeed, StreamGravity, StreamEndMs, StreamHalfWidth, StreamPoolY, StreamRepeat;
            public List<double[]> StreamBreaks = new List<double[]>();
            public Color[] StreamColors;   // rim, body, light, shine
            public double EntranceUnits, EntranceMs;   // the card flies in this far / this long
            public double StartWhiteMs, WhiteFadeMs;   // flames: white at first, then fade into the card's colour
        }

        private sealed class BeamLayer
        {
            public int Base;
            public BitmapSource Image;
            public byte[] Pixels;
            public int Stride;
            public IList<Color> Palette;
            public double X;
            public double Y;
        }

        // Loaded animations by zip path (the cow, the alien, ...).
        private static readonly object CacheLock = new object();
        private static readonly Dictionary<string, Data> Cache = new Dictionary<string, Data>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Task<bool>> Loading = new Dictionary<string, Task<bool>>(StringComparer.OrdinalIgnoreCase);
        private readonly Image beamImage = new Image { IsHitTestVisible = false };
        private Dictionary<int, BitmapSource> tinted = new Dictionary<int, BitmapSource>();
        private Color? beamColor;     // null = mint green
        private bool beamColorSet;
        private bool ufoGreen;        // yellow beam: the (yellow) UFO turns green so it stands out
        private Dictionary<BitmapSource, BitmapSource> greenUfo = new Dictionary<BitmapSource, BitmapSource>();
        private Dictionary<BitmapSource, BitmapSource> flameTinted = new Dictionary<BitmapSource, BitmapSource>();

        // When the card's colour arrives (or changes) mid-animation, the old colouring fades into
        // the new one instead of snapping: the old-colour frame sits underneath while the new one
        // fades in on top. The same shapes, so only the colour blends.
        private const double ColourFadeMs = 700;
        private sealed class TintState
        {
            public Color? Colour;
            public bool Set;
            public bool UfoGreen;
            public Dictionary<int, BitmapSource> Beam;
            public Dictionary<BitmapSource, BitmapSource> Green;
            public Dictionary<BitmapSource, BitmapSource> Flame;
        }

        private TintState fadeFrom;
        private double fadeStartMs;
        private double fadeMs = ColourFadeMs;

        // Flames that start white: the card's colour is kept here until StartWhiteMs, then faded in.
        private bool holdWhite;
        private Color? heldColour;
        private bool heldSet;
        private readonly Image fadeFrameImage = new Image { IsHitTestVisible = false };
        private readonly Image fadeBeamImage = new Image { IsHitTestVisible = false };

        private readonly Canvas layer;
        private readonly Image frameImage = new Image { IsHitTestVisible = false };
        private readonly Canvas streamCanvas = new Canvas { IsHitTestVisible = false };
        private readonly System.Windows.Shapes.Path[] streamParts =
        {
            new System.Windows.Shapes.Path(), new System.Windows.Shapes.Path(),
            new System.Windows.Shapes.Path(), new System.Windows.Shapes.Path()
        };
        private bool streamColoursDirty = true;
        private double streamLeadMs, streamGap;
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

        private static Data Cached(string zipPath)
        {
            if (string.IsNullOrEmpty(zipPath))
            {
                return null;
            }

            lock (CacheLock)
            {
                Data data;
                return Cache.TryGetValue(zipPath, out data) ? data : null;
            }
        }

        /// <summary>
        /// For card effects (flames around the card): where the card's top-left is in the animation and
        /// how many animation pixels make one card unit. False for the cow / alien.
        /// </summary>
        public static bool CardPlacement(string zipPath, out double cardX, out double cardY, out double pxPerUnit)
        {
            var data = Cached(zipPath);
            cardX = cardY = 0;
            pxPerUnit = 1;
            if (data == null || !data.CardEffect)
            {
                return false;
            }

            cardX = data.CardX;
            cardY = data.CardY;
            pxPerUnit = data.PxPerUnit > 0 ? data.PxPerUnit : 1;
            return true;
        }

        /// <summary>For an animation the card enters with (flames): how far / how long it flies in.</summary>
        public static bool Entrance(string zipPath, out double units, out double ms)
        {
            var data = Cached(zipPath);
            units = data?.EntranceUnits ?? 0;
            ms = data?.EntranceMs ?? 0;
            return data != null && data.CardEffect && units > 0 && ms > 0;
        }

        /// <summary>True once that animation file is loaded, so it can start instantly.</summary>
        public static bool IsReady(string zipPath) => Cached(zipPath) != null;

        /// <summary>Where the cow's (or alien's) feet are in that animation (to stand it on the card).</summary>
        public static Point? CowFeet(string zipPath)
        {
            var data = Cached(zipPath);
            return data == null ? (Point?)null : new Point(data.CowFeetX, data.CowFeetY);
        }

        /// <param name="layer">Canvas the animation is drawn in (scaled/positioned by the caller).</param>
        public UfoAbduction(Canvas layer)
        {
            this.layer = layer;
            RenderOptions.SetBitmapScalingMode(frameImage, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(fadeFrameImage, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(ufoImage, BitmapScalingMode.HighQuality);
            var group = new TransformGroup();
            group.Children.Add(ufoTilt);
            group.Children.Add(ufoMove);
            ufoImage.RenderTransform = group;
        }

        /// <summary>Loads the animation in the background (once). True when it's ready.</summary>
        public static Task<bool> PrepareAsync(string zipPath)
        {
            if (Cached(zipPath) != null)
            {
                return Task.FromResult(true);
            }

            if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
            {
                return Task.FromResult(false);
            }

            lock (CacheLock)
            {
                Task<bool> task;
                if (Loading.TryGetValue(zipPath, out task))
                {
                    return task;
                }

                task = Task.Run(() =>
                {
                    try
                    {
                        var data = Load(zipPath);
                        lock (CacheLock)
                        {
                            Cache[zipPath] = data;
                        }

                        return true;
                    }
                    catch
                    {
                        lock (CacheLock)
                        {
                            Loading.Remove(zipPath); // try again later (file fixed / replaced)
                        }

                        return false;
                    }
                });
                Loading[zipPath] = task;
                return task;
            }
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

                if (manifest["beamHue"] != null)
                {
                    data.BeamHue = (double)manifest["beamHue"];
                }

                if (string.Equals((string)manifest["kind"], "cardFlame", StringComparison.OrdinalIgnoreCase))
                {
                    data.CardEffect = true;
                    data.CardX = (double?)manifest["cardX"] ?? 0;
                    data.CardY = (double?)manifest["cardY"] ?? 0;
                    data.PxPerUnit = (double?)manifest["pxPerUnit"] ?? 1;
                    data.FlameHue = (double?)manifest["flameHue"] ?? 28;
                    data.WaterTint = string.Equals((string)manifest["tint"], "water", StringComparison.OrdinalIgnoreCase);
                    data.WaterHue = (double?)manifest["waterHue"] ?? 211;
                    var stream = manifest["stream"] as JObject;
                    if (stream != null && stream["halfWidth"] != null)
                    {
                        data.HasStream = true;
                        data.StreamX = (double?)stream["x"] ?? 0;
                        data.StreamSpeed = (double?)stream["speed"] ?? 0.47;
                        data.StreamGravity = (double?)stream["gravity"] ?? 0;
                        data.StreamEndMs = (double?)stream["endMs"] ?? 0;
                        data.StreamHalfWidth = (double?)stream["halfWidth"] ?? 12;
                        data.StreamPoolY = (double?)stream["poolY"] ?? 0;
                        data.StreamRepeat = (double?)stream["repeat"] ?? 480;
                        var breaks = stream["breaks"] as JArray;
                        if (breaks != null)
                        {
                            foreach (var b in breaks)
                            {
                                data.StreamBreaks.Add(new[] { (double)b[0], (double)b[1] });
                            }
                        }

                        var cols = stream["colors"] as JArray;
                        if (cols != null && cols.Count >= 4)
                        {
                            data.StreamColors = cols.Select(k => Color.FromRgb((byte)(int)k[0], (byte)(int)k[1], (byte)(int)k[2])).ToArray();
                        }
                    }
                    data.StartWhiteMs = (double?)manifest["startWhiteMs"] ?? 0;
                    data.WhiteFadeMs = (double?)manifest["whiteFadeMs"] ?? 0;
                    var entrance = manifest["entrance"] as JObject;
                    if (entrance != null)
                    {
                        data.EntranceUnits = (double?)entrance["slideUnits"] ?? 0;
                        data.EntranceMs = (double?)entrance["ms"] ?? 0;
                    }
                }

                var beams = manifest["beamLayers"] as JObject;
                if (beams != null)
                {
                    foreach (var pair in beams)
                    {
                        int frameIndex;
                        if (!int.TryParse(pair.Key, out frameIndex))
                        {
                            continue;
                        }

                        var info = (JObject)pair.Value;
                        var image = ReadImage(archive, (string)info["layer"]);
                        var layer = new BeamLayer
                        {
                            Base = (int)info["base"],
                            Image = image,
                            X = (double)info["x"],
                            Y = (double)info["y"]
                        };

                        if (image.Format == PixelFormats.Indexed8 && image.Palette != null)
                        {
                            layer.Stride = image.PixelWidth;
                            layer.Pixels = new byte[layer.Stride * image.PixelHeight];
                            image.CopyPixels(layer.Pixels, layer.Stride, 0);
                            layer.Palette = image.Palette.Colors;
                        }

                        data.Beams[frameIndex] = layer;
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
        public bool Play(string zipPath, double originX, double originY, double unitsToScreen)
        {
            data = Cached(zipPath);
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


            totalMs = data.SequenceMs + flyMs;

            // Waterfall: the stream starts at the top of the screen; the frames begin when its head
            // reaches the top of the animation.
            streamLeadMs = 0;
            streamGap = 0;
            if (data.HasStream && data.StreamSpeed > 0 && unitsToScreen != 0)
            {
                streamGap = Math.Max(0, originY / Math.Abs(unitsToScreen));
                streamLeadMs = streamGap / data.StreamSpeed;
                totalMs += streamLeadMs;
            }

            layer.Children.Clear();
            layer.Width = data.Width;
            layer.Height = data.Height;
            fadeFrom = null;
            frameImage.Opacity = 1;
            beamImage.Opacity = 1;
            fadeFrameImage.Visibility = Visibility.Collapsed;
            fadeBeamImage.Visibility = Visibility.Collapsed;
            layer.Children.Add(fadeFrameImage);
            layer.Children.Add(frameImage);
            if (data.HasStream)
            {
                // the falling water goes in front of the pool / splash it lands in
                streamCanvas.Children.Clear();
                foreach (var part in streamParts)
                {
                    part.Data = null;
                    streamCanvas.Children.Add(part);
                }

                streamColoursDirty = true;
                streamCanvas.Visibility = Visibility.Collapsed;
                layer.Children.Add(streamCanvas);
            }
            beamImage.Visibility = Visibility.Collapsed;
            layer.Children.Add(fadeBeamImage);
            layer.Children.Add(beamImage);
            ufoImage.Visibility = Visibility.Collapsed;
            if (hasPath)
            {
                ufoImage.Source = UfoColour(data.Ufo);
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
            beamColorSet = false; // the first SetBeamColor of a run applies straight away, no fade
            holdWhite = data.CardEffect && !data.WaterTint && data.StartWhiteMs > 0;
            heldSet = false;
            heldColour = null;
            if (holdWhite)
            {
                beamColor = null;  // white
                beamColorSet = true;
            }
            tinted.Clear();
            greenUfo.Clear();
            flameTinted.Clear();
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
            beamImage.Source = null;
            ufoImage.Source = null;
            EndColourFade();
            foreach (var part in streamParts)
            {
                part.Data = null;
            }

            streamCanvas.Children.Clear();
            layer.Children.Clear();
            tinted.Clear();
            greenUfo.Clear();
            flameTinted.Clear();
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

            if (holdWhite && t >= data.StartWhiteMs)
            {
                holdWhite = false;
                if (heldSet)
                {
                    ApplyColour(heldColour, data.WhiteFadeMs > 0 ? data.WhiteFadeMs : ColourFadeMs);
                }
            }

            if (fadeFrom != null)
            {
                var k = (t - fadeStartMs) / fadeMs;
                if (k >= 1)
                {
                    EndColourFade();
                }
                else
                {
                    k = Math.Max(0, k);
                    k = k * k * (3 - 2 * k); // smooth in and out
                    frameImage.Opacity = k;
                    beamImage.Opacity = k;
                    if (data.HasStream)
                    {
                        streamColoursDirty = true;
                    }
                }
            }

            if (data.HasStream)
            {
                ShowStream(t);
                t -= streamLeadMs;
                if (t < 0)
                {
                    frameImage.Visibility = Visibility.Hidden; // the stream is still falling towards the card
                    fadeFrameImage.Visibility = Visibility.Collapsed;
                    return;
                }

                frameImage.Visibility = Visibility.Visible;
                if (fadeFrom != null)
                {
                    fadeFrameImage.Visibility = Visibility.Visible;
                }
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

        /// <summary>The waterfall's stream from the top of the screen down to the top of the animation.</summary>
        /// <summary>Same width / wobble pattern as the frames' water: (half width, centre offset) at q.</summary>
        private void StreamProfile(double q, out double hwFactor, out double off)
        {
            var rep = data.StreamRepeat;
            q = ((q % rep) + rep) % rep;
            var k = 2 * Math.PI / rep;
            double m = 1;
            var w = 1 + 0.10 * Math.Sin(q * k * 7 + 1.3) + 0.06 * Math.Sin(q * k * 13);
            foreach (var br in data.StreamBreaks)
            {
                var dd = Math.Abs((((q - br[0] + rep / 2) % rep) + rep) % rep - rep / 2) - br[1] / 2;
                var thin = Math.Exp(-Math.Max(dd, 0) / 12.0);
                m *= 1 - 0.35 * thin;
                w *= 1 - 0.3 * thin;
            }

            hwFactor = w * (0.55 + 0.45 * m);
            off = 1.6 * Math.Sin(q * k * 3) + 0.8 * Math.Sin(q * k * 8 + 2);
        }

        /// <summary>Where the water that crossed the top of the animation at frame time te is now (frame time tf).</summary>
        private double StreamY(double tf, double te)
        {
            var dt = tf - te;
            return dt <= 0 ? data.StreamSpeed * dt : data.StreamSpeed * dt + 0.5 * data.StreamGravity * dt * dt;
        }

        private void UpdateStreamColours()
        {
            if (!streamColoursDirty || data.StreamColors == null)
            {
                return;
            }

            streamColoursDirty = false;
            var k = 1.0;
            if (fadeFrom != null && clock != null)
            {
                k = Math.Max(0, Math.Min(1, (clock.Elapsed.TotalMilliseconds - fadeStartMs) / fadeMs));
                k = k * k * (3 - 2 * k);
            }

            for (var i = 0; i < streamParts.Length && i < data.StreamColors.Length; i++)
            {
                var c = data.StreamColors[i];
                var colour = data.WaterTint ? WaterTintColour(c) : c;
                if (k < 1 && data.WaterTint)
                {
                    var from = WithTint(fadeFrom, () => WaterTintColour(c));
                    colour = Color.FromArgb(
                        (byte)Math.Round(from.A + (colour.A - from.A) * k),
                        (byte)Math.Round(from.R + (colour.R - from.R) * k),
                        (byte)Math.Round(from.G + (colour.G - from.G) * k),
                        (byte)Math.Round(from.B + (colour.B - from.B) * k));
                }

                var brush = new SolidColorBrush(colour);
                brush.Freeze();
                streamParts[i].Fill = brush;
            }
        }

        /// <summary>
        /// The falling stream, drawn live: from the top of the screen into the pool, with a rounded head
        /// while it falls and a fully rounded end once the pour stops.
        /// </summary>
        private void ShowStream(double tRaw)
        {
            var tf = tRaw - streamLeadMs;                      // frame time
            var v0 = data.StreamSpeed;
            var g = data.StreamGravity;
            var yTop = Math.Max(-streamGap, StreamY(tf, data.StreamEndMs));
            var yBot = Math.Min(data.StreamPoolY, StreamY(tf, 0));
            if (streamGap <= 0 || yBot - yTop < 1)
            {
                streamCanvas.Visibility = Visibility.Collapsed;
                return;
            }

            UpdateStreamColours();
            var hw0 = data.StreamHalfWidth;
            var cap = hw0 * 1.5;                               // length of the rounded ends
            var ys = new List<double>();
            for (var y = yTop; y < yBot; y += 3)
            {
                ys.Add(y);
            }

            for (var i = 0; i <= 16; i++)
            {
                var u = Math.Pow(i / 16.0, 2);
                ys.Add(yTop + cap * 1.2 * u);
                ys.Add(yBot - cap * 1.2 * u);
            }

            ys.Add(yBot);
            var rows = ys.Where(y => y >= yTop && y <= yBot).Distinct().OrderBy(y => y).ToList();
            var n = rows.Count;
            var hw = new double[n];
            var xc = new double[n];
            for (var i = 0; i < n; i++)
            {
                var y = rows[i];
                double te, q, vloc, slow;
                if (y <= 0)
                {
                    te = tf - y / v0;                          // (y is negative) it crosses the top later
                    vloc = v0;
                    slow = 1;
                }
                else
                {
                    vloc = Math.Sqrt(v0 * v0 + 2 * g * y);
                    te = tf - (vloc - v0) / Math.Max(1e-9, g);
                    slow = Math.Pow(v0 / vloc, 0.3);
                }

                q = -v0 * te;
                double f, off;
                StreamProfile(q, out f, out off);
                // rounded ends: elliptical caps at the head and at the end of the pour
                var sHead = Math.Max(0, te) * vloc;
                var sTail = Math.Max(0, data.StreamEndMs - te) * vloc;
                var capF = Math.Min(Cap(sHead / cap), Cap(sTail / cap));
                capF = Math.Min(capF, Cap((data.StreamPoolY - y) / (cap * 0.6)));   // rounded where it plunges into the pool
                hw[i] = hw0 * f * slow * capF;
                xc[i] = data.StreamX + off;
            }

            streamParts[0].Data = Band(rows, xc, hw, 0, 1, 0);                    // outline
            streamParts[1].Data = Band(rows, xc, hw, 0, 1, -2.3);                 // body
            streamParts[2].Data = Band(rows, xc, hw, -0.15, 0.5, 0);              // lighter core
            streamParts[3].Data = Band(rows, xc, hw, -0.5, 0.11, 0.6, 4);         // highlight
            streamCanvas.Visibility = Visibility.Visible;
        }

        private static double Cap(double s)
        {
            if (s >= 1)
            {
                return 1;
            }

            var u = 1 - Math.Max(0, s);
            return Math.Sqrt(Math.Max(0, 1 - u * u));
        }

        /// <summary>A vertical band: centred at xc + shift*hw, half width scale*hw + add (fades out under minHw).</summary>
        private static Geometry Band(List<double> rows, double[] xc, double[] hw, double shift, double scale, double add, double minHw = 0)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                var n = rows.Count;
                Func<int, double> half = i =>
                {
                    var h = Math.Max(0, hw[i] * scale + add);
                    if (minHw > 0)
                    {
                        h *= Math.Max(0, Math.Min(1, (hw[i] - minHw) / 2));
                    }

                    return Math.Min(h, Math.Max(0, hw[i]));
                };
                ctx.BeginFigure(new Point(xc[0] + shift * hw[0] - half(0), rows[0]), true, true);
                for (var i = 1; i < n; i++)
                {
                    ctx.LineTo(new Point(xc[i] + shift * hw[i] - half(i), rows[i]), true, false);
                }

                for (var i = n - 1; i >= 0; i--)
                {
                    ctx.LineTo(new Point(xc[i] + shift * hw[i] + half(i), rows[i]), true, false);
                }
            }

            geo.Freeze();
            return geo;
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

        /// <summary>
        /// Beam colour: the card's accent colour, or null for the mint green used when the
        /// card has no real colour (black / white / grey covers). Can change mid-animation.
        /// </summary>
        public void SetBeamColor(Color? accent)
        {
            if (holdWhite && clock != null)
            {
                // still burning white: use this colour when the flames take on colour
                heldColour = accent;
                heldSet = true;
                return;
            }

            ApplyColour(accent, ColourFadeMs);
        }

        private void ApplyColour(Color? accent, double fadeDuration)
        {
            if (beamColorSet && Nullable.Equals(beamColor, accent))
            {
                return;
            }

            if (clock != null && data != null && (shownFrame >= 0 || data.HasStream) && beamColorSet)
            {
                // Playing: fade from what's on screen now. A second change mid-fade starts again
                // from the colour it was fading from (close enough, and nothing jumps).
                if (fadeFrom == null)
                {
                    fadeFrom = new TintState
                    {
                        Colour = beamColor,
                        Set = beamColorSet,
                        UfoGreen = ufoGreen,
                        Beam = tinted,
                        Green = greenUfo,
                        Flame = flameTinted
                    };
                }

                fadeStartMs = clock.Elapsed.TotalMilliseconds;
                fadeMs = Math.Max(1, fadeDuration);
                tinted = new Dictionary<int, BitmapSource>();
                greenUfo = new Dictionary<BitmapSource, BitmapSource>();
                flameTinted = new Dictionary<BitmapSource, BitmapSource>();
                frameImage.Opacity = 0;
                beamImage.Opacity = 0;
            }
            else
            {
                tinted.Clear();
                flameTinted.Clear();
            }

            beamColorSet = true;
            beamColor = accent;
            streamColoursDirty = true;

            var wasGreen = ufoGreen;
            ufoGreen = false;
            if (accent.HasValue)
            {
                double h, sat, v;
                var a = accent.Value;
                ToHsv(a.R / 255.0, a.G / 255.0, a.B / 255.0, out h, out sat, out v);
                ufoGreen = sat > 0.3 && h >= 42 && h <= 72 && !(data?.CardEffect ?? false);
            }

            if (wasGreen != ufoGreen && data?.Ufo != null)
            {
                ufoImage.Source = UfoColour(data.Ufo);
            }
            if (data != null && shownFrame >= 0)
            {
                var frame = shownFrame;
                shownFrame = -2;
                ShowFrame(frame);
            }
        }

        private void ShowFrame(int index)
        {
            if (index == shownFrame || index < 0 || index >= data.Frames.Count)
            {
                return;
            }

            shownFrame = index;
            BeamLayer beam;
            if (data.Beams.TryGetValue(index, out beam) && beam.Base >= 0 && beam.Base < data.Frames.Count)
            {
                var source = Tinted(index, beam);
                beamImage.Source = source;
                beamImage.Width = source.PixelWidth;
                beamImage.Height = source.PixelHeight;
                Canvas.SetLeft(beamImage, beam.X);
                Canvas.SetTop(beamImage, beam.Y);
                beamImage.Visibility = Visibility.Visible;
                if (fadeFrom != null)
                {
                    var beamIndex = index;
                    var old = WithTint(fadeFrom, () => Tinted(beamIndex, beam));
                    fadeBeamImage.Source = old;
                    fadeBeamImage.Width = old.PixelWidth;
                    fadeBeamImage.Height = old.PixelHeight;
                    Canvas.SetLeft(fadeBeamImage, beam.X);
                    Canvas.SetTop(fadeBeamImage, beam.Y);
                    fadeBeamImage.Visibility = Visibility.Visible;
                }

                index = beam.Base; // the frame without its beam goes underneath
            }
            else
            {
                beamImage.Visibility = Visibility.Collapsed;
                fadeBeamImage.Visibility = Visibility.Collapsed;
            }

            var frame = data.Frames[index];
            frameImage.Source = FrameColour(frame.Image);
            frameImage.Width = frame.Image.PixelWidth;
            frameImage.Height = frame.Image.PixelHeight;
            Canvas.SetLeft(frameImage, frame.X);
            Canvas.SetTop(frameImage, frame.Y);
            if (fadeFrom != null)
            {
                fadeFrameImage.Source = WithTint(fadeFrom, () => FrameColour(frame.Image));
                fadeFrameImage.Width = frame.Image.PixelWidth;
                fadeFrameImage.Height = frame.Image.PixelHeight;
                Canvas.SetLeft(fadeFrameImage, frame.X);
                Canvas.SetTop(fadeFrameImage, frame.Y);
                fadeFrameImage.Visibility = frameImage.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private BitmapSource FrameColour(BitmapSource image)
        {
            return data.CardEffect
                ? (data.WaterTint ? WaterColour(image) : FlameColour(image))
                : UfoColour(image);
        }

        /// <summary>Runs f with the colouring state swapped to t (its own caches), then swaps back.</summary>
        private T WithTint<T>(TintState t, Func<T> f)
        {
            var colour = beamColor;
            var set = beamColorSet;
            var green = ufoGreen;
            var beam = tinted;
            var greenCache = greenUfo;
            var flame = flameTinted;
            beamColor = t.Colour;
            beamColorSet = t.Set;
            ufoGreen = t.UfoGreen;
            tinted = t.Beam;
            greenUfo = t.Green;
            flameTinted = t.Flame;
            try
            {
                return f();
            }
            finally
            {
                beamColor = colour;
                beamColorSet = set;
                ufoGreen = green;
                tinted = beam;
                greenUfo = greenCache;
                flameTinted = flame;
            }
        }

        private void EndColourFade()
        {
            fadeFrom = null;
            frameImage.Opacity = 1;
            beamImage.Opacity = 1;
            fadeFrameImage.Source = null;
            fadeBeamImage.Source = null;
            fadeFrameImage.Visibility = Visibility.Collapsed;
            fadeBeamImage.Visibility = Visibility.Collapsed;
            if (data != null && data.HasStream)
            {
                streamColoursDirty = true;
            }
        }

        /// <summary>The frame as is, or with the UFO's yellow/orange turned green.</summary>
        private BitmapSource UfoColour(BitmapSource source)
        {
            if (!ufoGreen || source == null || source.Format != PixelFormats.Indexed8 || source.Palette == null)
            {
                return source;
            }

            BitmapSource green;
            if (greenUfo.TryGetValue(source, out green))
            {
                return green;
            }

            try
            {
                var stride = source.PixelWidth;
                var pixels = new byte[stride * source.PixelHeight];
                source.CopyPixels(pixels, stride, 0);
                var colors = source.Palette.Colors.Select(c =>
                {
                    if (c.A == 0)
                    {
                        return c;
                    }

                    double h, sat, v;
                    ToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out h, out sat, out v);
                    // Saucer yellow (and its orange shading); the cow's pink nose is below 18.
                    if (sat < 0.45 || v < 0.45 || h < 18 || h > 68)
                    {
                        return c;
                    }

                    double r, g, b;
                    FromHsv(h + 80, sat * 0.85, v * 0.92, out r, out g, out b);
                    return Color.FromArgb(c.A, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
                }).ToList();
                green = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96,
                    PixelFormats.Indexed8, new BitmapPalette(colors), pixels, stride);
                green.Freeze();
            }
            catch
            {
                green = source;
            }

            greenUfo[source] = green;
            return green;
        }

        /// <summary>
        /// Flames in the card's colour: the 🔥 palette for warm colours (red / orange / amber), the
        /// card's own hue (keeping the flame's light-to-dark shading) for any other colour, and shades
        /// of white for black / white / grey covers.
        /// </summary>
        private BitmapSource FlameColour(BitmapSource source)
        {
            if (source == null || source.Format != PixelFormats.Indexed8 || source.Palette == null)
            {
                return source;
            }

            BitmapSource result;
            if (flameTinted.TryGetValue(source, out result))
            {
                return result;
            }

            bool white = !beamColor.HasValue;
            double th = 0, ts = 0, tv = 0;
            if (!white)
            {
                var a = beamColor.Value;
                ToHsv(a.R / 255.0, a.G / 255.0, a.B / 255.0, out th, out ts, out tv);
                white = ts < 0.15;
                if (!white && ts > 0.3 && (th <= 48 || th >= 340))
                {
                    flameTinted[source] = source; // already fire-coloured
                    return source;
                }
            }

            try
            {
                var stride = source.PixelWidth;
                var pixels = new byte[stride * source.PixelHeight];
                source.CopyPixels(pixels, stride, 0);
                var satScale = Math.Max(0.6, Math.Min(1, ts / 0.85));
                var colors = source.Palette.Colors.Select(c =>
                {
                    if (c.A == 0)
                    {
                        return c;
                    }

                    double h, sat, v, r, g, b;
                    ToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out h, out sat, out v);
                    // How hot this colour is in the fire palette: dark-red rim 0 .. pale core 1.
                    // Each cartoon band keeps its own lightness, so the bands stay distinct in any colour.
                    var hh = h > 300 ? h - 360 : h;  // deep reds just under 360 are the coolest, not the hottest
                    var heat = Math.Max(0, Math.Min(1, Math.Max(0, Math.Min(hh, 60)) / 52 * 0.8 + (1 - sat) * 0.6));
                    var dim = Math.Min(1, v / 0.85);
                    if (white)
                    {
                        FromHsv(230, 0.05 * (1 - heat), Math.Min(1, (0.64 + 0.36 * heat) * (0.7 + 0.3 * dim)), out r, out g, out b);
                    }
                    else
                    {
                        var hue = (th + (heat - 0.5) * 18) % 360;
                        if (hue < 0)
                        {
                            hue += 360;
                        }

                        FromHsv(hue, Math.Min(1, satScale * (1 - 0.8 * Math.Pow(heat, 1.6))), Math.Min(1, (0.5 + 0.5 * heat) * dim), out r, out g, out b);
                    }

                    return Color.FromArgb(c.A, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
                }).ToList();
                result = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96,
                    PixelFormats.Indexed8, new BitmapPalette(colors), pixels, stride);
                result.Freeze();
            }
            catch
            {
                result = source;
            }

            flameTinted[source] = result;
            return result;
        }

        /// <summary>
        /// The waterfall in the card's colour: its own blue for blue cards, the card's hue (keeping the
        /// water's light / dark bands) for other colours, silvery white for black / white / grey covers.
        /// </summary>
        /// <summary>One colour through the same mapping WaterColour applies to the frames' palettes.</summary>
        private Color WaterTintColour(Color c)
        {
            bool white = !beamColor.HasValue;
            double th = 0, ts = 0, tv = 0;
            if (!white)
            {
                var a = beamColor.Value;
                ToHsv(a.R / 255.0, a.G / 255.0, a.B / 255.0, out th, out ts, out tv);
                white = ts < 0.15;
                if (!white && ts > 0.3 && th >= 190 && th <= 235)
                {
                    return c;
                }
            }

            double h, sat, v, r, g, b;
            ToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out h, out sat, out v);
            if (white)
            {
                FromHsv(215, sat * 0.1, Math.Min(1, 0.5 + 0.5 * v * (1.15 - 0.5 * sat)), out r, out g, out b);
            }
            else
            {
                var hue = (th + (h - data.WaterHue) * 0.6) % 360;
                if (hue < 0)
                {
                    hue += 360;
                }

                FromHsv(hue, Math.Min(1, sat * Math.Max(0.6, Math.Min(1, ts / 0.85))), v, out r, out g, out b);
            }

            return Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
        }

        private BitmapSource WaterColour(BitmapSource source)
        {
            if (source == null || source.Format != PixelFormats.Indexed8 || source.Palette == null)
            {
                return source;
            }

            BitmapSource result;
            if (flameTinted.TryGetValue(source, out result))
            {
                return result;
            }

            bool white = !beamColor.HasValue;
            double th = 0, ts = 0, tv = 0;
            if (!white)
            {
                var a = beamColor.Value;
                ToHsv(a.R / 255.0, a.G / 255.0, a.B / 255.0, out th, out ts, out tv);
                white = ts < 0.15;
                if (!white && ts > 0.3 && th >= 190 && th <= 235)
                {
                    flameTinted[source] = source; // already water-blue
                    return source;
                }
            }

            try
            {
                var stride = source.PixelWidth;
                var pixels = new byte[stride * source.PixelHeight];
                source.CopyPixels(pixels, stride, 0);
                var satScale = Math.Max(0.6, Math.Min(1, ts / 0.85));
                var colors = source.Palette.Colors.Select(c =>
                {
                    if (c.A == 0)
                    {
                        return c;
                    }

                    double h, sat, v, r, g, b;
                    ToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out h, out sat, out v);
                    if (white)
                    {
                        FromHsv(215, sat * 0.1, Math.Min(1, 0.5 + 0.5 * v * (1.15 - 0.5 * sat)), out r, out g, out b);
                    }
                    else
                    {
                        var hue = (th + (h - data.WaterHue) * 0.6) % 360;
                        if (hue < 0)
                        {
                            hue += 360;
                        }

                        FromHsv(hue, Math.Min(1, sat * satScale), v, out r, out g, out b);
                    }

                    return Color.FromArgb(c.A, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
                }).ToList();
                result = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96,
                    PixelFormats.Indexed8, new BitmapPalette(colors), pixels, stride);
                result.Freeze();
            }
            catch
            {
                result = source;
            }

            flameTinted[source] = result;
            return result;
        }

        private BitmapSource Tinted(int index, BeamLayer beam)
        {
            BitmapSource result;
            if (tinted.TryGetValue(index, out result))
            {
                return result;
            }

            result = beam.Image;
            if (beam.Pixels != null && beam.Palette != null && beamColorSet)
            {
                try
                {
                    var colors = beam.Palette.Select(TintColor).ToList();
                    result = BitmapSource.Create(beam.Image.PixelWidth, beam.Image.PixelHeight, 96, 96,
                        PixelFormats.Indexed8, new BitmapPalette(colors), beam.Pixels, beam.Stride);
                    result.Freeze();
                }
                catch
                {
                    result = beam.Image;
                }
            }

            tinted[index] = result;
            return result;
        }

        /// <summary>Moves one beam colour to the target colour, keeping its light/dark shading.</summary>
        private Color TintColor(Color c)
        {
            if (c.A == 0)
            {
                return c;
            }

            double h, s, v;
            ToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out h, out s, out v);
            double targetHue, satScale, valScale;
            if (beamColor.HasValue)
            {
                double th, ts, tv;
                var t = beamColor.Value;
                ToHsv(t.R / 255.0, t.G / 255.0, t.B / 255.0, out th, out ts, out tv);
                targetHue = th;
                satScale = Math.Max(0.55, Math.Min(1, ts / 0.88));
                valScale = Math.Max(0.75, Math.Min(1, tv / 0.96));
            }
            else
            {
                targetHue = data.BeamHue - 58; // mint green
                satScale = 0.8;
                valScale = 0.96;
            }

            var hue = (targetHue + (h - data.BeamHue)) % 360;
            if (hue < 0)
            {
                hue += 360;
            }

            double r, g, b;
            FromHsv(hue, Math.Min(1, s * satScale), Math.Min(1, v * valScale), out r, out g, out b);
            return Color.FromArgb(c.A, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
        }

        private static void ToHsv(double r, double g, double b, out double h, out double s, out double v)
        {
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var d = max - min;
            v = max;
            s = max <= 0 ? 0 : d / max;
            if (d <= 0)
            {
                h = 0;
            }
            else if (max == r)
            {
                h = 60 * (((g - b) / d) % 6);
            }
            else if (max == g)
            {
                h = 60 * ((b - r) / d + 2);
            }
            else
            {
                h = 60 * ((r - g) / d + 4);
            }

            if (h < 0)
            {
                h += 360;
            }
        }

        private static void FromHsv(double h, double s, double v, out double r, out double g, out double b)
        {
            var c = v * s;
            var x = c * (1 - Math.Abs((h / 60) % 2 - 1));
            var m = v - c;
            double r1 = 0, g1 = 0, b1 = 0;
            if (h < 60) { r1 = c; g1 = x; }
            else if (h < 120) { r1 = x; g1 = c; }
            else if (h < 180) { g1 = c; b1 = x; }
            else if (h < 240) { g1 = x; b1 = c; }
            else if (h < 300) { r1 = x; b1 = c; }
            else { r1 = c; b1 = x; }

            r = r1 + m;
            g = g1 + m;
            b = b1 + m;
        }
    }
}
