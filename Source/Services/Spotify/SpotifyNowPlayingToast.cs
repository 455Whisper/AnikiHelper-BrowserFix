using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AnikiHelper.Services.Spotify
{
    /// <summary>
    /// "Now playing" card shown for a few seconds when the Spotify track changes.
    /// The background is the album art, enlarged and heavily blurred, so the card
    /// takes on the colors of each cover. Never takes focus or mouse input.
    /// </summary>
    internal enum ToastCorner
    {
        TopRight,
        BottomLeft,
        TopLeft
    }

    internal sealed class SpotifyNowPlayingToast
    {
        private const double CardWidth = 420;
        private const double CardHeight = 184;
        private const double ShowSeconds = 6;

        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

        private readonly string logoPath;
        private Image brandLogo;
        private TextBlock brandGlyph;
        private bool logoLoaded;
        private Window window;
        private FrameworkElement card;
        private TranslateTransform slide;
        private Image backgroundArt;
        private Image art;
        private TextBlock titleText;
        private TextBlock artistText;
        private Canvas progressTrack;
        private WaveProgressBar waveBar;
        private double lastFrameT = -1;
        private string accentFor;
        private TextBlock remainingText;
        private WaveText titleWave;
        private WaveText artistWave;
        private WaveText brandWave;
        private WaveText remainingWave;
        private bool waving;
        private readonly System.Diagnostics.Stopwatch waveClock = System.Diagnostics.Stopwatch.StartNew();
        private DispatcherTimer hideTimer;
        private DispatcherTimer progressTimer;

        private double progressMs;
        private double durationMs;
        private bool playing;
        private DateTime stampUtc;

        public SpotifyNowPlayingToast(string logoPath, ToastCorner corner = ToastCorner.TopRight)
        {
            this.logoPath = logoPath;
            this.corner = corner;
        }

        // Where the card sits: top right (library), bottom left (visualizer), top left (AFK
        // screen). Left-side cards slide in from the left.
        private readonly ToastCorner corner;
        private bool FromLeft => corner != ToastCorner.TopRight;

        /// <summary>Seconds before the card closes by itself (ignored while <see cref="Pinned"/>).</summary>
        public double AutoHideSeconds { get; set; } = ShowSeconds;

        /// <summary>When true the card stays up until <see cref="Hide"/> is called.</summary>
        public bool Pinned { get; set; }

        public bool IsVisible => card != null && SurfaceVisible;

        /// <summary>
        /// Draw the card inside this panel (of an existing full-screen window) instead of in its
        /// own transparent window. A transparent window has to be copied whole by Windows on
        /// every change, which at animation rates stole frames from the visualizer.
        /// Set before the first <see cref="Show"/>.
        /// </summary>
        public Panel EmbedHost { get; set; }

        /// <summary>ufo_abduction.zip: when set, card pop-ups / song changes sometimes play it.</summary>
        public string AbductionPath { get; set; }

        /// <summary>Chance per pop-up or song change (0.1 = 1 in 10).</summary>
        public double AbductionChance { get; set; } = 0.05;

        // Small: the cow is a little figure standing on the card.
        private const double AbductionScale = 0.176;
        private static readonly Random AbductionRandom = new Random();
        private Canvas abductionLayer;
        private UfoAbduction abduction;

        /// <summary>The animation files that exist: ufo_abduction.zip (cow) and ufo_alien.zip next to it.</summary>
        private List<string> AbductionPaths()
        {
            var paths = new List<string>();
            if (string.IsNullOrEmpty(AbductionPath))
            {
                return paths;
            }

            paths.Add(AbductionPath);
            try
            {
                var folder = System.IO.Path.GetDirectoryName(AbductionPath) ?? string.Empty;
                foreach (var name in new[] { "ufo_alien.zip", "card_flames.zip", "card_water.zip" })
                {
                    var extra = System.IO.Path.Combine(folder, name);
                    if (System.IO.File.Exists(extra))
                    {
                        paths.Add(extra);
                    }
                }
            }
            catch
            {
            }

            return paths;
        }

        private void PrepareAbductions()
        {
            foreach (var path in AbductionPaths())
            {
                UfoAbduction.PrepareAsync(path);
            }
        }

        /// <summary>Size of the card when drawn inside <see cref="EmbedHost"/> (1 = normal).</summary>
        public double EmbedScale { get; set; } = 1;

        private bool embedded;

        private bool SurfaceVisible => embedded
            ? card != null && card.Visibility == Visibility.Visible
            : window != null && window.IsVisible;

        private void ShowSurface()
        {
            if (embedded)
            {
                card.Visibility = Visibility.Visible;
                return;
            }

            if (OwnerWindow != null && window.Owner != OwnerWindow)
            {
                try { window.Owner = OwnerWindow; } catch { }
            }

            window.Show();
            MakeClickThrough();
        }

        private void HideSurface()
        {
            if (embedded)
            {
                if (card != null)
                {
                    card.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                window?.Hide();
            }
        }

        /// <summary>Window the card stays above (the visualizer), if any.</summary>
        public Window OwnerWindow { get; set; }

        private double SlideFrom => FromLeft ? -40 : 40;

        public void Show(string title, string artist, string imageUrl, double progress, double duration, bool isPlaying)
        {
            EnsureWindow();
            TryLoadLogo();
            titleWave.SetText(title ?? string.Empty);
            artistWave.SetText(artist ?? string.Empty);
            brandWave.SetText("Spotify");

            // Only re-sync the clock when it has really drifted (a seek or a new song). Re-stamping
            // on every refresh made the time hop back and forth by a second.
            var expected = progressMs + (playing ? (DateTime.UtcNow - stampUtc).TotalMilliseconds : 0);
            if (Math.Abs(expected - progress) > 1500 || Math.Abs(durationMs - duration) > 1 || playing != isPlaying)
            {
                progressMs = progress;
                stampUtc = DateTime.UtcNow;
            }

            durationMs = duration;
            playing = isPlaying;

            // Same song already on the card (shown instantly from Windows, now confirmed by
            // Spotify): keep the current cover until the new one has finished loading, so the
            // card doesn't blank for a moment and flicker.
            var sameSong = SurfaceVisible && card.Opacity > 0.5 && art.Source != null &&
                           string.Equals(shownTitle, title ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            shownTitle = title ?? string.Empty;
            var image = Load(imageUrl, 300);
            if (sameSong)
            {
                if (image != null)
                {
                    SwapArtWhenReady(image, shownTitle);
                }
            }
            else
            {
                art.Source = image;
                if (image == null)
                {
                    backgroundArt.Source = AnikiSpotifyPanelService.GetDefaultBackground();
                    waveBar.SetAccent(CoverColors.Fallback, SurfaceVisible);
                    SetCardAccent(CoverColors.Fallback);
                }
                else
                {
                    ApplyCover(image, shownTitle);
                }
            }

            Position();
            UpdateProgress();

            var wasVisible = SurfaceVisible && card.Opacity > 0.5;
            if (!SurfaceVisible)
            {
                ShowSurface();
            }

            // A pop-up or a new song: 1 in 10 times, a UFO comes for the cow standing on the card.
            // Started here, before the card's own slide/fade, so the cow arrives with the card.
            string started = null;
            if (!wasVisible || !sameSong)
            {
                started = MaybeStartAbduction(fadeIn: wasVisible);
            }

            if (!wasVisible)
            {
                double entranceUnits, entranceMs;
                if (started != null && UfoAbduction.Entrance(started, out entranceUnits, out entranceMs))
                {
                    // On fire: the card flies in from off-screen (the flames are drawn streaming back).
                    card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(90)));
                    slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(FromLeft ? -entranceUnits : entranceUnits, 0, TimeSpan.FromMilliseconds(entranceMs))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                }
                else
                {
                    card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)));
                    slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(SlideFrom, 0, TimeSpan.FromMilliseconds(380))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                }
            }

            progressTimer.Start();
            StartWave();
            hideTimer.Stop();
            if (!Pinned)
            {
                hideTimer.Interval = HideDelay();
                hideTimer.Start();
            }
        }

        /// <summary>Normal auto-hide, or (during the UFO) until 2 s after it has finished.</summary>
        private TimeSpan HideDelay()
        {
            var seconds = Math.Max(1, AutoHideSeconds);
            if (abduction != null && abduction.IsPlaying)
            {
                seconds = Math.Max(seconds, abduction.RemainingMs / 1000.0 + 2);
            }

            return TimeSpan.FromSeconds(seconds);
        }

        /// <summary>Rolls for an animation; returns the file that started, or null.</summary>
        private string MaybeStartAbduction(bool fadeIn)
        {
            if (!embedded || abductionLayer == null || string.IsNullOrEmpty(AbductionPath) || AbductionChance <= 0 ||
                (abduction != null && abduction.IsPlaying))
            {
                return null; // one effect at a time
            }

            // Each effect (cow, alien, flames, waterfall) gets its own 1-in-10 slice of a single roll, so at most
            // one plays per card. Loaded ahead of time (when the card is created); one that somehow
            // isn't ready yet sits this one out rather than pop in after the card. The flames come in
            // with the card (it flies in burning), so not on a song change while the card is up.
            PrepareAbductions();
            var paths = AbductionPaths();
            var slice = (int)(AbductionRandom.NextDouble() / AbductionChance);
            if (slice >= paths.Count)
            {
                return null;
            }

            var chosen = paths[slice];
            double units, ms;
            if (!UfoAbduction.IsReady(chosen) || (fadeIn && UfoAbduction.Entrance(chosen, out units, out ms)))
            {
                return null;
            }

            StartAbduction(chosen);
            if (fadeIn && abduction != null && abduction.IsPlaying)
            {
                abductionLayer.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)));
            }
            else
            {
                abductionLayer.BeginAnimation(UIElement.OpacityProperty, null);
                abductionLayer.Opacity = 1;
            }

            return abduction != null && abduction.IsPlaying ? chosen : null;
        }

        private void StartAbduction(string zipPath)
        {
            try
            {
                var feet = UfoAbduction.CowFeet(zipPath);
                if (card == null || !SurfaceVisible || abductionLayer == null || !feet.HasValue)
                {
                    return;
                }

                abduction = abduction ?? new UfoAbduction(abductionLayer);
                if (abduction.IsPlaying)
                {
                    return;
                }

                double cardX, cardY, pxPerUnit;
                var scale = abductionLayer.RenderTransform as ScaleTransform;
                if (UfoAbduction.CardPlacement(zipPath, out cardX, out cardY, out pxPerUnit))
                {
                    // Flames: the animation is drawn around the card, lined up with its corners
                    // (mirrored for cards that come in from the right, so the flames stream back).
                    var s = 1.0 / pxPerUnit;
                    if (scale != null) { scale.ScaleX = FromLeft ? s : -s; scale.ScaleY = s; }
                    Canvas.SetLeft(abductionLayer, FromLeft ? -cardX * s : (cardX + CardWidth * pxPerUnit) * s);
                    Canvas.SetTop(abductionLayer, -cardY * s);
                }
                else
                {
                    // Cow / alien stands on the card's top edge, a little right of the middle.
                    if (scale != null) { scale.ScaleX = AbductionScale; scale.ScaleY = AbductionScale; }
                    Canvas.SetLeft(abductionLayer, CardWidth * 0.62 - feet.Value.X * AbductionScale);
                    Canvas.SetTop(abductionLayer, 1 - feet.Value.Y * AbductionScale);
                }

                // Where that is on screen, so the UFO can fly in from past the screen edge.
                double originX = 0, originY = 0, unitsToScreen = 0;
                try
                {
                    card.UpdateLayout();
                    if (EmbedHost != null && abductionLayer.IsDescendantOf(EmbedHost))
                    {
                        var toHost = abductionLayer.TransformToAncestor(EmbedHost);
                        var p0 = toHost.Transform(new Point(0, 0));
                        var p1 = toHost.Transform(new Point(100, 0));
                        originX = p0.X;
                        originY = p0.Y;
                        unitsToScreen = (p1.X - p0.X) / 100.0;
                    }
                }
                catch
                {
                }

                if (!abduction.Play(zipPath, originX, originY, unitsToScreen))
                {
                    return;
                }

                abduction.SetBeamColor(BeamColorFor(cardAccent));

                StartWave(); // drives the frames
                if (!Pinned && hideTimer != null)
                {
                    hideTimer.Stop();
                    hideTimer.Interval = HideDelay();
                    hideTimer.Start();
                }
            }
            catch
            {
            }
        }

        private Color cardAccent = CoverColors.Fallback;

        /// <summary>The UFO's beam takes the card's colour; colourless covers get mint green.</summary>
        private void SetCardAccent(Color accent)
        {
            cardAccent = accent;
            if (abduction != null && abduction.IsPlaying)
            {
                abduction.SetBeamColor(BeamColorFor(accent));
            }
        }

        private static Color? BeamColorFor(Color accent)
        {
            return accent == CoverColors.Fallback ? (Color?)null : accent;
        }

        private void StopAbduction()
        {
            try { abduction?.Stop(); } catch { }
        }

        private void StartWave()
        {
            if (waving)
            {
                return;
            }

            waving = true;
            CompositionTarget.Rendering += OnRendering;
        }

        private void StopWave()
        {
            if (!waving)
            {
                return;
            }

            waving = false;
            CompositionTarget.Rendering -= OnRendering;
        }

        private void OnRendering(object sender, EventArgs e)
        {
            var t = waveClock.Elapsed.TotalSeconds;
            // ~50 fps is plenty for these slow waves and keeps this transparent window from
            // redrawing every refresh (it shares the UI thread with the visualizer).
            if (lastFrameT >= 0 && t - lastFrameT < 0.019)
            {
                return;
            }

            var dt = lastFrameT < 0 ? 0.02 : Math.Min(0.1, t - lastFrameT);
            lastFrameT = t;
            titleWave.Animate(t);
            artistWave.Animate(t);
            brandWave.Animate(t);
            remainingWave.Animate(t);
            waveBar.Draw(t, CurrentFraction(), playing, dt);
            abduction?.Render();
        }

        private double CurrentFraction()
        {
            var current = progressMs + (playing ? (DateTime.UtcNow - stampUtc).TotalMilliseconds : 0);
            return durationMs > 0 ? Math.Max(0, Math.Min(1, current / durationMs)) : 0;
        }

        public void Hide()
        {
            if (card == null || !SurfaceVisible)
            {
                return;
            }

            hideTimer?.Stop();
            var fadingCard = card;
            var fade = new DoubleAnimation(card.Opacity, 0, TimeSpan.FromMilliseconds(450));
            fade.Completed += (s, e) =>
            {
                try
                {
                    // The card's window can close mid-fade (it closes with the in-game overlay),
                    // which clears the card; a new one may even exist by now. Leave those alone.
                    if (card == null || !ReferenceEquals(card, fadingCard) || card.Opacity > 0.01)
                    {
                        return;
                    }

                    progressTimer?.Stop();
                    StopWave();
                    StopAbduction();
                    HideSurface();
                }
                catch
                {
                }
            };
            card.BeginAnimation(UIElement.OpacityProperty, fade);
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, FromLeft ? -30 : 30, TimeSpan.FromMilliseconds(450))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });
        }

        /// <summary>Keep a visible card up: restarts its auto-hide countdown.</summary>
        public void Hold()
        {
            if (card != null && SurfaceVisible && hideTimer != null)
            {
                hideTimer.Stop();
                hideTimer.Start();
            }
        }

        public bool IsShowing => card != null && SurfaceVisible && card.Opacity > 0.5;

        public void HideImmediately()
        {
            if (card == null)
            {
                return;
            }

            hideTimer?.Stop();
            progressTimer?.Stop();
            StopWave();
            StopAbduction();
            card.BeginAnimation(UIElement.OpacityProperty, null);
            card.Opacity = 0;
            HideSurface();
        }

        private void EnsureWindow()
        {
            if (card != null)
            {
                return;
            }

            card = (FrameworkElement)XamlReader.Parse(CardXaml);
            slide = (TranslateTransform)card.FindName("Slide");
            backgroundArt = (Image)card.FindName("BgArt");
            art = (Image)card.FindName("Art");
            titleText = (TextBlock)card.FindName("TitleText");
            artistText = (TextBlock)card.FindName("ArtistText");
            progressTrack = (Canvas)card.FindName("ProgressTrack");
            waveBar = new WaveProgressBar(progressTrack);
            remainingText = (TextBlock)card.FindName("RemainingText");
            brandGlyph = (TextBlock)card.FindName("BrandGlyph");
            brandGlyph.Text = "";
            brandLogo = (Image)card.FindName("BrandLogo");
            titleWave = new WaveText(titleText, 262, 2.6, 0.0);
            artistWave = new WaveText(artistText, 262, 1.95, 0.35);
            brandWave = new WaveText((TextBlock)card.FindName("BrandText"), 120, 1.6, 0.7);
            remainingWave = new WaveText(remainingText, 80, 1.3, 1.05);

            var clipHost = (FrameworkElement)card.FindName("ClipHost");
            clipHost.Clip = new RectangleGeometry(new Rect(0, 0, CardWidth, CardHeight), 18, 18);

            if (EmbedHost != null)
            {
                embedded = true;
                card.IsHitTestVisible = false;
                card.Visibility = Visibility.Collapsed;
                card.HorizontalAlignment = FromLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                card.VerticalAlignment = corner == ToastCorner.BottomLeft ? VerticalAlignment.Bottom : VerticalAlignment.Top;
                card.Margin = new Thickness(24);
                if (Math.Abs(EmbedScale - 1) > 0.001)
                {
                    card.LayoutTransform = new ScaleTransform(EmbedScale, EmbedScale);
                }

                // Layer for the UFO animation, anchored to the card's top-left and free to draw
                // above it (and fly in from off-screen).
                if (!string.IsNullOrEmpty(AbductionPath) && card is Grid cardGrid)
                {
                    var anchor = new Canvas
                    {
                        Width = 0,
                        Height = 0,
                        ClipToBounds = false,
                        IsHitTestVisible = false,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top
                    };
                    abductionLayer = new Canvas
                    {
                        Visibility = Visibility.Collapsed,
                        IsHitTestVisible = false,
                        RenderTransform = new ScaleTransform(AbductionScale, AbductionScale)
                    };
                    anchor.Children.Add(abductionLayer);
                    Panel.SetZIndex(anchor, 50);
                    cardGrid.Children.Add(anchor);

                    // Load them now so one can start the moment a card pops up.
                    PrepareAbductions();
                }

                Panel.SetZIndex(card, 1000);
                Grid.SetRowSpan(card, 99);
                Grid.SetColumnSpan(card, 99);
                EmbedHost.Children.Add(card);
            }
            else
            window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                IsHitTestVisible = false,
                ResizeMode = ResizeMode.NoResize,
                Topmost = true,
                Width = CardWidth + 40,
                Height = CardHeight + 40,
                Content = card,
                Title = "Spotify now playing"
            };

            if (window != null)
            {
                // Closed along with its owner (e.g. the in-game overlay window): start fresh next time.
                window.Closed += (s, e) =>
                {
                    try { hideTimer?.Stop(); progressTimer?.Stop(); } catch { }
                    StopWave();
                    window = null;
                    card = null;
                };
            }

            hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ShowSeconds) };
            hideTimer.Tick += (s, e) => Hide();
            progressTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(250) };
            progressTimer.Tick += (s, e) => UpdateProgress();
        }

        // Uses the user's own logo.png from the Spotify settings folder when present.
        private void TryLoadLogo()
        {
            if (logoLoaded || brandLogo == null || string.IsNullOrEmpty(logoPath) || !System.IO.File.Exists(logoPath))
            {
                return;
            }

            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(logoPath);
                bitmap.DecodePixelWidth = 64;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                bitmap.Freeze();
                brandLogo.Source = bitmap;
                brandLogo.Visibility = Visibility.Visible;
                brandGlyph.Visibility = Visibility.Collapsed;
                logoLoaded = true;
            }
            catch
            {
            }
        }

        private void MakeClickThrough()
        {
            try
            {
                var handle = new WindowInteropHelper(window).Handle;
                var style = GetWindowLong(handle, GwlExStyle);
                SetWindowLong(handle, GwlExStyle, style | WsExTransparent | WsExToolWindow | WsExNoActivate);
            }
            catch
            {
            }
        }

        private void Position()
        {
            if (embedded)
            {
                return;
            }

            double left = 0, top = 0, width = SystemParameters.PrimaryScreenWidth, height = SystemParameters.PrimaryScreenHeight;
            try
            {
                var main = Application.Current?.MainWindow;
                if (main != null)
                {
                    var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(main).Handle);
                    var toDip = PresentationSource.FromVisual(main)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                    var topLeft = toDip.Transform(new Point(screen.Bounds.Left, screen.Bounds.Top));
                    var bottomRight = toDip.Transform(new Point(screen.Bounds.Right, screen.Bounds.Bottom));
                    left = topLeft.X;
                    top = topLeft.Y;
                    width = bottomRight.X - topLeft.X;
                    height = bottomRight.Y - topLeft.Y;
                }
            }
            catch
            {
            }

            if (corner == ToastCorner.BottomLeft)
            {
                window.Left = left + 24;
                window.Top = top + height - window.Height - 24;
                return;
            }

            if (corner == ToastCorner.TopLeft)
            {
                window.Left = left + 24;
                window.Top = top + 24;
                return;
            }

            // Top-right corner, just below the theme's top bar.
            window.Left = left + width - window.Width - 24;
            window.Top = top + 84;
        }

        private void UpdateProgress()
        {
            if (progressTrack == null)
            {
                return;
            }

            var current = progressMs + (playing ? (DateTime.UtcNow - stampUtc).TotalMilliseconds : 0);
            if (durationMs > 0)
            {
                current = Math.Min(current, durationMs);
            }

            var remaining = TimeSpan.FromMilliseconds(Math.Max(0, durationMs - current));
            remainingWave?.SetText(durationMs > 0
                ? "-" + (int)remaining.TotalMinutes + ":" + remaining.Seconds.ToString("00")
                : string.Empty);
        }

        private string shownTitle = string.Empty;

        private void SwapArtWhenReady(BitmapImage image, string forTitle)
        {
            Action apply = () =>
            {
                if (string.Equals(shownTitle, forTitle, StringComparison.Ordinal))
                {
                    art.Source = image;
                    ApplyCover(image, forTitle);
                }
            };

            if (image.IsDownloading)
            {
                image.DownloadCompleted += (s, e) => apply();
            }
            else
            {
                apply();
            }
        }

        /// <summary>Blurred backdrop + accent colour from the cover, once it has loaded.</summary>
        private void ApplyCover(BitmapImage image, string forTitle)
        {
            Action apply = () =>
            {
                if (!string.Equals(shownTitle, forTitle, StringComparison.Ordinal))
                {
                    return;
                }

                backgroundArt.Source = (ImageSource)CoverColors.Backdrop(image, 210, 92) ?? image;
                var key = forTitle + "|" + image.UriSource;
                if (key != accentFor)
                {
                    accentFor = key;
                    var accent = CoverColors.Accent(image);
                    waveBar.SetAccent(accent, card.Opacity > 0.05);
                    SetCardAccent(accent);
                }
            };

            if (image.IsDownloading)
            {
                image.DownloadCompleted += (s, e) => apply();
            }
            else
            {
                apply();
            }
        }

        private static BitmapImage Load(string url, int decodeWidth)
        {
            if (string.IsNullOrEmpty(url))
            {
                return null;
            }

            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(url);
                bitmap.DecodePixelWidth = decodeWidth;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Replaces a TextBlock with one TextBlock per character and moves them in a
        /// travelling wave (bob + slight tilt), like bouncy animated title text.
        /// </summary>
        private sealed class WaveText
        {
            private const double PeriodSeconds = 1.5;
            private const double PhaseStep = 0.55;

            private readonly TextBlock template;
            private readonly StackPanel panel;
            private readonly double maxWidth;
            private readonly double amplitude;
            private readonly double phaseOffset;
            private string text;

            public WaveText(TextBlock source, double maxWidth, double amplitude, double phaseOffset)
            {
                template = source;
                this.maxWidth = maxWidth;
                this.amplitude = amplitude;
                this.phaseOffset = phaseOffset;
                panel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = source.Margin,
                    HorizontalAlignment = source.HorizontalAlignment,
                    VerticalAlignment = source.VerticalAlignment,
                    IsHitTestVisible = false
                };
                Grid.SetRow(panel, Grid.GetRow(source));
                Grid.SetColumn(panel, Grid.GetColumn(source));
                Grid.SetColumnSpan(panel, Grid.GetColumnSpan(source));

                var parent = source.Parent as Panel;
                if (parent != null)
                {
                    parent.Children.Insert(parent.Children.IndexOf(source) + 1, panel);
                }

                source.Visibility = Visibility.Collapsed;
            }

            public void SetText(string value)
            {
                value = Fit(value ?? string.Empty);
                if (value == text)
                {
                    return;
                }

                // Same length (the ticking time): just swap the characters, so the letters keep
                // their wave position instead of snapping flat for a frame.
                if (text != null && value.Length == text.Length && panel.Children.Count == value.Length)
                {
                    text = value;
                    for (var i = 0; i < value.Length; i++)
                    {
                        ((TextBlock)panel.Children[i]).Text = value[i].ToString();
                    }

                    return;
                }

                text = value;
                panel.Children.Clear();
                foreach (var ch in value)
                {
                    var group = new TransformGroup();
                    group.Children.Add(new RotateTransform());
                    group.Children.Add(new TranslateTransform());
                    panel.Children.Add(new TextBlock
                    {
                        Text = ch.ToString(),
                        FontFamily = template.FontFamily,
                        FontSize = template.FontSize,
                        FontWeight = template.FontWeight,
                        Foreground = template.Foreground,
                        RenderTransformOrigin = new Point(0.5, 0.5),
                        RenderTransform = group
                    });
                }

                if (lastSeconds > 0)
                {
                    Animate(lastSeconds);
                }
            }

            private double lastSeconds;

            public void Animate(double seconds)
            {
                lastSeconds = seconds;
                var omega = 2 * Math.PI / PeriodSeconds;
                for (var i = 0; i < panel.Children.Count; i++)
                {
                    var letter = (TextBlock)panel.Children[i];
                    var group = (TransformGroup)letter.RenderTransform;
                    var phase = omega * seconds - (i * PhaseStep) - phaseOffset;
                    ((TranslateTransform)group.Children[1]).Y = -amplitude * Math.Sin(phase);
                    ((RotateTransform)group.Children[0]).Angle = 2.6 * Math.Cos(phase);
                }
            }

            private string Fit(string value)
            {
                if (Measure(value) <= maxWidth)
                {
                    return value;
                }

                for (var length = value.Length - 1; length > 0; length--)
                {
                    var candidate = value.Substring(0, length).TrimEnd() + "…";
                    if (Measure(candidate) <= maxWidth)
                    {
                        return candidate;
                    }
                }

                return "…";
            }

            private double Measure(string value)
            {
                var typeface = new Typeface(template.FontFamily, FontStyles.Normal, template.FontWeight, FontStretches.Normal);
#pragma warning disable 618
                var formatted = new FormattedText(
                    value,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    template.FontSize,
                    Brushes.White);
#pragma warning restore 618
                return formatted.WidthIncludingTrailingWhitespace;
            }
        }

        private const string CardXaml = @"
<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
      xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
      Width='420' Height='184' Margin='20' Opacity='0'
      TextElement.FontFamily='Segoe UI Variable Display, Segoe UI'>
  <Grid.RenderTransform>
    <TranslateTransform x:Name='Slide'/>
  </Grid.RenderTransform>
  <Grid x:Name='ClipHost' Background='#FF202020'>
    <Image x:Name='BgArt' Stretch='Fill' RenderOptions.BitmapScalingMode='Linear'/>
    <Border Background='#5C000000'/>
    <Border BorderBrush='#26FFFFFF' BorderThickness='1' CornerRadius='18'/>
    <Grid Margin='18,18,20,14'>
      <Grid.RowDefinitions>
        <RowDefinition Height='*'/>
        <RowDefinition Height='Auto'/>
      </Grid.RowDefinitions>
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width='Auto'/>
        <ColumnDefinition Width='*'/>
      </Grid.ColumnDefinitions>
      <Grid Width='96' Height='96' VerticalAlignment='Top'>
        <Border CornerRadius='8' Background='#FF000000' Margin='2,4,2,0'>
          <Border.Effect>
            <DropShadowEffect BlurRadius='18' ShadowDepth='4' Direction='270' Opacity='0.7' RenderingBias='Performance'/>
          </Border.Effect>
          <Border.CacheMode>
            <BitmapCache/>
          </Border.CacheMode>
        </Border>
        <Border CornerRadius='8' Background='#33000000'>
          <Border.Clip>
            <RectangleGeometry Rect='0,0,96,96' RadiusX='8' RadiusY='8'/>
          </Border.Clip>
          <Image x:Name='Art' Stretch='UniformToFill' RenderOptions.BitmapScalingMode='HighQuality'/>
        </Border>
      </Grid>
      <Grid Grid.Column='1' Margin='18,0,0,0'>
        <StackPanel Orientation='Horizontal' HorizontalAlignment='Right' VerticalAlignment='Top'>
          <Image x:Name='BrandLogo' Width='20' Height='20' Margin='0,0,4,0' VerticalAlignment='Center'
                 Visibility='Collapsed' RenderOptions.BitmapScalingMode='HighQuality'/>
          <TextBlock x:Name='BrandGlyph' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='18'
                     Foreground='#FFFFFF' VerticalAlignment='Center' Margin='0,0,7,0'/>
          <TextBlock x:Name='BrandText' Text='Spotify' FontSize='17' FontWeight='SemiBold' Foreground='#FFFFFF' VerticalAlignment='Center'/>
        </StackPanel>
        <StackPanel VerticalAlignment='Center' Margin='0,26,0,0'>
          <TextBlock x:Name='TitleText' FontSize='23' FontWeight='Bold' Foreground='#FFFFFF' TextTrimming='CharacterEllipsis'/>
          <TextBlock x:Name='ArtistText' FontSize='18' Foreground='#D9FFFFFF' TextTrimming='CharacterEllipsis' Margin='0,4,0,0'/>
        </StackPanel>
      </Grid>
      <Grid Grid.Row='1' Grid.ColumnSpan='2' Margin='0,2,0,0'>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='Auto'/>
        </Grid.ColumnDefinitions>
        <Canvas x:Name='ProgressTrack' Height='44'/>
        <TextBlock x:Name='RemainingText' Grid.Column='1' FontSize='16' Foreground='#FFFFFF' Margin='16,25,0,0' VerticalAlignment='Top'/>
      </Grid>
    </Grid>
  </Grid>
</Grid>";
    }
}
