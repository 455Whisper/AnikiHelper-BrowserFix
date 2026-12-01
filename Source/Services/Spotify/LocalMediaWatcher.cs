using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Playnite.SDK;
using Windows.Media.Control;

namespace AnikiHelper.Services.Spotify
{
    /// <summary>
    /// Watches Windows' media controls (the feed behind the volume-key media box) for the
    /// Spotify desktop app. Windows tells us the moment the song or play state changes, so no
    /// Spotify Web API requests are needed to notice a new song.
    /// </summary>
    internal sealed class LocalMediaWatcher : IDisposable
    {
        private readonly ILogger logger;
        private GlobalSystemMediaTransportControlsSessionManager manager;
        private GlobalSystemMediaTransportControlsSession session;
        private string lastKey;
        private bool disposed;

        /// <summary>Raised (on a background thread) when Spotify's song or play state changes.</summary>
        public event Action Changed;

        /// <summary>Raised (on a background thread) when the song itself changes (title/artist).</summary>
        public event Action TrackChanged;

        // What Windows reports right now - instant, no Web API request.
        private volatile string title;
        private volatile string artist;
        private volatile bool isPlaying;
        private string lastTrackKey;
        private GlobalSystemMediaTransportControlsSessionMediaProperties lastProps;
        private TimeSpan position;
        private TimeSpan duration;
        private DateTimeOffset positionStamp;
        private int thumbCounter;

        public string Title { get { return title; } }
        public string Artist { get { return artist; } }

        /// <summary>True while the Spotify app on this PC reports that it is playing.</summary>
        public bool IsPlaying { get { return session != null && isPlaying; } }

        /// <summary>Song position from Windows' timeline (moved on while playing), in ms.</summary>
        public double PositionMs
        {
            get
            {
                var p = position;
                if (isPlaying && positionStamp != default(DateTimeOffset))
                {
                    p += DateTimeOffset.Now - positionStamp;
                }

                return Math.Max(0, Math.Min(p.TotalMilliseconds, duration.TotalMilliseconds > 0 ? duration.TotalMilliseconds : double.MaxValue));
            }
        }

        public double DurationMs { get { return duration.TotalMilliseconds; } }

        /// <summary>Saves the current cover from Windows to a temp file (a new name each time).</summary>
        public async Task<string> SaveThumbnailAsync()
        {
            try
            {
                var thumb = lastProps?.Thumbnail;
                if (thumb == null)
                {
                    return null;
                }

                var folder = Path.Combine(Path.GetTempPath(), "AnikiHelper", "NowPlaying");
                Directory.CreateDirectory(folder);
                foreach (var old in Directory.GetFiles(folder, "cover_*.img"))
                {
                    try { if ((DateTime.Now - File.GetLastWriteTime(old)).TotalMinutes > 2) File.Delete(old); } catch { }
                }

                var path = Path.Combine(folder, "cover_" + DateTime.Now.Ticks + "_" + (++thumbCounter) + ".img");
                using (var ras = await thumb.OpenReadAsync())
                using (var input = ras.AsStreamForRead())
                using (var output = File.Create(path))
                {
                    await input.CopyToAsync(output);
                }

                return path;
            }
            catch (Exception ex)
            {
                logger?.Debug("[AnikiHelper][Spotify] Cover from Windows unavailable: " + ex.Message);
                return null;
            }
        }

        /// <summary>True while the Spotify desktop app has a media session on this PC.</summary>
        public bool HasSpotifySession
        {
            get { return session != null; }
        }

        public LocalMediaWatcher(ILogger logger)
        {
            this.logger = logger;
        }

        public async Task StartAsync()
        {
            try
            {
                manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                manager.SessionsChanged += (s, e) => PickSession();
                PickSession();
                logger?.Info("[AnikiHelper][Spotify] Windows media watcher started" + (session != null ? " (Spotify session found)." : " (no Spotify session yet)."));
            }
            catch (Exception ex)
            {
                // Older Windows or the API isn't available: callers fall back to Web API checks.
                logger?.Warn(ex, "[AnikiHelper][Spotify] Windows media watcher unavailable.");
                manager = null;
            }
        }

        private void PickSession()
        {
            if (disposed || manager == null)
            {
                return;
            }

            try
            {
                var found = manager.GetSessions()
                    .FirstOrDefault(x => (x.SourceAppUserModelId ?? string.Empty).IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0);
                if (found == session)
                {
                    return;
                }

                if (session != null)
                {
                    session.MediaPropertiesChanged -= OnMediaChanged;
                    session.PlaybackInfoChanged -= OnPlaybackChanged;
                }

                session = found;
                if (session != null)
                {
                    session.MediaPropertiesChanged += OnMediaChanged;
                    session.PlaybackInfoChanged += OnPlaybackChanged;
                }

                lastKey = null;
                lastTrackKey = null;
                Raise();
                if (session != null)
                {
                    CheckForChange();
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Media session lookup failed.");
            }
        }

        private void OnMediaChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            CheckForChange();
        }

        private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            CheckForChange();
        }

        private async void CheckForChange()
        {
            var current = session;
            if (disposed || current == null)
            {
                return;
            }

            try
            {
                var props = await current.TryGetMediaPropertiesAsync();
                var playback = current.GetPlaybackInfo();
                try
                {
                    var timeline = current.GetTimelineProperties();
                    position = timeline.Position;
                    duration = timeline.EndTime - timeline.StartTime;
                    positionStamp = timeline.LastUpdatedTime;
                }
                catch
                {
                }

                lastProps = props;
                title = props?.Title;
                artist = props?.Artist;
                isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                var trackKey = (props?.Title ?? string.Empty) + "|" + (props?.Artist ?? string.Empty);
                var key = trackKey + "|" + playback?.PlaybackStatus;
                if (key == lastKey)
                {
                    return;
                }

                var trackChanged = lastTrackKey != null && trackKey != lastTrackKey && !string.IsNullOrEmpty(props?.Title);
                lastTrackKey = trackKey;
                lastKey = key;
                if (trackChanged)
                {
                    try { TrackChanged?.Invoke(); } catch (Exception ex) { logger?.Warn(ex, "[AnikiHelper][Spotify] Track change handler failed."); }
                }

                Raise();
            }
            catch (Exception ex)
            {
                logger?.Debug("[AnikiHelper][Spotify] Media properties read failed: " + ex.Message);
            }
        }

        private void Raise()
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Media change handler failed.");
            }
        }

        public void Dispose()
        {
            disposed = true;
            if (session != null)
            {
                session.MediaPropertiesChanged -= OnMediaChanged;
                session.PlaybackInfoChanged -= OnPlaybackChanged;
                session = null;
            }
        }
    }
}
