using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace AnikiHelper.Services.Remote
{
    /// <summary>
    /// The phone's game page and editor: details, cover/background images, renaming, description,
    /// and new images (from a URL the phone found, or from Playnite's metadata plugins).
    /// Every public method is called on the UI thread; network work is awaited off it.
    /// </summary>
    internal sealed class RemoteGameEditor
    {
        private const int MaxImageBytes = 30 * 1024 * 1024;
        private readonly IPlayniteAPI api;
        private readonly ILogger logger;

        // Images that metadata plugins returned as bytes / local files: token -> file in temp.
        private readonly ConcurrentDictionary<string, string> tokens = new ConcurrentDictionary<string, string>();

        public RemoteGameEditor(IPlayniteAPI api, ILogger logger)
        {
            this.api = api;
            this.logger = logger;
        }

        public async Task<JObject> Handle(string type, JObject m)
        {
            Guid id;
            Guid.TryParse((string)m["id"], out id);
            var game = id == Guid.Empty ? null : api?.Database?.Games?.Get(id);

            switch (type)
            {
                case "details":
                    return game == null ? Fail(type, "game not found") : Details(game);

                case "image":
                    {
                        if (game == null)
                        {
                            return Fail(type, "game not found");
                        }

                        var kind = Kind(m);
                        var width = Math.Max(64, Math.Min(1920, (int?)m["w"] ?? 1080));
                        var path = FullPath(kind == "background" ? game.BackgroundImage : game.CoverImage);
                        var img = await Task.Run(() => AnikiRemoteServer.Thumbnail(path, width));
                        return new JObject
                        {
                            ["t"] = "image",
                            ["id"] = game.Id.ToString(),
                            ["kind"] = kind,
                            ["stamp"] = Stamp(kind == "background" ? game.BackgroundImage : game.CoverImage),
                            ["img"] = img
                        };
                    }

                case "update":
                    return game == null ? Fail(type, "game not found") : Update(game, m);

                case "setImage":
                    return game == null ? Fail(type, "game not found") : await SetImage(game, m);

                case "remove":
                    {
                        if (game == null)
                        {
                            return Fail("removed", "game not found");
                        }

                        if (game.IsRunning || game.IsLaunching)
                        {
                            return Fail("removed", "Close the game first.");
                        }

                        var removedName = game.Name;
                        api.Database.Games.Remove(game.Id);
                        logger?.Info($"[AnikiHelper][Remote] Phone removed '{removedName}' from the library.");
                        return new JObject { ["t"] = "removed", ["ok"] = true, ["id"] = id.ToString() };
                    }

                case "metaImages":
                    return game == null ? Fail(type, "game not found") : await MetadataImages(game, Kind(m));

                default:
                    return null;
            }
        }

        private static string Kind(JObject m)
        {
            return string.Equals((string)m["kind"], "background", StringComparison.OrdinalIgnoreCase) ? "background" : "cover";
        }

        private static JObject Fail(string type, string error)
        {
            return new JObject { ["t"] = type, ["ok"] = false, ["error"] = error };
        }

        /// <summary>Changes when the image file changes (Playnite gives each new image a new file name).</summary>
        public static string Stamp(string dbPath)
        {
            return string.IsNullOrEmpty(dbPath) ? string.Empty : Path.GetFileName(dbPath);
        }

        private string FullPath(string dbPath)
        {
            if (string.IsNullOrEmpty(dbPath) || dbPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            try
            {
                return api.Database.GetFullFilePath(dbPath);
            }
            catch
            {
                return null;
            }
        }

        private static long Epoch(DateTime? value)
        {
            return value.HasValue
                ? (long)(value.Value.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds
                : 0L;
        }

        private static JArray Names<T>(IEnumerable<T> items) where T : DatabaseObject
        {
            return new JArray((items ?? Enumerable.Empty<T>()).Where(i => i != null && !string.IsNullOrEmpty(i.Name)).Select(i => i.Name));
        }

        private JObject Details(Game game)
        {
            return new JObject
            {
                ["t"] = "details",
                ["id"] = game.Id.ToString(),
                ["name"] = game.Name ?? string.Empty,
                ["description"] = HtmlToText(game.Description),
                ["installed"] = game.IsInstalled,
                ["fav"] = game.Favorite,
                ["playtime"] = (long)game.Playtime,
                ["playCount"] = (long)game.PlayCount,
                ["last"] = Epoch(game.LastActivity),
                ["added"] = Epoch(game.Added),
                ["release"] = game.ReleaseDate.HasValue ? game.ReleaseDate.Value.ToString() : string.Empty,
                ["completion"] = game.CompletionStatus?.Name ?? string.Empty,
                ["source"] = game.Source?.Name ?? string.Empty,
                ["installDir"] = InstallFolder(game),
                ["platforms"] = Names(game.Platforms),
                ["genres"] = Names(game.Genres),
                ["developers"] = Names(game.Developers),
                ["publishers"] = Names(game.Publishers),
                ["series"] = Names(game.Series),
                ["critic"] = game.CriticScore ?? -1,
                ["community"] = game.CommunityScore ?? -1,
                ["user"] = game.UserScore ?? -1,
                ["cs"] = Stamp(game.CoverImage),
                ["bs"] = Stamp(game.BackgroundImage)
            };
        }

        private string InstallFolder(Game game)
        {
            if (string.IsNullOrWhiteSpace(game.InstallDirectory))
            {
                return string.Empty;
            }

            try
            {
                // Paths can hold variables such as {PlayniteDir}.
                return api.ExpandGameVariables(game, game.InstallDirectory) ?? game.InstallDirectory;
            }
            catch
            {
                return game.InstallDirectory;
            }
        }

        public static string HtmlToText(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return string.Empty;
            }

            var text = Regex.Replace(html, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<\s*/\s*(p|div|h[1-6]|li)\s*>", "\n\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<\s*li[^>]*>", "• ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<[^>]+>", string.Empty);
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"[ \t]+\n", "\n");
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            return text.Trim();
        }

        private static string TextToHtml(string text)
        {
            var paragraphs = (text ?? string.Empty).Replace("\r\n", "\n").Split(new[] { "\n\n" }, StringSplitOptions.None);
            return string.Join(string.Empty, paragraphs
                .Where(p => p.Trim().Length > 0)
                .Select(p => "<p>" + WebUtility.HtmlEncode(p.Trim()).Replace("\n", "<br>") + "</p>"));
        }

        private JObject Update(Game game, JObject m)
        {
            var changed = false;
            var name = (string)m["name"];
            if (name != null && name.Trim().Length > 0 && name.Trim() != game.Name)
            {
                game.Name = name.Trim();
                changed = true;
            }

            var description = (string)m["description"];
            if (description != null && description.Trim() != HtmlToText(game.Description))
            {
                game.Description = TextToHtml(description);
                changed = true;
            }

            if (changed)
            {
                api.Database.Games.Update(game);
                logger?.Info($"[AnikiHelper][Remote] Phone edited '{game.Name}'.");
            }

            var result = Details(game);
            result["t"] = "updated";
            result["ok"] = true;
            return result;
        }

        // ======================= new images =======================

        private async Task<JObject> SetImage(Game game, JObject m)
        {
            var kind = Kind(m);
            var url = (string)m["url"];
            var token = (string)m["token"];
            var data = (string)m["data"];

            string tempFile;
            try
            {
                if (!string.IsNullOrEmpty(data))
                {
                    // A photo from the phone's gallery.
                    var bytes = Convert.FromBase64String(data);
                    if (bytes.Length > MaxImageBytes)
                    {
                        return Fail("imageSet", "That photo is too big.");
                    }

                    tempFile = await Task.Run(() => Normalize(bytes));
                }
                else if (!string.IsNullOrEmpty(token))
                {
                    if (!tokens.TryGetValue(token, out var source) || !File.Exists(source))
                    {
                        return Fail("imageSet", "That picture expired. Search again.");
                    }

                    tempFile = await Task.Run(() => Normalize(File.ReadAllBytes(source)));
                }
                else if (!string.IsNullOrEmpty(url) && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    var bytes = await Download(url);
                    tempFile = await Task.Run(() => Normalize(bytes));
                }
                else
                {
                    return Fail("imageSet", "No picture given.");
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Remote] Couldn't get the new picture.");
                return Fail("imageSet", ex is NotSupportedException ? ex.Message : "Couldn't download that picture.");
            }

            try
            {
                var newPath = api.Database.AddFile(tempFile, game.Id);
                var old = kind == "background" ? game.BackgroundImage : game.CoverImage;
                if (kind == "background")
                {
                    game.BackgroundImage = newPath;
                }
                else
                {
                    game.CoverImage = newPath;
                }

                api.Database.Games.Update(game);
                if (!string.IsNullOrEmpty(old) && !old.StartsWith("http", StringComparison.OrdinalIgnoreCase) && old != newPath)
                {
                    try { api.Database.RemoveFile(old); } catch { }
                }

                logger?.Info($"[AnikiHelper][Remote] Phone set a new {kind} for '{game.Name}'.");
                var result = Details(game);
                result["t"] = "imageSet";
                result["ok"] = true;
                result["kind"] = kind;
                return result;
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }

        private static async Task<byte[]> Download(string url)
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
            {
                System.Net.ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
                http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/jpeg,image/*,*/*;q=0.8");
                using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    var length = response.Content.Headers.ContentLength;
                    if (length.HasValue && length.Value > MaxImageBytes)
                    {
                        throw new NotSupportedException("That picture is too big.");
                    }

                    var bytes = await response.Content.ReadAsByteArrayAsync();
                    if (bytes.Length > MaxImageBytes)
                    {
                        throw new NotSupportedException("That picture is too big.");
                    }

                    return bytes;
                }
            }
        }

        /// <summary>Keeps JPEG/PNG as they are; anything else Windows can read becomes a PNG. Returns a temp file.</summary>
        private static string Normalize(byte[] bytes)
        {
            string ext = null;
            if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8)
            {
                ext = ".jpg";
            }
            else if (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                ext = ".png";
            }

            var file = Path.Combine(Path.GetTempPath(), "aniki_remote_" + Guid.NewGuid().ToString("N"));
            if (ext != null)
            {
                file += ext;
                File.WriteAllBytes(file, bytes);
                return file;
            }

            try
            {
                using (var ms = new MemoryStream(bytes))
                {
                    var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
                    file += ".png";
                    using (var fs = File.Create(file))
                    {
                        encoder.Save(fs);
                    }

                    return file;
                }
            }
            catch
            {
                throw new NotSupportedException("Windows can't open that picture's format (WebP needs the 'WebP Image Extensions' from the Microsoft Store). Try another one.");
            }
        }

        // ======================= Playnite's metadata sources =======================

        /// <summary>Asks every installed metadata plugin that offers this image for its pick.</summary>
        private async Task<JObject> MetadataImages(Game game, string kind)
        {
            var field = kind == "background" ? MetadataField.BackgroundImage : MetadataField.CoverImage;
            var plugins = api.Addons.Plugins.OfType<MetadataPlugin>()
                .Where(p =>
                {
                    try { return p.SupportedFields != null && p.SupportedFields.Contains(field); }
                    catch { return false; }
                })
                .ToList();

            var results = new JArray();
            var tasks = plugins.Select(plugin => Task.Run(() => AskPlugin(plugin, game, field))).ToList();
            foreach (var task in tasks)
            {
                JObject found = null;
                try
                {
                    var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(40)));
                    found = finished == task ? task.Result : null;
                }
                catch
                {
                }

                if (found != null)
                {
                    results.Add(found);
                }
            }

            return new JObject
            {
                ["t"] = "metaImages",
                ["id"] = game.Id.ToString(),
                ["kind"] = kind,
                ["sources"] = new JArray(plugins.Select(p => p.Name)),
                ["results"] = results
            };
        }

        private JObject AskPlugin(MetadataPlugin plugin, Game game, MetadataField field)
        {
            try
            {
                using (var provider = plugin.GetMetadataProvider(new MetadataRequestOptions(game, true)))
                {
                    if (provider == null)
                    {
                        return null;
                    }

                    var args = new GetMetadataFieldArgs();
                    var file = field == MetadataField.BackgroundImage ? provider.GetBackgroundImage(args) : provider.GetCoverImage(args);
                    if (file == null)
                    {
                        return null;
                    }

                    var source = plugin.Name ?? "Metadata";
                    var path = file.Path;
                    if (!string.IsNullOrEmpty(path) && (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    {
                        return new JObject { ["source"] = source, ["url"] = path };
                    }

                    byte[] bytes = null;
                    if (file.Content != null && file.Content.Length > 0)
                    {
                        bytes = file.Content;
                    }
                    else if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        bytes = File.ReadAllBytes(path);
                    }

                    if (bytes == null)
                    {
                        return null;
                    }

                    var temp = Path.Combine(Path.GetTempPath(), "aniki_remote_meta_" + Guid.NewGuid().ToString("N"));
                    File.WriteAllBytes(temp, bytes);
                    var token = Guid.NewGuid().ToString("N");
                    tokens[token] = temp;
                    return new JObject
                    {
                        ["source"] = source,
                        ["token"] = token,
                        ["thumb"] = AnikiRemoteServer.Thumbnail(temp, 360)
                    };
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, $"[AnikiHelper][Remote] Metadata source '{plugin?.Name}' failed.");
                return null;
            }
        }
    }
}
