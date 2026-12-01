using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace AnikiHelper.Services.Spotify
{
    /// <summary>
    /// Song progress bar with soft, overlapping waves flowing above the played part (in the
    /// colour of the album cover), a thick played bar, a small glowing dot at the current
    /// position and a faint bar for the rest of the song.
    /// Drawn into a Canvas: four Paths whose geometry is rebuilt (small, frozen) per frame.
    /// </summary>
    internal sealed class WaveProgressBar
    {
        public const double Height = 44;
        private const double BarY = 36;
        private const double BarHeight = 6;
        private const double DotSize = 14;
        private const double GlowSize = 32;
        private const double WaveHeight = 25;
        private const int Samples = 56;

        private readonly Canvas canvas;
        private readonly Path[] layers = new Path[4];
        private readonly SolidColorBrush[] layerBrushes = new SolidColorBrush[4];
        private readonly Rectangle played;
        private readonly Rectangle rest;
        private readonly Ellipse glow;
        private readonly Ellipse dot;
        private readonly SolidColorBrush accentBrush;
        private readonly GradientStop glowInner;
        private readonly GradientStop glowOuter;
        private double amplitude;

        // Per layer: two humps (base centre, width, drift speed, phase, height speed).
        private static readonly double[,] Humps =
        {
            { 0.32, 0.22, 0.55, 0.0, 0.90, 0.72, 0.17, 0.40, 1.7, 1.15 },
            { 0.52, 0.19, 0.70, 2.1, 1.20, 0.25, 0.15, 0.62, 4.0, 0.80 },
            { 0.62, 0.20, 0.47, 4.2, 0.75, 0.40, 0.18, 0.83, 0.9, 1.35 },
            { 0.45, 0.26, 0.38, 1.3, 1.05, 0.80, 0.16, 0.51, 3.1, 0.95 },
        };

        // Layer opacities and how far each is mixed toward white (back to front).
        private static readonly double[] LayerAlpha = { 0.82, 0.62, 0.70, 0.42 };
        private static readonly double[] LayerWhite = { 0.0, 0.38, 0.55, 0.80 };
        private static readonly double[] LayerHueShift = { 0, -10, 0, 0 };

        // The third layer is mixed toward a warm white (the reference's yellow highlight).
        private static readonly Color WarmWhite = Color.FromRgb(0xFF, 0xEC, 0xBE);

        public WaveProgressBar(Canvas host)
        {
            canvas = host;
            canvas.Height = Height;
            canvas.ClipToBounds = false;

            for (var i = 0; i < layers.Length; i++)
            {
                layerBrushes[i] = new SolidColorBrush(Colors.White);
                layers[i] = new Path { Fill = layerBrushes[i], IsHitTestVisible = false };
                canvas.Children.Add(layers[i]);
            }

            accentBrush = new SolidColorBrush(Colors.White);
            rest = new Rectangle { Height = BarHeight, RadiusX = BarHeight / 2, RadiusY = BarHeight / 2, Fill = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)) };
            played = new Rectangle { Height = BarHeight, RadiusX = BarHeight / 2, RadiusY = BarHeight / 2, Fill = accentBrush };
            glowInner = new GradientStop(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF), 0);
            glowOuter = new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1);
            glow = new Ellipse { Width = GlowSize, Height = GlowSize, Fill = new RadialGradientBrush(new GradientStopCollection { glowInner, glowOuter }) };
            dot = new Ellipse { Width = DotSize, Height = DotSize, Fill = accentBrush, Stroke = Brushes.White, StrokeThickness = 2.5 };
            canvas.Children.Add(rest);
            canvas.Children.Add(played);
            canvas.Children.Add(glow);
            canvas.Children.Add(dot);
            Canvas.SetTop(rest, BarY - BarHeight / 2);
            Canvas.SetTop(played, BarY - BarHeight / 2);
            Canvas.SetTop(glow, BarY - GlowSize / 2);
            Canvas.SetTop(dot, BarY - DotSize / 2);
            SetAccent(CoverColors.Fallback, false);
        }

        /// <summary>Recolours the bar, dot, glow and waves (with a short fade).</summary>
        public void SetAccent(Color accent, bool animate = true)
        {
            Fade(accentBrush, accent, animate);
            Fade(glowInner, Color.FromArgb(0x8C, accent.R, accent.G, accent.B), animate);
            Fade(glowOuter, Color.FromArgb(0x00, accent.R, accent.G, accent.B), animate);
            for (var i = 0; i < layers.Length; i++)
            {
                var c = CoverColors.Mix(CoverColors.ShiftHue(accent, LayerHueShift[i]), i == 2 ? WarmWhite : Colors.White, LayerWhite[i]);
                Fade(layerBrushes[i], Color.FromArgb((byte)(LayerAlpha[i] * 255), c.R, c.G, c.B), animate);
            }
        }

        private static void Fade(SolidColorBrush brush, Color to, bool animate)
        {
            if (animate)
            {
                brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(to, TimeSpan.FromMilliseconds(700)));
            }
            else
            {
                brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                brush.Color = to;
            }
        }

        private static void Fade(GradientStop stop, Color to, bool animate)
        {
            if (animate)
            {
                stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(to, TimeSpan.FromMilliseconds(700)));
            }
            else
            {
                stop.BeginAnimation(GradientStop.ColorProperty, null);
                stop.Color = to;
            }
        }

        /// <summary>Draws one frame. <paramref name="t"/> in seconds, <paramref name="fraction"/> 0..1.</summary>
        public void Draw(double t, double fraction, bool isPlaying, double dt)
        {
            var width = canvas.ActualWidth;
            if (width <= 0)
            {
                return;
            }

            var x = Math.Max(DotSize / 2, Math.Min(width - DotSize / 2, width * Math.Max(0, Math.Min(1, fraction))));
            played.Width = x;
            Canvas.SetLeft(played, 0);
            var restLeft = x + DotSize / 2 + 4;
            rest.Width = Math.Max(0, width - restLeft);
            Canvas.SetLeft(rest, restLeft);
            Canvas.SetLeft(dot, x - DotSize / 2);
            Canvas.SetLeft(glow, x - GlowSize / 2);

            // Waves rise while playing and settle low when paused; short played parts get smaller waves.
            var target = isPlaying ? 1.0 : 0.35;
            amplitude += (target - amplitude) * Math.Min(1, dt * 3);
            var lengthScale = Math.Min(1, x / 150);
            var height = WaveHeight * amplitude * (0.35 + 0.65 * lengthScale);
            var end = x - DotSize / 2 + 1;
            if (end < 8 || height < 0.5)
            {
                foreach (var layer in layers)
                {
                    layer.Data = null;
                }

                return;
            }

            for (var i = 0; i < layers.Length; i++)
            {
                layers[i].Data = BuildWave(i, t, end, height);
            }
        }

        private static Geometry BuildWave(int layer, double t, double end, double height)
        {
            var points = new Point[Samples + 2];
            var c1 = Humps[layer, 0] + 0.14 * Math.Sin(t * Humps[layer, 2] + Humps[layer, 3]);
            var w1 = Humps[layer, 1];
            var a1 = 0.6 + 0.4 * Math.Sin(t * Humps[layer, 4] + Humps[layer, 3] * 1.7);
            var c2 = Humps[layer, 5] + 0.12 * Math.Sin(t * Humps[layer, 7] * 1.3 + Humps[layer, 8]);
            var w2 = Humps[layer, 6];
            var a2 = 0.45 + 0.4 * Math.Sin(t * Humps[layer, 9] + Humps[layer, 8] * 0.6);

            for (var k = 0; k <= Samples; k++)
            {
                var u = (double)k / Samples;
                var d1 = (u - c1) / w1;
                var d2 = (u - c2) / w2;
                var shape = a1 * Math.Exp(-d1 * d1) + a2 * Math.Exp(-d2 * d2);
                // Taper to nothing at the start of the bar and at the dot.
                var envelope = Smooth(u / 0.16) * Smooth((1 - u) / 0.10);
                var soft = shape / (1 + 0.3 * shape) * 1.2;
                var y = BarY - BarHeight / 2 - height * soft * envelope;
                points[k] = new Point(u * end, y);
            }

            points[Samples + 1] = new Point(0, BarY - BarHeight / 2 + 0.5);
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(0, BarY - BarHeight / 2 + 0.5), true, true);
                ctx.PolyLineTo(points, false, true);
            }

            geometry.Freeze();
            return geometry;
        }

        private static double Smooth(double v)
        {
            v = Math.Max(0, Math.Min(1, v));
            return v * v * (3 - 2 * v);
        }
    }

    /// <summary>Colour and backdrop helpers for album covers.</summary>
    internal static class CoverColors
    {
        /// <summary>Muted slate blue for grey / colourless covers (and before a cover loads).</summary>
        public static readonly Color Fallback = Color.FromRgb(0x34, 0x47, 0x72);

        /// <summary>The cover's most prominent colour, tuned to read well as an accent.</summary>
        public static Color Accent(BitmapSource source)
        {
            try
            {
                if (source == null || source.PixelWidth < 2)
                {
                    return Fallback;
                }

                var scale = 40.0 / Math.Max(source.PixelWidth, source.PixelHeight);
                BitmapSource small = scale < 1 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
                var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
                int w = bgra.PixelWidth, h = bgra.PixelHeight;
                var px = new byte[w * h * 4];
                bgra.CopyPixels(px, w * 4, 0);

                const int bins = 36;
                var weight = new double[bins];
                var satSum = new double[bins];
                var valSum = new double[bins];
                double total = 0;
                for (var i = 0; i < px.Length; i += 4)
                {
                    double b = px[i] / 255.0, g = px[i + 1] / 255.0, r = px[i + 2] / 255.0;
                    double hue, sat, val;
                    ToHsv(r, g, b, out hue, out sat, out val);
                    total += 1;
                    if (val < 0.18 || sat < 0.12)
                    {
                        continue;
                    }

                    var wgt = sat * sat * (0.4 + val);
                    var bin = (int)(hue / 10) % bins;
                    weight[bin] += wgt;
                    satSum[bin] += sat * wgt;
                    valSum[bin] += val * wgt;
                }

                // Pick the strongest hue (smoothed with its neighbours).
                var best = -1;
                double bestScore = 0;
                for (var i = 0; i < bins; i++)
                {
                    var score = weight[i] + 0.5 * (weight[(i + 1) % bins] + weight[(i + bins - 1) % bins]);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = i;
                    }
                }

                // Hardly any colour (black-and-white covers): slate blue.
                if (best < 0 || bestScore < total * 0.025)
                {
                    return Fallback;
                }

                var hueOut = best * 10 + 5;
                var satOut = Math.Max(0.5, Math.Min(0.88, satSum[best] / weight[best] * 1.1));
                var valOut = Math.Max(0.72, Math.Min(0.96, valSum[best] / weight[best] * 1.15));
                return FromHsv(hueOut, satOut, valOut);
            }
            catch
            {
                return Fallback;
            }
        }

        /// <summary>
        /// The cover enlarged and blurred, rendered once into a small bitmap that is simply
        /// stretched over the card: no live blur effect every frame.
        /// </summary>
        public static BitmapSource Backdrop(BitmapSource source, int width, int height)
        {
            if (source == null)
            {
                return null;
            }

            try
            {
                // The image is larger than the bitmap so the blur never pulls in empty edges
                // (that darkened the bottom of the card).
                var pad = Math.Max(width, height) / 2.0;
                var image = new Image
                {
                    Source = source,
                    Stretch = Stretch.UniformToFill,
                    Width = width + pad * 2,
                    Height = height + pad * 2,
                    Margin = new Thickness(-pad),
                    Effect = new BlurEffect { Radius = Math.Max(width, height) / 9.0, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality }
                };
                var host = new Grid { Width = width, Height = height, ClipToBounds = true, Background = Brushes.Black };
                host.Children.Add(image);
                host.Measure(new Size(width, height));
                host.Arrange(new Rect(0, 0, width, height));
                host.UpdateLayout();
                var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                target.Render(host);
                target.Freeze();
                return target;
            }
            catch
            {
                return null;
            }
        }

        public static Color Mix(Color a, Color b, double amount)
        {
            amount = Math.Max(0, Math.Min(1, amount));
            return Color.FromRgb(
                (byte)(a.R + (b.R - a.R) * amount),
                (byte)(a.G + (b.G - a.G) * amount),
                (byte)(a.B + (b.B - a.B) * amount));
        }

        public static Color ShiftHue(Color c, double degrees)
        {
            if (Math.Abs(degrees) < 0.01)
            {
                return c;
            }

            double hue, sat, val;
            ToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out hue, out sat, out val);
            return FromHsv((hue + degrees + 360) % 360, sat, Math.Min(1, val * 1.05));
        }

        private static void ToHsv(double r, double g, double b, out double hue, out double sat, out double val)
        {
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var d = max - min;
            val = max;
            sat = max <= 0 ? 0 : d / max;
            if (d <= 0)
            {
                hue = 0;
            }
            else if (max == r)
            {
                hue = 60 * (((g - b) / d) % 6);
            }
            else if (max == g)
            {
                hue = 60 * ((b - r) / d + 2);
            }
            else
            {
                hue = 60 * ((r - g) / d + 4);
            }

            if (hue < 0)
            {
                hue += 360;
            }
        }

        private static Color FromHsv(double hue, double sat, double val)
        {
            var c = val * sat;
            var x = c * (1 - Math.Abs((hue / 60) % 2 - 1));
            var m = val - c;
            double r, g, b;
            if (hue < 60) { r = c; g = x; b = 0; }
            else if (hue < 120) { r = x; g = c; b = 0; }
            else if (hue < 180) { r = 0; g = c; b = x; }
            else if (hue < 240) { r = 0; g = x; b = c; }
            else if (hue < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
        }
    }
}
