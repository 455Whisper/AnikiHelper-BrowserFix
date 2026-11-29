using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK;

namespace AnikiHelper.Services.WebBrowser
{
    /// <summary>
    /// Makes Playnite show up as a "YouTube on TV" device in the phone's cast list (DIAL over SSDP,
    /// the same discovery smart TVs use). When the phone casts, the YouTube TV web app is opened in
    /// the built-in browser with the phone's pairing details, and YouTube handles playback and
    /// remote control from there.
    /// </summary>
    internal sealed class YouTubeCastReceiver : IDisposable
    {
        private const string SsdpAddress = "239.255.255.250";
        private const int SsdpPort = 1900;
        private int HttpPort = 56789;
        private const string DialSt = "urn:dial-multiscreen-org:service:dial:1";

        private readonly ILogger logger;
        private readonly string friendlyName;
        private readonly string uuid;
        private readonly Action<string> openTv;
        private readonly Action closeTv;
        private readonly Func<bool> isTvOpen;
        private readonly CancellationTokenSource cancel = new CancellationTokenSource();
        private UdpClient ssdp;
        private TcpListener http;
        private string screenId;
        private string dialData = string.Empty;

        public YouTubeCastReceiver(ILogger logger, string friendlyName, string dataDirectory, Action<string> openTv, Action closeTv, Func<bool> isTvOpen)
        {
            this.logger = logger;
            this.friendlyName = string.IsNullOrWhiteSpace(friendlyName) ? "Playnite" : friendlyName;
            this.openTv = openTv;
            this.closeTv = closeTv;
            this.isTvOpen = isTvOpen;
            uuid = LoadOrCreateUuid(dataDirectory);
        }

        public void Start()
        {
            try
            {
                // If the port is still held (e.g. a previous Playnite that hasn't fully exited),
                // try the next few.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        http = new TcpListener(IPAddress.Any, 56789 + attempt);
                        http.Start();
                        HttpPort = 56789 + attempt;
                        break;
                    }
                    catch (SocketException) when (attempt < 10)
                    {
                    }
                }

                Task.Run(() => HttpLoopAsync(cancel.Token));

                ssdp = new UdpClient();
                ssdp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                ssdp.Client.Bind(new IPEndPoint(IPAddress.Any, SsdpPort));
                foreach (var local in LocalAddresses())
                {
                    try
                    {
                        ssdp.JoinMulticastGroup(IPAddress.Parse(SsdpAddress), local);
                    }
                    catch
                    {
                        // Interface without multicast; skip it.
                    }
                }

                Task.Run(() => SsdpLoopAsync(cancel.Token));
                Log("Cast receiver started as '" + friendlyName + "' (HTTP port " + HttpPort + ").");
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][YouTubeCast] Could not start the cast receiver.");
            }
        }

        // ======================= discovery (SSDP) =======================

        private async Task SsdpLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                try
                {
                    packet = await ssdp.ReceiveAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger?.Debug("[AnikiHelper][YouTubeCast] SSDP receive failed: " + ex.Message);
                    continue;
                }

                var text = Encoding.ASCII.GetString(packet.Buffer);
                if (!text.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var st = HeaderValue(text, "ST");
                if (!string.Equals(st, DialSt, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(st, "ssdp:all", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var local = LocalAddressFor(packet.RemoteEndPoint.Address);
                    var reply =
                        "HTTP/1.1 200 OK\r\n" +
                        "CACHE-CONTROL: max-age=1800\r\n" +
                        "DATE: " + DateTime.UtcNow.ToString("r") + "\r\n" +
                        "EXT:\r\n" +
                        "LOCATION: http://" + local + ":" + HttpPort + "/dd.xml\r\n" +
                        "SERVER: Windows/10.0 UPnP/1.1 AnikiHelper/1.0\r\n" +
                        "ST: " + DialSt + "\r\n" +
                        "USN: uuid:" + uuid + "::" + DialSt + "\r\n" +
                        "BOOTID.UPNP.ORG: 1\r\n" +
                        "CONFIGID.UPNP.ORG: 1\r\n\r\n";
                    var bytes = Encoding.ASCII.GetBytes(reply);
                    using (var sender = new UdpClient(new IPEndPoint(local, 0)))
                    {
                        await sender.SendAsync(bytes, bytes.Length, packet.RemoteEndPoint);
                    }
                }
                catch (Exception ex)
                {
                    logger?.Debug("[AnikiHelper][YouTubeCast] SSDP reply failed: " + ex.Message);
                }
            }
        }

        // ======================= DIAL (HTTP) =======================

        private async Task HttpLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await http.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    logger?.Debug("[AnikiHelper][YouTubeCast] Accept failed: " + ex.Message);
                    continue;
                }

                var ignored = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    var stream = client.GetStream();
                    var request = await ReadRequestAsync(stream);
                    if (request == null)
                    {
                        return;
                    }

                    var localIp = ((IPEndPoint)client.Client.LocalEndPoint).Address;
                    if (localIp.IsIPv4MappedToIPv6)
                    {
                        localIp = localIp.MapToIPv4();
                    }

                    var response = Route(request, localIp.ToString());
                    var bytes = Encoding.UTF8.GetBytes(response.Body ?? string.Empty);
                    var head = new StringBuilder();
                    head.Append("HTTP/1.1 ").Append(response.Status).Append("\r\n");
                    head.Append("Access-Control-Allow-Origin: *\r\n");
                    head.Append("Access-Control-Allow-Methods: GET, POST, DELETE, OPTIONS\r\n");
                    head.Append("Access-Control-Allow-Headers: Content-Type\r\n");
                    foreach (var header in response.Headers)
                    {
                        head.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
                    }

                    head.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
                    head.Append("Connection: close\r\n\r\n");
                    var headBytes = Encoding.ASCII.GetBytes(head.ToString());
                    await stream.WriteAsync(headBytes, 0, headBytes.Length);
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                }
                catch (Exception ex)
                {
                    logger?.Debug("[AnikiHelper][YouTubeCast] Request failed: " + ex.Message);
                }
            }
        }

        private Response Route(Request request, string localIp)
        {
            var path = request.Path.Split('?')[0].TrimEnd('/');
            var baseUrl = "http://" + localIp + ":" + HttpPort;

            if (request.Method == "OPTIONS")
            {
                return new Response("204 No Content");
            }

            if (request.Method == "GET" && path == "/dd.xml")
            {
                var r = new Response("200 OK", DeviceDescription());
                r.Headers["Content-Type"] = "text/xml; charset=\"utf-8\"";
                r.Headers["Application-URL"] = baseUrl + "/apps/";
                return r;
            }

            if (path.Equals("/apps/YouTube", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Method == "GET")
                {
                    var r = new Response("200 OK", AppStatus());
                    r.Headers["Content-Type"] = "text/xml; charset=\"utf-8\"";
                    return r;
                }

                if (request.Method == "POST")
                {
                    // The phone's launch details (pairingCode, theme, v, t, ...) go straight to the
                    // YouTube TV web app, like a real TV. It reports its screen back to dial_data.
                    var query = (request.Body ?? string.Empty).Trim();
                    var launch = "https://www.youtube.com/tv?" +
                                 (query.Length > 0 ? query + "&" : string.Empty) +
                                 "additionalDataUrl=" + Uri.EscapeDataString("http://localhost:" + HttpPort + "/apps/YouTube/dial_data");
                    Log("Cast launch from " + request.Remote + " (" + Shorten(query) + ").");
                    openTv?.Invoke(launch);
                    var r = new Response("201 Created");
                    r.Headers["Location"] = baseUrl + "/apps/YouTube/run";
                    return r;
                }
            }

            if (path.Equals("/apps/YouTube/dial_data", StringComparison.OrdinalIgnoreCase) && request.Method == "POST")
            {
                dialData = (request.Body ?? string.Empty).Trim();
                var id = dialData.Split('&')
                    .Select(x => x.Split(new[] { '=' }, 2))
                    .FirstOrDefault(x => x.Length == 2 && x[0] == "screenId");
                if (id != null)
                {
                    screenId = Uri.UnescapeDataString(id[1]);
                }

                Log("YouTube TV app reported its screen.");
                return new Response("200 OK");
            }

            if (path.Equals("/apps/YouTube/run", StringComparison.OrdinalIgnoreCase) && request.Method == "DELETE")
            {
                Log("Cast stopped from the phone.");
                closeTv?.Invoke();
                return new Response("200 OK");
            }

            return new Response("404 Not Found");
        }

        private string DeviceDescription()
        {
            return "<?xml version=\"1.0\"?>" +
                   "<root xmlns=\"urn:schemas-upnp-org:device-1-0\">" +
                   "<specVersion><major>1</major><minor>0</minor></specVersion>" +
                   "<device>" +
                   "<deviceType>urn:dial-multiscreen-org:device:dial:1</deviceType>" +
                   "<friendlyName>" + SecurityElement.Escape(friendlyName) + "</friendlyName>" +
                   "<manufacturer>Aniki Helper</manufacturer>" +
                   "<modelName>Playnite</modelName>" +
                   "<UDN>uuid:" + uuid + "</UDN>" +
                   "</device></root>";
        }

        private string AppStatus()
        {
            var running = isTvOpen != null && isTvOpen();
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.Append("<service xmlns=\"urn:dial-multiscreen-org:schemas:dial\" dialVer=\"2.1\">");
            sb.Append("<name>YouTube</name>");
            sb.Append("<options allowStop=\"true\"/>");
            sb.Append("<state>").Append(running ? "running" : "stopped").Append("</state>");
            if (running)
            {
                sb.Append("<link rel=\"run\" href=\"run\"/>");
            }

            sb.Append("<additionalData>");
            if (running && !string.IsNullOrEmpty(screenId))
            {
                sb.Append("<screenId>").Append(SecurityElement.Escape(screenId)).Append("</screenId>");
            }

            sb.Append("</additionalData></service>");
            return sb.ToString();
        }

        // ======================= helpers =======================

        private static async Task<Request> ReadRequestAsync(NetworkStream stream)
        {
            var buffer = new byte[16384];
            var total = 0;
            var headerEnd = -1;
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(buffer, total, buffer.Length - total);
                if (read <= 0)
                {
                    return null;
                }

                total += read;
                headerEnd = IndexOf(buffer, total, "\r\n\r\n");
                if (total >= buffer.Length && headerEnd < 0)
                {
                    return null;
                }
            }

            var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2)
            {
                return null;
            }

            var request = new Request { Method = first[0].ToUpperInvariant(), Path = first[1] };
            var length = 0;
            int.TryParse(HeaderValue(headerText, "Content-Length"), out length);
            var bodyStart = headerEnd + 4;
            length = Math.Min(length, buffer.Length - bodyStart);
            while (total - bodyStart < length)
            {
                var read = await stream.ReadAsync(buffer, total, Math.Min(buffer.Length - total, length - (total - bodyStart)));
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            request.Body = Encoding.UTF8.GetString(buffer, bodyStart, Math.Max(0, Math.Min(length, total - bodyStart)));
            request.Remote = HeaderValue(headerText, "User-Agent") ?? string.Empty;
            return request;
        }

        private static int IndexOf(byte[] data, int count, string pattern)
        {
            var p = Encoding.ASCII.GetBytes(pattern);
            for (var i = 0; i <= count - p.Length; i++)
            {
                var match = true;
                for (var j = 0; j < p.Length; j++)
                {
                    if (data[i + j] != p[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return i;
                }
            }

            return -1;
        }

        private static string HeaderValue(string text, string name)
        {
            foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                var colon = line.IndexOf(':');
                if (colon > 0 && string.Equals(line.Substring(0, colon).Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    return line.Substring(colon + 1).Trim().Trim('"');
                }
            }

            return null;
        }

        private static IEnumerable<IPAddress> LocalAddresses()
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address)
                .ToList();
        }

        private static IPAddress LocalAddressFor(IPAddress remote)
        {
            // Ask the OS which local address it would use to reach the phone.
            using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                probe.Connect(remote, 9);
                return ((IPEndPoint)probe.LocalEndPoint).Address;
            }
        }

        private static string LoadOrCreateUuid(string dataDirectory)
        {
            try
            {
                Directory.CreateDirectory(dataDirectory);
                var file = Path.Combine(dataDirectory, "cast_uuid.txt");
                if (File.Exists(file))
                {
                    var existing = File.ReadAllText(file).Trim();
                    if (existing.Length > 0)
                    {
                        return existing;
                    }
                }

                var id = Guid.NewGuid().ToString();
                File.WriteAllText(file, id);
                return id;
            }
            catch
            {
                return Guid.NewGuid().ToString();
            }
        }

        private static string Shorten(string query)
        {
            // Keep the pairing code out of the log.
            return string.Join("&", query.Split('&').Select(x => x.Split('=')[0]));
        }

        private void Log(string message)
        {
            logger?.Info("[AnikiHelper][YouTubeCast] " + message);
        }

        public void Dispose()
        {
            cancel.Cancel();
            try { ssdp?.Close(); } catch { }
            try { http?.Stop(); } catch { }
        }

        private sealed class Request
        {
            public string Method;
            public string Path;
            public string Body;
            public string Remote;
        }

        private sealed class Response
        {
            public readonly string Status;
            public readonly string Body;
            public readonly Dictionary<string, string> Headers = new Dictionary<string, string>();

            public Response(string status, string body = null)
            {
                Status = status;
                Body = body;
            }
        }
    }
}
