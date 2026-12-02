using System;
using SecondSeat.Core;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SecondSeat.Services
{
    public sealed class UpdateInfo
    {
        public string Tag { get; set; }
        public Version Version { get; set; }
        public string DownloadUrl { get; set; }
        public bool IsNewer { get; set; }
    }

    /// <summary>
    /// One-press updates from the public GitHub releases.
    /// Check: ask GitHub for the latest release. Update: download the new 2ndSeat.exe,
    /// then a tiny helper script waits for this app to close, swaps the file and restarts it.
    /// </summary>
    public static class Updater
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("2ndSeat/" + AppInfo.Version.ToString(3));
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return http;
        }

        public static async Task<UpdateInfo> CheckAsync()
        {
            try
            {
                var url = $"https://api.github.com/repos/{AppInfo.RepoOwner}/{AppInfo.RepoName}/releases/latest";
                using var resp = await Http.GetAsync(url).ConfigureAwait(false);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return new UpdateInfo { IsNewer = false };   // no releases yet
                if (!resp.IsSuccessStatusCode) return null;

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                var root = doc.RootElement;
                var tag = root.GetProperty("tag_name").GetString() ?? "";
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return new UpdateInfo { IsNewer = false };

                string downloadUrl = null;
                if (root.TryGetProperty("assets", out var assets))
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        if (string.Equals(a.GetProperty("name").GetString(), AppInfo.ReleaseAssetName, StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = a.GetProperty("browser_download_url").GetString();
                            break;
                        }
                    }
                }

                var current = AppInfo.Version;
                var normalized = new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
                return new UpdateInfo
                {
                    Tag = tag,
                    Version = normalized,
                    DownloadUrl = downloadUrl,
                    IsNewer = downloadUrl != null && normalized > current,
                };
            }
            catch (Exception ex)
            {
                Log.Write("Update check failed: " + ex.Message);
                return null;
            }
        }

        public static async Task<bool> DownloadAndRestartAsync(UpdateInfo info, Action<int> progress)
        {
            try
            {
                var tempExe = Path.Combine(Path.GetTempPath(), "2ndSeat_update.exe");
                using (var resp = await Http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    var total = resp.Content.Headers.ContentLength ?? 0;
                    using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using var dst = File.Create(tempExe);
                    var buffer = new byte[81920];
                    long done = 0;
                    int read, lastPct = -1;
                    while ((read = await src.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                        done += read;
                        if (total > 0)
                        {
                            var pct = (int)(done * 100 / total);
                            if (pct != lastPct) { lastPct = pct; progress?.Invoke(pct); }
                        }
                    }
                }

                // Sanity check: a real build is several MB.
                if (new FileInfo(tempExe).Length < 1_000_000) throw new IOException("Downloaded file looks wrong.");

                LaunchSwapScript(tempExe, AppInfo.ExePath);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("Update download failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>Writes and starts a hidden .cmd that replaces the exe once this process exits.</summary>
        public static void LaunchSwapScript(string newExe, string targetExe)
        {
            var pid = Environment.ProcessId;
            var script = Path.Combine(Path.GetTempPath(), "2ndSeat_update.cmd");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine(":wait");
            sb.AppendLine($"tasklist /FI \"PID eq {pid}\" | find \"{pid}\" >nul && (timeout /t 1 /nobreak >nul & goto wait)");
            sb.AppendLine("set tries=0");
            sb.AppendLine(":copy");
            sb.AppendLine($"copy /Y \"{newExe}\" \"{targetExe}\" >nul");
            sb.AppendLine("if errorlevel 1 (set /a tries+=1 & timeout /t 1 /nobreak >nul & if %tries% lss 15 goto copy)");
            sb.AppendLine($"del \"{newExe}\" >nul 2>&1");
            sb.AppendLine($"start \"\" \"{targetExe}\"");
            sb.AppendLine("del \"%~f0\" >nul 2>&1");
            File.WriteAllText(script, sb.ToString(), Encoding.ASCII);

            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
    }
}
