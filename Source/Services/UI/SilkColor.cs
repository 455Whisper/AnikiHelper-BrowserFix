using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// Colours the Silk video (which is the black theme) with a GPU pixel shader
    /// (Assets/Shaders/SilkColor.ps): out = Top * (1 + Gain * y^1.5) + Bias * smoothstep(0.55, 0.95, y)
    /// + video. Top/bottom colours of the themes were measured from the reference; the shape was fitted
    /// to it (within ~5-10 levels top to bottom).
    /// </summary>
    public sealed class SilkColorEffect : ShaderEffect
    {
        private static PixelShader shader;
        private static bool shaderTried;

        public static readonly DependencyProperty InputProperty =
            RegisterPixelShaderSamplerProperty("Input", typeof(SilkColorEffect), 0);

        public static readonly DependencyProperty TopProperty =
            DependencyProperty.Register("Top", typeof(Point4D), typeof(SilkColorEffect),
                new UIPropertyMetadata(new Point4D(0, 0, 0, 1), PixelShaderConstantCallback(0)));

        public static readonly DependencyProperty ShapeProperty =
            DependencyProperty.Register("Shape", typeof(Point4D), typeof(SilkColorEffect),
                new UIPropertyMetadata(new Point4D(0, 0, 1, 0), PixelShaderConstantCallback(1)));

        public static readonly DependencyProperty BiasProperty =
            DependencyProperty.Register("Bias", typeof(Point4D), typeof(SilkColorEffect),
                new UIPropertyMetadata(new Point4D(0, 0, 0, 0), PixelShaderConstantCallback(2)));

        public SilkColorEffect(PixelShader ps)
        {
            PixelShader = ps;
            UpdateShaderValue(InputProperty);
            UpdateShaderValue(TopProperty);
            UpdateShaderValue(ShapeProperty);
            UpdateShaderValue(BiasProperty);
        }

        public Brush Input
        {
            get { return (Brush)GetValue(InputProperty); }
            set { SetValue(InputProperty, value); }
        }

        public Point4D Top
        {
            get { return (Point4D)GetValue(TopProperty); }
            set { SetValue(TopProperty, value); }
        }

        public Point4D Shape
        {
            get { return (Point4D)GetValue(ShapeProperty); }
            set { SetValue(ShapeProperty, value); }
        }

        public Point4D Bias
        {
            get { return (Point4D)GetValue(BiasProperty); }
            set { SetValue(BiasProperty, value); }
        }

        /// <summary>The compiled shader, or null when it isn't installed (then no colouring).</summary>
        internal static PixelShader LoadShader(ILogger logger)
        {
            if (shaderTried)
            {
                return shader;
            }

            shaderTried = true;
            try
            {
                var dir = Path.GetDirectoryName(typeof(SilkColorEffect).Assembly.Location) ?? string.Empty;
                var path = Path.Combine(dir, "Assets", "Shaders", "SilkColor.ps");
                if (!File.Exists(path))
                {
                    logger?.Warn("[AnikiHelper][Silk] SilkColor.ps not found; the Silk background stays black.");
                    return null;
                }

                var ps = new PixelShader();
                using (var stream = new MemoryStream(File.ReadAllBytes(path)))
                {
                    ps.SetStreamSource(stream);
                }

                shader = ps;
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Silk] Could not load the colour shader.");
                shader = null;
            }

            return shader;
        }
    }

    /// <summary>
    /// The Silk background's colour: a theme from the reference, the adaptive colour (from the last
    /// selected game's art, made rich like the reference themes), or one per month. Changes fade
    /// smoothly; every Silk video (login screen, hub, browser) follows the same colour.
    /// </summary>
    public static class SilkColors
    {
        public const string Adaptive = "Adaptive";
        public const string Monthly = "Monthly";

        // Top / bottom colours measured from the reference (rows 0-60 and 1020-1080).
        private static readonly Dictionary<string, Color[]> Themes = new Dictionary<string, Color[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "Black", new[] { C(0, 0, 0), C(27, 27, 27) } },
            { "Blue", new[] { C(0, 12, 83), C(39, 67, 162) } },
            { "Brown", new[] { C(30, 11, 0), C(92, 62, 49) } },
            { "Green", new[] { C(0, 57, 0), C(20, 120, 7) } },
            { "Yellow", new[] { C(111, 105, 20), C(150, 145, 35) } },
            { "Orange", new[] { C(86, 44, 1), C(146, 90, 16) } },
            { "Red", new[] { C(109, 0, 0), C(213, 50, 50) } },
            { "Teal", new[] { C(0, 86, 79), C(29, 139, 134) } },
            { "Purple", new[] { C(68, 0, 81), C(142, 39, 146) } },
            { "Grey", new[] { C(107, 107, 107), C(143, 143, 143) } },
            // extra colours in the same style
            { "Pink", new[] { C(112, 0, 58), C(214, 58, 138) } },
            { "Sky", new[] { C(0, 62, 112), C(40, 128, 196) } },
        };

        // Monthly: one theme per month (January first).
        private static readonly string[] MonthOrder =
            { "Blue", "Brown", "Green", "Yellow", "Orange", "Red", "Black", "Teal", "Purple", "Grey", "Pink", "Sky" };

        private const double FloorLevel = 16.0;     // the video's own bottom glow (fitted)
        private const double FadeSeconds = 1.4;

        private static readonly List<WeakReference<SilkColorEffect>> effects = new List<WeakReference<SilkColorEffect>>();
        private static DispatcherTimer timer;
        private static ILogger log;
        private static double[] current;            // top rgb, gain, bias rgb (0..1)
        private static double[] target;
        private static double[] fadeFrom;
        private static DateTime fadeStart;

        /// <summary>Set by the plugin: the chosen mode (Adaptive, Monthly or a theme name).</summary>
        public static Func<string> Mode { get; set; }

        public static IEnumerable<string> ThemeNames
        {
            get { return Themes.Keys; }
        }

        /// <summary>A colour effect that follows the current Silk colour, or null without the shader.</summary>
        public static SilkColorEffect CreateEffect(ILogger logger)
        {
            log = log ?? logger;
            var ps = SilkColorEffect.LoadShader(logger);
            if (ps == null)
            {
                return null;
            }

            EnsureTimer();
            if (current == null)
            {
                current = Compute();
                target = current;
            }

            var effect = new SilkColorEffect(ps);
            Apply(effect, current);
            effects.Add(new WeakReference<SilkColorEffect>(effect));
            return effect;
        }

        private static Color C(byte r, byte g, byte b)
        {
            return Color.FromRgb(r, g, b);
        }

        private static void EnsureTimer()
        {
            if (timer != null)
            {
                return;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                return;
            }

            timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(33) };
            timer.Tick += (s, e) => Tick();
            timer.Start();
        }

        private static int pollTicks;

        private static void Tick()
        {
            try
            {
                // Check the wanted colour ~4 times a second; fade towards it.
                if (++pollTicks >= 8 || target == null)
                {
                    pollTicks = 0;
                    var wanted = Compute();
                    if (target == null || Distance(wanted, target) > 0.004)
                    {
                        fadeFrom = current ?? wanted;
                        target = wanted;
                        fadeStart = DateTime.UtcNow;
                    }
                }

                if (current == null || target == null)
                {
                    return;
                }

                if (Distance(current, target) < 1e-4)
                {
                    return;
                }

                var k = Math.Min(1.0, (DateTime.UtcNow - fadeStart).TotalSeconds / FadeSeconds);
                k = k * k * (3 - 2 * k);
                var next = new double[target.Length];
                for (var i = 0; i < next.Length; i++)
                {
                    next[i] = fadeFrom[i] + (target[i] - fadeFrom[i]) * k;
                }

                current = next;
                for (var i = effects.Count - 1; i >= 0; i--)
                {
                    SilkColorEffect e;
                    if (effects[i].TryGetTarget(out e))
                    {
                        Apply(e, current);
                    }
                    else
                    {
                        effects.RemoveAt(i);
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Debug("[AnikiHelper][Silk] colour tick: " + ex.Message);
            }
        }

        private static double Distance(double[] a, double[] b)
        {
            double d = 0;
            for (var i = 0; i < a.Length; i++)
            {
                d = Math.Max(d, Math.Abs(a[i] - b[i]));
            }

            return d;
        }

        private static void Apply(SilkColorEffect e, double[] v)
        {
            e.Top = new Point4D(v[0], v[1], v[2], 1);
            e.Shape = new Point4D(v[3], 0, 1, 0);
            e.Bias = new Point4D(v[4], v[5], v[6], 0);
        }

        /// <summary>Shader values for the wanted colour: top rgb, gain, bias rgb (all 0..1 except gain).</summary>
        private static double[] Compute()
        {
            Color top, bottom;
            var mode = Mode?.Invoke() ?? Adaptive;
            Color[] theme;
            if (string.Equals(mode, Monthly, StringComparison.OrdinalIgnoreCase))
            {
                theme = Themes[MonthOrder[(DateTime.Now.Month - 1) % MonthOrder.Length]];
                top = theme[0]; bottom = theme[1];
            }
            else if (Themes.TryGetValue(mode ?? string.Empty, out theme))
            {
                top = theme[0]; bottom = theme[1];
            }
            else
            {
                AdaptiveColours(out top, out bottom);
            }

            // Fit (see the shader): gain from the strongest channel, then the bottom lift per channel.
            double tr = top.R, tg = top.G, tb = top.B;
            var m = Math.Max(tr, Math.Max(tg, tb));
            var bm = Math.Max(bottom.R, Math.Max(bottom.G, bottom.B));
            var gain = m < 4 ? 0.0 : Math.Max(0.0, (bm - FloorLevel - m) / (m * 0.9));
            Func<double, double, double> lift = (t, b) => Math.Max(0.0, b - t * (1 + gain * 0.9) - FloorLevel) / 255.0;
            return new[]
            {
                tr / 255.0, tg / 255.0, tb / 255.0, gain,
                lift(tr, bottom.R), lift(tg, bottom.G), lift(tb, bottom.B)
            };
        }

        /// <summary>
        /// The adaptive accent (from the last selected game's art) turned into a reference-style theme:
        /// same hue, rich saturation, dark top and a brighter bottom.
        /// </summary>
        private static void AdaptiveColours(out Color top, out Color bottom)
        {
            var accent = Color.FromRgb(0, 12, 83);
            try
            {
                var res = Application.Current?.Resources["DynamicGlowBackgroundPrimary"];
                if (res is Color)
                {
                    accent = (Color)res;
                }
                else if (res is SolidColorBrush)
                {
                    accent = ((SolidColorBrush)res).Color;
                }
            }
            catch
            {
            }

            double h, s, v;
            ToHsv(accent, out h, out s, out v);
            var grey = s < 0.12;
            var st = grey ? s : Math.Max(0.65, Math.Min(1.0, s * 1.15));
            top = FromHsv(h, st, grey ? 0.30 : 0.36);
            bottom = FromHsv(h, grey ? s : st * 0.78, grey ? 0.46 : 0.66);
        }

        private static void ToHsv(Color c, out double h, out double s, out double v)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            v = max;
            var d = max - min;
            s = max <= 0 ? 0 : d / max;
            if (d <= 1e-6)
            {
                h = 0;
                return;
            }

            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * (((b - r) / d) + 2);
            else h = 60 * (((r - g) / d) + 4);
            if (h < 0) h += 360;
        }

        private static Color FromHsv(double h, double s, double v)
        {
            var c = v * s;
            var x = c * (1 - Math.Abs((h / 60) % 2 - 1));
            var m = v - c;
            double r = 0, g = 0, b = 0;
            if (h < 60) { r = c; g = x; }
            else if (h < 120) { r = x; g = c; }
            else if (h < 180) { g = c; b = x; }
            else if (h < 240) { g = x; b = c; }
            else if (h < 300) { r = x; b = c; }
            else { r = c; b = x; }
            Func<double, byte> to = t => (byte)Math.Max(0, Math.Min(255, Math.Round((t + m) * 255)));
            return Color.FromRgb(to(r), to(g), to(b));
        }
    }
}
