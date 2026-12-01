using Playnite.SDK;
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// The "Silk" background: a white satin ribbon with glints (Assets/Backgrounds/Silk.mp4, 60 fps,
    /// seamless 40 s loop) used on the login screen, Welcome Hub and browser home, plus a silver
    /// version of the theme's intro (Startup_Silk.mp4) so the start-up flows into it.
    /// The login screen's own video is swapped for Silk as it loads, so the theme files are untouched.
    /// Settings.SilkBackgroundVideo turns it off (the theme's login video is used again).
    /// </summary>
    public static class SilkBackground
    {
        private static bool registered;
        private static ILogger log;

        /// <summary>Set by the plugin: whether the Silk background is wanted.</summary>
        public static Func<bool> IsEnabled { get; set; }

        public static string Folder
        {
            get
            {
                var dir = Path.GetDirectoryName(typeof(SilkBackground).Assembly.Location) ?? string.Empty;
                return Path.Combine(dir, "Assets", "Backgrounds");
            }
        }

        public static string VideoPath
        {
            get { return Path.Combine(Folder, "Silk.mp4"); }
        }

        public static string IntroPath
        {
            get { return Path.Combine(Folder, "Startup_Silk.mp4"); }
        }

        /// <summary>On, and the video is installed.</summary>
        public static bool Active
        {
            get
            {
                try
                {
                    return IsEnabled != null && IsEnabled() && File.Exists(VideoPath);
                }
                catch
                {
                    return false;
                }
            }
        }

        public static Uri VideoUri
        {
            get { return new Uri(VideoPath); }
        }

        public static bool IsSilk(string path)
        {
            try
            {
                return !string.IsNullOrEmpty(path) &&
                       string.Equals(Path.GetFullPath(path), Path.GetFullPath(VideoPath), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>A theme login-screen background (Startup Video/*.mp4, not the intro/outro/glitch clips).</summary>
        public static bool IsThemeLoginVideo(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            var name = Path.GetFileName(path) ?? string.Empty;
            return path.IndexOf("Startup Video", StringComparison.OrdinalIgnoreCase) >= 0 &&
                   name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                   !name.StartsWith("Startup", StringComparison.OrdinalIgnoreCase) &&
                   !name.StartsWith("Shutdown", StringComparison.OrdinalIgnoreCase) &&
                   !name.StartsWith("Glitch", StringComparison.OrdinalIgnoreCase) &&
                   !name.StartsWith("LuckyDay", StringComparison.OrdinalIgnoreCase);
        }

        public static string PathOf(MediaElement media)
        {
            var source = media?.Source;
            if (source == null)
            {
                return null;
            }

            return source.IsAbsoluteUri ? source.LocalPath : source.OriginalString;
        }

        /// <summary>
        /// Swap the login screen's video for Silk whenever one loads (any window, any login preset).
        /// Call once, as early as possible (plugin constructor).
        /// </summary>
        public static void RegisterLoginVideoSwap(ILogger logger)
        {
            if (registered)
            {
                return;
            }

            registered = true;
            log = logger;
            try
            {
                EventManager.RegisterClassHandler(
                    typeof(MediaElement),
                    FrameworkElement.LoadedEvent,
                    new RoutedEventHandler((s, e) => SwapIfLoginVideo(s as MediaElement)));
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Silk] Could not watch for the login video.");
            }
        }

        private static void SwapIfLoginVideo(MediaElement media)
        {
            try
            {
                if (media == null || !Active)
                {
                    return;
                }

                var path = PathOf(media);
                if (!IsThemeLoginVideo(path))
                {
                    return;
                }

                // One shared video for login, hub and browser (no restarts between them).
                if (SilkPlayer.ReplaceLoginVideo(media, log))
                {
                    log?.Info("[AnikiHelper][Silk] Login video " + Path.GetFileName(path) + " -> shared Silk video");
                    return;
                }

                media.Source = VideoUri;
                var colour = SilkColors.CreateEffect(log);
                if (colour != null)
                {
                    media.Effect = colour;           // login screen in the same colour as the hub
                }
                log?.Info("[AnikiHelper][Silk] Login video " + Path.GetFileName(path) + " -> Silk.mp4");
            }
            catch (Exception ex)
            {
                log?.Warn(ex, "[AnikiHelper][Silk] Login video swap failed.");
            }
        }
    }
}
