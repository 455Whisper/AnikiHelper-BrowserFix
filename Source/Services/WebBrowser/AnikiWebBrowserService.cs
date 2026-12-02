using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AnikiHelper.Services.WebBrowser
{
    internal struct WebBrowserGamepadInputState
    {
        public short LeftX;
        public short LeftY;
        public short RightX;
        public short RightY;
        public bool LeftClick;
        public bool ActivatePressed;
        public bool BackPressed;
        public bool ClosePressed;
        public bool KeyboardPressed;
        public bool AddressPressed;
        public bool EnterPressed;
        public bool PreviousPressed;
        public bool NextPressed;
        public bool DPadUpPressed;
        public bool DPadDownPressed;
        public bool DPadLeftPressed;
        public bool DPadRightPressed;
        public bool LeftStickHeld;
        public bool RightStickHeld;
        public bool IsFullPadState;
        public int ButtonMask;
        public short LeftTrigger;
        public short RightTrigger;
    }

    internal enum AnikiWebBrowserViewMode
    {
        Home,
        Web
    }

    /// <summary>Controller-friendly WebView2 browser with a native favorites home screen.</summary>
    internal sealed class AnikiWebBrowserService : IDisposable
    {
        private const int MinimumWidth = 900;
        private const int MinimumHeight = 600;
        private const int FooterHeight = 62;
        private const int DiscreteActionCooldownMs = 180;
        private const int HomeStickThreshold = 18000;
        private const int HomePointerThreshold = 6500;
        private const int FooterAutoHideDelayMs = 3000;
        private const int FooterActivityThrottleMs = 120;
        private const long AutoCacheTrimThresholdBytes = 250L * 1024L * 1024L;

        // WebView2/Chromium folders that contain rebuildable cache data.
        // Deliberately exclude Cookies, Local Storage, IndexedDB, History,
        // Login Data and other profile data so website sessions are preserved.
        private static readonly string[] DisposableCacheDirectoryNames =
        {
            "Cache",
            "Code Cache",
            "GPUCache",
            "CacheStorage",
            "DawnCache",
            "DawnGraphiteCache",
            "GraphiteDawnCache",
            "GrShaderCache",
            "ShaderCache",
            "Media Cache"
        };

        private const string ControllerCompatibilityScript = @"
(() => {
    // Custom: gamepad access is blocked in cursor mode and passed through in
    // game controller mode (toggled from the host with L3).
    window.__anikiPadPass = window.__anikiPadPass === true;
    const realGetGamepads = navigator.getGamepads ? navigator.getGamepads.bind(navigator) : (() => []);
    // Virtual Xbox pad fed by the host (Aniki reads the controller and posts its state).
    let vpad = null;
    const mkBtn = (p, v) => ({ pressed: p, touched: p, value: v });
    const announce = () => {
        try {
            const ev = new Event('gamepadconnected');
            Object.defineProperty(ev, 'gamepad', { value: vpad });
            window.dispatchEvent(ev);
        } catch (_) { }
    };
    try {
        window.chrome.webview.addEventListener('message', e => {
            const d = e.data;
            if (typeof d !== 'string' || d.indexOf('aniki-pad:') !== 0) { return; }
            const v = d.slice(10).split(',').map(Number);
            const m = v[0];
            const buttons = [];
            for (let i = 0; i < 17; i++) {
                if (i === 6) { buttons.push(mkBtn(v[5] > 0.12, v[5])); continue; }
                if (i === 7) { buttons.push(mkBtn(v[6] > 0.12, v[6])); continue; }
                const p = ((m >> i) & 1) === 1;
                buttons.push(mkBtn(p, p ? 1 : 0));
            }
            const first = !vpad;
            vpad = {
                id: 'Xbox 360 Controller (XInput STANDARD GAMEPAD)',
                index: 0,
                connected: true,
                mapping: 'standard',
                timestamp: performance.now(),
                axes: [v[1], v[2], v[3], v[4]],
                buttons: buttons,
                vibrationActuator: null,
                hapticActuators: []
            };
            if (first && window.__anikiPadPass) { announce(); }
        });
    } catch (_) { }
    try {
        Object.defineProperty(navigator, 'getGamepads', {
            configurable: true,
            value: () => window.__anikiPadPass
                ? (vpad ? [vpad, null, null, null] : realGetGamepads())
                : []
        });
    } catch (_) { }

    const blockPadEvent = event => {
        if (!window.__anikiPadPass) {
            try { event.stopImmediatePropagation(); } catch (_) { }
        }
    };
    window.addEventListener('gamepadconnected', blockPadEvent, true);
    window.addEventListener('gamepaddisconnected', blockPadEvent, true);

    window.__anikiSetPadPass = on => {
        window.__anikiPadPass = !!on;
        if (!on) { vpad = null; }
        if (on) {
            try {
                for (const pad of realGetGamepads()) {
                    if (pad) { window.dispatchEvent(new GamepadEvent('gamepadconnected', { gamepad: pad })); }
                }
            } catch (_) { }
        }
    };

    const styleId = 'aniki-controller-cursor-style';
    const ensureCursorStyle = () => {
        try {
            if (!document.documentElement || document.getElementById(styleId)) {
                return;
            }

            const style = document.createElement('style');
            style.id = styleId;
            style.textContent = `
                html, body, * { cursor: default !important; }
                a, a *, button, button *, summary, [role=""button""], [role=""link""],
                input[type=""button""], input[type=""submit""], input[type=""checkbox""],
                input[type=""radio""], select, label[for] { cursor: pointer !important; }
                input:not([type=""button""]):not([type=""submit""]):not([type=""checkbox""]):not([type=""radio""]),
                textarea, [contenteditable=""true""] { cursor: text !important; }
            `;
            document.documentElement.appendChild(style);
        } catch (_) { }
    };

    // Custom: page cursor styles are no longer overridden; the real cursor
    // is reported to the host and drawn there.
})();";

        private const string UserActivityScript = @"
(() => {
    if (window.__anikiUserActivityInstalled) {
        return;
    }

    window.__anikiUserActivityInstalled = true;
    let lastNotification = 0;

    const notifyActivity = () => {
        const now = Date.now();
        if (now - lastNotification < 150) {
            return;
        }

        lastNotification = now;
        try {
            window.chrome.webview.postMessage('aniki-web-activity');
        } catch (_) { }
    };

    window.addEventListener('pointermove', notifyActivity, true);
    window.addEventListener('pointerdown', notifyActivity, true);
    window.addEventListener('wheel', notifyActivity, { capture: true, passive: true });
    window.addEventListener('scroll', notifyActivity, { capture: true, passive: true });
    window.addEventListener('keydown', notifyActivity, true);
    window.addEventListener('touchstart', notifyActivity, { capture: true, passive: true });

    // Custom: report what cursor the page wants (pointer / text / default).
    let lastCursor = '';
    let pendingTarget = null;
    let cursorFrame = 0;
    const classify = el => {
        try {
            if (!(el instanceof Element)) { return 'default'; }
            const c = getComputedStyle(el).cursor || '';
            if (c.indexOf('pointer') >= 0) { return 'pointer'; }
            if (c.indexOf('text') >= 0) { return 'text'; }
            if (c === 'auto') {
                if (el.closest('a[href], button, summary, select, label[for], [role=""button""], [role=""link""]')) { return 'pointer'; }
                if (el.isContentEditable || el.matches('textarea, input:not([type=""button""]):not([type=""submit""]):not([type=""checkbox""]):not([type=""radio""]):not([type=""range""])')) { return 'text'; }
            }
        } catch (_) { }
        return 'default';
    };
    let lastOverFrame = null;
    const flushCursor = () => {
        cursorFrame = 0;
        const kind = classify(pendingTarget);
        if (kind !== lastCursor) {
            lastCursor = kind;
            try { window.chrome.webview.postMessage('aniki-cursor:' + kind); } catch (_) { }
        }
        const overFrame = !!(pendingTarget && /^(IFRAME|FRAME|EMBED|OBJECT)$/.test(pendingTarget.tagName || ''));
        if (overFrame !== lastOverFrame) {
            lastOverFrame = overFrame;
            try { window.chrome.webview.postMessage('aniki-frame:' + (overFrame ? '1' : '0')); } catch (_) { }
        }
    };

    // Custom: controller scrolling animated by the page itself, once per displayed
    // frame. The host only sends the stick's target speed (-1..1, + = down).
    if (window.top === window) {
        const MAX_PX_PER_SEC = 3000;
        let px = window.innerWidth / 2, py = window.innerHeight / 2;
        let target = 0, vel = 0, rem = 0, lastT = 0, raf = 0, scroller = null;
        window.addEventListener('pointermove', e => { px = e.clientX; py = e.clientY; scroller = null; }, { capture: true, passive: true });
        const findScroller = () => {
            let el = document.elementFromPoint(px, py);
            while (el && el !== document.body && el !== document.documentElement) {
                try {
                    const oy = getComputedStyle(el).overflowY;
                    if (/(auto|scroll|overlay)/.test(oy) && el.scrollHeight > el.clientHeight + 1) { return el; }
                } catch (_) { }
                el = el.parentElement;
            }
            return null;
        };
        const step = t => {
            const dt = Math.min(0.05, Math.max(0.001, (t - lastT) / 1000));
            lastT = t;
            const k = target !== 0 ? 9 : 5;
            vel += (target * MAX_PX_PER_SEC - vel) * (1 - Math.exp(-k * dt));
            if (target === 0 && Math.abs(vel) < 4) { vel = 0; rem = 0; raf = 0; return; }
            rem += vel * dt;
            const move = Math.trunc(rem);
            if (move !== 0) {
                rem -= move;
                if (scroller === null) { scroller = findScroller() || false; }
                try {
                    if (scroller) { scroller.scrollBy({ top: move, behavior: 'instant' }); }
                    else { window.scrollBy({ top: move, behavior: 'instant' }); }
                } catch (_) { }
            }
            raf = requestAnimationFrame(step);
        };
        try {
            window.chrome.webview.addEventListener('message', e => {
                const d = e.data;
                if (typeof d !== 'string' || d.indexOf('aniki-scroll:') !== 0) { return; }
                target = Math.max(-1, Math.min(1, parseFloat(d.slice(13)) || 0));
                if (!raf && target !== 0) {
                    scroller = null;
                    lastT = performance.now();
                    raf = requestAnimationFrame(step);
                }
            });
        } catch (_) { }
    }
    const queueCursor = e => {
        pendingTarget = e.target;
        if (!cursorFrame) { cursorFrame = requestAnimationFrame(flushCursor); }
    };
    window.addEventListener('pointerover', queueCursor, true);
    window.addEventListener('pointermove', queueCursor, { capture: true, passive: true });
})();";

        private readonly IPlayniteAPI api;
        private readonly ILogger logger;
        private readonly Action openVirtualKeyboard;
        private readonly Func<IEnumerable<AnikiWebFavorite>> favoritesProvider;
        private readonly BrowserPointerController pointerController;
        private readonly string userDataFolder;
        private readonly Task startupCacheCleanupTask;

        private Window windowHost;
        private Grid browserArea;
        private AnikiWebBrowserHomeView homeView;
        private WebView2CompositionControl webView;
        private TextBlock loadingText;
        private StackPanel footerLegendPanel;
        private TextBlock footerStatusText;
        private Border footerContainer;
        private RowDefinition footerRow;
        private DispatcherTimer footerAutoHideTimer;
        private CoreWebView2Environment environment;

        private string pendingAddress = string.Empty;
        private string requestedTitle = string.Empty;
        private volatile bool browserWindowActive;
        private int controllerFocusRecoveryQueued;
        private object browserGameController;
        private bool browserControllerOverrideActive;
        private bool browserPreviousStandardProcessingEnabled;
        private bool initializing;
        private bool closing;
        private bool disposed;
        private bool pointerSessionActive;
        private int sessionGeneration;
        private DateTime lastDiscreteActionUtc = DateTime.MinValue;
        private DateTime lastFooterActivityUtc = DateTime.MinValue;
        private int lastHomeStickDirection;
        private bool homePointerMode;
        private AnikiWebBrowserViewMode viewMode = AnikiWebBrowserViewMode.Home;

        public event Action<bool> OpenStateChanged;

        public AnikiWebBrowserService(
            IPlayniteAPI api,
            ILogger logger,
            Action openVirtualKeyboard,
            Func<IEnumerable<AnikiWebFavorite>> favoritesProvider,
            string userDataFolder)
        {
            this.api = api;
            this.logger = logger;
            this.openVirtualKeyboard = openVirtualKeyboard;
            this.favoritesProvider = favoritesProvider;
            this.userDataFolder = ResolveUserDataFolder(api, userDataFolder);
            pointerController = new BrowserPointerController(logger, FooterHeight);
            pointerController.PageScrollSink = SendPageScroll;

            // Run the size check away from the UI thread. WebView initialization waits
            // for this task before opening the profile, so cache files cannot be deleted
            // while WebView2 is using them.
            startupCacheCleanupTask = Task.Run((Action)TryAutoTrimWebViewCache);
        }

        public bool IsOpen
        {
            get
            {
                var host = windowHost;
                return host != null && host.IsVisible;
            }
        }

        public bool IsControllerInputActive
        {
            // Keep controller ownership for the whole lifetime of the visible browser
            // window. A temporary WPF Deactivated event (for example while the Aniki
            // keyboard owns focus) must not hand controller input back to Playnite,
            // otherwise the browser can become impossible to recover with a gamepad.
            get { return IsOpen && !closing; }
        }

        public bool IsHomeControllerNavigationActive
        {
            get
            {
                return IsControllerInputActive &&
                       browserWindowActive &&
                       viewMode == AnikiWebBrowserViewMode.Home;
            }
        }

        public void OpenHome()
        {
            InvokeOnUi(OpenHomeCore);
        }

        public void Open(string address, string title = null)
        {
            var normalized = NormalizeAddress(address);
            if (normalized == null)
            {
                ShowInvalidAddressMessage();
                return;
            }

            InvokeOnUi(delegate { OpenAddressCore(normalized, title); });
        }

        public void Close()
        {
            InvokeOnUi(CloseCore);
        }

        public Task ClearCacheAsync()
        {
            return RunProfileOperationAsync(
                profile => profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.DiskCache |
                    CoreWebView2BrowsingDataKinds.CacheStorage));
        }

        public Task ClearAllBrowserDataAsync()
        {
            return RunProfileOperationAsync(
                profile => profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.AllProfile));
        }

        /// <summary>Set by the plugin: opens the playback devices / mixer box over the browser.</summary>
        public Action OpenAudioControls { get; set; }

        /// <summary>
        /// Set by the plugin: the login screen video to loop behind the home screen (null = the
        /// plain dark background).
        /// </summary>
        public Func<Uri> BackgroundVideoProvider { get; set; }

        private global::AnikiHelper.Services.UI.LoopingVideoBackground homeVideo;

        private DateTime lastAudioControlsUtc = DateTime.MinValue;
        private DateTime lastFooterToggleUtc = DateTime.MinValue;

        /// <summary>Gives the browser window focus back (after the audio box closes).</summary>
        public void Reactivate()
        {
            InvokeOnUi(delegate
            {
                if (IsOpen && windowHost != null && windowHost.IsVisible && !closing)
                {
                    BringBrowserToForeground();
                }
            });
        }

        public void ProcessControllerInput(WebBrowserGamepadInputState state)
        {
            // Playnite's keyboard is open over the page: it owns the controller until it closes
            // (otherwise B/Select there would also close or click the browser behind it).
            if (keyboardPromptOpen)
            {
                pointerController.SuspendInput();
                ResetHomeStickState();
                return;
            }

            if (!IsControllerInputActive)
            {
                pointerController.SuspendInput();
                ResetHomeStickState();
                return;
            }

            if (state.ClosePressed || state.BackPressed)
            {
                logger?.Info($"[AnikiHelper][WebBrowser][Buttons] {(state.ClosePressed ? "Select" : "B")} | Mode={viewMode}, Active={browserWindowActive}, GameMode={gamepadPassthrough}, YouTubeTV={youTubeTvSession}, Extensions={extensionsOverlay != null && extensionsOverlay.IsOpen}.");
            }

            // Custom: L3 tap enters game controller mode, L3 hold (1s) leaves it.
            HandleGameModeChord(state);
            if (gamepadPassthrough)
            {
                ForwardVirtualPadState(state);
                return;
            }

            // YouTube's TV app (phone cast): it is driven by keys, not a mouse pointer. Send the
            // controller as keys straight into the page (works whatever window Windows thinks is
            // in front) and keep the controller away from Playnite's menus behind.
            if (HandleYouTubeTvInput(state))
            {
                return;
            }

            // First controller input restores browser focus; close still works as a failsafe.
            if (!browserWindowActive && IsBrowserOrPageForeground())
            {
                // Recover silently: the page engine had focus, the browser never really left.
                browserWindowActive = true;
            }

            if (!browserWindowActive)
            {
                pointerController.SuspendInput();
                ResetHomeStickState();

                if (state.ClosePressed || (state.BackPressed && viewMode == AnikiWebBrowserViewMode.Home))
                {
                    global::AnikiHelper.AnikiLog.Debug(logger, 
                        "[AnikiHelper][WebBrowser][ControllerRecovery] Close accepted while browser window is inactive.");
                    InvokeOnUi(CloseCore);
                    return;
                }

                if (HasControllerFocusRecoveryRequest(state))
                {
                    QueueControllerFocusRecovery();
                }

                // Custom: on a web page, don't swallow the press that brings the browser back —
                // the D-pad shortcuts (audio, extensions, bar, add) act on the same press.
                var dpadShortcut = state.DPadLeftPressed || state.DPadRightPressed || state.DPadUpPressed || state.DPadDownPressed;
                if (!(viewMode == AnikiWebBrowserViewMode.Web && dpadShortcut && windowHost != null && windowHost.IsVisible))
                {
                    return;
                }

                logger?.Info("[AnikiHelper][WebBrowser][Focus] D-pad shortcut while the browser was inactive; reactivating and acting on the same press.");
                InvokeOnUi(BringBrowserToForeground);
            }

            // Restore native pointer state after keyboard/WebView focus handoffs.
            if (pointerSessionActive && pointerController.ResumeInputIfSuspended())
            {
                global::AnikiHelper.AnikiLog.Debug(logger, 
                    $"[AnikiHelper][WebBrowser][Pointer] Suspended pointer input automatically resumed | HostActive={windowHost?.IsActive == true}, BrowserActiveFlag={browserWindowActive}, Mode={viewMode}.");
            }

            if (viewMode == AnikiWebBrowserViewMode.Web)
            {
                // Extensions drop-down open: it takes the D-pad / A / B.
                if (extensionsOverlay != null && extensionsOverlay.IsOpen)
                {
                    if (state.ClosePressed)
                    {
                        InvokeOnUi(CloseCore);
                        return;
                    }

                    if (extensionsOverlay.IsPopupOpen)
                    {
                        // Interact with the extension page using the cursor.
                        pointerController.ProcessInput(state);
                    }
                    else
                    {
                        var still = state;
                        still.LeftX = 0;
                        still.LeftY = 0;
                        still.RightX = 0;
                        still.RightY = 0;
                        still.LeftClick = false;
                        pointerController.ProcessInput(still);
                    }

                    if (state.DPadUpPressed) { InvokeOnUi(() => OverlayMoveCore(FocusNavigationDirection.Up)); }
                    if (state.DPadDownPressed) { InvokeOnUi(() => OverlayMoveCore(FocusNavigationDirection.Down)); }
                    if (state.DPadLeftPressed) { InvokeOnUi(() => OverlayMoveCore(FocusNavigationDirection.Left)); }
                    if (state.DPadRightPressed) { InvokeOnUi(() => OverlayMoveCore(FocusNavigationDirection.Right)); }
                    if (state.ActivatePressed) { InvokeOnUi(OverlayActivateCore); }
                    if (state.BackPressed) { InvokeOnUi(OverlayBackCore); }
                    return;
                }

                // D-pad down on a Chrome Web Store extension page: add it to Aniki.
                if (state.DPadDownPressed && storeExtensionId != null)
                {
                    InvokeOnUi(() => { var t = InstallFromStoreAsync(); });
                    return;
                }

                // D-pad right on a web page: open the Extensions drop-down (top right).
                if (state.DPadRightPressed && (DateTime.UtcNow - lastOverlayMoveUtc).TotalMilliseconds > 300)
                {
                    lastOverlayMoveUtc = DateTime.UtcNow;
                    lastOverlayMoveDirection = FocusNavigationDirection.Right;
                    InvokeOnUi(OpenExtensionsOverlayCore);
                    return;
                }

                // D-pad up on a web page: show / hide the controls bar.
                if (state.DPadUpPressed && (DateTime.UtcNow - lastFooterToggleUtc).TotalMilliseconds > 250)
                {
                    lastFooterToggleUtc = DateTime.UtcNow;
                    InvokeOnUi(ToggleFooterCore);
                }

                // D-pad left on a web page: open the playback devices / volume mixer box.
                if (state.DPadLeftPressed && OpenAudioControls != null &&
                    (DateTime.UtcNow - lastAudioControlsUtc).TotalMilliseconds > 400)
                {
                    lastAudioControlsUtc = DateTime.UtcNow;
                    var open = OpenAudioControls;
                    InvokeOnUi(delegate
                    {
                        pointerController.SuspendInput();
                        open();
                    });
                    return;
                }

                if (HasWebUserActivity(state))
                {
                    NotifyFooterActivity();
                }

                pointerController.ProcessInput(state);

                // X on a web page: right-click where the cursor is.
                if (state.KeyboardPressed && !state.IsFullPadState)
                {
                    pointerController.RightClick();
                    return;
                }
            }
            else
            {
                if (HasHomePointerMovement(state))
                {
                    homePointerMode = true;
                }

                if (HasHomeDirectionalInput(state))
                {
                    homePointerMode = false;
                }

                pointerController.ProcessHomeInput(state, homePointerMode);
                ProcessHomeDirectionalInput(state);
            }

            if (state.ClosePressed)
            {
                logger?.Info($"[AnikiHelper][WebBrowser][CloseCheck] View/Select received | Mode={viewMode}, Active={browserWindowActive}, Bar={footerToggledOn}.");
            }

            // B on the browser's own start page closes it back to the hub (on a web page only
            // Select closes; B is left to the page). B isn't a rate-limited action, so this
            // has to come before the cooldown check below.
            if (state.BackPressed && viewMode == AnikiWebBrowserViewMode.Home)
            {
                logger?.Info("[AnikiHelper][WebBrowser] B on the start page: closing to the hub.");
                InvokeOnUi(CloseCore);
                return;
            }

            if (!TryAcceptDiscreteAction(state))
            {
                if (state.ClosePressed)
                {
                    // Never drop a close because of the cooldown.
                    InvokeOnUi(CloseCore);
                }

                return;
            }

            if (state.ClosePressed)
            {
                InvokeOnUi(CloseCore);
                return;
            }

            if (viewMode == AnikiWebBrowserViewMode.Home)
            {
                if (state.ActivatePressed)
                {
                    // In pointer mode, A is already converted to a native mouse click by
                    // BrowserPointerController. In focus mode, keep the classic D-Pad/LS
                    // activation behaviour.
                    if (!homePointerMode)
                    {
                        InvokeOnUi(delegate { homeView?.ActivateFocused(); });
                    }

                    return;
                }

                if (state.KeyboardPressed || state.AddressPressed)
                {
                    InvokeOnUi(delegate { homeView?.FocusSearchAndOpenKeyboard(); });
                    return;
                }

                if (state.EnterPressed)
                {
                    InvokeOnUi(delegate { homeView?.SubmitSearch(); });
                }

                return;
            }

            if (state.PreviousPressed)
            {
                InvokeOnUi(GoBackOrHomeCore);
                return;
            }

            if (state.NextPressed)
            {
                InvokeOnUi(GoForwardCore);
                return;
            }

            // Y on a web page: open the keyboard (X is right-click now).
            if (state.AddressPressed)
            {
                InvokeOnUi(OpenVirtualKeyboardCore);
                return;
            }

            if (state.EnterPressed)
            {
                InvokeOnUi(SendEnterCore);
            }
        }

        private static bool HasControllerFocusRecoveryRequest(WebBrowserGamepadInputState state)
        {
            // Deliberate buttons only. Do not recover focus from analog-stick movement so
            // normal stick drift cannot unexpectedly steal focus back from another window.
            return state.LeftClick ||
                   state.ActivatePressed ||
                   state.BackPressed ||
                   state.ClosePressed ||
                   state.KeyboardPressed ||
                   state.AddressPressed ||
                   state.EnterPressed ||
                   state.PreviousPressed ||
                   state.NextPressed ||
                   state.DPadUpPressed ||
                   state.DPadDownPressed ||
                   state.DPadLeftPressed ||
                   state.DPadRightPressed;
        }

        private void QueueControllerFocusRecovery()
        {
            if (Interlocked.CompareExchange(ref controllerFocusRecoveryQueued, 1, 0) != 0)
            {
                return;
            }

            global::AnikiHelper.AnikiLog.Debug(logger, 
                "[AnikiHelper][WebBrowser][ControllerRecovery] Controller input received while browser window is inactive; focus recovery queued.");

            try
            {
                InvokeOnUi(delegate
                {
                    try
                    {
                        var host = windowHost;
                        if (host == null || !host.IsVisible || closing)
                        {
                            global::AnikiHelper.AnikiLog.Debug(logger, 
                                "[AnikiHelper][WebBrowser][ControllerRecovery] Focus recovery cancelled because the browser is no longer available.");
                            return;
                        }

                        global::AnikiHelper.AnikiLog.Debug(logger, 
                            $"[AnikiHelper][WebBrowser][ControllerRecovery] Focus recovery executing | HostActive={host.IsActive}, BrowserActiveFlag={browserWindowActive}, Mode={viewMode}.");

                        BringBrowserToForeground();

                        global::AnikiHelper.AnikiLog.Debug(logger, 
                            $"[AnikiHelper][WebBrowser][ControllerRecovery] Focus recovery completed | HostActive={host.IsActive}, BrowserActiveFlag={browserWindowActive}, Mode={viewMode}.");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref controllerFocusRecoveryQueued, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref controllerFocusRecoveryQueued, 0);
                throw;
            }
        }

        private bool TryAcceptDiscreteAction(WebBrowserGamepadInputState state)
        {
            if (!state.ActivatePressed &&
                !state.ClosePressed &&
                !state.KeyboardPressed &&
                !state.AddressPressed &&
                !state.EnterPressed &&
                !state.PreviousPressed &&
                !state.NextPressed)
            {
                return false;
            }

            var now = DateTime.UtcNow;
            if ((now - lastDiscreteActionUtc).TotalMilliseconds < DiscreteActionCooldownMs)
            {
                return false;
            }

            lastDiscreteActionUtc = now;
            return true;
        }

        private static bool HasWebUserActivity(WebBrowserGamepadInputState state)
        {
            return Math.Abs((int)state.RightX) > HomePointerThreshold ||
                   Math.Abs((int)state.RightY) > HomePointerThreshold ||
                   Math.Abs((int)state.LeftY) > HomePointerThreshold ||
                   state.LeftClick ||
                   state.ActivatePressed ||
                   state.ClosePressed ||
                   state.KeyboardPressed ||
                   state.AddressPressed ||
                   state.EnterPressed ||
                   state.PreviousPressed ||
                   state.NextPressed ||
                   state.DPadUpPressed ||
                   state.DPadDownPressed ||
                   state.DPadLeftPressed ||
                   state.DPadRightPressed;
        }

        private void NotifyFooterActivity()
        {
            var now = DateTime.UtcNow;
            if ((now - lastFooterActivityUtc).TotalMilliseconds < FooterActivityThrottleMs)
            {
                return;
            }

            lastFooterActivityUtc = now;
            InvokeOnUi(RegisterFooterActivityCore);
        }

        private static bool HasHomePointerMovement(WebBrowserGamepadInputState state)
        {
            return Math.Abs((int)state.RightX) > HomePointerThreshold ||
                   Math.Abs((int)state.RightY) > HomePointerThreshold;
        }

        private static bool HasHomeDirectionalInput(WebBrowserGamepadInputState state)
        {
            if (state.DPadUpPressed ||
                state.DPadDownPressed ||
                state.DPadLeftPressed ||
                state.DPadRightPressed)
            {
                return true;
            }

            return GetHomeStickDirection(state.LeftX, state.LeftY) != 0;
        }

        private void ProcessHomeDirectionalInput(WebBrowserGamepadInputState state)
        {
            if (state.DPadUpPressed)
            {
                InvokeOnUi(delegate { homeView?.MoveFocus(FocusNavigationDirection.Up); });
                return;
            }

            if (state.DPadDownPressed)
            {
                InvokeOnUi(delegate { homeView?.MoveFocus(FocusNavigationDirection.Down); });
                return;
            }

            if (state.DPadLeftPressed)
            {
                InvokeOnUi(delegate { homeView?.MoveFocus(FocusNavigationDirection.Left); });
                return;
            }

            if (state.DPadRightPressed)
            {
                InvokeOnUi(delegate { homeView?.MoveFocus(FocusNavigationDirection.Right); });
                return;
            }

            var direction = GetHomeStickDirection(state.LeftX, state.LeftY);
            if (direction == 0)
            {
                ResetHomeStickState();
                return;
            }

            if (direction == lastHomeStickDirection)
            {
                return;
            }

            lastHomeStickDirection = direction;
            MoveHomeFocusForDirection(direction);
        }

        private void MoveHomeFocusForDirection(int direction)
        {
            FocusNavigationDirection focusDirection;
            switch (direction)
            {
                case 1:
                    focusDirection = FocusNavigationDirection.Up;
                    break;
                case 2:
                    focusDirection = FocusNavigationDirection.Down;
                    break;
                case 3:
                    focusDirection = FocusNavigationDirection.Left;
                    break;
                case 4:
                    focusDirection = FocusNavigationDirection.Right;
                    break;
                default:
                    return;
            }

            InvokeOnUi(delegate { homeView?.MoveFocus(focusDirection); });
        }

        private static int GetHomeStickDirection(short x, short y)
        {
            var absX = Math.Abs((int)x);
            var absY = Math.Abs((int)y);

            if (absX < HomeStickThreshold && absY < HomeStickThreshold)
            {
                return 0;
            }

            if (absY >= absX)
            {
                return y < 0 ? 1 : 2;
            }

            return x < 0 ? 3 : 4;
        }

        private void ResetHomeStickState()
        {
            lastHomeStickDirection = 0;
        }

        private void OpenHomeCore()
        {
            if (disposed)
            {
                return;
            }

            var resetCurrentPage = windowHost != null &&
                                   viewMode == AnikiWebBrowserViewMode.Web;

            EnsureWindowCreatedAndShown();
            ShowHomeCore(resetCurrentPage);
            BringBrowserToForeground();
        }

        private void OpenAddressCore(string normalizedAddress, string title)
        {
            if (disposed)
            {
                return;
            }

            EnsureWindowCreatedAndShown();
            ShowWebCore(normalizedAddress, title);
            BringBrowserToForeground();
        }

        private void EnsureWindowCreatedAndShown()
        {
            if (windowHost == null)
            {
                CreateBrowserWindow();
                OpenStateChanged?.Invoke(true);
            }

            if (!windowHost.IsVisible)
            {
                windowHost.Show();
            }
        }

        private void ShowHomeCore(bool clearCurrentPage)
        {
            if (windowHost == null)
            {
                return;
            }

            viewMode = AnikiWebBrowserViewMode.Home;
            ResetGameModeCore();
            pageCursorKind = "default";
            ApplyBrowserCursor();
            // Home/favorites uses Aniki's own D-Pad/left-stick focus navigation. Disable
            // Playnite's native fullscreen controller navigation while this view owns focus,
            // otherwise one physical D-Pad press can move two favorite cards.
            AcquireExclusiveControllerProcessing();
            requestedTitle = string.Empty;
            pendingAddress = string.Empty;
            ResetHomeStickState();
            homePointerMode = false;

            if (!pointerSessionActive)
            {
                pointerController.BeginSession(windowHost);
                pointerSessionActive = true;
            }
            else
            {
                pointerController.ResumeInput(windowHost);
            }

            if (clearCurrentPage)
            {
                ResetWebViewForHomeCore();
            }

            if (browserArea != null)
            {
                browserArea.Visibility = Visibility.Collapsed;
            }

            if (homeView != null)
            {
                homeView.RefreshFavorites(GetFavoritesSnapshot());
                homeView.Visibility = Visibility.Visible;
            }

            UpdateFooterForMode();
            ShowFooterPermanentlyCore();
            UpdateWindowTitle();

            Application.Current?.Dispatcher?.BeginInvoke(
                new Action(delegate { homeView?.FocusInitial(); }),
                DispatcherPriority.Input);
        }

        private void ShowWebCore(string normalizedAddress, string title)
        {
            pendingAddress = normalizedAddress;
            requestedTitle = title ?? string.Empty;
            viewMode = AnikiWebBrowserViewMode.Web;
            // Keep exclusive Aniki controller routing while the browser is visible.
            // Releasing it when switching from Home to Web can cause controller input
            // to be lost as soon as WebView2 takes focus.
            AcquireExclusiveControllerProcessing();
            ResetHomeStickState();
            homePointerMode = false;

            if (homeView != null)
            {
                homeView.Visibility = Visibility.Collapsed;
            }

            if (browserArea != null)
            {
                browserArea.Visibility = Visibility.Visible;
            }

            if (!pointerSessionActive)
            {
                pointerController.BeginSession(windowHost);
                pointerSessionActive = true;
            }
            else
            {
                pointerController.ResumeInput(windowHost);
            }

            UpdateFooterForMode();
            RegisterFooterActivityCore();
            UpdateWindowTitle();

            if (webView?.CoreWebView2 != null)
            {
                webView.Visibility = Visibility.Visible;
                if (loadingText != null)
                {
                    loadingText.Visibility = Visibility.Collapsed;
                }

                NavigateCore(normalizedAddress);
                return;
            }

            if (!initializing)
            {
                var generation = ++sessionGeneration;
                initializing = true;
                if (loadingText != null)
                {
                    loadingText.Visibility = Visibility.Visible;
                }

                RunInitialization(generation, windowHost, webView);
            }
        }

        private async void RunInitialization(int generation, Window expectedHost, WebView2CompositionControl expectedView)
        {
            try
            {
                await InitializeWebViewAsync(generation, expectedHost, expectedView);
            }
            catch (WebView2RuntimeNotFoundException ex)
            {
                if (!IsCurrentSession(generation, expectedHost, expectedView))
                {
                    return;
                }

                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Microsoft Edge WebView2 Runtime is missing.");
                CleanupCore(expectedHost, expectedView);
                ShowErrorMessage(
                    Loc(
                        "WebBrowser_RuntimeMissing",
                        "Microsoft Edge WebView2 Runtime is required to use the browser."),
                    ex.Message);
            }
            catch (Exception ex)
            {
                if (!IsCurrentSession(generation, expectedHost, expectedView))
                {
                    return;
                }

                logger?.Warn(ex, "[AnikiHelper][WebBrowser] WebView2 initialization failed.");
                CleanupCore(expectedHost, expectedView);
                ShowErrorMessage(
                    Loc("WebBrowser_OpenError", "The web browser could not be opened."),
                    ex.Message);
            }
        }

        private async Task InitializeWebViewAsync(
            int generation,
            Window expectedHost,
            WebView2CompositionControl expectedView)
        {
            await WaitForStartupCacheCleanupAsync();
            Directory.CreateDirectory(userDataFolder);

            var localEnvironment = environment;
            if (localEnvironment == null)
            {
                localEnvironment = await CoreWebView2Environment.CreateAsync(
                    null,
                    userDataFolder,
                    CreateCustomEnvironmentOptions());

                if (!IsCurrentSession(generation, expectedHost, expectedView))
                {
                    return;
                }

                environment = localEnvironment;
            }

            await expectedView.EnsureCoreWebView2Async(localEnvironment);
            await LoadCustomExtensionsAsync(expectedView.CoreWebView2);

            if (!IsCurrentSession(generation, expectedHost, expectedView))
            {
                return;
            }

            ConfigureCoreWebView(expectedView.CoreWebView2);
            await expectedView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                ControllerCompatibilityScript);
            await expectedView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                UserActivityScript);
            await expectedView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                YouTubeTvQualityScript);

            if (!IsCurrentSession(generation, expectedHost, expectedView))
            {
                return;
            }

            initializing = false;
            if (loadingText != null)
            {
                loadingText.Visibility = Visibility.Collapsed;
            }

            expectedView.Visibility = Visibility.Visible;
            expectedView.IsHitTestVisible = true;

            if (viewMode == AnikiWebBrowserViewMode.Web && IsAllowedAddress(pendingAddress))
            {
                NavigateCore(pendingAddress);
                BringBrowserToForeground();
            }

            DebugLog(
                "[AnikiHelper][WebBrowser] WebView2 initialized. Profile=" + userDataFolder);
        }

        private void CreateBrowserWindow()
        {
            var owner = api?.Dialogs?.GetCurrentAppWindow();
            var host = new Window
            {
                Title = BuildWindowTitle(),
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.Manual,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                Background = Brushes.Black,
                Cursor = Cursors.Arrow,
                ForceCursor = true,
                Focusable = true
            };

            ConfigureWindowBounds(host, owner);

            if (owner != null && !ReferenceEquals(owner, host))
            {
                try
                {
                    host.Owner = owner;
                }
                catch
                {
                }
            }

            homeView = new AnikiWebBrowserHomeView(
                OpenSearchOrAddressFromHome,
                favorite =>
                {
                    if (favorite == null)
                    {
                        return;
                    }

                    var normalized = NormalizeAddress(favorite.Url);
                    if (normalized == null)
                    {
                        ShowInvalidAddressMessage();
                        return;
                    }

                    ShowWebCore(normalized, favorite.Name);
                },
                OpenHomeKeyboardCore,
                LoadActiveThemeImage("Images/Aniki.png"));

            browserArea = new Grid
            {
                Background = Brushes.Black,
                Visibility = Visibility.Collapsed
            };

            loadingText = new TextBlock
            {
                Text = Loc("WebBrowser_Initializing", "Initializing web browser…"),
                Foreground = Brushes.White,
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(30)
            };

            var view = CreateWebViewControl();

            // WebView2CompositionControl must be visible when its parent enters the
            // visual tree so EnsureCoreWebView2Async can initialize reliably.
            // Keep the loading message above it instead of collapsing the WebView.
            browserArea.Children.Add(view);
            Panel.SetZIndex(view, 0);
            browserArea.Children.Add(loadingText);
            Panel.SetZIndex(loadingText, 10);

            var mainArea = new Grid
            {
                Background = Brushes.Black
            };

            // Same looping video as the login screen / Welcome Hub behind the home screen
            // (web pages cover it; it only plays on the home screen with Playnite in front).
            Uri backgroundVideo = null;
            try { backgroundVideo = BackgroundVideoProvider?.Invoke(); } catch { }
            if (backgroundVideo != null && global::AnikiHelper.Services.UI.SilkBackground.IsSilk(backgroundVideo.LocalPath))
            {
                // Silk: the one shared video (same moment as the hub/login screen, never restarts).
                var silkHost = global::AnikiHelper.Services.UI.SilkPlayer.CreateHost(logger);
                mainArea.Children.Add(silkHost);
                homeView.Background = Brushes.Transparent;
            }
            else if (backgroundVideo != null)
            {
                // The hub shows the video over its adaptive background (the colour picked from
                // the last selected game's art); use the same layer here so both look the same.
                mainArea.SetResourceReference(Panel.BackgroundProperty, "SecondaryViewBackground");
                var silkColour = global::AnikiHelper.Services.UI.SilkBackground.IsSilk(backgroundVideo.LocalPath)
                    ? global::AnikiHelper.Services.UI.SilkColors.CreateEffect(logger)
                    : null;
                homeVideo = new global::AnikiHelper.Services.UI.LoopingVideoBackground(logger, silkColour != null ? 1.0 : 0.75)
                {
                    ShouldPlay = () => IsOpen && !closing && viewMode == AnikiWebBrowserViewMode.Home &&
                                       homeView != null && homeView.IsVisible &&
                                       global::AnikiHelper.Services.UI.LoopingVideoBackground.PlayniteIsForeground()
                };
                homeVideo.Source = backgroundVideo;
                if (silkColour != null)
                {
                    homeVideo.Background = Brushes.Black;
                    homeVideo.Effect = silkColour;   // same colour as the hub
                }
                mainArea.Children.Add(homeVideo);
                homeView.Background = Brushes.Transparent;
                var homeVideoRef = homeVideo;
                Action refreshVideo = () =>
                {
                    // Same file as the hub, even if the login video was found after this opened.
                    try
                    {
                        var current = BackgroundVideoProvider?.Invoke();
                        if (current != null)
                        {
                            homeVideoRef.Source = current;
                        }
                    }
                    catch
                    {
                    }

                    homeVideoRef.UpdatePlayState();
                };
                homeView.IsVisibleChanged += (s, e) => refreshVideo();
                host.Activated += (s, e) => refreshVideo();
            }

            mainArea.Children.Add(homeView);
            mainArea.Children.Add(browserArea);

            var root = new Grid
            {
                Background = Brushes.Black
            };
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            footerRow = new RowDefinition { Height = new GridLength(0) };
            root.RowDefinitions.Add(footerRow);

            Grid.SetRow(mainArea, 0);
            root.Children.Add(mainArea);

            // Custom: the controls bar floats over the bottom of the page (the page never
            // resizes) and is only shown when toggled with D-pad up on a web page.
            footerContainer = CreateFooter();
            Grid.SetRow(footerContainer, 0);
            footerContainer.VerticalAlignment = VerticalAlignment.Bottom;
            footerContainer.Height = FooterHeight + 24;
            footerContainer.Visibility = Visibility.Collapsed;
            root.Children.Add(footerContainer);

            extensionsOverlay = new AnikiExtensionsOverlay(
                logger,
                () => webView?.CoreWebView2,
                () => environment,
                GetCustomExtensionsFolder,
                ExtensionDirectoryFor,
                RemoveExtensionAsync,
                OpenExtensionPageInBrowserCore);
            Grid.SetRow(extensionsOverlay.Element, 0);
            root.Children.Add(extensionsOverlay.Element);

            // "Add to Aniki" pill shown on Chrome Web Store extension pages.
            storeBarText = new TextBlock
            {
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            storeBar = new Border
            {
                CornerRadius = new CornerRadius(22),
                Background = new SolidColorBrush(Color.FromArgb(235, 0x1A, 0x73, 0xE8)),
                Padding = new Thickness(22, 10, 22, 10),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 16, 0, 0),
                Cursor = Cursors.Hand,
                Visibility = Visibility.Collapsed,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5 },
                Child = storeBarText
            };
            storeBar.MouseLeftButtonUp += (s, e) => { var t = InstallFromStoreAsync(); };
            Grid.SetRow(storeBar, 0);
            root.Children.Add(storeBar);

            host.Content = root;

            host.Closed += WindowHost_Closed;
            host.Activated += WindowHost_Activated;
            host.Deactivated += WindowHost_Deactivated;
            host.LocationChanged += WindowHost_LocationChanged;
            host.SizeChanged += WindowHost_SizeChanged;
            host.PreviewKeyDown += WindowHost_PreviewKeyDown;

            footerAutoHideTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(FooterAutoHideDelayMs)
            };
            footerAutoHideTimer.Tick += FooterAutoHideTimer_Tick;

            windowHost = host;
            webView = view;
            closing = false;
            StartCursorManager();
            browserWindowActive = false;
            pointerSessionActive = false;
            homePointerMode = false;
            viewMode = AnikiWebBrowserViewMode.Home;
            homeView.RefreshFavorites(GetFavoritesSnapshot());
            UpdateFooterForMode();
        }

        private WebView2CompositionControl CreateWebViewControl()
        {
            return new WebView2CompositionControl
            {
                // The parent browserArea is collapsed while Home is shown. The
                // composition control itself must remain Visible so it can load and
                // initialize as soon as browserArea becomes visible.
                Visibility = Visibility.Visible,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                // Prevent the default white WebView surface from flashing between
                // navigations or before the next page has produced its first frame.
                DefaultBackgroundColor = System.Drawing.Color.Black,
                Focusable = true,
                IsHitTestVisible = false
            };
        }

        private void ResetWebViewForHomeCore()
        {
            var oldView = webView;
            if (oldView == null || browserArea == null)
            {
                return;
            }

            // Recreate only the WebView control while keeping the same persistent profile.
            // This stops page audio/scripts and clears the navigation history without
            // deleting cookies or making the user sign in again.
            sessionGeneration++;
            initializing = false;

            DisposeWebViewControl(oldView, browserArea);

            var replacement = CreateWebViewControl();
            browserArea.Children.Add(replacement);
            Panel.SetZIndex(replacement, 0);
            webView = replacement;

            if (loadingText != null)
            {
                loadingText.Visibility = Visibility.Collapsed;
            }
        }

        private Border CreateFooter()
        {
            var footerGrid = new Grid
            {
                Margin = new Thickness(22, 0, 22, 0)
            };
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = Loc("WebBrowser_WindowTitle", "Aniki Web Browser"),
                Foreground = Brushes.White,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 24, 0)
            };
            title.Visibility = Visibility.Collapsed; // Custom: room for the extra controls
            Grid.SetColumn(title, 0);
            footerGrid.Children.Add(title);

            footerLegendPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var footerLegendViewbox = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Child = footerLegendPanel
            };
            Grid.SetColumn(footerLegendViewbox, 1);
            footerGrid.Children.Add(footerLegendViewbox);

            footerStatusText = new TextBlock
            {
                Text = string.Empty,
                Foreground = Brushes.White,
                FontSize = 14,
                Opacity = 0.72,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(24, 0, 0, 0),
                MaxWidth = 360,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(footerStatusText, 2);
            footerGrid.Children.Add(footerStatusText);

            footerStatusText.Visibility = Visibility.Collapsed; // Custom: no site name
            footerLegendPanel.HorizontalAlignment = HorizontalAlignment.Right;
            footerLegendViewbox.HorizontalAlignment = HorizontalAlignment.Right;
            try
            {
                footerLegendPanel.Effect = Application.Current?.TryFindResource("SoftTextShadow") as System.Windows.Media.Effects.Effect;
            }
            catch
            {
            }

            var fade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            fade.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0));
            fade.GradientStops.Add(new GradientStop(Color.FromArgb(200, 0, 0, 0), 1));
            fade.Freeze();
            return new Border
            {
                Background = fade,
                Child = footerGrid
            };
        }

        private bool footerToggledOn;

        private void RegisterFooterActivityCore()
        {
            // Custom: no auto-show on activity; the bar is toggled with D-pad up.
            if (viewMode != AnikiWebBrowserViewMode.Web)
            {
                SetFooterVisibleCore(false);
            }
        }

        private void ShowFooterPermanentlyCore()
        {
            CloseExtensionsOverlayCore();
            UpdateStoreBarCore();
            footerAutoHideTimer?.Stop();
            footerToggledOn = false;
            SetFooterVisibleCore(false);
        }

        /// <summary>D-pad up on a web page: show / hide the controls bar.</summary>
        private void ToggleFooterCore()
        {
            if (viewMode != AnikiWebBrowserViewMode.Web || windowHost == null)
            {
                return;
            }

            footerToggledOn = !footerToggledOn;
            footerAutoHideTimer?.Stop();
            UpdateFooterForMode();
            SetFooterVisibleCore(footerToggledOn);
        }

        private void FooterAutoHideTimer_Tick(object sender, EventArgs e)
        {
            footerAutoHideTimer?.Stop();

            if (viewMode == AnikiWebBrowserViewMode.Web && browserWindowActive)
            {
                SetFooterVisibleCore(false);
            }
        }

        private void SetFooterVisibleCore(bool visible)
        {
            if (footerContainer == null || footerRow == null)
            {
                return;
            }

            visible = visible && footerToggledOn && viewMode == AnikiWebBrowserViewMode.Web;

            footerContainer.Visibility = visible
                ? Visibility.Visible
                : Visibility.Collapsed;
            footerRow.Height = new GridLength(0);

            pointerController.SetBottomInset(visible ? FooterHeight : 0);
        }

        private void UpdateFooterForMode()
        {
            if (footerLegendPanel == null)
            {
                return;
            }

            footerLegendPanel.Children.Clear();

            if (viewMode == AnikiWebBrowserViewMode.Home)
            {
                AddFooterLegendItem("ButtonPromptA", "A", "WebBrowser_LegendSelect", "Select");
                AddFooterLegendItem("ButtonPromptStart", "Start", "WebBrowser_LegendEnter", "Enter");
                AddFooterLegendItem("ButtonPromptBack", "View", "WebBrowser_LegendCloseView", "Close web view");
                AddFooterLegendItem("ButtonPromptX", "X", "WebBrowser_LegendKeyboard", "Keyboard");

                var count = GetFavoritesSnapshot().Count;
                SetFooterStatus(
                    count == 1
                        ? Loc("WebBrowser_OneFavorite", "1 favorite")
                        : string.Format(
                            Loc("WebBrowser_FavoriteCount", "{0} favorites"),
                            count));
            }
            else
            {
                AddFooterLegendItem("ButtonPromptRS", "RS", "WebBrowser_LegendScroll", "Scroll");
                AddFooterLegendItem("ButtonPromptA", "A", "WebBrowser_LegendSelect", "Select");
                AddFooterLegendItem("ButtonPromptLB", "LB", "WebBrowser_LegendPrevious", "Previous");
                AddFooterLegendItem("ButtonPromptRB", "RB", "WebBrowser_LegendNext", "Next");
                AddFooterLegendItem("ButtonPromptStart", "Start", "WebBrowser_LegendEnter", "Enter");
                AddFooterLegendItem("ButtonPromptX", "X", "WebBrowser_LegendRightClick", "Right click");
                AddFooterLegendItem("ButtonPromptY", "Y", "WebBrowser_LegendKeyboard", "Keyboard");
                AddFooterLegendItem("ButtonPromptDPadLeft", "\u25C0", "WebBrowser_LegendAudio", "Audio");
                AddFooterLegendItem("ButtonPromptDPadRight", "\u25B6", "WebBrowser_LegendExtensions", "Extensions");
                AddFooterLegendItem("ButtonPromptL3", "L3", "WebBrowser_LegendGameMode", "Game mode");
                AddFooterLegendItem("ButtonPromptBack", "View", "WebBrowser_LegendCloseView", "Close web view");
                AddFooterLegendItem("ButtonPromptDPadUp", "\u25B2", "WebBrowser_LegendHideBar", "Hide bar");
                SetFooterStatus(string.Empty); // Custom: no site name in the bar
            }
        }

        private void AddFooterLegendItem(
            string resourceKey,
            string fallbackButtonText,
            string labelResourceKey,
            string fallbackLabel)
        {
            if (footerLegendPanel == null)
            {
                return;
            }

            var themed = CreateThemedPrompt(resourceKey, Loc(labelResourceKey, fallbackLabel));
            if (themed != null)
            {
                footerLegendPanel.Children.Add(themed);
                return;
            }

            var item = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 18, 0)
            };

            item.Children.Add(CreateControllerPrompt(resourceKey, fallbackButtonText));
            item.Children.Add(new TextBlock
            {
                Text = Loc(labelResourceKey, fallbackLabel),
                Foreground = Brushes.White,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Opacity = 0.92,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                TextWrapping = TextWrapping.NoWrap
            });

            footerLegendPanel.Children.Add(item);
        }

        private static Type themeButtonExType;
        private static bool themeButtonExSearched;

        /// <summary>
        /// Builds a prompt with the theme's own bottom-bar button (ButtonEx + ButtonBottomMenu),
        /// like the hub's "A Select / Dpad Navigate" hints. Null if the theme lacks it.
        /// </summary>
        private FrameworkElement CreateThemedPrompt(string resourceKey, string label)
        {
            try
            {
                if (!themeButtonExSearched)
                {
                    themeButtonExSearched = true;
                    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type found = null;
                        try
                        {
                            found = assembly.GetTypes().FirstOrDefault(t => t.Name == "ButtonEx" && typeof(ContentControl).IsAssignableFrom(t) && !t.IsAbstract);
                        }
                        catch
                        {
                        }

                        if (found != null)
                        {
                            themeButtonExType = found;
                            break;
                        }
                    }

                    logger?.Info("[AnikiHelper][WebBrowser][Prompt] Theme button type: " + (themeButtonExType?.FullName ?? "not found"));
                }

                var style = (windowHost?.TryFindResource("ButtonBottomMenu") ?? Application.Current?.TryFindResource("ButtonBottomMenu")) as Style;
                if (themeButtonExType == null || style == null || (style.TargetType != null && !style.TargetType.IsAssignableFrom(themeButtonExType)))
                {
                    return null;
                }

                var tag = ThemeTagFor(resourceKey);
                var button = (ContentControl)Activator.CreateInstance(themeButtonExType);
                button.Style = style;
                button.Tag = tag;
                button.Content = label;
                button.Focusable = false;
                button.IsTabStop = false;
                button.IsHitTestVisible = false;
                button.VerticalAlignment = VerticalAlignment.Center;
                var dpadSide = resourceKey == "ButtonPromptDPadLeft" ? Dock.Left
                    : resourceKey == "ButtonPromptDPadRight" ? Dock.Right
                    : resourceKey == "ButtonPromptDPadUp" ? Dock.Top
                    : resourceKey == "ButtonPromptDPadDown" ? (Dock?)Dock.Bottom : null;
                button.Loaded += (s, e) =>
                {
                    LogPromptRender(button, tag);
                    if (dpadSide.HasValue)
                    {
                        MarkDpadSide(button, dpadSide.Value);
                    }
                };
                return button;
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Themed prompt failed: " + resourceKey);
                return null;
            }
        }

        /// <summary>
        /// Puts a small black dot on the side of the theme's D-pad icon that is meant to be
        /// pressed (the theme only has one generic D-pad icon).
        /// </summary>
        private void MarkDpadSide(Control button, Dock side)
        {
            try
            {
                FrameworkElement icon = null;
                var stack = new Stack<DependencyObject>();
                stack.Push(button);
                while (stack.Count > 0 && icon == null)
                {
                    var node = stack.Pop();
                    var element = node as FrameworkElement;
                    if (element != null && element != button && element.IsVisible &&
                        (element is Image || element is System.Windows.Shapes.Path || element is Viewbox) &&
                        element.ActualWidth >= 8 && element.ActualHeight >= 8)
                    {
                        icon = element;
                        break;
                    }

                    for (var i = VisualTreeHelper.GetChildrenCount(node) - 1; i >= 0; i--)
                    {
                        stack.Push(VisualTreeHelper.GetChild(node, i));
                    }
                }

                if (icon == null)
                {
                    logger?.Info("[AnikiHelper][WebBrowser][Prompt] No D-pad icon element found to mark.");
                    return;
                }

                var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(icon);
                layer?.Add(new DpadDotAdorner(icon, side));
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser][Prompt] Could not mark the D-pad side.");
            }
        }

        private sealed class DpadDotAdorner : System.Windows.Documents.Adorner
        {
            private static readonly Brush Fill = Brushes.Black;
            private readonly Dock side;

            public DpadDotAdorner(UIElement icon, Dock side) : base(icon)
            {
                this.side = side;
                IsHitTestVisible = false;
            }

            protected override void OnRender(DrawingContext dc)
            {
                var size = AdornedElement.RenderSize;
                var w = size.Width;
                var h = size.Height;
                // Centre of each arm of a plus-shaped D-pad, about a fifth in from the edge.
                var point = side == Dock.Left ? new Point(w * 0.2, h / 2)
                    : side == Dock.Right ? new Point(w * 0.8, h / 2)
                    : side == Dock.Top ? new Point(w / 2, h * 0.2)
                    : new Point(w / 2, h * 0.8);
                var radius = Math.Max(1.5, Math.Min(w, h) * 0.09);
                dc.DrawEllipse(Fill, null, point, radius, radius);
            }
        }

        private static string ThemeTagFor(string resourceKey)
        {
            switch (resourceKey)
            {
                case "ButtonPromptBack": return "Back";
                case "ButtonPromptDPadLeft":
                case "ButtonPromptDPadRight":
                case "ButtonPromptDPadUp": return "Dpad";
                case "ButtonPromptL3": return "LS";
                default:
                    return resourceKey.StartsWith("ButtonPrompt", StringComparison.Ordinal)
                        ? resourceKey.Substring("ButtonPrompt".Length)
                        : resourceKey;
            }
        }

        private void LogPromptRender(Control button, string tag)
        {
            try
            {
                var images = 0;
                var withSource = 0;
                var stack = new Stack<DependencyObject>();
                stack.Push(button);
                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    var image = node as Image;
                    if (image != null && image.IsVisible)
                    {
                        images++;
                        if (image.Source != null)
                        {
                            withSource++;
                        }
                    }

                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    {
                        stack.Push(VisualTreeHelper.GetChild(node, i));
                    }
                }

                logger?.Info("[AnikiHelper][WebBrowser][Prompt] Tag=" + tag + " images=" + images + " withSource=" + withSource);
            }
            catch
            {
            }
        }

        private FrameworkElement CreateControllerPrompt(string resourceKey, string fallbackButtonText)
        {
            try
            {
                DataTemplate template = null;

                var resourceWindow = windowHost ?? api?.Dialogs?.GetCurrentAppWindow();
                if (resourceWindow != null)
                {
                    template = resourceWindow.TryFindResource(resourceKey) as DataTemplate;
                }

                if (template == null && Application.Current != null)
                {
                    template = Application.Current.TryFindResource(resourceKey) as DataTemplate;
                }

                if (template != null)
                {
                    return new ContentControl
                    {
                        Content = true,
                        ContentTemplate = template,
                        Width = 28,
                        Height = 28,
                        Focusable = false,
                        IsHitTestVisible = false,
                        HorizontalContentAlignment = HorizontalAlignment.Center,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }
            }
            catch (Exception ex)
            {
                DebugLog("[AnikiHelper][WebBrowser] Controller prompt resource failed: " + resourceKey + " - " + ex.Message);
            }

            return new Border
            {
                MinWidth = 30,
                Height = 30,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(100, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = fallbackButtonText,
                    Foreground = Brushes.White,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private void ConfigureCoreWebView(CoreWebView2 core)
        {
            if (core == null)
            {
                throw new InvalidOperationException("WebView2 Core was not created.");
            }

            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; } catch { }
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = true;
            core.Settings.IsGeneralAutofillEnabled = true;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;

            core.NavigationStarting += Core_NavigationStarting;
            // The stray-window cleanup (force-closing other windows of the browser engine) is off:
            // in composition mode the page's own window and blank pop-ups belong to the same
            // engine, and closing them dropped the browser back to the hub or crashed Playnite.
            // Extension welcome pages are already prevented by not reinstalling extensions.
            // StartStrayWindowGuard(core);
            core.NavigationCompleted += Core_NavigationCompleted;
            core.SourceChanged += Core_SourceChanged;
            core.DocumentTitleChanged += Core_DocumentTitleChanged;
            core.NewWindowRequested += Core_NewWindowRequested;
            core.PermissionRequested += Core_PermissionRequested;
            core.DownloadStarting += Core_DownloadStarting;
            core.ProcessFailed += Core_ProcessFailed;
            core.WindowCloseRequested += Core_WindowCloseRequested;
            core.WebMessageReceived += Core_WebMessageReceived;
            core.FrameCreated += Core_FrameCreated;
        }

        private void UnconfigureCoreWebView(CoreWebView2 core)
        {
            if (core == null)
            {
                return;
            }

            try { core.NavigationStarting -= Core_NavigationStarting; } catch { }
            try { core.NavigationCompleted -= Core_NavigationCompleted; } catch { }
            try { core.SourceChanged -= Core_SourceChanged; } catch { }
            try { core.DocumentTitleChanged -= Core_DocumentTitleChanged; } catch { }
            try { core.NewWindowRequested -= Core_NewWindowRequested; } catch { }
            try { core.PermissionRequested -= Core_PermissionRequested; } catch { }
            try { core.DownloadStarting -= Core_DownloadStarting; } catch { }
            try { core.ProcessFailed -= Core_ProcessFailed; } catch { }
            try { core.WindowCloseRequested -= Core_WindowCloseRequested; } catch { }
            try { core.WebMessageReceived -= Core_WebMessageReceived; } catch { }
        }

        private void DisposeWebViewControl(WebView2CompositionControl view, Panel parent)
        {
            if (view == null)
            {
                return;
            }

            var core = view.CoreWebView2;
            UnconfigureCoreWebView(core);

            // Make the page quiet and ask WebView2 to shed memory before releasing it.
            // Dispose() then releases the CoreWebView2 controller and its COM resources.
            try { core.IsMuted = true; } catch { }
            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; } catch { }
            try { core.Stop(); } catch { }
            try { view.Visibility = Visibility.Collapsed; } catch { }
            try { parent?.Children.Remove(view); } catch { }
            try { view.Dispose(); } catch { }
        }

        private void OpenSearchOrAddressFromHome(string input)
        {
            var address = NormalizeSearchOrAddress(input);
            if (address == null)
            {
                ShowInvalidAddressMessage();
                return;
            }

            ShowWebCore(address, null);
        }

        private void NavigateCore(string address)
        {
            if (!IsAllowedAddress(address))
            {
                ShowInvalidAddressMessage();
                return;
            }

            var core = webView?.CoreWebView2;
            if (core == null)
            {
                pendingAddress = address;
                return;
            }

            try
            {
                pendingAddress = address;
                // Pick the TV or normal identity before navigating, so YouTube's TV app loads on
                // the first try (switching mid-navigation was unreliable on a cold browser).
                SetUserAgentFor(core, address);
                core.Navigate(address);
                SetFooterStatus(Loc("WebBrowser_Loading", "Loading…"));
                DebugLog("[AnikiHelper][WebBrowser] Navigate: " + address);
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Navigation failed.");
                ShowErrorMessage(
                    Loc("WebBrowser_NavigationError", "The web address could not be opened."),
                    ex.Message);
            }
        }

        private void SendEnterCore()
        {
            if (!IsOpen || viewMode != AnikiWebBrowserViewMode.Web)
            {
                return;
            }

            try
            {
                var host = windowHost;
                if (host != null)
                {
                    var handle = new WindowInteropHelper(host).Handle;
                    if (handle != IntPtr.Zero)
                    {
                        SetForegroundWindow(handle);
                    }
                }

                webView?.Focus();
                if (webView != null)
                {
                    Keyboard.Focus(webView);
                }

                // Send a real Windows Enter key so WebView2 treats it exactly like a
                // physical keyboard press. This works for search boxes, forms, dialogs
                // and focused buttons, unlike a synthetic JavaScript KeyboardEvent.
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null &&
                    !dispatcher.HasShutdownStarted &&
                    !dispatcher.HasShutdownFinished)
                {
                    dispatcher.BeginInvoke(new Action(delegate
                    {
                        keybd_event(VirtualKeyReturn, 0, 0, UIntPtr.Zero);
                        keybd_event(VirtualKeyReturn, 0, KeyEventKeyUp, UIntPtr.Zero);
                    }), DispatcherPriority.Input);
                }
                else
                {
                    keybd_event(VirtualKeyReturn, 0, 0, UIntPtr.Zero);
                    keybd_event(VirtualKeyReturn, 0, KeyEventKeyUp, UIntPtr.Zero);
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Enter key injection failed.");
            }
        }

        private void RefreshCore()
        {
            try
            {
                webView?.CoreWebView2?.Reload();
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Refresh failed.");
            }
        }

        private void GoBackOrHomeCore()
        {
            try
            {
                var core = webView?.CoreWebView2;
                if (core != null && core.CanGoBack)
                {
                    core.GoBack();
                    return;
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Back navigation failed.");
            }

            ShowHomeCore(true);
        }

        private void GoForwardCore()
        {
            try
            {
                var core = webView?.CoreWebView2;
                if (core != null && core.CanGoForward)
                {
                    core.GoForward();
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Forward navigation failed.");
            }
        }

        private void OpenVirtualKeyboardCore()
        {
            if (!IsOpen || viewMode != AnikiWebBrowserViewMode.Web)
            {
                return;
            }

            global::AnikiHelper.AnikiLog.Debug(logger,
                $"[AnikiHelper][WebBrowser][Keyboard] Web keyboard requested | HostActive={windowHost?.IsActive == true}, BrowserActiveFlag={browserWindowActive}.");

            // Playnite's keyboard (the one with the suggestion row), then the text goes into
            // whatever field is focused on the page.
            var text = PromptWithPlayniteKeyboard(Loc("WebBrowser_TypePrompt", "Type on this page"), string.Empty);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var ignored = InsertTextIntoPageAsync(text);
        }

        /// <summary>
        /// Opens Playnite's fullscreen keyboard over the browser and returns the text, or null
        /// when cancelled. The browser window steps aside while it's open (like the address bar).
        /// </summary>
        private volatile bool keyboardPromptOpen;

        private string PromptWithPlayniteKeyboard(string caption, string initialText)
        {
            var host = windowHost;
            var wasVisible = host != null && host.IsVisible;
            pointerController.SuspendInput();
            keyboardPromptOpen = true;
            DispatcherTimer raise = null;
            try
            {
                // The browser stays on screen; the keyboard is lifted above it as soon as it
                // appears. (SelectString runs a nested message loop, so this timer still ticks.)
                raise = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
                var ticks = 0;
                Window keyboardWindow = null;
                raise.Tick += (s, e) =>
                {
                    if (keyboardWindow == null)
                    {
                        if (++ticks > 100)
                        {
                            raise.Stop();
                            return;
                        }

                        foreach (Window w in Application.Current.Windows)
                        {
                            if (w != host && w != Application.Current.MainWindow && w.IsVisible &&
                                w.GetType().FullName == "Playnite.FullscreenApp.Windows.TextInputWindow")
                            {
                                keyboardWindow = w;
                                try { w.Topmost = true; } catch { }
                                raise.Interval = TimeSpan.FromMilliseconds(150);
                                break;
                            }
                        }

                        if (keyboardWindow == null)
                        {
                            return;
                        }
                    }

                    if (!keyboardWindow.IsVisible)
                    {
                        raise.Stop();
                        return;
                    }

                    // Playnite sends stick/D-pad moves to the active window only, so the keyboard
                    // has to stay the active one while it's up (the page engine likes to take it).
                    if (!keyboardWindow.IsActive)
                    {
                        try
                        {
                            keyboardWindow.Activate();
                            var handle = new WindowInteropHelper(keyboardWindow).Handle;
                            if (handle != IntPtr.Zero)
                            {
                                SetForegroundWindow(handle);
                            }
                        }
                        catch
                        {
                        }
                    }
                };
                raise.Start();

                var result = api.Dialogs.SelectString(caption, caption, initialText ?? string.Empty);
                return result != null && result.Result ? result.SelectedString : null;
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Keyboard failed; using the Aniki keyboard.");
                try { openVirtualKeyboard?.Invoke(); } catch { }
                return null;
            }
            finally
            {
                try { raise?.Stop(); } catch { }
                keyboardPromptOpen = false;
                try
                {
                    if (wasVisible && windowHost != null)
                    {
                        if (!windowHost.IsVisible)
                        {
                            windowHost.Show();
                        }

                        BringBrowserToForeground();
                    }
                }
                catch
                {
                }
            }
        }

        private const string InsertTextScript = @"(function(t){
  var d = document, el = d.activeElement;
  try { while (el && el.tagName === 'IFRAME' && el.contentDocument) { d = el.contentDocument; el = d.activeElement; } } catch (e) {}
  if (!el || el === d.body) return 'none';
  try { el.focus(); } catch (e) {}
  try { if (d.execCommand && d.execCommand('insertText', false, t)) return 'exec'; } catch (e) {}
  if ('value' in el) {
    var v = el.value || '', a = el.selectionStart, b = el.selectionEnd;
    if (a == null) { a = v.length; b = v.length; }
    el.value = v.slice(0, a) + t + v.slice(b);
    try { el.selectionStart = el.selectionEnd = a + t.length; } catch (e) {}
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
    return 'value';
  }
  return 'fail';
})(";

        private async Task InsertTextIntoPageAsync(string text)
        {
            try
            {
                var core = webView?.CoreWebView2;
                if (core == null)
                {
                    return;
                }

                webView.Focus();
                await Task.Delay(60);
                var result = await core.ExecuteScriptAsync(InsertTextScript + Newtonsoft.Json.JsonConvert.SerializeObject(text) + ")");
                global::AnikiHelper.AnikiLog.Debug(logger, "[AnikiHelper][WebBrowser][Keyboard] Inserted text: " + result);
                if (result == null || result.Contains("none") || result.Contains("fail"))
                {
                    // Nothing to type into: say so on the page instead of losing the text silently.
                    var toast =
                        "(() => { try {" +
                        "const d = document.createElement('div');" +
                        "d.textContent = 'Select a text box on the page first, then press Y to type';" +
                        "d.style.cssText = 'position:fixed;top:28px;left:50%;transform:translateX(-50%);z-index:2147483647;" +
                        "background:rgba(22,20,30,.9);color:#fff;font:600 20px Segoe UI,sans-serif;padding:12px 24px;" +
                        "border-radius:12px;border:2px solid #7d5cc4;pointer-events:none;transition:opacity .4s';" +
                        "(document.fullscreenElement || document.documentElement).appendChild(d);" +
                        "setTimeout(() => { d.style.opacity = '0'; setTimeout(() => d.remove(), 500); }, 2600);" +
                        "} catch (e) { } })();";
                    try { await core.ExecuteScriptAsync(toast); } catch { }
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Could not type into the page.");
            }
        }

        private void OpenHomeKeyboardCore()
        {
            if (!IsOpen || viewMode != AnikiWebBrowserViewMode.Home)
            {
                return;
            }

            global::AnikiHelper.AnikiLog.Debug(logger,
                $"[AnikiHelper][WebBrowser][Keyboard] Home keyboard requested | HostActive={windowHost?.IsActive == true}, BrowserActiveFlag={browserWindowActive}.");

            var text = PromptWithPlayniteKeyboard(
                Loc("WebBrowser_SearchPrompt", "Search or enter a web address"),
                homeView?.SearchText ?? string.Empty);
            if (text == null)
            {
                return;
            }

            if (homeView != null)
            {
                homeView.SearchText = text;
            }

            if (text.Trim().Length > 0)
            {
                OpenSearchOrAddressFromHome(text.Trim());
            }
        }

        private void OpenAddressPromptCore()
        {
            var host = windowHost;
            if (host == null || webView == null || viewMode != AnikiWebBrowserViewMode.Web)
            {
                return;
            }

            try
            {
                var text = PromptWithPlayniteKeyboard(
                    Loc("WebBrowser_AddressPrompt", "Enter a web address"),
                    SafeGetCurrentAddress());
                if (text == null)
                {
                    return;
                }

                var normalized = NormalizeSearchOrAddress(text);
                if (normalized == null)
                {
                    ShowInvalidAddressMessage();
                }
                else
                {
                    NavigateCore(normalized);
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Address prompt failed.");
            }
        }

        private void CloseCore()
        {
            if (closing)
            {
                return;
            }

            closing = true;
            pointerController.SuspendInput();

            var host = windowHost;
            var view = webView;

            // Hand focus to Playnite before the browser window goes away, while we still own the
            // foreground; otherwise Windows picks the next window and, with a page loaded, that
            // was often another app or a leftover browser-engine window.
            ActivatePlayniteMainWindow("before close");

            try
            {
                host?.Close();
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Window close failed.");
                CleanupCore(host, view);
                return;
            }

            var dispatcher = Application.Current?.Dispatcher;
            dispatcher?.BeginInvoke(new Action(delegate
            {
                if (ReferenceEquals(windowHost, host))
                {
                    CleanupCore(host, view);
                }
            }), DispatcherPriority.Background);
        }

        private void WindowHost_Closed(object sender, EventArgs e)
        {
            CleanupCore(sender as Window, webView);
        }

        private IntPtr browserHostHandle;

        private void WindowHost_Activated(object sender, EventArgs e)
        {
            try { browserHostHandle = new System.Windows.Interop.WindowInteropHelper(windowHost).Handle; } catch { }
            browserWindowActive = true;
            AcquireExclusiveControllerProcessing();
            Interlocked.Exchange(ref controllerFocusRecoveryQueued, 0);
            global::AnikiHelper.AnikiLog.Debug(logger, 
                $"[AnikiHelper][WebBrowser][Focus] Activated | Visible={IsOpen}, HostActive={windowHost?.IsActive == true}, Mode={viewMode}, WebViewFocusWithin={webView?.IsKeyboardFocusWithin == true}.");

            if (pointerSessionActive)
            {
                pointerController.ResumeInput(windowHost);
            }

            if (viewMode == AnikiWebBrowserViewMode.Web)
            {
                RegisterFooterActivityCore();
                try { webView?.Focus(); } catch { }
            }
            else if (!homePointerMode)
            {
                Application.Current?.Dispatcher?.BeginInvoke(
                    new Action(delegate { homeView?.FocusInitial(); }),
                    DispatcherPriority.Input);
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        /// <summary>
        /// True when the foreground window is the browser itself or the page engine's own window
        /// (WebView2 runs pages in msedgewebview2 processes, which take keyboard focus on click).
        /// </summary>
        private bool IsBrowserOrPageForeground()
        {
            try
            {
                // Called from the controller thread too: only use the cached handle here.
                var host = browserHostHandle;
                if (host == IntPtr.Zero || !IsOpen)
                {
                    return false;
                }

                var foreground = GetForegroundWindow();
                if (foreground == IntPtr.Zero)
                {
                    return false;
                }

                if (foreground == host || GetAncestor(foreground, 2 /* GA_ROOT */) == host || GetAncestor(foreground, 3 /* GA_ROOTOWNER */) == host)
                {
                    return true;
                }

                uint pid;
                GetWindowThreadProcessId(foreground, out pid);
                using (var process = System.Diagnostics.Process.GetProcessById((int)pid))
                {
                    return string.Equals(process.ProcessName, "msedgewebview2", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        private void WindowHost_Deactivated(object sender, EventArgs e)
        {
            if (IsBrowserOrPageForeground())
            {
                // Focus just moved into the web page itself; the browser is still in front.
                return;
            }

            browserWindowActive = false;
            // Let a native dialog or virtual keyboard that takes focus use Playnite's normal
            // controller routing. Home will reacquire exclusivity when the browser activates.
            ReleaseExclusiveControllerProcessing();
            pointerController.SuspendInput();
            var foreground = string.Empty;
            try
            {
                var other = Application.Current?.Windows.Cast<Window>().FirstOrDefault(w => w != windowHost && w.IsActive);
                foreground = other != null ? other.GetType().FullName + " '" + other.Title + "'" : "(another app)";
            }
            catch
            {
            }

            logger?.Info("[AnikiHelper][WebBrowser][Focus] Browser lost focus to " + foreground + " (mode " + viewMode + ").");
            global::AnikiHelper.AnikiLog.Debug(logger, 
                $"[AnikiHelper][WebBrowser][Focus] Deactivated | Visible={IsOpen}, HostActive={windowHost?.IsActive == true}, Mode={viewMode}, WebViewFocusWithin={webView?.IsKeyboardFocusWithin == true}. Controller ownership retained while the browser remains visible.");
        }

        private void WindowHost_LocationChanged(object sender, EventArgs e)
        {
            if (pointerSessionActive)
            {
                pointerController.UpdateBounds(windowHost);
            }
        }

        private void WindowHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (pointerSessionActive)
            {
                pointerController.UpdateBounds(windowHost);
            }
        }

        private void WindowHost_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (extensionsOverlay != null && extensionsOverlay.IsOpen)
            {
                switch (e.Key)
                {
                    case Key.Up: OverlayMoveCore(FocusNavigationDirection.Up); e.Handled = true; return;
                    case Key.Down: OverlayMoveCore(FocusNavigationDirection.Down); e.Handled = true; return;
                    case Key.Left: OverlayMoveCore(FocusNavigationDirection.Left); e.Handled = true; return;
                    case Key.Right: OverlayMoveCore(FocusNavigationDirection.Right); e.Handled = true; return;
                    case Key.Enter:
                    case Key.Space:
                        if (!extensionsOverlay.IsPopupOpen)
                        {
                            OverlayActivateCore();
                            e.Handled = true;
                            return;
                        }

                        break;
                    case Key.Escape:
                    case Key.Back:
                    case Key.BrowserBack:
                        OverlayBackCore();
                        e.Handled = true;
                        return;
                }
            }

            if (e.Key == Key.Escape)
            {
                if (viewMode == AnikiWebBrowserViewMode.Web)
                {
                    GoBackOrHomeCore();
                }
                else
                {
                    CloseCore();
                }

                e.Handled = true;
            }
            else if (e.Key == Key.F5 && viewMode == AnikiWebBrowserViewMode.Web)
            {
                RefreshCore();
                e.Handled = true;
            }
        }

        private void Core_WebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (viewMode != AnikiWebBrowserViewMode.Web)
            {
                return;
            }

            try
            {
                var message = e.TryGetWebMessageAsString();
                if (string.Equals(
                    message,
                    "aniki-web-activity",
                    StringComparison.Ordinal))
                {
                    RegisterFooterActivityCore();
                }
                else if (message != null && message.StartsWith("aniki-frame:", StringComparison.Ordinal))
                {
                    pointerOverFrame = message.EndsWith("1", StringComparison.Ordinal);
                }
                else if (message != null && message.StartsWith("aniki-cursor:", StringComparison.Ordinal))
                {
                    pageCursorKind = message.Substring("aniki-cursor:".Length);
                    ApplyBrowserCursor();
                }
            }
            catch
            {
            }
        }

        // YouTube's TV app (youtube.com/tv, used for casting from the phone) only loads for TV
        // browsers, so while it's open the browser identifies itself as a smart TV.
        // Modern Samsung TV (Cobalt) identity: reported to unlock every resolution in YouTube's TV app.
        private const string TvUserAgent = "Mozilla/5.0 (SMART-TV; LINUX; Tizen 7.0) Cobalt/24.lts.10.1032622-gold, PONTUSM_TV_PONTUSM_2024/1120.6 (Samsung, QA65LS03DAWXXY, Wired)";

        // YouTube's TV app also caps quality by the page height it sees. Zooming the page out makes
        // it see a 4K-sized screen (its layout scales, so it looks the same), unlocking 1440p/2160p.
        private const double TvZoom = 0.5;

        // YouTube's TV app asks the browser whether it can play each resolution using TV-style
        // checks (codec strings with width/height/framerate added). A desktop engine answers "no"
        // to those extras, so the app settles on 720p. On youtube.com/tv only: strip the extras
        // before asking, and report a 4K screen.
        private const string YouTubeTvQualityScript = @"(function () {
  try {
    if (!/youtube\.com$/i.test(location.hostname) || !/^\/tv/i.test(location.pathname)) { return; }
    var clean = function (type) {
      return String(type || '').split(';').filter(function (p) {
        return !/^\s*(width|height|framerate|bitrate|eotf|channels|cryptoblockformat|decode-to-texture)\s*=/i.test(p);
      }).join(';');
    };
    if (window.MediaSource && MediaSource.isTypeSupported) {
      var orig = MediaSource.isTypeSupported.bind(MediaSource);
      MediaSource.isTypeSupported = function (type) {
        var t = String(type || '');
        var h = /height\s*=\s*(\d+)/i.exec(t);
        if (h && parseInt(h[1], 10) > 2160) { return false; }
        return orig(clean(t));
      };
    }
    var proto = HTMLMediaElement.prototype, origCan = proto.canPlayType;
    proto.canPlayType = function (type) { return origCan.call(this, clean(type)); };
    var def = function (o, k, v) { try { Object.defineProperty(o, k, { get: function () { return v; }, configurable: true }); } catch (e) {} };
    def(screen, 'width', 3840); def(screen, 'height', 2160);
    def(screen, 'availWidth', 3840); def(screen, 'availHeight', 2160);
  } catch (e) {}
})();";

        private const string YouTubeTvDiagnosticsScript = @"(function () {
  var r = {};
  try {
    r.ua = navigator.userAgent;
    r.inner = innerWidth + 'x' + innerHeight;
    r.outer = outerWidth + 'x' + outerHeight;
    r.screen = screen.width + 'x' + screen.height;
    r.dpr = devicePixelRatio;
    r.patched = String(MediaSource.isTypeSupported).indexOf('orig') >= 0;
    var t = {
      vp9: 'video/webm; codecs=""vp9""',
      vp9_4k60: 'video/webm; codecs=""vp9""; width=3840; height=2160; framerate=60',
      vp9p2: 'video/webm; codecs=""vp09.02.51.10.01.09.16.09.00""',
      av1: 'video/mp4; codecs=""av01.0.12M.08""',
      h264_1080: 'video/mp4; codecs=""avc1.640028""; width=1920; height=1080; framerate=60'
    };
    r.mse = {};
    for (var k in t) { try { r.mse[k] = MediaSource.isTypeSupported(t[k]); } catch (e) { r.mse[k] = 'err'; } }
    try { r.client = (window.ytcfg && ytcfg.get) ? (ytcfg.get('INNERTUBE_CLIENT_NAME') + ' ' + ytcfg.get('INNERTUBE_CLIENT_VERSION')) : 'no ytcfg'; } catch (e) { r.client = 'err'; }
  } catch (e) { r.error = String(e); }
  return JSON.stringify(r);
})()";

        private async void LogYouTubeTvDiagnostics(CoreWebView2 core)
        {
            if (core == null)
            {
                return;
            }

            try
            {
                await Task.Delay(4000);
                var result = await core.ExecuteScriptAsync(YouTubeTvDiagnosticsScript);
                var zoom = webView != null ? webView.ZoomFactor : -1;
                logger?.Info("[AnikiHelper][YouTubeCast][Diag] zoom=" + zoom + " " + result);
            }
            catch (Exception ex)
            {
                logger?.Info("[AnikiHelper][YouTubeCast][Diag] failed: " + ex.Message);
            }
        }

        private void ApplyTvZoom(bool tv)
        {
            try
            {
                var view = webView;
                if (view != null)
                {
                    var want = tv ? TvZoom : 1.0;
                    if (Math.Abs(view.ZoomFactor - want) > 0.001)
                    {
                        view.ZoomFactor = want;
                    }
                }
            }
            catch (Exception ex)
            {
                DebugLog("[AnikiHelper][WebBrowser] Zoom change failed: " + ex.Message);
            }
        }
        private string defaultUserAgent;
        private bool youTubeTvSession;

        /// <summary>True while the browser is open on YouTube's TV app.</summary>
        public bool IsShowingYouTubeTv
        {
            get
            {
                var host = windowHost;
                if (host == null || !youTubeTvSession)
                {
                    return false;
                }

                try
                {
                    // Asked from the cast receiver's network thread.
                    return host.CheckAccess() ? host.IsVisible : (bool)host.Dispatcher.Invoke(new Func<bool>(() => host.IsVisible));
                }
                catch
                {
                    return false;
                }
            }
        }

        private static bool IsYouTubeTvAddress(string address)
        {
            Uri uri;
            return Uri.TryCreate(address ?? string.Empty, UriKind.Absolute, out uri) &&
                   uri.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) &&
                   (uri.AbsolutePath.Equals("/tv", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.StartsWith("/tv/", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsGoogleOrYouTube(string address)
        {
            Uri uri;
            if (!Uri.TryCreate(address ?? string.Empty, UriKind.Absolute, out uri))
            {
                return false;
            }

            var host = uri.Host.ToLowerInvariant();
            return host.EndsWith("youtube.com") || host.EndsWith("google.com") || host.EndsWith("googlevideo.com") || host.EndsWith("ytimg.com");
        }

        private bool youTubeTvLoaded;

        private void SetUserAgentFor(CoreWebView2 core, string address)
        {
            try
            {
                if (defaultUserAgent == null)
                {
                    defaultUserAgent = core.Settings.UserAgent;
                }

                var tv = IsYouTubeTvAddress(address);
                youTubeTvSession = tv;
                youTubeTvLoaded = false;
                core.Settings.UserAgent = tv ? TvUserAgent : defaultUserAgent;
                ApplyTvZoom(tv);
            }
            catch (Exception ex)
            {
                DebugLog("[AnikiHelper][WebBrowser] User agent switch failed: " + ex.Message);
            }
        }

        /// <summary>
        /// While YouTube's TV app is open: its "exit" (Back on its home screen) reloads the cast
        /// launch page or leaves YouTube, which used to bounce straight back into YouTube. Close
        /// the browser instead.
        /// </summary>
        private bool HandleYouTubeTvExit(CoreWebView2NavigationStartingEventArgs e)
        {
            if (!youTubeTvSession || !youTubeTvLoaded)
            {
                return false;
            }

            var uri = e.Uri ?? string.Empty;
            var relaunch = IsYouTubeTvAddress(uri) &&
                           (uri.IndexOf("pairingCode=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            uri.IndexOf("dialLaunch=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            uri.IndexOf("additionalDataUrl=", StringComparison.OrdinalIgnoreCase) >= 0);
            var leaving = !IsGoogleOrYouTube(uri);
            if (!relaunch && !leaving)
            {
                return false;
            }

            e.Cancel = true;
            DebugLog("[AnikiHelper][WebBrowser] YouTube TV exit -> closing browser (" + (relaunch ? "relaunch" : "left YouTube") + ").");
            youTubeTvSession = false;
            youTubeTvLoaded = false;
            windowHost?.Dispatcher.BeginInvoke(new Action(CloseCore));
            return true;
        }

        /// <returns>True when the navigation was restarted with the other user agent.</returns>
        private bool ApplyTvUserAgent(CoreWebView2 core, CoreWebView2NavigationStartingEventArgs e)
        {
            if (core == null)
            {
                return false;
            }

            if (defaultUserAgent == null)
            {
                defaultUserAgent = core.Settings.UserAgent;
            }

            var wantTv = IsYouTubeTvAddress(e.Uri) || (youTubeTvSession && IsGoogleOrYouTube(e.Uri));
            youTubeTvSession = wantTv;
            var isTv = core.Settings.UserAgent == TvUserAgent;
            if (wantTv == isTv)
            {
                return false;
            }

            // The new user agent applies from the next navigation, so restart this one.
            core.Settings.UserAgent = wantTv ? TvUserAgent : defaultUserAgent;
            ApplyTvZoom(wantTv);
            e.Cancel = true;
            var target = e.Uri;
            windowHost?.Dispatcher.BeginInvoke(new Action(() => { try { core.Navigate(target); } catch { } }));
            return true;
        }

        private void Core_NavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (HandleYouTubeTvExit(e) || ApplyTvUserAgent(sender as CoreWebView2, e))
            {
                return;
            }

            if (IsAllowedAddress(e.Uri) || IsAllowedInternalAddress(e.Uri))
            {
                if (viewMode == AnikiWebBrowserViewMode.Web)
                {
                    SetFooterStatus(Loc("WebBrowser_Loading", "Loading…"));
                }

                return;
            }

            e.Cancel = true;
            global::AnikiHelper.AnikiLog.Debug(logger, "[AnikiHelper][WebBrowser] Blocked navigation protocol: " + (e.Uri ?? string.Empty));
            SetFooterStatus(Loc("WebBrowser_BlockedProtocol", "Blocked unsupported link"));
        }

        private void Core_NavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (youTubeTvSession && e.IsSuccess)
            {
                youTubeTvLoaded = true;
            }

            ApplyTvZoom(youTubeTvSession);
            if (youTubeTvSession && e.IsSuccess)
            {
                LogYouTubeTvDiagnostics(sender as CoreWebView2);
            }

            UpdateStoreBarCore();
            BoostBrowserProcessPriority();
            if (viewMode != AnikiWebBrowserViewMode.Web)
            {
                return;
            }

            global::AnikiHelper.AnikiLog.Debug(logger, 
                $"[AnikiHelper][WebBrowser][Navigation] Completed | Success={e.IsSuccess}, HostActive={windowHost?.IsActive == true}, BrowserActiveFlag={browserWindowActive}, Visible={IsOpen}, Address='{SafeGetCurrentAddress()}'.");

            if (e.IsSuccess)
            {
                SetFooterStatus(string.Empty); // Custom: no site name in the bar
            }
            else
            {
                SetFooterStatus(Loc("WebBrowser_LoadFailed", "Page failed to load"));
                global::AnikiHelper.AnikiLog.Debug(logger, 
                    "[AnikiHelper][WebBrowser] Navigation failed. Error=" + e.WebErrorStatus);
            }

            UpdateWindowTitle();
        }

        private void Core_SourceChanged(object sender, CoreWebView2SourceChangedEventArgs e)
        {
            UpdateStoreBarCore();
            if (viewMode != AnikiWebBrowserViewMode.Web)
            {
                return;
            }

            var address = SafeGetCurrentAddress();
            if (IsAllowedAddress(address))
            {
                pendingAddress = address;
            }

            SetFooterStatus(GetDisplayHost(address));
        }

        private void Core_DocumentTitleChanged(object sender, object e)
        {
            if (viewMode == AnikiWebBrowserViewMode.Web)
            {
                UpdateWindowTitle();
            }
        }

        private void Core_NewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            logger?.Info("[AnikiHelper][WebBrowser] New window requested: " + (e.Uri ?? string.Empty) + " (user initiated: " + e.IsUserInitiated + ")");

            // Pop-ups that open by themselves (extension welcome pages, ads, YouTube TV extras)
            // no longer replace the page you're on; only ones you clicked do.
            if (!e.IsUserInitiated || youTubeTvSession)
            {
                return;
            }

            if (IsAllowedAddress(e.Uri))
            {
                ShowWebCore(e.Uri, requestedTitle);
            }
            else
            {
                SetFooterStatus(Loc("WebBrowser_BlockedProtocol", "Blocked unsupported link"));
            }
        }

        private void Core_PermissionRequested(object sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            e.State = CoreWebView2PermissionState.Deny;
            global::AnikiHelper.AnikiLog.Debug(logger, 
                "[AnikiHelper][WebBrowser] Permission denied: " + e.PermissionKind);
        }

        private void Core_DownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            e.Cancel = true;
            SetFooterStatus(Loc("WebBrowser_DownloadBlocked", "Downloads are disabled"));
            global::AnikiHelper.AnikiLog.Debug(logger, "[AnikiHelper][WebBrowser] Download blocked.");
        }

        // ======================= stray browser windows =======================
        // Extensions can open their own pages (welcome/"just installed" pages, settings) as
        // separate top-level windows of the browser engine, which then sit untitled over Playnite.
        // The browser itself draws inside Playnite and never owns a visible top-level window, so
        // any visible engine window is closed.

        private DispatcherTimer strayWindowTimer;
        private uint strayWindowProcessId;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder name, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder text, int max);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private void StartStrayWindowGuard(CoreWebView2 core)
        {
            try
            {
                strayWindowProcessId = core.BrowserProcessId;
            }
            catch
            {
                return;
            }

            if (strayWindowTimer == null)
            {
                strayWindowTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
                strayWindowTimer.Tick += (s, e) => CloseStrayBrowserWindows();
            }

            strayWindowTimer.Start();
        }

        private HashSet<uint> engineProcessIds = new HashSet<uint>();
        private DateTime engineProcessScanUtc = DateTime.MinValue;

        /// <summary>
        /// Every browser-engine process (msedgewebview2.exe) that belongs to Aniki's browser,
        /// recognised by our profile folder on its command line. Extension pages can run in their
        /// own engine process, not just the main one.
        /// </summary>
        private HashSet<uint> GetEngineProcessIds()
        {
            if ((DateTime.UtcNow - engineProcessScanUtc).TotalSeconds < 5)
            {
                return engineProcessIds;
            }

            engineProcessScanUtc = DateTime.UtcNow;
            var ids = new HashSet<uint>();
            if (strayWindowProcessId != 0)
            {
                ids.Add(strayWindowProcessId);
            }

            try
            {
                var marker = (userDataFolder ?? string.Empty).TrimEnd('\\');
                using (var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedgewebview2.exe'"))
                {
                    foreach (System.Management.ManagementObject process in searcher.Get())
                    {
                        using (process)
                        {
                            var line = process["CommandLine"] as string;
                            if (!string.IsNullOrEmpty(marker) && line != null &&
                                line.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                ids.Add(Convert.ToUInt32(process["ProcessId"]));
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DebugLog("[AnikiHelper][WebBrowser] Engine process scan failed: " + ex.Message);
            }

            engineProcessIds = ids;
            return ids;
        }

        private bool strayGuardDisabled;
        private DateTime lastStrayCloseUtc = DateTime.MinValue;

        private void CloseStrayBrowserWindows()
        {
            // Only while the browser is open (this check was lost in 8e8477f).
            if (strayGuardDisabled || windowHost == null || strayWindowProcessId == 0)
            {
                strayWindowTimer?.Stop();
                return;
            }

            try
            {
                var ids = GetEngineProcessIds();
                if (ids.Count == 0)
                {
                    return;
                }

                // Never close the page's own window. While loading, its title is the site's
                // address (e.g. "atlantic.bz"), then the page title.
                var protectedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var docTitle = webView?.CoreWebView2?.DocumentTitle;
                    if (!string.IsNullOrWhiteSpace(docTitle))
                    {
                        protectedTitles.Add(docTitle.Trim());
                    }

                    var address = SafeGetCurrentAddress();
                    if (!string.IsNullOrWhiteSpace(address))
                    {
                        protectedTitles.Add(address.Trim());
                        Uri uri;
                        if (Uri.TryCreate(address, UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host))
                        {
                            protectedTitles.Add(uri.Host);
                            protectedTitles.Add(uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host.Substring(4) : "www." + uri.Host);
                            protectedTitles.Add(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
                        }
                    }
                }
                catch
                {
                }

                EnumWindows((hWnd, l) =>
                {
                    uint owner;
                    GetWindowThreadProcessId(hWnd, out owner);
                    if (!ids.Contains(owner) || !IsWindowVisible(hWnd))
                    {
                        return true;
                    }

                    var cls = new System.Text.StringBuilder(128);
                    GetClassNameW(hWnd, cls, cls.Capacity);
                    if (!cls.ToString().StartsWith("Chrome_WidgetWin", StringComparison.Ordinal))
                    {
                        return true;
                    }

                    var title = new System.Text.StringBuilder(256);
                    GetWindowTextW(hWnd, title, title.Capacity);
                    var text = title.ToString().Trim();
                    if (protectedTitles.Contains(text) ||
                        protectedTitles.Any(t => t.Length > 3 && text.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        return true;
                    }

                    logger?.Info("[AnikiHelper][WebBrowser] Closed stray browser window '" + title + "' (" + cls + ", process " + owner + ").");
                    lastStrayCloseUtc = DateTime.UtcNow;
                    PostMessageW(hWnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                DebugLog("[AnikiHelper][WebBrowser] Stray window check failed: " + ex.Message);
            }
        }

        private void Core_ProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            logger?.Warn(
                "[AnikiHelper][WebBrowser] WebView2 process failed: " + e.ProcessFailedKind);

            // Kill switch: if the engine died right after we closed a window, that window was
            // ours; stop closing windows for the rest of this session.
            if (!strayGuardDisabled && (DateTime.UtcNow - lastStrayCloseUtc).TotalSeconds < 3)
            {
                strayGuardDisabled = true;
                strayWindowTimer?.Stop();
                logger?.Warn("[AnikiHelper][WebBrowser] Stray window cleanup turned off for this session (the browser stopped right after a window was closed).");
            }
            SetFooterStatus(Loc("WebBrowser_ProcessFailed", "Browser process stopped"));
        }

        private void Core_WindowCloseRequested(object sender, object e)
        {
            CloseCore();
        }

        private DateTime lastTvFocusUtc = DateTime.MinValue;

        /// <summary>Controller -> keys for YouTube's TV app. Returns true when the input was used.</summary>
        private bool HandleYouTubeTvInput(WebBrowserGamepadInputState state)
        {
            if (!youTubeTvSession || viewMode != AnikiWebBrowserViewMode.Web || windowHost == null || !windowHost.IsVisible ||
                state.ClosePressed || (extensionsOverlay != null && extensionsOverlay.IsOpen))
            {
                return false;
            }

            string key = null;
            var vk = 0;
            if (state.DPadUpPressed) { key = "ArrowUp"; vk = 38; }
            else if (state.DPadDownPressed) { key = "ArrowDown"; vk = 40; }
            else if (state.DPadLeftPressed) { key = "ArrowLeft"; vk = 37; }
            else if (state.DPadRightPressed) { key = "ArrowRight"; vk = 39; }
            else if (state.ActivatePressed || state.EnterPressed) { key = "Enter"; vk = 13; }
            else if (state.BackPressed) { key = "Escape"; vk = 27; }          // back (at the top it leaves the TV app)
            else if (state.KeyboardPressed) { key = "MediaPlayPause"; vk = 179; }
            else if (state.PreviousPressed) { key = "MediaRewind"; vk = 227; }
            else if (state.NextPressed) { key = "MediaFastForward"; vk = 228; }

            if (key != null)
            {
                if (!browserWindowActive && (DateTime.UtcNow - lastTvFocusUtc).TotalSeconds > 1)
                {
                    lastTvFocusUtc = DateTime.UtcNow;
                    InvokeOnUi(BringBrowserToForeground);
                }

                var k = key;
                var v = vk;
                InvokeOnUi(() =>
                {
                    AcquireExclusiveControllerProcessing();   // Playnite's menus stop reacting
                    SendPageKey(k, v);
                });
            }

            // The TV app has no mouse pointer: nothing else (stick pointer, held A) goes through.
            pointerController.SuspendInput();
            return true;
        }

        private void SendPageKey(string key, int vk)
        {
            try
            {
                var core = webView?.CoreWebView2;
                if (core == null)
                {
                    return;
                }

                var text = vk == 13 ? ",\"text\":\"\\r\",\"unmodifiedText\":\"\\r\"" : string.Empty;
                var down = "{\"type\":\"keyDown\",\"key\":\"" + key + "\",\"code\":\"" + key + "\",\"windowsVirtualKeyCode\":" + vk +
                           ",\"nativeVirtualKeyCode\":" + vk + text + "}";
                var up = "{\"type\":\"keyUp\",\"key\":\"" + key + "\",\"code\":\"" + key + "\",\"windowsVirtualKeyCode\":" + vk +
                         ",\"nativeVirtualKeyCode\":" + vk + "}";
                core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", down).ContinueWith(t =>
                {
                    InvokeOnUi(() =>
                    {
                        try { webView?.CoreWebView2?.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", up); } catch { }
                    });
                });
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] TV key failed.");
            }
        }

        /// <summary>After a phone cast opens the browser: bring it to the front and take the controller.</summary>
        public void FocusForCast()
        {
            foreach (var delay in new[] { 300, 1200, 3000 })
            {
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delay) };
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    if (!IsOpen || closing)
                    {
                        return;
                    }

                    BringBrowserToForeground();
                    AcquireExclusiveControllerProcessing();
                    try { webView?.Focus(); } catch { }
                };
                timer.Start();
            }
        }

        private void BringBrowserToForeground()
        {
            var host = windowHost;
            if (host == null)
            {
                return;
            }

            try
            {
                global::AnikiHelper.AnikiLog.Debug(logger, 
                    $"[AnikiHelper][WebBrowser][Focus] Foreground request | Visible={host.IsVisible}, HostActive={host.IsActive}, BrowserActiveFlag={browserWindowActive}, Mode={viewMode}.");

                if (!host.IsVisible)
                {
                    host.Show();
                }

                host.WindowState = WindowState.Normal;
                var activateResult = host.Activate();
                host.Focus();

                var handle = new WindowInteropHelper(host).Handle;
                var foregroundResult = false;
                if (handle != IntPtr.Zero)
                {
                    foregroundResult = SetForegroundWindow(handle);
                }

                // Do not claim the browser is active unless WPF actually considers the
                // window active. WindowHost_Activated remains the authoritative transition.
                browserWindowActive = host.IsActive;

                global::AnikiHelper.AnikiLog.Debug(logger, 
                    $"[AnikiHelper][WebBrowser][Focus] Foreground request result | ActivateResult={activateResult}, SetForegroundResult={foregroundResult}, HostActive={host.IsActive}, BrowserActiveFlag={browserWindowActive}.");

                if (pointerSessionActive)
                {
                    pointerController.ResumeInput(host);
                }

                if (viewMode == AnikiWebBrowserViewMode.Web)
                {
                    webView?.Focus();
                }
                else if (!homePointerMode)
                {
                    homeView?.FocusInitial();
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Failed to focus browser window.");
            }
        }

        private void UpdateWindowTitle()
        {
            var host = windowHost;
            if (host == null)
            {
                return;
            }

            if (viewMode == AnikiWebBrowserViewMode.Home)
            {
                host.Title = Loc("WebBrowser_WindowTitle", "Aniki Web Browser");
                return;
            }

            try
            {
                var pageTitle = webView?.CoreWebView2?.DocumentTitle;
                var baseTitle = string.IsNullOrWhiteSpace(requestedTitle)
                    ? Loc("WebBrowser_WindowTitle", "Aniki Web Browser")
                    : requestedTitle.Trim();

                host.Title = string.IsNullOrWhiteSpace(pageTitle)
                    ? baseTitle
                    : pageTitle + " — " + baseTitle;
            }
            catch
            {
                host.Title = BuildWindowTitle();
            }
        }

        private string BuildWindowTitle()
        {
            return string.IsNullOrWhiteSpace(requestedTitle)
                ? Loc("WebBrowser_WindowTitle", "Aniki Web Browser")
                : requestedTitle.Trim();
        }

        private void SetFooterStatus(string value)
        {
            if (footerStatusText != null)
            {
                footerStatusText.Text = value ?? string.Empty;
            }
        }

        private List<AnikiWebFavorite> GetFavoritesSnapshot()
        {
            try
            {
                return (favoritesProvider?.Invoke() ?? Enumerable.Empty<AnikiWebFavorite>())
                    .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Url))
                    .Select(x => x.Clone())
                    .ToList();
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Failed to read favorites.");
                return new List<AnikiWebFavorite>();
            }
        }

        private void CleanupCore(Window expectedHost, WebView2CompositionControl expectedView)
        {
            if (windowHost == null && webView == null)
            {
                return;
            }

            if (expectedHost != null && windowHost != null && !ReferenceEquals(expectedHost, windowHost))
            {
                return;
            }

            sessionGeneration++;

            var host = windowHost ?? expectedHost;
            var area = browserArea;
            var view = webView ?? expectedView;

            if (footerAutoHideTimer != null)
            {
                footerAutoHideTimer.Stop();
                footerAutoHideTimer.Tick -= FooterAutoHideTimer_Tick;
                footerAutoHideTimer = null;
            }

            ResetGameModeCore();
            StopCursorManager();
            pointerController.EndSession();
            ReleaseExclusiveControllerProcessing();

            if (host != null)
            {
                try { host.Closed -= WindowHost_Closed; } catch { }
                try { host.Activated -= WindowHost_Activated; } catch { }
                try { host.Deactivated -= WindowHost_Deactivated; } catch { }
                try { host.LocationChanged -= WindowHost_LocationChanged; } catch { }
                try { host.SizeChanged -= WindowHost_SizeChanged; } catch { }
                try { host.PreviewKeyDown -= WindowHost_PreviewKeyDown; } catch { }
            }

            if (homeVideo != null)
            {
                try { homeVideo.Release(); } catch { }
                homeVideo = null;
            }

            // Break the WPF visual-tree references before disposing the native WebView2
            // controller. This prevents the closed browser page from remaining reachable.
            DisposeWebViewControl(view, area);
            try { area?.Children.Clear(); } catch { }
            try { if (host != null) host.Content = null; } catch { }

            // A new environment will be created next time the browser opens. Cookies and
            // sessions remain on disk in userDataFolder, but this service no longer keeps
            // the previous WebView2 environment reachable after the browser is closed.
            environment = null;

            windowHost = null;
            browserArea = null;
            homeView = null;
            webView = null;
            loadingText = null;
            footerLegendPanel = null;
            footerStatusText = null;
            footerContainer = null;
            footerRow = null;
            pendingAddress = string.Empty;
            requestedTitle = string.Empty;
            browserWindowActive = false;
            Interlocked.Exchange(ref controllerFocusRecoveryQueued, 0);
            initializing = false;
            closing = false;
            pointerSessionActive = false;
            homePointerMode = false;
            viewMode = AnikiWebBrowserViewMode.Home;

            if (host != null && host.IsVisible)
            {
                try { host.Close(); } catch { }
            }

            OpenStateChanged?.Invoke(false);
            DebugLog("[AnikiHelper][WebBrowser] Closed and WebView2 resources released.");
            QueuePlayniteFocusRestore();
        }

        /// <summary>
        /// For about 1.5 s after the browser closes, make sure Playnite ends up in front (if
        /// anything else took the foreground meanwhile, take it back).
        /// </summary>
        private void QueuePlayniteFocusRestore()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                return;
            }

            foreach (var delayMs in new[] { 0, 150, 400, 800, 1500 })
            {
                var timer = new DispatcherTimer(DispatcherPriority.Input, dispatcher) { Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs)) };
                var label = "after close +" + delayMs + "ms";
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    if (windowHost != null)
                    {
                        return; // the browser was opened again
                    }

                    var main = Application.Current?.MainWindow;
                    if (main == null || main.IsActive)
                    {
                        return;
                    }

                    ActivatePlayniteMainWindow(label);
                };
                timer.Start();
            }
        }

        private void ActivatePlayniteMainWindow(string reason)
        {
            try
            {
                var main = Application.Current?.MainWindow;
                if (main == null || !main.IsVisible)
                {
                    return;
                }

                var handle = new WindowInteropHelper(main).Handle;
                if (handle == IntPtr.Zero)
                {
                    return;
                }

                if (main.WindowState == WindowState.Minimized)
                {
                    main.WindowState = WindowState.Normal;
                }

                var result = SetForegroundWindow(handle);
                if (GetForegroundWindow() != handle)
                {
                    // Windows' focus lock: briefly attach to the thread that owns the foreground
                    // so the request is honoured.
                    uint ignored;
                    var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out ignored);
                    var ourThread = GetCurrentThreadId();
                    var attached = foregroundThread != 0 && foregroundThread != ourThread &&
                                   AttachThreadInput(ourThread, foregroundThread, true);
                    try
                    {
                        BringWindowToTop(handle);
                        result = SetForegroundWindow(handle);
                    }
                    finally
                    {
                        if (attached)
                        {
                            AttachThreadInput(ourThread, foregroundThread, false);
                        }
                    }
                }

                main.Activate();
                logger?.Info("[AnikiHelper][WebBrowser][Focus] Returned focus to Playnite (" + reason + ") | SetForeground=" + result + ", MainActive=" + main.IsActive + ".");
            }
            catch (Exception ex)
            {
                DebugLog("[AnikiHelper][WebBrowser][Focus] Could not return focus to Playnite: " + ex.Message);
            }
        }

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private void AcquireExclusiveControllerProcessing()
        {
            try
            {
                var mainWindow = Application.Current?.MainWindow;
                var model = mainWindow?.DataContext;
                if (model == null)
                {
                    return;
                }

                var appProperty = model.GetType().GetProperty("App");
                var app = appProperty?.GetValue(model, null);
                if (app == null)
                {
                    return;
                }

                var gameControllerProperty = app.GetType().GetProperty("GameController");
                var gameController = gameControllerProperty?.GetValue(app, null);
                if (gameController == null)
                {
                    return;
                }

                var standardProcessingProperty = gameController.GetType().GetProperty("StandardProcessingEnabled");
                if (standardProcessingProperty == null ||
                    !standardProcessingProperty.CanRead ||
                    !standardProcessingProperty.CanWrite)
                {
                    return;
                }

                if (!browserControllerOverrideActive ||
                    !ReferenceEquals(browserGameController, gameController))
                {
                    var current = standardProcessingProperty.GetValue(gameController, null);
                    browserPreviousStandardProcessingEnabled = current is bool enabled && enabled;
                    browserGameController = gameController;
                    browserControllerOverrideActive = true;

                    DebugLog(
                        $"[AnikiHelper][WebBrowser][Controller] Exclusive browser routing acquired. " +
                        $"PreviousStandardProcessing={browserPreviousStandardProcessingEnabled}.");
                }

                // Re-assert on activation because other native-window guards can restore
                // Playnite processing while focus moves between WPF windows.
                standardProcessingProperty.SetValue(gameController, false, null);
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(
                    logger,
                    ex,
                    "[AnikiHelper][WebBrowser][Controller] Failed to acquire exclusive browser controller routing.");
            }
        }

        private void ReleaseExclusiveControllerProcessing()
        {
            if (!browserControllerOverrideActive)
            {
                return;
            }

            var gameController = browserGameController;
            var previous = browserPreviousStandardProcessingEnabled;

            browserControllerOverrideActive = false;
            browserGameController = null;
            browserPreviousStandardProcessingEnabled = false;

            if (gameController == null)
            {
                return;
            }

            try
            {
                var standardProcessingProperty = gameController.GetType().GetProperty("StandardProcessingEnabled");
                if (standardProcessingProperty == null || !standardProcessingProperty.CanWrite)
                {
                    return;
                }

                standardProcessingProperty.SetValue(gameController, previous, null);
                DebugLog(
                    $"[AnikiHelper][WebBrowser][Controller] Exclusive browser routing released. " +
                    $"RestoredStandardProcessing={previous}.");
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(
                    logger,
                    ex,
                    "[AnikiHelper][WebBrowser][Controller] Failed to restore Playnite controller routing.");
            }
        }

        private bool IsCurrentSession(int generation, Window expectedHost, WebView2CompositionControl expectedView)
        {
            return !disposed &&
                   !closing &&
                   generation == sessionGeneration &&
                   ReferenceEquals(windowHost, expectedHost) &&
                   ReferenceEquals(webView, expectedView);
        }

        private Task RunProfileOperationAsync(Func<CoreWebView2Profile, Task> operation)
        {
            if (operation == null)
            {
                return Task.FromResult(0);
            }

            return InvokeOnUiAsync(async delegate
            {
                await WaitForStartupCacheCleanupAsync();

                if (IsOpen)
                {
                    CloseCore();
                    await Task.Delay(120);
                }

                Directory.CreateDirectory(userDataFolder);

                var hiddenHost = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Width = 2,
                    Height = 2,
                    Left = -32000,
                    Top = -32000,
                    Opacity = 0
                };

                var hiddenView = new WebView2();
                hiddenHost.Content = hiddenView;

                try
                {
                    hiddenHost.Show();

                    var localEnvironment = environment;
                    if (localEnvironment == null)
                    {
                        localEnvironment = await CoreWebView2Environment.CreateAsync(
                            null,
                            userDataFolder,
                            CreateCustomEnvironmentOptions());
                        environment = localEnvironment;
                    }

                    await hiddenView.EnsureCoreWebView2Async(localEnvironment);
                    await operation(hiddenView.CoreWebView2.Profile);
                }
                finally
                {
                    try { hiddenView.Dispose(); } catch { }
                    try { hiddenHost.Close(); } catch { }
                }
            });
        }

        private string SafeGetCurrentAddress()
        {
            try
            {
                return webView?.Source?.AbsoluteUri ??
                       webView?.CoreWebView2?.Source ??
                       string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string NormalizeSearchOrAddress(string input)
        {
            var value = (input ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                return null;
            }

            var direct = NormalizeAddress(value);
            if (direct != null &&
                (value.IndexOf("://", StringComparison.Ordinal) >= 0 ||
                 value.IndexOf('.') >= 0 ||
                 value.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)))
            {
                return direct;
            }

            return "https://www.google.com/search?q=" + Uri.EscapeDataString(value);
        }

        private static string NormalizeAddress(string input)
        {
            var value = (input ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (!value.Contains("://"))
            {
                value = "https://" + value;
            }

            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri))
            {
                return null;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return uri.AbsoluteUri;
        }

        private static bool IsAllowedAddress(string address)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(address) ||
                !Uri.TryCreate(address.Trim(), UriKind.Absolute, out uri))
            {
                return false;
            }

            return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAllowedInternalAddress(string address)
        {
            var trimmed = (address ?? string.Empty).Trim();
            // Custom: extension pages (settings / popups) are allowed too.
            return string.Equals(trimmed, "about:blank", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetDisplayHost(string address)
        {
            Uri uri;
            return Uri.TryCreate(address, UriKind.Absolute, out uri)
                ? uri.Host
                : string.Empty;
        }

        private ImageSource LoadActiveThemeImage(string relativePath)
        {
            try
            {
                var themeId = api?.ApplicationSettings?.FullscreenTheme;
                if (string.IsNullOrWhiteSpace(themeId) ||
                    string.IsNullOrWhiteSpace(relativePath) ||
                    api?.Paths == null)
                {
                    return null;
                }

                var normalizedRelativePath = relativePath
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);

                var roots = new[]
                {
                    api.Paths.ConfigurationPath,
                    api.Paths.ApplicationPath
                }
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase);

                foreach (var root in roots)
                {
                    var imagePath = Path.Combine(
                        root,
                        "Themes",
                        "Fullscreen",
                        themeId,
                        normalizedRelativePath);

                    if (!File.Exists(imagePath))
                    {
                        continue;
                    }

                    using (var stream = new FileStream(
                        imagePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite))
                    {
                        var image = new BitmapImage();
                        image.BeginInit();
                        image.CacheOption = BitmapCacheOption.OnLoad;
                        image.StreamSource = stream;
                        image.EndInit();
                        image.Freeze();
                        return image;
                    }
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, 
                    ex,
                    "[AnikiHelper][WebBrowser] Failed to load the active theme logo.");
            }

            return null;
        }

        private async Task WaitForStartupCacheCleanupAsync()
        {
            var cleanupTask = startupCacheCleanupTask;
            if (cleanupTask == null)
            {
                return;
            }

            try
            {
                await cleanupTask;
            }
            catch (Exception ex)
            {
                // Cache maintenance must never prevent the browser from opening.
                logger?.Warn(ex, "[AnikiHelper][WebBrowser][AutoCache] Startup cache cleanup failed.");
            }
        }

        private void TryAutoTrimWebViewCache()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(userDataFolder) || !Directory.Exists(userDataFolder))
                {
                    return;
                }

                var cacheDirectories = FindDisposableCacheDirectories(userDataFolder);
                if (cacheDirectories.Count == 0)
                {
                    return;
                }

                long totalCacheBytes = 0;
                foreach (var directory in cacheDirectories)
                {
                    totalCacheBytes += GetDirectorySizeSafe(directory);
                }

                if (totalCacheBytes < AutoCacheTrimThresholdBytes)
                {
                    DebugLog(
                        string.Format(
                            "[AnikiHelper][WebBrowser][AutoCache] Cache size {0}; below automatic cleanup threshold {1}.",
                            FormatByteSize(totalCacheBytes),
                            FormatByteSize(AutoCacheTrimThresholdBytes)));
                    return;
                }

                logger?.Info(
                    string.Format(
                        "[AnikiHelper][WebBrowser][AutoCache] Cache reached {0}; automatic cleanup started. Threshold={1}, Folders={2}.",
                        FormatByteSize(totalCacheBytes),
                        FormatByteSize(AutoCacheTrimThresholdBytes),
                        cacheDirectories.Count));

                long removedBytes = 0;
                int removedDirectories = 0;
                foreach (var directory in cacheDirectories)
                {
                    var directoryBytes = GetDirectorySizeSafe(directory);
                    try
                    {
                        Directory.Delete(directory, true);
                        removedBytes += directoryBytes;
                        removedDirectories++;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        // Already gone; treat as successfully reclaimed.
                        removedBytes += directoryBytes;
                        removedDirectories++;
                    }
                    catch (Exception ex)
                    {
                        logger?.Warn(
                            ex,
                            "[AnikiHelper][WebBrowser][AutoCache] Could not remove disposable cache folder: " + directory);
                    }
                }

                logger?.Info(
                    string.Format(
                        "[AnikiHelper][WebBrowser][AutoCache] Automatic cleanup completed. Removed={0}, Folders={1}/{2}. Cookies, sessions and site storage were preserved.",
                        FormatByteSize(removedBytes),
                        removedDirectories,
                        cacheDirectories.Count));
            }
            catch (Exception ex)
            {
                // Fail open: browser startup must continue even if maintenance cannot run.
                logger?.Warn(ex, "[AnikiHelper][WebBrowser][AutoCache] Automatic cache cleanup failed.");
            }
        }

        private static List<string> FindDisposableCacheDirectories(string rootPath)
        {
            var result = new List<string>();
            var pending = new Stack<string>();
            pending.Push(rootPath);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                IEnumerable<string> children;

                try
                {
                    children = Directory.EnumerateDirectories(current).ToList();
                }
                catch
                {
                    continue;
                }

                foreach (var child in children)
                {
                    string name;
                    try
                    {
                        name = Path.GetFileName(child);
                    }
                    catch
                    {
                        continue;
                    }

                    if (IsDisposableCacheDirectoryName(name))
                    {
                        // Do not walk inside a matched cache directory. This avoids
                        // counting/deleting nested cache folders more than once.
                        result.Add(child);
                        continue;
                    }

                    try
                    {
                        var attributes = File.GetAttributes(child);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    pending.Push(child);
                }
            }

            return result;
        }

        private static bool IsDisposableCacheDirectoryName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            foreach (var candidate in DisposableCacheDirectoryNames)
            {
                if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static long GetDirectorySizeSafe(string rootPath)
        {
            long total = 0;
            var pending = new Stack<string>();
            pending.Push(rootPath);

            while (pending.Count > 0)
            {
                var current = pending.Pop();

                try
                {
                    foreach (var file in Directory.EnumerateFiles(current))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }

                try
                {
                    foreach (var child in Directory.EnumerateDirectories(current))
                    {
                        try
                        {
                            var attributes = File.GetAttributes(child);
                            if ((attributes & FileAttributes.ReparsePoint) == 0)
                            {
                                pending.Push(child);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }

            return total;
        }

        private static string FormatByteSize(long bytes)
        {
            const double mb = 1024.0 * 1024.0;
            const double gb = 1024.0 * 1024.0 * 1024.0;

            if (bytes >= gb)
            {
                return (bytes / gb).ToString("0.00") + " GB";
            }

            return (bytes / mb).ToString("0.0") + " MB";
        }

        // Custom: browser extension support (e.g. Anime4K).
        // Put each unpacked extension (a folder containing manifest.json) in
        // ExtensionsData\<AnikiHelper id>\WebBrowser\Extensions\
        private bool customExtensionsLoaded;

        // Custom: run the browser's processes (GPU, renderer, browser) above normal priority.
        private void BoostBrowserProcessPriority()
        {
            var env = environment;
            if (env == null)
            {
                return;
            }

            List<int> ids;
            try
            {
                ids = env.GetProcessInfos().Select(x => x.ProcessId).ToList();
            }
            catch
            {
                return;
            }

            Task.Run(() =>
            {
                try
                {
                    foreach (var id in ids)
                    {
                        try
                        {
                            using (var process = System.Diagnostics.Process.GetProcessById(id))
                            {
                                if (process.PriorityClass == System.Diagnostics.ProcessPriorityClass.Normal)
                                {
                                    process.PriorityClass = System.Diagnostics.ProcessPriorityClass.AboveNormal;
                                }
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            });
        }

        private static CoreWebView2EnvironmentOptions CreateCustomEnvironmentOptions()
        {
            var options = new CoreWebView2EnvironmentOptions();
            options.AreBrowserExtensionsEnabled = true;
            // Custom performance flags: never treat the (captured/off-screen) page as
            // hidden or in the background, and let Chromium use the GPU fully.
            options.AdditionalBrowserArguments =
                "--disable-renderer-backgrounding " +
                "--disable-backgrounding-occluded-windows " +
                "--disable-background-timer-throttling " +
                "--ignore-gpu-blocklist " +
                "--enable-gpu-rasterization " +
                "--enable-zero-copy " +
                // Read Xbox controllers through XInput instead of Windows.Gaming.Input:
                // WGI only reports input to the foreground process, and the WebView2
                // processes are never foreground (Playnite owns the window).
                "--disable-features=EnableWindowsGamingInputDataFetcher";
            return options;
        }

        private readonly Dictionary<string, string> extensionDirectories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private void SaveExtensionMap()
        {
            try
            {
                File.WriteAllLines(
                    Path.Combine(GetCustomExtensionsFolder(), "installed_extensions.txt"),
                    extensionDirectories.Select(kv => kv.Key + "|" + kv.Value));
            }
            catch { }
        }
        private AnikiExtensionsOverlay extensionsOverlay;
        private DateTime lastOverlayMoveUtc = DateTime.MinValue;
        private FocusNavigationDirection lastOverlayMoveDirection;
        private DateTime lastOverlayActivateUtc = DateTime.MinValue;
        private DateTime lastOverlayBackUtc = DateTime.MinValue;

        private string ExtensionDirectoryFor(string id)
        {
            string dir;
            if (id != null && extensionDirectories.TryGetValue(id, out dir))
            {
                return dir;
            }

            // Fallback: match by manifest name is not reliable; scan folders for a "key"-less match by id is impossible,
            // so just return null (the overlay then shows the WebView2 name and a letter icon).
            return null;
        }

        // ---- Chrome Web Store: "Add to Aniki" ----
        private Border storeBar;
        private TextBlock storeBarText;
        private string storeExtensionId;
        private bool storeInstalling;

        private void UpdateStoreBarCore()
        {
            if (storeBar == null)
            {
                return;
            }

            var id = viewMode == AnikiWebBrowserViewMode.Web
                ? ChromeWebStoreInstaller.GetExtensionId(SafeGetCurrentAddress())
                : null;
            if (id != storeExtensionId && !storeInstalling)
            {
                storeExtensionId = id;
                var installed = id != null && Directory.Exists(ChromeWebStoreInstaller.FolderFor(GetCustomExtensionsFolder(), id));
                storeBarText.Text = installed
                    ? "\u2713  In Aniki  \u2022  D-pad down to update"
                    : "\uFF0B  Add to Aniki  \u2022  press D-pad down";
            }

            storeBar.Visibility = storeExtensionId != null || storeInstalling ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task InstallFromStoreAsync()
        {
            var id = storeExtensionId;
            var core = webView?.CoreWebView2;
            if (id == null || core == null || storeInstalling)
            {
                return;
            }

            storeInstalling = true;
            storeBarText.Text = "Adding to Aniki\u2026";
            try
            {
                var folder = GetCustomExtensionsFolder();
                Directory.CreateDirectory(folder);
                var target = ChromeWebStoreInstaller.FolderFor(folder, id);

                // Updating: unload the old copy first so its files can be replaced.
                var loaded = await core.Profile.GetBrowserExtensionsAsync();
                foreach (var existing in loaded)
                {
                    string dir;
                    if (extensionDirectories.TryGetValue(existing.Id, out dir) && string.Equals(dir, target, StringComparison.OrdinalIgnoreCase))
                    {
                        try { await existing.RemoveAsync(); } catch { }
                        extensionDirectories.Remove(existing.Id);
                    }
                }

                var unpacked = await ChromeWebStoreInstaller.DownloadAndUnpackAsync(id, folder, CoreWebView2Environment.GetAvailableBrowserVersionString());
                var extension = await core.Profile.AddBrowserExtensionAsync(unpacked);
                extensionDirectories[extension.Id] = unpacked;
                SaveExtensionMap();
                logger.Info("[AnikiHelper][WebBrowser][Extensions] Installed from the Chrome Web Store: " + extension.Name + " (" + unpacked + ")");
                storeBarText.Text = "\u2713  Added \u201C" + extension.Name + "\u201D  \u2022  D-pad right for Extensions";
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "[AnikiHelper][WebBrowser][Extensions] Web Store install failed for " + id);
                storeBarText.Text = "Couldn't add it: " + ex.Message;
            }
            finally
            {
                storeInstalling = false;
            }
        }

        private async Task<bool> RemoveExtensionAsync(string id)
        {
            var core = webView?.CoreWebView2;
            if (core == null || id == null)
            {
                return false;
            }

            try
            {
                var loaded = await core.Profile.GetBrowserExtensionsAsync();
                var extension = loaded.FirstOrDefault(e => e.Id == id);
                if (extension != null)
                {
                    await extension.RemoveAsync();
                }

                string dir;
                if (extensionDirectories.TryGetValue(id, out dir))
                {
                    extensionDirectories.Remove(id);
                    SaveExtensionMap();
                    var folder = Path.GetFullPath(GetCustomExtensionsFolder()) + Path.DirectorySeparatorChar;
                    if (Path.GetFullPath(dir).StartsWith(folder, StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir))
                    {
                        Directory.Delete(dir, true);
                    }
                }

                logger.Info("[AnikiHelper][WebBrowser][Extensions] Removed " + (extension?.Name ?? id));
                storeExtensionId = null;
                UpdateStoreBarCore();
                return true;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "[AnikiHelper][WebBrowser][Extensions] Could not remove " + id);
                return false;
            }
        }

        /// <summary>Extension settings: open full-size in the main browser view (LB goes back).</summary>
        private void OpenExtensionPageInBrowserCore(string url)
        {
            CloseExtensionsOverlayCore();
            try
            {
                webView?.CoreWebView2?.Navigate(url);
                webView?.Focus();
                logger.Info("[AnikiHelper][WebBrowser][Extensions] Opened in the browser: " + url);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "[AnikiHelper][WebBrowser][Extensions] Could not open " + url);
            }
        }

        private void OpenExtensionsOverlayCore()
        {
            if (viewMode != AnikiWebBrowserViewMode.Web || extensionsOverlay == null || extensionsOverlay.IsOpen)
            {
                return;
            }

            extensionsOverlay.Open();
        }

        private void CloseExtensionsOverlayCore()
        {
            if (extensionsOverlay == null || !extensionsOverlay.IsOpen)
            {
                return;
            }

            extensionsOverlay.Close();
            try { webView?.Focus(); } catch { }
        }

        // Pad states and Steam/Playnite key presses can both arrive for one press: dedupe.
        private bool AcceptOverlayMove(FocusNavigationDirection direction)
        {
            var now = DateTime.UtcNow;
            if (direction == lastOverlayMoveDirection && (now - lastOverlayMoveUtc).TotalMilliseconds < 230)
            {
                return false;
            }

            lastOverlayMoveDirection = direction;
            lastOverlayMoveUtc = now;
            return true;
        }

        private bool AcceptOverlay(ref DateTime last)
        {
            var now = DateTime.UtcNow;
            if ((now - last).TotalMilliseconds < 250)
            {
                return false;
            }

            last = now;
            return true;
        }

        private void OverlayMoveCore(FocusNavigationDirection direction)
        {
            if (extensionsOverlay == null || !extensionsOverlay.IsOpen || !AcceptOverlayMove(direction))
            {
                return;
            }

            if (extensionsOverlay.IsPopupOpen)
            {
                if (direction == FocusNavigationDirection.Right)
                {
                    extensionsOverlay.ClosePopup();
                }

                return;
            }

            if (!extensionsOverlay.Move(direction))
            {
                CloseExtensionsOverlayCore();
            }
        }

        private void OverlayActivateCore()
        {
            if (extensionsOverlay != null && extensionsOverlay.IsOpen && !extensionsOverlay.IsPopupOpen &&
                AcceptOverlay(ref lastOverlayActivateUtc))
            {
                extensionsOverlay.ActivateFocused();
            }
        }

        private void OverlayBackCore()
        {
            if (extensionsOverlay == null || !extensionsOverlay.IsOpen || !AcceptOverlay(ref lastOverlayBackUtc))
            {
                return;
            }

            if (extensionsOverlay.IsPopupOpen)
            {
                extensionsOverlay.ClosePopup();
            }
            else
            {
                CloseExtensionsOverlayCore();
            }
        }

        private string GetCustomExtensionsFolder()
        {
            var parent = Path.GetDirectoryName(userDataFolder.TrimEnd('\\', '/'));
            return Path.Combine(parent ?? userDataFolder, "Extensions");
        }

        private async Task LoadCustomExtensionsAsync(CoreWebView2 core)
        {
            if (customExtensionsLoaded || core == null)
            {
                return;
            }

            customExtensionsLoaded = true;

            var report = new System.Text.StringBuilder();
            report.AppendLine("Aniki browser extension report - " + DateTime.Now);
            string folder = null;

            try
            {
                folder = GetCustomExtensionsFolder();
                Directory.CreateDirectory(folder);
                report.AppendLine("Extensions folder: " + folder);
                report.AppendLine("WebView2 runtime: " + CoreWebView2Environment.GetAvailableBrowserVersionString());

                // Keep extensions that are already installed from the same folder. Removing and
                // re-adding them on every start made each one run its "just installed" step and
                // open its welcome page over Playnite.
                var mapFile = Path.Combine(folder, "installed_extensions.txt");
                var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    if (File.Exists(mapFile))
                    {
                        foreach (var line in File.ReadAllLines(mapFile))
                        {
                            var parts = line.Split('|');
                            if (parts.Length == 2)
                            {
                                known[parts[0]] = parts[1];
                            }
                        }
                    }
                }
                catch { }

                var dirs = Directory.GetDirectories(folder);
                var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var installed = await core.Profile.GetBrowserExtensionsAsync();
                foreach (var ext in installed)
                {
                    string knownDir;
                    if (known.TryGetValue(ext.Id, out knownDir) &&
                        dirs.Any(d => string.Equals(d, knownDir, StringComparison.OrdinalIgnoreCase)) &&
                        File.Exists(Path.Combine(knownDir, "manifest.json")))
                    {
                        kept.Add(knownDir);
                        extensionDirectories[ext.Id] = knownDir;
                        report.AppendLine("KEPT: " + ext.Name + " | id " + ext.Id + " | " + knownDir);
                        logger.Info("[AnikiHelper][WebBrowser][Extensions] Loaded: " + ext.Name + " (" + knownDir + ")");
                        continue;
                    }

                    try { await ext.RemoveAsync(); } catch { }
                }

                if (dirs.Length == 0)
                {
                    report.AppendLine("No extension folders found.");
                }

                foreach (var dir in dirs)
                {
                    if (kept.Contains(dir))
                    {
                        continue;
                    }

                    if (!File.Exists(Path.Combine(dir, "manifest.json")))
                    {
                        report.AppendLine("SKIPPED (no manifest.json directly inside): " + dir);
                        continue;
                    }

                    try
                    {
                        var ext = await core.Profile.AddBrowserExtensionAsync(dir);
                        extensionDirectories[ext.Id] = dir;
                        report.AppendLine("LOADED: " + ext.Name + " | id " + ext.Id + " | " + dir);
                        logger.Info("[AnikiHelper][WebBrowser][Extensions] Loaded: " + ext.Name + " (" + dir + ")");
                    }
                    catch (Exception ex)
                    {
                        report.AppendLine("FAILED: " + dir + " -> " + ex.GetType().Name + ": " + ex.Message);
                        logger.Warn(ex, "[AnikiHelper][WebBrowser][Extensions] Failed to load: " + dir);
                    }
                }
            }
            catch (Exception ex)
            {
                report.AppendLine("ERROR: " + ex.GetType().Name + ": " + ex.Message);
                logger.Warn(ex, "[AnikiHelper][WebBrowser][Extensions] Extension loading failed.");
            }

            try
            {
                if (folder != null)
                {
                    File.WriteAllLines(
                        Path.Combine(folder, "installed_extensions.txt"),
                        extensionDirectories.Select(kv => kv.Key + "|" + kv.Value));
                }
            }
            catch { }

            try
            {
                if (folder != null)
                {
                    File.WriteAllText(Path.Combine(folder, "extension-report.txt"), report.ToString());
                }
            }
            catch { }
        }

        private static string ResolveUserDataFolder(IPlayniteAPI api, string requestedFolder)
        {
            if (!string.IsNullOrWhiteSpace(requestedFolder))
            {
                return requestedFolder;
            }

            var root = api?.Paths?.ExtensionsDataPath;
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AnikiHelper");
            }

            return Path.Combine(root, "AnikiWebBrowser", "WebView2Profile");
        }

        private static void ConfigureWindowBounds(Window host, Window owner)
        {
            if (owner != null)
            {
                host.Left = owner.Left;
                host.Top = owner.Top;
                host.Width = Math.Max(
                    MinimumWidth,
                    owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width);
                host.Height = Math.Max(
                    MinimumHeight,
                    owner.ActualHeight > 0 ? owner.ActualHeight : owner.Height);
                return;
            }

            host.Left = 0;
            host.Top = 0;
            host.Width = Math.Max(MinimumWidth, SystemParameters.PrimaryScreenWidth);
            host.Height = Math.Max(MinimumHeight, SystemParameters.PrimaryScreenHeight);
        }

        private void ShowInvalidAddressMessage()
        {
            ShowErrorMessage(
                Loc("WebBrowser_InvalidAddress", "Enter a valid HTTP or HTTPS web address."),
                null);
        }

        private void ShowErrorMessage(string message, string detail)
        {
            var fullMessage = string.IsNullOrWhiteSpace(detail)
                ? message
                : message + Environment.NewLine + Environment.NewLine + detail;

            InvokeOnUi(delegate
            {
                try
                {
                    if (api?.Dialogs != null)
                    {
                        api.Dialogs.ShowMessage(
                            fullMessage,
                            Loc("WebBrowser_WindowTitle", "Aniki Web Browser"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                    else
                    {
                        MessageBox.Show(
                            fullMessage,
                            "Aniki Helper",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                }
                catch
                {
                    MessageBox.Show(
                        fullMessage,
                        "Aniki Helper",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            });
        }

        private static string Loc(string key, string fallback)
        {
            try
            {
                var value = Application.Current?.TryFindResource(key) as string;
                return string.IsNullOrWhiteSpace(value) ? fallback : value;
            }
            catch
            {
                return fallback;
            }
        }

        private void InvokeOnUi(Action action)
        {
            if (action == null)
            {
                return;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
            }
        }

        private Task InvokeOnUiAsync(Func<Task> action)
        {
            if (action == null)
            {
                return Task.FromResult(0);
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return Task.FromResult(0);
            }

            if (dispatcher.CheckAccess())
            {
                return action();
            }

            var completion = new TaskCompletionSource<bool>();
            dispatcher.BeginInvoke(new Action(async delegate
            {
                try
                {
                    await action();
                    completion.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }), DispatcherPriority.Normal);

            return completion.Task;
        }

        private void DebugLog(string message)
        {
            try
            {
                if (global::AnikiHelper.AnikiHelper.Instance?.Settings?.EnableDebugLogs == true)
                {
                    global::AnikiHelper.AnikiLog.Debug(logger, message);
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Close();
            pointerController.Dispose();
        }

        // ---- Custom: game controller mode (gamepad passthrough for browser games) ----
        private const int GameModeTapMaxMs = 590;
        private volatile bool gamepadPassthrough;
        private bool stickChordActive;
        private DateTime stickChordStartUtc;
        private string gamepadPassScriptId;
        private readonly List<CoreWebView2Frame> trackedFrames = new List<CoreWebView2Frame>();

        private bool l3ChordDirty;
        private bool l3HoldFired;
        private const int GameModeExitHoldMs = 1000;

        // Custom: L3 on its own. Tap L3 on a web page to enter game controller mode; in game
        // mode, L3 taps go to the game and HOLDING L3 for a second returns to the cursor.
        // Pressing R3 together with it (the keyboard chord) never toggles.
        private void HandleGameModeChord(WebBrowserGamepadInputState state)
        {
            var l3 = state.LeftStickHeld;
            if (l3 && !stickChordActive)
            {
                stickChordActive = true;
                stickChordStartUtc = DateTime.UtcNow;
                l3ChordDirty = state.RightStickHeld;
                l3HoldFired = false;
                return;
            }

            if (l3 && stickChordActive)
            {
                if (state.RightStickHeld)
                {
                    l3ChordDirty = true;
                }

                if (gamepadPassthrough && !l3ChordDirty && !l3HoldFired &&
                    (DateTime.UtcNow - stickChordStartUtc).TotalMilliseconds >= GameModeExitHoldMs)
                {
                    l3HoldFired = true;
                    InvokeOnUi(ToggleGameModeCore);
                }

                return;
            }

            if (!l3 && stickChordActive)
            {
                stickChordActive = false;
                if (!gamepadPassthrough && !l3ChordDirty && !l3HoldFired &&
                    viewMode == AnikiWebBrowserViewMode.Web &&
                    (extensionsOverlay == null || !extensionsOverlay.IsOpen) &&
                    (DateTime.UtcNow - stickChordStartUtc).TotalMilliseconds <= GameModeTapMaxMs)
                {
                    InvokeOnUi(ToggleGameModeCore);
                }
            }
        }

        private string lastPadMessage;
        private DateTime lastPadMessageUtc = DateTime.MinValue;

        private void ForwardVirtualPadState(WebBrowserGamepadInputState state)
        {
            if (!state.IsFullPadState)
            {
                return;
            }

            var ci = System.Globalization.CultureInfo.InvariantCulture;
            Func<short, string> axis = v => (Math.Max(-1.0, v / 32767.0)).ToString("0.###", ci);
            Func<short, string> trig = v => (Math.Max(0.0, Math.Min(1.0, v / 32767.0))).ToString("0.###", ci);
            var message = "aniki-pad:" + state.ButtonMask + "," +
                          axis(state.LeftX) + "," + axis(state.LeftY) + "," +
                          axis(state.RightX) + "," + axis(state.RightY) + "," +
                          trig(state.LeftTrigger) + "," + trig(state.RightTrigger);

            var now = DateTime.UtcNow;
            if (message == lastPadMessage && (now - lastPadMessageUtc).TotalMilliseconds < 250)
            {
                return;
            }

            lastPadMessage = message;
            lastPadMessageUtc = now;

            InvokeOnUi(delegate
            {
                var core = webView?.CoreWebView2;
                if (core == null || !gamepadPassthrough)
                {
                    return;
                }

                try { core.PostWebMessageAsString(message); } catch { }
                foreach (var frame in trackedFrames.ToList())
                {
                    try { frame.PostWebMessageAsString(message); } catch { }
                }
            });
        }

        private void Core_FrameCreated(object sender, CoreWebView2FrameCreatedEventArgs e)
        {
            var frame = e.Frame;
            if (frame == null)
            {
                return;
            }

            trackedFrames.Add(frame);
            frame.Destroyed += (s, args) => trackedFrames.Remove(frame);
        }

        private async void ToggleGameModeCore()
        {
            var core = webView?.CoreWebView2;
            if (core == null || viewMode != AnikiWebBrowserViewMode.Web)
            {
                return;
            }

            var on = !gamepadPassthrough;
            gamepadPassthrough = on;

            try
            {
                if (on)
                {
                    pointerController.SuspendInput();
                    gamepadPassScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(
                        "window.__anikiPadPass = true;");
                }
                else
                {
                    RemoveGamepadPassScript(core);
                    pointerController.ResumeInput(windowHost);
                }

                await ApplyPadPassToPageAsync(core, on, true);
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Game controller mode toggle failed.");
            }
        }

        private void RemoveGamepadPassScript(CoreWebView2 core)
        {
            if (gamepadPassScriptId != null)
            {
                try { core?.RemoveScriptToExecuteOnDocumentCreated(gamepadPassScriptId); } catch { }
                gamepadPassScriptId = null;
            }
        }

        private async Task ApplyPadPassToPageAsync(CoreWebView2 core, bool on, bool showToast)
        {
            var value = on ? "true" : "false";
            var js = "try { window.__anikiSetPadPass && window.__anikiSetPadPass(" + value + "); } catch (e) { }";
            try { await core.ExecuteScriptAsync(js); } catch { }

            foreach (var frame in trackedFrames.ToList())
            {
                try { await frame.ExecuteScriptAsync(js); } catch { }
            }

            if (showToast)
            {
                var text = on
                    ? "Game controller mode — hold L3 for cursor"
                    : "Cursor mode";
                var toast =
                    "(() => { try {" +
                    "const d = document.createElement('div');" +
                    "d.textContent = '" + text + "';" +
                    "d.style.cssText = 'position:fixed;top:28px;left:50%;transform:translateX(-50%);z-index:2147483647;" +
                    "background:rgba(22,20,30,.9);color:#fff;font:600 20px Segoe UI,sans-serif;padding:12px 24px;" +
                    "border-radius:12px;border:2px solid #7d5cc4;pointer-events:none;transition:opacity .4s';" +
                    "(document.fullscreenElement || document.documentElement).appendChild(d);" +
                    "setTimeout(() => { d.style.opacity = '0'; setTimeout(() => d.remove(), 500); }, 1800);" +
                    "} catch (e) { } })();";
                try { await core.ExecuteScriptAsync(toast); } catch { }
            }
        }

        private void ResetGameModeCore()
        {
            stickChordActive = false;
            if (!gamepadPassthrough)
            {
                return;
            }

            gamepadPassthrough = false;
            var core = webView?.CoreWebView2;
            RemoveGamepadPassScript(core);
            if (core != null)
            {
                var ignored = ApplyPadPassToPageAsync(core, false, false);
            }
        }

        // ---- Custom: page-driven smooth scrolling ----
        private volatile bool pointerOverFrame;
        private double lastPageScrollSent;

        private bool SendPageScroll(double speed)
        {
            var core = webView?.CoreWebView2;
            if (core == null || viewMode != AnikiWebBrowserViewMode.Web || pointerOverFrame)
            {
                if (lastPageScrollSent != 0)
                {
                    lastPageScrollSent = 0;
                    PostPageScroll(0);
                }

                return false;
            }

            if (speed == lastPageScrollSent ||
                (speed != 0 && lastPageScrollSent != 0 && Math.Abs(speed - lastPageScrollSent) < 0.015))
            {
                return true;
            }

            lastPageScrollSent = speed;
            PostPageScroll(speed);
            return true;
        }

        private void PostPageScroll(double speed)
        {
            var message = "aniki-scroll:" + speed.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
            InvokeOnUi(delegate
            {
                try { webView?.CoreWebView2?.PostWebMessageAsString(message); } catch { }
            });
        }

        // ---- Custom: cursor manager (custom cursors, hand over links, hide when idle) ----
        private const int CursorIdleHideMs = 5000;
        private DispatcherTimer cursorIdleTimer;
        private string pageCursorKind = "default";
        private bool cursorIdleHidden;
        private int lastCursorX = int.MinValue;
        private int lastCursorY = int.MinValue;
        private DateTime lastCursorMoveUtc = DateTime.UtcNow;
        private static Cursor customArrowCursor;
        private static Cursor customHandCursor;
        private static bool customCursorsLoaded;

        [StructLayout(LayoutKind.Sequential)]
        private struct CursorPoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll", EntryPoint = "GetCursorPos")]
        private static extern bool GetCursorPosForIdle(out CursorPoint point);

        private void LoadCustomCursors()
        {
            if (customCursorsLoaded)
            {
                return;
            }

            customCursorsLoaded = true;
            try
            {
                var dir = Path.Combine(
                    Path.GetDirectoryName(typeof(AnikiWebBrowserService).Assembly.Location) ?? string.Empty,
                    "Assets",
                    "BrowserCursors");
                var arrow = Path.Combine(dir, "arrow.cur");
                var hand = Path.Combine(dir, "hand.cur");
                if (File.Exists(arrow)) { customArrowCursor = LoadScaledCursor(arrow); }
                if (File.Exists(hand)) { customHandCursor = LoadScaledCursor(hand); }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][WebBrowser] Custom cursors could not be loaded.");
            }
        }

        private const double CustomCursorScale = 1.3;
        private const uint ImageCursor = 2;
        private const uint LoadFromFile = 0x0010;
        private const int SystemMetricCursorWidth = 13;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint load);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern bool DestroyCursor(IntPtr cursor);

        private sealed class OwnedCursorHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
        {
            public OwnedCursorHandle(IntPtr handle) : base(true)
            {
                SetHandle(handle);
            }

            protected override bool ReleaseHandle()
            {
                return DestroyCursor(handle);
            }
        }

        private static Cursor LoadScaledCursor(string path)
        {
            var baseSize = GetSystemMetrics(SystemMetricCursorWidth);
            if (baseSize <= 0)
            {
                baseSize = 32;
            }

            var size = (int)Math.Round(baseSize * CustomCursorScale);
            var handle = LoadImage(IntPtr.Zero, path, ImageCursor, size, size, LoadFromFile);
            if (handle == IntPtr.Zero)
            {
                return new Cursor(path);
            }

            return System.Windows.Interop.CursorInteropHelper.Create(new OwnedCursorHandle(handle));
        }

        private void StartCursorManager()
        {
            LoadCustomCursors();
            StopCursorManager();
            cursorIdleHidden = false;
            pageCursorKind = "default";
            lastCursorMoveUtc = DateTime.UtcNow;
            lastCursorX = int.MinValue;
            lastCursorY = int.MinValue;
            cursorIdleTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            cursorIdleTimer.Tick += CursorIdleTimer_Tick;
            cursorIdleTimer.Start();
            ApplyBrowserCursor();
        }

        private void StopCursorManager()
        {
            if (cursorIdleTimer != null)
            {
                cursorIdleTimer.Stop();
                cursorIdleTimer.Tick -= CursorIdleTimer_Tick;
                cursorIdleTimer = null;
            }

            cursorIdleHidden = false;
        }

        private void CursorIdleTimer_Tick(object sender, EventArgs e)
        {
            CursorPoint point;
            if (!GetCursorPosForIdle(out point))
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (point.X != lastCursorX || point.Y != lastCursorY)
            {
                lastCursorX = point.X;
                lastCursorY = point.Y;
                lastCursorMoveUtc = now;
                if (cursorIdleHidden)
                {
                    cursorIdleHidden = false;
                    ApplyBrowserCursor();
                }

                return;
            }

            if (!cursorIdleHidden && (now - lastCursorMoveUtc).TotalMilliseconds >= CursorIdleHideMs)
            {
                cursorIdleHidden = true;
                ApplyBrowserCursor();
            }
        }

        private void ApplyBrowserCursor()
        {
            var host = windowHost;
            if (host == null)
            {
                return;
            }

            Cursor target;
            if (cursorIdleHidden)
            {
                target = Cursors.None;
            }
            else if (viewMode == AnikiWebBrowserViewMode.Web && pageCursorKind == "pointer")
            {
                target = customHandCursor ?? Cursors.Hand;
            }
            else if (viewMode == AnikiWebBrowserViewMode.Web && pageCursorKind == "text")
            {
                target = Cursors.IBeam;
            }
            else
            {
                target = customArrowCursor ?? Cursors.Arrow;
            }

            if (!ReferenceEquals(host.Cursor, target))
            {
                host.Cursor = target;
            }
        }

        private const byte VirtualKeyReturn = 0x0D;
        private const uint KeyEventKeyUp = 0x0002;

        [DllImport("user32.dll")]
        private static extern void keybd_event(
            byte virtualKey,
            byte scanCode,
            uint flags,
            UIntPtr extraInfo);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }

    internal sealed class BrowserPointerController : IDisposable
    {
        private const int AxisDeadZone = 6500;
        private const double MaximumCursorPixelsPerFrame = 22.0;
        private const double WheelUnitsPerFrame = 88.0;
        private const double EdgeScrollZoneDip = 72.0;
        private const double StickScrollMaximumUnitsPerFrame = 80.0;
        private const double StickScrollPressEasing = 0.2;
        private const double StickScrollReleaseEasing = 0.12;
        private const double EdgeScrollMinimumUnitsPerFrame = 3.0;
        private const double EdgeScrollMaximumUnitsPerFrame = 20.0;
        private const double EdgeScrollVelocitySmoothing = 0.18;
        private const int WheelDelta = 120;

        private readonly ILogger logger;
        public Func<double, bool> PageScrollSink;
        private double bottomInsetDip;
        private readonly object stateLock = new object();
        private readonly Input[] inputBuffer = new Input[1];

        private Window hostWindow;
        private bool sessionActive;
        private bool inputSuspended;
        private bool leftButtonDown;
        private bool ignoreClickUntilReleased;
        private double wheelAccumulator;
        private double edgeScrollVelocity;
        private double edgeWheelRemainder;
        private bool cursorVisibilityHeld;
        private bool cursorWasVisibleBeforeSession = true;
        private int cursorVisibilityEnsureQueued;
        private Rect pointerBounds;
        private bool hasPointerBounds;
        private int edgeScrollZonePixels;
        private DateTime lastSendInputFailureLogUtc = DateTime.MinValue;

        public BrowserPointerController(ILogger logger, double bottomInsetDip)
        {
            this.logger = logger;
            this.bottomInsetDip = Math.Max(0, bottomInsetDip);
        }

        public void BeginSession(Window host)
        {
            lock (stateLock)
            {
                hostWindow = host;
                sessionActive = true;
                inputSuspended = false;
                leftButtonDown = false;
                ignoreClickUntilReleased = true;
                wheelAccumulator = 0;
                edgeScrollVelocity = 0;
                edgeWheelRemainder = 0;
                UpdatePointerBounds(hostWindow);
                AcquireVisibleCursor();
                LockCursorToPointerBounds();
            }

            CenterCursorInViewport(host);
        }

        public void ResumeInput(Window host)
        {
            lock (stateLock)
            {
                if (!sessionActive)
                {
                    return;
                }

                if (host != null)
                {
                    hostWindow = host;
                }

                inputSuspended = false;
                ignoreClickUntilReleased = true;
                wheelAccumulator = 0;
                edgeScrollVelocity = 0;
                edgeWheelRemainder = 0;
                UpdatePointerBounds(hostWindow);
                AcquireVisibleCursor();
                LockCursorToPointerBounds();
            }
        }

        public bool ResumeInputIfSuspended()
        {
            lock (stateLock)
            {
                if (!sessionActive || !inputSuspended)
                {
                    return false;
                }

                // This method can be called from the SDL polling thread, so do not read
                // WPF Window properties here. The pointer bounds are already maintained by
                // BeginSession/ResumeInput and the UI-thread size/location handlers.
                inputSuspended = false;
                ignoreClickUntilReleased = true;
                wheelAccumulator = 0;
                edgeScrollVelocity = 0;
                edgeWheelRemainder = 0;
                AcquireVisibleCursor();
                LockCursorToPointerBounds();
                return true;
            }
        }

        public void SetBottomInset(double value)
        {
            lock (stateLock)
            {
                bottomInsetDip = Math.Max(0, value);

                if (!sessionActive || inputSuspended)
                {
                    return;
                }

                UpdatePointerBounds(hostWindow);
                LockCursorToPointerBounds();
            }
        }

        public void UpdateBounds(Window host)
        {
            lock (stateLock)
            {
                if (!sessionActive || inputSuspended)
                {
                    return;
                }

                if (host != null)
                {
                    hostWindow = host;
                }

                UpdatePointerBounds(hostWindow);
                LockCursorToPointerBounds();
            }
        }

        public void ProcessInput(WebBrowserGamepadInputState state)
        {
            lock (stateLock)
            {
                if (!sessionActive || inputSuspended)
                {
                    return;
                }

                // Match Aniki Helper's global gamepad mouse controls:
                // right stick moves the pointer, left stick scrolls.
                // Custom: on web pages the LEFT stick moves the pointer and the right stick scrolls.
                var normalizedX = NormalizeAxis(state.LeftX);
                var normalizedY = NormalizeAxis(state.LeftY);
                var deltaX = CalculateCursorDelta(normalizedX);
                var deltaY = CalculateCursorDelta(normalizedY);

                // Custom: the stick only sets a target speed here; a dedicated high-rate
                // thread moves the cursor smoothly (sub-pixel, time-based, unaccelerated).
                moverStickX = normalizedX;
                moverStickY = normalizedY;
                if (deltaX != 0 || deltaY != 0)
                {
                    EnsureVisibleCursor();
                    EnsureCursorMover();
                    moverWake.Set();
                }

                if (ignoreClickUntilReleased)
                {
                    if (!state.LeftClick)
                    {
                        ignoreClickUntilReleased = false;
                    }
                }
                else
                {
                    UpdateLeftButton(state.LeftClick);
                }

                // Custom: smooth left-stick scrolling. Instead of whole 120-unit wheel
                // notches, send small high-resolution wheel deltas every frame with eased
                // acceleration and a short glide when the stick is released.
                wheelAccumulator = 0;
                var stickScrollDirection = -NormalizeAxis(state.RightY);
                var targetVelocity = 0.0;
                if (Math.Abs(stickScrollDirection) >= 0.01)
                {
                    targetVelocity = Math.Sign(stickScrollDirection) *
                                     Math.Pow(Math.Abs(stickScrollDirection), 1.6) *
                                     StickScrollMaximumUnitsPerFrame;
                }

                // Preferred path: the page animates the scroll itself every displayed frame.
                var sink = PageScrollSink;
                var pageSpeed = targetVelocity == 0 ? 0.0 : -targetVelocity / StickScrollMaximumUnitsPerFrame;
                if (sink != null && sink(pageSpeed))
                {
                    edgeScrollVelocity = 0;
                    edgeWheelRemainder = 0;
                    return;
                }

                var easing = targetVelocity == 0 ? StickScrollReleaseEasing : StickScrollPressEasing;
                edgeScrollVelocity += (targetVelocity - edgeScrollVelocity) * easing;

                if (targetVelocity == 0 && Math.Abs(edgeScrollVelocity) < 0.4)
                {
                    edgeScrollVelocity = 0;
                    edgeWheelRemainder = 0;
                }
                else
                {
                    edgeWheelRemainder += edgeScrollVelocity;
                    var wheelData = (int)Math.Truncate(edgeWheelRemainder);
                    if (wheelData != 0)
                    {
                        edgeWheelRemainder -= wheelData;
                        SendMouseInput(0, 0, wheelData, MouseEventWheel);
                    }
                }
            }
        }

        public void ProcessHomeInput(
            WebBrowserGamepadInputState state,
            bool pointerClickEnabled)
        {
            lock (stateLock)
            {
                if (!sessionActive || inputSuspended)
                {
                    return;
                }

                // The favorites home is a native WPF view. Use the same right-stick
                // pointer and native mouse click path as WebView2, but do not apply the
                // page scrolling logic because the left stick remains dedicated to
                // controller focus navigation on this screen.
                var normalizedX = NormalizeAxis(state.RightX);
                var normalizedY = NormalizeAxis(state.RightY);
                var deltaX = CalculateCursorDelta(normalizedX);
                var deltaY = CalculateCursorDelta(normalizedY);

                if (deltaX != 0 || deltaY != 0)
                {
                    EnsureVisibleCursor();
                    SendMouseInput(deltaX, deltaY, 0, MouseEventMove);
                }

                if (pointerClickEnabled)
                {
                    if (ignoreClickUntilReleased)
                    {
                        if (!state.LeftClick)
                        {
                            ignoreClickUntilReleased = false;
                        }
                    }
                    else
                    {
                        UpdateLeftButton(state.LeftClick);
                    }
                }
                else
                {
                    ReleaseLeftButton();
                    ignoreClickUntilReleased = state.LeftClick;
                }

                wheelAccumulator = 0;
                edgeScrollVelocity = 0;
                edgeWheelRemainder = 0;
            }
        }

        /// <summary>Right-click at the cursor (press and release), if the pointer is live.</summary>
        public void RightClick()
        {
            lock (stateLock)
            {
                if (!sessionActive || inputSuspended)
                {
                    return;
                }

                SendMouseInput(0, 0, 0, MouseEventRightDown);
                SendMouseInput(0, 0, 0, MouseEventRightUp);
            }
        }

        public void SuspendInput()
        {
            moverStickX = 0;
            moverStickY = 0;
            lock (stateLock)
            {
                if (!sessionActive)
                {
                    return;
                }

                ReleaseLeftButton();
                inputSuspended = true;
                ignoreClickUntilReleased = true;
                wheelAccumulator = 0;
                edgeScrollVelocity = 0;
                edgeWheelRemainder = 0;
                // Keep the cursor visibility owned by the browser session while a
                // temporary window (for example the virtual keyboard) has focus. Restoring
                // it here can fight with the keyboard and corrupt Win32's ShowCursor count.
                UnlockCursor();
            }
        }

        public void EndSession()
        {
            StopCursorMover();
            lock (stateLock)
            {
                ReleaseLeftButton();
                sessionActive = false;
                inputSuspended = false;
                ignoreClickUntilReleased = false;
                wheelAccumulator = 0;
                edgeScrollVelocity = 0;
                edgeWheelRemainder = 0;
                hostWindow = null;
                hasPointerBounds = false;
                edgeScrollZonePixels = 0;
                UnlockCursor();
                ReleaseVisibleCursor();
            }
        }

        private void UpdateLeftButton(bool pressed)
        {
            if (pressed == leftButtonDown)
            {
                return;
            }

            SendMouseInput(0, 0, 0, pressed ? MouseEventLeftDown : MouseEventLeftUp);
            leftButtonDown = pressed;
        }

        private void ReleaseLeftButton()
        {
            if (!leftButtonDown)
            {
                return;
            }

            SendMouseInput(0, 0, 0, MouseEventLeftUp);
            leftButtonDown = false;
        }

        private static double NormalizeAxis(short value)
        {
            var absolute = Math.Abs((int)value);
            if (absolute <= AxisDeadZone)
            {
                return 0;
            }

            var normalized = (absolute - AxisDeadZone) / (32767.0 - AxisDeadZone);
            normalized = Math.Max(0, Math.Min(1, normalized));
            return value < 0 ? -normalized : normalized;
        }

        // ---- Custom: high-rate cursor mover ----
        private const double CursorFramesPerSecond = 60.0;
        private volatile bool moverRunning;
        private double moverStickXValue;
        private double moverStickYValue;
        private Thread moverThread;
        private readonly AutoResetEvent moverWake = new AutoResetEvent(false);
        private readonly Input[] moverInputBuffer = new Input[1];

        private double moverStickX
        {
            get { return Volatile.Read(ref moverStickXValue); }
            set { Volatile.Write(ref moverStickXValue, value); }
        }

        private double moverStickY
        {
            get { return Volatile.Read(ref moverStickYValue); }
            set { Volatile.Write(ref moverStickYValue, value); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MoverPoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll", EntryPoint = "GetCursorPos")]
        private static extern bool MoverGetCursorPos(out MoverPoint point);

        [DllImport("user32.dll", EntryPoint = "GetSystemMetrics")]
        private static extern int MoverGetSystemMetrics(int index);

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint MoverTimeBeginPeriod(uint period);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint MoverTimeEndPeriod(uint period);

        private void EnsureCursorMover()
        {
            if (moverRunning)
            {
                return;
            }

            moverRunning = true;
            moverThread = new Thread(CursorMoverLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "AnikiBrowserCursorMover"
            };
            moverThread.Start();
        }

        private void StopCursorMover()
        {
            moverRunning = false;
            moverStickX = 0;
            moverStickY = 0;
            try { moverWake.Set(); } catch { }
        }

        private static double CursorSpeedPerSecond(double normalized)
        {
            if (Math.Abs(normalized) < double.Epsilon)
            {
                return 0;
            }

            var magnitude = Math.Abs(normalized);
            var perFrame = 1.0 + ((MaximumCursorPixelsPerFrame - 1.0) * Math.Pow(magnitude, 1.7));
            return (normalized < 0 ? -perFrame : perFrame) * CursorFramesPerSecond;
        }

        private void CursorMoverLoop()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var last = clock.Elapsed.TotalSeconds;
            double remX = 0, remY = 0;
            var timerRaised = false;

            try
            {
                while (moverRunning)
                {
                    var sx = moverStickX;
                    var sy = moverStickY;
                    if (sx == 0 && sy == 0)
                    {
                        remX = 0;
                        remY = 0;
                        if (timerRaised)
                        {
                            MoverTimeEndPeriod(1);
                            timerRaised = false;
                        }

                        moverWake.WaitOne(250);
                        last = clock.Elapsed.TotalSeconds;
                        continue;
                    }

                    if (!timerRaised)
                    {
                        MoverTimeBeginPeriod(1);
                        timerRaised = true;
                    }

                    var now = clock.Elapsed.TotalSeconds;
                    var dt = Math.Min(0.05, Math.Max(0, now - last));
                    last = now;

                    remX += CursorSpeedPerSecond(sx) * dt;
                    remY += CursorSpeedPerSecond(sy) * dt;
                    var moveX = (int)Math.Truncate(remX);
                    var moveY = (int)Math.Truncate(remY);
                    if (moveX != 0 || moveY != 0)
                    {
                        remX -= moveX;
                        remY -= moveY;
                        MoveCursorAbsoluteBy(moveX, moveY);
                    }

                    Thread.Sleep(4);
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Cursor mover stopped.");
            }
            finally
            {
                if (timerRaised)
                {
                    MoverTimeEndPeriod(1);
                }

                moverRunning = false;
            }
        }

        private void MoveCursorAbsoluteBy(int dx, int dy)
        {
            MoverPoint point;
            if (!MoverGetCursorPos(out point))
            {
                return;
            }

            var vx = MoverGetSystemMetrics(76);
            var vy = MoverGetSystemMetrics(77);
            var vw = Math.Max(2, MoverGetSystemMetrics(78));
            var vh = Math.Max(2, MoverGetSystemMetrics(79));
            var x = Math.Max(vx, Math.Min(vx + vw - 1, point.X + dx));
            var y = Math.Max(vy, Math.Min(vy + vh - 1, point.Y + dy));

            moverInputBuffer[0] = new Input
            {
                Type = InputMouse,
                MouseInput = new MouseInput
                {
                    Dx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1)),
                    Dy = (int)Math.Round((y - vy) * 65535.0 / (vh - 1)),
                    MouseData = 0,
                    Flags = MouseEventMove | 0x8000u | 0x4000u, // ABSOLUTE | VIRTUALDESK
                    Time = 0,
                    ExtraInfo = UIntPtr.Zero
                }
            };

            try { SendInput(1, moverInputBuffer, Marshal.SizeOf(typeof(Input))); } catch { }
        }

        private static int CalculateCursorDelta(double normalized)
        {
            if (Math.Abs(normalized) < double.Epsilon)
            {
                return 0;
            }

            var magnitude = Math.Abs(normalized);
            var accelerated = 1.0 +
                              ((MaximumCursorPixelsPerFrame - 1.0) * Math.Pow(magnitude, 1.7));
            return (int)Math.Round(normalized < 0 ? -accelerated : accelerated);
        }

        private double GetEdgeScrollDirection()
        {
            // Custom: edge auto-scroll (cursor near top/bottom of screen) disabled.
            return 0;

            if (!hasPointerBounds || edgeScrollZonePixels <= 0)
            {
                return 0;
            }

            NativePoint cursorPoint;
            if (!GetCursorPos(out cursorPoint))
            {
                return 0;
            }

            if (cursorPoint.X < pointerBounds.Left || cursorPoint.X >= pointerBounds.Right ||
                cursorPoint.Y < pointerBounds.Top || cursorPoint.Y >= pointerBounds.Bottom)
            {
                return 0;
            }

            var topEdgeLimit = pointerBounds.Top + edgeScrollZonePixels;
            if (cursorPoint.Y <= topEdgeLimit)
            {
                return Clamp01((topEdgeLimit - cursorPoint.Y) /
                               (double)edgeScrollZonePixels);
            }

            var bottomEdgeLimit = pointerBounds.Bottom - edgeScrollZonePixels;
            if (cursorPoint.Y >= bottomEdgeLimit)
            {
                return -Clamp01((cursorPoint.Y - bottomEdgeLimit) /
                                (double)edgeScrollZonePixels);
            }

            return 0;
        }

        private static double Clamp01(double value)
        {
            return Math.Max(0, Math.Min(1, value));
        }

        private void UpdatePointerBounds(Window host)
        {
            hasPointerBounds = false;
            edgeScrollZonePixels = 0;

            try
            {
                if (host == null || !host.IsVisible)
                {
                    return;
                }

                var topLeft = host.PointToScreen(new Point(0, 0));
                var scaleX = 1.0;
                var scaleY = 1.0;
                var source = PresentationSource.FromVisual(host);
                var compositionTarget = source == null ? null : source.CompositionTarget;
                if (compositionTarget != null)
                {
                    var transformToDevice = compositionTarget.TransformToDevice;
                    scaleX = transformToDevice.M11;
                    scaleY = transformToDevice.M22;
                }

                var widthPixels = Math.Max(
                    1,
                    (int)Math.Round(host.ActualWidth * scaleX));
                var heightPixels = Math.Max(
                    1,
                    (int)Math.Round(host.ActualHeight * scaleY));
                var footerInsetPixels = Math.Max(
                    0,
                    (int)Math.Round(bottomInsetDip * scaleY));

                var left = (int)Math.Round(topLeft.X);
                var top = (int)Math.Round(topLeft.Y);
                var right = left + widthPixels;
                var bottom = top + Math.Max(1, heightPixels - footerInsetPixels);

                if (right <= left || bottom <= top)
                {
                    return;
                }

                pointerBounds = new Rect
                {
                    Left = left,
                    Top = top,
                    Right = right,
                    Bottom = bottom
                };
                edgeScrollZonePixels = Math.Max(
                    20,
                    (int)Math.Round(EdgeScrollZoneDip * scaleY));
                hasPointerBounds = true;
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, 
                    ex,
                    "[AnikiHelper][WebBrowser] Failed to update browser pointer bounds.");

                try
                {
                    var handle = host == null
                        ? IntPtr.Zero
                        : new WindowInteropHelper(host).Handle;
                    Rect fallbackBounds;
                    if (handle != IntPtr.Zero &&
                        GetWindowRect(handle, out fallbackBounds))
                    {
                        fallbackBounds.Bottom = Math.Max(
                            fallbackBounds.Top + 1,
                            fallbackBounds.Bottom - (int)Math.Round(bottomInsetDip));

                        pointerBounds = fallbackBounds;
                        edgeScrollZonePixels = Math.Max(
                            20,
                            (int)Math.Round(EdgeScrollZoneDip));
                        hasPointerBounds = true;
                    }
                }
                catch
                {
                }
            }
        }

        private void MoveCursor(int deltaX, int deltaY)
        {
            try
            {
                NativePoint cursorPoint;
                if (!GetCursorPos(out cursorPoint))
                {
                    return;
                }

                var nextX = cursorPoint.X + deltaX;
                var nextY = cursorPoint.Y + deltaY;

                var host = hostWindow;
                var handle = host == null ? IntPtr.Zero : new WindowInteropHelper(host).Handle;
                Rect bounds;
                if (handle != IntPtr.Zero && GetWindowRect(handle, out bounds))
                {
                    nextX = Math.Max(bounds.Left + 1, Math.Min(bounds.Right - 2, nextX));
                    nextY = Math.Max(bounds.Top + 1, Math.Min(bounds.Bottom - 2, nextY));
                }

                if (!SetCursorPos(nextX, nextY) &&
                    (DateTime.UtcNow - lastSendInputFailureLogUtc).TotalSeconds >= 5)
                {
                    lastSendInputFailureLogUtc = DateTime.UtcNow;
                    global::AnikiHelper.AnikiLog.Debug(logger, 
                        "[AnikiHelper][WebBrowser] SetCursorPos failed. Win32Error=" +
                        Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Cursor movement failed.");
            }
        }

        private void EnsureVisibleCursor()
        {
            if (IsNativeCursorVisible())
            {
                return;
            }

            // Controller polling may run outside the WPF UI thread. ShowCursor uses an
            // internal display count, so keep every visibility change on the browser
            // window's dispatcher thread instead of mixing it with keyboard focus changes.
            var dispatcher = hostWindow?.Dispatcher ?? Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (Interlocked.Exchange(ref cursorVisibilityEnsureQueued, 1) != 0)
            {
                return;
            }

            try
            {
                dispatcher.BeginInvoke(new Action(delegate
                {
                    Interlocked.Exchange(ref cursorVisibilityEnsureQueued, 0);

                    lock (stateLock)
                    {
                        if (!sessionActive)
                        {
                            return;
                        }

                        EnsureNativeCursorVisible();
                    }
                }), DispatcherPriority.Input);
            }
            catch
            {
                Interlocked.Exchange(ref cursorVisibilityEnsureQueued, 0);
            }
        }

        private void AcquireVisibleCursor()
        {
            if (!cursorVisibilityHeld)
            {
                cursorWasVisibleBeforeSession = IsNativeCursorVisible();
                cursorVisibilityHeld = true;
            }

            EnsureNativeCursorVisible();
        }

        private void ReleaseVisibleCursor()
        {
            if (!cursorVisibilityHeld)
            {
                return;
            }

            var restoreVisible = cursorWasVisibleBeforeSession;
            cursorVisibilityHeld = false;
            cursorWasVisibleBeforeSession = true;
            Interlocked.Exchange(ref cursorVisibilityEnsureQueued, 0);

            try
            {
                // Restore the actual state observed before the browser opened instead of
                // undoing a saved number of ShowCursor calls. The virtual keyboard and
                // Playnite may both change the display count while the browser is open.
                if (restoreVisible)
                {
                    EnsureNativeCursorVisible();
                }
                else
                {
                    EnsureNativeCursorHidden();
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] Failed to restore cursor visibility.");
            }
        }

        private static bool IsNativeCursorVisible()
        {
            try
            {
                var info = new CursorInfo
                {
                    Size = Marshal.SizeOf(typeof(CursorInfo))
                };

                // If Windows cannot report the state, assume visible. This is the safer
                // fallback because it prevents the browser from hiding a user's cursor.
                return !GetCursorInfo(ref info) || (info.Flags & CursorShowing) != 0;
            }
            catch
            {
                return true;
            }
        }

        private static void EnsureNativeCursorVisible()
        {
            for (var attempt = 0; attempt < 16 && !IsNativeCursorVisible(); attempt++)
            {
                ShowCursor(true);
            }
        }

        private static void EnsureNativeCursorHidden()
        {
            for (var attempt = 0; attempt < 16 && IsNativeCursorVisible(); attempt++)
            {
                ShowCursor(false);
            }
        }

        private void SendMouseInput(int dx, int dy, int mouseData, uint flags)
        {
            inputBuffer[0] = new Input
            {
                Type = InputMouse,
                MouseInput = new MouseInput
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = mouseData,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = UIntPtr.Zero
                }
            };

            try
            {
                var sent = SendInput(1, inputBuffer, Marshal.SizeOf(typeof(Input)));
                if (sent == 0 &&
                    (DateTime.UtcNow - lastSendInputFailureLogUtc).TotalSeconds >= 5)
                {
                    lastSendInputFailureLogUtc = DateTime.UtcNow;
                    global::AnikiHelper.AnikiLog.Debug(logger, 
                        "[AnikiHelper][WebBrowser] SendInput failed. Win32Error=" +
                        Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][WebBrowser] SendInput threw an exception.");
            }
        }

        private void CenterCursorInViewport(Window host)
        {
            try
            {
                if (hasPointerBounds)
                {
                    var centerX = pointerBounds.Left +
                                  ((pointerBounds.Right - pointerBounds.Left) / 2);
                    var centerY = pointerBounds.Top +
                                  ((pointerBounds.Bottom - pointerBounds.Top) / 2);
                    SetCursorPos(centerX, centerY);
                    return;
                }

                if (host == null)
                {
                    return;
                }

                var point = host.PointToScreen(
                    new Point(host.ActualWidth / 2.0, host.ActualHeight / 2.0));
                SetCursorPos((int)Math.Round(point.X), (int)Math.Round(point.Y));
            }
            catch
            {
            }
        }

        private void LockCursorToPointerBounds()
        {
            try
            {
                if (hasPointerBounds)
                {
                    var bounds = pointerBounds;
                    ClipCursor(ref bounds);
                    return;
                }

                var host = hostWindow;
                if (host == null || !host.IsVisible)
                {
                    return;
                }

                var handle = new WindowInteropHelper(host).Handle;
                Rect windowRect;
                if (handle != IntPtr.Zero && GetWindowRect(handle, out windowRect))
                {
                    ClipCursor(ref windowRect);
                }
            }
            catch
            {
            }
        }

        private static void UnlockCursor()
        {
            try
            {
                ClipCursor(IntPtr.Zero);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            StopCursorMover();
            EndSession();
        }

        private const uint InputMouse = 0;
        private const uint MouseEventMove = 0x0001;
        private const int CursorShowing = 0x00000001;
        private const uint MouseEventLeftDown = 0x0002;
        private const uint MouseEventLeftUp = 0x0004;
        private const uint MouseEventRightDown = 0x0008;
        private const uint MouseEventRightUp = 0x0010;
        private const uint MouseEventWheel = 0x0800;

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public MouseInput MouseInput;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx;
            public int Dy;
            public int MouseData;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CursorInfo
        {
            public int Size;
            public int Flags;
            public IntPtr CursorHandle;
            public NativePoint ScreenPosition;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint numberOfInputs, Input[] inputs, int sizeOfInputStructure);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetCursorInfo(ref CursorInfo cursorInfo);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        [DllImport("user32.dll")]
        private static extern int ShowCursor(bool show);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

        [DllImport("user32.dll")]
        private static extern bool ClipCursor(ref Rect rect);

        [DllImport("user32.dll")]
        private static extern bool ClipCursor(IntPtr rect);
    }
}
