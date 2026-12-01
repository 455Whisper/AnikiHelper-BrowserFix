using Playnite.SDK;
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// Plays the login screen's background video (looping, muted, no visible cut) behind the
    /// Welcome Hub instead of the hub's still image. The video is the one the login screen
    /// actually showed this session (so it follows the login video setting); if none was seen,
    /// the theme's default Startup Video/Acceuil.mp4. Plays the whole time Playnite (any of its
    /// windows, e.g. the Spotify panel) is in front - also behind the login screen and library, so
    /// the hub never fades in on a still frame - except while a full-screen window (browser,
    /// visualizer) covers it. While the login screen's video shows, the shared clock follows it,
    /// so login -> hub -> browser looks like one continuous video.
    /// Settings.HubLoginVideoBackground turns it off.
    /// </summary>
    public sealed class HubVideoBackgroundService : IDisposable
    {
        private const string HubOverlayName = "WelcomeHubOverlay";
        private const double VideoOpacity = 0.75;
        private const int MaxLoginScans = 180; // ~3 minutes of looking for the login video

        private readonly IPlayniteAPI api;
        private readonly AnikiHelperSettings settings;
        private readonly ILogger logger;
        private readonly Func<string> themePathProvider;

        private DispatcherTimer timer;
        private Grid hubOverlay;
        private LoopingVideoBackground background;
        private Border silkHost;
        private Border hiddenBackground;
        private Uri loginVideo;
        private MediaElement loginMedia;
        private int loginScans;
        private bool hubEverShown;
        private bool disposed;

        public HubVideoBackgroundService(IPlayniteAPI api, AnikiHelperSettings settings, ILogger logger, Func<string> themePathProvider)
        {
            this.api = api;
            this.settings = settings;
            this.logger = logger;
            this.themePathProvider = themePathProvider;
        }

        /// <summary>
        /// The login video to use as a background (also used by the web browser's home screen),
        /// or null when the setting is off or no video is available.
        /// </summary>
        public Uri CurrentVideo
        {
            get
            {
                if (settings == null || !settings.HubLoginVideoBackground)
                {
                    return null;
                }

                if (SilkBackground.Active)
                {
                    return SilkBackground.VideoUri;
                }

                return loginVideo ?? DefaultVideo();
            }
        }

        public void Start()
        {
            try
            {
                var dispatcher = api?.MainView?.UIDispatcher ?? Application.Current?.Dispatcher;
                if (dispatcher == null)
                {
                    return;
                }

                if (!dispatcher.CheckAccess())
                {
                    dispatcher.BeginInvoke(new Action(Start), DispatcherPriority.Loaded);
                    return;
                }

                if (timer == null)
                {
                    timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
                    timer.Tick += (s, e) => Tick();
                }

                timer.Start();
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][HubVideo] Failed to start.");
            }
        }

        public void Stop()
        {
            try
            {
                timer?.Stop();
                Remove();
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][HubVideo] Failed to stop.");
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Stop();
        }

        private void Tick()
        {
            try
            {
                var main = Application.Current?.MainWindow;
                if (main == null || !main.IsLoaded)
                {
                    return;
                }

                // Remember which video the login screen is playing (once per session).
                if (loginVideo == null && loginScans < MaxLoginScans)
                {
                    loginScans++;
                    var seen = FindLoginVideo(main);
                    if (seen != null)
                    {
                        loginMedia = seen;
                        loginVideo = new Uri(LocalPathOf(seen));
                        logger?.Info("[AnikiHelper][HubVideo] Login video: " + Path.GetFileName(loginVideo.LocalPath));
                    }
                }

                // Until the hub first appears, the shared timeline follows the login screen's
                // video, so the hub (already playing behind it) continues from exactly that
                // moment. After that our clock is in charge: the theme restarts its login video
                // from 0 whenever Playnite gets focus back (e.g. after closing the browser), and
                // following it then threw the hub and browser out of step.
                if (!hubEverShown && HubShown())
                {
                    hubEverShown = true;
                }

                if (!hubEverShown)
                {
                    SyncClockToLoginScreen();
                }

                if (hubOverlay == null || !IsAttached(hubOverlay, main))
                {
                    if (hubOverlay != null)
                    {
                        Remove();
                    }

                    hubOverlay = FindNamed<Grid>(main, HubOverlayName);
                    if (hubOverlay == null)
                    {
                        return;
                    }
                }

                if (settings == null || !settings.HubLoginVideoBackground)
                {
                    Remove();
                    return;
                }

                var source = SilkBackground.Active
                    ? SilkBackground.VideoUri
                    : loginVideo ?? (HubShown() || loginScans >= MaxLoginScans ? DefaultVideo() : null);
                if (source == null)
                {
                    return;
                }

                if (SilkBackground.IsSilk(source.LocalPath))
                {
                    // Silk: the one shared video (same as the login screen and browser) - never restarts.
                    if (background != null)
                    {
                        background.Release();
                        background = null;
                    }

                    if (silkHost == null || silkHost.Parent == null)
                    {
                        silkHost = SilkPlayer.CreateHost(logger);
                        Grid.SetRowSpan(silkHost, 99);
                        Grid.SetColumnSpan(silkHost, 99);
                        Panel.SetZIndex(silkHost, -100);
                        hubOverlay.Children.Insert(0, silkHost);
                    }

                    HideStillImage();
                    SilkPlayer.UpdatePlayState();
                    return;
                }

                if (silkHost != null)
                {
                    try { (silkHost.Parent as Panel)?.Children.Remove(silkHost); } catch { }
                    silkHost = null;
                }

                if (background == null)
                {
                    // Silk: coloured by the shader (theme / adaptive colour), fully opaque.
                    var colour = SilkBackground.IsSilk(source.LocalPath) ? SilkColors.CreateEffect(logger) : null;
                    background = new LoopingVideoBackground(logger, colour != null ? 1.0 : VideoOpacity) { ShouldPlay = ShouldPlay };
                    if (colour != null)
                    {
                        background.Background = Brushes.Black;   // full-size input for the shader
                        background.Effect = colour;
                    }

                    Grid.SetRowSpan(background, 99);
                    Grid.SetColumnSpan(background, 99);
                    Panel.SetZIndex(background, -100);
                    hubOverlay.Children.Insert(0, background);
                }

                background.Source = source;

                HideStillImage();
                background.UpdatePlayState();
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][HubVideo] Update failed.");
            }
        }

        private static string LocalPathOf(MediaElement media)
        {
            return media.Source.IsAbsoluteUri ? media.Source.LocalPath : media.Source.OriginalString;
        }

        private void SyncClockToLoginScreen()
        {
            try
            {
                var main = Application.Current?.MainWindow;
                if (loginMedia == null || !loginMedia.IsVisible || !loginMedia.NaturalDuration.HasTimeSpan ||
                    main == null || !main.IsActive)
                {
                    return;
                }

                var position = loginMedia.Position.TotalSeconds;
                if (position <= 0.05)
                {
                    return; // stopped / not started yet
                }

                BackgroundVideoClock.SetDuration(loginMedia.NaturalDuration.TimeSpan.TotalSeconds, 0.6);
                BackgroundVideoClock.SyncTo(position);
            }
            catch
            {
            }
        }

        private bool HubShown()
        {
            return hubOverlay != null && hubOverlay.IsVisible && hubOverlay.Opacity > 0.01;
        }

        private bool ShouldPlay()
        {
            // Not tied to the hub being visible: it keeps flowing behind the login screen and
            // library so the hub never appears on a frozen frame.
            var main = Application.Current?.MainWindow;
            if (main == null || main.WindowState == WindowState.Minimized)
            {
                return false;
            }

            if (!LoopingVideoBackground.PlayniteIsForeground())
            {
                return false; // a game or another app is in front
            }

            // Paused while a full-screen Playnite window (browser, visualizer) covers the hub;
            // small windows like the Spotify panel keep it playing.
            return !Application.Current.Windows.Cast<Window>().Any(w =>
                !ReferenceEquals(w, main) && w.IsVisible && w.WindowState != WindowState.Minimized &&
                w.Opacity > 0.5 &&
                w.ActualWidth >= main.ActualWidth * 0.9 && w.ActualHeight >= main.ActualHeight * 0.9);
        }

        /// <summary>Hide the hub's still background image while a video plays behind the cards.</summary>
        private void HideStillImage()
        {
            if (hiddenBackground == null)
            {
                hiddenBackground = FindHubBackgroundImage();
                if (hiddenBackground != null)
                {
                    hiddenBackground.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void Remove()
        {
            if (silkHost != null)
            {
                try { (silkHost.Parent as Panel)?.Children.Remove(silkHost); } catch { }
                silkHost = null;
            }

            if (background != null)
            {
                background.Release();
                background = null;
            }

            if (hiddenBackground != null)
            {
                try { hiddenBackground.ClearValue(UIElement.VisibilityProperty); } catch { }
                hiddenBackground = null;
            }
        }

        /// <summary>
        /// The hub's still background: a full-size Border with a fade-out opacity mask, inside a
        /// Grid directly under WelcomeHubOverlay.
        /// </summary>
        private Border FindHubBackgroundImage()
        {
            foreach (var child in hubOverlay.Children)
            {
                var grid = child as Grid;
                if (grid == null)
                {
                    continue;
                }

                foreach (var inner in grid.Children)
                {
                    var border = inner as Border;
                    if (border != null && border.OpacityMask is LinearGradientBrush)
                    {
                        return border;
                    }
                }
            }

            return null;
        }

        private Uri DefaultVideo()
        {
            try
            {
                var themePath = themePathProvider?.Invoke();
                if (string.IsNullOrWhiteSpace(themePath))
                {
                    return null;
                }

                var file = Path.Combine(themePath, "Startup Video", "Acceuil.mp4");
                return File.Exists(file) ? new Uri(file) : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>The visible login-screen MediaElement playing a Startup Video file.</summary>
        private MediaElement FindLoginVideo(DependencyObject root)
        {
            if (root is LoopingVideoBackground)
            {
                return null; // our own copies
            }

            var media = root as MediaElement;
            if (media != null && media.IsVisible && media.Source != null)
            {
                // The theme's login video, or Silk once it has been swapped in.
                var path = SilkBackground.PathOf(media);
                if ((SilkBackground.IsThemeLoginVideo(path) || SilkBackground.IsSilk(path)) && File.Exists(path))
                {
                    return media;
                }
            }

            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var found = FindLoginVideo(VisualTreeHelper.GetChild(root, i));
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        private static T FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            var element = root as T;
            if (element != null && element.Name == name)
            {
                return element;
            }

            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var found = FindNamed<T>(VisualTreeHelper.GetChild(root, i), name);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        private static bool IsAttached(DependencyObject element, DependencyObject root)
        {
            var current = element;
            while (current != null)
            {
                if (ReferenceEquals(current, root))
                {
                    return true;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return false;
        }
    }
}
