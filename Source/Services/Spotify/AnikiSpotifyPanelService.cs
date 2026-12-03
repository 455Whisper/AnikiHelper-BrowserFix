using AnikiHelper.Services.WebBrowser;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AnikiHelper.Services.Spotify
{
    internal sealed class SpotifyListItem
    {
        public string Title { get; set; }
        public string Subtitle { get; set; }
        public string ImageUrl { get; set; }
        public ICommand Play { get; set; }

        /// <summary>Set on playlist rows (and Liked Songs) so X can open them.</summary>
        public string PlaylistId { get; set; }
        public string ContextUri { get; set; }
        public bool IsLiked { get; set; }

        /// <summary>Song rows: the track/episode URI (for Y: add to queue / Liked Songs).</summary>
        public string TrackUri { get; set; }

        /// <summary>Recently played rows: the playlist/album it was played from (X opens playlists).</summary>
        public string SourceContextUri { get; set; }
        public string SourceContextType { get; set; }

        /// <summary>Opened from a song's source: name and cover still have to be fetched.</summary>
        public bool NeedsDetails { get; set; }

        /// <summary>Album rows (X opens them like playlists).</summary>
        public bool IsAlbum { get; set; }

        /// <summary>Song rows: the album the song is on (X opens it).</summary>
        public string AlbumUri { get; set; }

        /// <summary>Playlist owner / album artists, shown under the big cover.</summary>
        public string Owner { get; set; }

        /// <summary>Artist rows (X opens the artist page).</summary>
        public bool IsArtist { get; set; }

        /// <summary>Song rows: the (first) artist, for "Go to artist".</summary>
        public string ArtistUri { get; set; }
    }

    /// <summary>
    /// Drop-down Spotify panel for the fullscreen theme: now playing, transport
    /// controls, like button, Recently played and the user's playlists. Fully
    /// controller-driven (input is routed here by the overlay input listener).
    /// </summary>
    internal sealed class AnikiSpotifyPanelService : IDisposable
    {
        private const double PanelWidth = 820;
        private const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";
        private const string GlyphPlay = "";
        private const string GlyphPause = "";
        private const string GlyphPrevious = "";
        private const string GlyphNext = "";
        private const string GlyphShuffle = "";
        private const string GlyphRepeatAll = "";
        private const string GlyphRepeatOne = "";
        private const string GlyphHeart = "";
        private const string GlyphHeartFill = "";
        private const string GlyphChevronDown = "";
        private const string GlyphChevronRight = "";

        private static readonly Brush Green = Frozen(Color.FromRgb(0x1D, 0xB9, 0x54));
        private static readonly Brush IconNormal = Frozen(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));

        private readonly ILogger logger;
        private readonly SpotifyApiClient api;
        private readonly Action<string> openInBrowser;
        private readonly Action closeBrowser;
        private readonly Func<bool> canShowNowPlaying;
        private readonly SpotifyNowPlayingToast nowPlayingToast;
        private DispatcherTimer watchTimer;
        private bool watching;
        private string watchedTrackUri;
        private bool watchBaselineSet;
        private readonly ObservableCollection<SpotifyListItem> recentItems = new ObservableCollection<SpotifyListItem>();
        private readonly ObservableCollection<SpotifyListItem> searchItems = new ObservableCollection<SpotifyListItem>();
        private Button searchButton;
        private TextBlock searchText;
        private FrameworkElement searchSection;
        private Button searchHeader;
        private TextBlock searchChevron;
        private ItemsControl searchList;
        private TextBlock searchStatus;
        private string lastSearch;
        private int searchVersion;
        private bool keyboardSessionOpen;

        /// <summary>
        /// Opens the Aniki on-screen keyboard: (initial text, on submit(text, _), on cancel).
        /// Set by the plugin; used by the search box.
        /// </summary>
        public Action<string, Action<string, bool>, Action> OpenKeyboard { get; set; }
        private readonly ObservableCollection<SpotifyListItem> playlistItems = new ObservableCollection<SpotifyListItem>();

        private Window window;
        private double targetTop;
        private FrameworkElement root;
        private TranslateTransform slide;
        private Grid mainView;
        private StackPanel setupView;
        private TextBlock setupTitle;
        private TextBlock setupText;
        private Button setupPrimary;
        private Button setupSecondary;
        private Image art;
        private Image backgroundArt;
        private Grid backgroundHost;
        private static ImageSource defaultBackground;
        private TextBlock titleText;
        private TextBlock artistText;
        private TextBlock deviceText;
        private Button heartButton;
        private Button shuffleButton;
        private Button previousButton;
        private Button playButton;
        private Button nextButton;
        private Button repeatButton;
        private Canvas progressTrack;
        private WaveProgressBar waveBar;
        private TextBlock elapsedText;
        private TextBlock durationText;
        private bool waveRunning;
        private TimeSpan lastWaveFrame;
        private readonly Stopwatch waveClock = Stopwatch.StartNew();
        private double lastWaveT = -1;
        private ScrollViewer listScroll;
        private Button recentHeader;
        private Button playlistsHeader;
        private TextBlock recentChevron;
        private TextBlock playlistsChevron;
        private ItemsControl recentList;
        private ItemsControl playlistList;
        private Button recentMoreButton;
        private readonly List<SpotifyListItem> recentAll = new List<SpotifyListItem>();

        /// <summary>Recently played shows 5 at a time; "•••" adds 5 more.</summary>
        private void ShowMoreRecent(int count, bool focusNew)
        {
            var first = recentItems.Count;
            foreach (var item in recentAll.Skip(first).Take(count).ToList())
            {
                recentItems.Add(item);
            }

            recentMoreButton.Visibility = recentItems.Count > 0 && recentItems.Count < recentAll.Count
                ? Visibility.Visible : Visibility.Collapsed;
            if (focusNew && recentItems.Count > first)
            {
                window?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var container = recentList.ItemContainerGenerator.ContainerFromIndex(first) as DependencyObject;
                    var button = container != null ? FindChild<ButtonBase>(container) : null;
                    if (button != null)
                    {
                        button.Focus();
                        Keyboard.Focus(button);
                        button.BringIntoView();
                    }
                }), DispatcherPriority.Loaded);
            }
            else if (focusNew)
            {
                FocusLater(recentHeader);
            }
        }
        private FrameworkElement libraryView;
        private FrameworkElement playlistView;
        private Image playlistCover;
        private TextBlock playlistTitle;
        private TextBlock playlistSubtitle;
        private TextBlock playlistStatus;
        private ItemsControl playlistTracksList;
        private readonly ObservableCollection<SpotifyListItem> artistLatest = new ObservableCollection<SpotifyListItem>();
        private readonly ObservableCollection<SpotifyListItem> artistAlbums = new ObservableCollection<SpotifyListItem>();
        private readonly ObservableCollection<SpotifyListItem> artistTop = new ObservableCollection<SpotifyListItem>();
        private FrameworkElement artistView;
        private ItemsControl artistLatestList;
        private ItemsControl artistAlbumsList;
        private ItemsControl artistTopList;
        private Button artistMoreButton;
        private FrameworkElement artistLatestHeader;
        private FrameworkElement artistAlbumsHeader;
        private FrameworkElement artistTopHeader;
        private string artistId;
        private string artistUri;
        private List<JObject> artistReleases = new List<JObject>();
        private int artistReleaseCursor;
        private readonly List<SpotifyListItem> artistLatestPending = new List<SpotifyListItem>();
        private readonly HashSet<string> artistLatestSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool artistMoreLoading;
        private readonly ObservableCollection<SpotifyListItem> playlistTracks = new ObservableCollection<SpotifyListItem>();
        private IInputElement playlistReturnFocus;
        private TextBlock playlistAuthor;
        private TextBlock playlistCoverGlyph;
        private SpotifyListItem openedItem;      // what the playlist/album view shows
        private SpotifyListItem parentItem;      // playlist to go back to (album opened from it)
        private int parentFocusIndex;
        private double playlistReturnOffset;
        private int playlistLoadVersion;
        private HashSet<string> hiddenPlaylists;
        private TextBlock listStatus;
        private Button queueButton;
        private FrameworkElement queueView;
        private ItemsControl queueList;
        private TextBlock queueStatus;
        private TextBlock queueSubtitle;
        private readonly ObservableCollection<SpotifyListItem> queueItems = new ObservableCollection<SpotifyListItem>();
        private DispatcherTimer queueTimer;
        private bool queueRefreshing;
        private bool queueIdle;
        private bool playerIdle;
        private bool activeDeviceIsThisPc;
        private string knownDesktopDeviceId;
        private bool localRefreshQueued;
        private DateTime lastWakeUtc = DateTime.MinValue;
        private string queueSignature;
        private IInputElement queueReturnFocus;
        private double queueReturnOffset;
        private Grid rootGrid;
        private Grid rowMenuLayer;
        private Border rowMenu;
        private Button menuQueueButton;
        private Button menuLikeButton;
        private Button menuArtistButton;
        private SpotifyListItem menuItem;
        private IInputElement menuReturnFocus;
        private Border toast;
        private TextBlock toastText;

        private DispatcherTimer pollTimer;
        private DispatcherTimer progressTimer;
        private DispatcherTimer toastTimer;
        private CancellationTokenSource signInCancellation;
        private bool polling;
        private bool closing;
        private bool listsLoaded;
        private bool signingIn;

        private string trackUri;
        private string currentImageUrl;
        private bool isPlaying;
        private bool shuffleOn;
        private string repeatState = "off";
        private bool liked;
        private double progressMs;
        private double durationMs;
        private DateTime progressStampUtc;
        private string userId;
        private string preferredDeviceId;

        private DateTime nextStickNavUtc = DateTime.MinValue;
        private int lastStickDirection;

        private object exclusiveGameController;
        private bool exclusivePreviousStandardProcessing;
        private bool exclusiveActive;

        public AnikiSpotifyPanelService(
            ILogger logger,
            string dataDirectory,
            Action<string> openInBrowser,
            Action closeBrowser,
            Func<bool> canShowNowPlaying)
        {
            this.logger = logger;
            this.openInBrowser = openInBrowser;
            this.closeBrowser = closeBrowser;
            this.canShowNowPlaying = canShowNowPlaying;
            api = new SpotifyApiClient(logger, dataDirectory);
            nowPlayingToast = new SpotifyNowPlayingToast(System.IO.Path.Combine(dataDirectory, "logo.png"));
            LogoPath = System.IO.Path.Combine(dataDirectory, "logo.png");
            AbductionPath = System.IO.Path.Combine(dataDirectory, "ufo_abduction.zip");
            InstallBundledEffects(dataDirectory);
            RunOnUi(StartNowPlayingWatcher);

            // Song changes come from Windows' media controls instantly, so the Web API is only
            // asked once per change (plus a slow safety check).
            mediaWatcher = new LocalMediaWatcher(logger);
            mediaWatcher.Changed += () =>
            {
                currentlyPlayingStale = true;
                RunOnUi(() => NowPlayingChanged?.Invoke());
                RunOnUi(OnLocalMediaChanged);
            };
            mediaWatcher.TrackChanged += () => RunOnUi(OnLocalTrackChanged);
            var ignoredStart = mediaWatcher.StartAsync();
        }

        // ======================= instant song changes =======================
        // Windows reports a new song the moment it starts (also when it is skipped from the phone
        // while this PC plays). Spotify's Web API lags behind by a second or two, and answering
        // straight away used to cache the *previous* song (stuck at 0:00) for up to a minute.
        // Now: the card shows at once from Windows' info, then the Web API is re-asked a few times
        // (at most ~5 requests over 7 s) until it reports the same song. When playback is on
        // another device, one check is made right when the current song should end.

        private static readonly int[] ConfirmDelaysMs = { 400, 900, 1500, 2300, 3200 };
        private string expectedTitle;
        private DateTime confirmUntilUtc = DateTime.MinValue;
        private DispatcherTimer confirmTimer;
        private int confirmStep;
        private DispatcherTimer trackEndTimer;
        private string trackEndUri;
        private int trackEndRepeats;

        // ======================= now playing card in the in-game overlay =======================
        // Top right while the Aniki Control Center is open over a game; it steps aside while the
        // Spotify panel is open and comes back when the panel closes.

        private SpotifyNowPlayingToast overlayCard;
        private bool overlayCardWanted;
        private bool overlayCardHooked;

        private Window overlayCardOwner;

        /// <param name="owner">The overlay window: the card is owned by it so it always stays above it.</param>
        public void ShowOverlayNowPlaying(Window owner)
        {
            RunOnUi(() =>
            {
                overlayCardWanted = true;
                overlayCardOwner = owner;
                if (!overlayCardHooked)
                {
                    overlayCardHooked = true;
                    NowPlayingChanged += () => RunOnUi(() =>
                    {
                        if (overlayCardWanted)
                        {
                            var ignored = RefreshOverlayCardAsync();
                        }
                    });
                }

                var t = RefreshOverlayCardAsync();
            });
        }

        public void HideOverlayNowPlaying()
        {
            RunOnUi(() =>
            {
                overlayCardWanted = false;
                overlayCard?.Hide();
            });
        }

        private async Task RefreshOverlayCardAsync()
        {
            try
            {
                if (!overlayCardWanted || IsOpen || !api.IsSignedIn)
                {
                    overlayCard?.HideImmediately();
                    return;
                }

                var body = await FetchCurrentlyPlayingAsync();
                if (!overlayCardWanted || IsOpen)
                {
                    return;
                }

                var item = body?["item"] as JObject;
                if (item == null)
                {
                    overlayCard?.Hide();
                    return;
                }

                var artists = item["artists"] as JArray;
                var artist = artists != null
                    ? string.Join(", ", artists.Select(a => (string)a["name"]).Where(n => !string.IsNullOrEmpty(n)))
                    : (string)item["show"]?["name"];
                var images = (item["album"]?["images"] ?? item["images"] ?? item["show"]?["images"]) as JArray;
                if (overlayCard == null)
                {
                    overlayCard = new SpotifyNowPlayingToast(LogoPath, ToastCorner.TopRight) { Pinned = true };
                }

                overlayCard.OwnerWindow = overlayCardOwner;

                overlayCard.Show(
                    (string)item["name"],
                    artist,
                    PickImage(images, 300),
                    (double?)body["progress_ms"] ?? 0,
                    (double?)item["duration_ms"] ?? 0,
                    (bool?)body["is_playing"] ?? false);
            }
            catch (Exception ex)
            {
                logger?.Debug("[AnikiHelper][Spotify] Overlay now playing card failed: " + ex.Message);
            }
        }

        private void OnLocalTrackChanged()
        {
            expectedTitle = mediaWatcher.Title;
            confirmUntilUtc = DateTime.UtcNow.AddSeconds(7);
            currentlyPlayingStale = true;
            confirmStep = 0;
            ShowInstantToast();
            ScheduleConfirm();
        }

        private void ScheduleConfirm()
        {
            if (confirmTimer == null)
            {
                confirmTimer = new DispatcherTimer(DispatcherPriority.Background);
                confirmTimer.Tick += async (s, e) =>
                {
                    confirmTimer.Stop();
                    await ConfirmTrackAsync();
                };
            }

            confirmTimer.Stop();
            confirmTimer.Interval = TimeSpan.FromMilliseconds(ConfirmDelaysMs[Math.Min(confirmStep, ConfirmDelaysMs.Length - 1)]);
            confirmTimer.Start();
        }

        private async Task ConfirmTrackAsync()
        {
            if (!api.IsSignedIn)
            {
                return;
            }

            JObject body = null;
            try
            {
                currentlyPlayingStale = true;
                body = await FetchCurrentlyPlayingAsync();
            }
            catch (Exception ex)
            {
                logger?.Debug("[AnikiHelper][Spotify] Song check failed: " + ex.Message);
            }

            var ok = MatchesExpected(body);
            confirmStep++;
            if (!ok && DateTime.UtcNow < confirmUntilUtc && confirmStep < ConfirmDelaysMs.Length)
            {
                ScheduleConfirm();
                return;
            }

            if (!ok)
            {
                logger?.Info("[AnikiHelper][Spotify] Spotify still reports another song than Windows ('" + expectedTitle + "'); will re-check.");
                currentlyPlayingStale = true;
            }

            confirmUntilUtc = DateTime.MinValue;
            try { NowPlayingChanged?.Invoke(); } catch { }
            if (IsOpen)
            {
                OnLocalMediaChanged();
            }
        }

        private bool MatchesExpected(JObject body)
        {
            var expected = expectedTitle;
            if (string.IsNullOrWhiteSpace(expected) || IsPlaceholderTitle(expected))
            {
                return true;
            }

            var name = (string)body?["item"]?["name"];
            return !string.IsNullOrEmpty(name) && TitlesMatch(name, expected);
        }

        private static string NormTitle(string value)
        {
            return new string((value ?? string.Empty).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        private static bool TitlesMatch(string a, string b)
        {
            var x = NormTitle(a);
            var y = NormTitle(b);
            if (x.Length == 0 || y.Length == 0)
            {
                return x == y;
            }

            return x == y || (Math.Min(x.Length, y.Length) >= 4 && (x.StartsWith(y) || y.StartsWith(x)));
        }

        private static bool IsPlaceholderTitle(string value)
        {
            var t = (value ?? string.Empty).Trim();
            return t.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
                   t.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase) ||
                   t.Equals("Spotify Premium", StringComparison.OrdinalIgnoreCase) ||
                   t.Equals("Advertisement", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The song card straight from Windows' info (title, artist, cover, position).</summary>
        private async void ShowInstantToast()
        {
            try
            {
                Func<bool> allowed = () => !IsOpen && !signingIn && api.IsSignedIn && watchBaselineSet &&
                                           mediaWatcher.IsPlaying && canShowNowPlaying?.Invoke() == true;
                var title = mediaWatcher.Title;
                if (!allowed() || string.IsNullOrWhiteSpace(title) || IsPlaceholderTitle(title))
                {
                    return;
                }

                var artist = mediaWatcher.Artist;
                var cover = await mediaWatcher.SaveThumbnailAsync();
                if (mediaWatcher.Title != title || !allowed())
                {
                    return;
                }

                nowPlayingToast.Show(title, artist, cover, mediaWatcher.PositionMs, mediaWatcher.DurationMs, true);
            }
            catch (Exception ex)
            {
                logger?.Debug("[AnikiHelper][Spotify] Instant song card failed: " + ex.Message);
            }
        }

        /// <summary>One check right when the current song should end (playback on another device).</summary>
        private void ScheduleTrackEnd(JObject body)
        {
            RunOnUi(() =>
            {
                if (trackEndTimer == null)
                {
                    trackEndTimer = new DispatcherTimer(DispatcherPriority.Background);
                    trackEndTimer.Tick += (s, e) =>
                    {
                        trackEndTimer.Stop();
                        currentlyPlayingStale = true;
                        try { NowPlayingChanged?.Invoke(); } catch { }
                        if (IsOpen)
                        {
                            OnLocalMediaChanged();
                        }
                    };
                }

                trackEndTimer.Stop();
                var playing = (bool?)body?["is_playing"] ?? false;
                var duration = (double?)body?["item"]?["duration_ms"];
                var progress = (double?)body?["progress_ms"];
                var uri = (string)body?["item"]?["uri"];
                // Playing here: Windows reports the change itself.
                if (!playing || !duration.HasValue || !progress.HasValue || (mediaWatcher != null && mediaWatcher.IsPlaying))
                {
                    return;
                }

                var remaining = duration.Value - progress.Value;
                if (remaining < 0 || remaining > 3600000)
                {
                    return;
                }

                if (uri == trackEndUri && remaining < 2000)
                {
                    // Spotify still says the old song is at its end: a few more tries, spaced out.
                    if (++trackEndRepeats > 3)
                    {
                        return;
                    }
                }
                else if (uri != trackEndUri)
                {
                    trackEndUri = uri;
                    trackEndRepeats = 0;
                }

                trackEndTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(remaining + 1200, remaining < 2000 ? 2500 : 0));
                trackEndTimer.Start();
            });
        }

        private readonly LocalMediaWatcher mediaWatcher;
        private bool currentlyPlayingStale = true;

        /// <summary>Raised on the UI thread the moment Spotify's song or play state changes on this PC.</summary>
        public event Action NowPlayingChanged;

        // ======================= song-change card =======================

        private void StartNowPlayingWatcher()
        {
            if (watchTimer != null)
            {
                return;
            }

            watchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
            watchTimer.Tick += async (s, e) => await WatchNowPlayingAsync();
            watchTimer.Start();
            NowPlayingChanged += async () => await WatchNowPlayingAsync();

            var prewarm = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(6) };
            prewarm.Tick += (s, e) =>
            {
                prewarm.Stop();
                try
                {
                    if (window == null && Application.Current?.MainWindow?.IsLoaded == true)
                    {
                        EnsureWindow();
                    }
                }
                catch
                {
                }
            };
            prewarm.Start();
        }

        private async Task WatchNowPlayingAsync()
        {
            if (watching)
            {
                return;
            }

            var allowed = false;
            try
            {
                allowed = !IsOpen && !signingIn && api.IsSignedIn && canShowNowPlaying?.Invoke() == true;
            }
            catch
            {
            }

            if (!allowed)
            {
                // Changes that happen elsewhere (in a game, the browser, this panel) are not announced later.
                watchBaselineSet = false;
                nowPlayingToast.HideImmediately();
                return;
            }

            watching = true;
            try
            {
                var body = await FetchCurrentlyPlayingAsync();
                var item = body?["item"] as JObject;
                var uri = (string)item?["uri"];
                var playingNow = (bool?)body?["is_playing"] ?? false;

                if (!watchBaselineSet)
                {
                    watchBaselineSet = true;
                    watchedTrackUri = uri;
                    return;
                }

                if (string.IsNullOrEmpty(uri) || uri == watchedTrackUri)
                {
                    return;
                }

                watchedTrackUri = uri;
                if (!playingNow || canShowNowPlaying?.Invoke() != true || IsOpen)
                {
                    return;
                }

                var artists = item["artists"] as JArray;
                var artist = artists != null
                    ? string.Join(", ", artists.Select(a => (string)a["name"]).Where(n => !string.IsNullOrEmpty(n)))
                    : (string)item["show"]?["name"];
                var images = (item["album"]?["images"] ?? item["images"] ?? item["show"]?["images"]) as JArray;

                nowPlayingToast.Show(
                    (string)item["name"],
                    artist,
                    PickImage(images, 300),
                    (double?)body["progress_ms"] ?? 0,
                    (double?)item["duration_ms"] ?? 0,
                    playingNow);
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Now playing check failed.");
            }
            finally
            {
                watching = false;
            }
        }

        // The user's logo.png for now-playing cards (used by the visualizer's own card).
        public string LogoPath { get; }

        /// <summary>Optional UFO animation for the visualizer's card (kept out of the repo).</summary>
        public string AbductionPath { get; }

        /// <summary>
        /// All the card effects (cow, alien, flames, waterfall) ship inside the plugin: copy them into
        /// the Spotify data folder whenever the bundled copy is different, so installing or updating
        /// the plugin is all it takes.
        /// </summary>
        private void InstallBundledEffects(string dataDirectory)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                foreach (var name in new[] { "ufo_abduction.zip", "ufo_alien.zip", "card_flames.zip", "card_water.zip" })
                {
                    try
                    {
                        byte[] bundled;
                        using (var res = typeof(AnikiSpotifyPanelService).Assembly.GetManifestResourceStream("AnikiHelper.Effects." + name))
                        {
                            if (res == null)
                            {
                                continue;
                            }

                            using (var ms = new System.IO.MemoryStream())
                            {
                                res.CopyTo(ms);
                                bundled = ms.ToArray();
                            }
                        }

                        var target = System.IO.Path.Combine(dataDirectory, name);
                        if (System.IO.File.Exists(target))
                        {
                            var current = System.IO.File.ReadAllBytes(target);
                            if (current.Length == bundled.Length && current.SequenceEqual(bundled))
                            {
                                continue;
                            }
                        }

                        System.IO.Directory.CreateDirectory(dataDirectory);
                        var temp = target + ".new";
                        System.IO.File.WriteAllBytes(temp, bundled);
                        if (System.IO.File.Exists(target))
                        {
                            System.IO.File.Replace(temp, target, null);
                        }
                        else
                        {
                            System.IO.File.Move(temp, target);
                        }

                        logger?.Info($"[AnikiHelper] Installed bundled effect {name}");
                    }
                    catch (Exception ex)
                    {
                        logger?.Warn(ex, $"[AnikiHelper] Couldn't install bundled effect {name}");
                    }
                }
            });
        }

        public event Action<bool> OpenStateChanged;

        public bool IsOpen { get; private set; }

        public bool IsSignedIn
        {
            get { return api.IsSignedIn; }
        }

        /// <summary>The raw "currently playing" response, for other views (e.g. the visualizer).</summary>
        public async Task<JObject> FetchCurrentlyPlayingAsync()
        {
            if (!api.IsSignedIn)
            {
                return null;
            }

            // Shared by the library toast, the visualizer and the AFK screen. With the Spotify app
            // on this PC, Windows reports changes, so the answer is reused until something changes
            // (checked anyway once a minute); otherwise (e.g. the phone is playing) every 15 s.
            var age = (DateTime.UtcNow - currentlyPlayingFetchedUtc).TotalSeconds;
            var cached = currentlyPlayingTask != null && currentlyPlayingTask.Status == TaskStatus.RanToCompletion
                ? currentlyPlayingTask.Result
                : null;
            var cachedPlaying = (bool?)cached?["is_playing"] ?? false;
            var localSession = mediaWatcher != null && mediaWatcher.HasSpotifySession;
            // Playing on this PC: Windows reports every change, so a minute is plenty. Playing on
            // another device (phone/speaker): 10 s, plus the check at the end of each song.
            var maxAge = mediaWatcher != null && mediaWatcher.IsPlaying ? 60 : cachedPlaying ? 10 : localSession ? 60 : 15;
            // Right after a song change, never reuse an answer that still names another song.
            var outdated = DateTime.UtcNow < confirmUntilUtc && cached != null && !MatchesExpected(cached) && age >= 0.8;
            if (currentlyPlayingTask != null && !currentlyPlayingStale && !outdated && age < maxAge)
            {
                return WithProgress(await currentlyPlayingTask);
            }

            if (currentlyPlayingTask != null && !currentlyPlayingTask.IsCompleted)
            {
                return WithProgress(await currentlyPlayingTask);
            }

            currentlyPlayingStale = false;
            currentlyPlayingFetchedUtc = DateTime.UtcNow;
            currentlyPlayingTask = FetchCurrentlyPlayingNowAsync();
            return await currentlyPlayingTask;
        }

        /// <summary>A reused answer, with the song position moved on by the time since it was fetched.</summary>
        private JObject WithProgress(JObject body)
        {
            if (body == null || !((bool?)body["is_playing"] ?? false) || body["progress_ms"] == null)
            {
                return body;
            }

            var copy = (JObject)body.DeepClone();
            var progress = (double)copy["progress_ms"] + (DateTime.UtcNow - currentlyPlayingFetchedUtc).TotalMilliseconds;
            var duration = (double?)copy["item"]?["duration_ms"];
            copy["progress_ms"] = duration.HasValue ? Math.Min(progress, duration.Value) : progress;
            return copy;
        }

        private Task<JObject> currentlyPlayingTask;
        private DateTime currentlyPlayingFetchedUtc;

        private async Task<JObject> FetchCurrentlyPlayingNowAsync()
        {
            var result = await api.SendAsync(HttpMethod.Get, "/me/player/currently-playing?additional_types=episode");
            var body = result.Body as JObject;
            ScheduleTrackEnd(body);
            return body;
        }

        // ======================= open / close =======================

        public void Toggle(FrameworkElement anchor)
        {
            RunOnUi(() =>
            {
                if (IsOpen)
                {
                    Close();
                }
                else
                {
                    Open(anchor);
                }
            });
        }

        private bool audioOnly;
        private Action audioOnlyClosed;

        /// <summary>
        /// Opens only the Playback devices / Mixer box (no Spotify panel), e.g. from the web
        /// browser. <paramref name="onClosed"/> runs after it closes, to give focus back.
        /// </summary>
        private Action overOverlayClosed;

        /// <summary>
        /// Opens the panel over the in-game overlay (Aniki Control Center). When it closes,
        /// <paramref name="onClosed"/> runs instead of bringing Playnite's window forward.
        /// </summary>
        public void OpenOverOverlay(Action onClosed)
        {
            RunOnUi(() =>
            {
                if (IsOpen || signingIn)
                {
                    return;
                }

                overOverlayClosed = onClosed;
                overlayCard?.HideImmediately();
                Open(null);
                if (!IsOpen)
                {
                    overOverlayClosed = null;
                    return;
                }

                try
                {
                    // The overlay is topmost too: re-assert so the panel sits above it.
                    window.Topmost = false;
                    window.Topmost = true;
                    window.Activate();
                }
                catch
                {
                }
            });
        }

        public void OpenAudioOnly(Action onClosed)
        {
            RunOnUi(() =>
            {
                if (IsOpen || signingIn)
                {
                    return;
                }

                audioOnly = true;
                audioOnlyClosed = onClosed;
                Open(null);
            });
        }

        public void Open(FrameworkElement anchor)
        {
            RunOnUi(() =>
            {
                if (IsOpen || signingIn)
                {
                    return;
                }

                if (audioOnlyClosed == null)
                {
                    audioOnly = false;
                }

                try
                {
                    EnsureWindow();
                    if (window.Owner == null && Application.Current?.MainWindow?.IsLoaded == true && Application.Current.MainWindow != window)
                    {
                        try { window.Owner = Application.Current.MainWindow; } catch { }
                    }

                    api.Reload();
                    PositionWindow(anchor);
                    closing = false;
                    IsOpen = true;
                    RememberPlayniteFocus();

                    // The A/Enter press that opened the panel can also reach it (as a pad state
                    // and/or a key). Ignore activation briefly so it can't pause or start a song.
                    lastActivateUtc = DateTime.UtcNow.AddMilliseconds(450);
                    window.BeginAnimation(Window.TopProperty, null);
                    window.Top = targetTop;
                    // Invisible until the first frame is drawn, so a stale frame from last time
                    // (or a half-painted panel) never flashes up.
                    slide.BeginAnimation(TranslateTransform.YProperty, null);
                    root.BeginAnimation(UIElement.OpacityProperty, null);
                    slide.Y = -OpenSlideDistance;
                    root.Opacity = 0;
                    StartMouseGate();
                    window.Show();
                    window.Activate();
                    AcquireExclusiveController();
                    OpenStateChanged?.Invoke(true);

                    // Slide + fade the panel inside a window that stays put. (Moving the window
                    // itself only repainted the parts that changed, so the wave bar showed up
                    // alone and the rest popped in at the end.)
                    var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
                    var slideIn = new DoubleAnimation(-OpenSlideDistance, 0, TimeSpan.FromMilliseconds(340)) { EasingFunction = ease };
                    var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
                    Timeline.SetDesiredFrameRate(slideIn, 60);
                    Timeline.SetDesiredFrameRate(fadeIn, 60);
                    slideUntilUtc = DateTime.UtcNow.AddMilliseconds(360);
                    SpotifyCoverLoader.Hold(380);
                    root.InvalidateVisual();
                    slide.BeginAnimation(TranslateTransform.YProperty, slideIn);
                    root.BeginAnimation(UIElement.OpacityProperty, fadeIn);

                    if (audioOnly)
                    {
                        root.Visibility = Visibility.Hidden;
                        OpenSide();
                    }
                    else
                    {
                        root.Visibility = Visibility.Visible;
                        UpdateViewForAuthState();
                    }
                }
                catch (Exception ex)
                {
                    logger?.Error(ex, "[AnikiHelper][Spotify] Failed to open the Spotify panel.");
                    IsOpen = false;
                    audioOnly = false;
                    audioOnlyClosed = null;
                }
            });
        }

        public void Close()
        {
            RunOnUi(() =>
            {
                if (!IsOpen || window == null || closing)
                {
                    return;
                }

                closing = true;
                IsOpen = false;
                StopMouseGate();
                SetMouseActive(false);
                StopTimers();
                CloseRowMenu(false);
                HideQueueView();
                CloseSide(false);
                ReleaseExclusiveController();
                var returnTo = audioOnly ? audioOnlyClosed : overOverlayClosed;
                if (overlayCardWanted)
                {
                    var back = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(320) };
                    back.Tick += (s, e) =>
                    {
                        back.Stop();
                        var ignored = RefreshOverlayCardAsync();
                    };
                    back.Start();
                }
                var wasAudioOnly = audioOnly || overOverlayClosed != null;
                audioOnly = false;
                audioOnlyClosed = null;
                overOverlayClosed = null;

                var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
                var anim = new DoubleAnimation(root.Opacity, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = easeIn };
                var slideOut = new DoubleAnimation(slide.Y, -OpenSlideDistance * 0.6, TimeSpan.FromMilliseconds(200)) { EasingFunction = easeIn };
                Timeline.SetDesiredFrameRate(anim, 60);
                Timeline.SetDesiredFrameRate(slideOut, 60);
                SpotifyCoverLoader.Hold(240);
                anim.Completed += (s, e) =>
                {
                    if (closing)
                    {
                        window.Hide();
                        window.BeginAnimation(Window.TopProperty, null);
                        slide.BeginAnimation(TranslateTransform.YProperty, null);
                        slide.Y = 0;
                        closing = false;
                        if (wasAudioOnly)
                        {
                            try { returnTo?.Invoke(); } catch { }
                        }
                        else
                        {
                            ActivatePlayniteMainWindow();
                            LogWindowStateSoon();
                        }
                    }
                };
                slide.BeginAnimation(TranslateTransform.YProperty, slideOut);
                root.BeginAnimation(UIElement.OpacityProperty, anim);
                OpenStateChanged?.Invoke(false);
                if (wasAudioOnly)
                {
                    try { returnTo?.Invoke(); } catch { }
                }
                else
                {
                    ActivatePlayniteMainWindow();
                }
            });
        }

        // ----- mouse gate: the panel only reacts to the mouse after it actually moves -----
        // A pointer that is parked (or hidden after 5 s idle) over the panel used to light up
        // whatever row/button sat under it. Hit-testing is off until the mouse moves while the
        // panel is open, and goes off again after 5 s without movement or on controller input.
        private DispatcherTimer mouseGate;
        private CursorPoint mouseGateLast;
        private DateTime mouseGateMoveUtc = DateTime.MinValue;
        private DateTime mouseGateOpenedUtc = DateTime.MinValue;

        private void StartMouseGate()
        {
            mouseGateOpenedUtc = DateTime.UtcNow;
            mouseGateMoveUtc = DateTime.MinValue;
            GetCursorPos(out mouseGateLast);
            SetMouseActive(false);
            if (mouseGate == null)
            {
                mouseGate = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(100) };
                mouseGate.Tick += (s, e) => MouseGateTick();
            }

            mouseGate.Start();
        }

        private void StopMouseGate()
        {
            mouseGate?.Stop();
        }

        private void MouseGateTick()
        {
            try
            {
                CursorPoint p;
                if (GetCursorPos(out p) && (p.X != mouseGateLast.X || p.Y != mouseGateLast.Y))
                {
                    mouseGateLast = p;
                    mouseGateMoveUtc = DateTime.UtcNow;
                }

                var active = mouseGateMoveUtc > mouseGateOpenedUtc &&
                             (DateTime.UtcNow - mouseGateMoveUtc).TotalSeconds < 5;
                SetMouseActive(active);
            }
            catch
            {
            }
        }

        /// <summary>Controller input: drop mouse hover until the mouse moves again.</summary>
        private void MouseGateControllerUsed()
        {
            if (mouseGateMoveUtc != DateTime.MinValue)
            {
                mouseGateMoveUtc = DateTime.MinValue;
                SetMouseActive(false);
            }
        }

        private void SetMouseActive(bool active)
        {
            var host = window?.Content as UIElement;
            if (host != null && host.IsHitTestVisible != active)
            {
                host.IsHitTestVisible = active;
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct CursorPoint
        {
            public int X;
            public int Y;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out CursorPoint point);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hwnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int count);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        // Diagnostics for the "screen stays dark after closing" report.
        private async void LogWindowStateSoon()
        {
            try
            {
                await Task.Delay(1500);
                var main = Application.Current?.MainWindow;
                var foreground = GetForegroundWindow();
                var title = new System.Text.StringBuilder(256);
                GetWindowText(foreground, title, title.Capacity);
                uint pid;
                GetWindowThreadProcessId(foreground, out pid);
                string process = "?";
                try { process = Process.GetProcessById((int)pid).ProcessName; } catch { }
                var others = string.Join(", ", (Application.Current?.Windows.OfType<Window>() ?? Enumerable.Empty<Window>())
                    .Where(w => w != null && w != main && w.IsVisible)
                    .Select(w => w.GetType().Name + "('" + w.Title + "', opacity " + w.Opacity.ToString("0.00") + ")"));
                logger?.Info(
                    "[AnikiHelper][Spotify][CloseCheck] MainActive=" + (main?.IsActive) +
                    " MainOpacity=" + (main?.Opacity.ToString("0.00")) +
                    " MainEnabled=" + (main?.IsEnabled) +
                    " Foreground='" + title + "' (" + process + ")" +
                    " OtherVisibleWindows=[" + others + "]");
            }
            catch
            {
            }
        }

        private void ActivatePlayniteMainWindow()
        {
            try
            {
                var main = Application.Current?.MainWindow;
                if (main == null || main == window)
                {
                    return;
                }

                // The theme hides parts of the library/hub while Playnite's window is inactive,
                // so focus must come back to it (not to whatever window was behind the panel).
                var handle = new System.Windows.Interop.WindowInteropHelper(main).Handle;
                if (handle != IntPtr.Zero)
                {
                    SetForegroundWindow(handle);
                }

                main.Activate();

                // Put focus back on whatever was selected before the panel opened. Focusing the
                // window itself leaves nothing selected, and the theme dims the library/hub then.
                var previous = previousPlayniteFocus as UIElement;
                previousPlayniteFocus = null;
                if (previous != null)
                {
                    main.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (previous.IsVisible && previous.Focusable && previous.IsEnabled)
                        {
                            previous.Focus();
                            Keyboard.Focus(previous);
                        }
                    }), DispatcherPriority.Input);
                }
            }
            catch
            {
            }
        }

        private IInputElement previousPlayniteFocus;

        private void RememberPlayniteFocus()
        {
            try
            {
                var main = Application.Current?.MainWindow;
                var focused = Keyboard.FocusedElement as DependencyObject;
                if (main != null && focused != null && main != window && Window.GetWindow(focused) == main)
                {
                    previousPlayniteFocus = (IInputElement)focused;
                }
            }
            catch
            {
            }
        }

        private void PositionWindow(FrameworkElement anchor)
        {
            var main = Application.Current?.MainWindow;
            double screenLeft = 0, screenTop = 0, screenWidth = SystemParameters.PrimaryScreenWidth, screenHeight = SystemParameters.PrimaryScreenHeight;

            try
            {
                if (main != null)
                {
                    var handle = new System.Windows.Interop.WindowInteropHelper(main).Handle;
                    var screen = System.Windows.Forms.Screen.FromHandle(handle);
                    var source = PresentationSource.FromVisual(main);
                    var toDip = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                    var topLeft = toDip.Transform(new Point(screen.Bounds.Left, screen.Bounds.Top));
                    var bottomRight = toDip.Transform(new Point(screen.Bounds.Right, screen.Bounds.Bottom));
                    screenLeft = topLeft.X;
                    screenTop = topLeft.Y;
                    screenWidth = bottomRight.X - topLeft.X;
                    screenHeight = bottomRight.Y - topLeft.Y;
                }
            }
            catch
            {
            }

            // Always centred horizontally on the screen, dropping down from the top edge.
            var centerX = screenLeft + screenWidth / 2;

            // Designed for a 1460x1000 area; shrink uniformly on smaller (or Windows-scaled) screens
            // so the panel and the volume box always fit.
            var scale = Math.Min(1.0, Math.Min(screenWidth / 1460.0, screenHeight / 1000.0));
            windowHost.LayoutTransform = new ScaleTransform(scale, scale);

            var width = PanelWidth;
            var height = Math.Min(1000, Math.Max(560, screenHeight * 0.85 / scale));
            var scaledWidth = width * scale;
            var left = Math.Max(screenLeft + 10, Math.Min(screenLeft + screenWidth - scaledWidth - 10, centerX - scaledWidth / 2));

            window.Width = (width + SideGap + SideWidth) * scale;
            window.Height = height * scale;
            window.Left = left;
            window.Top = screenTop;
            targetTop = screenTop;
            root.Width = width;
            root.Height = height;

            var sideTop = Math.Min(170, Math.Max(60, height - 620));
            sidePanel.Margin = new Thickness(width + SideGap, sideTop, 0, 0);
            sidePanel.Height = Math.Min(560, height - sideTop - 20);

            if (audioOnly)
            {
                // Just the volume box, dropping down at the top-left of the screen.
                window.Width = SideWidth * scale;
                window.Height = (sidePanel.Height + 40) * scale;
                window.Left = screenLeft + (40 * scale);
                sidePanel.Margin = new Thickness(0, 20, 0, 0);
            }
        }

        private Grid windowHost;
        private Border sidePanel;
        private TranslateTransform sideSlide;
        private TextBlock tabTitle;
        private TextBlock sideStatus;
        private ScrollViewer sideScroll;
        private ItemsControl audioList;
        private Button prevTabButton;
        private Button nextTabButton;
        private Button sideToggleButton;
        private DispatcherTimer sideRefreshTimer;
        private AudioMixerSource mixer;
        private readonly ObservableCollection<AudioEntry> audioEntries = new ObservableCollection<AudioEntry>();
        private bool showingMixer;

        private bool IsSideOpen
        {
            get { return sidePanel != null && sidePanel.Visibility == Visibility.Visible; }
        }

        private void BuildSidePanel()
        {
            sidePanel = (Border)XamlReader.Parse(SideXaml);
            sideSlide = (TranslateTransform)sidePanel.FindName("SideSlide");
            tabTitle = (TextBlock)sidePanel.FindName("TabTitle");
            sideStatus = (TextBlock)sidePanel.FindName("SideStatus");
            sideScroll = (ScrollViewer)sidePanel.FindName("SideScroll");
            audioList = (ItemsControl)sidePanel.FindName("AudioList");
            prevTabButton = (Button)sidePanel.FindName("PrevTabBtn");
            nextTabButton = (Button)sidePanel.FindName("NextTabBtn");
            audioList.ItemsSource = audioEntries;
            sidePanel.Visibility = Visibility.Collapsed;
            sidePanel.HorizontalAlignment = HorizontalAlignment.Left;
            sidePanel.VerticalAlignment = VerticalAlignment.Top;

            prevTabButton.Click += (s, e) => SwitchTab();
            nextTabButton.Click += (s, e) => SwitchTab();

            sideRefreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
            sideRefreshTimer.Tick += (s, e) =>
            {
                if (IsSideOpen && mixer != null)
                {
                    mixer.RefreshValues(audioEntries);
                }
            };
        }

        private void ToggleSide()
        {
            if (IsSideOpen)
            {
                CloseSide(true);
            }
            else
            {
                OpenSide();
            }
        }

        private void OpenSide()
        {
            if (sidePanel == null || IsSideOpen)
            {
                return;
            }

            if (mixer == null)
            {
                mixer = new AudioMixerSource(logger, api.DataDirectory);
                mixer.DeviceVolumeChanged += (key, volume, muted) => RunOnUi(() =>
                {
                    var entry = audioEntries.FirstOrDefault(e => e.Key == key);
                    entry?.UpdateFromSystem(volume);
                    entry?.UpdateMuteFromSystem(muted);
                });
                mixer.DevicesChanged += () => RunOnUi(ScheduleDeviceListReload);
            }

            mixer.StartWatching();

            sidePanel.Visibility = Visibility.Visible;
            sideToggleButton.Content = "";
            sidePanel.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
            sideSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-30, 0, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            LoadSideList();
            sideRefreshTimer.Start();
        }

        private void CloseSide(bool focusToggle)
        {
            if (sidePanel == null || !IsSideOpen)
            {
                return;
            }

            sideRefreshTimer.Stop();
            mixer?.StopWatching();
            sidePanel.BeginAnimation(UIElement.OpacityProperty, null);
            sidePanel.Visibility = Visibility.Collapsed;
            sideToggleButton.Content = "";
            if (focusToggle)
            {
                FocusLater(sideToggleButton);
            }
        }

        private DispatcherTimer deviceReloadTimer;

        // Devices often fire several notifications at once (plug-in, then default change);
        // wait a moment and rebuild the list once.
        private void ScheduleDeviceListReload()
        {
            if (!IsSideOpen || showingMixer)
            {
                return;
            }

            if (deviceReloadTimer == null)
            {
                deviceReloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                deviceReloadTimer.Tick += (s, e) =>
                {
                    deviceReloadTimer.Stop();
                    if (IsSideOpen && !showingMixer)
                    {
                        LoadSideList();
                    }
                };
            }

            deviceReloadTimer.Stop();
            deviceReloadTimer.Start();
        }

        private void SelectOutputDevice(AudioEntry entry)
        {
            if (entry == null || entry.SliderEnabled || string.IsNullOrEmpty(entry.DeviceId))
            {
                return;
            }

            if (mixer.SwitchOutputTo(entry.DeviceId))
            {
                LoadSideList();
                ShowToast("Sound now plays on " + entry.Name);
            }
            else
            {
                ShowToast("Windows wouldn't switch to that device.");
            }
        }

        private void SwitchTab()
        {
            showingMixer = !showingMixer;
            LoadSideList();
        }

        private void LoadSideList()
        {
            tabTitle.Text = showingMixer ? "Mixer" : "Playback devices";
            audioEntries.Clear();
            var entries = showingMixer ? mixer.GetApps() : mixer.GetDevices();
            foreach (var entry in entries)
            {
                if (entry.IsSelectable)
                {
                    var picked = entry;
                    entry.Select = new RelayCommand(() => SelectOutputDevice(picked));
                }

                audioEntries.Add(entry);
            }

            sideStatus.Text = showingMixer ? "No apps are playing sound." : "No playback devices found.";
            sideStatus.Visibility = audioEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            sideScroll.ScrollToTop();

            // Land on the first slider; fall back to the tab arrow.
            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                var firstSlider = FindFirst<Slider>(audioList);
                FocusLater(firstSlider != null ? (UIElement)firstSlider : nextTabButton);
            }), DispatcherPriority.Loaded);
        }

        private static T FindFirst<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null)
            {
                return null;
            }

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var match = child as T ?? FindFirst<T>(child);
                if (match != null)
                {
                    return match;
                }
            }

            return null;
        }

        // ======================= devices / mixer side box =======================

        private const double SideWidth = 460;
        private const double SideGap = 18;

        private const string SideXaml = @"
<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
        xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
        Width='460' Background='#F2141414' BorderBrush='#F0FFFFFF' BorderThickness='3'
        CornerRadius='18' Padding='18,16,14,16'
        TextElement.FontFamily='Segoe UI Variable Display, Segoe UI'>
  <Border.RenderTransform>
    <TranslateTransform x:Name='SideSlide'/>
  </Border.RenderTransform>
  <Border.Resources>
    <Style x:Key='SmallIconBtn' TargetType='Button'>
      <Setter Property='Foreground' Value='#FFFFFF'/>
      <Setter Property='FontFamily' Value='Segoe Fluent Icons, Segoe MDL2 Assets'/>
      <Setter Property='FontSize' Value='22'/>
      <Setter Property='Width' Value='54'/>
      <Setter Property='Height' Value='54'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Button'>
            <Border x:Name='Bd' Background='Transparent' CornerRadius='27' BorderThickness='3' BorderBrush='Transparent'>
              <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsMouseOver' Value='True'>
                <Setter TargetName='Bd' Property='Background' Value='#22FFFFFF'/>
              </Trigger>
              <Trigger Property='IsKeyboardFocused' Value='True'>
                <Setter TargetName='Bd' Property='Background' Value='#30FFFFFF'/>
                <Setter TargetName='Bd' Property='BorderBrush' Value='#1DB954'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='VolumeSlider' TargetType='Slider'>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Minimum' Value='0'/>
      <Setter Property='Maximum' Value='100'/>
      <Setter Property='SmallChange' Value='2'/>
      <Setter Property='LargeChange' Value='5'/>
      <Setter Property='IsMoveToPointEnabled' Value='True'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Slider'>
            <Border x:Name='Frame' Padding='10,2' CornerRadius='17' BorderThickness='2' BorderBrush='Transparent' Background='Transparent'>
              <Grid Height='30'>
                <Border Height='6' CornerRadius='3' Background='#33FFFFFF' VerticalAlignment='Center'/>
                <Track x:Name='PART_Track'>
                  <Track.DecreaseRepeatButton>
                    <RepeatButton Command='Slider.DecreaseLarge' Focusable='False' IsTabStop='False'>
                      <RepeatButton.Template>
                        <ControlTemplate TargetType='RepeatButton'>
                          <Grid Background='Transparent'>
                            <Border Height='6' CornerRadius='3' Background='#5EE3E8' VerticalAlignment='Center'/>
                          </Grid>
                        </ControlTemplate>
                      </RepeatButton.Template>
                    </RepeatButton>
                  </Track.DecreaseRepeatButton>
                  <Track.IncreaseRepeatButton>
                    <RepeatButton Command='Slider.IncreaseLarge' Focusable='False' IsTabStop='False'>
                      <RepeatButton.Template>
                        <ControlTemplate TargetType='RepeatButton'>
                          <Grid Background='Transparent'/>
                        </ControlTemplate>
                      </RepeatButton.Template>
                    </RepeatButton>
                  </Track.IncreaseRepeatButton>
                  <Track.Thumb>
                    <Thumb Focusable='False'>
                      <Thumb.Template>
                        <ControlTemplate TargetType='Thumb'>
                          <Ellipse Width='20' Height='20' Fill='#FFFFFF'/>
                        </ControlTemplate>
                      </Thumb.Template>
                    </Thumb>
                  </Track.Thumb>
                </Track>
              </Grid>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsKeyboardFocused' Value='True'>
                <Setter TargetName='Frame' Property='BorderBrush' Value='#1DB954'/>
                <Setter TargetName='Frame' Property='Background' Value='#1FFFFFFF'/>
              </Trigger>
              <Trigger Property='IsEnabled' Value='False'>
                <Setter TargetName='Frame' Property='Opacity' Value='0.3'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='DeviceNameBtn' TargetType='Button'>
      <Setter Property='Foreground' Value='#FFFFFF'/>
      <Setter Property='FontSize' Value='21'/>
      <Setter Property='HorizontalAlignment' Value='Center'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Button'>
            <Border x:Name='Bd' Background='Transparent' CornerRadius='10' BorderThickness='2'
                    BorderBrush='Transparent' Padding='12,3'>
              <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <MultiTrigger>
                <MultiTrigger.Conditions>
                  <Condition Property='IsMouseOver' Value='True'/>
                  <Condition Property='IsEnabled' Value='True'/>
                </MultiTrigger.Conditions>
                <Setter TargetName='Bd' Property='Background' Value='#1FFFFFFF'/>
              </MultiTrigger>
              <Trigger Property='IsKeyboardFocused' Value='True'>
                <Setter TargetName='Bd' Property='Background' Value='#2EFFFFFF'/>
                <Setter TargetName='Bd' Property='BorderBrush' Value='#1DB954'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style TargetType='ScrollBar'>
      <Setter Property='Width' Value='8'/>
      <Setter Property='MinWidth' Value='8'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='ScrollBar'>
            <Grid>
              <Border CornerRadius='4' Background='#26FFFFFF'/>
              <Track x:Name='PART_Track' IsDirectionReversed='True'>
                <Track.Thumb>
                  <Thumb>
                    <Thumb.Template>
                      <ControlTemplate TargetType='Thumb'>
                        <Border CornerRadius='4' Background='#F2D94A'/>
                      </ControlTemplate>
                    </Thumb.Template>
                  </Thumb>
                </Track.Thumb>
              </Track>
            </Grid>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <DataTemplate x:Key='AudioRow'>
      <StackPanel Margin='0,6,0,12'>
        <Button Style='{StaticResource DeviceNameBtn}' Command='{Binding Select}'
                IsEnabled='{Binding IsSelectable}'>
          <TextBlock Text='{Binding Name}' TextTrimming='CharacterEllipsis'/>
        </Button>
        <Grid Margin='0,6,0,0'>
          <Grid.ColumnDefinitions>
            <ColumnDefinition Width='Auto'/>
            <ColumnDefinition Width='*'/>
            <ColumnDefinition Width='56'/>
          </Grid.ColumnDefinitions>
          <Button Command='{Binding ToggleMute}' IsEnabled='{Binding CanMute}' Focusable='False'
                  Cursor='Hand' VerticalAlignment='Stretch' Margin='0' Padding='4,0'>
            <Button.Template>
              <ControlTemplate TargetType='Button'>
                <Border Background='Transparent' Padding='{TemplateBinding Padding}'>
                  <TextBlock Text='{Binding IconGlyph}' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='20'
                             Width='24' Height='20' LineHeight='20' LineStackingStrategy='BlockLineHeight'
                             TextAlignment='Left' VerticalAlignment='Center' Foreground='{Binding IconBrush}'/>
                </Border>
              </ControlTemplate>
            </Button.Template>
          </Button>
          <Slider Grid.Column='1' Margin='6,0' Style='{StaticResource VolumeSlider}'
                  IsEnabled='{Binding SliderEnabled}'
                  Value='{Binding Volume, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}'/>
          <TextBlock Grid.Column='2' Text='{Binding Percent}' FontSize='17' Foreground='#CFCFCF'
                     VerticalAlignment='Center' TextAlignment='Right'/>
        </Grid>
      </StackPanel>
    </DataTemplate>
  </Border.Resources>
  <DockPanel>
    <Grid DockPanel.Dock='Top' Margin='0,0,4,10'>
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width='Auto'/>
        <ColumnDefinition Width='*'/>
        <ColumnDefinition Width='Auto'/>
      </Grid.ColumnDefinitions>
      <Button x:Name='PrevTabBtn' Style='{StaticResource SmallIconBtn}' Content='&#xE76B;'/>
      <TextBlock x:Name='TabTitle' Grid.Column='1' FontSize='25' FontWeight='SemiBold' Foreground='#FFFFFF'
                 HorizontalAlignment='Center' VerticalAlignment='Center' Text='Playback devices'/>
      <Button x:Name='NextTabBtn' Grid.Column='2' Style='{StaticResource SmallIconBtn}' Content='&#xE76C;'/>
    </Grid>
    <TextBlock x:Name='SideStatus' DockPanel.Dock='Bottom' FontSize='16' Foreground='#9A9A9A'
               HorizontalAlignment='Center' Margin='0,8,0,0' Visibility='Collapsed'/>
    <ScrollViewer x:Name='SideScroll' Focusable='False' VerticalScrollBarVisibility='Visible'
                  HorizontalScrollBarVisibility='Disabled' PanningMode='VerticalOnly'>
      <ItemsControl x:Name='AudioList' Focusable='False' Margin='0,0,10,0'
                    ItemTemplate='{StaticResource AudioRow}'
                    KeyboardNavigation.DirectionalNavigation='Continue'/>
    </ScrollViewer>
  </DockPanel>
</Border>";

        // ======================= window construction =======================

        [StructLayout(LayoutKind.Sequential)]
        private struct DwmMargins
        {
            public int Left;
            public int Right;
            public int Top;
            public int Bottom;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins margins);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>See-through window composited by the desktop window manager on the GPU.</summary>
        internal static void EnableCompositorTransparency(Window target, ILogger log)
        {
            try
            {
                var hwnd = new WindowInteropHelper(target).Handle;
                var source = HwndSource.FromHwnd(hwnd);
                if (source?.CompositionTarget != null)
                {
                    source.CompositionTarget.BackgroundColor = Colors.Transparent;
                }

                var margins = new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                var hr = DwmExtendFrameIntoClientArea(hwnd, ref margins);

                // Windows 11: no rounded window corners or border around the (invisible) frame.
                var noRound = 1;
                DwmSetWindowAttribute(hwnd, 33, ref noRound, sizeof(int));
                var noBorder = unchecked((int)0xFFFFFFFE);
                DwmSetWindowAttribute(hwnd, 34, ref noBorder, sizeof(int));
                log?.Info("[AnikiHelper][Spotify] Panel window composited by DWM (hr=0x" + hr.ToString("X") + ").");
            }
            catch (Exception ex)
            {
                log?.Warn(ex, "[AnikiHelper][Spotify] Couldn't set up compositor transparency.");
            }
        }

        private void EnsureWindow()
        {
            if (window != null)
            {
                return;
            }

            root = (FrameworkElement)XamlReader.Parse(PanelXaml);
            slide = (TranslateTransform)root.FindName("Slide");
            mainView = (Grid)root.FindName("MainView");
            setupView = (StackPanel)root.FindName("SetupView");
            setupTitle = (TextBlock)root.FindName("SetupTitle");
            setupText = (TextBlock)root.FindName("SetupText");
            setupPrimary = (Button)root.FindName("SetupPrimary");
            setupSecondary = (Button)root.FindName("SetupSecondary");
            art = (Image)root.FindName("Art");
            backgroundArt = (Image)root.FindName("BgArt");
            backgroundHost = (Grid)root.FindName("BgHost");
            lastBackgroundSource = GetDefaultBackground();
            backgroundArt.Source = BlurToBitmap(lastBackgroundSource as BitmapSource) ?? lastBackgroundSource;
            root.SizeChanged += (s, e) =>
            {
                // Round only the bottom corners: push the top ones above the panel.
                var w = e.NewSize.Width;
                var h = e.NewSize.Height;
                backgroundHost.Clip = new RectangleGeometry(new Rect(0, -24, w, h + 24), 20, 20);
            };
            titleText = (TextBlock)root.FindName("TitleText");
            artistText = (TextBlock)root.FindName("ArtistText");
            deviceText = (TextBlock)root.FindName("DeviceText");
            heartButton = (Button)root.FindName("HeartBtn");
            shuffleButton = (Button)root.FindName("ShuffleBtn");
            previousButton = (Button)root.FindName("PrevBtn");
            playButton = (Button)root.FindName("PlayBtn");
            nextButton = (Button)root.FindName("NextBtn");
            repeatButton = (Button)root.FindName("RepeatBtn");
            progressTrack = (Canvas)root.FindName("ProgressTrack");
            waveBar = new WaveProgressBar(progressTrack);
            elapsedText = (TextBlock)root.FindName("ElapsedText");
            durationText = (TextBlock)root.FindName("DurationText");
            listScroll = (ScrollViewer)root.FindName("ListScroll");
            recentHeader = (Button)root.FindName("RecentHeader");
            playlistsHeader = (Button)root.FindName("PlaylistsHeader");
            recentChevron = (TextBlock)root.FindName("RecentChevron");
            playlistsChevron = (TextBlock)root.FindName("PlaylistsChevron");
            recentList = (ItemsControl)root.FindName("RecentList");
            playlistList = (ItemsControl)root.FindName("PlaylistList");
            listStatus = (TextBlock)root.FindName("ListStatus");
            libraryView = (FrameworkElement)root.FindName("LibraryView");
            playlistView = (FrameworkElement)root.FindName("PlaylistView");
            playlistCover = (Image)root.FindName("PlaylistCover");
            playlistTitle = (TextBlock)root.FindName("PlaylistTitle");
            playlistSubtitle = (TextBlock)root.FindName("PlaylistSubtitle");
            playlistAuthor = (TextBlock)root.FindName("PlaylistAuthor");
            playlistCoverGlyph = (TextBlock)root.FindName("PlaylistCoverGlyph");
            playlistStatus = (TextBlock)root.FindName("PlaylistStatus");
            playlistTracksList = (ItemsControl)root.FindName("PlaylistTracks");
            playlistTracksList.ItemsSource = playlistTracks;
            artistView = (FrameworkElement)root.FindName("ArtistView");
            artistLatestList = (ItemsControl)root.FindName("ArtistLatest");
            artistAlbumsList = (ItemsControl)root.FindName("ArtistAlbums");
            artistTopList = (ItemsControl)root.FindName("ArtistTop");
            artistMoreButton = (Button)root.FindName("ArtistMoreBtn");
            artistLatestHeader = (FrameworkElement)root.FindName("ArtistLatestHeader");
            artistAlbumsHeader = (FrameworkElement)root.FindName("ArtistAlbumsHeader");
            artistTopHeader = (FrameworkElement)root.FindName("ArtistTopHeader");
            artistLatestList.ItemsSource = artistLatest;
            artistAlbumsList.ItemsSource = artistAlbums;
            artistTopList.ItemsSource = artistTop;
            artistMoreButton.Click += async (s, e) => await LoadMoreLatestAsync(5, true);
            toast = (Border)root.FindName("Toast");
            toastText = (TextBlock)root.FindName("ToastText");
            rootGrid = (Grid)root.FindName("RootGrid");
            queueButton = (Button)root.FindName("QueueBtn");
            queueView = (FrameworkElement)root.FindName("QueueView");
            queueList = (ItemsControl)root.FindName("QueueList");
            queueStatus = (TextBlock)root.FindName("QueueStatus");
            queueSubtitle = (TextBlock)root.FindName("QueueSubtitle");
            queueList.ItemsSource = queueItems;
            queueButton.Click += (s, e) => OpenQueueView();
            rowMenuLayer = (Grid)root.FindName("RowMenuLayer");
            rowMenu = (Border)root.FindName("RowMenu");
            menuQueueButton = (Button)root.FindName("MenuQueueBtn");
            menuLikeButton = (Button)root.FindName("MenuLikeBtn");
            menuQueueButton.Click += async (s, e) => await MenuAddToQueueAsync();
            menuLikeButton.Click += async (s, e) => await MenuAddToLikedAsync();
            menuArtistButton = (Button)root.FindName("MenuArtistBtn");
            menuArtistButton.Click += (s, e) => MenuGoToArtist();
            rowMenuLayer.MouseLeftButtonDown += (s, e) =>
            {
                if (ReferenceEquals(e.OriginalSource, rowMenuLayer))
                {
                    CloseRowMenu(true);
                }
            };

            recentList.ItemsSource = recentItems;
            playlistList.ItemsSource = playlistItems;
            searchButton = (Button)root.FindName("SearchBtn");
            searchText = (TextBlock)root.FindName("SearchText");
            searchSection = (FrameworkElement)root.FindName("SearchSection");
            searchHeader = (Button)root.FindName("SearchHeader");
            searchChevron = (TextBlock)root.FindName("SearchChevron");
            searchList = (ItemsControl)root.FindName("SearchList");
            searchStatus = (TextBlock)root.FindName("SearchStatus");
            searchList.ItemsSource = searchItems;
            searchChevron.Text = GlyphChevronDown;
            searchButton.Click += (s, e) => OpenSearchKeyboard();
            searchHeader.Click += (s, e) => ToggleSection(searchList, searchChevron);

            heartButton.Content = GlyphHeart;
            shuffleButton.Content = GlyphShuffle;
            previousButton.Content = GlyphPrevious;
            playButton.Content = GlyphPlay;
            nextButton.Content = GlyphNext;
            repeatButton.Content = GlyphRepeatAll;
            recentChevron.Text = GlyphChevronDown;
            playlistsChevron.Text = GlyphChevronDown;

            heartButton.Click += async (s, e) => await ToggleLikeAsync();
            shuffleButton.Click += async (s, e) => await ToggleShuffleAsync();
            previousButton.Click += async (s, e) => await PreviousAsync();
            playButton.Click += async (s, e) => await TogglePlayAsync();
            nextButton.Click += async (s, e) => await NextAsync();
            repeatButton.Click += async (s, e) => await CycleRepeatAsync();
            recentHeader.Click += (s, e) => ToggleSection((FrameworkElement)root.FindName("RecentSection"), recentChevron);
            recentMoreButton = (Button)root.FindName("RecentMoreBtn");
            recentMoreButton.Click += (s, e) => ShowMoreRecent(5, true);
            playlistsHeader.Click += (s, e) => ToggleSection((FrameworkElement)root.FindName("PlaylistScroll"), playlistsChevron);
            setupPrimary.Click += (s, e) => OnSetupPrimary();
            setupSecondary.Click += (s, e) => OnSetupSecondary();
            progressTrack.SizeChanged += (s, e) => UpdateProgressBar();

            // Transparency through the desktop compositor (on the GPU) instead of a WPF "layered"
            // window: a layered window is drawn on the CPU and copied whole to Windows on every
            // change and every step of the slide, which made the large panel open and close
            // with stutter. Here the slide just moves an already-composited surface.
            window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = false,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize,
                Topmost = true,
                ShowActivated = true,
                Title = "Spotify"
            };
            window.SourceInitialized += (s, e) => EnableCompositorTransparency(window, logger);

            sideToggleButton = (Button)root.FindName("SideToggleBtn");
            sideToggleButton.Content = "\uE76C";
            sideToggleButton.Click += (s, e) => ToggleSide();
            BuildSidePanel();
            root.HorizontalAlignment = HorizontalAlignment.Left;
            root.VerticalAlignment = VerticalAlignment.Top;
            windowHost = new Grid();
            KeyboardNavigation.SetDirectionalNavigation(windowHost, KeyboardNavigationMode.Contained);
            KeyboardNavigation.SetTabNavigation(windowHost, KeyboardNavigationMode.Cycle);
            windowHost.Children.Add(root);
            windowHost.Children.Add(sidePanel);
            window.Content = windowHost;

            try
            {
                var main = Application.Current?.MainWindow;
                if (main != null && main.IsLoaded)
                {
                    window.Owner = main;
                }
            }
            catch
            {
            }

            window.GotKeyboardFocus += (s, e) =>
            {
                var element = e.NewFocus as FrameworkElement;
                if (element != null && (IsInside(element, listScroll) || IsInside(element, sideScroll)))
                {
                    element.BringIntoView(new Rect(0, -60, element.ActualWidth, element.ActualHeight + 120));
                }
            };
            window.PreviewKeyDown += Window_PreviewKeyDown;
            if (!keyboardHookAttached)
            {
                // Keys pressed while another Playnite window (the library, the visualizer) has
                // keyboard focus never reach the panel. Catch them app-wide while it's open.
                keyboardHookAttached = true;
                InputManager.Current.PreProcessInput += OnAppPreProcessInput;
            }

            window.Closed += (s, e) =>
            {
                // Window was closed for real (Alt+F4 or Playnite shutting down): reset.
                var wasOpen = IsOpen;
                IsOpen = false;
                closing = false;
                StopMouseGate();
                StopTimers();
                ReleaseExclusiveController();
                window = null;
                if (wasOpen)
                {
                    OpenStateChanged?.Invoke(false);
                }
            };

            pollTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            pollTimer.Tick += async (s, e) => await RefreshPlayerAsync();
            // Once a second, in whole pixels: the panel is a transparent window that Windows
            // copies whole on every change; 5 sub-pixel updates a second stole frames from the
            // visualizer underneath.
            progressTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1000) };
            progressTimer.Tick += (s, e) => UpdateProgressBar();
            toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            toastTimer.Tick += (s, e) =>
            {
                toastTimer.Stop();
                toast.Visibility = Visibility.Collapsed;
            };
        }

        private static bool IsInside(DependencyObject element, DependencyObject container)
        {
            var current = element;
            while (current != null)
            {
                if (current == container)
                {
                    return true;
                }

                current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
            }

            return false;
        }

        // Playnite/Steam also turn the controller into arrow/Enter key presses. Handle those here
        // through the same de-duplicated path as controller events, so one press = one action
        // (otherwise WPF's own key navigation moves a second time and buttons click twice).
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            WakeIdlePolling();
            switch (e.Key)
            {
                case Key.Up:
                case Key.Down:
                case Key.Left:
                case Key.Right:
                    e.Handled = true;
                    if (!e.IsRepeat)
                    {
                        Move(e.Key == Key.Up ? FocusNavigationDirection.Up
                            : e.Key == Key.Down ? FocusNavigationDirection.Down
                            : e.Key == Key.Left ? FocusNavigationDirection.Left
                            : FocusNavigationDirection.Right);
                    }

                    break;
                case Key.Enter:
                case Key.Space:
                    e.Handled = true;
                    if (!e.IsRepeat)
                    {
                        ActivateFocused();
                    }

                    break;
                case Key.Escape:
                case Key.Back:
                case Key.BrowserBack:
                    e.Handled = true;
                    KeyboardBack();
                    break;
                case Key.MediaPlayPause:
                    e.Handled = true;
                    var ignored = TogglePlayAsync();
                    break;
            }
        }

        private DateTime lastActivateUtc = DateTime.MinValue;
        private DateTime lastBackUtc = DateTime.MinValue;
        private bool keyboardHookAttached;

        // Esc / Backspace: step back (playlist -> list, side tab -> main), then close.
        private void KeyboardBack()
        {
            if ((DateTime.UtcNow - lastBackUtc).TotalMilliseconds <= 250)
            {
                return;
            }

            lastBackUtc = DateTime.UtcNow;
            if (IsRowMenuOpen)
            {
                CloseRowMenu(true);
            }
            else if (audioOnly)
            {
                Close();
            }
            else if (IsQueueViewOpen && !IsSideFocused())
            {
                CloseQueueView();
            }
            else if (IsPlaylistViewOpen && !IsSideFocused())
            {
                ClosePlaylistView();
            }
            else if (IsSideOpen)
            {
                CloseSide(true);
            }
            else
            {
                Close();
            }
        }

        private void OnAppPreProcessInput(object sender, PreProcessInputEventArgs e)
        {
            try
            {
                var key = e.StagingItem.Input as KeyEventArgs;
                if (key == null || key.RoutedEvent != Keyboard.PreviewKeyDownEvent || !IsOpen || window == null || closing || keyboardSessionOpen)
                {
                    return;
                }

                // Focus is inside the panel: its own key handler takes care of it.
                var focused = Keyboard.FocusedElement as DependencyObject;
                if (focused != null && Window.GetWindow(focused) == window)
                {
                    return;
                }

                var k = key.Key == Key.System ? key.SystemKey : key.Key;
                switch (k)
                {
                    case Key.Escape:
                    case Key.Back:
                    case Key.BrowserBack:
                        e.Cancel();
                        if (!key.IsRepeat)
                        {
                            KeyboardBack();
                        }

                        break;
                    case Key.Up:
                    case Key.Down:
                    case Key.Left:
                    case Key.Right:
                    case Key.Enter:
                    case Key.Space:
                        // Pull keyboard focus back into the panel so the next press works there.
                        e.Cancel();
                        window.Activate();
                        if (!(Keyboard.FocusedElement is DependencyObject now && Window.GetWindow(now) == window))
                        {
                            windowHost.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                        }

                        break;
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Keyboard hook failed.");
            }
        }

        private void ActivateFocused()
        {
            var now = DateTime.UtcNow;
            if ((now - lastActivateUtc).TotalMilliseconds < 250)
            {
                return;
            }

            lastActivateUtc = now;
            // A on a volume slider toggles mute (same as clicking the speaker icon).
            var focusedSlider = Keyboard.FocusedElement as Slider;
            var sliderEntry = focusedSlider?.DataContext as AudioEntry;
            if (sliderEntry != null && sliderEntry.CanMute && IsInside(focusedSlider, windowHost))
            {
                sliderEntry.SetMuted(!sliderEntry.IsMuted);
                return;
            }

            var button = Keyboard.FocusedElement as ButtonBase;
            if (button != null && IsInside(button, windowHost))
            {
                Invoke(button);
            }
            else
            {
                FocusLater(mainView.Visibility == Visibility.Visible ? playButton : setupPrimary);
            }
        }

        // ======================= search =======================

        /// <summary>
        /// Search uses Playnite's own fullscreen keyboard (the one the library search uses, styled
        /// by the theme). The panel steps aside while it's up and hands the controller back to
        /// Playnite, then comes back with the results.
        /// </summary>
        private void OpenSearchKeyboard()
        {
            if (keyboardSessionOpen || window == null || !IsOpen)
            {
                return;
            }

            keyboardSessionOpen = true;
            // Let the press that opened it finish first, so it can't type into the keyboard.
            window.Dispatcher.BeginInvoke(new Action(RunPlayniteSearchKeyboard), DispatcherPriority.Background);
        }

        private void RunPlayniteSearchKeyboard()
        {
            var wasVisible = window != null && window.IsVisible;
            string query = null;
            var submitted = false;
            var failed = false;
            try
            {
                ReleaseExclusiveController();
                // The panel stays on screen; Playnite's keyboard opens on top of it.
                window.Topmost = false;
                var raise = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                var ticks = 0;
                raise.Tick += (s, e) =>
                {
                    // SelectString runs a nested message loop, so this still ticks while it's open.
                    if (++ticks > 75)
                    {
                        raise.Stop();
                        return;
                    }

                    foreach (Window w in Application.Current.Windows)
                    {
                        if (w != window && w != Application.Current.MainWindow && w.IsVisible &&
                            w.GetType().FullName.StartsWith("Playnite.", StringComparison.Ordinal))
                        {
                            w.Topmost = true;
                            w.Activate();
                            raise.Stop();
                            return;
                        }
                    }
                };
                raise.Start();
                var result = global::Playnite.SDK.API.Instance.Dialogs.SelectString(
                    "Search Spotify", "Spotify", lastSearch ?? string.Empty);
                raise.Stop();
                submitted = result != null && result.Result;
                query = result?.SelectedString;
            }
            catch (Exception ex)
            {
                failed = true;
                logger?.Warn(ex, "[AnikiHelper][Spotify] Playnite keyboard failed; using the Aniki keyboard.");
            }
            finally
            {
                keyboardSessionOpen = false;
                if (window != null)
                {
                    window.Topmost = true;
                }

                if (IsOpen && window != null && !closing)
                {
                    if (wasVisible && !window.IsVisible)
                    {
                        window.Show();
                    }

                    AcquireExclusiveController();
                    RefocusPanel(searchButton);
                }
            }

            if (failed)
            {
                OpenAnikiSearchKeyboard();
                return;
            }

            if (submitted && !string.IsNullOrWhiteSpace(query) && IsOpen)
            {
                var t = SearchAsync(query.Trim());
            }
        }

        private void OpenAnikiSearchKeyboard()
        {
            if (OpenKeyboard == null)
            {
                ShowToast("Keyboard isn't available");
                return;
            }

            keyboardSessionOpen = true;
            try
            {
                OpenKeyboard(
                    lastSearch ?? string.Empty,
                    (text, ignored) => RunOnUi(async () =>
                    {
                        keyboardSessionOpen = false;
                        RefocusPanel(searchButton);
                        await SearchAsync(text);
                    }),
                    () => RunOnUi(() =>
                    {
                        keyboardSessionOpen = false;
                        RefocusPanel(searchButton);
                    }));
            }
            catch (Exception ex)
            {
                keyboardSessionOpen = false;
                logger?.Warn(ex, "[AnikiHelper][Spotify] Could not open the keyboard for search.");
            }
        }

        private void RefocusPanel(IInputElement element)
        {
            if (window == null || !IsOpen)
            {
                return;
            }

            try
            {
                window.Activate();
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    element?.Focus();
                    if (element != null)
                    {
                        Keyboard.Focus(element);
                    }
                }), DispatcherPriority.Loaded);
            }
            catch
            {
            }
        }

        private async Task SearchAsync(string query)
        {
            query = (query ?? string.Empty).Trim();
            if (query.Length == 0)
            {
                return;
            }

            var version = ++searchVersion;
            lastSearch = query;
            searchText.Text = query;
            searchText.Foreground = Brushes.White;
            searchSection.Visibility = Visibility.Visible;
            searchList.Visibility = Visibility.Visible;
            searchChevron.Text = GlyphChevronDown;
            searchItems.Clear();
            searchStatus.Text = "Searching...";
            searchStatus.Visibility = Visibility.Visible;

            try
            {
                var result = await api.SendAsync(HttpMethod.Get,
                    "/search?q=" + Uri.EscapeDataString(query) + "&type=track,artist,album,playlist&limit=10");
                if (version != searchVersion)
                {
                    return;
                }

                if (!result.Ok)
                {
                    searchStatus.Text = "Search failed. Try again.";
                    logger?.Warn("[AnikiHelper][Spotify] Search failed for '" + query + "'.");
                    return;
                }

                var body = result.Body;
                foreach (var track in Items(body?["tracks"]).Take(8))
                {
                    var uri = (string)track["uri"];
                    var artists = track["artists"] as JArray;
                    searchItems.Add(new SpotifyListItem
                    {
                        Title = (string)track["name"],
                        Subtitle = "Song • " + (artists != null ? string.Join(", ", artists.Select(a => (string)a["name"])) : string.Empty),
                        ImageUrl = PickImage(track["album"]?["images"] as JArray, 64),
                        TrackUri = uri,
                        AlbumUri = (string)track["album"]?["uri"],
                        ArtistUri = (string)artists?.FirstOrDefault()?["uri"],
                        Play = new RelayCommand(async () => await PlayUrisAsync(uri))
                    });
                }

                foreach (var artist in Items(body?["artists"]).Take(3))
                {
                    var uri = (string)artist["uri"];
                    searchItems.Add(new SpotifyListItem
                    {
                        Title = (string)artist["name"],
                        Subtitle = "Artist",
                        ImageUrl = PickImage(artist["images"] as JArray, 64),
                        ContextUri = uri,
                        IsArtist = true,
                        Play = new RelayCommand(async () => await PlayContextAsync(uri, null))
                    });
                }

                foreach (var album in Items(body?["albums"]).Take(4))
                {
                    var uri = (string)album["uri"];
                    var artists = album["artists"] as JArray;
                    searchItems.Add(new SpotifyListItem
                    {
                        Title = (string)album["name"],
                        Subtitle = "Album • " + (artists != null ? string.Join(", ", artists.Select(a => (string)a["name"])) : string.Empty),
                        ImageUrl = PickImage(album["images"] as JArray, 64),
                        ContextUri = uri,
                        IsAlbum = true,
                        Owner = artists != null ? string.Join(", ", artists.Select(a => (string)a["name"])) : null,
                        Play = new RelayCommand(async () => await PlayContextAsync(uri, null))
                    });
                }

                foreach (var playlist in Items(body?["playlists"]))
                {
                    // Spotify's own playlists can't be opened by apps any more; skip them.
                    var ownerId = (string)playlist["owner"]?["id"];
                    if (string.Equals(ownerId, "spotify", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var uri = (string)playlist["uri"];
                    searchItems.Add(new SpotifyListItem
                    {
                        Title = (string)playlist["name"],
                        Subtitle = "Playlist • " + ((string)playlist["owner"]?["display_name"] ?? string.Empty),
                        Owner = (string)playlist["owner"]?["display_name"],
                        ImageUrl = PickImage(playlist["images"] as JArray, 64),
                        ContextUri = uri,
                        PlaylistId = (string)playlist["id"],
                        Play = new RelayCommand(async () => await PlayContextAsync(uri, null))
                    });

                    if (searchItems.Count(i => i.PlaylistId != null) >= 4)
                    {
                        break;
                    }
                }

                if (searchItems.Count == 0)
                {
                    searchStatus.Text = "No results for \"" + query + "\"";
                    return;
                }

                searchStatus.Visibility = Visibility.Collapsed;
                window?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var container = searchList.ItemContainerGenerator.ContainerFromIndex(0) as DependencyObject;
                    var button = container != null ? FindChild<ButtonBase>(container) : null;
                    if (button != null)
                    {
                        button.Focus();
                        Keyboard.Focus(button);
                        button.BringIntoView();
                    }
                }), DispatcherPriority.Loaded);
            }
            catch (Exception ex)
            {
                if (version == searchVersion)
                {
                    searchStatus.Text = "Search failed. Try again.";
                }

                logger?.Warn(ex, "[AnikiHelper][Spotify] Search failed.");
            }
        }

        // Search result lists can contain nulls (removed items); skip them.
        private static IEnumerable<JObject> Items(JToken section)
        {
            return ((section?["items"] as JArray) ?? new JArray()).OfType<JObject>();
        }

        private void ToggleSection(FrameworkElement list, TextBlock chevron)
        {
            var show = list.Visibility != Visibility.Visible;
            list.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            chevron.Text = show ? GlyphChevronDown : GlyphChevronRight;
        }

        // ======================= auth / setup =======================

        private void UpdateViewForAuthState()
        {
            if (!api.HasClientId)
            {
                ShowSetup(
                    "Connect Spotify",
                    "One-time setup:\n" +
                    "1. On developer.spotify.com/dashboard, create an app.\n" +
                    "2. Redirect URI:  " + SpotifyApiClient.RedirectUri + "\n" +
                    "    API:  Web API\n" +
                    "3. Paste the app's Client ID into this file and save it:\n" +
                    api.ClientIdFilePath + "\n" +
                    "4. Press Retry.",
                    "Retry",
                    "Open folder");
                return;
            }

            if (!api.IsSignedIn)
            {
                ShowSetup(
                    "Sign in to Spotify",
                    "Opens Spotify's sign-in page in the Aniki browser.\n" +
                    "Press X there to type with the on-screen keyboard.\n" +
                    "When it says Spotify is connected, this panel comes back.",
                    "Sign in",
                    "Open folder");
                return;
            }

            setupView.Visibility = Visibility.Collapsed;
            mainView.Visibility = Visibility.Visible;
            FocusLater(playButton);
            StartTimers();
            // Refreshing the song (cover + blurred background fade) and building the lists both
            // redraw the whole panel; doing it mid-slide made the opening stutter.
            AfterSlide(() =>
            {
                var ignored = RefreshPlayerAsync();
                if (!listsLoaded)
                {
                    var ignored2 = LoadListsAsync();
                }
            });
        }

        private DateTime slideUntilUtc = DateTime.MinValue;
        private const double OpenSlideDistance = 70;

        private void AfterSlide(Action action)
        {
            var wait = (slideUntilUtc - DateTime.UtcNow).TotalMilliseconds;
            if (wait <= 0)
            {
                action();
                return;
            }

            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(wait + 20) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (IsOpen)
                {
                    action();
                }
            };
            timer.Start();
        }

        private void ShowSetup(string title, string text, string primary, string secondary)
        {
            StopTimers();
            mainView.Visibility = Visibility.Collapsed;
            setupView.Visibility = Visibility.Visible;
            setupTitle.Text = title;
            setupText.Text = text;
            setupPrimary.Content = primary;
            setupSecondary.Content = secondary;
            FocusLater(setupPrimary);
        }

        private void OnSetupPrimary()
        {
            if (!api.HasClientId)
            {
                api.Reload();
                UpdateViewForAuthState();
                return;
            }

            if (!api.IsSignedIn)
            {
                var ignored = SignInAsync();
            }
        }

        private void OnSetupSecondary()
        {
            try
            {
                Process.Start("explorer.exe", "/select,\"" + api.ClientIdFilePath + "\"");
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Could not open the Spotify settings folder.");
            }
        }

        private async Task SignInAsync()
        {
            if (signingIn)
            {
                return;
            }

            signingIn = true;
            Close();
            signInCancellation?.Cancel();
            signInCancellation = new CancellationTokenSource();
            bool success;
            try
            {
                success = await api.SignInAsync(url => RunOnUi(() => openInBrowser?.Invoke(url)), signInCancellation.Token);
            }
            finally
            {
                signingIn = false;
            }

            RunOnUi(() =>
            {
                try
                {
                    closeBrowser?.Invoke();
                }
                catch
                {
                }
            });

            await Task.Delay(600);
            listsLoaded = false;
            Open(null);
            if (!success)
            {
                ShowToast("Spotify sign-in didn't finish. Try again.");
            }
        }

        // ======================= player state =======================

        private void StartTimers()
        {
            ApplyPollInterval();
            pollTimer?.Start();
            progressTimer?.Start();
            // The wave redraws every frame; let the panel finish sliding in first.
            AfterSlide(StartWave);
        }

        private void StopTimers()
        {
            pollTimer?.Stop();
            progressTimer?.Stop();
            StopWave();
        }

        /// <summary>
        /// Nothing playing (or paused): stop the 2 s player check so the panel doesn't keep
        /// calling Spotify; the next input in the panel checks once and resumes it if music plays.
        /// The check also stays paused while the Queue view is open (it has its own refresh).
        /// </summary>
        private void SetPlayerIdle(bool idle)
        {
            playerIdle = idle;
            ApplyPollInterval();
            if (idle || !IsOpen || IsQueueViewOpen)
            {
                pollTimer?.Stop();
            }
            else if (pollTimer != null && !pollTimer.IsEnabled)
            {
                pollTimer.Start();
            }
        }

        /// <summary>
        /// When this PC's Spotify app is playing, Windows reports every song / play-pause change
        /// (OnLocalMediaChanged), so the player check only runs as a slow safety net (30 s).
        /// Playing elsewhere (phone, other PC): Windows can't see it, so every 2 s as before.
        /// </summary>
        private void ApplyPollInterval()
        {
            if (pollTimer == null)
            {
                return;
            }

            var local = activeDeviceIsThisPc && mediaWatcher != null && mediaWatcher.HasSpotifySession;
            var interval = TimeSpan.FromSeconds(local ? 30 : 2);
            if (pollTimer.Interval != interval)
            {
                pollTimer.Interval = interval;
            }
        }

        /// <summary>
        /// Windows says the Spotify app on this PC changed song or play state (no Spotify request
        /// needed to notice): update the panel once, even when it was idle.
        /// </summary>
        private void OnLocalMediaChanged()
        {
            if (!IsOpen || closing || !api.IsSignedIn || mainView == null || mainView.Visibility != Visibility.Visible)
            {
                return;
            }

            if (localRefreshQueued)
            {
                return;
            }

            // Several change events usually arrive together: wait a moment, then ask once.
            localRefreshQueued = true;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += async (s, e) =>
            {
                timer.Stop();
                localRefreshQueued = false;
                if (!IsOpen)
                {
                    return;
                }

                if (polling)
                {
                    await Task.Delay(700);
                }

                // Updates the main view; when the song changed it also refreshes the queue view.
                await RefreshPlayerAsync();
            };
            timer.Start();
        }

        private bool IsThisPcDevice(JObject device)
        {
            if (device == null)
            {
                return false;
            }

            var id = (string)device["id"];
            if (!string.IsNullOrEmpty(id) && id == knownDesktopDeviceId)
            {
                return true;
            }

            var name = (string)device["name"] ?? string.Empty;
            var machine = Environment.MachineName ?? string.Empty;
            return string.Equals((string)device["type"], "Computer", StringComparison.OrdinalIgnoreCase) &&
                   name.IndexOf("Web Player", StringComparison.OrdinalIgnoreCase) < 0 &&
                   machine.Length > 0 &&
                   (name.Equals(machine, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(machine, StringComparison.OrdinalIgnoreCase) ||
                    (name.Length >= 6 && machine.StartsWith(name, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Any input while idle: check Spotify once (at most every 3 s).</summary>
        private void WakeIdlePolling()
        {
            if (!IsOpen || (!playerIdle && !queueIdle) || (DateTime.UtcNow - lastWakeUtc).TotalSeconds < 3)
            {
                return;
            }

            lastWakeUtc = DateTime.UtcNow;
            if (IsQueueViewOpen)
            {
                if (queueIdle)
                {
                    var q = RefreshQueueAsync(false);
                }
            }
            else if (playerIdle)
            {
                var t = RefreshPlayerAsync();
            }
        }

        private async Task RefreshPlayerAsync()
        {
            if (polling || !IsOpen || !api.IsSignedIn)
            {
                return;
            }

            polling = true;
            try
            {
                var result = await api.SendAsync(HttpMethod.Get, "/me/player?additional_types=episode");
                if (result.Status == 401 && !api.IsSignedIn)
                {
                    UpdateViewForAuthState();
                    return;
                }

                var body = result.Body as JObject;
                if (!result.Ok || body == null)
                {
                    if (result.Status == 204 || result.Ok)
                    {
                        ShowNothingPlaying();
                        SetPlayerIdle(true);
                    }

                    return;
                }

                isPlaying = (bool?)body["is_playing"] ?? false;
                shuffleOn = (bool?)body["shuffle_state"] ?? false;
                repeatState = (string)body["repeat_state"] ?? "off";
                progressMs = (double?)body["progress_ms"] ?? 0;
                progressStampUtc = DateTime.UtcNow;
                var deviceName = (string)body["device"]?["name"];
                deviceText.Text = string.IsNullOrEmpty(deviceName) ? string.Empty : "Playing on " + deviceName;
                activeDeviceIsThisPc = IsThisPcDevice(body["device"] as JObject);
                var deviceId = (string)body["device"]?["id"];
                if (!string.IsNullOrEmpty(deviceId))
                {
                    preferredDeviceId = deviceId;
                }

                var item = body["item"] as JObject;
                if (item == null)
                {
                    ShowNothingPlaying();
                    UpdateControlVisuals();
                    SetPlayerIdle(true);
                    return;
                }

                durationMs = (double?)item["duration_ms"] ?? 0;
                var uri = (string)item["uri"];
                titleText.Text = (string)item["name"] ?? string.Empty;
                var artists = item["artists"] as JArray;
                artistText.Text = artists != null
                    ? string.Join(", ", artists.Select(a => (string)a["name"]).Where(n => !string.IsNullOrEmpty(n)))
                    : (string)item["show"]?["name"] ?? string.Empty;

                var images = (item["album"]?["images"] ?? item["images"] ?? item["show"]?["images"]) as JArray;
                SetArt(PickImage(images, 300));

                if (uri != trackUri)
                {
                    trackUri = uri;
                    liked = false;
                    await RefreshLikedAsync();
                    if (IsQueueViewOpen)
                    {
                        var q = RefreshQueueAsync(false);
                    }
                }

                UpdateControlVisuals();
                // Paused: nothing will change on its own, so stop asking until the next input.
                SetPlayerIdle(!isPlaying);
                if (isPlaying && IsQueueViewOpen && queueIdle)
                {
                    var r = RefreshQueueAsync(false);
                }
            }
            finally
            {
                polling = false;
            }
        }

        private void ShowNothingPlaying()
        {
            isPlaying = false;
            trackUri = null;
            durationMs = 0;
            progressMs = 0;
            titleText.Text = "Nothing playing";
            deviceText.Text = string.Empty;
            artistText.Text = "Pick something below, or press play";
            SetArt(null);
            UpdateControlVisuals();
        }

        private void SetArt(string url)
        {
            if (url == currentImageUrl)
            {
                return;
            }

            currentImageUrl = url;
            if (string.IsNullOrEmpty(url))
            {
                art.Source = null;
                CrossfadeBackground(GetDefaultBackground());
                ApplyAccentFrom(null, null);
                return;
            }

            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(url);
                bitmap.DecodePixelWidth = 220;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                art.Source = bitmap;
                CrossfadeBackground(bitmap);
                ApplyAccentFrom(bitmap, url);
            }
            catch
            {
                art.Source = null;
                CrossfadeBackground(GetDefaultBackground());
                ApplyAccentFrom(null, null);
            }
        }

        private ImageSource lastBackgroundSource;

        private void CrossfadeBackground(ImageSource source)
        {
            if (backgroundArt == null || ReferenceEquals(lastBackgroundSource, source))
            {
                return;
            }

            lastBackgroundSource = source;
            var bitmap = source as BitmapImage;
            if (bitmap != null && bitmap.IsDownloading)
            {
                // Blur once the cover has finished downloading.
                bitmap.DownloadCompleted += (s, e) =>
                {
                    if (ReferenceEquals(lastBackgroundSource, source))
                    {
                        FadeToBackground(BlurToBitmap(bitmap) ?? source);
                    }
                };
                bitmap.DownloadFailed += (s, e) => FadeToBackground(BlurToBitmap(GetDefaultBackground() as BitmapSource));
                return;
            }

            FadeToBackground(BlurToBitmap(source as BitmapSource) ?? source);
        }

        /// <summary>
        /// Renders the cover enlarged and blurred into a small bitmap once, so the panel never
        /// has to blur live (which made the slide-in animation stutter).
        /// </summary>
        private static BitmapSource BlurToBitmap(BitmapSource source)
        {
            if (source == null)
            {
                return null;
            }

            try
            {
                const int width = 280;
                const int height = 320;
                var image = new Image
                {
                    Source = source,
                    Stretch = Stretch.UniformToFill,
                    Width = width,
                    Height = height,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1.8, 1.8),
                    Effect = new System.Windows.Media.Effects.BlurEffect
                    {
                        Radius = 30,
                        KernelType = System.Windows.Media.Effects.KernelType.Gaussian,
                        RenderingBias = System.Windows.Media.Effects.RenderingBias.Quality
                    }
                };
                var host = new Grid { Width = width, Height = height, ClipToBounds = true, Background = Brushes.Black };
                host.Children.Add(image);
                host.Measure(new Size(width, height));
                host.Arrange(new Rect(0, 0, width, height));
                host.UpdateLayout();
                var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                target.Render(host);
                target.Freeze();
                return target;
            }
            catch
            {
                return null;
            }
        }

        private void FadeToBackground(ImageSource source)
        {
            if (backgroundArt == null || source == null)
            {
                return;
            }

            var fadeOut = new DoubleAnimation(backgroundArt.Opacity, 0.35, TimeSpan.FromMilliseconds(220));
            fadeOut.Completed += (s, e) =>
            {
                backgroundArt.Source = source;
                backgroundArt.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(420)));
            };
            backgroundArt.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        }

        internal static ImageSource GetDefaultBackground()
        {
            if (defaultBackground != null)
            {
                return defaultBackground;
            }

            try
            {
                var path = System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(typeof(AnikiSpotifyPanelService).Assembly.Location) ?? string.Empty,
                    "Assets", "Spotify", "default_bg.png");
                if (System.IO.File.Exists(path))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(path);
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    defaultBackground = bitmap;
                }
            }
            catch
            {
            }

            return defaultBackground;
        }

        private async Task RefreshLikedAsync()
        {
            if (string.IsNullOrEmpty(trackUri) || !trackUri.StartsWith("spotify:track:", StringComparison.Ordinal))
            {
                liked = false;
                return;
            }

            var result = await api.SendAsync(HttpMethod.Get, "/me/library/contains?uris=" + Uri.EscapeDataString(trackUri));
            var array = result.Body as JArray;
            liked = result.Ok && array != null && array.Count > 0 && (bool)array[0];
        }

        private void UpdateControlVisuals()
        {
            playButton.Content = isPlaying ? GlyphPause : GlyphPlay;
            shuffleButton.Foreground = shuffleOn ? Green : IconNormal;
            repeatButton.Content = repeatState == "track" ? GlyphRepeatOne : GlyphRepeatAll;
            repeatButton.Foreground = repeatState == "off" ? IconNormal : Green;
            heartButton.Content = liked ? GlyphHeartFill : GlyphHeart;
            heartButton.Foreground = liked ? Green : IconNormal;
            UpdateProgressBar();
        }

        private void UpdateProgressBar()
        {
            if (waveBar == null || progressTrack == null)
            {
                return;
            }

            var current = progressMs;
            if (isPlaying)
            {
                current += (DateTime.UtcNow - progressStampUtc).TotalMilliseconds;
            }

            var fraction = durationMs > 0 ? Math.Max(0, Math.Min(1, current / durationMs)) : 0;
            // The bar itself is drawn every frame (OnWaveFrame); this keeps the times current.
            SetTimeText(elapsedText, durationMs > 0 ? Math.Min(current, durationMs) : 0);
            SetTimeText(durationText, durationMs);
        }

        private static void SetTimeText(TextBlock text, double ms)
        {
            if (text == null)
            {
                return;
            }

            var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            var value = (int)t.TotalMinutes + ":" + t.Seconds.ToString("00");
            if (text.Text != value)
            {
                text.Text = value;
            }
        }

        // ----- wave progress bar: drawn every display frame while the panel is open -----
        // (The panel is composited by the GPU, so redrawing it each frame is cheap.)

        private void StartWave()
        {
            if (waveRunning || waveBar == null)
            {
                return;
            }

            waveRunning = true;
            lastWaveT = -1;
            CompositionTarget.Rendering += OnWaveFrame;
        }

        private void StopWave()
        {
            if (!waveRunning)
            {
                return;
            }

            waveRunning = false;
            CompositionTarget.Rendering -= OnWaveFrame;
        }

        private void OnWaveFrame(object sender, EventArgs e)
        {
            var args = e as RenderingEventArgs;
            if (args != null)
            {
                if (args.RenderingTime == lastWaveFrame)
                {
                    return; // WPF sometimes calls twice per frame
                }

                lastWaveFrame = args.RenderingTime;
            }

            if (window == null || !window.IsVisible)
            {
                return;
            }

            var t = waveClock.Elapsed.TotalSeconds;
            var dt = lastWaveT < 0 ? 1.0 / 60 : Math.Min(0.1, t - lastWaveT);
            lastWaveT = t;
            var current = progressMs + (isPlaying ? (DateTime.UtcNow - progressStampUtc).TotalMilliseconds : 0);
            var fraction = durationMs > 0 ? Math.Max(0, Math.Min(1, current / durationMs)) : 0;
            waveBar.Draw(t, fraction, isPlaying, dt);
        }

        private string accentForUrl;

        /// <summary>Bar and wave colours from the current cover.</summary>
        private void ApplyAccentFrom(BitmapImage bitmap, string url)
        {
            if (waveBar == null)
            {
                return;
            }

            if (bitmap == null)
            {
                accentForUrl = null;
                waveBar.SetAccent(CoverColors.Fallback, IsOpen);
                return;
            }

            Action apply = () =>
            {
                if (url != currentImageUrl || url == accentForUrl)
                {
                    return;
                }

                accentForUrl = url;
                waveBar.SetAccent(CoverColors.Accent(bitmap), IsOpen);
            };

            if (bitmap.IsDownloading)
            {
                bitmap.DownloadCompleted += (s, e) => apply();
            }
            else
            {
                apply();
            }
        }

        // ======================= actions =======================

        /// <summary>Phone remote / widget: "toggle", "play", "pause", "next" or "prev". Run on the UI thread.</summary>
        public async Task RemoteCommandAsync(string action)
        {
            if (!api.IsSignedIn)
            {
                return;
            }

            switch ((action ?? string.Empty).ToLowerInvariant())
            {
                case "next":
                    await NextAsync();
                    break;
                case "prev":
                    await PreviousAsync();
                    break;
                case "play":
                    await PlayerCommandAsync(HttpMethod.Put, "/me/player/play", null);
                    break;
                case "pause":
                    await PlayerCommandAsync(HttpMethod.Put, "/me/player/pause", null);
                    break;
                default:
                    var now = await FetchCurrentlyPlayingAsync();
                    var playing = (bool?)now?["is_playing"] ?? false;
                    await PlayerCommandAsync(HttpMethod.Put, playing ? "/me/player/pause" : "/me/player/play", null);
                    break;
            }

            currentlyPlayingStale = true;
        }

        private async Task TogglePlayAsync()
        {
            if (isPlaying)
            {
                isPlaying = false;
                progressMs += (DateTime.UtcNow - progressStampUtc).TotalMilliseconds;
                progressStampUtc = DateTime.UtcNow;
                UpdateControlVisuals();
                await PlayerCommandAsync(HttpMethod.Put, "/me/player/pause", null);
            }
            else
            {
                isPlaying = true;
                progressStampUtc = DateTime.UtcNow;
                UpdateControlVisuals();
                await PlayerCommandAsync(HttpMethod.Put, "/me/player/play", null);
            }
        }

        private Task NextAsync()
        {
            return PlayerCommandAsync(HttpMethod.Post, "/me/player/next", null);
        }

        private async Task PreviousAsync()
        {
            var result = await api.SendAsync(HttpMethod.Post, "/me/player/previous");
            if (result.Status == 403)
            {
                // Spotify sometimes refuses "previous" (e.g. at the start of a radio/autoplay);
                // do what its own app does and restart the current song.
                await api.SendAsync(HttpMethod.Put, "/me/player/seek?position_ms=0");
            }
            else if (result.Status == 404)
            {
                await PlayerCommandAsync(HttpMethod.Post, "/me/player/previous", null);
                return;
            }

            await RefreshPlayerSoonAsync();
        }

        private async Task ToggleShuffleAsync()
        {
            shuffleOn = !shuffleOn;
            UpdateControlVisuals();
            await PlayerCommandAsync(HttpMethod.Put, "/me/player/shuffle?state=" + (shuffleOn ? "true" : "false"), null);
        }

        private async Task CycleRepeatAsync()
        {
            repeatState = repeatState == "off" ? "context" : repeatState == "context" ? "track" : "off";
            UpdateControlVisuals();
            await PlayerCommandAsync(HttpMethod.Put, "/me/player/repeat?state=" + repeatState, null);
        }

        private async Task ToggleLikeAsync()
        {
            if (string.IsNullOrEmpty(trackUri) || !trackUri.StartsWith("spotify:track:", StringComparison.Ordinal))
            {
                return;
            }

            var target = !liked;
            liked = target;
            UpdateControlVisuals();
            var result = await api.SendAsync(
                target ? HttpMethod.Put : HttpMethod.Delete,
                "/me/library?uris=" + Uri.EscapeDataString(trackUri));
            if (!result.Ok)
            {
                liked = !target;
                UpdateControlVisuals();
                ShowToast("Couldn't update Liked Songs.");
            }
            else
            {
                ShowToast(target ? "Added to Liked Songs" : "Removed from Liked Songs");
            }
        }

        private Task PlayContextAsync(string contextUri, string offsetUri)
        {
            var body = new JObject { ["context_uri"] = contextUri };
            if (!string.IsNullOrEmpty(offsetUri))
            {
                body["offset"] = new JObject { ["uri"] = offsetUri };
            }

            return PlayerCommandAsync(HttpMethod.Put, "/me/player/play", body);
        }

        /// <summary>
        /// Starts a playlist/album/Liked Songs at a chosen song, making sure that song is the one
        /// that plays: with shuffle on Spotify picks a random first song, so shuffle is turned
        /// off for the start and back on after (the chosen song stays first). If Spotify still
        /// starts something else (e.g. the song's id differs inside the playlist), the chosen
        /// song is played directly.
        /// </summary>
        private async Task PlayTrackInContextAsync(string contextUri, string trackUri, string trackName, int? position)
        {
            var body = new JObject
            {
                ["context_uri"] = contextUri,
                ["offset"] = position.HasValue
                    ? new JObject { ["position"] = position.Value }
                    : new JObject { ["uri"] = trackUri }
            };

            var reshuffle = shuffleOn;
            if (reshuffle)
            {
                await api.SendAsync(HttpMethod.Put, "/me/player/shuffle?state=false");
            }

            // What was playing before, to tell "Spotify hasn't switched yet" from "it started
            // another song" (a recently played song that isn't in that playlist/album any more,
            // a different version of it, Liked Songs ignoring the start point...).
            var beforeTitle = mediaWatcher?.Title;
            var beforeUri = currentlyPlayingTask != null && currentlyPlayingTask.Status == TaskStatus.RanToCompletion
                ? (string)currentlyPlayingTask.Result?["item"]?["uri"]
                : null;

            await PlayerCommandAsync(HttpMethod.Put, "/me/player/play", body);

            if (reshuffle)
            {
                await Task.Delay(600);
                await api.SendAsync(HttpMethod.Put, "/me/player/shuffle?state=true");
            }

            try
            {
                // The Web API lags a second or two behind, so a single early check could read the
                // previous song and get it wrong. Wait until something new has really started:
                // Windows reports it instantly when this PC plays; otherwise ask a few times.
                string started = null;
                bool? correct = null;
                foreach (var wait in new[] { 500, 700, 900, 1200, 1600 })
                {
                    await Task.Delay(wait);
                    var local = mediaWatcher != null && mediaWatcher.IsPlaying ? mediaWatcher.Title : null;
                    if (!string.IsNullOrWhiteSpace(local) && !IsPlaceholderTitle(local))
                    {
                        if (!string.IsNullOrEmpty(trackName) && TitlesMatch(local, trackName))
                        {
                            correct = true;
                            break;
                        }

                        if (beforeTitle == null || !TitlesMatch(local, beforeTitle))
                        {
                            started = local;
                            correct = false;
                            break;
                        }

                        continue;
                    }

                    var now = await api.SendAsync(HttpMethod.Get, "/me/player/currently-playing");
                    var item = now.Body?["item"] as JObject;
                    var nowUri = (string)item?["uri"];
                    var linkedUri = (string)item?["linked_from"]?["uri"];
                    if (nowUri == trackUri || linkedUri == trackUri)
                    {
                        correct = true;
                        break;
                    }

                    if (!string.IsNullOrEmpty(nowUri) && nowUri != beforeUri)
                    {
                        started = (string)item?["name"];
                        correct = false;
                        break;
                    }
                }

                if (correct == false)
                {
                    logger?.Info("[AnikiHelper][Spotify] Spotify started '" + started + "' instead of '" + trackName + "' (" + contextUri + "); playing the chosen song directly.");
                    await PlayUrisAsync(trackUri);
                }
                else if (correct == null)
                {
                    logger?.Info("[AnikiHelper][Spotify] Couldn't confirm that '" + trackName + "' started.");
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Couldn't check the started song.");
            }
        }

        private Task PlayUrisAsync(params string[] uris)
        {
            return PlayerCommandAsync(HttpMethod.Put, "/me/player/play", new JObject { ["uris"] = new JArray(uris) });
        }

        /// <summary>Sends a player command; if no device is active, wakes the desktop app and retries on it.</summary>
        private async Task PlayerCommandAsync(HttpMethod method, string path, JObject body)
        {
            // Starting playback always targets the Spotify app on this PC, so it never lands
            // on a silent device (a stale web player, a sleeping phone, etc.).
            if (path.StartsWith("/me/player/play", StringComparison.Ordinal))
            {
                var pcDevice = await EnsureDesktopDeviceAsync();
                if (pcDevice == null)
                {
                    ShowToast("Couldn't find Spotify on this PC. Open the Spotify app, then try again.");
                    await RefreshPlayerSoonAsync();
                    return;
                }

                path += (path.Contains("?") ? "&" : "?") + "device_id=" + Uri.EscapeDataString(pcDevice);
            }

            var result = await api.SendAsync(method, path, body);
            if (result.Status == 404)
            {
                var deviceId = await EnsureDesktopDeviceAsync();
                if (deviceId == null)
                {
                    ShowToast("Open Spotify on this PC, then try again.");
                    await RefreshPlayerSoonAsync();
                    return;
                }

                var separator = path.Contains("?") ? "&" : "?";
                result = await api.SendAsync(method, path + separator + "device_id=" + Uri.EscapeDataString(deviceId), body);
            }

            if (result.Status == 403)
            {
                var reason = (string)result.Body?["error"]?["message"] ?? string.Empty;
                ShowToast(reason.IndexOf("Restriction", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "Spotify doesn't allow that right now."
                    : "Spotify refused that action.");
            }
            else if (!result.Ok && result.Status != 404)
            {
                ShowToast(result.Status == 0 ? "Couldn't reach Spotify." : "Spotify error " + result.Status + ".");
            }

            await RefreshPlayerSoonAsync();
        }

        private async Task RefreshPlayerSoonAsync()
        {
            await Task.Delay(400);
            await RefreshPlayerAsync();
        }

        private async Task<string> EnsureDesktopDeviceAsync()
        {
            var deviceId = await FindDesktopDeviceAsync();
            if (deviceId != null)
            {
                return deviceId;
            }

            try
            {
                Process.Start("spotify:");
                ShowToast("Starting Spotify...");
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Could not start the Spotify app.");
                return null;
            }

            for (var i = 0; i < 15; i++)
            {
                await Task.Delay(1000);
                deviceId = await FindDesktopDeviceAsync();
                if (deviceId != null)
                {
                    // Bring Playnite back in front of the Spotify window.
                    RunOnUi(() =>
                    {
                        if (IsOpen)
                        {
                            window.Activate();
                        }
                        else
                        {
                            ActivatePlayniteMainWindow();
                        }
                    });
                    return deviceId;
                }
            }

            return null;
        }

        private async Task<string> FindDesktopDeviceAsync()
        {
            var result = await api.SendAsync(HttpMethod.Get, "/me/player/devices");
            var devices = result.Body?["devices"] as JArray;
            if (!result.Ok || devices == null || devices.Count == 0)
            {
                return null;
            }

            // Only the Spotify desktop app on this PC: a Computer device that isn't a web player.
            var machine = Environment.MachineName ?? string.Empty;
            var computers = devices
                .Where(d => string.Equals((string)d["type"], "Computer", StringComparison.OrdinalIgnoreCase))
                .Where(d => ((string)d["name"] ?? string.Empty).IndexOf("Web Player", StringComparison.OrdinalIgnoreCase) < 0)
                .Where(d => (bool?)d["is_restricted"] != true)
                .ToList();
            Func<JToken, bool> isThisPc = d =>
            {
                var name = (string)d["name"] ?? string.Empty;
                return name.Equals(machine, StringComparison.OrdinalIgnoreCase) ||
                       name.StartsWith(machine, StringComparison.OrdinalIgnoreCase) ||
                       (machine.Length > 0 && machine.StartsWith(name, StringComparison.OrdinalIgnoreCase) && name.Length >= 6);
            };
            var mine = computers.FirstOrDefault(isThisPc);
            if (mine != null)
            {
                knownDesktopDeviceId = (string)mine["id"];
            }

            var pick = mine ??
                       computers.FirstOrDefault(d => (bool?)d["is_active"] == true) ??
                       computers.FirstOrDefault();
            return (string)pick?["id"];
        }

        // ======================= lists =======================

        private async Task LoadListsAsync()
        {
            listsLoaded = true;
            listStatus.Text = "Loading...";
            listStatus.Visibility = Visibility.Visible;
            recentItems.Clear();
            recentAll.Clear();
            playlistItems.Clear();

            try
            {
                var me = await api.SendAsync(HttpMethod.Get, "/me");
                userId = (string)me.Body?["id"];

                var recent = await api.SendAsync(HttpMethod.Get, "/me/player/recently-played?limit=40");
                var seen = new HashSet<string>();
                foreach (var entry in (recent.Body?["items"] as JArray) ?? new JArray())
                {
                    var track = entry["track"] as JObject;
                    var uri = (string)track?["uri"];
                    if (track == null || string.IsNullOrEmpty(uri) || !seen.Add(uri))
                    {
                        continue;
                    }

                    var contextUri = (string)(entry["context"] as JObject)?["uri"];
                    var contextType = (string)(entry["context"] as JObject)?["type"];
                    var artists = track["artists"] as JArray;
                    var trackUriCopy = uri;
                    var playable = !string.IsNullOrEmpty(contextUri) &&
                                   (contextType == "playlist" || contextType == "album");
                    var trackName = (string)track["name"];
                    playable = playable || (!string.IsNullOrEmpty(contextUri) && contextType == "collection");
                    recentAll.Add(new SpotifyListItem
                    {
                        AlbumUri = (string)track["album"]?["uri"],
                        ArtistUri = (string)artists?.FirstOrDefault()?["uri"],
                        Title = trackName,
                        Subtitle = artists != null ? string.Join(", ", artists.Select(a => (string)a["name"])) : string.Empty,
                        ImageUrl = PickImage(track["album"]?["images"] as JArray, 64),
                        TrackUri = uri,
                        SourceContextUri = contextUri,
                        SourceContextType = contextType,
                        Play = new RelayCommand(async () =>
                        {
                            if (playable)
                            {
                                await PlayTrackInContextAsync(contextUri, trackUriCopy, trackName, null);
                            }
                            else
                            {
                                await PlayUrisAsync(trackUriCopy);
                            }
                        })
                    });

                    if (recentAll.Count >= 30)
                    {
                        break;
                    }
                }

                ShowMoreRecent(5, false);

                if (!string.IsNullOrEmpty(userId))
                {
                    var likedContext = "spotify:user:" + userId + ":collection";
                    playlistItems.Add(new SpotifyListItem
                    {
                        Title = "Liked Songs",
                        Subtitle = "Your library",
                        ImageUrl = null,
                        ContextUri = likedContext,
                        IsLiked = true,
                        Play = new RelayCommand(async () => await PlayContextAsync(likedContext, null))
                    });
                }

                string next = "/me/playlists?limit=50";
                var pages = 0;
                while (!string.IsNullOrEmpty(next) && pages < 6)
                {
                    pages++;
                    var page = await api.SendAsync(HttpMethod.Get, next);
                    if (!page.Ok)
                    {
                        break;
                    }

                    foreach (var playlist in (page.Body?["items"] as JArray) ?? new JArray())
                    {
                        var uri = (string)playlist?["uri"];
                        if (string.IsNullOrEmpty(uri))
                        {
                            continue;
                        }

                        // Playlists Spotify makes (Discover Weekly, Daily Mix, editorial) can't be
                        // opened by developer apps, so they are left out; so are ones that failed before.
                        var ownerId = (string)playlist["owner"]?["id"];
                        var playlistId = (string)playlist["id"];
                        if (string.Equals(ownerId, "spotify", StringComparison.OrdinalIgnoreCase) ||
                            HiddenPlaylists.Contains(playlistId ?? string.Empty))
                        {
                            continue;
                        }

                        var owner = (string)playlist["owner"]?["display_name"];
                        playlistItems.Add(new SpotifyListItem
                        {
                            Title = (string)playlist["name"],
                            Subtitle = "Playlist" + (string.IsNullOrEmpty(owner) ? string.Empty : " • " + owner),
                            Owner = owner,
                            ImageUrl = PickImage(playlist["images"] as JArray, 64),
                            PlaylistId = playlistId,
                            ContextUri = uri,
                            Play = new RelayCommand(async () => await PlayContextAsync(uri, null))
                        });
                    }

                    next = (string)page.Body?["next"];
                }

                listStatus.Visibility = recentItems.Count == 0 && playlistItems.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                listStatus.Text = "Nothing here yet.";
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Failed to load lists.");
                listStatus.Text = "Couldn't load your Spotify lists.";
                listStatus.Visibility = Visibility.Visible;
                listsLoaded = false;
            }
        }

        // ======================= queue =======================

        private bool IsQueueViewOpen
        {
            get { return queueView != null && queueView.Visibility == Visibility.Visible; }
        }

        /// <summary>Queue button: Spotify's queue (now playing + up next), refreshed while open.</summary>
        private void OpenQueueView()
        {
            if (IsPlaylistViewOpen)
            {
                ClosePlaylistView();
            }

            queueReturnFocus = Keyboard.FocusedElement;
            queueReturnOffset = listScroll.VerticalOffset;
            libraryView.Visibility = Visibility.Collapsed;
            queueView.Visibility = Visibility.Visible;
            listScroll.ScrollToVerticalOffset(0);
            queueItems.Clear();
            queueSignature = null;
            queueSubtitle.Text = "Loading...";
            queueStatus.Visibility = Visibility.Collapsed;

            if (queueTimer == null)
            {
                // Picks up songs added from the phone or anywhere else (gently: every 15 s).
                queueTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
                queueTimer.Tick += async (s, e) => await RefreshQueueAsync(false);
            }

            // The 2 s player check pauses while the queue is open; the queue refresh covers it.
            pollTimer?.Stop();
            queueIdle = false;
            queueTimer.Start();
            var t = RefreshQueueAsync(true);
        }

        private void HideQueueView()
        {
            queueTimer?.Stop();
            if (!IsQueueViewOpen)
            {
                return;
            }

            queueView.Visibility = Visibility.Collapsed;
            libraryView.Visibility = Visibility.Visible;
            queueItems.Clear();
            queueSignature = null;
            queueIdle = false;

            // Back to the main view: update it right away (this also resumes its 2 s check
            // when something is playing).
            if (IsOpen && !closing)
            {
                var t = RefreshPlayerAsync();
            }
        }

        /// <summary>B in the queue view: back to the library, on the Queue button.</summary>
        private void CloseQueueView()
        {
            if (!IsQueueViewOpen)
            {
                return;
            }

            HideQueueView();
            var offset = queueReturnOffset;
            var returnTo = (queueReturnFocus as UIElement) ?? queueButton;
            queueReturnFocus = null;
            window?.Dispatcher.BeginInvoke(new Action(() =>
            {
                listScroll.ScrollToVerticalOffset(offset);
                if (returnTo != null && returnTo.IsVisible)
                {
                    returnTo.Focus();
                    Keyboard.Focus(returnTo);
                }
            }), DispatcherPriority.Loaded);
        }

        private async Task RefreshQueueAsync(bool focusFirst)
        {
            if (!IsQueueViewOpen || queueRefreshing || !api.IsSignedIn)
            {
                return;
            }

            queueRefreshing = true;
            try
            {
                var result = await api.SendAsync(HttpMethod.Get, "/me/player/queue");
                if (!IsQueueViewOpen)
                {
                    return;
                }

                if (!result.Ok)
                {
                    if (queueItems.Count == 0)
                    {
                        queueSubtitle.Text = "B to go back";
                        queueStatus.Text = result.Status == 0 ? "Couldn't reach Spotify." : "Couldn't load the queue.";
                        queueStatus.Visibility = Visibility.Visible;
                    }

                    return;
                }

                var rows = new List<SpotifyListItem>();
                var current = result.Body?["currently_playing"] as JObject;

                // Nothing playing (or paused): stop refreshing until the next input.
                queueIdle = current == null || string.IsNullOrEmpty((string)current["uri"]) || !isPlaying;
                if (queueIdle)
                {
                    queueTimer?.Stop();
                }
                else if (queueTimer != null && !queueTimer.IsEnabled && IsQueueViewOpen)
                {
                    queueTimer.Start();
                }
                if (current != null && !string.IsNullOrEmpty((string)current["uri"]))
                {
                    rows.Add(QueueRow(current, true));
                }

                foreach (var entry in (result.Body?["queue"] as JArray) ?? new JArray())
                {
                    var item = entry as JObject;
                    if (item != null && !string.IsNullOrEmpty((string)item["uri"]))
                    {
                        rows.Add(QueueRow(item, false));
                    }
                }

                var signature = string.Join("|", rows.Select(r => r.TrackUri));
                if (!focusFirst && signature == queueSignature)
                {
                    return;
                }

                queueSignature = signature;

                // Keep the selection where it was when the list changes.
                var focusIndex = -1;
                var focused = Keyboard.FocusedElement as FrameworkElement;
                if (focused != null && IsInside(focused, queueList))
                {
                    focusIndex = queueItems.IndexOf(focused.DataContext as SpotifyListItem);
                }

                queueItems.Clear();
                foreach (var row in rows)
                {
                    queueItems.Add(row);
                }

                var upNext = Math.Max(0, rows.Count - (current != null ? 1 : 0));
                queueSubtitle.Text = upNext + (upNext == 1 ? " song" : " songs") + " up next  •  B to go back";
                queueStatus.Text = rows.Count == 0 ? "Nothing is playing." : "Nothing queued after this song.";
                queueStatus.Visibility = upNext == 0 ? Visibility.Visible : Visibility.Collapsed;

                var target = focusFirst ? 0 : focusIndex >= 0 ? Math.Min(focusIndex, queueItems.Count - 1) : -1;
                if (target >= 0 && queueItems.Count > 0)
                {
                    window?.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!IsQueueViewOpen || IsRowMenuOpen || target >= queueItems.Count)
                        {
                            return;
                        }

                        var container = queueList.ItemContainerGenerator.ContainerFromIndex(target) as DependencyObject;
                        var button = container != null ? FindChild<ButtonBase>(container) : null;
                        if (button != null)
                        {
                            button.Focus();
                            Keyboard.Focus(button);
                        }
                    }), DispatcherPriority.Loaded);
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Failed to load the queue.");
            }
            finally
            {
                queueRefreshing = false;
            }
        }

        private SpotifyListItem QueueRow(JObject item, bool nowPlaying)
        {
            var uri = (string)item["uri"];
            var artists = item["artists"] as JArray;
            var subtitle = artists != null && artists.Count > 0
                ? string.Join(", ", artists.Select(a => (string)a["name"]))
                : (string)item["show"]?["name"] ?? string.Empty;
            var images = (item["album"]?["images"] as JArray) ?? (item["images"] as JArray) ?? (item["show"]?["images"] as JArray);
            return new SpotifyListItem
            {
                AlbumUri = (string)item["album"]?["uri"],
                Title = (string)item["name"],
                Subtitle = (nowPlaying ? "Now playing  •  " : string.Empty) + subtitle,
                ImageUrl = PickImage(images, 64),
                TrackUri = uri,
                Play = new RelayCommand(async () =>
                {
                    if (!nowPlaying)
                    {
                        await PlayUrisAsync(uri);
                    }
                })
            };
        }

        // ======================= song menu (Y) =======================

        private bool IsRowMenuOpen
        {
            get { return rowMenuLayer != null && rowMenuLayer.Visibility == Visibility.Visible; }
        }

        /// <summary>Y on a song row: small menu with Add to queue / Add to Liked Songs.</summary>
        private bool TryOpenRowMenu()
        {
            var focused = Keyboard.FocusedElement as FrameworkElement;
            if (focused == null || listScroll == null || !IsInside(focused, listScroll))
            {
                return false;
            }

            var item = focused.DataContext as SpotifyListItem;
            if (item == null)
            {
                return false;
            }

            if (string.IsNullOrEmpty(item.TrackUri))
            {
                ShowToast("Add to queue and Liked Songs work on songs.");
                return true;
            }

            menuItem = item;
            menuReturnFocus = focused;
            focused.Tag = "MenuOpen"; // keep the song outlined while its menu is open
            lastBackUtc = DateTime.UtcNow; // the same Y press can arrive twice; don't close at once
            rowMenuLayer.Visibility = Visibility.Visible;
            rowMenuLayer.UpdateLayout();

            var anchor = focused.TranslatePoint(new Point(0, 0), rootGrid);
            var menuHeight = rowMenu.ActualHeight > 0 ? rowMenu.ActualHeight : 140;
            var left = Math.Max(16, Math.Min(rootGrid.ActualWidth - rowMenu.Width - 16, anchor.X + focused.ActualWidth - rowMenu.Width - 12));
            var top = anchor.Y + focused.ActualHeight - 6;
            if (top + menuHeight > rootGrid.ActualHeight - 16)
            {
                top = Math.Max(16, anchor.Y - menuHeight + 6);
            }

            rowMenu.Margin = new Thickness(left, top, 0, 0);
            FocusLater(menuQueueButton);
            return true;
        }

        private void CloseRowMenu(bool restoreFocus)
        {
            if (!IsRowMenuOpen)
            {
                return;
            }

            rowMenuLayer.Visibility = Visibility.Collapsed;
            var back = menuReturnFocus as UIElement;
            menuReturnFocus = null;
            var row = back as FrameworkElement;
            if (row != null && Equals(row.Tag, "MenuOpen"))
            {
                row.ClearValue(FrameworkElement.TagProperty);
            }
            if (restoreFocus && back != null && back.IsVisible)
            {
                FocusLater(back);
            }
        }

        /// <summary>Row menu: open the song's artist page (B comes back to the song).</summary>
        private void MenuGoToArtist()
        {
            var item = menuItem;
            var row = menuReturnFocus as FrameworkElement;
            CloseRowMenu(false);
            if (item == null || string.IsNullOrEmpty(item.ArtistUri))
            {
                ShowToast("No artist to open for that song.");
                if (row != null)
                {
                    FocusLater(row);
                }

                return;
            }

            var target = new SpotifyListItem
            {
                Title = item.Subtitle?.Split(',')[0].Replace("Song • ", string.Empty).Trim() ?? "Artist",
                ContextUri = item.ArtistUri,
                IsArtist = true,
                Play = new RelayCommand(async () => await PlayContextAsync(item.ArtistUri, null))
            };

            if (IsPlaylistViewOpen && openedItem != null)
            {
                if (target.ContextUri == openedItem.ContextUri)
                {
                    if (row != null)
                    {
                        FocusLater(row);
                    }

                    return;
                }

                parentItem = openedItem;
                parentFocusIndex = playlistTracks.IndexOf(item);
            }
            else
            {
                parentItem = null;
                playlistReturnFocus = row;
                playlistReturnOffset = listScroll.VerticalOffset;
                if (IsQueueViewOpen)
                {
                    HideQueueView();
                    playlistReturnFocus = queueButton;
                    playlistReturnOffset = 0;
                }
            }

            var t = OpenPlaylistAsync(target);
        }

        private async Task MenuAddToQueueAsync()
        {
            var item = menuItem;
            CloseRowMenu(true);
            if (item == null || string.IsNullOrEmpty(item.TrackUri))
            {
                return;
            }

            var path = "/me/player/queue?uri=" + Uri.EscapeDataString(item.TrackUri);
            var result = await api.SendAsync(HttpMethod.Post, path);
            if (result.Status == 404)
            {
                var device = await EnsureDesktopDeviceAsync();
                if (device != null)
                {
                    result = await api.SendAsync(HttpMethod.Post, path + "&device_id=" + Uri.EscapeDataString(device));
                }
            }

            if (result.Ok)
            {
                ShowToast("Added to queue: " + item.Title);
                if (IsQueueViewOpen)
                {
                    await Task.Delay(500);
                    await RefreshQueueAsync(false);
                }
            }
            else
            {
                ShowToast(result.Status == 404 ? "Open Spotify on this PC, then try again."
                    : result.Status == 403 ? "Spotify doesn't allow that right now."
                    : "Couldn't add it to the queue.");
            }
        }

        private async Task MenuAddToLikedAsync()
        {
            var item = menuItem;
            CloseRowMenu(true);
            if (item == null || string.IsNullOrEmpty(item.TrackUri))
            {
                return;
            }

            var result = await api.SendAsync(HttpMethod.Put, "/me/library?uris=" + Uri.EscapeDataString(item.TrackUri));
            if (!result.Ok)
            {
                ShowToast("Couldn't update Liked Songs.");
                return;
            }

            ShowToast("Added to Liked Songs: " + item.Title);
            if (item.TrackUri == trackUri)
            {
                liked = true;
                UpdateControlVisuals();
            }
        }

        // ======================= playlist contents =======================

        private bool IsSideFocused()
        {
            var focused = Keyboard.FocusedElement as DependencyObject;
            return IsSideOpen && focused != null && sidePanel != null && IsInside(focused, sidePanel);
        }

        private bool IsPlaylistViewOpen
        {
            get { return playlistView != null && playlistView.Visibility == Visibility.Visible; }
        }

        private string HiddenPlaylistsFile
        {
            get { return System.IO.Path.Combine(api.DataDirectory ?? string.Empty, "hidden_playlists.json"); }
        }

        private HashSet<string> HiddenPlaylists
        {
            get
            {
                if (hiddenPlaylists == null)
                {
                    try
                    {
                        hiddenPlaylists = System.IO.File.Exists(HiddenPlaylistsFile)
                            ? new HashSet<string>(Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(System.IO.File.ReadAllText(HiddenPlaylistsFile)) ?? new List<string>())
                            : new HashSet<string>();
                    }
                    catch
                    {
                        hiddenPlaylists = new HashSet<string>();
                    }
                }

                return hiddenPlaylists;
            }
        }

        private void HidePlaylist(SpotifyListItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.PlaylistId))
            {
                return;
            }

            HiddenPlaylists.Add(item.PlaylistId);
            try
            {
                System.IO.File.WriteAllText(HiddenPlaylistsFile, Newtonsoft.Json.JsonConvert.SerializeObject(HiddenPlaylists.ToList()));
            }
            catch
            {
            }

            playlistItems.Remove(item);
        }

        /// <summary>
        /// X on a list row: open a playlist / Liked Songs / album row; on a song, open the playlist
        /// it was played from (Recently played) or else its album. Returns false when no list row
        /// is focused (X then toggles shuffle). From inside a playlist, B comes back to it.
        /// </summary>
        private bool TryOpenFocusedPlaylist()
        {
            var focused = Keyboard.FocusedElement as FrameworkElement;
            if (focused == null || listScroll == null || !IsInside(focused, listScroll))
            {
                return false;
            }

            var item = focused.DataContext as SpotifyListItem;
            if (item == null)
            {
                return false;
            }

            SpotifyListItem target = null;
            if (!string.IsNullOrEmpty(item.ContextUri) && (item.IsLiked || item.IsAlbum || item.IsArtist || !string.IsNullOrEmpty(item.PlaylistId)))
            {
                target = item;
            }
            else if (!string.IsNullOrEmpty(item.SourceContextUri) && item.SourceContextType != "album")
            {
                target = PlaylistItemForContext(item.SourceContextUri);
            }

            if (target == null && !string.IsNullOrEmpty(item.AlbumUri))
            {
                target = AlbumItemFor(item.AlbumUri);
            }

            if (target == null)
            {
                ShowToast("There's no playlist or album to open for that.");
                return true;
            }

            if (IsPlaylistViewOpen && openedItem != null)
            {
                if (target.ContextUri == openedItem.ContextUri)
                {
                    return true; // already showing it
                }

                // Opened from inside a playlist/album: B comes back here, on this song.
                parentItem = openedItem;
                parentFocusIndex = playlistTracks.IndexOf(item);
            }
            else
            {
                parentItem = null;
                playlistReturnFocus = focused;
                playlistReturnOffset = listScroll.VerticalOffset;
                if (IsQueueViewOpen)
                {
                    // From the queue: B lands back on the Queue button in the library.
                    HideQueueView();
                    playlistReturnFocus = queueButton;
                    playlistReturnOffset = 0;
                }
            }

            var t = OpenPlaylistAsync(target);
            return true;
        }

        private static SpotifyListItem AlbumItemFor(string albumUri)
        {
            const string prefix = "spotify:album:";
            if (string.IsNullOrEmpty(albumUri) || !albumUri.StartsWith(prefix, StringComparison.Ordinal))
            {
                return null;
            }

            return new SpotifyListItem
            {
                Title = "Album",
                ContextUri = albumUri,
                IsAlbum = true,
                NeedsDetails = true
            };
        }

        private SpotifyListItem PlaylistItemForContext(string contextUri)
        {
            if (string.IsNullOrEmpty(contextUri))
            {
                return null;
            }

            if (contextUri.EndsWith(":collection", StringComparison.Ordinal))
            {
                return playlistItems.FirstOrDefault(i => i.IsLiked) ?? new SpotifyListItem
                {
                    Title = "Liked Songs",
                    ContextUri = contextUri,
                    IsLiked = true,
                    Play = new RelayCommand(async () => await PlayContextAsync(contextUri, null))
                };
            }

            const string prefix = "spotify:playlist:";
            if (!contextUri.StartsWith(prefix, StringComparison.Ordinal))
            {
                return null;
            }

            var existing = playlistItems.FirstOrDefault(i => i.ContextUri == contextUri);
            if (existing != null)
            {
                return existing;
            }

            return new SpotifyListItem
            {
                Title = "Playlist",
                PlaylistId = contextUri.Substring(prefix.Length),
                ContextUri = contextUri,
                NeedsDetails = true,
                Play = new RelayCommand(async () => await PlayContextAsync(contextUri, null))
            };
        }

        private void SetHeaderCover(string url)
        {
            // The glyph sits under the cover: it shows until the cover loads (or if it can't).
            SpotifyCoverLoader.SetUrl(playlistCover, string.IsNullOrEmpty(url) ? null : url);
            playlistCoverGlyph.Visibility = Visibility.Visible;
        }

        private async Task OpenPlaylistAsync(SpotifyListItem playlist, int focusIndex = 0)
        {
            var version = ++playlistLoadVersion;
            openedItem = playlist;
            playlistTracks.Clear();
            playlistTitle.Text = playlist.Title;
            playlistAuthor.Text = playlist.IsLiked ? "Your library" : (playlist.Owner ?? string.Empty);
            playlistAuthor.Visibility = string.IsNullOrEmpty(playlistAuthor.Text) ? Visibility.Collapsed : Visibility.Visible;
            playlistSubtitle.Text = "Loading...";
            playlistStatus.Visibility = Visibility.Collapsed;
            playlistCoverGlyph.Text = playlist.IsLiked ? "\uEB52" : "\uE8D6";
            SetHeaderCover(playlist.IsLiked ? null : PickLargeImage(playlist));

            libraryView.Visibility = Visibility.Collapsed;
            playlistView.Visibility = Visibility.Visible;
            listScroll.ScrollToVerticalOffset(0);

            artistView.Visibility = playlist.IsArtist ? Visibility.Visible : Visibility.Collapsed;
            playlistTracksList.Visibility = playlist.IsArtist ? Visibility.Collapsed : Visibility.Visible;
            artistLatest.Clear();
            artistAlbums.Clear();
            artistTop.Clear();
            if (playlist.IsArtist)
            {
                playlistCoverGlyph.Text = "\uE77B";
                SetHeaderCover(playlist.ImageUrl);
                await LoadArtistAsync(playlist, version, focusIndex);
                return;
            }

            var albumId = playlist.IsAlbum ? playlist.ContextUri.Substring("spotify:album:".Length) : null;
            string albumCover = null;
            if (playlist.IsAlbum || (playlist.NeedsDetails && !string.IsNullOrEmpty(playlist.PlaylistId)) || !playlist.IsLiked)
            {
                // Name, cover (large) and owner / artists for the header.
                var detailsPath = playlist.IsAlbum
                    ? "/albums/" + albumId
                    : "/playlists/" + playlist.PlaylistId + "?fields=name,images,owner(display_name)";
                var details = await api.SendAsync(HttpMethod.Get, detailsPath);
                if (version != playlistLoadVersion || !IsPlaylistViewOpen)
                {
                    return;
                }

                if (details.Ok)
                {
                    var body = details.Body;
                    playlist.Title = (string)body?["name"] ?? playlist.Title;
                    var large = PickImage(body?["images"] as JArray, 600);
                    playlist.ImageUrl = PickImage(body?["images"] as JArray, 64) ?? playlist.ImageUrl;
                    if (playlist.IsAlbum)
                    {
                        var artists = body?["artists"] as JArray;
                        playlist.Owner = artists != null ? string.Join(", ", artists.Select(a => (string)a["name"])) : playlist.Owner;
                        albumCover = playlist.ImageUrl;
                    }
                    else
                    {
                        playlist.Owner = (string)body?["owner"]?["display_name"] ?? playlist.Owner;
                    }

                    playlist.NeedsDetails = false;
                    playlistTitle.Text = playlist.Title;
                    playlistAuthor.Text = playlist.Owner ?? string.Empty;
                    playlistAuthor.Visibility = string.IsNullOrEmpty(playlistAuthor.Text) ? Visibility.Collapsed : Visibility.Visible;
                    SetHeaderCover(large ?? playlist.ImageUrl);
                }
            }

            var next = playlist.IsLiked
                ? "/me/tracks?limit=50"
                : playlist.IsAlbum
                    ? "/albums/" + albumId + "/tracks?limit=50"
                    : "/playlists/" + playlist.PlaylistId + "/items?limit=50&additional_types=track,episode";
            var pages = 0;
            var total = 0;
            try
            {
                while (!string.IsNullOrEmpty(next) && pages < 40)
                {
                    pages++;
                    var page = await api.SendAsync(HttpMethod.Get, next);
                    if (version != playlistLoadVersion || !IsPlaylistViewOpen)
                    {
                        return;
                    }

                    if (!page.Ok)
                    {
                        logger?.Warn("[AnikiHelper][Spotify] Opening playlist '" + playlist.Title + "' failed: HTTP " + page.Status);
                        if (pages == 1 && !playlist.IsLiked && !playlist.IsAlbum && (page.Status == 403 || page.Status == 404))
                        {
                            // Spotify won't let this app read it: hide it so it isn't offered again.
                            ClosePlaylistView();
                            var focusTarget = NeighbourOf(playlist);
                            HidePlaylist(playlist);
                            ShowToast("Spotify doesn't allow opening that playlist, so it was hidden.");
                            if (focusTarget != null)
                            {
                                FocusLater(focusTarget);
                            }

                            return;
                        }

                        if (pages == 1)
                        {
                            playlistSubtitle.Text = string.Empty;
                            playlistStatus.Text = "Couldn't load this playlist.";
                            playlistStatus.Visibility = Visibility.Visible;
                            return;
                        }

                        break;
                    }

                    total = (int?)page.Body?["total"] ?? total;
                    foreach (var entry in (page.Body?["items"] as JArray) ?? new JArray())
                    {
                        // Playlist rows wrap the song ("item"/"track"); album rows are the song itself.
                        var track = (entry["item"] as JObject) ?? (entry["track"] as JObject) ??
                                    (playlist.IsAlbum ? entry as JObject : null);
                        var trackUri = (string)track?["uri"];
                        if (track == null || string.IsNullOrEmpty(trackUri))
                        {
                            continue;
                        }

                        var artists = track["artists"] as JArray;
                        var subtitle = artists != null && artists.Count > 0
                            ? string.Join(", ", artists.Select(a => (string)a["name"]))
                            : (string)track["show"]?["name"] ?? string.Empty;
                        var images = (track["album"]?["images"] as JArray) ?? (track["images"] as JArray);
                        var rowImage = PickImage(images, 64) ?? albumCover;
                        var position = playlistTracks.Count;
                        var isLocal = (bool?)track["is_local"] == true;
                        var context = playlist.ContextUri;
                        var name = (string)track["name"];
                        var byPosition = !playlist.IsLiked;
                        playlistTracks.Add(new SpotifyListItem
                        {
                            AlbumUri = (string)track["album"]?["uri"] ?? (playlist.IsAlbum ? playlist.ContextUri : null),
                            ArtistUri = (string)artists?.FirstOrDefault()?["uri"],
                            Title = name,
                            Subtitle = subtitle,
                            ImageUrl = rowImage,
                            TrackUri = isLocal ? null : trackUri,
                            Play = new RelayCommand(async () =>
                            {
                                if (isLocal)
                                {
                                    await PlayContextAtPositionAsync(context, position);
                                }
                                else
                                {
                                    await PlayTrackInContextAsync(context, trackUri, name, byPosition ? (int?)position : null);
                                }
                            })
                        });
                    }

                    var count = total > 0 ? total : playlistTracks.Count;
                    playlistSubtitle.Text = (playlist.IsAlbum ? "Album  •  " : playlist.IsLiked ? string.Empty : "Playlist  •  ") +
                                            count + (count == 1 ? " song" : " songs") + "  •  B to go back";
                    if (pages == 1 || (focusIndex > 0 && focusIndex < playlistTracks.Count && focusIndex >= playlistTracks.Count - 50))
                    {
                        FocusTrackSoon(focusIndex < playlistTracks.Count ? focusIndex : 0);
                    }

                    next = RelativeApiPath((string)page.Body?["next"]);
                }

                if (playlistTracks.Count == 0)
                {
                    playlistStatus.Text = "This playlist is empty.";
                    playlistStatus.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Failed to load playlist contents.");
                if (version == playlistLoadVersion && IsPlaylistViewOpen)
                {
                    playlistStatus.Text = "Couldn't load this playlist.";
                    playlistStatus.Visibility = Visibility.Visible;
                }
            }
        }

        /// <summary>
        /// Artist page: picture + name; Latest songs (5, "•••" loads 5 more); Albums &amp; singles
        /// as a sideways row of covers; Top 10. Everything is checked against the artist's id, so
        /// a similar name (IDK / IDKHOW) never mixes in. Artist-specific endpoints are tried first;
        /// when Spotify refuses them for this app, search + the id check is used instead.
        /// About 5-8 requests to open a page, one more per "•••".
        /// </summary>
        private async Task LoadArtistAsync(SpotifyListItem artist, int version, int focusIndex)
        {
            const string prefix = "spotify:artist:";
            artistUri = artist.ContextUri;
            artistId = artistUri.StartsWith(prefix, StringComparison.Ordinal) ? artistUri.Substring(prefix.Length) : artistUri;
            artistReleases = new List<JObject>();
            artistReleaseCursor = 0;
            artistLatestPending.Clear();
            artistLatestSeen.Clear();
            UpdateArtistSections();
            Func<bool> stale = () => version != playlistLoadVersion || !IsPlaylistViewOpen;
            var name = string.Equals(artist.Title, "Artist", StringComparison.OrdinalIgnoreCase) ? null : artist.Title;
            playlistTitle.Text = name ?? string.Empty;
            playlistAuthor.Text = "Artist";
            playlistAuthor.Visibility = Visibility.Visible;
            playlistSubtitle.Text = "Loading...";
            // The sections are built hidden and shown together (fading in), so the page doesn't
            // jump around as each part arrives.
            artistView.BeginAnimation(UIElement.OpacityProperty, null);
            artistView.Opacity = 0;
            try
            {
                // Details, releases and top songs are fetched at the same time.
                var detailsTask = api.SendAsync(HttpMethod.Get, "/artists/" + artistId);
                if (string.IsNullOrEmpty(name))
                {
                    await detailsTask; // the name is needed for the search fallbacks
                }

                var detailsNow = detailsTask.IsCompleted ? detailsTask.Result : null;
                var knownName = name ?? (detailsNow != null && detailsNow.Ok ? (string)detailsNow.Body?["name"] : null);
                var releasesTask = LoadArtistReleasesAsync(knownName, stale);
                var topTask = LoadArtistTopAsync(knownName, stale);
                await Task.WhenAll(detailsTask, releasesTask, topTask);
                if (stale())
                {
                    return;
                }

                var details = detailsTask.Result;
                if (details.Ok)
                {
                    name = (string)details.Body?["name"] ?? name;
                    artist.Title = name ?? artist.Title;
                    artist.ImageUrl = PickImage(details.Body?["images"] as JArray, 64) ?? artist.ImageUrl;
                    SetHeaderCover(PickImage(details.Body?["images"] as JArray, 600) ?? artist.ImageUrl);
                }

                playlistTitle.Text = name ?? knownName ?? "Artist";

                // Releases (albums + singles), newest first.
                artistReleases = releasesTask.Result;

                foreach (var album in artistReleases)
                {
                    var uri = (string)album["uri"];
                    var kind = string.Equals((string)album["album_type"], "single", StringComparison.OrdinalIgnoreCase) ? "Single" : "Album";
                    var year = ((string)album["release_date"] ?? string.Empty).Split('-')[0];
                    var albumArtists = album["artists"] as JArray;
                    artistAlbums.Add(new SpotifyListItem
                    {
                        Title = (string)album["name"],
                        Subtitle = year.Length > 0 ? year + "  •  " + kind : kind,
                        ImageUrl = PickImage(album["images"] as JArray, 300),
                        ContextUri = uri,
                        IsAlbum = true,
                        Owner = albumArtists != null ? string.Join(", ", albumArtists.Select(a => (string)a["name"])) : name,
                        Play = new RelayCommand(async () => await PlayContextAsync(uri, null))
                    });
                }

                // Latest songs (first 5).
                await LoadMoreLatestAsync(5, false);
                if (stale())
                {
                    return;
                }

                // Top 10 when Spotify gives that many, otherwise Top 5.
                var top = topTask.Result;
                top = top.Take(top.Count >= 10 ? 10 : Math.Min(5, top.Count)).ToList();
                ((TextBlock)artistTopHeader).Text = top.Count >= 5 ? "Top " + top.Count : "Top songs";
                var topUris = top.Select(t => (string)t["uri"]).ToList();
                for (var i = 0; i < top.Count; i++)
                {
                    var from = i;
                    artistTop.Add(TrackRow(top[i], null, () => PlayUrisAsync(topUris.Skip(from).ToArray())));
                }

                UpdateArtistSections();
                artistView.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
                FocusFirstArtistItem();

                playlistSubtitle.Text = (artistAlbums.Count > 0 ? artistAlbums.Count + (artistAlbums.Count == 1 ? " release" : " releases") + "  •  " : string.Empty) +
                                        "B to go back";
                if (artistLatest.Count == 0 && artistAlbums.Count == 0 && artistTop.Count == 0)
                {
                    playlistStatus.Text = "Couldn't load this artist.";
                    playlistStatus.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Failed to load the artist page.");
                artistView.BeginAnimation(UIElement.OpacityProperty, null);
                artistView.Opacity = 1;
                if (!stale())
                {
                    playlistStatus.Text = "Couldn't load this artist.";
                    playlistStatus.Visibility = Visibility.Visible;
                }
            }
        }

        private bool HasArtist(JToken item)
        {
            var artists = item?["artists"] as JArray;
            return artists != null && artists.Any(a => string.Equals((string)a["id"], artistId, StringComparison.Ordinal));
        }

        private async Task<List<JObject>> LoadArtistReleasesAsync(string name, Func<bool> stale)
        {
            var found = new List<JObject>();
            var next = "/artists/" + artistId + "/albums?include_groups=album,single&limit=10";
            for (var page = 0; page < 3 && !string.IsNullOrEmpty(next); page++)
            {
                var result = await api.SendAsync(HttpMethod.Get, next);
                if (stale() || !result.Ok)
                {
                    break;
                }

                found.AddRange(((result.Body?["items"] as JArray) ?? new JArray()).OfType<JObject>());
                next = RelativeApiPath((string)result.Body?["next"]);
            }

            if (found.Count == 0 && !string.IsNullOrEmpty(name) && !stale())
            {
                logger?.Info("[AnikiHelper][Spotify] Artist albums unavailable; using search for '" + name + "'.");
                var offset = 0;
                for (var pageNo = 0; pageNo < 3; pageNo++)
                {
                    var result = await api.SendAsync(HttpMethod.Get, "/search?type=album&limit=10&offset=" + offset +
                                                                     "&q=" + Uri.EscapeDataString("artist:\"" + name + "\""));
                    if (stale() || !result.Ok)
                    {
                        break;
                    }

                    var items = ((result.Body?["albums"]?["items"] as JArray) ?? new JArray()).OfType<JObject>().ToList();
                    found.AddRange(items.Where(HasArtist));
                    if (items.Count == 0)
                    {
                        break;
                    }

                    offset += items.Count;
                }
            }

            // Newest first; one entry per title (clean/explicit or re-issued duplicates).
            return found
                .GroupBy(a => ((string)a["name"] ?? string.Empty).Trim().ToLowerInvariant() + "|" + (string)a["album_type"])
                .Select(g => g.OrderByDescending(a => (string)a["release_date"] ?? string.Empty).First())
                .OrderByDescending(a => (string)a["release_date"] ?? string.Empty)
                .ToList();
        }

        private async Task<List<JObject>> LoadArtistTopAsync(string name, Func<bool> stale)
        {
            var top = await api.SendAsync(HttpMethod.Get, "/artists/" + artistId + "/top-tracks?market=from_token");
            if (stale())
            {
                return new List<JObject>();
            }

            var tracks = top.Ok ? ((top.Body?["tracks"] as JArray) ?? new JArray()).OfType<JObject>().ToList() : new List<JObject>();
            if (tracks.Count == 0 && !string.IsNullOrEmpty(name))
            {
                // Search ranks by popularity; keep only this artist's own songs. Spotify may
                // return fewer than asked per page, so step by what actually came back.
                var offset = 0;
                for (var pageNo = 0; pageNo < 4 && tracks.Count < 10; pageNo++)
                {
                    var result = await api.SendAsync(HttpMethod.Get, "/search?type=track&limit=10&offset=" + offset +
                                                                     "&q=" + Uri.EscapeDataString("artist:\"" + name + "\""));
                    if (stale() || !result.Ok)
                    {
                        break;
                    }

                    var items = ((result.Body?["tracks"]?["items"] as JArray) ?? new JArray()).OfType<JObject>().ToList();
                    foreach (var t in items.Where(HasArtist))
                    {
                        if (tracks.All(x => !string.Equals((string)x["name"], (string)t["name"], StringComparison.OrdinalIgnoreCase)))
                        {
                            tracks.Add(t);
                        }
                    }

                    if (items.Count == 0)
                    {
                        break;
                    }

                    offset += items.Count;
                }
            }

            return tracks.Take(10).ToList();
        }

        /// <summary>Adds up to <paramref name="count"/> more songs from the newest releases.</summary>
        private async Task LoadMoreLatestAsync(int count, bool focusNew)
        {
            if (artistMoreLoading)
            {
                return;
            }

            artistMoreLoading = true;
            var version = playlistLoadVersion;
            var firstNew = artistLatest.Count;
            try
            {
                while (artistLatestPending.Count < count && artistReleaseCursor < artistReleases.Count)
                {
                    var release = artistReleases[artistReleaseCursor++];
                    var releaseUri = (string)release["uri"];
                    var releaseId = (string)release["id"];
                    var cover = PickImage(release["images"] as JArray, 64);
                    var result = await api.SendAsync(HttpMethod.Get, "/albums/" + releaseId + "/tracks?limit=50");
                    if (version != playlistLoadVersion || !IsPlaylistViewOpen)
                    {
                        return;
                    }

                    if (!result.Ok)
                    {
                        continue;
                    }

                    foreach (var track in ((result.Body?["items"] as JArray) ?? new JArray()).OfType<JObject>())
                    {
                        var trackName = (string)track["name"];
                        if (!HasArtist(track) || string.IsNullOrEmpty(trackName) || !artistLatestSeen.Add(trackName))
                        {
                            continue;
                        }

                        var uri = (string)track["uri"];
                        var row = TrackRow(track, cover, () => PlayTrackInContextAsync(releaseUri, uri, trackName, null));
                        row.AlbumUri = releaseUri;
                        artistLatestPending.Add(row);
                    }
                }

                foreach (var row in artistLatestPending.Take(count).ToList())
                {
                    artistLatest.Add(row);
                    artistLatestPending.Remove(row);
                }

                UpdateArtistSections();
                if (focusNew && artistLatest.Count > firstNew)
                {
                    FocusIn(artistLatestList, firstNew);
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Couldn't load more songs for the artist.");
            }
            finally
            {
                artistMoreLoading = false;
            }
        }

        private SpotifyListItem TrackRow(JObject track, string coverFallback, Func<Task> play)
        {
            var artists = track["artists"] as JArray;
            return new SpotifyListItem
            {
                Title = (string)track["name"],
                Subtitle = artists != null ? string.Join(", ", artists.Select(a => (string)a["name"])) : string.Empty,
                ImageUrl = PickImage(track["album"]?["images"] as JArray, 64) ?? coverFallback,
                TrackUri = (string)track["uri"],
                AlbumUri = (string)track["album"]?["uri"],
                ArtistUri = artistUri,
                Play = new RelayCommand(async () => await play())
            };
        }

        private void UpdateArtistSections()
        {
            artistLatestHeader.Visibility = artistLatest.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            artistMoreButton.Visibility = artistLatest.Count > 0 &&
                                          (artistLatestPending.Count > 0 || artistReleaseCursor < artistReleases.Count)
                ? Visibility.Visible : Visibility.Collapsed;
            artistAlbumsHeader.Visibility = artistAlbums.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            artistTopHeader.Visibility = artistTop.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void FocusFirstArtistItem()
        {
            listScroll.ScrollToVerticalOffset(0);
            FocusIn(artistLatest.Count > 0 ? artistLatestList : artistAlbums.Count > 0 ? artistAlbumsList : artistTopList, 0);
        }

        private void FocusIn(ItemsControl list, int index)
        {
            window?.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsPlaylistViewOpen || list == null || index < 0 || index >= list.Items.Count)
                {
                    return;
                }

                var container = list.ItemContainerGenerator.ContainerFromIndex(index) as DependencyObject;
                var button = container != null ? FindChild<ButtonBase>(container) : null;
                if (button != null)
                {
                    button.Focus();
                    Keyboard.Focus(button);
                    if (index > 0)
                    {
                        button.BringIntoView();
                    }
                }
            }), DispatcherPriority.Loaded);
        }

        private static string RelativeApiPath(string next)
        {
            if (string.IsNullOrEmpty(next))
            {
                return null;
            }

            const string prefix = "https://api.spotify.com/v1";
            return next.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? next.Substring(prefix.Length) : next;
        }

        private static string PickLargeImage(SpotifyListItem item)
        {
            return item?.ImageUrl;
        }

        private void FocusTrackSoon(int index)
        {
            window?.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsPlaylistViewOpen || playlistTracks.Count == 0)
                {
                    return;
                }

                var target = Math.Max(0, Math.Min(index, playlistTracks.Count - 1));
                if (target == 0)
                {
                    listScroll.ScrollToVerticalOffset(0); // show the big cover above the first song
                }

                var container = playlistTracksList.ItemContainerGenerator.ContainerFromIndex(target) as DependencyObject;
                var button = container != null ? FindChild<ButtonBase>(container) : null;
                if (button != null)
                {
                    button.Focus();
                    Keyboard.Focus(button);
                    button.BringIntoView();
                }
            }), DispatcherPriority.Loaded);
        }

        private UIElement NeighbourOf(SpotifyListItem item)
        {
            var index = playlistItems.IndexOf(item);
            var target = index + 1 < playlistItems.Count ? index + 1 : index - 1;
            if (target < 0)
            {
                return null;
            }

            var container = playlistList.ItemContainerGenerator.ContainerFromIndex(target) as DependencyObject;
            return container != null ? FindChild<ButtonBase>(container) : null;
        }

        private static T FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var match = child as T ?? FindChild<T>(child);
                if (match != null)
                {
                    return match;
                }
            }

            return null;
        }

        /// <summary>B in the playlist view: back to the library, on the playlist that was opened.</summary>
        private void ClosePlaylistView()
        {
            if (!IsPlaylistViewOpen)
            {
                return;
            }

            if (parentItem != null)
            {
                // An album opened from inside a playlist: go back to that playlist, on the song.
                var parent = parentItem;
                var index = parentFocusIndex;
                parentItem = null;
                var t = OpenPlaylistAsync(parent, Math.Max(0, index));
                return;
            }

            openedItem = null;
            playlistLoadVersion++;
            playlistView.Visibility = Visibility.Collapsed;
            libraryView.Visibility = Visibility.Visible;
            playlistTracks.Clear();

            var offset = playlistReturnOffset;
            var returnTo = playlistReturnFocus as UIElement;
            playlistReturnFocus = null;
            window?.Dispatcher.BeginInvoke(new Action(() =>
            {
                listScroll.ScrollToVerticalOffset(offset);
                if (returnTo != null && returnTo.IsVisible)
                {
                    returnTo.Focus();
                    Keyboard.Focus(returnTo);
                }
            }), DispatcherPriority.Loaded);
        }

        private Task PlayContextAtPositionAsync(string contextUri, int position)
        {
            var body = new JObject
            {
                ["context_uri"] = contextUri,
                ["offset"] = new JObject { ["position"] = position }
            };
            return PlayerCommandAsync(HttpMethod.Put, "/me/player/play", body);
        }

        internal static string PickImage(JArray images, int minimumWidth)
        {
            if (images == null || images.Count == 0)
            {
                return null;
            }

            var sorted = images
                .Select(i => new { Url = (string)i["url"], Width = (int?)i["width"] ?? 0 })
                .Where(i => !string.IsNullOrEmpty(i.Url))
                .OrderBy(i => i.Width == 0 ? int.MaxValue : i.Width)
                .ToList();
            var match = sorted.FirstOrDefault(i => i.Width >= minimumWidth) ?? sorted.LastOrDefault();
            return match?.Url;
        }

        // ======================= controller =======================

        public void ProcessControllerInput(WebBrowserGamepadInputState state)
        {
            RunOnUi(() =>
            {
                if (!IsOpen || window == null || keyboardSessionOpen)
                {
                    return;
                }

                if (!state.IsFullPadState)
                {
                    MouseGateControllerUsed();
                }

                if (!window.IsActive && (state.ActivatePressed || state.DPadUpPressed || state.DPadDownPressed ||
                                         state.DPadLeftPressed || state.DPadRightPressed))
                {
                    window.Activate();
                }

                if (!state.IsFullPadState)
                {
                    WakeIdlePolling();
                }

                if (state.IsFullPadState)
                {
                    HandleSticks(state);
                    return;
                }

                if (IsRowMenuOpen)
                {
                    // The song menu: up/down, A to pick, B / Y / X to close.
                    if (state.BackPressed || state.ClosePressed || state.AddressPressed || state.KeyboardPressed)
                    {
                        if ((DateTime.UtcNow - lastBackUtc).TotalMilliseconds > 250)
                        {
                            lastBackUtc = DateTime.UtcNow;
                            CloseRowMenu(true);
                        }

                        return;
                    }

                    if (state.DPadUpPressed) { Move(FocusNavigationDirection.Up); }
                    if (state.DPadDownPressed) { Move(FocusNavigationDirection.Down); }
                    if (state.ActivatePressed) { ActivateFocused(); }
                    return;
                }

                if (state.BackPressed && (IsPlaylistViewOpen || IsQueueViewOpen) && !IsSideFocused())
                {
                    if ((DateTime.UtcNow - lastBackUtc).TotalMilliseconds > 250)
                    {
                        lastBackUtc = DateTime.UtcNow;
                        if (IsQueueViewOpen)
                        {
                            CloseQueueView();
                        }
                        else
                        {
                            ClosePlaylistView();
                        }
                    }

                    return;
                }

                if ((state.BackPressed || state.ClosePressed) && audioOnly)
                {
                    if ((DateTime.UtcNow - lastBackUtc).TotalMilliseconds > 250)
                    {
                        lastBackUtc = DateTime.UtcNow;
                        Close();
                    }

                    return;
                }

                if (state.BackPressed && IsSideOpen)
                {
                    if ((DateTime.UtcNow - lastBackUtc).TotalMilliseconds > 250)
                    {
                        lastBackUtc = DateTime.UtcNow;
                        CloseSide(true);
                    }

                    return;
                }

                if (state.BackPressed || state.ClosePressed)
                {
                    // Same press may also arrive as an Escape key; only act once.
                    if ((DateTime.UtcNow - lastBackUtc).TotalMilliseconds > 250)
                    {
                        lastBackUtc = DateTime.UtcNow;
                        Close();
                    }

                    return;
                }

                if (state.DPadUpPressed) { Move(FocusNavigationDirection.Up); }
                if (state.DPadDownPressed) { Move(FocusNavigationDirection.Down); }
                if (state.DPadLeftPressed) { Move(FocusNavigationDirection.Left); }
                if (state.DPadRightPressed) { Move(FocusNavigationDirection.Right); }

                if (state.ActivatePressed)
                {
                    ActivateFocused();
                }

                if (audioOnly || mainView.Visibility != Visibility.Visible)
                {
                    return;
                }

                if (state.EnterPressed) { var t = TogglePlayAsync(); }
                if (state.PreviousPressed) { var t = PreviousAsync(); }
                if (state.NextPressed) { var t = NextAsync(); }
                // Y on a song row: menu (add to queue / Liked Songs); elsewhere: like the current song.
                if (state.AddressPressed && !TryOpenRowMenu()) { var t = ToggleLikeAsync(); }
                // X on a row: open its playlist; elsewhere: shuffle.
                if (state.KeyboardPressed && !TryOpenFocusedPlaylist()) { var t = ToggleShuffleAsync(); }
            });
        }

        private void HandleSticks(WebBrowserGamepadInputState state)
        {
            // Left stick: menu navigation with repeat. Right stick: scroll the lists.
            var lx = state.LeftX / 32767.0;
            var ly = state.LeftY / 32767.0;
            // Hysteresis: a direction engages past 0.65 and only releases below 0.35,
            // so the stick can't flicker between "pushed" and "released" at the edge.
            var engage = lastStickDirection == 0 ? 0.65 : 0.35;
            var direction = 0;
            if (Math.Abs(ly) > engage && Math.Abs(ly) >= Math.Abs(lx))
            {
                direction = ly > 0 ? 2 : 1;
            }
            else if (Math.Abs(lx) > engage)
            {
                direction = lx > 0 ? 4 : 3;
            }

            var now = DateTime.UtcNow;
            if (direction == 0)
            {
                lastStickDirection = 0;
            }
            else if (direction != lastStickDirection || now >= nextStickNavUtc)
            {
                var first = direction != lastStickDirection;
                lastStickDirection = direction;
                // One step per push; holding repeats after a pause, at a readable pace.
                nextStickNavUtc = now.AddMilliseconds(first ? 500 : 220);
                Move(direction == 1 ? FocusNavigationDirection.Up
                    : direction == 2 ? FocusNavigationDirection.Down
                    : direction == 3 ? FocusNavigationDirection.Left
                    : FocusNavigationDirection.Right);
            }

            var ry = state.RightY / 32767.0;
            if (Math.Abs(ry) > 0.2 && listScroll != null && mainView.Visibility == Visibility.Visible)
            {
                var speed = Math.Sign(ry) * Math.Pow((Math.Abs(ry) - 0.2) / 0.8, 1.5) * 28;
                var focusedElement = Keyboard.FocusedElement as DependencyObject;
                var target = IsSideOpen && focusedElement != null && IsInside(focusedElement, sidePanel) ? sideScroll : listScroll;
                target.ScrollToVerticalOffset(target.VerticalOffset + speed);
            }
        }

        private FocusNavigationDirection lastMoveDirection;
        private DateTime lastMoveUtc = DateTime.MinValue;

        private void Move(FocusNavigationDirection direction)
        {
            // The same press can arrive from two input sources a few ms apart; count it once.
            var now = DateTime.UtcNow;
            if (direction == lastMoveDirection && (now - lastMoveUtc).TotalMilliseconds < 230)
            {
                return;
            }

            lastMoveDirection = direction;
            lastMoveUtc = now;

            if (!window.IsActive)
            {
                window.Activate();
            }

            var focused = Keyboard.FocusedElement as UIElement;
            if (focused == null || !IsInside(focused, windowHost))
            {
                FocusLater(mainView.Visibility == Visibility.Visible ? playButton : setupPrimary);
                return;
            }

            // The controls row has a fixed left-to-right order, so left/right never depends on
            // WPF's position-based search (which could get stuck on the big play button).
            if (direction == FocusNavigationDirection.Left || direction == FocusNavigationDirection.Right)
            {
                var row = new UIElement[] { shuffleButton, previousButton, playButton, nextButton, repeatButton, sideToggleButton };
                var index = Array.IndexOf(row, focused);
                if (index >= 0)
                {
                    var next = index + (direction == FocusNavigationDirection.Right ? 1 : -1);
                    if (next >= 0 && next < row.Length)
                    {
                        row[next].Focus();
                        Keyboard.Focus(row[next]);
                    }
                    else if (next >= row.Length && IsSideOpen)
                    {
                        // Past the arrow: continue into the volume box.
                        focused.MoveFocus(new TraversalRequest(direction));
                    }

                    return;
                }
            }

            var slider = focused as Slider;
            if (slider != null && (direction == FocusNavigationDirection.Left || direction == FocusNavigationDirection.Right))
            {
                slider.Value = Math.Max(slider.Minimum, Math.Min(slider.Maximum,
                    slider.Value + (direction == FocusNavigationDirection.Right ? 5 : -5)));
                return;
            }

            focused.MoveFocus(new TraversalRequest(direction));
        }

        private static void Invoke(ButtonBase button)
        {
            if (!button.IsEnabled)
            {
                return;
            }

            if (button.Command != null && button.Command.CanExecute(button.CommandParameter))
            {
                button.Command.Execute(button.CommandParameter);
                return;
            }

            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }

        private void FocusLater(UIElement element)
        {
            if (element == null || window == null)
            {
                return;
            }

            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsOpen)
                {
                    element.Focus();
                    Keyboard.Focus(element);
                }
            }), DispatcherPriority.Input);
        }

        private void ShowToast(string message)
        {
            RunOnUi(() =>
            {
                if (toast == null)
                {
                    return;
                }

                toastText.Text = message;
                toast.Visibility = Visibility.Visible;
                toastTimer.Stop();
                toastTimer.Start();
            });
        }

        // ======================= Playnite controller ownership =======================

        private void AcquireExclusiveController()
        {
            try
            {
                var model = Application.Current?.MainWindow?.DataContext;
                var app = model?.GetType().GetProperty("App")?.GetValue(model, null);
                var controller = app?.GetType().GetProperty("GameController")?.GetValue(app, null);
                var property = controller?.GetType().GetProperty("StandardProcessingEnabled");
                if (property == null || !property.CanRead || !property.CanWrite)
                {
                    return;
                }

                if (!exclusiveActive)
                {
                    var current = property.GetValue(controller, null);
                    exclusivePreviousStandardProcessing = current is bool b && b;
                    exclusiveGameController = controller;
                    exclusiveActive = true;
                }

                property.SetValue(controller, false, null);
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Could not take controller input from Playnite.");
            }
        }

        private void ReleaseExclusiveController()
        {
            if (!exclusiveActive)
            {
                return;
            }

            exclusiveActive = false;
            try
            {
                var property = exclusiveGameController?.GetType().GetProperty("StandardProcessingEnabled");
                property?.SetValue(exclusiveGameController, exclusivePreviousStandardProcessing, null);
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Spotify] Could not return controller input to Playnite.");
            }

            exclusiveGameController = null;
        }

        // ======================= helpers =======================

        private static void RunOnUi(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public void Dispose()
        {
            try
            {
                signInCancellation?.Cancel();
                StopTimers();
                ReleaseExclusiveController();
                if (window != null)
                {
                    window.Close();
                }
            }
            catch
            {
            }

            api.Dispose();
        }

        // ======================= layout =======================

        private const string PanelXaml = @"
<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
        xmlns:sp='clr-namespace:AnikiHelper.Services.Spotify;assembly=AnikiHelper'
        xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
        x:Name='Root' Background='#FF141414' CornerRadius='0,0,20,20'
        BorderBrush='#26FFFFFF' BorderThickness='1,0,1,1'
        TextElement.FontFamily='Segoe UI Variable Display, Segoe UI'
        KeyboardNavigation.DirectionalNavigation='Continue'
        KeyboardNavigation.TabNavigation='Continue'>
  <Border.RenderTransform>
    <TranslateTransform x:Name='Slide'/>
  </Border.RenderTransform>
  <Border.Resources>
    <Style x:Key='IconBtn' TargetType='Button'>
      <Setter Property='Foreground' Value='#E6FFFFFF'/>
      <Setter Property='FontFamily' Value='Segoe Fluent Icons, Segoe MDL2 Assets'/>
      <Setter Property='FontSize' Value='30'/>
      <Setter Property='Width' Value='76'/>
      <Setter Property='Height' Value='76'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Button'>
            <Border x:Name='Bd' Background='Transparent' CornerRadius='38' BorderThickness='3' BorderBrush='Transparent'>
              <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsMouseOver' Value='True'>
                <Setter TargetName='Bd' Property='Background' Value='#22FFFFFF'/>
              </Trigger>
              <Trigger Property='IsKeyboardFocused' Value='True'>
                <Setter TargetName='Bd' Property='Background' Value='#30FFFFFF'/>
                <Setter TargetName='Bd' Property='BorderBrush' Value='#1DB954'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='PlayBtn' TargetType='Button'>
      <Setter Property='Foreground' Value='#121212'/>
      <Setter Property='FontFamily' Value='Segoe Fluent Icons, Segoe MDL2 Assets'/>
      <Setter Property='FontSize' Value='38'/>
      <Setter Property='Width' Value='104'/>
      <Setter Property='Height' Value='104'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Button'>
            <Grid>
              <Ellipse x:Name='Ring' Stroke='Transparent' StrokeThickness='4'/>
              <Ellipse x:Name='Disc' Fill='#F2F2F2' Margin='8'/>
              <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
            </Grid>
            <ControlTemplate.Triggers>
              <Trigger Property='IsMouseOver' Value='True'>
                <Setter TargetName='Disc' Property='Fill' Value='#FFFFFF'/>
              </Trigger>
              <Trigger Property='IsKeyboardFocused' Value='True'>
                <Setter TargetName='Ring' Property='Stroke' Value='#1DB954'/>
                <Setter TargetName='Disc' Property='Fill' Value='#FFFFFF'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='RowBtn' TargetType='Button'>
      <Setter Property='Foreground' Value='#FFFFFF'/>
      <Setter Property='Background' Value='Transparent'/>
      <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Button'>
            <Border x:Name='Bd' Background='{TemplateBinding Background}' CornerRadius='10' BorderThickness='2' BorderBrush='Transparent' Padding='12,8'>
              <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsMouseOver' Value='True'>
                <Setter TargetName='Bd' Property='Background' Value='#1FFFFFFF'/>
              </Trigger>
              <Trigger Property='IsKeyboardFocused' Value='True'>
                <Setter TargetName='Bd' Property='Background' Value='#2EFFFFFF'/>
                <Setter TargetName='Bd' Property='BorderBrush' Value='#1DB954'/>
              </Trigger>
              <Trigger Property='Tag' Value='MenuOpen'>
                <Setter TargetName='Bd' Property='Background' Value='#2EFFFFFF'/>
                <Setter TargetName='Bd' Property='BorderBrush' Value='#1DB954'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='PillBtn' TargetType='Button' BasedOn='{StaticResource RowBtn}'>
      <Setter Property='FontSize' Value='22'/>
      <Setter Property='FontWeight' Value='SemiBold'/>
      <Setter Property='MinWidth' Value='180'/>
      <Setter Property='Height' Value='60'/>
      <Setter Property='Margin' Value='0,0,16,0'/>
      <Setter Property='HorizontalContentAlignment' Value='Center'/>
    </Style>
    <DataTemplate x:Key='RowTemplate'>
      <Button Style='{StaticResource RowBtn}' Command='{Binding Play}' Margin='0,2'>
        <Grid>
          <Grid.ColumnDefinitions>
            <ColumnDefinition Width='64'/>
            <ColumnDefinition Width='*'/>
          </Grid.ColumnDefinitions>
          <Border Width='60' Height='60' CornerRadius='6' Background='#2A2A2A' SnapsToDevicePixels='True'>
            <Border.Clip>
              <RectangleGeometry Rect='0,0,60,60' RadiusX='6' RadiusY='6'/>
            </Border.Clip>
            <Grid>
              <TextBlock Text='&#xE8D6;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='24' Foreground='#59FFFFFF'
                         HorizontalAlignment='Center' VerticalAlignment='Center'/>
              <Grid x:Name='LikedTile' Visibility='Collapsed'>
                <Grid.Background>
                  <LinearGradientBrush StartPoint='0,0' EndPoint='1,1'>
                    <GradientStop Color='#4B2FD1' Offset='0'/>
                    <GradientStop Color='#8C8CF0' Offset='1'/>
                  </LinearGradientBrush>
                </Grid.Background>
                <TextBlock Text='&#xEB52;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='24' Foreground='#FFFFFF'
                           HorizontalAlignment='Center' VerticalAlignment='Center'/>
              </Grid>
              <Image sp:SpotifyCoverLoader.DecodeWidth='120' sp:SpotifyCoverLoader.Url='{Binding ImageUrl}'
                     Stretch='UniformToFill' RenderOptions.BitmapScalingMode='HighQuality'/>
            </Grid>
          </Border>
          <StackPanel Grid.Column='1' Margin='18,0,0,0' VerticalAlignment='Center'>
            <TextBlock Text='{Binding Title}' FontSize='22' FontWeight='SemiBold' Foreground='#FFFFFF' TextTrimming='CharacterEllipsis'/>
            <TextBlock Text='{Binding Subtitle}' FontSize='17' Foreground='#A7A7A7' TextTrimming='CharacterEllipsis' Margin='0,2,0,0'/>
          </StackPanel>
        </Grid>
      </Button>
      <DataTemplate.Triggers>
        <DataTrigger Binding='{Binding IsLiked}' Value='True'>
          <Setter TargetName='LikedTile' Property='Visibility' Value='Visible'/>
        </DataTrigger>
      </DataTemplate.Triggers>
    </DataTemplate>
    <DataTemplate x:Key='TileTemplate'>
      <Button Style='{StaticResource RowBtn}' Command='{Binding Play}' Margin='0,2,8,2' Width='178' HorizontalContentAlignment='Center'>
        <StackPanel Width='150'>
          <Border Width='150' Height='150' CornerRadius='8' Background='#2A2A2A'>
            <Border.Clip>
              <RectangleGeometry Rect='0,0,150,150' RadiusX='8' RadiusY='8'/>
            </Border.Clip>
            <Grid>
              <TextBlock Text='&#xE93C;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='40' Foreground='#59FFFFFF'
                         HorizontalAlignment='Center' VerticalAlignment='Center'/>
              <Grid x:Name='LikedTile' Visibility='Collapsed'>
                <Grid.Background>
                  <LinearGradientBrush StartPoint='0,0' EndPoint='1,1'>
                    <GradientStop Color='#4B2FD1' Offset='0'/>
                    <GradientStop Color='#8C8CF0' Offset='1'/>
                  </LinearGradientBrush>
                </Grid.Background>
                <TextBlock Text='&#xEB52;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='54' Foreground='#FFFFFF'
                           HorizontalAlignment='Center' VerticalAlignment='Center'/>
              </Grid>
              <Image sp:SpotifyCoverLoader.DecodeWidth='300' sp:SpotifyCoverLoader.Url='{Binding ImageUrl}'
                     Stretch='UniformToFill' RenderOptions.BitmapScalingMode='HighQuality'/>
            </Grid>
          </Border>
          <TextBlock Text='{Binding Title}' FontSize='18' FontWeight='SemiBold' Foreground='#FFFFFF'
                     TextTrimming='CharacterEllipsis' Margin='0,8,0,0'/>
          <TextBlock Text='{Binding Subtitle}' FontSize='15' Foreground='#A7A7A7' TextTrimming='CharacterEllipsis' Margin='0,2,0,0'/>
        </StackPanel>
      </Button>
      <DataTemplate.Triggers>
        <DataTrigger Binding='{Binding IsLiked}' Value='True'>
          <Setter TargetName='LikedTile' Property='Visibility' Value='Visible'/>
        </DataTrigger>
      </DataTemplate.Triggers>
    </DataTemplate>
  </Border.Resources>

  <Grid x:Name='RootGrid'>
    <Grid x:Name='BgHost' IsHitTestVisible='False'>
      <Image x:Name='BgArt' Stretch='Fill' RenderOptions.BitmapScalingMode='Linear'/>
      <Border Background='#73000000'/>
    </Grid>
    <Grid x:Name='MainView'>
      <Grid.RowDefinitions>
        <RowDefinition Height='Auto'/>
        <RowDefinition Height='Auto'/>
        <RowDefinition Height='Auto'/>
        <RowDefinition Height='*'/>
      </Grid.RowDefinitions>

      <Grid Grid.Row='0' Margin='40,36,32,0'>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width='Auto'/>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='Auto'/>
        </Grid.ColumnDefinitions>
        <Border Width='120' Height='120' CornerRadius='6' Background='#2A2A2A' ClipToBounds='True'>
          <Image x:Name='Art' Stretch='UniformToFill' RenderOptions.BitmapScalingMode='HighQuality'/>
        </Border>
        <StackPanel Grid.Column='1' Margin='30,0,16,0' VerticalAlignment='Center'>
          <TextBlock x:Name='TitleText' FontSize='36' FontWeight='Bold' Foreground='#FFFFFF' TextTrimming='CharacterEllipsis' Text='Spotify'/>
          <TextBlock x:Name='ArtistText' FontSize='24' Foreground='#B3B3B3' TextTrimming='CharacterEllipsis' Margin='0,6,0,0'/>
          <TextBlock x:Name='DeviceText' FontSize='17' Foreground='#1DB954' TextTrimming='CharacterEllipsis' Margin='0,6,0,0'/>
        </StackPanel>
        <Button x:Name='HeartBtn' Grid.Column='2' Style='{StaticResource IconBtn}' FontSize='34' VerticalAlignment='Center'/>
      </Grid>

      <Grid Grid.Row='1' Margin='40,28,40,4'>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='Auto'/>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='Auto'/>
        </Grid.ColumnDefinitions>
        <Button x:Name='ShuffleBtn' Grid.Column='0' Style='{StaticResource IconBtn}' FontSize='28'/>
        <Button x:Name='PrevBtn' Grid.Column='1' Style='{StaticResource IconBtn}' FontSize='34'/>
        <Button x:Name='PlayBtn' Grid.Column='2' Style='{StaticResource PlayBtn}'/>
        <Button x:Name='NextBtn' Grid.Column='3' Style='{StaticResource IconBtn}' FontSize='34'/>
        <Button x:Name='RepeatBtn' Grid.Column='4' Style='{StaticResource IconBtn}' FontSize='28'/>
        <Button x:Name='SideToggleBtn' Grid.Column='5' Style='{StaticResource IconBtn}'
                Width='52' Height='76' FontSize='24' Foreground='#FFFFFF' Margin='0,0,-16,0'/>
      </Grid>

      <Grid Grid.Row='2'>
        <Grid.RowDefinitions>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
        </Grid.RowDefinitions>
        <Canvas x:Name='ProgressTrack' Margin='40,0,40,0' Height='44'/>
        <Grid Grid.Row='1' Margin='40,0,40,14'>
          <TextBlock x:Name='ElapsedText' FontSize='16' Foreground='#B3FFFFFF' HorizontalAlignment='Left'/>
          <TextBlock x:Name='DurationText' FontSize='16' Foreground='#B3FFFFFF' HorizontalAlignment='Right'/>
        </Grid>
        <Border Grid.Row='2' Height='1' Background='#26FFFFFF'/>
      </Grid>

      <ScrollViewer x:Name='ListScroll' Grid.Row='3' Focusable='False'
                    VerticalScrollBarVisibility='Hidden' HorizontalScrollBarVisibility='Disabled'
                    PanningMode='VerticalOnly'>
        <Grid>
        <StackPanel x:Name='PlaylistView' Margin='24,18,24,28' Visibility='Collapsed'>
          <Grid Margin='12,6,12,22'>
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width='Auto'/>
              <ColumnDefinition Width='*'/>
            </Grid.ColumnDefinitions>
            <!-- Shadow and the rounded cover are separate layers: an effect on a clipped
                 element gives ragged edges. The cover is clipped to real rounded corners. -->
            <Grid Width='200' Height='200' SnapsToDevicePixels='True'>
              <Border CornerRadius='10' Background='#4B2FD1'>
                <Border.Effect>
                  <DropShadowEffect BlurRadius='24' ShadowDepth='5' Opacity='0.55'/>
                </Border.Effect>
              </Border>
              <Grid>
                <Grid.Clip>
                  <RectangleGeometry Rect='0,0,200,200' RadiusX='10' RadiusY='10'/>
                </Grid.Clip>
                <Grid.Background>
                  <LinearGradientBrush StartPoint='0,0' EndPoint='1,1'>
                    <GradientStop Color='#4B2FD1' Offset='0'/>
                    <GradientStop Color='#8C8CF0' Offset='1'/>
                  </LinearGradientBrush>
                </Grid.Background>
                <TextBlock x:Name='PlaylistCoverGlyph' Text='&#xEB52;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets'
                           FontSize='72' Foreground='#FFFFFF' HorizontalAlignment='Center' VerticalAlignment='Center'/>
                <Image x:Name='PlaylistCover' sp:SpotifyCoverLoader.DecodeWidth='400'
                       Stretch='UniformToFill' RenderOptions.BitmapScalingMode='HighQuality'/>
              </Grid>
            </Grid>
            <StackPanel Grid.Column='1' Margin='28,0,0,0' VerticalAlignment='Center'>
              <TextBlock x:Name='PlaylistTitle' FontSize='34' FontWeight='Bold' Foreground='#FFFFFF'
                         TextWrapping='Wrap' TextTrimming='CharacterEllipsis' MaxHeight='92'/>
              <TextBlock x:Name='PlaylistAuthor' FontSize='22' Foreground='#E0E0E0' Margin='0,8,0,0' TextTrimming='CharacterEllipsis'/>
              <TextBlock x:Name='PlaylistSubtitle' FontSize='17' Foreground='#A7A7A7' Margin='0,8,0,0' TextTrimming='CharacterEllipsis'/>
            </StackPanel>
          </Grid>
          <ItemsControl x:Name='PlaylistTracks' Focusable='False' ItemTemplate='{StaticResource RowTemplate}'
                        KeyboardNavigation.DirectionalNavigation='Continue'/>
          <StackPanel x:Name='ArtistView' Visibility='Collapsed'>
            <TextBlock x:Name='ArtistLatestHeader' Text='Latest songs' FontSize='24' FontWeight='Bold' Foreground='#FFFFFF' Margin='12,0,0,8'/>
            <ItemsControl x:Name='ArtistLatest' Focusable='False' ItemTemplate='{StaticResource RowTemplate}'
                          KeyboardNavigation.DirectionalNavigation='Continue'/>
            <Button x:Name='ArtistMoreBtn' Style='{StaticResource RowBtn}' HorizontalAlignment='Center' Width='110' Height='42'
                    Margin='0,4,0,0' HorizontalContentAlignment='Center' Visibility='Collapsed'>
              <TextBlock Text='•••' FontSize='24' Foreground='#D9FFFFFF' Margin='0,-6,0,0'/>
            </Button>
            <TextBlock x:Name='ArtistAlbumsHeader' Text='Albums &amp; singles' FontSize='24' FontWeight='Bold' Foreground='#FFFFFF' Margin='12,20,0,8'/>
            <ScrollViewer x:Name='ArtistAlbumsScroll' Focusable='False' HorizontalScrollBarVisibility='Hidden'
                          VerticalScrollBarVisibility='Disabled' PanningMode='HorizontalOnly'>
              <ItemsControl x:Name='ArtistAlbums' Focusable='False' ItemTemplate='{StaticResource TileTemplate}'
                            KeyboardNavigation.DirectionalNavigation='Continue'>
                <ItemsControl.ItemsPanel>
                  <ItemsPanelTemplate>
                    <StackPanel Orientation='Horizontal'/>
                  </ItemsPanelTemplate>
                </ItemsControl.ItemsPanel>
              </ItemsControl>
            </ScrollViewer>
            <TextBlock x:Name='ArtistTopHeader' Text='Top 10' FontSize='24' FontWeight='Bold' Foreground='#FFFFFF' Margin='12,20,0,8'/>
            <ItemsControl x:Name='ArtistTop' Focusable='False' ItemTemplate='{StaticResource RowTemplate}'
                          KeyboardNavigation.DirectionalNavigation='Continue'/>
          </StackPanel>
          <TextBlock x:Name='PlaylistStatus' Margin='12,16,0,0' FontSize='20' Foreground='#A7A7A7' Visibility='Collapsed'/>
        </StackPanel>
        <StackPanel x:Name='QueueView' Margin='24,18,24,28' Visibility='Collapsed'>
          <StackPanel Margin='12,0,12,14'>
            <TextBlock Text='Queue' FontSize='30' FontWeight='Bold' Foreground='#FFFFFF'/>
            <TextBlock x:Name='QueueSubtitle' FontSize='18' Foreground='#A7A7A7' Margin='0,4,0,0' Text='B to go back'/>
          </StackPanel>
          <ItemsControl x:Name='QueueList' Focusable='False' ItemTemplate='{StaticResource RowTemplate}'
                        KeyboardNavigation.DirectionalNavigation='Continue'/>
          <TextBlock x:Name='QueueStatus' Margin='12,16,0,0' FontSize='20' Foreground='#A7A7A7' Visibility='Collapsed'/>
        </StackPanel>
        <StackPanel x:Name='LibraryView' Margin='24,18,24,28'>
          <Grid Margin='0,0,0,12'>
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width='Auto'/>
              <ColumnDefinition Width='*'/>
            </Grid.ColumnDefinitions>
          <Button x:Name='QueueBtn' Grid.Column='0' Style='{StaticResource RowBtn}' Margin='0,0,4,0'>
            <Border Background='#2A2A2A' CornerRadius='26' Padding='18,12'>
              <StackPanel Orientation='Horizontal'>
                <TextBlock Text='&#xE8FD;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='22'
                           Foreground='#FFFFFF' VerticalAlignment='Center'/>
                <TextBlock Text='Queue' FontSize='22' FontWeight='SemiBold' Foreground='#FFFFFF'
                           Margin='12,0,0,0' VerticalAlignment='Center'/>
              </StackPanel>
            </Border>
          </Button>
          <Button x:Name='SearchBtn' Grid.Column='1' Style='{StaticResource RowBtn}'>
            <Border Background='#2A2A2A' CornerRadius='26' Padding='20,12'>
              <StackPanel Orientation='Horizontal'>
                <TextBlock Text='&#xE721;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='22'
                           Foreground='#B3B3B3' VerticalAlignment='Center'/>
                <TextBlock x:Name='SearchText' Text='What do you want to play?' FontSize='22' Foreground='#B3B3B3'
                           Margin='14,0,0,0' VerticalAlignment='Center' TextTrimming='CharacterEllipsis'/>
              </StackPanel>
            </Border>
          </Button>
          </Grid>
          <StackPanel x:Name='SearchSection' Visibility='Collapsed' Margin='0,0,0,18'>
            <Button x:Name='SearchHeader' Style='{StaticResource RowBtn}'>
              <Grid>
                <TextBlock Text='Search results' FontSize='28' FontWeight='Bold' Foreground='#FFFFFF'/>
                <TextBlock x:Name='SearchChevron' HorizontalAlignment='Right' VerticalAlignment='Center'
                           FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='24' Foreground='#FFFFFF'/>
              </Grid>
            </Button>
            <ItemsControl x:Name='SearchList' Focusable='False' ItemTemplate='{StaticResource RowTemplate}'
                          KeyboardNavigation.DirectionalNavigation='Continue'/>
            <TextBlock x:Name='SearchStatus' Margin='12,10,0,0' FontSize='20' Foreground='#A7A7A7' Visibility='Collapsed'/>
          </StackPanel>
          <Button x:Name='PlaylistsHeader' Style='{StaticResource RowBtn}'>
            <Grid>
              <TextBlock Text='Your playlists' FontSize='28' FontWeight='Bold' Foreground='#FFFFFF'/>
              <TextBlock x:Name='PlaylistsChevron' HorizontalAlignment='Right' VerticalAlignment='Center'
                         FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='24' Foreground='#FFFFFF'/>
            </Grid>
          </Button>
          <ScrollViewer x:Name='PlaylistScroll' Focusable='False' HorizontalScrollBarVisibility='Hidden'
                        VerticalScrollBarVisibility='Disabled' PanningMode='HorizontalOnly'>
            <ItemsControl x:Name='PlaylistList' Focusable='False' ItemTemplate='{StaticResource TileTemplate}'
                          KeyboardNavigation.DirectionalNavigation='Continue'>
              <ItemsControl.ItemsPanel>
                <ItemsPanelTemplate>
                  <StackPanel Orientation='Horizontal'/>
                </ItemsPanelTemplate>
              </ItemsControl.ItemsPanel>
            </ItemsControl>
          </ScrollViewer>
          <Button x:Name='RecentHeader' Style='{StaticResource RowBtn}' Margin='0,18,0,0'>
            <Grid>
              <TextBlock Text='Recently played' FontSize='28' FontWeight='Bold' Foreground='#FFFFFF'/>
              <TextBlock x:Name='RecentChevron' HorizontalAlignment='Right' VerticalAlignment='Center'
                         FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='24' Foreground='#FFFFFF'/>
            </Grid>
          </Button>
          <StackPanel x:Name='RecentSection'>
            <ItemsControl x:Name='RecentList' Focusable='False' ItemTemplate='{StaticResource RowTemplate}'
                          KeyboardNavigation.DirectionalNavigation='Continue'/>
            <Button x:Name='RecentMoreBtn' Style='{StaticResource RowBtn}' HorizontalAlignment='Center' Width='110' Height='42'
                    Margin='0,4,0,0' HorizontalContentAlignment='Center' Visibility='Collapsed'>
              <TextBlock Text='•••' FontSize='24' Foreground='#D9FFFFFF' Margin='0,-6,0,0'/>
            </Button>
          </StackPanel>
          <TextBlock x:Name='ListStatus' Margin='12,16,0,0' FontSize='20' Foreground='#A7A7A7' Visibility='Collapsed'/>
        </StackPanel>
        </Grid>
      </ScrollViewer>
    </Grid>

    <StackPanel x:Name='SetupView' Margin='48,44,48,32' Visibility='Collapsed'>
      <TextBlock x:Name='SetupTitle' FontSize='36' FontWeight='Bold' Foreground='#FFFFFF'/>
      <TextBlock x:Name='SetupText' FontSize='21' Foreground='#CFCFCF' TextWrapping='Wrap' Margin='0,18,0,28' LineHeight='34'/>
      <StackPanel Orientation='Horizontal'>
        <Button x:Name='SetupPrimary' Style='{StaticResource PillBtn}' Background='#1DB954'/>
        <Button x:Name='SetupSecondary' Style='{StaticResource PillBtn}'/>
      </StackPanel>
      <TextBlock Margin='0,28,0,0' FontSize='18' Foreground='#8A8A8A' TextWrapping='Wrap'
                 Text='Controller: D-pad / left stick to move, A to select, B to close.'/>
    </StackPanel>

    <Grid x:Name='RowMenuLayer' Visibility='Collapsed' Background='#59000000'>
      <Border x:Name='RowMenu' HorizontalAlignment='Left' VerticalAlignment='Top' Width='360'
              Background='#F5242424' CornerRadius='12' Padding='8' BorderBrush='#33FFFFFF' BorderThickness='1'>
        <StackPanel KeyboardNavigation.DirectionalNavigation='Cycle'>
          <Button x:Name='MenuQueueBtn' Style='{StaticResource RowBtn}'>
            <StackPanel Orientation='Horizontal'>
              <TextBlock Text='&#xE8FD;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='22'
                         Foreground='#FFFFFF' VerticalAlignment='Center'/>
              <TextBlock Text='Add to queue' FontSize='22' Foreground='#FFFFFF' Margin='14,0,0,0' VerticalAlignment='Center'/>
            </StackPanel>
          </Button>
          <Button x:Name='MenuLikeBtn' Style='{StaticResource RowBtn}' Margin='0,4,0,0'>
            <StackPanel Orientation='Horizontal'>
              <TextBlock Text='&#xEB52;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='22'
                         Foreground='#1DB954' VerticalAlignment='Center'/>
              <TextBlock Text='Add to Liked Songs' FontSize='22' Foreground='#FFFFFF' Margin='14,0,0,0' VerticalAlignment='Center'/>
            </StackPanel>
          </Button>
          <Button x:Name='MenuArtistBtn' Style='{StaticResource RowBtn}' Margin='0,4,0,0'>
            <StackPanel Orientation='Horizontal'>
              <TextBlock Text='&#xE77B;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='22'
                         Foreground='#FFFFFF' VerticalAlignment='Center'/>
              <TextBlock Text='Go to artist' FontSize='22' Foreground='#FFFFFF' Margin='14,0,0,0' VerticalAlignment='Center'/>
            </StackPanel>
          </Button>
        </StackPanel>
      </Border>
    </Grid>

    <Border x:Name='Toast' VerticalAlignment='Bottom' HorizontalAlignment='Center' Margin='0,0,0,26'
            Background='#F02A2A2A' CornerRadius='12' Padding='22,12' Visibility='Collapsed' IsHitTestVisible='False'>
      <TextBlock x:Name='ToastText' FontSize='20' Foreground='#FFFFFF'/>
    </Border>
  </Grid>
</Border>";
    }
}
