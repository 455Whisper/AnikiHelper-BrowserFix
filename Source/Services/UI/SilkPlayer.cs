using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// ONE Silk video for the whole app. The login screen, Welcome Hub and browser home all show the
    /// same playing video (as a brush), so moving between them - or opening menus - never restarts,
    /// seeks or re-syncs anything: it just keeps flowing. Loops with a short cross-fade between two
    /// players (no visible cut). Pauses only while a game / another app is in front, and continues
    /// from the same frame when Playnite is back.
    /// </summary>
    public static class SilkPlayer
    {
        private const double CrossfadeSeconds = 0.6;
        private static readonly Rect VideoRect = new Rect(0, 0, 1920, 1080);

        private static MediaPlayer showing, waiting;
        private static DrawingGroup showingLayer, waitingLayer;
        private static DrawingBrush brush;
        private static DispatcherTimer timer;
        private static bool playing, swapping;
        private static ILogger log;
        private static readonly List<WeakReference<FrameworkElement>> hosts = new List<WeakReference<FrameworkElement>>();
        private static readonly ConditionalWeakTable<FrameworkElement, Border> replaced = new ConditionalWeakTable<FrameworkElement, Border>();

        /// <summary>The playing Silk video as a brush (UniformToFill).</summary>
        public static Brush Brush
        {
            get { Ensure(); return brush; }
        }

        /// <summary>
        /// A full-size, non-interactive element showing the shared video in the current Silk colour.
        /// </summary>
        public static Border CreateHost(ILogger logger)
        {
            log = log ?? logger;
            Ensure();
            var host = new Border
            {
                Background = brush,
                IsHitTestVisible = false,
                Focusable = false,
                SnapsToDevicePixels = false
            };

            var colour = SilkColors.CreateEffect(logger);
            if (colour != null)
            {
                host.Effect = colour;
            }

            hosts.Add(new WeakReference<FrameworkElement>(host));
            host.Loaded += (s, e) => UpdatePlayState();
            host.Unloaded += (s, e) => UpdatePlayState();
            UpdatePlayState();
            return host;
        }

        /// <summary>
        /// Replace a theme login-screen MediaElement with the shared video: the host goes right above
        /// it in the same panel cell (same opacity), the theme's player is stopped. Returns false if it
        /// couldn't be placed (caller falls back).
        /// </summary>
        public static bool ReplaceLoginVideo(MediaElement media, ILogger logger)
        {
            // Climb to the child of the nearest Panel (the theme may wrap the MediaElement in a template).
            DependencyObject child = media;
            Panel panel = null;
            for (var i = 0; i < 6 && child != null; i++)
            {
                var parent = VisualTreeHelper.GetParent(child);
                panel = parent as Panel;
                if (panel != null)
                {
                    break;
                }

                child = parent;
            }

            var cell = child as FrameworkElement;
            if (panel == null || cell == null || !panel.Children.Contains(cell))
            {
                return false;
            }

            Border existing;
            if (replaced.TryGetValue(cell, out existing) && existing.Parent != null)
            {
                // Already showing the shared video here (the theme rebuilt its player): just silence it.
                try { media.Stop(); } catch { }
                media.Opacity = 0;
                media.Source = null;
                return true;
            }

            var host = CreateHost(logger);
            host.Opacity = media.Opacity;
            host.Margin = cell.Margin;
            host.HorizontalAlignment = cell.HorizontalAlignment;
            host.VerticalAlignment = cell.VerticalAlignment;
            host.Width = cell.Width;
            host.Height = cell.Height;
            Grid.SetRow(host, Grid.GetRow(cell));
            Grid.SetColumn(host, Grid.GetColumn(cell));
            Grid.SetRowSpan(host, Grid.GetRowSpan(cell));
            Grid.SetColumnSpan(host, Grid.GetColumnSpan(cell));
            Panel.SetZIndex(host, Panel.GetZIndex(cell));
            // Follow the theme's show/hide of its video.
            host.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding("Visibility") { Source = cell });
            panel.Children.Insert(panel.Children.IndexOf(cell) + 1, host);
            replaced.Remove(cell);
            replaced.Add(cell, host);

            try { media.Stop(); } catch { }
            media.Opacity = 0;
            media.Source = null;
            return true;
        }

        private static void Ensure()
        {
            if (brush != null)
            {
                return;
            }

            showing = NewPlayer();
            waiting = NewPlayer();
            showingLayer = new DrawingGroup { Opacity = 1 };
            showingLayer.Children.Add(new VideoDrawing { Player = showing, Rect = VideoRect });
            waitingLayer = new DrawingGroup { Opacity = 0 };
            waitingLayer.Children.Add(new VideoDrawing { Player = waiting, Rect = VideoRect });

            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.Black, null, new RectangleGeometry(VideoRect))); // full size from the start
            group.Children.Add(waitingLayer);
            group.Children.Add(showingLayer);
            brush = new DrawingBrush(group)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };

            var uri = SilkBackground.VideoUri;
            showing.Open(uri);
            waiting.Open(uri);
            waiting.Play();
            waiting.Pause();       // parked at its first frame, ready for the loop
            waiting.Position = TimeSpan.Zero;

            timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (s, e) => Tick();
            timer.Start();
        }

        private static MediaPlayer NewPlayer()
        {
            var p = new MediaPlayer { IsMuted = true, Volume = 0, ScrubbingEnabled = false };
            p.MediaEnded += (s, e) =>
            {
                if (ReferenceEquals(s, showing) && !swapping)
                {
                    BeginSwap();
                }
            };
            p.MediaFailed += (s, e) => log?.Warn("[AnikiHelper][Silk] Video failed: " + e.ErrorException?.Message);
            return p;
        }

        private static int stateTicks;

        private static void Tick()
        {
            try
            {
                if (++stateTicks >= 5)
                {
                    stateTicks = 0;
                    UpdatePlayState();
                }

                if (!playing || swapping || !showing.NaturalDuration.HasTimeSpan)
                {
                    return;
                }

                var remaining = showing.NaturalDuration.TimeSpan - showing.Position;
                if (remaining.TotalSeconds <= CrossfadeSeconds + 0.05)
                {
                    BeginSwap();
                }
            }
            catch (Exception ex)
            {
                log?.Debug("[AnikiHelper][Silk] tick: " + ex.Message);
            }
        }

        /// <summary>Plays while Playnite is in front and something shows the video.</summary>
        public static void UpdatePlayState()
        {
            if (brush == null)
            {
                return;
            }

            var anyHost = false;
            for (var i = hosts.Count - 1; i >= 0; i--)
            {
                FrameworkElement h;
                if (!hosts[i].TryGetTarget(out h))
                {
                    hosts.RemoveAt(i);   // collected; hosts that are created but not on screen yet stay listed
                    continue;
                }

                if (h.IsLoaded)
                {
                    anyHost = true;
                }
            }

            var should = anyHost && LoopingVideoBackground.PlayniteIsForeground();
            if (should == playing)
            {
                return;
            }

            playing = should;
            if (should)
            {
                showing.Play();
                if (swapping)
                {
                    waiting.Play();
                }
            }
            else
            {
                showing.Pause();
                if (swapping)
                {
                    waiting.Pause();
                }
            }
        }

        private static void BeginSwap()
        {
            if (swapping)
            {
                return;
            }

            swapping = true;
            var outPlayer = showing;
            var inPlayer = waiting;
            var outLayer = showingLayer;
            var inLayer = waitingLayer;

            inPlayer.Position = TimeSpan.Zero;
            if (playing)
            {
                inPlayer.Play();
            }

            var d = TimeSpan.FromSeconds(CrossfadeSeconds);
            var fadeIn = new DoubleAnimation(0, 1, d);
            var fadeOut = new DoubleAnimation(1, 0, d);
            fadeOut.Completed += (s, e) =>
            {
                outLayer.BeginAnimation(DrawingGroup.OpacityProperty, null);
                inLayer.BeginAnimation(DrawingGroup.OpacityProperty, null);
                outLayer.Opacity = 0;
                inLayer.Opacity = 1;
                outPlayer.Pause();
                outPlayer.Position = TimeSpan.Zero;   // parked for the next loop
                swapping = false;
            };

            showing = inPlayer; showingLayer = inLayer;
            waiting = outPlayer; waitingLayer = outLayer;
            inLayer.BeginAnimation(DrawingGroup.OpacityProperty, fadeIn);
            outLayer.BeginAnimation(DrawingGroup.OpacityProperty, fadeOut);
        }
    }
}
