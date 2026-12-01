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

        // Screens that get the shared Silk video behind their content (root grid name -> inner grids
        // whose solid backgrounds are cleared so the video shows through).
        private static readonly System.Collections.Generic.Dictionary<string, string[]> Backdrops =
            new System.Collections.Generic.Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "ProfileViewRoot", new[] { "PlayerProfileRoot" } },
            };

        private static bool backdropsRegistered;

        /// <summary>Put the shared video behind the profile screen (and any other listed screen).</summary>
        public static void RegisterBackdrops(ILogger logger)
        {
            if (backdropsRegistered)
            {
                return;
            }

            backdropsRegistered = true;
            log = log ?? logger;
            try
            {
                EventManager.RegisterClassHandler(typeof(Grid), FrameworkElement.LoadedEvent,
                    new RoutedEventHandler((s, e) =>
                    {
                        var grid = s as Grid;
                        string[] inner;
                        if (grid == null || string.IsNullOrEmpty(grid.Name) || !Backdrops.TryGetValue(grid.Name, out inner))
                        {
                            return;
                        }

                        AddBackdrop(grid, inner);
                    }));
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Silk] Could not watch for screens.");
            }
        }

        private static void AddBackdrop(Grid root, string[] inner)
        {
            try
            {
                if (!Active || IsEnabled == null)
                {
                    return;
                }

                foreach (var child in root.Children)
                {
                    if (child is Border && Equals(((Border)child).Tag, "SilkBackdrop"))
                    {
                        return; // already there
                    }
                }

                var host = SilkPlayer.CreateHost(log);
                host.Tag = "SilkBackdrop";
                Grid.SetRowSpan(host, Math.Max(1, root.RowDefinitions.Count));
                Grid.SetColumnSpan(host, Math.Max(1, root.ColumnDefinitions.Count));
                Panel.SetZIndex(host, -100);
                root.Children.Insert(0, host);
                foreach (var name in inner)
                {
                    var g = root.FindName(name) as Panel ?? FindNamed(root, name) as Panel;
                    if (g != null)
                    {
                        g.Background = System.Windows.Media.Brushes.Transparent;
                        // The theme also draws its background picture (the blue lines) as a
                        // faded full-size layer just inside: hide it, or it covers the video.
                        var hidden = HideThemeBackdropImages(g, 0);
                        if (hidden == 0)
                        {
                            // Not laid out yet: try again once the page has its children.
                            var panel = g;
                            root.Dispatcher.BeginInvoke(new Action(() => HideThemeBackdropImages(panel, 0)),
                                System.Windows.Threading.DispatcherPriority.Loaded);
                        }
                    }
                }

                log?.Info("[AnikiHelper][Silk] Shared video behind " + root.Name + ".");
            }
            catch (Exception ex)
            {
                log?.Warn(ex, "[AnikiHelper][Silk] Backdrop failed for " + root.Name + ".");
            }
        }

        /// <summary>
        /// Collapses the theme's faded background-picture layers (an image-filled Border with an
        /// opacity mask) near the top of a page. Cards and covers sit deeper and are untouched.
        /// </summary>
        private static int HideThemeBackdropImages(DependencyObject parent, int depth)
        {
            var hidden = 0;
            if (depth > 3)
            {
                return 0;
            }

            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                var border = child as Border;
                if (border != null && border.OpacityMask != null &&
                    border.Background is System.Windows.Media.ImageBrush &&
                    !Equals(border.Tag, "SilkBackdrop"))
                {
                    border.Visibility = Visibility.Collapsed;
                    hidden++;
                    continue;
                }

                hidden += HideThemeBackdropImages(child, depth + 1);
            }

            if (hidden > 0 && depth == 0)
            {
                log?.Info("[AnikiHelper][Silk] Hid " + hidden + " theme background picture layer(s) over the video.");
            }

            return hidden;
        }

        private static DependencyObject FindNamed(DependencyObject parent, string name)
        {
            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < count; i++)
            {
                var c = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                var fe = c as FrameworkElement;
                if (fe != null && fe.Name == name)
                {
                    return c;
                }

                var found = FindNamed(c, name);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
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
