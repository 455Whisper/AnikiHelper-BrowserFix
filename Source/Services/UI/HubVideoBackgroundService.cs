using Playnite.SDK;
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// Plays the login screen's background video (looping, muted) behind the Welcome Hub
    /// instead of the hub's still image. The video is the one the login screen actually showed
    /// this session (so it follows the login video setting); if none was seen, the theme's
    /// default Startup Video/Acceuil.mp4. Plays only while the hub is on screen and Playnite is
    /// the active window. Turned off with Settings.HubLoginVideoBackground (restores the image).
    /// </summary>
    public sealed class HubVideoBackgroundService : IDisposable
    {
        private const string HubOverlayName = "WelcomeHubOverlay";
        private const double VideoOpacity = 0.75;
        private const int MaxLoginScans = 180; // ~3 minutes of looking for the login video
        private const double CrossfadeSeconds = 0.6;

        private readonly IPlayniteAPI api;
        private readonly AnikiHelperSettings settings;
        private readonly ILogger logger;
        private readonly Func<string> themePathProvider;

        private DispatcherTimer timer;
        private Grid hubOverlay;
        private MediaElement video;        // the copy currently showing
        private MediaElement standby;      // the other copy, waiting at the start
        private DispatcherTimer loopTimer; // watches for the end of the showing copy
        private bool swapping;
        private Border hiddenBackground;
        private Uri loginVideo;
        private int loginScans;
        private bool playing;
        private bool disposed;

        public HubVideoBackgroundService(IPlayniteAPI api, AnikiHelperSettings settings, ILogger logger, Func<string> themePathProvider)
        {
            this.api = api;
            this.settings = settings;
            this.logger = logger;
            this.themePathProvider = themePathProvider;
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
                        loginVideo = seen;
                        logger?.Info("[AnikiHelper][HubVideo] Login video: " + Path.GetFileName(seen.LocalPath));
                    }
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

                var hubShown = hubOverlay.IsVisible && hubOverlay.Opacity > 0.01;
                var source = loginVideo ?? (hubShown || loginScans >= MaxLoginScans ? DefaultVideo() : null);
                if (source == null)
                {
                    return;
                }

                EnsureInjected(source);

                var shouldPlay = hubShown && main.IsActive && main.WindowState != WindowState.Minimized;
                if (shouldPlay && !playing)
                {
                    playing = true;
                    video.Play();
                    if (swapping)
                    {
                        standby.Play();
                    }

                    loopTimer?.Start();
                }
                else if (!shouldPlay && playing)
                {
                    playing = false;
                    loopTimer?.Stop();
                    video.Pause();
                    if (swapping)
                    {
                        standby.Pause();
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][HubVideo] Update failed.");
            }
        }

        private MediaElement CreateCopy()
        {
            var copy = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                IsMuted = true,
                Volume = 0,
                Stretch = Stretch.UniformToFill,
                IsHitTestVisible = false,
                Focusable = false,
                Opacity = 0,
                ScrubbingEnabled = true
            };
            copy.MediaEnded += (s, e) =>
            {
                // Normally the other copy has already taken over; if not, hand over now.
                if (ReferenceEquals(copy, video) && !swapping)
                {
                    BeginSwap();
                }
            };
            copy.MediaFailed += (s, e) =>
            {
                logger?.Warn("[AnikiHelper][HubVideo] Video failed: " + e.ErrorException?.Message);
            };

            Grid.SetRowSpan(copy, 99);
            Grid.SetColumnSpan(copy, 99);
            Panel.SetZIndex(copy, -100);
            return copy;
        }

        private void EnsureInjected(Uri source)
        {
            if (video == null)
            {
                video = CreateCopy();
                standby = CreateCopy();
                hubOverlay.Children.Insert(0, standby);
                hubOverlay.Children.Insert(0, video);
                video.Opacity = VideoOpacity;
                playing = false;
                swapping = false;

                if (loopTimer == null)
                {
                    loopTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
                    loopTimer.Tick += (s, e) => CheckLoop();
                }
            }

            if (video.Source == null || video.Source != source)
            {
                playing = false;
                swapping = false;
                loopTimer?.Stop();
                video.Source = source;
                standby.Source = source;
                video.Opacity = VideoOpacity;
                standby.Opacity = 0;
                // Load the waiting copy at its first frame so it can start instantly.
                standby.Play();
                standby.Pause();
                standby.Position = TimeSpan.Zero;
            }

            // Hide the hub's still background image while the video plays behind the cards.
            if (hiddenBackground == null)
            {
                hiddenBackground = FindHubBackgroundImage();
                if (hiddenBackground != null)
                {
                    hiddenBackground.Visibility = Visibility.Collapsed;
                }
            }
        }

        /// <summary>Shortly before the showing copy ends, cross-fade to the other one.</summary>
        private void CheckLoop()
        {
            if (!playing || swapping || video == null || !video.NaturalDuration.HasTimeSpan)
            {
                return;
            }

            var remaining = video.NaturalDuration.TimeSpan - video.Position;
            if (remaining.TotalSeconds <= CrossfadeSeconds + 0.05)
            {
                BeginSwap();
            }
        }

        private void BeginSwap()
        {
            if (video == null || standby == null || swapping)
            {
                return;
            }

            swapping = true;
            var outgoing = video;
            var incoming = standby;
            incoming.Position = TimeSpan.Zero;
            if (playing)
            {
                incoming.Play();
            }

            var duration = TimeSpan.FromSeconds(CrossfadeSeconds);
            var fadeIn = new DoubleAnimation(0, VideoOpacity, duration);
            var fadeOut = new DoubleAnimation(VideoOpacity, 0, duration);
            fadeOut.Completed += (s, e) =>
            {
                // The old copy becomes the waiting one, parked at its first frame.
                outgoing.BeginAnimation(UIElement.OpacityProperty, null);
                outgoing.Opacity = 0;
                outgoing.Pause();
                outgoing.Position = TimeSpan.Zero;
                incoming.BeginAnimation(UIElement.OpacityProperty, null);
                incoming.Opacity = VideoOpacity;
                swapping = false;
            };

            video = incoming;
            standby = outgoing;
            incoming.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            outgoing.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        }

        private void Remove()
        {
            loopTimer?.Stop();
            swapping = false;
            foreach (var copy in new[] { video, standby })
            {
                if (copy == null)
                {
                    continue;
                }

                try { copy.BeginAnimation(UIElement.OpacityProperty, null); } catch { }
                try { copy.Stop(); } catch { }
                try { copy.Close(); } catch { }
                try { (copy.Parent as Panel)?.Children.Remove(copy); } catch { }
            }

            video = null;
            standby = null;

            if (hiddenBackground != null)
            {
                try { hiddenBackground.ClearValue(UIElement.VisibilityProperty); } catch { }
                hiddenBackground = null;
            }

            playing = false;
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
        private Uri FindLoginVideo(DependencyObject root)
        {
            var media = root as MediaElement;
            if (media != null && !ReferenceEquals(media, video) && !ReferenceEquals(media, standby) && media.IsVisible && media.Source != null)
            {
                var path = media.Source.IsAbsoluteUri ? media.Source.LocalPath : media.Source.OriginalString;
                var name = Path.GetFileName(path) ?? string.Empty;
                if (path.IndexOf("Startup Video", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("Startup", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("Shutdown", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("Glitch", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("LuckyDay", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(path))
                {
                    return new Uri(path);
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
