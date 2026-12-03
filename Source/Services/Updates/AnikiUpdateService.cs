using Newtonsoft.Json.Linq;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace AnikiHelper.Services.Updates
{
    /// <summary>
    /// Checks this fork's GitHub releases for a newer build (each CI build on the branch publishes a
    /// release "build-N" with an installable .pext and its SHA-256), tells you, and on request
    /// downloads it, verifies it, closes Playnite (its own --shutdown), copies the new files over the
    /// plugin (your own files there are kept) and starts Playnite again in the same mode.
    /// </summary>
    public sealed class AnikiUpdateService : IDisposable
    {
        public const string Owner = "455Whisper";
        public const string Repo = "AnikiHelper-BrowserFix";
        private const string NotificationId = "AnikiHelper-Update";
        private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(25);
        private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);

        private readonly IPlayniteAPI api;
        private readonly AnikiHelperSettings settings;
        private readonly ILogger logger;
        private readonly Action save;
        private DispatcherTimer timer;
        private bool busy;
        private Release offered;

        private sealed class Release
        {
            public int Build;
            public string Tag;
            public string PextUrl;
            public string Sha256;
            public string Notes;
        }

        public AnikiUpdateService(IPlayniteAPI api, AnikiHelperSettings settings, ILogger logger, Action save)
        {
            this.api = api;
            this.settings = settings;
            this.logger = logger;
            this.save = save;
        }

        private static string PluginDir
        {
            get { return Path.GetDirectoryName(typeof(AnikiUpdateService).Assembly.Location) ?? string.Empty; }
        }

        /// <summary>The CI build number of the installed plugin (0 if unknown, e.g. a manual build).</summary>
        public static int InstalledBuild
        {
            get
            {
                try
                {
                    var file = Path.Combine(PluginDir, "Assets", "build.txt");
                    if (!File.Exists(file))
                    {
                        return 0;
                    }

                    foreach (var line in File.ReadAllLines(file))
                    {
                        int n;
                        if (line.StartsWith("build=", StringComparison.OrdinalIgnoreCase) && int.TryParse(line.Substring(6).Trim(), out n))
                        {
                            return n;
                        }
                    }
                }
                catch
                {
                }

                return 0;
            }
        }

        public void Start()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || timer != null)
            {
                return;
            }

            timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = FirstCheck };
            timer.Tick += async (s, e) =>
            {
                timer.Interval = CheckEvery;
                if (settings.AutoCheckUpdates)
                {
                    await CheckAsync(false);
                }
            };
            timer.Start();
        }

        public void Dispose()
        {
            timer?.Stop();
            timer = null;
        }

        /// <summary>Check now. interactive: also say "up to date" / errors (settings button).</summary>
        public async Task CheckAsync(bool interactive)
        {
            if (busy)
            {
                if (interactive)
                {
                    api.Dialogs.ShowMessage("Aniki Helper is already checking for updates. Try again in a moment.", "Aniki Helper");
                }

                return;
            }

            busy = true;
            try
            {
                Release latest = null;
                string reason = null;
                if (interactive)
                {
                    // Show something right away: the check can take a few seconds.
                    api.Dialogs.ActivateGlobalProgress(args =>
                    {
                        latest = FetchLatest(out reason);
                    }, new GlobalProgressOptions("Checking for Aniki Helper updates...", false) { IsIndeterminate = true });
                }
                else
                {
                    latest = await Task.Run(() => FetchLatest(out reason));
                }

                var installed = InstalledBuild;
                if (latest == null)
                {
                    if (interactive)
                    {
                        api.Dialogs.ShowMessage("Couldn't check for Aniki Helper updates.\n\n" + (reason ?? "Unknown error."), "Aniki Helper");
                    }

                    return;
                }

                if (latest.Build <= installed)
                {
                    if (interactive)
                    {
                        api.Dialogs.ShowMessage($"Aniki Helper is up to date (build {installed}).", "Aniki Helper");
                    }

                    return;
                }

                offered = latest;
                api.Notifications.Remove(NotificationId);
                api.Notifications.Add(new NotificationMessage(
                    NotificationId,
                    $"Aniki Helper update available: build {latest.Build} (you have {(installed > 0 ? installed.ToString() : "an older build")}). Select to install.",
                    NotificationType.Info,
                    () => { var t = PromptAndInstallAsync(); }));

                // Ask once per new build (and whenever you check by hand).
                if (interactive || settings.LastPromptedUpdateBuild != latest.Build)
                {
                    settings.LastPromptedUpdateBuild = latest.Build;
                    try { save?.Invoke(); } catch { }
                    await PromptAndInstallAsync();
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Update] Check failed.");
                if (interactive)
                {
                    api.Dialogs.ShowMessage("Update check failed: " + ex.Message, "Aniki Helper");
                }
            }
            finally
            {
                busy = false;
            }
        }

        private async Task PromptAndInstallAsync()
        {
            var rel = offered;
            if (rel == null)
            {
                return;
            }

            var notes = string.IsNullOrWhiteSpace(rel.Notes) ? string.Empty : "\n\n" + Trim(rel.Notes, 600);
            var answer = api.Dialogs.ShowMessage(
                $"A new Aniki Helper build is available (build {rel.Build}).{notes}\n\nInstall it now? Playnite will close, update and start again.",
                "Aniki Helper update",
                MessageBoxButton.YesNo);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            await InstallAsync(rel);
        }

        private async Task InstallAsync(Release rel)
        {
            string error = null;
            string script = null;
            var cancelled = false;
            api.Notifications.Remove(NotificationId);
            var options = new GlobalProgressOptions($"Updating Aniki Helper to build {rel.Build}...", true)
            {
                IsIndeterminate = false
            };

            // Playnite's own progress dialog (themed in fullscreen); the work runs on its background thread.
            api.Dialogs.ActivateGlobalProgress(args =>
            {
                args.ProgressMaxValue = 100;
                args.CurrentProgressValue = 0;
                try
                {
                    script = Prepare(rel, (pct, text) =>
                    {
                        args.CurrentProgressValue = Math.Max(0, Math.Min(100, pct));
                        if (text != null)
                        {
                            args.Text = text;
                        }
                    }, args.CancelToken);

                    args.CurrentProgressValue = 100;
                    args.Text = $"Build {rel.Build} is ready. Restarting Playnite...";
                    // Give the message a moment on screen before Playnite closes.
                    Thread.Sleep(1500);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    logger?.Warn(ex, "[AnikiHelper][Update] Install failed.");
                }
            }, options);

            await Task.Yield();
            if (cancelled)
            {
                logger?.Info("[AnikiHelper][Update] Update cancelled by the user.");
                return;
            }

            if (error != null || script == null)
            {
                api.Dialogs.ShowMessage("The update couldn't be installed: " + (error ?? "unknown error") + "\nNothing was changed.", "Aniki Helper");
                return;
            }

            logger?.Info($"[AnikiHelper][Update] Installing build {rel.Build}; restarting Playnite.");
            Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }

        /// <summary>Download, verify and unpack the build; write the helper that swaps the files in.</summary>
        private string Prepare(Release rel, Action<double, string> report, CancellationToken ct)
        {
            report(0, $"Downloading build {rel.Build}...");
            var work = Path.Combine(Path.GetTempPath(), "AnikiHelperUpdate", rel.Tag);
            if (Directory.Exists(work))
            {
                Directory.Delete(work, true);
            }

            Directory.CreateDirectory(work);
            var pext = Path.Combine(work, "AnikiHelper.pext");
            using (var http = NewClient())
            using (var response = http.GetAsync(rel.PextUrl, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                response.EnsureSuccessStatusCode();
                using (var src = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                using (var dst = File.Create(pext))
                {
                    // Download = 0-85 % of the bar, shown in MB.
                    var total = response.Content.Headers.ContentLength ?? 0;
                    var buffer = new byte[81920];
                    long done = 0;
                    var lastPct = -1;
                    int n;
                    while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        dst.Write(buffer, 0, n);
                        done += n;
                        var pct = total > 0 ? (int)(done * 100 / total) : 0;
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            var mb = done / 1048576.0;
                            var text = total > 0
                                ? $"Downloading build {rel.Build}...  {mb:0} / {total / 1048576.0:0} MB  ({pct}%)"
                                : $"Downloading build {rel.Build}...  {mb:0} MB";
                            report(total > 0 ? pct * 0.85 : 0, text);
                        }
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            report(87, "Checking the download...");

            if (!string.IsNullOrEmpty(rel.Sha256))
            {
                string actual;
                using (var sha = SHA256.Create())
                using (var f = File.OpenRead(pext))
                {
                    actual = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", string.Empty);
                }

                if (!string.Equals(actual, rel.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("the download didn't match its checksum");
                }
            }

            ct.ThrowIfCancellationRequested();
            report(92, "Unpacking...");
            var unpacked = Path.Combine(work, "files");
            ZipFile.ExtractToDirectory(pext, unpacked);
            if (!File.Exists(Path.Combine(unpacked, "AnikiHelper.dll")) || !File.Exists(Path.Combine(unpacked, "extension.yaml")))
            {
                throw new InvalidOperationException("the package doesn't look like Aniki Helper");
            }

            var yaml = File.ReadAllText(Path.Combine(unpacked, "extension.yaml"));
            if (yaml.IndexOf("96a983a3-3f13-4dce-a474-4052b718bb52", StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new InvalidOperationException("the package is a different extension");
            }

            report(97, "Preparing to install...");
            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var log = Path.Combine(work, "update.log");
            Func<string, string> q = s => "'" + s.Replace("'", "''") + "'";
            var ps = new StringBuilder();
            ps.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
            ps.AppendLine($"$playnitePid = {Process.GetCurrentProcess().Id}");
            ps.AppendLine($"$exe = {q(exe)}");
            ps.AppendLine($"$src = {q(unpacked)}");
            ps.AppendLine($"$dst = {q(PluginDir)}");
            ps.AppendLine($"$log = {q(log)}");
            ps.AppendLine("\"start $(Get-Date -Format o)\" | Out-File $log");
            ps.AppendLine("# Close Playnite the same way its own Exit does");
            ps.AppendLine("Start-Process -FilePath $exe -ArgumentList '--shutdown'");
            ps.AppendLine("for ($i = 0; $i -lt 120 -and (Get-Process -Id $playnitePid -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }");
            ps.AppendLine("if (Get-Process -Id $playnitePid -ErrorAction SilentlyContinue) { \"forcing close\" | Out-File $log -Append; Stop-Process -Id $playnitePid -Force; Start-Sleep -Seconds 2 }");
            ps.AppendLine("Get-Process Playnite.DesktopApp, Playnite.FullscreenApp -ErrorAction SilentlyContinue | Wait-Process -Timeout 20");
            ps.AppendLine("$ok = $false");
            ps.AppendLine("for ($i = 0; $i -lt 15 -and -not $ok; $i++) {");
            ps.AppendLine("  try { Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force -ErrorAction Stop; $ok = $true }");
            ps.AppendLine("  catch { \"copy retry: $($_.Exception.Message)\" | Out-File $log -Append; Start-Sleep -Seconds 1 }");
            ps.AppendLine("}");
            ps.AppendLine("\"copied=$ok\" | Out-File $log -Append");
            ps.AppendLine("Start-Process -FilePath $exe");
            var script = Path.Combine(work, "update.ps1");
            File.WriteAllText(script, ps.ToString(), Encoding.UTF8);
            return script;
        }

        /// <summary>
        /// Finds the newest release. Asks the GitHub API first; if that fails (rate limit, blocked,
        /// slow), falls back to the latest.txt file attached to every release, which comes from
        /// github.com itself and isn't rate limited. reason says what went wrong when both fail.
        /// </summary>
        private Release FetchLatest(out string reason)
        {
            string apiError;
            var rel = FetchFromApi(out apiError);
            if (rel != null)
            {
                reason = null;
                return rel;
            }

            logger?.Warn("[AnikiHelper][Update] GitHub API check failed: " + apiError + " Trying latest.txt.");
            string fileError;
            rel = FetchFromLatestFile(out fileError);
            if (rel != null)
            {
                reason = null;
                return rel;
            }

            logger?.Warn("[AnikiHelper][Update] latest.txt check failed too: " + fileError);
            reason = apiError + "\n" + fileError;
            return null;
        }

        private Release FetchFromApi(out string error)
        {
            error = null;
            try
            {
                using (var http = NewClient(true, TimeSpan.FromSeconds(20)))
                using (var response = http.GetAsync($"https://api.github.com/repos/{Owner}/{Repo}/releases/latest").GetAwaiter().GetResult())
                {
                    var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!response.IsSuccessStatusCode)
                    {
                        error = $"GitHub API answered {(int)response.StatusCode} {response.ReasonPhrase}";
                        string reset;
                        if ((int)response.StatusCode == 403 || (int)response.StatusCode == 429)
                        {
                            IEnumerable<string> values;
                            long epoch;
                            if (response.Headers.TryGetValues("X-RateLimit-Reset", out values)
                                && long.TryParse(values.FirstOrDefault(), out epoch))
                            {
                                reset = DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime().ToString("t");
                                error += " (rate limited until " + reset + ")";
                            }
                        }

                        error += ".";
                        return null;
                    }

                    var o = JObject.Parse(json);
                    var tag = (string)o["tag_name"] ?? string.Empty;
                    int build;
                    if (!tag.StartsWith("build-", StringComparison.OrdinalIgnoreCase) || !int.TryParse(tag.Substring(6), out build))
                    {
                        error = "GitHub API: the latest release '" + tag + "' isn't a build.";
                        return null;
                    }

                    var assets = o["assets"] as JArray;
                    var pext = assets?.FirstOrDefault(a => ((string)a["name"] ?? string.Empty).EndsWith(".pext", StringComparison.OrdinalIgnoreCase));
                    if (pext == null)
                    {
                        error = "GitHub API: release " + tag + " has no .pext.";
                        return null;
                    }

                    var body = (string)o["body"] ?? string.Empty;
                    return new Release
                    {
                        Build = build,
                        Tag = tag,
                        PextUrl = (string)pext["browser_download_url"],
                        Sha256 = FindSha(body),
                        Notes = string.Join("\n", body.Split('\n').Where(l => !l.Trim().StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))).Trim()
                    };
                }
            }
            catch (Exception ex)
            {
                error = "GitHub API: " + Describe(ex);
                return null;
            }
        }

        /// <summary>latest.txt (build=, sha256=, pext=, then the notes) is attached to each release by CI.</summary>
        private Release FetchFromLatestFile(out string error)
        {
            error = null;
            try
            {
                using (var http = NewClient(false, TimeSpan.FromSeconds(25)))
                using (var response = http.GetAsync($"https://github.com/{Owner}/{Repo}/releases/latest/download/latest.txt").GetAwaiter().GetResult())
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        error = $"github.com answered {(int)response.StatusCode} {response.ReasonPhrase} for latest.txt.";
                        return null;
                    }

                    var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    int build = 0;
                    string sha = null, name = null;
                    var notes = new StringBuilder();
                    var inNotes = false;
                    foreach (var raw in text.Replace("\r", string.Empty).Split('\n'))
                    {
                        if (inNotes)
                        {
                            notes.AppendLine(raw);
                            continue;
                        }

                        var line = raw.Trim();
                        if (line.Length == 0)
                        {
                            inNotes = true;
                        }
                        else if (line.StartsWith("build=", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(line.Substring(6).Trim(), out build);
                        }
                        else if (line.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
                        {
                            sha = line.Substring(7).Trim();
                        }
                        else if (line.StartsWith("pext=", StringComparison.OrdinalIgnoreCase))
                        {
                            name = line.Substring(5).Trim();
                        }
                    }

                    if (build <= 0 || string.IsNullOrEmpty(name))
                    {
                        error = "latest.txt didn't name a build.";
                        return null;
                    }

                    var tag = "build-" + build;
                    return new Release
                    {
                        Build = build,
                        Tag = tag,
                        PextUrl = $"https://github.com/{Owner}/{Repo}/releases/download/{tag}/{Uri.EscapeDataString(name)}",
                        Sha256 = sha,
                        Notes = notes.ToString().Trim()
                    };
                }
            }
            catch (Exception ex)
            {
                error = "github.com: " + Describe(ex);
                return null;
            }
        }

        private static string FindSha(string body)
        {
            string sha = null;
            foreach (var line in body.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
                {
                    sha = t.Substring(7).Trim().Trim('`');
                }
            }

            return sha;
        }

        /// <summary>The innermost useful message (HttpClient wraps the real cause, e.g. a TLS or DNS error).</summary>
        private static string Describe(Exception ex)
        {
            if (ex is TaskCanceledException || ex is OperationCanceledException)
            {
                return "no answer (timed out).";
            }

            var e = ex;
            while (e.InnerException != null)
            {
                e = e.InnerException;
            }

            return e == ex ? ex.Message : ex.Message + " " + e.Message;
        }

        private static HttpClient NewClient(bool apiJson = false, TimeSpan? timeout = null)
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            var http = new HttpClient { Timeout = timeout ?? TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AnikiHelper-Updater");
            http.DefaultRequestHeaders.Accept.ParseAdd(apiJson ? "application/vnd.github+json" : "application/octet-stream");
            return http;
        }

        private static string Trim(string s, int max)
        {
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }
}
