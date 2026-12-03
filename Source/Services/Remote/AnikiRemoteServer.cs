using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AnikiHelper.Services.Remote
{
    /// <summary>What the phone remote can ask Aniki Helper to do. Every hook runs on the UI thread.</summary>
    internal sealed class RemoteHooks
    {
        public Action<string, bool> Button;          // "up", "ok", "back", "select", "menu", "guide", ... pressed/released
        public Func<JObject> Status;                 // running game, last played, overlay open
        public Func<Task<JObject>> Music;            // Spotify's currently-playing answer (or null)
        public Func<string, Task> Spotify;           // "toggle", "next", "prev", ...
        public Func<JObject> Library;                // {games: [{id, name, installed, last, fav}], filters: [{id, name, ids}]}
        public Func<Guid, string> CoverPath;         // full path of a game's cover image
        public Action<Guid> Launch;
        public Action Quit;
        public Func<JObject> Context;                 // {c: "hub"|"game"|"browser"|"desktop", label}
        public Func<string, JObject, Task<JObject>> Command; // game details / editing (RemoteGameEditor); UI thread
    }

    /// <summary>
    /// The Aniki Remote phone app talks to this. One JSON object per line over TCP on the home
    /// network (port 47321); phones find the PC with a UDP broadcast on 47320. A phone pairs once
    /// with a 4-digit code shown on the TV and then sends the token it was given on every connect.
    /// </summary>
    internal sealed class AnikiRemoteServer : IDisposable
    {
        public const int TcpPort = 47321;
        public const int DiscoveryPort = 47320;
        private const string DiscoverRequest = "ANIKI_REMOTE_DISCOVER";
        private const int ProtocolVersion = 1;

        private readonly ILogger logger;
        private readonly RemoteHooks hooks;
        private readonly string tokensPath;
        private readonly CancellationTokenSource cancel = new CancellationTokenSource();
        private readonly object tokensLock = new object();
        private readonly Dictionary<string, string> tokens = new Dictionary<string, string>(); // token -> device name
        private TcpListener listener;
        private UdpClient discovery;

        // Pairing: one code at a time, valid for 2 minutes, 5 tries.
        private readonly object pairLock = new object();
        private string pairCode;
        private DateTime pairExpiresUtc;
        private int pairTries;
        private Window pairWindow;

        // Phones that asked to be told when the PC's context changes (live widget).
        private readonly List<Session> watchers = new List<Session>();
        private DispatcherTimer contextTimer;
        private string lastContext;

        public AnikiRemoteServer(ILogger logger, string dataDirectory, RemoteHooks hooks)
        {
            this.logger = logger;
            this.hooks = hooks;
            tokensPath = Path.Combine(dataDirectory, "paired_phones.json");
            LoadTokens();
        }

        private static Dispatcher Ui => Application.Current?.Dispatcher;

        public void Start()
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, TcpPort);
                listener.Start();
                Task.Run(() => AcceptLoop());
                logger?.Info($"[AnikiHelper][Remote] Listening for the phone remote on port {TcpPort}.");
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Remote] Couldn't start the remote server.");
                return;
            }

            try
            {
                discovery = new UdpClient();
                discovery.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                discovery.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                Task.Run(() => DiscoveryLoop());
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Remote] Phone discovery is off (the app can still connect by IP).");
            }
        }

        public void Dispose()
        {
            cancel.Cancel();
            try { listener?.Stop(); } catch { }
            try { discovery?.Close(); } catch { }
            try { Ui?.BeginInvoke(new Action(ClosePairWindow)); } catch { }
        }

        // ======================= discovery =======================

        private async Task DiscoveryLoop()
        {
            while (!cancel.IsCancellationRequested)
            {
                try
                {
                    var request = await discovery.ReceiveAsync();
                    var text = Encoding.UTF8.GetString(request.Buffer).Trim();
                    if (!text.StartsWith(DiscoverRequest, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var reply = new JObject
                    {
                        ["app"] = "aniki",
                        ["name"] = Environment.MachineName,
                        ["port"] = TcpPort,
                        ["v"] = ProtocolVersion
                    };
                    var bytes = Encoding.UTF8.GetBytes(reply.ToString(Formatting.None));
                    await discovery.SendAsync(bytes, bytes.Length, request.RemoteEndPoint);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (cancel.IsCancellationRequested)
                    {
                        return;
                    }

                    global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][Remote] Discovery request failed.");
                    await Task.Delay(200);
                }
            }
        }

        // ======================= connections =======================

        private async Task AcceptLoop()
        {
            while (!cancel.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (cancel.IsCancellationRequested)
                    {
                        return;
                    }

                    logger?.Warn(ex, "[AnikiHelper][Remote] Accept failed.");
                    await Task.Delay(500);
                    continue;
                }

                var thread = new Thread(() => Serve(client)) { IsBackground = true, Name = "AnikiRemoteClient" };
                thread.Start();
            }
        }

        private sealed class Session
        {
            public bool Watching;
            public TcpClient Client;
            public StreamWriter Writer;
            public readonly object WriteLock = new object();
            public bool Authorized;
            public string Device = "phone";
            public readonly HashSet<string> Held = new HashSet<string>();
        }

        private void Serve(TcpClient client)
        {
            var session = new Session { Client = client };
            try
            {
                client.NoDelay = true;
                using (client)
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
                {
                    session.Writer = writer;
                    string line;
                    while (!cancel.IsCancellationRequested && (line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0)
                        {
                            continue;
                        }

                        // Big enough for a photo uploaded from the phone (base64), small enough to be sane.
                        if (line.Length > 40 * 1024 * 1024)
                        {
                            break;
                        }

                        JObject message;
                        try
                        {
                            message = JObject.Parse(line);
                        }
                        catch
                        {
                            Send(session, new JObject { ["t"] = "error", ["error"] = "bad message" });
                            continue;
                        }

                        Handle(session, message);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                global::AnikiHelper.AnikiLog.Debug(logger, ex, "[AnikiHelper][Remote] Connection ended with an error.");
            }
            finally
            {
                lock (watchers)
                {
                    watchers.Remove(session);
                }

                // A dropped connection must not leave a button held down.
                if (session.Held.Count > 0)
                {
                    var held = session.Held.ToList();
                    session.Held.Clear();
                    OnUi(() =>
                    {
                        foreach (var b in held)
                        {
                            hooks.Button?.Invoke(b, false);
                        }
                    });
                }
            }
        }

        private void Send(Session session, JObject message)
        {
            try
            {
                var text = message.ToString(Formatting.None);
                lock (session.WriteLock)
                {
                    session.Writer?.WriteLine(text);
                }
            }
            catch
            {
                try { session.Client?.Close(); } catch { }
            }
        }

        private void Handle(Session session, JObject m)
        {
            var type = (string)m["t"] ?? string.Empty;
            var rid = m["rid"];
            Action<JObject> reply = r =>
            {
                if (rid != null)
                {
                    r["rid"] = rid;
                }

                Send(session, r);
            };

            switch (type)
            {
                case "hello":
                    {
                        var token = (string)m["token"] ?? string.Empty;
                        string device;
                        lock (tokensLock)
                        {
                            session.Authorized = tokens.TryGetValue(token, out device);
                        }

                        if (session.Authorized)
                        {
                            session.Device = device;
                        }

                        reply(new JObject
                        {
                            ["t"] = "hello",
                            ["ok"] = session.Authorized,
                            ["name"] = Environment.MachineName,
                            ["mac"] = MacFor(session.Client),
                            ["v"] = ProtocolVersion,
                            ["error"] = session.Authorized ? null : "unpaired"
                        });
                        return;
                    }

                case "pairStart":
                    StartPairing((string)m["device"]);
                    reply(new JObject { ["t"] = "pairStart", ["ok"] = true });
                    return;

                case "pair":
                    {
                        var device = ((string)m["device"] ?? "phone").Trim();
                        var token = TryPair((string)m["code"], device);
                        if (token == null)
                        {
                            reply(new JObject { ["t"] = "paired", ["ok"] = false, ["error"] = "wrong code" });
                            return;
                        }

                        session.Authorized = true;
                        session.Device = device;
                        reply(new JObject
                        {
                            ["t"] = "paired",
                            ["ok"] = true,
                            ["token"] = token,
                            ["name"] = Environment.MachineName,
                            ["mac"] = MacFor(session.Client)
                        });
                        return;
                    }

                case "ping":
                    reply(new JObject { ["t"] = "pong" });
                    return;
            }

            if (!session.Authorized)
            {
                reply(new JObject { ["t"] = "error", ["error"] = "unpaired" });
                return;
            }

            switch (type)
            {
                case "btn":
                    {
                        var name = ((string)m["b"] ?? string.Empty).ToLowerInvariant();
                        var state = ((string)m["s"] ?? "tap").ToLowerInvariant();
                        if (state == "down")
                        {
                            session.Held.Add(name);
                            OnUi(() => hooks.Button?.Invoke(name, true));
                        }
                        else if (state == "up")
                        {
                            session.Held.Remove(name);
                            OnUi(() => hooks.Button?.Invoke(name, false));
                        }
                        else
                        {
                            OnUi(() => hooks.Button?.Invoke(name, true));
                            Thread.Sleep(45);
                            OnUi(() => hooks.Button?.Invoke(name, false));
                        }

                        return;
                    }

                case "text":
                    {
                        var text = (string)m["s"] ?? string.Empty;
                        if (text.Length > 2000)
                        {
                            text = text.Substring(0, 2000);
                        }

                        RemoteInput.Text(text);
                        return;
                    }

                case "key":
                    {
                        ushort vk;
                        switch (((string)m["k"] ?? string.Empty).ToLowerInvariant())
                        {
                            case "enter": vk = RemoteInput.VK_RETURN; break;
                            case "backspace": vk = RemoteInput.VK_BACK; break;
                            case "escape": vk = RemoteInput.VK_ESCAPE; break;
                            case "tab": vk = RemoteInput.VK_TAB; break;
                            case "space": vk = RemoteInput.VK_SPACE; break;
                            case "delete": vk = RemoteInput.VK_DELETE; break;
                            default: return;
                        }

                        RemoteInput.Tap(vk);
                        return;
                    }

                case "mouse":
                    RemoteInput.MouseMove(Clamp((int?)m["dx"] ?? 0), Clamp((int?)m["dy"] ?? 0));
                    return;

                case "click":
                    {
                        var right = string.Equals((string)m["b"], "right", StringComparison.OrdinalIgnoreCase);
                        var state = ((string)m["s"] ?? "tap").ToLowerInvariant();
                        if (state == "down" || state == "up")
                        {
                            RemoteInput.MouseButton(right, state == "down");
                        }
                        else
                        {
                            RemoteInput.Click(right);
                        }

                        return;
                    }

                case "scroll":
                    RemoteInput.Scroll(Clamp((int?)m["dy"] ?? 0), Clamp((int?)m["dx"] ?? 0));
                    return;

                case "spotify":
                    {
                        var action = (string)m["a"] ?? "toggle";
                        OnUiAsync(async () =>
                        {
                            if (hooks.Spotify != null)
                            {
                                await hooks.Spotify(action);
                            }

                            reply(new JObject { ["t"] = "spotify", ["ok"] = true });
                        });
                        return;
                    }

                case "status":
                    OnUiAsync(async () =>
                    {
                        var status = hooks.Status?.Invoke() ?? new JObject();
                        status["t"] = "status";
                        try
                        {
                            var music = hooks.Music != null ? await hooks.Music() : null;
                            status["music"] = MusicSummary(music);
                        }
                        catch
                        {
                            status["music"] = null;
                        }

                        reply(status);
                    });
                    return;

                case "library":
                    OnUi(() =>
                    {
                        var library = hooks.Library?.Invoke() ?? new JObject { ["games"] = new JArray() };
                        library["t"] = "library";
                        reply(library);
                    });
                    return;

                case "cover":
                    {
                        Guid id;
                        if (!Guid.TryParse((string)m["id"], out id))
                        {
                            return;
                        }

                        var size = Math.Max(64, Math.Min(600, (int?)m["w"] ?? 240));
                        string path = null;
                        OnUi(() => path = hooks.CoverPath?.Invoke(id));
                        var image = Thumbnail(path, size);
                        reply(new JObject { ["t"] = "cover", ["id"] = id.ToString(), ["img"] = image });
                        return;
                    }

                case "launch":
                    {
                        Guid id;
                        if (Guid.TryParse((string)m["id"], out id))
                        {
                            OnUi(() => hooks.Launch?.Invoke(id));
                        }

                        reply(new JObject { ["t"] = "launch", ["ok"] = true });
                        return;
                    }

                case "quit":
                    OnUi(() => hooks.Quit?.Invoke());
                    reply(new JObject { ["t"] = "quit", ["ok"] = true });
                    return;

                case "watch":
                    {
                        lock (watchers)
                        {
                            if (!session.Watching)
                            {
                                session.Watching = true;
                                watchers.Add(session);
                            }
                        }

                        JObject current = null;
                        OnUi(() =>
                        {
                            EnsureContextTimer();
                            current = hooks.Context?.Invoke();
                        });
                        if (current != null)
                        {
                            current["t"] = "context";
                            reply(current);
                        }

                        return;
                    }

                case "unpair":
                    lock (tokensLock)
                    {
                        tokens.Remove((string)m["token"] ?? string.Empty);
                        SaveTokens();
                    }

                    reply(new JObject { ["t"] = "unpair", ["ok"] = true });
                    return;

                default:
                    if (hooks.Command == null)
                    {
                        reply(new JObject { ["t"] = "error", ["error"] = "unknown command " + type });
                        return;
                    }

                    OnUiAsync(async () =>
                    {
                        JObject result;
                        try
                        {
                            result = await hooks.Command(type, m);
                        }
                        catch (Exception ex)
                        {
                            logger?.Warn(ex, "[AnikiHelper][Remote] '" + type + "' failed.");
                            result = new JObject { ["t"] = type, ["ok"] = false, ["error"] = ex.Message };
                        }

                        reply(result ?? new JObject { ["t"] = "error", ["error"] = "unknown command " + type });
                    });
                    return;
            }
        }

        private static int Clamp(int value)
        {
            return Math.Max(-4000, Math.Min(4000, value));
        }

        private static JObject MusicSummary(JObject body)
        {
            var item = body?["item"] as JObject;
            if (item == null)
            {
                return null;
            }

            var artists = item["artists"] as JArray;
            var images = (item["album"]?["images"] ?? item["images"]) as JArray;
            var art = images?
                .OfType<JObject>()
                .OrderBy(i => Math.Abs(((int?)i["width"] ?? 300) - 300))
                .Select(i => (string)i["url"])
                .FirstOrDefault();
            return new JObject
            {
                ["title"] = (string)item["name"] ?? string.Empty,
                ["artist"] = artists != null
                    ? string.Join(", ", artists.Select(a => (string)a["name"]).Where(n => !string.IsNullOrEmpty(n)))
                    : (string)item["show"]?["name"] ?? string.Empty,
                ["art"] = art,
                ["playing"] = (bool?)body["is_playing"] ?? false,
                ["progress"] = (double?)body["progress_ms"] ?? 0,
                ["duration"] = (double?)item["duration_ms"] ?? 0
            };
        }

        internal static string Thumbnail(string path, int width)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return null;
            }

            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.UriSource = new Uri(path, UriKind.Absolute);
                bitmap.DecodePixelWidth = width;
                bitmap.EndInit();
                bitmap.Freeze();

                var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var ms = new MemoryStream())
                {
                    encoder.Save(ms);
                    return Convert.ToBase64String(ms.ToArray());
                }
            }
            catch
            {
                return null;
            }
        }

        private static string MacFor(TcpClient client)
        {
            try
            {
                var local = (client?.Client?.LocalEndPoint as IPEndPoint)?.Address;
                if (local != null && local.IsIPv4MappedToIPv6)
                {
                    local = local.MapToIPv4();
                }

                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }

                    var matches = nic.GetIPProperties().UnicastAddresses.Any(a => local != null && a.Address.Equals(local));
                    if (!matches)
                    {
                        continue;
                    }

                    var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                    if (bytes.Length == 6)
                    {
                        return string.Join(":", bytes.Select(b => b.ToString("X2")));
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        // ======================= pairing =======================

        private void StartPairing(string device)
        {
            string code;
            lock (pairLock)
            {
                if (pairCode == null || DateTime.UtcNow > pairExpiresUtc)
                {
                    pairCode = RandomCode();
                    pairTries = 0;
                }

                pairExpiresUtc = DateTime.UtcNow.AddMinutes(2);
                code = pairCode;
            }

            logger?.Info($"[AnikiHelper][Remote] Pairing requested by '{device}'. The code is on screen.");
            OnUi(() => ShowPairWindow(code, device));
        }

        private string TryPair(string code, string device)
        {
            lock (pairLock)
            {
                if (pairCode == null || DateTime.UtcNow > pairExpiresUtc)
                {
                    return null;
                }

                if (!string.Equals((code ?? string.Empty).Trim(), pairCode, StringComparison.Ordinal))
                {
                    pairTries++;
                    if (pairTries >= 5)
                    {
                        pairCode = null;
                        OnUi(ClosePairWindow);
                    }

                    return null;
                }

                pairCode = null;
            }

            var token = RandomToken();
            lock (tokensLock)
            {
                tokens[token] = string.IsNullOrWhiteSpace(device) ? "phone" : device;
                SaveTokens();
            }

            logger?.Info($"[AnikiHelper][Remote] Paired with '{device}'.");
            OnUi(ClosePairWindow);
            return token;
        }

        private static string RandomCode()
        {
            var bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            return (BitConverter.ToUInt32(bytes, 0) % 10000).ToString("D4");
        }

        private static string RandomToken()
        {
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            return string.Concat(bytes.Select(b => b.ToString("x2")));
        }

        private void ShowPairWindow(string code, string device)
        {
            ClosePairWindow();

            var panel = new StackPanel { Margin = new Thickness(40, 28, 40, 32) };
            panel.Children.Add(new TextBlock
            {
                Text = "Pair Aniki Remote",
                FontSize = 26,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            panel.Children.Add(new TextBlock
            {
                Text = "Enter this code on " + (string.IsNullOrWhiteSpace(device) ? "your phone" : device),
                FontSize = 18,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC8)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 14)
            });
            panel.Children.Add(new TextBlock
            {
                Text = string.Join("  ", code.ToCharArray()),
                FontSize = 72,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x16, 0x16, 0x22)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(18),
                    Child = panel
                }
            };
            pairWindow = window;
            window.Show();

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (pairWindow == window)
                {
                    ClosePairWindow();
                }
            };
            timer.Start();
        }

        private void ClosePairWindow()
        {
            var window = pairWindow;
            pairWindow = null;
            try { window?.Close(); } catch { }
        }

        private void LoadTokens()
        {
            try
            {
                if (!File.Exists(tokensPath))
                {
                    return;
                }

                var o = JObject.Parse(File.ReadAllText(tokensPath));
                foreach (var p in (o["phones"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var token = (string)p["token"];
                    if (!string.IsNullOrEmpty(token))
                    {
                        tokens[token] = (string)p["device"] ?? "phone";
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Remote] Couldn't read the paired phones list.");
            }
        }

        private void SaveTokens()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(tokensPath));
                var o = new JObject
                {
                    ["phones"] = new JArray(tokens.Select(t => new JObject { ["token"] = t.Key, ["device"] = t.Value }))
                };
                File.WriteAllText(tokensPath, o.ToString(Formatting.Indented));
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Remote] Couldn't save the paired phones list.");
            }
        }

        // ======================= live context =======================

        /// <summary>UI thread. Checks what's in front every 400 ms while a phone is watching.</summary>
        private void EnsureContextTimer()
        {
            if (contextTimer != null)
            {
                return;
            }

            contextTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
            contextTimer.Tick += (s, e) =>
            {
                List<Session> targets;
                lock (watchers)
                {
                    targets = watchers.ToList();
                }

                if (targets.Count == 0 || cancel.IsCancellationRequested)
                {
                    contextTimer.Stop();
                    contextTimer = null;
                    lastContext = null;
                    return;
                }

                JObject context;
                try
                {
                    context = hooks.Context?.Invoke();
                }
                catch
                {
                    return;
                }

                if (context == null)
                {
                    return;
                }

                var key = context.ToString(Formatting.None);
                if (key == lastContext)
                {
                    return;
                }

                lastContext = key;
                context["t"] = "context";
                Task.Run(() =>
                {
                    foreach (var session in targets)
                    {
                        Send(session, context);
                    }
                });
            };
            contextTimer.Start();
        }

        // ======================= threading =======================

        private void OnUi(Action action)
        {
            var ui = Ui;
            if (ui == null || ui.HasShutdownStarted)
            {
                return;
            }

            try
            {
                if (ui.CheckAccess())
                {
                    action();
                }
                else
                {
                    ui.Invoke(action);
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Remote] Command failed.");
            }
        }

        private void OnUiAsync(Func<Task> action)
        {
            var ui = Ui;
            if (ui == null || ui.HasShutdownStarted)
            {
                return;
            }

            ui.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    logger?.Warn(ex, "[AnikiHelper][Remote] Command failed.");
                }
            }));
        }
    }
}
