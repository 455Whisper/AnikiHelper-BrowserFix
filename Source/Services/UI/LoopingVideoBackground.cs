using Playnite.SDK;
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// One timeline shared by every background video (login screen, Welcome Hub, browser home):
    /// where the wave "should" be right now. Each player jumps to it when it starts or resumes and
    /// corrects small drift, so moving between screens looks like one continuous video. While the
    /// login screen shows its video, the clock follows that video.
    /// </summary>
    public static class BackgroundVideoClock
    {
        private static DateTime epochUtc = DateTime.MinValue;
        private static double periodSeconds;

        /// <summary>Length of one loop of our players: the video minus the cross-fade overlap.</summary>
        public static void SetDuration(double durationSeconds, double crossfadeSeconds)
        {
            if (durationSeconds <= crossfadeSeconds + 1)
            {
                return;
            }

            periodSeconds = durationSeconds - crossfadeSeconds;
            if (epochUtc == DateTime.MinValue)
            {
                epochUtc = DateTime.UtcNow;
            }
        }

        /// <summary>Make "now" be this position in the video (e.g. the login screen's player).</summary>
        public static void SyncTo(double positionSeconds)
        {
            epochUtc = DateTime.UtcNow - TimeSpan.FromSeconds(Math.Max(0, positionSeconds));
        }

        /// <summary>Length of one loop (0 before any video has loaded).</summary>
        public static double Period
        {
            get { return periodSeconds; }
        }

        /// <summary>Where the video should be now, or null before any video has loaded.</summary>
        public static double? Position
        {
            get
            {
                if (periodSeconds <= 0 || epochUtc == DateTime.MinValue)
                {
                    return null;
                }

                var t = (DateTime.UtcNow - epochUtc).TotalSeconds % periodSeconds;
                return t < 0 ? t + periodSeconds : t;
            }
        }
    }

    /// <summary>
    /// A muted, endlessly looping background video without a visible cut: two copies alternate,
    /// and shortly before the showing copy ends the waiting one (loaded at its first frame)
    /// cross-fades in. Plays only while <see cref="ShouldPlay"/> says so (checked twice a second and whenever it
    /// becomes visible), following <see cref="BackgroundVideoClock"/> so every screen using it
    /// shows the same moment of the video.
    /// Used behind the Welcome Hub and the web browser's home screen.
    /// </summary>
    public sealed class LoopingVideoBackground : Grid
    {
        private const double CrossfadeSeconds = 0.6;

        private readonly ILogger logger;
        private readonly double videoOpacity;
        private MediaElement showing;
        private MediaElement waiting;
        private readonly DispatcherTimer stateTimer;
        private readonly DispatcherTimer loopTimer;
        private bool playing;
        private bool swapping;
        private bool released;
        private Uri source;
        private int driftTicks;

        /// <summary>Whether the video should be running right now (e.g. its screen is visible).</summary>
        public Func<bool> ShouldPlay { get; set; }

        public LoopingVideoBackground(ILogger logger, double opacity)
        {
            this.logger = logger;
            videoOpacity = opacity;
            IsHitTestVisible = false;
            Focusable = false;
            Background = Brushes.Transparent;

            showing = CreateCopy();
            waiting = CreateCopy();
            Children.Add(waiting);
            Children.Add(showing);
            showing.Opacity = videoOpacity;

            loopTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
            loopTimer.Tick += (s, e) => CheckLoop();
            stateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
            stateTimer.Tick += (s, e) => UpdatePlayState();
            stateTimer.Start();
            IsVisibleChanged += (s, e) => UpdatePlayState();
        }

        public Uri Source
        {
            get { return source; }
            set
            {
                if (released || value == source)
                {
                    return;
                }

                source = value;
                SetPlaying(false);
                swapping = false;
                foreach (var copy in new[] { showing, waiting })
                {
                    copy.BeginAnimation(OpacityProperty, null);
                    copy.Source = value;
                }

                showing.Opacity = videoOpacity;
                waiting.Opacity = 0;
                if (value != null)
                {
                    // Load the waiting copy at its first frame so it can start instantly.
                    waiting.Play();
                    waiting.Pause();
                    waiting.Position = TimeSpan.Zero;
                }

                UpdatePlayState();
            }
        }

        /// <summary>Checks ShouldPlay now (instead of within the next second).</summary>
        public void UpdatePlayState()
        {
            if (released)
            {
                return;
            }

            var should = false;
            try
            {
                should = source != null && IsVisible && ShouldPlay != null && ShouldPlay();
            }
            catch
            {
            }

            SetPlaying(should);
        }

        public void Release()
        {
            if (released)
            {
                return;
            }

            released = true;
            stateTimer.Stop();
            loopTimer.Stop();
            foreach (var copy in new[] { showing, waiting })
            {
                try { copy.BeginAnimation(OpacityProperty, null); } catch { }
                try { copy.Stop(); } catch { }
                try { copy.Close(); } catch { }
            }

            Children.Clear();
            try { (Parent as Panel)?.Children.Remove(this); } catch { }
        }

        private void SetPlaying(bool value)
        {
            if (value == playing)
            {
                return;
            }

            playing = value;
            if (value)
            {
                AlignToClock(true);
                showing.Play();
                loopTimer.Start();
            }
            else
            {
                loopTimer.Stop();
                showing.Pause();
                if (swapping)
                {
                    waiting.Pause();
                }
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
                if (ReferenceEquals(copy, showing) && !swapping)
                {
                    BeginSwap();
                }
            };
            copy.MediaFailed += (s, e) =>
            {
                logger?.Warn("[AnikiHelper][BackgroundVideo] Video failed: " + e.ErrorException?.Message);
            };
            copy.MediaOpened += (s, e) =>
            {
                if (copy.NaturalDuration.HasTimeSpan)
                {
                    BackgroundVideoClock.SetDuration(copy.NaturalDuration.TimeSpan.TotalSeconds, CrossfadeSeconds);
                }

                if (playing && ReferenceEquals(copy, showing) && !swapping)
                {
                    AlignToClock(true);
                }
            };
            return copy;
        }

        /// <summary>
        /// Jump the showing copy to the shared timeline (always when starting, otherwise only when
        /// it drifted more than a quarter second). A half-finished cross-fade is completed at once.
        /// </summary>
        private void AlignToClock(bool force)
        {
            var target = BackgroundVideoClock.Position;
            if (!target.HasValue || !showing.NaturalDuration.HasTimeSpan)
            {
                return;
            }

            if (swapping)
            {
                FinishSwapNow();
            }

            var diff = Math.Abs(showing.Position.TotalSeconds - target.Value);
            var period = BackgroundVideoClock.Period;
            if (period > 0)
            {
                diff = Math.Min(diff, Math.Abs(period - diff)); // e.g. 0.1 s vs 11.9 s is in step
            }

            if (force || diff > 0.25)
            {
                showing.Position = TimeSpan.FromSeconds(target.Value);
            }
        }

        private void FinishSwapNow()
        {
            waiting.BeginAnimation(OpacityProperty, null);
            showing.BeginAnimation(OpacityProperty, null);
            waiting.Opacity = 0;
            waiting.Pause();
            waiting.Position = TimeSpan.Zero;
            showing.Opacity = videoOpacity;
            swapping = false;
        }

        private void CheckLoop()
        {
            if (!playing || swapping || !showing.NaturalDuration.HasTimeSpan)
            {
                return;
            }

            // Every ~3 s, pull back onto the shared timeline if this player drifted.
            if (++driftTicks >= 30)
            {
                driftTicks = 0;
                AlignToClock(false);
            }

            var remaining = showing.NaturalDuration.TimeSpan - showing.Position;
            if (remaining.TotalSeconds <= CrossfadeSeconds + 0.05)
            {
                BeginSwap();
            }
        }

        private void BeginSwap()
        {
            if (swapping || released)
            {
                return;
            }

            swapping = true;
            var outgoing = showing;
            var incoming = waiting;
            incoming.Position = TimeSpan.Zero;
            if (playing)
            {
                incoming.Play();
            }

            var duration = TimeSpan.FromSeconds(CrossfadeSeconds);
            var fadeIn = new DoubleAnimation(0, videoOpacity, duration);
            var fadeOut = new DoubleAnimation(videoOpacity, 0, duration);
            fadeOut.Completed += (s, e) =>
            {
                if (!swapping || !ReferenceEquals(waiting, outgoing))
                {
                    return; // already finished early (resync)
                }

                // The old copy becomes the waiting one, parked at its first frame.
                outgoing.BeginAnimation(OpacityProperty, null);
                outgoing.Opacity = 0;
                outgoing.Pause();
                outgoing.Position = TimeSpan.Zero;
                incoming.BeginAnimation(OpacityProperty, null);
                incoming.Opacity = videoOpacity;
                swapping = false;
            };

            showing = incoming;
            waiting = outgoing;
            incoming.BeginAnimation(OpacityProperty, fadeIn);
            outgoing.BeginAnimation(OpacityProperty, fadeOut);
        }

        // ---------------- shared helpers ----------------

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private static readonly uint OwnProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        /// <summary>
        /// True when the window in front belongs to Playnite (any of its windows: the main view,
        /// the Spotify panel, the browser...), i.e. not a game or another app.
        /// </summary>
        public static bool PlayniteIsForeground()
        {
            try
            {
                uint pid;
                GetWindowThreadProcessId(GetForegroundWindow(), out pid);
                return pid == OwnProcessId;
            }
            catch
            {
                return false;
            }
        }
    }
}
