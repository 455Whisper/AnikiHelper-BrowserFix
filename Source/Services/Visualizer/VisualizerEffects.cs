using System;
using System.Collections.Generic;
using System.Windows;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AnikiHelper.Services.Visualizer
{
    internal abstract class VisualEffect
    {
        public abstract string Name { get; }

        /// <summary>Number of looks this effect has (switched with the triggers).</summary>
        public virtual int StyleCount
        {
            get { return 1; }
        }

        /// <summary>Current look, 0-based.</summary>
        public int Style { get; set; }

        public virtual string StyleName
        {
            get { return null; }
        }

        /// <summary>The display's measured refresh period (e.g. 1/59.94 s), set by the host.</summary>
        public static double FramePeriod = 1.0 / 60;

        /// <summary>
        /// True while another panel (Spotify) is open over the visualizer and shares its UI
        /// thread: effects then draw at a lower resolution to leave the panel time to respond.
        /// </summary>
        public static bool Busy;

        /// <summary>Bumped by the visualizer whenever Spotify moves to a new song.</summary>
        public static int SongChanges;

        public abstract void Render(DrawingContext dc, Size size, AudioFrame audio, double time, double delta);

        protected static Color Lerp(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (byte)(a.A + ((b.A - a.A) * t)),
                (byte)(a.R + ((b.R - a.R) * t)),
                (byte)(a.G + ((b.G - a.G) * t)),
                (byte)(a.B + ((b.B - a.B) * t)));
        }

        protected static SolidColorBrush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        protected static readonly Color Cyan = Color.FromRgb(0x5E, 0xE3, 0xE8);
        protected static readonly Color Violet = Color.FromRgb(0x7D, 0x5C, 0xC4);
        protected static readonly Color Pink = Color.FromRgb(0xE8, 0x5E, 0xB8);
        protected static readonly Color Ice = Color.FromRgb(0xE8, 0xF8, 0xFF);
    }

    /// <summary>
    /// A wireframe landscape seen in perspective. Each row is a past moment of the music,
    /// so peaks roll toward the horizon; bass lifts the middle, treble the edges.
    /// </summary>
    /// <summary>
    /// "Ripple": a domed disc of triangulated wireframe seen from above. Sound enters at the
    /// centre and travels outward ring by ring, raising 3D peaks; colour runs from purple at the
    /// rim through cyan to green-yellow on the tallest peaks. Software-rendered like the mesh.
    /// Styles: Rings, Burst, Spiral and Oval (a low-angle oval disc with ghost layers, a ribbon
    /// crest and beat rings).
    /// </summary>
    internal sealed class RippleEffect : VisualEffect
    {
        // Storage for up to 120 rings; Rings and Burst draw 84, Spiral draws all 120 so its
        // step walls can be steep without turning jagged.
        private const int Rings = 120;
        private int ActiveRings => Style == 2 ? Rings : 84;
        private const int Spokes = 160;
        private const double Radius = 15.0;
        private const double DomeHeight = 2.2;
        private const double PeakScale = 2.4;
        private const double CameraHeight = 11.0;
        private const double CameraBack = 14.0;
        private const double PitchDegrees = 38;
        private const int MaxRenderWidth = 1280;

        private static readonly Color Rim = Color.FromRgb(0x6C, 0x4A, 0xFF);
        private static readonly Color Mid = Color.FromRgb(0x3A, 0xE0, 0xF0);
        private static readonly Color Peak = Color.FromRgb(0xC6, 0xFF, 0x3A);

        private readonly float[][] history = new float[Rings][];
        private readonly float[] spokeSpectrum = new float[Spokes];
        // Not readonly: the Oval style grows these to hold its three layers and particles.
        private float[] px = new float[(Rings + 1) * Spokes];
        private float[] py = new float[(Rings + 1) * Spokes];
        private int[] pc = new int[(Rings + 1) * Spokes];
        private readonly Point[] stars;
        private int newest;
        private double step;

        private int width;
        private int height;
        private int[] red;
        private int[] green;
        private int[] blue;
        private int[] glowR;
        private int[] glowG;
        private int[] glowB;
        private int[] temp;
        private int[] pixels;
        private WriteableBitmap bitmap;

        public RippleEffect()
        {
            for (var r = 0; r < Rings; r++)
            {
                history[r] = new float[Spokes];
            }

            var random = new Random(11);
            stars = new Point[90];
            for (var i = 0; i < stars.Length; i++)
            {
                stars[i] = new Point(random.NextDouble(), random.NextDouble() * 0.3);
            }
        }

        public override string Name
        {
            get { return "Ripple"; }
        }

        public override int StyleCount
        {
            get { return 4; }
        }

        public override string StyleName
        {
            get { return Style == 0 ? "Rings" : Style == 1 ? "Burst" : Style == 2 ? "Spiral" : "Oval"; }
        }

        private static readonly Color SpiralLow = Color.FromRgb(0x62, 0x94, 0xCC);
        private static readonly Color SpiralMid = Color.FromRgb(0xA4, 0xEE, 0xFF);
        private static readonly Color SpiralHigh = Color.FromRgb(0xF6, 0xFF, 0xDC);
        private double spiralPhase;
        private double spiralEnergy;
        private const double SpiralTurns = 6;
        private const double StepHeight = 1.7;

        private static double SmoothStep(double a, double b, double x)
        {
            var t = Math.Max(0, Math.Min(1, (x - a) / (b - a)));
            return t * t * (3 - (2 * t));
        }

        private readonly float[] waveHistory = new float[Rings];
        // Spiral peak sites: a dense jittered grid of points over the surface (about 1,000). Each
        // follows one part of the spectrum (spread all the way round) and raises a sharp peak
        // that falls away on every side.
        private int[] siteSpoke;
        private int[] siteAge;
        private double[] siteGain;
        private double[] siteAmp;
        private int[] vertexSite;
        private float[] vertexWeight;

        private void EnsurePeakSites()
        {
            if (siteSpoke != null)
            {
                return;
            }

            const double spacing = 0.85;
            const double reach = 0.7;
            var random = new Random(11);
            var xs = new List<double>();
            var zs = new List<double>();
            var spokes = new List<int>();
            var ages = new List<int>();
            var gains = new List<double>();
            for (var k = 0; ; k++)
            {
                var ringRadius = (k + 0.6) * spacing;
                if (ringRadius > Radius + 0.5)
                {
                    break;
                }

                var count = Math.Max(1, (int)Math.Round(2 * Math.PI * ringRadius / spacing));
                var offset = random.NextDouble();
                for (var j = 0; j < count; j++)
                {
                    var a = (j + offset + ((random.NextDouble() - 0.5) * 0.6)) / count * 2 * Math.PI;
                    var rr = ringRadius + ((random.NextDouble() - 0.5) * 0.7 * spacing);
                    xs.Add(Math.Cos(a) * rr);
                    zs.Add(Math.Sin(a) * rr);
                    var pick = random.NextDouble();
                    // 20% bass, 40% mids, 40% highs, so each song's own mix shows.
                    var around = pick < 0.2 ? random.NextDouble() * 0.15
                        : pick < 0.6 ? 0.15 + (random.NextDouble() * 0.4)
                        : 0.55 + (random.NextDouble() * 0.45);
                    var side = random.NextDouble() < 0.5 ? 1 : -1;
                    spokes.Add((int)(((Spokes / 2.0) + (side * around * Spokes / 2.0) - 0.5 + Spokes) % Spokes));
                    // Outer peaks react slightly later (up to ~0.25 s) for a small outward ripple.
                    ages.Add(Math.Max(0, Math.Min(22, (int)(rr / Radius * 22))));
                    gains.Add(0.7 + (random.NextDouble() * 0.5));
                }
            }

            siteSpoke = spokes.ToArray();
            siteAge = ages.ToArray();
            siteGain = gains.ToArray();
            siteAmp = new double[siteSpoke.Length];

            // For every Spiral vertex, remember the 3 closest sites and how strongly each lifts it
            // ((1 - d/reach)^2: a pointed tip with a soft base).
            vertexSite = new int[(Rings + 1) * Spokes * 3];
            vertexWeight = new float[(Rings + 1) * Spokes * 3];
            for (var r = 0; r <= Rings; r++)
            {
                var radius = r / (double)Rings * Radius;
                for (var s = 0; s < Spokes; s++)
                {
                    var angle = s / (double)Spokes * Math.PI * 2;
                    var vx = Math.Cos(angle) * radius;
                    var vz = Math.Sin(angle) * radius;
                    var bestCell = new[] { -1, -1, -1 };
                    var bestWeight = new[] { 0.0, 0.0, 0.0 };
                    for (var c = 0; c < siteSpoke.Length; c++)
                    {
                        var dx = vx - xs[c];
                        var dz = vz - zs[c];
                        var d2 = (dx * dx) + (dz * dz);
                        if (d2 >= reach * reach)
                        {
                            continue;
                        }

                        // Sharp tip: (1 - d/reach)^2.5.
                        var w = Math.Pow(1 - (Math.Sqrt(d2) / reach), 2.5);
                        for (var k = 0; k < 3; k++)
                        {
                            if (w > bestWeight[k])
                            {
                                for (var m = 2; m > k; m--)
                                {
                                    bestWeight[m] = bestWeight[m - 1];
                                    bestCell[m] = bestCell[m - 1];
                                }

                                bestWeight[k] = w;
                                bestCell[k] = c;
                                break;
                            }
                        }
                    }

                    var vi = ((r * Spokes) + s) * 3;
                    for (var k = 0; k < 3; k++)
                    {
                        vertexSite[vi + k] = bestCell[k];
                        vertexWeight[vi + k] = (float)bestWeight[k];
                    }
                }
            }
        }

        // Analyzer bands whose centres fall between 105 and 135 Hz (bands are log-spaced 50-14000 Hz).
        private static readonly int SpinBandLow = BandFor(105);
        private static readonly int SpinBandHigh = Math.Max(BandFor(105), BandFor(135));
        private double spinEnergy;

        private static int BandFor(double hz)
        {
            var b = (int)Math.Round((Math.Log(hz / 50.0) / Math.Log(14000.0 / 50.0) * AudioFrame.BandCount) - 0.5);
            return Math.Max(0, Math.Min(AudioFrame.BandCount - 1, b));
        }

        private double colourWash;
        private double colourSpread;
        private double drainSeconds;
        private int seenSongChanges;
        private double hueBase = 0.55;
        private double colourHit;

        // 65-90 Hz (sub-bass / kick body): drives the colour hardest.
        private static readonly int SubBandLow = BandFor(65);
        private static readonly int SubBandHigh = Math.Max(BandFor(65), BandFor(90));
        // Highs for the outward-travelling patches.
        private static readonly int HighBandLow = BandFor(2000);
        private static readonly int HighBandHigh = BandFor(12000);
        private double subLevel;
        private double highLevel;

        // Recent history of the low and high colour signals (newest at lowHead/highHead), so
        // patches can travel: lows from the rim inward, highs from the centre outward.
        private const int TravelSlots = 96;
        private const double TravelSeconds = 1.2;
        private readonly float[] lowTrail = new float[TravelSlots];
        private readonly float[] highTrail = new float[TravelSlots];
        private int trailHead;
        private double trailStep;

        // Wireframe lines queued for drawing, then rasterised across all CPU cores in
        // horizontal strips (each core owns its own rows, so no locking).
        private int[] lineA = new int[0];
        private int[] lineB = new int[0];
        private int[] lineS = new int[0];
        private int lineCount;
        [ThreadStatic] private static int threadMinY;
        [ThreadStatic] private static int threadMaxY;

        private float TrailAt(float[] trail, double fraction)
        {
            var age = Math.Max(0, Math.Min(TravelSlots - 1.001, fraction * (TravelSlots - 1)));
            var i = (int)age;
            var t = (float)(age - i);
            var a = trail[((trailHead - i) % TravelSlots + TravelSlots) % TravelSlots];
            var b = trail[((trailHead - i - 1) % TravelSlots + TravelSlots) % TravelSlots];
            return (a * (1 - t)) + (b * t);
        }

        private static Color Hsv(double hue, double saturation, double value)
        {
            hue = (hue - Math.Floor(hue)) * 6;
            var sector = (int)hue % 6;
            var f = hue - Math.Floor(hue);
            var p = value * (1 - saturation);
            var q = value * (1 - (saturation * f));
            var t = value * (1 - (saturation * (1 - f)));
            double r, g, b;
            switch (sector)
            {
                case 0: r = value; g = t; b = p; break;
                case 1: r = q; g = value; b = p; break;
                case 2: r = p; g = value; b = t; break;
                case 3: r = p; g = q; b = value; break;
                case 4: r = t; g = p; b = value; break;
                default: r = value; g = p; b = q; break;
            }

            return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
        }
        private double bassFast;
        private double bassSlow;
        private float waveNow;

        private float[] RingAt(int age)
        {
            return history[((newest - age) % Rings + Rings) % Rings];
        }

        public override void Render(DrawingContext dc, Size size, AudioFrame audio, double time, double delta)
        {
            if (Style == 3)
            {
                RenderOval(dc, size, audio, time, delta);
                return;
            }

            // Spectrum around the circle, mirrored left/right, with a little extra detail.
            var half = Spokes / 2.0;
            var rings = Style == 0;
            // Colour patches: strength follows how much music there is (rises quickly, fades over
            // about a second when it goes quiet); hits nudge the colours round the wheel.
            var music = Math.Min(1.0, (audio.Bass * 0.45) + (audio.Mid * 0.45) + (audio.Onset * 0.35));
            // Scaled by loudness, so a quiet intro gets soft colour and the full beat gets strong colour.
            var colourLoud = audio.ColourLoudness;
            music = music * (0.15 + (0.85 * colourLoud * colourLoud));

            // 65-90 Hz on top: the colour reacts to it most (added, nothing else is lowered).
            var sub = 0.0;
            for (var b = SubBandLow; b <= SubBandHigh; b++)
            {
                sub += audio.Bands[b];
            }

            sub /= SubBandHigh - SubBandLow + 1;
            subLevel = sub > subLevel ? sub : subLevel + ((sub - subLevel) * (1 - Math.Exp(-8 * delta)));
            var high = 0.0;
            for (var b = HighBandLow; b <= HighBandHigh; b++)
            {
                high += audio.Bands[b];
            }

            high /= HighBandHigh - HighBandLow + 1;
            highLevel = high > highLevel ? high : highLevel + ((high - highLevel) * (1 - Math.Exp(-8 * delta)));
            var subLoud = 0.4 + (0.6 * colourLoud);
            music = Math.Min(1.0, music + (subLevel * subLevel * 0.9 * subLoud));

            // Feed the travelling patches.
            trailStep += delta / (TravelSeconds / TravelSlots);
            while (trailStep >= 1)
            {
                trailStep -= 1;
                trailHead = (trailHead + 1) % TravelSlots;
                lowTrail[trailHead] = 0;
                highTrail[trailHead] = 0;
            }

            lowTrail[trailHead] = (float)Math.Max(lowTrail[trailHead], Math.Min(1.0, ((subLevel * 1.2) + (audio.Bass * 0.4)) * subLoud));
            highTrail[trailHead] = (float)Math.Max(highTrail[trailHead], Math.Min(1.0, ((highLevel * 1.1) + (audio.Onset * 0.3)) * (0.3 + (0.7 * colourLoud))));
            // Falls off quickly between hits so the colour pumps with the music instead of sitting.
            colourWash += (music - colourWash) * (1 - Math.Exp(-(music > colourWash ? 20.0 : 3.5) * delta));
            // Kicks and onsets flash the colour brighter and more saturated, and jump the hue round.
            var hit = Math.Max(Math.Max(audio.Beat, audio.Onset * 0.8), subLevel * subLevel * 1.2) * (0.3 + (0.7 * colourLoud));
            colourHit = Math.Max(colourHit * Math.Exp(-5.0 * delta), hit);
            hueBase += delta * (0.02 + (audio.Onset * 0.25) + (audio.Beat * 0.6 * colourLoud) + (subLevel * subLevel * 0.8 * colourLoud));

            // How far the colour has spread from the centre (0..1): fills over ~3 s once music
            // plays, recedes in silence, and drains quickly when the song changes so the next
            // song spreads out from the middle again.
            if (SongChanges != seenSongChanges)
            {
                seenSongChanges = SongChanges;
                drainSeconds = 0.7;
            }

            if (drainSeconds > 0)
            {
                drainSeconds -= delta;
                colourSpread = Math.Max(0, colourSpread - (delta * 2.0));
            }
            else if (music > 0.1)
            {
                colourSpread = Math.Min(1, colourSpread + (delta * 0.33));
            }
            else
            {
                colourSpread = Math.Max(0, colourSpread - (delta * 0.5));
            }

            if (rings)
            {
                // Water: the bass alone moves the water. A bass hit lifts the centre above its
                // recent average (a crest), and the fall-back afterwards dips below it (a trough),
                // so every hit sends a round wave outward.
                var bass = (double)audio.Bass;
                var attack = bass > bassFast ? 30.0 : 6.0;
                bassFast += (bass - bassFast) * (1 - Math.Exp(-attack * delta));
                bassSlow += (bass - bassSlow) * (1 - Math.Exp(-1.3 * delta));
                var swell = (bassFast - (bassSlow * 0.85)) * 2.6;
                waveNow = (float)(Math.Max(-0.6, Math.Min(1.1, swell)) + (0.05 * Math.Sin(time * Math.PI * 1.6)));
            }

            for (var s = 0; s < Spokes; s++)
            {
                var around = Math.Abs(((s + 0.5) - half) / half);
                if (rings)
                {
                    // Everything above the bass (drums, vocals, instruments) becomes peaks
                    // around the circle that ride outward inside the waves.
                    var position = 12 + (around * (AudioFrame.BandCount - 14));
                    var i = (int)position;
                    var t = (float)(position - i);
                    var value = (audio.Bands[i] * (1 - t)) + (audio.Bands[i + 1] * t);
                    var detail = audio.Bands[24 + ((s * 29) % (AudioFrame.BandCount - 28))];
                    var level = (value * 0.6f) + (detail * 0.4f) + (audio.Onset * (0.25f + (detail * 0.35f)));
                    spokeSpectrum[s] = (float)Math.Min(1.0, (1 - Math.Exp(-2.4 * level)) / 0.9);
                }
                else
                {
                    var position = around * (AudioFrame.BandCount - 2);
                    var i = (int)position;
                    var t = (float)(position - i);
                    var value = (audio.Bands[i] * (1 - t)) + (audio.Bands[i + 1] * t);
                    var detail = audio.Bands[30 + ((s * 29) % (AudioFrame.BandCount - 34))];
                    spokeSpectrum[s] = (float)((1 - Math.Exp(-2.3 * ((value * 0.75f) + (detail * 0.25f)))) / 0.9);
                }
            }

            // Rings travel outward a little slower than bursts, like water.
            step += delta / FramePeriod * (rings ? 0.7 : 1.0) * 1.5;

            // Spiral: terraced spiral steps that turn and flow outward faster with louder music.
            var spiral = Style == 2;
            if (spiral)
            {
                var energy = (audio.Bass * 0.55) + (audio.Mid * 0.3) + (audio.Onset * 0.3);
                spiralEnergy = energy > spiralEnergy ? energy : spiralEnergy + ((energy - spiralEnergy) * (1 - Math.Exp(-4 * delta)));
                // Turn speed: a slow steady base, sped up only by 105-135 Hz (the kick drum and
                // bass-note punch), not by the rest of the music.
                var punch = 0.0;
                for (var b = SpinBandLow; b <= SpinBandHigh; b++)
                {
                    punch += audio.Bands[b];
                }

                punch /= SpinBandHigh - SpinBandLow + 1;
                spinEnergy = punch > spinEnergy ? punch : spinEnergy + ((punch - spinEnergy) * (1 - Math.Exp(-4 * delta)));
                spiralPhase += delta * (0.035 + (spinEnergy * spinEnergy * 0.38));
            }
            while (step >= 1)
            {
                step -= 1;
                newest = (newest + 1) % Rings;
                Array.Copy(spokeSpectrum, history[newest], Spokes);
                waveHistory[newest] = waveNow;
            }

            var centre = history[newest];
            for (var s = 0; s < Spokes; s++)
            {
                centre[s] = Math.Max(centre[s], spokeSpectrum[s]);
            }

            if (spiral)
            {
                // Each peak site follows its own sound, all at the same moment (no outward delay),
                // so the whole spiral spikes in sync. Soft cap: the loudest reach about 1.25 steps high.
                EnsurePeakSites();
                for (var c = 0; c < siteSpoke.Length; c++)
                {
                    var level = spokeSpectrum[siteSpoke[c]];
                    // Loudness sets how many peaks fire and how tall: quiet parts need a strong hit
                    // in a site's own sound to raise it (and stay low); loud parts let most fire.
                    var loud = audio.Loudness;
                    var threshold = 0.7 - (0.5 * loud);
                    var gated = Math.Max(0, level - threshold) / (1 - threshold);
                    var amp = Math.Pow(gated, 1.4) * 2.3 * (0.5 + (spiralEnergy * 0.8)) * (0.25 + (0.75 * loud * loud)) * siteGain[c];
                    siteAmp[c] = 2.13 * (1 - Math.Exp(-amp / 2.13));
                }
            }

            waveHistory[newest] = rings && Math.Abs(waveNow) > Math.Abs(waveHistory[newest]) ? waveNow : waveHistory[newest];

            EnsureBuffers(size);
            var focal = height * 1.2;
            var centreX = width / 2.0;
            var spiralView = Style == 2;
            var centreY = height * (spiralView ? 0.38 : 0.43);
            var cameraHeight = spiralView ? 13.0 : CameraHeight;
            var cameraBack = spiralView ? 10.5 : CameraBack;
            var pitch = (spiralView ? 50 : PitchDegrees) * Math.PI / 180;
            var cosPitch = Math.Cos(pitch);
            var sinPitch = Math.Sin(pitch);
            var spin = time * 0.05;
            var lift = audio.Beat * 0.25;

            // Vertices: ring 0 is the centre point (repeated per spoke so indexing stays simple).
            var ringCount = ActiveRings;
            // Every ring is independent, so they are worked out across all CPU cores.
            Parallel.For(0, ringCount + 1, r =>
            {
                // Each ring drifts outward smoothly between steps.
                var radial = spiral ? r / (double)ringCount : r == 0 ? 0 : Math.Min(1.0, (r + step) / (ringCount + 1));

                var radius = radial * Radius;
                var dome = DomeHeight * (1 - (radial * radial));
                var row = r == 0 ? null : RingAt(r - 1);
                var fade = 1.0 - (radial * 0.55);
                var wave = r == 0 ? waveNow : waveHistory[((newest - (r - 1)) % Rings + Rings) % Rings];
                var crest = Math.Max(0.2, Math.Min(1.4, 0.4 + (wave * 1.2)));
                for (var s = 0; s < Spokes; s++)
                {
                    var angle = (s / (double)Spokes * Math.PI * 2) + spin;
                    var amplitude = row == null ? centre[s] : row[s];
                    double stairHeight = 0;
                    double edgeGlow = 0;
                    if (spiral)
                    {
                        // Endless spiral staircase: a 6-turn helix whose treads slope gently down
                        // around each turn (so the turns join with no seam), with a steep riser
                        // between turns. The steps flow inward and down forever; the music adds a
                        // rough texture and makes the walls glow.
                        var baseAngle = s / (double)Spokes;
                        var u = (radial * SpiralTurns) - baseAngle + spiralPhase;
                        var f = u - Math.Floor(u);
                        var riser = SmoothStep(0.92, 1.0, f);
                        var texture = spokeSpectrum[(s + (r * 7)) % Spokes] * 0.25;

                        // Sharp music peaks scattered over the flat top of each step (not on the
                        // walls). Each vertex reads a scrambled band from a different moment in the
                        // recent history, so the peaks flicker across the treads with the music.
                        // Peaks stay off the cliff edges: they fade out near the lip and the foot of
                        // each wall, so the step edges stay sharp however loud the music gets.
                        var tread = (1 - riser) * SmoothStep(0.0, 0.25, f) * (1 - SmoothStep(0.7, 0.9, f));
                        // Separate mountain-like peaks: each vertex takes the tallest of the (up to 3)
                        // nearby peak sites, weighted by how close it is to that site's tip.
                        var vi = ((r * Spokes) + s) * 3;
                        var spike = 0.0;
                        for (var k = 0; k < 3; k++)
                        {
                            var cell = vertexSite[vi + k];
                            if (cell >= 0)
                            {
                                spike = Math.Max(spike, vertexWeight[vi + k] * siteAmp[cell]);
                            }
                        }

                        spike *= tread;
                        edgeGlow = Math.Max(Math.Sin(riser * Math.PI), 1 - SmoothStep(0.0, 0.06, f));
                        stairHeight = (((radial * SpiralTurns) - f + riser) * StepHeight) + (texture * (0.4 + spiralEnergy) * (0.3 + (0.7 * tread))) + spike;
                        amplitude = (float)Math.Min(1.0, 0.3 + (0.6 * Math.Sin(riser * Math.PI) * (0.6 + spiralEnergy)) + texture + (0.1 * radial) + (spike * 0.45));
                    }

                    var peak = spiral
                        ? stairHeight - dome
                        : Style == 0
                        ? ((wave * 2.3) + (Math.Pow(amplitude, 1.35) * 1.9 * crest)) * fade
                        : Math.Pow(amplitude, 1.35) * PeakScale * fade * (r == 0 ? 0.6 : 1);
                    amplitude = Style == 0
                        ? (float)Math.Min(1.0, Math.Max(amplitude * crest, Math.Abs(wave) * 0.8))
                        : Math.Abs(amplitude);
                    var x = Math.Cos(angle) * radius;
                    var z = Math.Sin(angle) * radius;
                    var y = dome + peak + (lift * (1 - radial));

                    var dy = y - cameraHeight;
                    var dz = z + cameraBack;
                    var y2 = (dy * cosPitch) + (dz * sinPitch);
                    var z2 = Math.Max(0.5, (-dy * sinPitch) + (dz * cosPitch));
                    var index = (r * Spokes) + s;
                    px[index] = (float)(centreX + (x * focal / z2));
                    py[index] = (float)(centreY - (y2 * focal / z2));

                    // Colour: taller and closer to the centre is greener.
                    var heat = Math.Min(1.0, (amplitude * fade * 0.55) + ((1 - radial) * (1 - radial) * 0.55));
                    var color = spiral
                        ? (amplitude < 0.5 ? Lerp(SpiralLow, SpiralMid, amplitude * 2) : Lerp(SpiralMid, SpiralHigh, (amplitude - 0.5) * 2))
                        : heat < 0.5 ? Lerp(Rim, Mid, heat * 2) : Lerp(Mid, Peak, (heat - 0.5) * 2);
                    // Music colour: big soft patches of changing colour drift over the surface while
                    // music plays, and fade back to the normal colours when it goes quiet.
                    if (colourWash > 0.01 && colourSpread > 0.001)
                    {
                        var n = (Math.Sin((angle * 2) + (radial * 4) + (time * 0.35)) +
                                 Math.Sin((angle * 3) - (radial * 6) - (time * 0.27) + 1.7) +
                                 Math.Sin(angle + (radial * 9) + (time * 0.19) + 4.1)) / 3;

                        // The colour spreads out from the middle as a song starts until it covers
                        // the whole surface; n only varies the hue and strength across it.
                        var reach = SmoothStep(radial - 0.12, radial + 0.04, colourSpread * 1.16);
                        var mix = Math.Min(1.0, (colourWash + (colourHit * 0.5) + (amplitude * fade * 0.4 * colourWash)) * reach * (0.7 + (0.3 * SmoothStep(-0.6, 0.4, n))));
                        if (mix > 0.01)
                        {
                            var value = Math.Min(1.0, Math.Max(0.4, Math.Max(color.R, Math.Max(color.G, color.B)) / 255.0) * (1 + (colourHit * 0.6)));
                            var tint = Hsv(hueBase + (n * 0.45) + (radial * 0.2), Math.Min(1.0, 0.75 + (colourHit * 0.25)), value);
                            color = Lerp(color, tint, mix);
                        }
                    }

                    // Travelling patches: low notes come in from the rim, high notes go out from
                    // the centre, each in its own colour.
                    if (colourSpread > 0.001)
                    {
                        var reachAll = SmoothStep(radial - 0.12, radial + 0.04, colourSpread * 1.16);
                        var lowWave = TrailAt(lowTrail, 1 - radial);
                        var highWave = TrailAt(highTrail, radial);
                        var nl = (Math.Sin((angle * 3) + (radial * 5) - (time * 0.4)) + Math.Sin((angle * 5) - (radial * 3) + (time * 0.3) + 2.1)) / 2;
                        var nh = (Math.Sin((angle * 4) - (radial * 7) + (time * 0.5) + 0.9) + Math.Sin((angle * 2) + (radial * 11) - (time * 0.35) + 3.3)) / 2;
                        var lowMix = lowWave * SmoothStep(-0.35, 0.45, nl) * reachAll;
                        var highMix = highWave * SmoothStep(-0.35, 0.45, nh) * reachAll;
                        var v = Math.Max(0.45, Math.Max(color.R, Math.Max(color.G, color.B)) / 255.0);
                        if (lowMix > 0.01)
                        {
                            color = Lerp(color, Hsv(hueBase + 0.5 + (nl * 0.15), 0.85, Math.Min(1.0, v * (1.1 + (colourHit * 0.5)))), Math.Min(1.0, lowMix * 1.1));
                        }

                        if (highMix > 0.01)
                        {
                            color = Lerp(color, Hsv(hueBase + 0.17 + (nh * 0.15), 0.7, Math.Min(1.0, v * 1.15)), Math.Min(1.0, highMix * 0.9));
                        }
                    }

                    // Spiral: the walls and lips glow a little brighter, so the staircase outline
                    // reads clearly through the colours and peaks.
                    if (edgeGlow > 0.01)
                    {
                        var bright = Color.FromRgb(
                            (byte)Math.Min(255, (color.R * 1.6) + 60),
                            (byte)Math.Min(255, (color.G * 1.6) + 60),
                            (byte)Math.Min(255, (color.B * 1.6) + 60));
                        color = Lerp(color, bright, edgeGlow * 0.45);
                    }

                    pc[index] = (color.R << 16) | (color.G << 8) | color.B;
                }
            });

            Array.Clear(red, 0, red.Length);
            Array.Clear(green, 0, green.Length);
            Array.Clear(blue, 0, blue.Length);

            // Triangulated wireframe: rings, spokes and one diagonal per cell.
            for (var r = 0; r <= ringCount; r++)
            {
                for (var s = 0; s < Spokes; s++)
                {
                    var a = (r * Spokes) + s;
                    var next = (r * Spokes) + ((s + 1) % Spokes);
                    if (r > 0)
                    {
                        Line(a, next, 150);
                    }

                    if (r < ringCount)
                    {
                        var outward = ((r + 1) * Spokes) + s;
                        var diagonal = ((r + 1) * Spokes) + ((s + 1) % Spokes);
                        Line(a, outward, 150);
                        Line(a, diagonal, 90);
                    }
                }
            }

            FlushLines();

            // A few stars above the horizon.
            for (var i = 0; i < stars.Length; i++)
            {
                var sx = (int)(stars[i].X * (width - 1));
                var sy = (int)(stars[i].Y * (height - 1));
                var twinkle = (int)(120 + (80 * Math.Sin((time * 1.3) + (i * 1.7))));
                var p = (sy * width) + sx;
                red[p] += twinkle;
                green[p] += twinkle;
                blue[p] += twinkle;
            }

            Glow(red, glowR);
            Glow(green, glowG);
            Glow(blue, glowB);
            Compose();

            bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
            dc.DrawImage(bitmap, new Rect(0, 0, size.Width, size.Height));

        }

        // ======================= Oval =======================
        // A flat oval disc of triangulated wireframe seen from a low angle, with dim "ghost"
        // copies above and below. Angle around the disc is frequency, and sound travels from the
        // centre to the rim. On top of that terrain: a ribbon crest that runs round the disc and
        // lifts the rim, and a round wave sent out from the centre on every beat. Colour comes in
        // big sector patches (sharp seams) that follow each part of the spectrum, plus height.
        // Calm when the music is quiet, wild when it is loud.

        private const int OvalGrid = 84;
        private const int OvalBands = 48;
        private const int OvalSectors = 12;
        private const double OvalStep = 1.0 / 60;          // history slot length
        private const int OvalHistory = 80;                // ~1.33 s from centre to rim
        private const int OvalColourDelay = 36;            // colour patches reach the rim in ~0.6 s
        private const int OvalParticles = 260;
        private const int OvalMaxWaves = 16;

        private bool ovalReady;
        private double[] ovGx, ovGz, ovRad, ovAng, ovJag, ovJag2, ovBaseR, ovBaseG, ovBaseB, ovTerrEnv, ovProf;
        private int[] ovBandStart, ovBandEnd;
        private readonly double[] ovSmooth = new double[OvalBands];
        private readonly double[] ovShaped = new double[OvalBands];
        private float[][] ovHist;
        private float[][] ovSecHist;
        private readonly double[] ovSecPeak = new double[OvalSectors];
        private int ovHead;
        private double ovStepAcc;
        private double ovTickAcc;
        private double ovDome;
        private double ovPhase1;
        private double ovPhase2;
        private double ovPrevLowMid;
        private double ovFluxAvg;
        private double ovLastWave = -10;
        private readonly double[] ovWaveStart = new double[OvalMaxWaves];
        private readonly double[] ovWaveAmp = new double[OvalMaxWaves];
        private int ovWaveNext;
        private double ovClock;
        private float[] ovTerr, ovTemp, ovHeight;
        private readonly double[] ovPartX = new double[OvalParticles];
        private readonly double[] ovPartY = new double[OvalParticles];
        private readonly double[] ovPartV = new double[OvalParticles];
        private Random ovRandom;
        private int[] ovBg;
        private int ovBgWidth;
        private int ovBgHeight;
        private int[] ovTone;

        private static readonly double[] OvalRampAt = { 0.0, 0.2, 0.4, 0.58, 0.72, 0.83, 0.92, 1.0 };
        private static readonly double[,] OvalRamp =
        {
            { 0.20, 0.80, 1.00 },   // light cyan
            { 0.15, 0.95, 1.00 },   // cyan
            { 0.10, 1.00, 0.35 },   // green
            { 0.85, 1.00, 0.15 },   // yellow
            { 1.00, 0.55, 0.10 },   // orange
            { 1.00, 0.15, 0.20 },   // red
            { 1.00, 0.20, 0.90 },   // magenta
            { 1.00, 0.60, 1.00 }    // hot pink-white (toned down so bass doesn't wash to white)
        };

        private void EnsureOval()
        {
            if (ovalReady)
            {
                return;
            }

            ovalReady = true;
            var n = OvalGrid * OvalGrid;
            ovGx = new double[n];
            ovGz = new double[n];
            ovRad = new double[n];
            ovAng = new double[n];
            ovJag = new double[n];
            ovJag2 = new double[n];
            ovBaseR = new double[n];
            ovBaseG = new double[n];
            ovBaseB = new double[n];
            ovTerrEnv = new double[n];
            ovProf = new double[n];
            ovTerr = new float[n];
            ovTemp = new float[n];
            ovHeight = new float[n];
            var random = new Random(7);
            for (var i = 0; i < OvalGrid; i++)
            {
                for (var j = 0; j < OvalGrid; j++)
                {
                    var k = (i * OvalGrid) + j;
                    // Square grid squeezed into a disc, so the rim is a smooth oval.
                    var sx = (j / (double)(OvalGrid - 1) * 2) - 1;
                    var sz = (i / (double)(OvalGrid - 1) * 2) - 1;
                    var gx = sx * Math.Sqrt(1 - (sz * sz / 2));
                    var gz = sz * Math.Sqrt(1 - (sx * sx / 2));
                    var r = Math.Min(1.0, Math.Sqrt((gx * gx) + (gz * gz)));
                    var a = Math.Atan2(gx, -gz); // 0 at the back, +pi/2 right, -pi/2 left
                    ovGx[k] = gx;
                    ovGz[k] = gz;
                    ovRad[k] = r;
                    ovAng[k] = a;
                    ovJag[k] = random.NextDouble();
                    ovJag2[k] = random.NextDouble();

                    // Resting colour: blue on the left, magenta on the right, seam at the back.
                    var ts = SmoothStep(0, 1, (Math.Sin(a) + 0.3) / 0.6);
                    ovBaseR[k] = ((0.10 * (1 - ts)) + (0.75 * ts)) * 0.62;
                    ovBaseG[k] = ((0.55 * (1 - ts)) + (0.15 * ts)) * 0.62;
                    ovBaseB[k] = 0.62;
                    ovTerrEnv[k] = 0.3 + (0.7 * Math.Sqrt(Math.Max(0, 1 - (r * r))));
                    var p = (r - 0.62) / 0.33;
                    ovProf[k] = Math.Exp(-p * p) + (0.35 * r * r);
                }
            }

            // 48 bands, log-spaced 30 Hz - 12 kHz, each averaging the analyzer bands it covers.
            ovBandStart = new int[OvalBands];
            ovBandEnd = new int[OvalBands];
            for (var b = 0; b < OvalBands; b++)
            {
                var lo = 30 * Math.Pow(400, b / (double)OvalBands);
                var hi = 30 * Math.Pow(400, (b + 1) / (double)OvalBands);
                var s = BandFor(Math.Max(50, lo));
                var e = Math.Max(s, BandFor(Math.Max(50, hi)) - 1);
                ovBandStart[b] = s;
                ovBandEnd[b] = Math.Max(s, Math.Min(AudioFrame.BandCount - 1, e));
            }

            ovHist = new float[OvalHistory][];
            ovSecHist = new float[OvalHistory][];
            for (var h = 0; h < OvalHistory; h++)
            {
                ovHist[h] = new float[OvalBands];
                ovSecHist[h] = new float[OvalSectors];
            }

            for (var s = 0; s < OvalSectors; s++)
            {
                ovSecPeak[s] = 0.2;
            }

            for (var w = 0; w < OvalMaxWaves; w++)
            {
                ovWaveStart[w] = -100;
            }

            ovRandom = new Random(7);
            for (var p = 0; p < OvalParticles; p++)
            {
                ovPartX[p] = (ovRandom.NextDouble() * 2.4) - 1.2;
                ovPartY[p] = (ovRandom.NextDouble() * 2.4) - 1.2;
                ovPartV[p] = 0.3 + (ovRandom.NextDouble() * 0.7);
            }

            // Soft tone curve: bright overlaps roll off toward white instead of clipping.
            ovTone = new int[4096];
            for (var v = 0; v < ovTone.Length; v++)
            {
                ovTone[v] = (int)(255 * (1 - Math.Exp(-v / 260.0)));
            }

            var vertices = (3 * OvalGrid * OvalGrid) + (2 * OvalParticles);
            if (px.Length < vertices)
            {
                px = new float[vertices];
                py = new float[vertices];
                pc = new int[vertices];
            }
        }

        private float[] OvalSlot(float[][] ring, int age)
        {
            return ring[((ovHead - age) % OvalHistory + OvalHistory) % OvalHistory];
        }

        private void RenderOval(DrawingContext dc, Size size, AudioFrame audio, double time, double delta)
        {
            EnsureOval();
            ovClock += delta;

            // ---- audio -> 48 shaped bands (fast attack, slower release) ----
            var loud = Math.Pow(Math.Max(0, Math.Min(1, (double)audio.ColourLoudness)), 1.5);
            var attack = 1 - Math.Exp(-31.5 * delta);
            var release = 1 - Math.Exp(-6.0 * delta);
            double mean = 0, lowMid = 0, mid = 0, bass = 0;
            for (var b = 0; b < OvalBands; b++)
            {
                double sum = 0;
                for (var i = ovBandStart[b]; i <= ovBandEnd[b]; i++)
                {
                    sum += audio.Bands[i];
                }

                var raw = Math.Max(0, Math.Min(1, sum / (ovBandEnd[b] - ovBandStart[b] + 1)));
                ovSmooth[b] += (raw - ovSmooth[b]) * (raw > ovSmooth[b] ? attack : release);
                var shaped = Math.Pow(ovSmooth[b], 1.25) * (0.3 + (0.7 * loud));
                ovShaped[b] = shaped;
                mean += shaped;
                if (b < 20) { lowMid += shaped; }
                if (b >= 8 && b < 30) { mid += shaped; }
                if (b < 8) { bass += shaped; }
            }

            mean /= OvalBands;
            lowMid /= 20;
            mid /= 22;
            bass /= 8;

            var domeTarget = mean * 1.6;
            ovDome += (domeTarget - ovDome) * (1 - Math.Exp(-(domeTarget > ovDome ? 10.7 : 1.86) * delta));
            var dome = Math.Min(1.0, ovDome);

            // Ribbon travels round faster as the music gets louder.
            ovPhase1 += (1.05 + (3.3 * loud)) * delta;
            ovPhase2 += (0.75 + (2.4 * mid)) * delta;

            // ---- history: sound travels from the centre to the rim ----
            ovStepAcc += delta / OvalStep;
            while (ovStepAcc >= 1)
            {
                ovStepAcc -= 1;
                ovHead = (ovHead + 1) % OvalHistory;
            }

            var live = ovHist[ovHead];
            var liveSec = ovSecHist[ovHead];
            for (var b = 0; b < OvalBands; b++)
            {
                live[b] = (float)ovShaped[b];
            }

            var peakDecay = Math.Exp(-delta / 20.0);
            for (var s = 0; s < OvalSectors; s++)
            {
                double sum = 0;
                var from = (s * OvalBands) / OvalSectors;
                var to = ((s + 1) * OvalBands) / OvalSectors;
                for (var b = from; b < to; b++)
                {
                    sum += ovShaped[b];
                }

                var level = sum / Math.Max(1, to - from);
                ovSecPeak[s] = Math.Max(Math.Max(0.15, ovSecPeak[s] * peakDecay), level);
                liveSec[s] = (float)Math.Min(1.0, level / (ovSecPeak[s] * 0.8));
            }

            // ---- beat waves: a jump in the low/mid level sends a ring out from the centre ----
            ovTickAcc += delta;
            if (ovTickAcc >= 1.0 / 30)
            {
                ovTickAcc %= 1.0 / 30;
                var flux = Math.Max(0, lowMid - ovPrevLowMid);
                ovPrevLowMid = lowMid;
                ovFluxAvg = (ovFluxAvg * 0.95) + (flux * 0.05);
                if (flux > Math.Max(0.02, 2.2 * ovFluxAvg) && ovClock - ovLastWave >= 0.16)
                {
                    ovLastWave = ovClock;
                    ovWaveStart[ovWaveNext] = ovClock;
                    ovWaveAmp[ovWaveNext] = Math.Min(1.0, flux * 6) * (0.35 + (0.65 * loud));
                    ovWaveNext = (ovWaveNext + 1) % OvalMaxWaves;
                }
            }

            var rot = 0.11 * time;
            var frac = ovStepAcc;

            // ---- terrain: angle = frequency, radius = time ----
            Parallel.For(0, OvalGrid, i =>
            {
                for (var j = 0; j < OvalGrid; j++)
                {
                    var k = (i * OvalGrid) + j;
                    var ang = ovAng[k];
                    var a = ((ang + rot + Math.PI) % (2 * Math.PI) + (2 * Math.PI)) % (2 * Math.PI);
                    var fb = (1 - Math.Abs((a / Math.PI) - 1)) * (OvalBands - 1);
                    fb += Math.Sin(ang + (0.7 * rot)) * 0.18 * OvalBands * 0.3;
                    fb = Math.Max(0, Math.Min(OvalBands - 1, fb));
                    var age = Math.Max(0, (ovRad[k] * (OvalHistory - 2)) - frac);
                    var a0 = (int)age;
                    var at = age - a0;
                    var b0 = (int)fb;
                    var bt = fb - b0;
                    var b1 = Math.Min(OvalBands - 1, b0 + 1);
                    var h0 = OvalSlot(ovHist, a0);
                    var h1 = OvalSlot(ovHist, Math.Min(OvalHistory - 1, a0 + 1));
                    var v0 = (h0[b0] * (1 - bt)) + (h0[b1] * bt);
                    var v1 = (h1[b0] * (1 - bt)) + (h1[b1] * bt);
                    ovTerr[k] = (float)((v0 * (1 - at)) + (v1 * at));
                }
            });

            // Blob the terrain into mountains (small gaussian on the grid).
            BlurOvalGrid(ovTerr, ovTemp, 1.7);
            double terrMean = 0;
            for (var k = 0; k < ovTerr.Length; k++)
            {
                terrMean += ovTerr[k];
            }

            terrMean /= ovTerr.Length;

            // Active beat waves.
            var waveR = new double[OvalMaxWaves];
            var waveA = new double[OvalMaxWaves];
            var waveCount = 0;
            for (var w = 0; w < OvalMaxWaves; w++)
            {
                var waveAge = ovClock - ovWaveStart[w];
                if (waveAge >= 0 && waveAge < 1.33)
                {
                    waveR[waveCount] = waveAge * 1.45;
                    waveA[waveCount] = ovWaveAmp[w] * Math.Exp(-waveAge * 1.6) * 0.55;
                    waveCount++;
                }
            }

            EnsureBuffers(size);
            var width = this.width;
            var height = this.height;
            var cx = width / 2.0;
            var cy = height * 0.5;
            var rx = width * 0.36;
            var ry = rx * 0.22;
            var hs = rx * 0.55;
            var ghostDy = rx * 0.42;
            var layer = OvalGrid * OvalGrid;

            // ---- heights, colours and the three projected layers ----
            Parallel.For(0, OvalGrid, i =>
            {
                for (var j = 0; j < OvalGrid; j++)
                {
                    var k = (i * OvalGrid) + j;
                    var r = ovRad[k];
                    var ang = ovAng[k];

                    var terr = Math.Max(0, ovTerr[k] - (0.35 * terrMean)) * 1.4 * ovTerrEnv[k];

                    // Ribbon: a wavy crest that travels round the disc and lifts the rim.
                    var th = ang + (rot * 0.5);
                    var w1 = Math.Pow(0.5 + (0.5 * Math.Sin((2 * th) + ovPhase1)), 1.6);
                    var w2 = Math.Pow(0.5 + (0.5 * Math.Sin((3 * th) - ovPhase2 + 1.3)), 2.0);
                    var rib = ((0.55 * w1) + (0.45 * w2)) * ovProf[k] * (0.12 + (0.75 * mid) + (0.25 * loud * mid));

                    // Rings: each beat's crest (with a small trough behind it).
                    var ring = 0.0;
                    for (var w = 0; w < waveCount; w++)
                    {
                        var d1 = (r - waveR[w]) / 0.075;
                        var d2 = (r - waveR[w] + 0.14) / 0.08;
                        ring += waveA[w] * (Math.Exp(-d1 * d1) - (0.35 * Math.Exp(-d2 * d2)));
                    }

                    ring *= 0.75 + (0.5 * ovJag2[k]);

                    var h = (terr * 0.75) + rib + ring + (dome * 0.14 * Math.Max(0, 1 - (r * r)));
                    h = Math.Max(0, h);
                    h = 0.7 * (1 - Math.Exp(-h / 0.7 * 1.3)); // soft ceiling
                    h *= 1 + (0.5 * (ovJag[k] - 0.5) * (0.6 + mean)); // sharp, separate peaks
                    h = Math.Max(0, h);
                    ovHeight[k] = (float)h;

                    // Colour: sector patches that ripple outward, plus height.
                    var sa = ((ang + (rot * 0.8)) % (2 * Math.PI) + (2 * Math.PI)) % (2 * Math.PI);
                    var sector = Math.Min(OvalSectors - 1, (int)(sa / (2 * Math.PI) * OvalSectors));
                    var slev = OvalSlot(ovSecHist, Math.Min(OvalHistory - 1, (int)(r * OvalColourDelay)))[sector];
                    var sl = Math.Pow(Math.Max(0, Math.Min(1, (slev - 0.12) * 1.5)), 1.1);
                    var cval = Math.Max(0, Math.Min(1, (0.8 * sl) + (0.8 * h)));
                    var seg = 0;
                    while (seg < OvalRampAt.Length - 2 && cval > OvalRampAt[seg + 1])
                    {
                        seg++;
                    }

                    var t = (cval - OvalRampAt[seg]) / (OvalRampAt[seg + 1] - OvalRampAt[seg]);
                    var hr = OvalRamp[seg, 0] + ((OvalRamp[seg + 1, 0] - OvalRamp[seg, 0]) * t);
                    var hg = OvalRamp[seg, 1] + ((OvalRamp[seg + 1, 1] - OvalRamp[seg, 1]) * t);
                    var hb = OvalRamp[seg, 2] + ((OvalRamp[seg + 1, 2] - OvalRamp[seg, 2]) * t);
                    var mix = Math.Min(1.0, cval * 3.2);
                    var cr = (ovBaseR[k] * (1 - mix)) + (hr * mix);
                    var cg = (ovBaseG[k] * (1 - mix)) + (hg * mix);
                    var cb = (ovBaseB[k] * (1 - mix)) + (hb * mix);
                    pc[(2 * layer) + k] = Pack(cr, cg, cb);
                    var ghostColour = Pack((cr * 0.6) + 0.10, (cg * 0.6) + 0.35, (cb * 0.6) + 0.25);
                    pc[k] = ghostColour;
                    pc[layer + k] = ghostColour;

                    // Projection: slight perspective, the far side a little smaller.
                    var persp = 1.0 / (1.0 + (0.12 * -ovGz[k]));
                    var gp = persp * 1.03;
                    px[(2 * layer) + k] = (float)(cx + (ovGx[k] * rx * persp));
                    py[(2 * layer) + k] = (float)(cy + (ovGz[k] * ry * persp) - (h * hs * persp));
                    px[k] = (float)(cx + (ovGx[k] * rx * gp));
                    py[k] = (float)(cy - ghostDy + (ovGz[k] * ry * persp) - (h * 0.95 * hs * persp));
                    px[layer + k] = px[k];
                    py[layer + k] = (float)(cy + ghostDy + (ovGz[k] * ry * persp) - (h * 0.95 * hs * persp));
                }
            });

            Array.Clear(red, 0, red.Length);
            Array.Clear(green, 0, green.Length);
            Array.Clear(blue, 0, blue.Length);

            // Ghost layers (dim) first, then the main layer.
            OvalMesh(0, 30);   // reflections: half as opaque as before
            OvalMesh(layer, 30);
            OvalMesh(2 * layer, 243);

            // Particles: drift outward from the centre, faster and streakier on bass.
            var speed = (0.0016 + (0.012 * bass)) * delta * 30;
            var tail = (2 + (14 * bass)) * width / 1280.0;
            var pbase = 3 * layer;
            for (var p = 0; p < OvalParticles; p++)
            {
                ovPartX[p] += ovPartX[p] * speed * ovPartV[p] * 1.6;
                ovPartY[p] += (ovPartY[p] * speed * ovPartV[p] * 1.6) + (0.0008 * ovPartV[p] * delta * 30);
                if (Math.Abs(ovPartX[p]) > 1.3 || Math.Abs(ovPartY[p]) > 1.3)
                {
                    ovPartX[p] = (ovRandom.NextDouble() * 0.6) - 0.3;
                    ovPartY[p] = (ovRandom.NextDouble() * 0.6) - 0.3;
                }

                var x = cx + (ovPartX[p] * width * 0.5);
                var y = cy + (ovPartY[p] * height * 0.5);
                var norm = Math.Sqrt((ovPartX[p] * ovPartX[p]) + (ovPartY[p] * ovPartY[p])) + 1e-6;
                var len = Math.Max(1.2, tail * ovPartV[p]);
                var a = pbase + (2 * p);
                px[a] = (float)x;
                py[a] = (float)y;
                px[a + 1] = (float)(x - (ovPartX[p] / norm * len));
                py[a + 1] = (float)(y - (ovPartY[p] / norm * len));
                var c = (int)Math.Min(255, 120 + (120 * ovPartV[p]));
                pc[a] = (c << 16) | (c << 8) | c;
                pc[a + 1] = pc[a];
                Line(a, a + 1, 400);
            }

            FlushLines();

            Glow(red, glowR);
            Glow(green, glowG);
            Glow(blue, glowB);
            ComposeOval();

            bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
            dc.DrawImage(bitmap, new Rect(0, 0, size.Width, size.Height));
        }

        private static int Pack(double r, double g, double b)
        {
            var ir = (int)Math.Max(0, Math.Min(255, r * 255));
            var ig = (int)Math.Max(0, Math.Min(255, g * 255));
            var ib = (int)Math.Max(0, Math.Min(255, b * 255));
            return (ir << 16) | (ig << 8) | ib;
        }

        // Triangulated wireframe of one layer: across, down and one diagonal per cell.
        private void OvalMesh(int offset, int strength)
        {
            for (var i = 0; i < OvalGrid; i++)
            {
                for (var j = 0; j < OvalGrid; j++)
                {
                    var a = offset + (i * OvalGrid) + j;
                    if (j < OvalGrid - 1)
                    {
                        Line(a, a + 1, strength);
                    }

                    if (i < OvalGrid - 1)
                    {
                        Line(a, a + OvalGrid, strength);
                        if (j < OvalGrid - 1)
                        {
                            Line(a, a + OvalGrid + 1, strength);
                        }
                    }
                }
            }
        }

        private static void BlurOvalGrid(float[] data, float[] temp, double sigma)
        {
            const int radius = 5;
            var kernel = new float[(radius * 2) + 1];
            float total = 0;
            for (var i = -radius; i <= radius; i++)
            {
                kernel[i + radius] = (float)Math.Exp(-(i * i) / (2 * sigma * sigma));
                total += kernel[i + radius];
            }

            for (var i = 0; i < kernel.Length; i++)
            {
                kernel[i] /= total;
            }

            var n = OvalGrid;
            for (var y = 0; y < n; y++)
            {
                for (var x = 0; x < n; x++)
                {
                    float sum = 0;
                    for (var k = -radius; k <= radius; k++)
                    {
                        var xx = Math.Max(0, Math.Min(n - 1, x + k));
                        sum += data[(y * n) + xx] * kernel[k + radius];
                    }

                    temp[(y * n) + x] = sum;
                }
            }

            for (var y = 0; y < n; y++)
            {
                for (var x = 0; x < n; x++)
                {
                    float sum = 0;
                    for (var k = -radius; k <= radius; k++)
                    {
                        var yy = Math.Max(0, Math.Min(n - 1, y + k));
                        sum += temp[(yy * n) + x] * kernel[k + radius];
                    }

                    data[(y * n) + x] = sum;
                }
            }
        }

        // Lines + glow through a soft tone curve, over a dark navy background with a vignette.
        private void ComposeOval()
        {
            var w = width;
            var h = height;
            if (ovBg == null || ovBgWidth != w || ovBgHeight != h)
            {
                ovBgWidth = w;
                ovBgHeight = h;
                ovBg = new int[w * h];
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        var dx = (x - (w / 2.0)) / (w * 0.7);
                        var dy = (y - (h / 2.0)) / (h * 0.8);
                        var v = Math.Max(0, 1 - (0.55 * ((dx * dx) + (dy * dy))));
                        ovBg[(y * w) + x] = ((int)(20 * v) << 16) | ((int)(34 * v) << 8) | (int)(52 * v);
                    }
                }
            }

            var gw = w / 2;
            var gh = h / 2;
            var top = ovTone.Length - 1;
            Parallel.For(0, h, y =>
            {
                var row = y * w;
                var glowRow = Math.Min(gh - 1, y >> 1) * gw;
                for (var x = 0; x < w; x++)
                {
                    var g = glowRow + Math.Min(gw - 1, x >> 1);
                    var bg = ovBg[row + x];
                    var lr = ((red[row + x] * 9) / 10) + glowR[g];
                    var lgr = ((green[row + x] * 9) / 10) + glowG[g];
                    var lb = ((blue[row + x] * 9) / 10) + glowB[g];

                    // Colour-preserving tone curve: scale every channel by the curve of the
                    // brightest one (keeps the hue when the bass piles light up), mixed 65/35 with
                    // the per-channel curve so highlights still glow a little toward white.
                    var m = Math.Max(lr, Math.Max(lgr, lb));
                    int r = 0, gr = 0, b = 0;
                    if (m > 0)
                    {
                        var tm = ovTone[Math.Min(top, m)];
                        r = ((ovTone[Math.Min(top, lr)] * 35) + ((lr * tm / m) * 65)) / 100;
                        gr = ((ovTone[Math.Min(top, lgr)] * 35) + ((lgr * tm / m) * 65)) / 100;
                        b = ((ovTone[Math.Min(top, lb)] * 35) + ((lb * tm / m) * 65)) / 100;
                    }

                    r += (bg >> 16) & 0xFF;
                    gr += (bg >> 8) & 0xFF;
                    b += bg & 0xFF;
                    pixels[row + x] = (255 << 24) | (Math.Min(255, r) << 16) | (Math.Min(255, gr) << 8) | Math.Min(255, b);
                }
            });
        }

        private void Line(int a, int b, int strength)
        {
            if (lineCount == lineA.Length)
            {
                var size = Math.Max(1024, lineA.Length * 2);
                Array.Resize(ref lineA, size);
                Array.Resize(ref lineB, size);
                Array.Resize(ref lineS, size);
            }

            lineA[lineCount] = a;
            lineB[lineCount] = b;
            lineS[lineCount] = strength;
            lineCount++;
        }

        private void FlushLines()
        {
            var strips = Math.Max(1, Environment.ProcessorCount * 4);
            var stripHeight = (height + strips - 1) / strips;
            Parallel.For(0, strips, strip =>
            {
                var minY = strip * stripHeight;
                var maxY = Math.Min(height, minY + stripHeight);
                if (minY >= maxY)
                {
                    return;
                }

                threadMinY = minY;
                threadMaxY = maxY;
                for (var i = 0; i < lineCount; i++)
                {
                    var a = lineA[i];
                    var b = lineB[i];
                    var ya = py[a];
                    var yb = py[b];
                    if ((ya < minY - 1 && yb < minY - 1) || (ya >= maxY && yb >= maxY))
                    {
                        continue;
                    }

                    DrawQueued(a, b, lineS[i]);
                }
            });

            lineCount = 0;
        }

        private void DrawQueued(int a, int b, int strength)
        {
            var ca = pc[a];
            var cb = pc[b];
            var r = ((((ca >> 16) & 0xFF) + ((cb >> 16) & 0xFF)) * strength) >> 9;
            var g = ((((ca >> 8) & 0xFF) + ((cb >> 8) & 0xFF)) * strength) >> 9;
            var bl = (((ca & 0xFF) + (cb & 0xFF)) * strength) >> 9;
            DrawLine(px[a], py[a], px[b], py[b], r, g, bl);
        }

        private void EnsureBuffers(Size size)
        {
            // Spiral renders at full resolution so its fine walls stay crisp.
            var maxWidth = Busy ? (Style == 2 ? 1280 : 900) : (Style == 2 ? 1920 : MaxRenderWidth);
            var scale = Math.Min(1.0, maxWidth / Math.Max(1.0, size.Width));
            var w = Math.Max(16, (int)(size.Width * scale));
            var h = Math.Max(16, (int)(size.Height * scale));
            if (bitmap != null && w == width && h == height)
            {
                return;
            }

            width = w;
            height = h;
            red = new int[w * h];
            green = new int[w * h];
            blue = new int[w * h];
            pixels = new int[w * h];
            var glowSize = (w / 2) * (h / 2);
            glowR = new int[glowSize];
            glowG = new int[glowSize];
            glowB = new int[glowSize];
            temp = new int[glowSize];
            bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
        }

        // Xiaolin Wu anti-aliased line, additive into the three colour buffers.
        private void DrawLine(float x0, float y0, float x1, float y1, int cr, int cg, int cb)
        {
            var w = width;
            var h = height;
            if ((x0 < 0 && x1 < 0) || (y0 < 0 && y1 < 0) || (x0 >= w && x1 >= w) || (y0 >= h && y1 >= h))
            {
                return;
            }

            var dx = x1 - x0;
            var dy = y1 - y0;
            if (Math.Abs(dx) > w * 2 || Math.Abs(dy) > h * 2)
            {
                return;
            }

            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                if (x1 < x0)
                {
                    var tx = x0; x0 = x1; x1 = tx;
                    var ty = y0; y0 = y1; y1 = ty;
                }

                var gradient = Math.Abs(dx) < 0.0001f ? 0 : (y1 - y0) / (x1 - x0);
                var start = Math.Max(0, (int)Math.Ceiling(x0));
                var end = Math.Min(w - 1, (int)Math.Floor(x1));
                // Only the part of the line that crosses this core's strip of rows.
                if (Math.Abs(gradient) > 0.0001f)
                {
                    var xa = x0 + ((threadMinY - 2 - y0) / gradient);
                    var xb = x0 + ((threadMaxY + 1 - y0) / gradient);
                    start = Math.Max(start, (int)Math.Floor(Math.Min(xa, xb)));
                    end = Math.Min(end, (int)Math.Ceiling(Math.Max(xa, xb)));
                }

                var yy = y0 + (gradient * (start - x0));
                for (var x = start; x <= end; x++, yy += gradient)
                {
                    var iy = (int)Math.Floor(yy);
                    var f = yy - iy;
                    Plot(x, iy, 1 - f, cr, cg, cb);
                    Plot(x, iy + 1, f, cr, cg, cb);
                }
            }
            else
            {
                if (y1 < y0)
                {
                    var tx = x0; x0 = x1; x1 = tx;
                    var ty = y0; y0 = y1; y1 = ty;
                }

                var gradient = (x1 - x0) / (y1 - y0);
                var start = Math.Max(threadMinY, (int)Math.Ceiling(y0));
                var end = Math.Min(threadMaxY - 1, (int)Math.Floor(y1));
                var xx = x0 + (gradient * (start - y0));
                for (var y = start; y <= end; y++, xx += gradient)
                {
                    var ix = (int)Math.Floor(xx);
                    var f = xx - ix;
                    Plot(ix, y, 1 - f, cr, cg, cb);
                    Plot(ix + 1, y, f, cr, cg, cb);
                }
            }
        }

        private void Plot(int x, int y, float coverage, int cr, int cg, int cb)
        {
            if (x < 0 || y < threadMinY || x >= width || y >= threadMaxY)
            {
                return;
            }

            var p = (y * width) + x;
            red[p] += (int)(cr * coverage);
            green[p] += (int)(cg * coverage);
            blue[p] += (int)(cb * coverage);
        }

        private void Glow(int[] source, int[] glow)
        {
            var w = width;
            var gw = width / 2;
            var gh = height / 2;
            Parallel.For(0, gh, gy =>
            {
                var s = gy * 2 * w;
                var target = gy * gw;
                for (var gx = 0; gx < gw; gx++)
                {
                    var i = s + (gx * 2);
                    glow[target + gx] = (Math.Min(255, source[i]) + Math.Min(255, source[i + 1]) +
                                         Math.Min(255, source[i + w]) + Math.Min(255, source[i + w + 1])) >> 2;
                }
            });

            Blur(glow, temp, gw, gh, true);
            Blur(temp, glow, gw, gh, false);
            Blur(glow, temp, gw, gh, true);
            Blur(temp, glow, gw, gh, false);
        }

        private static void Blur(int[] source, int[] target, int gw, int gh, bool horizontal)
        {
            const int radius = 4;
            const int span = (radius * 2) + 1;
            if (horizontal)
            {
                Parallel.For(0, gh, y =>
                {
                    var row = y * gw;
                    var sum = 0;
                    for (var x = -radius; x <= radius; x++)
                    {
                        sum += source[row + Math.Max(0, Math.Min(gw - 1, x))];
                    }

                    for (var x = 0; x < gw; x++)
                    {
                        target[row + x] = sum / span;
                        sum += source[row + Math.Min(gw - 1, x + radius + 1)] - source[row + Math.Max(0, x - radius)];
                    }
                });
            }
            else
            {
                Parallel.For(0, gw, x =>
                {
                    var sum = 0;
                    for (var y = -radius; y <= radius; y++)
                    {
                        sum += source[(Math.Max(0, Math.Min(gh - 1, y)) * gw) + x];
                    }

                    for (var y = 0; y < gh; y++)
                    {
                        target[(y * gw) + x] = sum / span;
                        sum += source[(Math.Min(gh - 1, y + radius + 1) * gw) + x] - source[(Math.Max(0, y - radius) * gw) + x];
                    }
                });
            }
        }

        private void Compose()
        {
            var w = width;
            var gw = width / 2;
            var gh = height / 2;
            Parallel.For(0, height, y =>
            {
                var row = y * w;
                var glowRow = Math.Min(gh - 1, y >> 1) * gw;
                for (var x = 0; x < w; x++)
                {
                    var g = glowRow + Math.Min(gw - 1, x >> 1);
                    var r = Math.Min(255, red[row + x] + ((glowR[g] * 3) >> 1));
                    var gr = Math.Min(255, green[row + x] + ((glowG[g] * 3) >> 1));
                    var b = Math.Min(255, blue[row + x] + ((glowB[g] * 3) >> 1));
                    var a = Math.Max(r, Math.Max(gr, b));
                    pixels[row + x] = a == 0 ? 0 : (a << 24) | (r << 16) | (gr << 8) | b;
                }
            });
        }
    }

    /// <summary>
    /// "Geometric": port of nixonyh/UnityAudioVisualizer (sample scene settings). A glowing
    /// geodesic sphere whose triangles each listen to their own slice of 40 Hz - 16 kHz (mel
    /// spaced, shuffled at random over the surface) and spring out along their normals; low
    /// notes fling a few plates far out while vocals and highs keep the rest moving. Particles stream off the moving plates (cyan -> blue -> magenta over
    /// their life) and the sphere slowly tumbles. Software-rendered across all cores.
    /// </summary>
    internal sealed class GeometricEffect : VisualEffect
    {
        // Mesh + spring (AudioMeshVisualizer: power 1.1, scale 3, velocityMultiplier 0.8, 50 Hz).
        private const int Subdivisions = 2;            // 320 triangles, as in the demo picture
        private const double SpringStep = 0.02;
        private const double Power = 1.1;
        private const double Scale = 3.0;
        private const double VelocityMultiplier = 0.8;

        // Camera.
        private const double CameraDistance = 2.9;
        private const double FieldOfViewDegrees = 60;

        // Particles (VFX graph: lifetime 1-3 s, drag 1, turbulence 0.05).
        private const int Capacity = 40000;
        private const double SpawnRate = 20000;
        private const double PassiveRate = 2500;     // anywhere on the sphere, drifting outward
        private const double PassiveBrightness = 0.5;
        private const double InwardRate = 13000;     // off moving plates, flying inward
        private const double InwardBrightness = 0.7;

        private static readonly double[] Light = Normalize(-0.4, 0.6, -0.7);

        private const double LowHz = 40;
        private const double HighHz = 16000;
        private static readonly double MelLow = 2595 * Math.Log10(1 + (LowHz / 700));
        private static readonly double MelHigh = 2595 * Math.Log10(1 + (HighHz / 700));
        private const double DimpleDepth = 0.15;   // x edge length
        private double[] mx, my, mz;          // direction each piece moves (its big plate's normal)
        private double[] melLo, melHi;        // each piece's frequency slice (mel)

        private int count;
        private double[] bandLow, bandHigh;   // each triangle's slice, in spectrum bins
        private float bandBinHz;

        // Each piece also tracks its own slice's loud peak and quiet floor (log10 units) for a
        // gentle lift: own = max(Unity push, Lift * level in own range). Peaks stay raw (Unity
        // push); pieces around a peak are dragged up by a share of it instead:
        // target = max(own, Drag1 * highest touching piece, Drag2 * highest piece one ring out).
        private const double Lift = 0.2;
        private const double Drag1 = 0.5;
        private const double Drag2 = 0.25;
        private double[] levelPeak, levelFloor, ownTarget;
        private int[] ring1Start, ring1, ring2Start, ring2;
        private double[] tx, ty, tz;       // 3 vertices per triangle (object space, radius 1)
        private double[] nx, ny, nz;       // outward face normal
        private double[] prevBand, bandVelocity, disp, dispStep;
        private double stepAccumulator;
        private double yaw, pitch;

        // Per-frame world positions.
        private double[] wx, wy, wz, wnx, wny, wnz, cz, cumulative;
        private float[] sx, sy;
        private int[] order;
        private int frontCount;
        private int[] fillColour;

        private readonly double[] ppx = new double[Capacity], ppy = new double[Capacity], ppz = new double[Capacity];
        private readonly double[] pvx = new double[Capacity], pvy = new double[Capacity], pvz = new double[Capacity];
        private readonly double[] page = new double[Capacity], plife = new double[Capacity];
        private readonly bool[] alive = new bool[Capacity];
        private readonly bool[] passive = new bool[Capacity];
        private double passiveAccumulator;
        private readonly float[] lx0 = new float[Capacity], ly0 = new float[Capacity], lx1 = new float[Capacity], ly1 = new float[Capacity];
        private readonly int[] lr = new int[Capacity], lg = new int[Capacity], lb = new int[Capacity];
        private double spawnAccumulator;
        private double clock;
        private readonly Random random = new Random(3);
        private readonly int[] freeSlots = new int[Capacity];

        // Buffers (fixed point: 256 = 1.0, may go above for bright wires).
        private int width, height;
        private int[] sphR, sphG, sphB, parR, parG, parB;
        private int[] g1R, g1G, g1B, g2R, g2G, g2B, tmp1, tmp2;
        private int[] pixels;
        private int[] tone;
        private WriteableBitmap bitmap;
        private int[] stripStart, stripItems, stripCount;

        public override string Name
        {
            get { return "Geometric"; }
        }

        private static double[] Normalize(double x, double y, double z)
        {
            var l = Math.Sqrt((x * x) + (y * y) + (z * z));
            return new[] { x / l, y / l, z / l };
        }

        private void BuildMesh()
        {
            var t = (1 + Math.Sqrt(5)) / 2;
            var verts = new List<double[]>
            {
                Normalize(-1, t, 0), Normalize(1, t, 0), Normalize(-1, -t, 0), Normalize(1, -t, 0),
                Normalize(0, -1, t), Normalize(0, 1, t), Normalize(0, -1, -t), Normalize(0, 1, -t),
                Normalize(t, 0, -1), Normalize(t, 0, 1), Normalize(-t, 0, -1), Normalize(-t, 0, 1)
            };
            var faces = new List<int[]>
            {
                new[] { 0, 11, 5 }, new[] { 0, 5, 1 }, new[] { 0, 1, 7 }, new[] { 0, 7, 10 }, new[] { 0, 10, 11 },
                new[] { 1, 5, 9 }, new[] { 5, 11, 4 }, new[] { 11, 10, 2 }, new[] { 10, 7, 6 }, new[] { 7, 1, 8 },
                new[] { 3, 9, 4 }, new[] { 3, 4, 2 }, new[] { 3, 2, 6 }, new[] { 3, 6, 8 }, new[] { 3, 8, 9 },
                new[] { 4, 9, 5 }, new[] { 2, 4, 11 }, new[] { 6, 2, 10 }, new[] { 8, 6, 7 }, new[] { 9, 8, 1 }
            };

            for (var level = 0; level < Subdivisions; level++)
            {
                var cache = new Dictionary<long, int>();
                Func<int, int, int> mid = (a, b) =>
                {
                    var key = ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
                    int index;
                    if (!cache.TryGetValue(key, out index))
                    {
                        var va = verts[a];
                        var vb = verts[b];
                        verts.Add(Normalize(va[0] + vb[0], va[1] + vb[1], va[2] + vb[2]));
                        index = verts.Count - 1;
                        cache[key] = index;
                    }

                    return index;
                };

                var next = new List<int[]>();
                foreach (var f in faces)
                {
                    var ab = mid(f[0], f[1]);
                    var bc = mid(f[1], f[2]);
                    var ca = mid(f[2], f[0]);
                    next.Add(new[] { f[0], ab, ca });
                    next.Add(new[] { f[1], bc, ab });
                    next.Add(new[] { f[2], ca, bc });
                    next.Add(new[] { ab, bc, ca });
                }

                faces = next;
            }

            // 320 big plates. The centre child of every group of 4 from the last subdivision (80
            // plates, spread evenly) is split into 3 pieces around a centre sunk slightly inward,
            // like the demo picture. Every piece moves on its own, along its big plate's normal.
            // Big plates are shuffled over the frequency slices; the 3 pieces of a split plate
            // share their plate's slice in neighbouring thirds (similar, not the same).
            var plates = faces.Count;
            var e0 = verts[faces[0][0]];
            var e1 = verts[faces[0][1]];
            var edge = Math.Sqrt(((e1[0] - e0[0]) * (e1[0] - e0[0])) + ((e1[1] - e0[1]) * (e1[1] - e0[1])) + ((e1[2] - e0[2]) * (e1[2] - e0[2])));
            var slot = new int[plates];
            for (var i = 0; i < plates; i++)
            {
                slot[i] = i;
            }

            var rng = new Random(11);
            for (var i = plates - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                var swap = slot[i];
                slot[i] = slot[j];
                slot[j] = swap;
            }

            var pieces = new List<double[]>();   // 9 coords + 3 move normal + mel lo/hi
            for (var p = 0; p < plates; p++)
            {
                var a = verts[faces[p][0]];
                var b = verts[faces[p][1]];
                var c = verts[faces[p][2]];
                var pn = Normalize(((b[1] - a[1]) * (c[2] - a[2])) - ((b[2] - a[2]) * (c[1] - a[1])),
                    ((b[2] - a[2]) * (c[0] - a[0])) - ((b[0] - a[0]) * (c[2] - a[2])),
                    ((b[0] - a[0]) * (c[1] - a[1])) - ((b[1] - a[1]) * (c[0] - a[0])));
                if ((pn[0] * (a[0] + b[0] + c[0])) + (pn[1] * (a[1] + b[1] + c[1])) + (pn[2] * (a[2] + b[2] + c[2])) < 0)
                {
                    pn[0] = -pn[0];
                    pn[1] = -pn[1];
                    pn[2] = -pn[2];
                }

                var m0 = MelLow + ((MelHigh - MelLow) * slot[p] / plates);
                var m1 = MelLow + ((MelHigh - MelLow) * (slot[p] + 1) / plates);
                if (p % 4 == 3)
                {
                    var centre = new[]
                    {
                        ((a[0] + b[0] + c[0]) / 3) - (pn[0] * DimpleDepth * edge),
                        ((a[1] + b[1] + c[1]) / 3) - (pn[1] * DimpleDepth * edge),
                        ((a[2] + b[2] + c[2]) / 3) - (pn[2] * DimpleDepth * edge)
                    };
                    var thirds = new[] { 0, 1, 2 };
                    for (var k = 2; k > 0; k--)
                    {
                        var j = rng.Next(k + 1);
                        var swap = thirds[k];
                        thirds[k] = thirds[j];
                        thirds[j] = swap;
                    }

                    var corners = new[] { a, b, c };
                    for (var k = 0; k < 3; k++)
                    {
                        var u = corners[k];
                        var v = corners[(k + 1) % 3];
                        pieces.Add(new[]
                        {
                            u[0], u[1], u[2], v[0], v[1], v[2], centre[0], centre[1], centre[2],
                            pn[0], pn[1], pn[2],
                            m0 + ((m1 - m0) * thirds[k] / 3), m0 + ((m1 - m0) * (thirds[k] + 1) / 3)
                        });
                    }
                }
                else
                {
                    pieces.Add(new[] { a[0], a[1], a[2], b[0], b[1], b[2], c[0], c[1], c[2], pn[0], pn[1], pn[2], m0, m1 });
                }
            }

            count = pieces.Count;
            tx = new double[count * 3];
            ty = new double[count * 3];
            tz = new double[count * 3];
            nx = new double[count];
            ny = new double[count];
            nz = new double[count];
            mx = new double[count];
            my = new double[count];
            mz = new double[count];
            melLo = new double[count];
            melHi = new double[count];
            for (var i = 0; i < count; i++)
            {
                var q = pieces[i];
                for (var k = 0; k < 3; k++)
                {
                    tx[(i * 3) + k] = q[k * 3];
                    ty[(i * 3) + k] = q[(k * 3) + 1];
                    tz[(i * 3) + k] = q[(k * 3) + 2];
                }

                mx[i] = q[9];
                my[i] = q[10];
                mz[i] = q[11];
                melLo[i] = q[12];
                melHi[i] = q[13];

                // Facing / lighting normal of the piece itself (a split piece tilts into its dent).
                var ux = tx[(i * 3) + 1] - tx[i * 3];
                var uy = ty[(i * 3) + 1] - ty[i * 3];
                var uz = tz[(i * 3) + 1] - tz[i * 3];
                var vx = tx[(i * 3) + 2] - tx[i * 3];
                var vy = ty[(i * 3) + 2] - ty[i * 3];
                var vz = tz[(i * 3) + 2] - tz[i * 3];
                var n = Normalize((uy * vz) - (uz * vy), (uz * vx) - (ux * vz), (ux * vy) - (uy * vx));
                var sign = (n[0] * mx[i]) + (n[1] * my[i]) + (n[2] * mz[i]) < 0 ? -1 : 1;
                nx[i] = n[0] * sign;
                ny[i] = n[1] * sign;
                nz[i] = n[2] * sign;
            }

            BuildNeighbours();
            ownTarget = new double[count];
            levelPeak = new double[count];
            levelFloor = new double[count];
            for (var i = 0; i < count; i++)
            {
                levelPeak[i] = -7;
                levelFloor[i] = -2;
            }

            prevBand = new double[count];
            bandVelocity = new double[count];
            disp = new double[count];
            dispStep = new double[count];
            wx = new double[count * 3];
            wy = new double[count * 3];
            wz = new double[count * 3];
            wnx = new double[count];
            wny = new double[count];
            wnz = new double[count];
            cz = new double[count];
            cumulative = new double[count];
            sx = new float[count * 3];
            sy = new float[count * 3];
            order = new int[count];
            fillColour = new int[count * 3];
            for (var i = 0; i < Capacity; i++)
            {
                page[i] = 1;
                plife[i] = 1;
            }

            tone = new int[8192];
            for (var v = 0; v < tone.Length; v++)
            {
                tone[v] = (int)(255 * (1 - Math.Exp(-(v / 256.0) * 1.1)));
            }
        }

        public override void Render(DrawingContext dc, Size size, AudioFrame audio, double time, double delta)
        {
            if (tx == null)
            {
                BuildMesh();
            }

            clock += delta;

            // ---- spring, stepped at a fixed 50 Hz like Unity's FixedUpdate ----
            stepAccumulator += delta;
            var steps = 0;
            while (stepAccumulator >= SpringStep && steps < 10)
            {
                stepAccumulator -= SpringStep;
                steps++;
                Array.Copy(prevBand, dispStep, count);
                EnsureBandSlices(audio.SpectrumBinHz);
                var peakDecay = Math.Exp(-SpringStep / 3.0);
                var floorRise = 1 - Math.Exp(-SpringStep / 1.5);
                for (var i = 0; i < count; i++)
                {
                    var v = SliceLevel(audio.Spectrum, bandLow[i], bandHigh[i]);
                    var l = Math.Log10(v + 1e-7);
                    levelPeak[i] = Math.Max(l, levelFloor[i] + ((levelPeak[i] - levelFloor[i]) * peakDecay));
                    levelFloor[i] = l < levelFloor[i] ? l : levelFloor[i] + ((l - levelFloor[i]) * floorRise);
                    var within = (l - levelFloor[i]) / Math.Max(levelPeak[i] - levelFloor[i], 0.6);
                    var level = Math.Pow(Math.Max(0, Math.Min(1, (within - 0.25) / 0.75)), 1.3);
                    ownTarget[i] = Math.Max(Math.Pow(Math.Sqrt(v), Power) * Scale, Lift * level);
                }

                for (var i = 0; i < count; i++)
                {
                    double near1 = 0, near2 = 0;
                    for (var k = ring1Start[i]; k < ring1Start[i + 1]; k++)
                    {
                        near1 = Math.Max(near1, ownTarget[ring1[k]]);
                    }

                    for (var k = ring2Start[i]; k < ring2Start[i + 1]; k++)
                    {
                        near2 = Math.Max(near2, ownTarget[ring2[k]]);
                    }

                    var band = Math.Max(ownTarget[i], Math.Max(Drag1 * near1, Drag2 * near2));
                    bandVelocity[i] += band - prevBand[i];
                    var magnitude = bandVelocity[i] * SpringStep;
                    prevBand[i] += magnitude;
                    bandVelocity[i] *= VelocityMultiplier;
                }
            }

            if (stepAccumulator > SpringStep)
            {
                stepAccumulator = 0;
            }

            // Draw between the last two steps so motion is smooth at any refresh rate.
            var alpha = stepAccumulator / SpringStep;
            for (var i = 0; i < count; i++)
            {
                disp[i] = dispStep[i] + ((prevBand[i] - dispStep[i]) * alpha);
            }

            // ---- slow tumble (idleVelocity 0.5, -0.5 with damping 0.9 -> about 5 degrees/s) ----
            yaw += 5 * Math.PI / 180 * delta;
            pitch -= 5 * Math.PI / 180 * delta;
            var ca = Math.Cos(yaw);
            var sa = Math.Sin(yaw);
            var cb = Math.Cos(pitch);
            var sb = Math.Sin(pitch);

            EnsureBuffers(size);
            var w = width;
            var h = height;
            var focal = (h / 2.0) / Math.Tan(FieldOfViewDegrees / 2 * Math.PI / 180);
            var centreX = w / 2.0;
            var centreY = h / 2.0;

            // ---- world positions, normals and screen positions ----
            for (var i = 0; i < count; i++)
            {
                var d = disp[i];
                Rotate(nx[i], ny[i], nz[i], ca, sa, cb, sb, out wnx[i], out wny[i], out wnz[i]);
                double sumZ = 0;
                for (var k = 0; k < 3; k++)
                {
                    var j = (i * 3) + k;
                    Rotate(tx[j] + (mx[i] * d), ty[j] + (my[i] * d), tz[j] + (mz[i] * d), ca, sa, cb, sb, out wx[j], out wy[j], out wz[j]);
                    var z = Math.Max(0.05, wz[j] + CameraDistance);
                    sx[j] = (float)(centreX + (wx[j] * focal / z));
                    sy[j] = (float)(centreY - (wy[j] * focal / z));
                    sumZ += wz[j];
                }

                cz[i] = sumZ / 3;
            }

            // Front faces only (opaque sphere, back faces culled), drawn far to near.
            frontCount = 0;
            for (var i = 0; i < count; i++)
            {
                var cxw = (wx[i * 3] + wx[(i * 3) + 1] + wx[(i * 3) + 2]) / 3;
                var cyw = (wy[i * 3] + wy[(i * 3) + 1] + wy[(i * 3) + 2]) / 3;
                if ((wnx[i] * cxw) + (wny[i] * cyw) + (wnz[i] * (cz[i] + CameraDistance)) < 0)
                {
                    order[frontCount++] = i;
                }

                var shade = 0.45 + (0.55 * Math.Max(0, (wnx[i] * Light[0]) + (wny[i] * Light[1]) + (wnz[i] * Light[2])));
                fillColour[i * 3] = 0;
                fillColour[(i * 3) + 1] = (int)(0.085 * shade * 256);
                fillColour[(i * 3) + 2] = (int)(0.12 * shade * 256);
            }

            Array.Sort(order, 0, frontCount, Comparer<int>.Create((a, b) => cz[b].CompareTo(cz[a])));

            UpdateParticles(delta, focal, centreX, centreY);

            DrawSphereAndParticles();
            BuildGlow();
            Compose();

            bitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
            dc.DrawImage(bitmap, new Rect(0, 0, size.Width, size.Height));
        }

        // Neighbours: pieces sharing a corner (ring 1), and their neighbours (ring 2).
        private void BuildNeighbours()
        {
            var byCorner = new Dictionary<string, List<int>>();
            for (var i = 0; i < count; i++)
            {
                for (var k = 0; k < 3; k++)
                {
                    var j = (i * 3) + k;
                    var key = Math.Round(tx[j], 5).ToString("R") + "," + Math.Round(ty[j], 5).ToString("R") + "," + Math.Round(tz[j], 5).ToString("R");
                    List<int> list;
                    if (!byCorner.TryGetValue(key, out list))
                    {
                        list = new List<int>();
                        byCorner[key] = list;
                    }

                    if (!list.Contains(i))
                    {
                        list.Add(i);
                    }
                }
            }

            var first = new HashSet<int>[count];
            for (var i = 0; i < count; i++)
            {
                first[i] = new HashSet<int>();
            }

            foreach (var list in byCorner.Values)
            {
                foreach (var a in list)
                {
                    foreach (var b in list)
                    {
                        if (a != b)
                        {
                            first[a].Add(b);
                        }
                    }
                }
            }

            var r1 = new List<int>();
            var r2 = new List<int>();
            ring1Start = new int[count + 1];
            ring2Start = new int[count + 1];
            for (var i = 0; i < count; i++)
            {
                ring1Start[i] = r1.Count;
                ring2Start[i] = r2.Count;
                r1.AddRange(first[i]);
                var second = new HashSet<int>();
                foreach (var j in first[i])
                {
                    second.UnionWith(first[j]);
                }

                second.ExceptWith(first[i]);
                second.Remove(i);
                r2.AddRange(second);
            }

            ring1Start[count] = r1.Count;
            ring2Start[count] = r2.Count;
            ring1 = r1.ToArray();
            ring2 = r2.ToArray();
        }

        // Mel-spaced slices from 40 Hz to 16 kHz (few for the bass, most for vocals and highs),
        // converted to spectrum bins.
        private void EnsureBandSlices(float binHz)
        {
            if (bandLow != null && Math.Abs(binHz - bandBinHz) < 0.01f)
            {
                return;
            }

            bandBinHz = Math.Max(1f, binHz);
            bandLow = new double[count];
            bandHigh = new double[count];
            for (var i = 0; i < count; i++)
            {
                bandLow[i] = 700 * (Math.Pow(10, melLo[i] / 2595) - 1) / bandBinHz;
                bandHigh[i] = 700 * (Math.Pow(10, melHi[i] / 2595) - 1) / bandBinHz;
            }
        }

        // Sum of the bins in a slice; a slice narrower than one bin reads between its two bins.
        private static double SliceLevel(float[] spectrum, double low, double high)
        {
            var last = spectrum.Length - 2;
            if (high - low < 1)
            {
                var c = (low + high) / 2;
                var i0 = Math.Max(0, Math.Min(last, (int)c));
                var t = c - i0;
                return Math.Max(0, (spectrum[i0] * (1 - t)) + (spectrum[i0 + 1] * t));
            }

            var from = Math.Max(0, (int)Math.Ceiling(low));
            var to = Math.Min(last + 1, (int)Math.Floor(high));
            double sum = 0;
            for (var i = from; i <= to; i++)
            {
                sum += Math.Max(0f, spectrum[i]);
            }

            return sum;
        }

        private static void Rotate(double x, double y, double z, double ca, double sa, double cb, double sb, out double ox, out double oy, out double oz)
        {
            // Ry(yaw) then Rx(pitch).
            var x1 = (ca * x) + (sa * z);
            var z1 = (-sa * x) + (ca * z);
            ox = x1;
            oy = (cb * y) - (sb * z1);
            oz = (sb * y) + (cb * z1);
        }

        private void UpdateParticles(double delta, double focal, double centreX, double centreY)
        {
            // Spawn: off plates moving outward right now (the faster, the more; these fly inward),
            // plus a few passive ones anywhere (these drift outward, dimmer).
            double total = 0;
            for (var i = 0; i < count; i++)
            {
                var outward = Math.Max(0, (prevBand[i] - dispStep[i]) / SpringStep);
                total += outward * Math.Sqrt(outward);
                cumulative[i] = total;
            }

            // Passive particles: a low fixed rate. The rest of the budget only spawns off plates
            // that are moving (nothing extra when the sphere is still).
            passiveAccumulator += PassiveRate * delta;
            var passiveSpawn = (int)passiveAccumulator;
            passiveAccumulator -= passiveSpawn;
            spawnAccumulator += InwardRate * delta;
            var activeSpawn = (int)spawnAccumulator;
            spawnAccumulator -= activeSpawn;
            if (total <= 1e-6)
            {
                activeSpawn = 0;
            }

            var spawn = passiveSpawn + activeSpawn;
            var freeCount = 0;
            for (var i = 0; i < Capacity && freeCount < spawn; i++)
            {
                if (!alive[i])
                {
                    freeSlots[freeCount++] = i;
                }
            }

            for (var n = 0; n < freeCount; n++)
            {
                var slot = freeSlots[n];

                int tri;
                var fromMovingPlate = n >= passiveSpawn && total > 1e-6;
                if (fromMovingPlate)
                {
                    var target = random.NextDouble() * total;
                    var lo = 0;
                    var hi = count - 1;
                    while (lo < hi)
                    {
                        var m = (lo + hi) / 2;
                        if (cumulative[m] < target) { lo = m + 1; } else { hi = m; }
                    }

                    tri = lo;
                }
                else
                {
                    tri = random.Next(count);
                }

                var u = random.NextDouble();
                var v = random.NextDouble();
                if (u + v > 1)
                {
                    u = 1 - u;
                    v = 1 - v;
                }

                var j = tri * 3;
                ppx[slot] = wx[j] + ((wx[j + 1] - wx[j]) * u) + ((wx[j + 2] - wx[j]) * v);
                ppy[slot] = wy[j] + ((wy[j + 1] - wy[j]) * u) + ((wy[j + 2] - wy[j]) * v);
                ppz[slot] = wz[j] + ((wz[j + 1] - wz[j]) * u) + ((wz[j + 2] - wz[j]) * v);
                var plateSpeed = Math.Max(0, Math.Min(8, (prevBand[tri] - dispStep[tri]) / SpringStep));
                var speed = (random.NextDouble() * 0.1) + 0.22 + (0.3 * plateSpeed);
                if (fromMovingPlate)
                {
                    // Particles from moving plates head inward, easing to a stop before the
                    // centre (with drag 1 a particle travels about its starting speed).
                    speed = -Math.Min(speed, 0.85 + disp[tri]);
                }

                pvx[slot] = wnx[tri] * speed;
                pvy[slot] = wny[tri] * speed;
                pvz[slot] = wnz[tri] * speed;
                passive[slot] = !fromMovingPlate;
                page[slot] = 0;
                plife[slot] = 1 + (random.NextDouble() * 2);
                alive[slot] = true;
            }

            // Move: light turbulence, drag 1. Then project each streak (hidden behind the sphere).
            var drag = Math.Exp(-delta);
            var t = clock;
            var silhouette = focal / Math.Sqrt((CameraDistance * CameraDistance) - 1) * 1.02;
            var sil2 = silhouette * silhouette;
            Parallel.For(0, 64, chunk =>
            {
                var from = chunk * Capacity / 64;
                var to = (chunk + 1) * Capacity / 64;
                for (var i = from; i < to; i++)
                {
                    lr[i] = 0;
                    if (!alive[i])
                    {
                        continue;
                    }

                    var x = ppx[i];
                    var y = ppy[i];
                    var z = ppz[i];
                    const double f = 1.5;
                    var ax = (Math.Sin((y * f * 2.1) + (t * 0.7)) + Math.Sin((z * f * 3.3) - (t * 0.5))) * 0.5;
                    var ay = (Math.Sin((z * f * 1.7) + (t * 0.6)) + Math.Sin((x * f * 2.9) + (t * 0.4))) * 0.5;
                    var az = (Math.Sin((x * f * 2.3) - (t * 0.8)) + Math.Sin((y * f * 3.1) + (t * 0.3))) * 0.5;
                    pvx[i] = (pvx[i] + (ax * 0.05 * delta * 6)) * drag;
                    pvy[i] = (pvy[i] + (ay * 0.05 * delta * 6)) * drag;
                    pvz[i] = (pvz[i] + (az * 0.05 * delta * 6)) * drag;
                    ppx[i] = x + (pvx[i] * delta);
                    ppy[i] = y + (pvy[i] * delta);
                    ppz[i] = z + (pvz[i] * delta);
                    page[i] += delta;
                    if (page[i] >= plife[i])
                    {
                        alive[i] = false;
                        continue;
                    }

                    var depth = Math.Max(0.05, ppz[i] + CameraDistance);
                    var hx = centreX + (ppx[i] * focal / depth);
                    var hy = centreY - (ppy[i] * focal / depth);
                    var ddx = hx - centreX;
                    var ddy = hy - centreY;
                    if (ppz[i] > 0 && (ddx * ddx) + (ddy * ddy) < sil2)
                    {
                        continue; // behind the sphere
                    }

                    var tailDepth = Math.Max(0.05, ppz[i] - (pvz[i] * 0.12) + CameraDistance);
                    lx0[i] = (float)hx;
                    ly0[i] = (float)hy;
                    lx1[i] = (float)(centreX + ((ppx[i] - (pvx[i] * 0.12)) * focal / tailDepth));
                    ly1[i] = (float)(centreY - ((ppy[i] - (pvy[i] * 0.12)) * focal / tailDepth));

                    // Colour over life: cyan -> blue -> magenta; quick fade in, slow fade out.
                    var life = page[i] / plife[i];
                    double r, g, b;
                    if (life < 0.5)
                    {
                        var k = life / 0.5;
                        r = 0;
                        g = 1 + ((0.23 - 1) * k);
                        b = 1;
                    }
                    else
                    {
                        var k = (life - 0.5) / 0.5;
                        r = 0.66 * k;
                        g = 0.23 * (1 - k);
                        b = 1;
                    }

                    var a = Math.Min(1, life * 12) * Math.Pow(1 - life, 0.25) * 1.4 * 256 * 0.8 * (passive[i] ? PassiveBrightness : InwardBrightness);
                    lr[i] = 1 + (int)(r * a);
                    lg[i] = (int)(g * a);
                    lb[i] = (int)(b * a);
                }
            });
        }

        private void EnsureBuffers(Size size)
        {
            var maxWidth = Busy ? 1280 : 1920;
            var scale = Math.Min(1.0, maxWidth / Math.Max(1.0, size.Width));
            var w = Math.Max(16, (int)(size.Width * scale));
            var h = Math.Max(16, (int)(size.Height * scale));
            if (bitmap != null && w == width && h == height)
            {
                return;
            }

            width = w;
            height = h;
            sphR = new int[w * h];
            sphG = new int[w * h];
            sphB = new int[w * h];
            parR = new int[w * h];
            parG = new int[w * h];
            parB = new int[w * h];
            pixels = new int[w * h];
            var half = (w / 2) * (h / 2);
            g1R = new int[half];
            g1G = new int[half];
            g1B = new int[half];
            tmp1 = new int[half];
            var quarter = (w / 4) * (h / 4);
            g2R = new int[quarter];
            g2G = new int[quarter];
            g2B = new int[quarter];
            tmp2 = new int[quarter];
            bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
            RenderOptions.SetBitmapScalingMode(bitmap, BitmapScalingMode.Linear);
        }

        // ---------------- drawing (each core owns a strip of rows) ----------------

        private void DrawSphereAndParticles()
        {
            var w = width;
            var h = height;
            var strips = Math.Max(1, Environment.ProcessorCount * 2);
            var stripHeight = (h + strips - 1) / strips;
            var lineWidth = 1.2 * w / 1280.0;
            var wireR = (int)(0.25 * 1.45 * 256);
            var wireG = (int)(1.0 * 1.45 * 256);
            var wireB = (int)(0.92 * 1.45 * 256);
            const int bgR = (int)(0.045 * 256), bgG = (int)(0.045 * 256), bgB = (int)(0.055 * 256);

            // Bucket visible particle streaks by the strips they touch.
            if (stripStart == null || stripStart.Length != strips + 1)
            {
                stripStart = new int[strips + 1];
                stripCount = new int[strips];
            }

            Array.Clear(stripCount, 0, strips);
            for (var i = 0; i < Capacity; i++)
            {
                if (lr[i] == 0)
                {
                    continue;
                }

                var s0 = Math.Max(0, Math.Min(strips - 1, (int)(Math.Min(ly0[i], ly1[i]) - 1) / stripHeight));
                var s1 = Math.Max(0, Math.Min(strips - 1, (int)(Math.Max(ly0[i], ly1[i]) + 1) / stripHeight));
                for (var s = s0; s <= s1; s++)
                {
                    stripCount[s]++;
                }
            }

            stripStart[0] = 0;
            for (var s = 0; s < strips; s++)
            {
                stripStart[s + 1] = stripStart[s] + stripCount[s];
            }

            if (stripItems == null || stripItems.Length < stripStart[strips])
            {
                stripItems = new int[Math.Max(1024, stripStart[strips] * 2)];
            }

            Array.Clear(stripCount, 0, strips);
            for (var i = 0; i < Capacity; i++)
            {
                if (lr[i] == 0)
                {
                    continue;
                }

                var s0 = Math.Max(0, Math.Min(strips - 1, (int)(Math.Min(ly0[i], ly1[i]) - 1) / stripHeight));
                var s1 = Math.Max(0, Math.Min(strips - 1, (int)(Math.Max(ly0[i], ly1[i]) + 1) / stripHeight));
                for (var s = s0; s <= s1; s++)
                {
                    stripItems[stripStart[s] + stripCount[s]++] = i;
                }
            }

            Parallel.For(0, strips, strip =>
            {
                var minY = strip * stripHeight;
                var maxY = Math.Min(h, minY + stripHeight);
                if (minY >= maxY)
                {
                    return;
                }

                for (var y = minY; y < maxY; y++)
                {
                    var row = y * w;
                    for (var x = 0; x < w; x++)
                    {
                        sphR[row + x] = bgR;
                        sphG[row + x] = bgG;
                        sphB[row + x] = bgB;
                        parR[row + x] = 0;
                        parG[row + x] = 0;
                        parB[row + x] = 0;
                    }
                }

                // Sphere: far to near, each plate filled then outlined (opaque, so near plates cover far ones).
                for (var o = 0; o < frontCount; o++)
                {
                    var i = order[o];
                    var j = i * 3;
                    FillTriangle(sx[j], sy[j], sx[j + 1], sy[j + 1], sx[j + 2], sy[j + 2],
                        fillColour[j], fillColour[j + 1], fillColour[j + 2], minY, maxY);
                    for (var k = 0; k < 3; k++)
                    {
                        var a = j + k;
                        var b = j + ((k + 1) % 3);
                        WireLine(sx[a], sy[a], sx[b], sy[b], lineWidth, wireR, wireG, wireB, minY, maxY);
                    }
                }

                // Particle streaks, additive.
                for (var n = stripStart[strip]; n < stripStart[strip + 1]; n++)
                {
                    var i = stripItems[n];
                    AddLine(lx0[i], ly0[i], lx1[i], ly1[i], lr[i] - 1, lg[i], lb[i], minY, maxY);
                }
            });
        }

        private void FillTriangle(float x0, float y0, float x1, float y1, float x2, float y2, int r, int g, int b, int minY, int maxY)
        {
            var top = Math.Max(minY, (int)Math.Ceiling(Math.Min(y0, Math.Min(y1, y2)) - 0.5));
            var bottom = Math.Min(maxY - 1, (int)Math.Floor(Math.Max(y0, Math.Max(y1, y2)) - 0.5));
            var w = width;
            for (var y = top; y <= bottom; y++)
            {
                var yc = y + 0.5f;
                var left = float.MaxValue;
                var right = float.MinValue;
                EdgeSpan(x0, y0, x1, y1, yc, ref left, ref right);
                EdgeSpan(x1, y1, x2, y2, yc, ref left, ref right);
                EdgeSpan(x2, y2, x0, y0, yc, ref left, ref right);
                if (left > right)
                {
                    continue;
                }

                var xs = Math.Max(0, (int)Math.Ceiling(left - 0.5f));
                var xe = Math.Min(w - 1, (int)Math.Floor(right - 0.5f));
                var row = y * w;
                for (var x = xs; x <= xe; x++)
                {
                    sphR[row + x] = r;
                    sphG[row + x] = g;
                    sphB[row + x] = b;
                }
            }
        }

        private static void EdgeSpan(float xa, float ya, float xb, float yb, float y, ref float left, ref float right)
        {
            if ((y < ya && y < yb) || (y > ya && y > yb) || ya == yb)
            {
                return;
            }

            var x = xa + ((xb - xa) * (y - ya) / (yb - ya));
            if (x < left) { left = x; }
            if (x > right) { right = x; }
        }

        // Anti-aliased wire of a given width, blended over the plate (opaque look).
        private void WireLine(float x0, float y0, float x1, float y1, double lineWidth, int r, int g, int b, int minY, int maxY)
        {
            var w = width;
            var half = lineWidth / 2;
            var top = Math.Max(minY, (int)Math.Floor(Math.Min(y0, y1) - half - 1));
            var bottom = Math.Min(maxY - 1, (int)Math.Ceiling(Math.Max(y0, y1) + half + 1));
            if (top > bottom)
            {
                return;
            }

            double dx = x1 - x0;
            double dy = y1 - y0;
            var len2 = (dx * dx) + (dy * dy);
            if (len2 < 1e-6)
            {
                return;
            }

            var len = Math.Sqrt(len2);
            for (var y = top; y <= bottom; y++)
            {
                var yc = y + 0.5;
                double xs, xe;
                if (Math.Abs(dy) > 1e-3)
                {
                    var tt = (yc - y0) / dy;
                    var xAt = x0 + (dx * tt);
                    var spread = (half + 1) * len / Math.Abs(dy);
                    xs = Math.Max(Math.Min(x0, x1) - half - 1, xAt - spread);
                    xe = Math.Min(Math.Max(x0, x1) + half + 1, xAt + spread);
                }
                else
                {
                    xs = Math.Min(x0, x1) - half - 1;
                    xe = Math.Max(x0, x1) + half + 1;
                }

                var xa = Math.Max(0, (int)Math.Floor(xs));
                var xb = Math.Min(w - 1, (int)Math.Ceiling(xe));
                var row = y * w;
                for (var x = xa; x <= xb; x++)
                {
                    var px = x + 0.5 - x0;
                    var py = yc - y0;
                    var t = Math.Max(0, Math.Min(1, ((px * dx) + (py * dy)) / len2));
                    var ex = px - (dx * t);
                    var ey = py - (dy * t);
                    var dist = Math.Sqrt((ex * ex) + (ey * ey));
                    var cover = half + 0.5 - dist;
                    if (cover <= 0)
                    {
                        continue;
                    }

                    if (cover > 1)
                    {
                        cover = 1;
                    }

                    var p = row + x;
                    sphR[p] += (int)((r - sphR[p]) * cover);
                    sphG[p] += (int)((g - sphG[p]) * cover);
                    sphB[p] += (int)((b - sphB[p]) * cover);
                }
            }
        }

        // Xiaolin Wu line, additive, clipped to the strip's rows.
        private void AddLine(float x0, float y0, float x1, float y1, int cr, int cg, int cb, int minY, int maxY)
        {
            var w = width;
            var dx = x1 - x0;
            var dy = y1 - y0;
            if (Math.Abs(dx) < 1f && Math.Abs(dy) < 1f)
            {
                // A dot (moving toward the camera).
                var ix = (int)x0;
                var iy = (int)y0;
                if (ix >= 0 && ix < w && iy >= minY && iy < maxY)
                {
                    var p = (iy * w) + ix;
                    parR[p] += cr;
                    parG[p] += cg;
                    parB[p] += cb;
                }

                return;
            }

            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                if (x1 < x0)
                {
                    var t0 = x0; x0 = x1; x1 = t0;
                    var t1 = y0; y0 = y1; y1 = t1;
                }

                var gradient = (y1 - y0) / (x1 - x0);
                var xs = Math.Max(0, (int)Math.Ceiling(x0));
                var xe = Math.Min(w - 1, (int)Math.Floor(x1));
                var yy = y0 + (gradient * (xs - x0));
                for (var x = xs; x <= xe; x++, yy += gradient)
                {
                    var iy = (int)Math.Floor(yy);
                    var f = yy - iy;
                    if (iy >= minY && iy < maxY)
                    {
                        var p = (iy * w) + x;
                        parR[p] += (int)(cr * (1 - f));
                        parG[p] += (int)(cg * (1 - f));
                        parB[p] += (int)(cb * (1 - f));
                    }

                    if (iy + 1 >= minY && iy + 1 < maxY)
                    {
                        var p = ((iy + 1) * w) + x;
                        parR[p] += (int)(cr * f);
                        parG[p] += (int)(cg * f);
                        parB[p] += (int)(cb * f);
                    }
                }
            }
            else
            {
                if (y1 < y0)
                {
                    var t0 = x0; x0 = x1; x1 = t0;
                    var t1 = y0; y0 = y1; y1 = t1;
                }

                var gradient = (x1 - x0) / (y1 - y0);
                var ys = Math.Max(minY, (int)Math.Ceiling(y0));
                var ye = Math.Min(maxY - 1, (int)Math.Floor(y1));
                var xx = x0 + (gradient * (ys - y0));
                for (var y = ys; y <= ye; y++, xx += gradient)
                {
                    var ix = (int)Math.Floor(xx);
                    var f = xx - ix;
                    var row = y * w;
                    if (ix >= 0 && ix < w)
                    {
                        parR[row + ix] += (int)(cr * (1 - f));
                        parG[row + ix] += (int)(cg * (1 - f));
                        parB[row + ix] += (int)(cb * (1 - f));
                    }

                    if (ix + 1 >= 0 && ix + 1 < w)
                    {
                        parR[row + ix + 1] += (int)(cr * f);
                        parG[row + ix + 1] += (int)(cg * f);
                        parB[row + ix + 1] += (int)(cb * f);
                    }
                }
            }
        }

        // ---------------- bloom + tone curve ----------------

        private void BuildGlow()
        {
            Downsample(sphR, parR, g1R, 2);
            Downsample(sphG, parG, g1G, 2);
            Downsample(sphB, parB, g1B, 2);
            Downsample(sphR, parR, g2R, 4);
            Downsample(sphG, parG, g2G, 4);
            Downsample(sphB, parB, g2B, 4);
            var hw = width / 2;
            var hh = height / 2;
            var qw = width / 4;
            var qh = height / 4;
            foreach (var g in new[] { g1R, g1G, g1B })
            {
                BoxBlur(g, tmp1, hw, hh, 2);
            }

            foreach (var g in new[] { g2R, g2G, g2B })
            {
                BoxBlur(g, tmp2, qw, qh, 4);
            }
        }

        private void Downsample(int[] a, int[] b, int[] target, int factor)
        {
            var w = width;
            var tw = width / factor;
            var th = height / factor;
            var area = factor * factor;
            Parallel.For(0, th, gy =>
            {
                for (var gx = 0; gx < tw; gx++)
                {
                    var sum = 0;
                    for (var yy = 0; yy < factor; yy++)
                    {
                        var row = (((gy * factor) + yy) * w) + (gx * factor);
                        for (var xx = 0; xx < factor; xx++)
                        {
                            sum += a[row + xx] + b[row + xx];
                        }
                    }

                    target[(gy * tw) + gx] = sum / area;
                }
            });
        }

        // Two passes each way of a box blur (close to a gaussian).
        private static void BoxBlur(int[] data, int[] temp, int w, int h, int radius)
        {
            for (var pass = 0; pass < 2; pass++)
            {
                var span = (radius * 2) + 1;
                Parallel.For(0, h, y =>
                {
                    var row = y * w;
                    var sum = 0;
                    for (var x = -radius; x <= radius; x++)
                    {
                        sum += data[row + Math.Max(0, Math.Min(w - 1, x))];
                    }

                    for (var x = 0; x < w; x++)
                    {
                        temp[row + x] = sum / span;
                        sum += data[row + Math.Min(w - 1, x + radius + 1)] - data[row + Math.Max(0, x - radius)];
                    }
                });
                Parallel.For(0, w, x =>
                {
                    var sum = 0;
                    for (var y = -radius; y <= radius; y++)
                    {
                        sum += temp[(Math.Max(0, Math.Min(h - 1, y)) * w) + x];
                    }

                    for (var y = 0; y < h; y++)
                    {
                        data[(y * w) + x] = sum / span;
                        sum += temp[(Math.Min(h - 1, y + radius + 1) * w) + x] - temp[(Math.Max(0, y - radius) * w) + x];
                    }
                });
            }
        }

        private void Compose()
        {
            var w = width;
            var hw = width / 2;
            var hh = height / 2;
            var qw = width / 4;
            var qh = height / 4;
            var top = tone.Length - 1;
            Parallel.For(0, height, y =>
            {
                var row = y * w;
                var r1 = Math.Min(hh - 1, y >> 1) * hw;
                var r2 = Math.Min(qh - 1, y >> 2) * qw;
                for (var x = 0; x < w; x++)
                {
                    var p = row + x;
                    var a = r1 + Math.Min(hw - 1, x >> 1);
                    var b = r2 + Math.Min(qw - 1, x >> 2);
                    var r = sphR[p] + parR[p] + ((g1R[a] * 7) / 10) + ((g2R[b] * 45) / 100);
                    var g = sphG[p] + parG[p] + ((g1G[a] * 7) / 10) + ((g2G[b] * 45) / 100);
                    var bl = sphB[p] + parB[p] + ((g1B[a] * 7) / 10) + ((g2B[b] * 45) / 100);
                    pixels[p] = (255 << 24) | (tone[Math.Min(top, r)] << 16) | (tone[Math.Min(top, g)] << 8) | tone[Math.Min(top, bl)];
                }
            });
        }
    }

    internal sealed class MeshGridEffect : VisualEffect
    {
        private const int Columns = 161;
        private const int Rows = 110;
        private const double RowSpacing = 0.27;
        private const double NearDistance = 2.2;
        private const double Spread = 32.0;
        private const double BowlRise = 3.5;
        private const double SideLift = 1.6;
        private const double CameraHeight = 6.0;
        private const double PitchDegrees = 34;
        private const double SwayDegrees = 5;
        // One new row per display frame: the surface scrolls in step with the TV's refresh.
        private static double StepSeconds
        {
            get { return FramePeriod; }
        }

        private static readonly float[] ColumnJitter = BuildJitter(161);

        private static float[] BuildJitter(int count)
        {
            var random = new Random(7);
            var values = new float[count];
            for (var i = 0; i < count; i++)
            {
                values[i] = 0.82f + (float)(random.NextDouble() * 0.36);
            }

            return values;
        }
        private const double HeightScale = 2.6;
        private const int MaxRenderWidth = 1280;

        private static readonly Color NearColor = Color.FromRgb(0x5E, 0xE3, 0xE8);
        private static readonly Color MidColor = Color.FromRgb(0x4C, 0xF0, 0xC0);
        private static readonly Color FarColor = Color.FromRgb(0x3C, 0xFF, 0x8C);

        private readonly float[][] history = new float[Rows][];
        private readonly float[] spectrum = new float[Columns];
        private readonly float[] pointX = new float[Rows * Columns];
        private readonly float[] pointY = new float[Rows * Columns];
        private int newest;
        private int filled;
        private double scroll;

        // Software surface: lines are rasterised straight into a pixel buffer, so the cost per
        // frame stays flat no matter how tall or tangled the waves get (WPF geometry does not).
        private int bufferWidth;
        private int bufferHeight;
        private int glowWidth;
        private int glowHeight;
        private int[] intensity;
        private int[] glow;
        private int[] glowTemp;
        private int[] pixels;
        private int[] rowColor;
        private WriteableBitmap bitmap;

        public MeshGridEffect()
        {
            for (var r = 0; r < Rows; r++)
            {
                history[r] = new float[Columns];
            }
        }

        public override string Name
        {
            get { return "Mesh grid"; }
        }

        private float[] RowAt(int age)
        {
            return history[((newest - age) % Rows + Rows) % Rows];
        }

        private void SampleSpectrum(AudioFrame audio)
        {
            var half = (Columns - 1) / 2.0;
            var maxBand = AudioFrame.BandCount - 2;
            for (var c = 0; c < Columns; c++)
            {
                var fromCentre = Math.Abs(c - half) / half;
                var position = Math.Pow(fromCentre, 0.85) * maxBand;
                var i = (int)position;
                var t = (float)(position - i);
                var smooth = (audio.Bands[i] * (1 - t)) + (audio.Bands[i + 1] * t);

                // Detail: each line also follows its own higher band (mirrored so both halves
                // match), which breaks up the broad flat hills the bass makes in the centre.
                var mirror = (int)Math.Abs(c - half);
                var detailBand = 36 + ((mirror * 37) % (AudioFrame.BandCount - 40));
                var detail = audio.Bands[detailBand];
                var centreWeight = 1.0f - (float)Math.Min(1.0, fromCentre * 2.5);
                var mixed = (smooth * (0.78f - (0.18f * centreWeight))) + (detail * (0.22f + (0.18f * centreWeight)));

                // Soft ceiling so loud bass rounds off into peaks instead of flat plateaus.
                var shaped = (float)(1 - Math.Exp(-2.4 * mixed)) / 0.909f;
                spectrum[c] = Math.Min(1.1f, shaped * ColumnJitter[mirror % ColumnJitter.Length]);
            }
        }

        public override void Render(DrawingContext dc, Size size, AudioFrame audio, double time, double delta)
        {
            SampleSpectrum(audio);

            scroll += delta / StepSeconds;
            while (scroll >= 1 || filled == 0)
            {
                scroll = Math.Max(0, scroll - 1);
                newest = (newest + 1) % Rows;
                Array.Copy(spectrum, history[newest], Columns);
                filled = Math.Min(Rows, filled + 1);
            }

            var live = history[newest];
            for (var c = 0; c < Columns; c++)
            {
                live[c] = Math.Max(live[c], spectrum[c]);
            }

            EnsureBuffers(size);
            var width = bufferWidth;
            var height = bufferHeight;
            var focal = height * 0.9;
            var centreX = width / 2.0;
            var centreY = height * 0.47;

            var pitch = PitchDegrees * Math.PI / 180;
            var yaw = SwayDegrees * Math.PI / 180 * Math.Sin(time * 0.12);
            var cosPitch = Math.Cos(pitch);
            var sinPitch = Math.Sin(pitch);
            var cosYaw = Math.Cos(yaw);
            var sinYaw = Math.Sin(yaw);
            var cameraHeight = CameraHeight + (audio.Beat * 0.12) + (audio.Onset * 0.08);

            for (var r = 0; r < Rows; r++)
            {
                var z = NearDistance + ((r + scroll) * RowSpacing);
                var row = r < filled ? RowAt(r) : null;
                var distanceFade = 1.0 - (r / (double)Rows * 0.25);
                var depth = Math.Max(0, (z - NearDistance) / (Rows * RowSpacing));
                var bowl = BowlRise * depth * depth;
                for (var c = 0; c < Columns; c++)
                {
                    var across = (c / (double)(Columns - 1)) * 2 - 1;
                    var x = across * Spread;
                    var amplitude = row == null ? 0 : row[c];

                    // Concave surface: it curves up toward the back and a little at the sides.
                    var y = (Math.Pow(amplitude, 1.5) * HeightScale * distanceFade) + bowl + (SideLift * across * across);

                    var dy = y - cameraHeight;
                    var x1 = (x * cosYaw) - (z * sinYaw);
                    var z1 = (x * sinYaw) + (z * cosYaw);
                    var y2 = (dy * cosPitch) + (z1 * sinPitch);
                    var z2 = Math.Max(0.3, (-dy * sinPitch) + (z1 * cosPitch));
                    var index = (r * Columns) + c;
                    pointX[index] = (float)(centreX + (x1 * focal / z2));
                    pointY[index] = (float)(centreY - (y2 * focal / z2));
                }
            }

            Array.Clear(intensity, 0, intensity.Length);

            // Lines into the distance (bright) and every third cross line (faint).
            for (var c = 0; c < Columns; c++)
            {
                for (var r = 0; r < Rows - 1; r++)
                {
                    var a = (r * Columns) + c;
                    var b = a + Columns;
                    DrawLine(pointX[a], pointY[a], pointX[b], pointY[b], 210);
                }
            }

            for (var r = 0; r < Rows; r += 4)
            {
                for (var c = 0; c < Columns - 1; c++)
                {
                    var a = (r * Columns) + c;
                    DrawLine(pointX[a], pointY[a], pointX[a + 1], pointY[a + 1], 60);
                }
            }

            BuildGlow();
            Compose();

            bitmap.WritePixels(new Int32Rect(0, 0, bufferWidth, bufferHeight), pixels, bufferWidth * 4, 0);
            dc.DrawImage(bitmap, new Rect(0, 0, size.Width, size.Height));
        }

        private void EnsureBuffers(Size size)
        {
            var scale = Math.Min(1.0, (Busy ? 900 : MaxRenderWidth) / Math.Max(1.0, size.Width));
            var w = Math.Max(16, (int)(size.Width * scale));
            var h = Math.Max(16, (int)(size.Height * scale));
            if (bitmap != null && w == bufferWidth && h == bufferHeight)
            {
                return;
            }

            bufferWidth = w;
            bufferHeight = h;
            glowWidth = w / 2;
            glowHeight = h / 2;
            intensity = new int[w * h];
            pixels = new int[w * h];
            glow = new int[glowWidth * glowHeight];
            glowTemp = new int[glowWidth * glowHeight];
            bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
            RenderOptions.SetBitmapScalingMode(bitmap, BitmapScalingMode.Linear);

            // Colour per screen row: blue up close (bottom), green toward the horizon (top).
            rowColor = new int[h];
            var top = h * 0.12;
            for (var y = 0; y < h; y++)
            {
                var t = Math.Max(0, Math.Min(1, (h - y) / (double)(h - top)));
                Color color;
                if (t < 0.40)
                {
                    color = NearColor;
                }
                else if (t < 0.62)
                {
                    color = Lerp(NearColor, MidColor, (t - 0.40) / 0.22);
                }
                else if (t < 0.85)
                {
                    color = Lerp(MidColor, FarColor, (t - 0.62) / 0.23);
                }
                else
                {
                    color = FarColor;
                }

                rowColor[y] = (color.R << 16) | (color.G << 8) | color.B;
            }
        }

        // Xiaolin Wu anti-aliased line, additive into the intensity buffer.
        private void DrawLine(float x0, float y0, float x1, float y1, int strength)
        {
            var w = bufferWidth;
            var h = bufferHeight;
            if ((x0 < 0 && x1 < 0) || (y0 < 0 && y1 < 0) || (x0 >= w && x1 >= w) || (y0 >= h && y1 >= h))
            {
                return;
            }

            var dx = x1 - x0;
            var dy = y1 - y0;
            if (Math.Abs(dx) > w * 2 || Math.Abs(dy) > h * 2)
            {
                return;
            }

            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                if (x1 < x0)
                {
                    var tx = x0; x0 = x1; x1 = tx;
                    var ty = y0; y0 = y1; y1 = ty;
                }

                var gradient = Math.Abs(dx) < 0.0001f ? 0 : (y1 - y0) / (x1 - x0);
                var start = Math.Max(0, (int)Math.Ceiling(x0));
                var end = Math.Min(w - 1, (int)Math.Floor(x1));
                var yy = y0 + (gradient * (start - x0));
                for (var x = start; x <= end; x++, yy += gradient)
                {
                    var iy = (int)Math.Floor(yy);
                    var frac = yy - iy;
                    if (iy >= 0 && iy < h)
                    {
                        intensity[(iy * w) + x] += (int)(strength * (1 - frac));
                    }

                    if (iy + 1 >= 0 && iy + 1 < h)
                    {
                        intensity[((iy + 1) * w) + x] += (int)(strength * frac);
                    }
                }
            }
            else
            {
                if (y1 < y0)
                {
                    var tx = x0; x0 = x1; x1 = tx;
                    var ty = y0; y0 = y1; y1 = ty;
                }

                var gradient = (x1 - x0) / (y1 - y0);
                var start = Math.Max(0, (int)Math.Ceiling(y0));
                var end = Math.Min(h - 1, (int)Math.Floor(y1));
                var xx = x0 + (gradient * (start - y0));
                for (var y = start; y <= end; y++, xx += gradient)
                {
                    var ix = (int)Math.Floor(xx);
                    var frac = xx - ix;
                    var rowStart = y * w;
                    if (ix >= 0 && ix < w)
                    {
                        intensity[rowStart + ix] += (int)(strength * (1 - frac));
                    }

                    if (ix + 1 >= 0 && ix + 1 < w)
                    {
                        intensity[rowStart + ix + 1] += (int)(strength * frac);
                    }
                }
            }
        }

        private void BuildGlow()
        {
            var w = bufferWidth;
            var gw = glowWidth;
            var gh = glowHeight;

            // Half resolution copy.
            Parallel.For(0, gh, gy =>
            {
                var source = gy * 2 * w;
                var target = gy * gw;
                for (var gx = 0; gx < gw; gx++)
                {
                    var s = source + (gx * 2);
                    var sum = Math.Min(255, intensity[s]) + Math.Min(255, intensity[s + 1]) +
                              Math.Min(255, intensity[s + w]) + Math.Min(255, intensity[s + w + 1]);
                    glow[target + gx] = sum >> 2;
                }
            });

            // Two box-blur passes in each direction approximate a soft gaussian glow.
            BoxBlurHorizontal(glow, glowTemp, 4);
            BoxBlurVertical(glowTemp, glow, 4);
            BoxBlurHorizontal(glow, glowTemp, 4);
            BoxBlurVertical(glowTemp, glow, 4);
        }

        private void BoxBlurHorizontal(int[] source, int[] target, int radius)
        {
            var gw = glowWidth;
            var span = (radius * 2) + 1;
            Parallel.For(0, glowHeight, y =>
            {
                var row = y * gw;
                var sum = 0;
                for (var x = -radius; x <= radius; x++)
                {
                    sum += source[row + Math.Max(0, Math.Min(gw - 1, x))];
                }

                for (var x = 0; x < gw; x++)
                {
                    target[row + x] = sum / span;
                    sum += source[row + Math.Min(gw - 1, x + radius + 1)] - source[row + Math.Max(0, x - radius)];
                }
            });
        }

        private void BoxBlurVertical(int[] source, int[] target, int radius)
        {
            var gw = glowWidth;
            var gh = glowHeight;
            var span = (radius * 2) + 1;
            Parallel.For(0, gw, x =>
            {
                var sum = 0;
                for (var y = -radius; y <= radius; y++)
                {
                    sum += source[(Math.Max(0, Math.Min(gh - 1, y)) * gw) + x];
                }

                for (var y = 0; y < gh; y++)
                {
                    target[(y * gw) + x] = sum / span;
                    sum += source[(Math.Min(gh - 1, y + radius + 1) * gw) + x] - source[(Math.Max(0, y - radius) * gw) + x];
                }
            });
        }

        private void Compose()
        {
            var w = bufferWidth;
            var gw = glowWidth;
            var gh = glowHeight;
            Parallel.For(0, bufferHeight, y =>
            {
                var color = rowColor[y];
                var cr = (color >> 16) & 0xFF;
                var cg = (color >> 8) & 0xFF;
                var cb = color & 0xFF;
                var row = y * w;
                var glowRow = Math.Min(gh - 1, y >> 1) * gw;
                for (var x = 0; x < w; x++)
                {
                    var v = intensity[row + x] + ((glow[glowRow + Math.Min(gw - 1, x >> 1)] * 3) >> 1);
                    if (v <= 0)
                    {
                        pixels[row + x] = 0;
                        continue;
                    }

                    if (v > 255)
                    {
                        v = 255;
                    }

                    pixels[row + x] = (v << 24) | (((cr * v) / 255) << 16) | (((cg * v) / 255) << 8) | ((cb * v) / 255);
                }
            });
        }
    }

    /// <summary>
    /// A field of dots. Loudness travels outward from the centre in rings, and each
    /// direction around the centre listens to its own slice of the spectrum.
    /// </summary>
    internal sealed class DotGridEffect : VisualEffect
    {
        private const double Spacing = 36;
        private const int Shades = 24;
        private const int HistoryLength = 140;

        private readonly float[] ringHistory = new float[HistoryLength];
        private int head;
        private Brush[] shades;

        public override string Name
        {
            get { return "Dot grid"; }
        }

        public override void Render(DrawingContext dc, Size size, AudioFrame audio, double time, double delta)
        {
            if (shades == null)
            {
                shades = new Brush[Shades];
                for (var i = 0; i < Shades; i++)
                {
                    var t = i / (double)(Shades - 1);
                    var color = t < 0.6 ? Lerp(Color.FromArgb(70, 0x3A, 0x3F, 0x8F), Cyan, t / 0.6) : Lerp(Cyan, Ice, (t - 0.6) / 0.4);
                    shades[i] = Frozen(color);
                }
            }

            head = (head + 1) % HistoryLength;
            ringHistory[head] = Math.Min(1f, (audio.Bass * 0.45f) + (audio.Vocal * 0.45f) + (audio.Onset * 0.3f) + (audio.Beat * 0.25f));

            var centre = new Point(size.Width / 2, size.Height / 2);
            var maxDistance = Math.Sqrt((centre.X * centre.X) + (centre.Y * centre.Y));
            var columns = (int)(size.Width / Spacing) + 2;
            var rows = (int)(size.Height / Spacing) + 2;
            var offsetX = (size.Width - ((columns - 1) * Spacing)) / 2;
            var offsetY = (size.Height - ((rows - 1) * Spacing)) / 2;

            for (var row = 0; row < rows; row++)
            {
                for (var col = 0; col < columns; col++)
                {
                    var x = offsetX + (col * Spacing);
                    var y = offsetY + (row * Spacing);
                    var dx = x - centre.X;
                    var dy = y - centre.Y;
                    var distance = Math.Sqrt((dx * dx) + (dy * dy)) / maxDistance;

                    // Value from a moment ago: rings travel outward.
                    var age = (int)(distance * (HistoryLength - 10));
                    var ring = ringHistory[((head - age) % HistoryLength + HistoryLength) % HistoryLength];

                    var angle = (Math.Atan2(dy, dx) + Math.PI) / (2 * Math.PI);
                    var band = (int)(Math.Abs((angle * 2) - 1) * (AudioFrame.BandCount - 1));
                    var value = (ring * 0.7) + (audio.Bands[band] * 0.3 * (1 - distance));
                    value = Math.Max(0, Math.Min(1, value));

                    var radius = 1.4 + (value * 8.5);
                    var shade = shades[(int)(value * (Shades - 1))];
                    dc.DrawEllipse(shade, null, new Point(x, y), radius, radius);
                }
            }
        }
    }

    /// <summary>
    /// Glowing particles orbiting the centre in loose clouds. Mids speed up the swirl,
    /// bass swells the clouds, beats push everything outward for a moment.
    /// </summary>
    internal sealed class ParticleEffect : VisualEffect
    {
        private const int Count = 1300;

        private struct Particle
        {
            public double Angle;
            public double Radius;
            public double Speed;
            public double Phase;
            public double Size;
            public int Shade;
        }

        private Particle[] particles;
        private Brush[] palette;
        private double burst;

        public override string Name
        {
            get { return "Particles"; }
        }

        public override void Render(DrawingContext dc, Size size, AudioFrame audio, double time, double delta)
        {
            if (particles == null)
            {
                Create();
            }

            burst = Math.Max(burst * Math.Exp(-3.5 * delta), Math.Max(audio.Beat, audio.Onset * 0.7));
            var centre = new Point(size.Width / 2, size.Height / 2);
            var scale = Math.Min(size.Width, size.Height) / 1080.0;
            var swirl = 0.25 + (audio.Vocal * 2.2);

            for (var i = 0; i < particles.Length; i++)
            {
                var p = particles[i];
                p.Angle += p.Speed * swirl * delta;
                particles[i] = p;

                // Clouds: radius wobbles with each particle's own phase.
                var wobble = Math.Sin((time * 0.7) + p.Phase) * 40 * (0.4 + audio.Treble);
                var radius = ((p.Radius * (1 + (audio.Bass * 0.35) + (burst * 0.18))) + wobble) * scale;
                var x = centre.X + (Math.Cos(p.Angle) * radius * 1.45);
                var y = centre.Y + (Math.Sin(p.Angle) * radius * 0.85);
                var dot = (p.Size + (audio.Bass * 2.2) + (burst * 1.5)) * scale;
                dc.DrawEllipse(palette[p.Shade], null, new Point(x, y), dot, dot);
            }
        }

        private void Create()
        {
            var random = new Random(7);
            particles = new Particle[Count];
            for (var i = 0; i < Count; i++)
            {
                var ring = random.NextDouble();
                particles[i] = new Particle
                {
                    Angle = random.NextDouble() * Math.PI * 2,
                    Radius = 170 + (Math.Pow(ring, 0.7) * 620),
                    Speed = (0.15 + (random.NextDouble() * 0.5)) * (random.NextDouble() < 0.85 ? 1 : -1),
                    Phase = random.NextDouble() * Math.PI * 2,
                    Size = 1.1 + (random.NextDouble() * 2.4),
                    Shade = random.Next(12)
                };
            }

            palette = new Brush[12];
            for (var i = 0; i < 12; i++)
            {
                var t = i / 11.0;
                var color = t < 0.5 ? Lerp(Violet, Cyan, t * 2) : Lerp(Cyan, Pink, (t - 0.5) * 2);
                color.A = (byte)(150 + (i * 8));
                palette[i] = Frozen(color);
            }
        }
    }
}
