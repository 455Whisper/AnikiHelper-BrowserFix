using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// Hides the mouse pointer over every Playnite window after 5 s without movement (like the
    /// browser); it comes back on the first movement. Leaves the browser alone (it does its own).
    /// </summary>
    public sealed class CursorAutoHide : IDisposable
    {
        private static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);
        private readonly Func<bool> paused;
        private DispatcherTimer timer;
        private POINT last;
        private DateTime lastMoveUtc = DateTime.UtcNow;
        private bool hidden;

        public CursorAutoHide(Func<bool> paused)
        {
            this.paused = paused;
        }

        public void Start()
        {
            if (timer != null || Application.Current == null)
            {
                return;
            }

            GetCursorPos(out last);
            timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
            timer.Tick += (s, e) => Tick();
            timer.Start();
        }

        private void Tick()
        {
            try
            {
                POINT p;
                if (!GetCursorPos(out p))
                {
                    return;
                }

                var moved = p.X != last.X || p.Y != last.Y;
                last = p;
                if (moved)
                {
                    lastMoveUtc = DateTime.UtcNow;
                    Show();
                    return;
                }

                var skip = false;
                try { skip = paused != null && paused(); } catch { }
                if (skip || !LoopingVideoBackground.PlayniteIsForeground())
                {
                    Show();
                    return;
                }

                if (!hidden && DateTime.UtcNow - lastMoveUtc >= Idle)
                {
                    hidden = true;
                    Mouse.OverrideCursor = Cursors.None;
                }
            }
            catch
            {
            }
        }

        private void Show()
        {
            if (!hidden)
            {
                return;
            }

            hidden = false;
            if (Mouse.OverrideCursor == Cursors.None)
            {
                Mouse.OverrideCursor = null;
            }
        }

        public void Dispose()
        {
            timer?.Stop();
            timer = null;
            Show();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);
    }
}
