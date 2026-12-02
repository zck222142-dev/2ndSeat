using System;
using SecondSeat.Core;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SecondSeat.Services
{
    public sealed class GameInfo
    {
        public GameInfo(string id, string name, string folderName, string processName)
        {
            Id = id; Name = name; FolderName = folderName; ProcessName = processName;
        }
        public string Id { get; }           // "ats" / "ets2"
        public string Name { get; }
        public string FolderName { get; }   // under steamapps\common
        public string ProcessName { get; }  // without .exe
    }

    public enum PluginInstallResult { Installed, InstalledRestartGame, AlreadyUpToDate, GameRunning, NoEmbeddedPlugin, Failed }

    /// <summary>Finds ETS2/ATS in Steam and installs the 2nd|Seat game plugin into it.</summary>
    public static class GameInstaller
    {
        public static readonly GameInfo Ats = new GameInfo("ats", "American Truck Simulator", "American Truck Simulator", "amtrucks");
        public static readonly GameInfo Ets2 = new GameInfo("ets2", "Euro Truck Simulator 2", "Euro Truck Simulator 2", "eurotrucks2");

        public static GameInfo Get(string id) => id == "ets2" ? Ets2 : Ats;

        /// <summary>Looks through every Steam library for the game. Returns null if not found.</summary>
        public static string FindGameFolder(GameInfo game)
        {
            foreach (var lib in SteamLibraries())
            {
                var folder = Path.Combine(lib, "steamapps", "common", game.FolderName);
                if (IsGameFolder(folder)) return folder;
            }
            return null;
        }

        public static bool IsGameFolder(string folder) =>
            !string.IsNullOrEmpty(folder) && Directory.Exists(Path.Combine(folder, "bin", "win_x64"));

        public static string PluginPath(string gameFolder) =>
            Path.Combine(gameFolder, "bin", "win_x64", "plugins", "secondseat.dll");

        public static bool IsGameRunning(GameInfo game) =>
            Process.GetProcessesByName(game.ProcessName).Length > 0;

        public static bool HasEmbeddedPlugin => OpenEmbedded() is Stream s && Close(s);

        private static bool Close(Stream s) { s.Dispose(); return true; }

        private static Stream OpenEmbedded() =>
            Assembly.GetExecutingAssembly().GetManifestResourceStream("secondseat.dll");

        public static bool IsPluginInstalled(string gameFolder) =>
            !string.IsNullOrEmpty(gameFolder) && File.Exists(PluginPath(gameFolder));

        /// <summary>Copies the plugin carried inside 2ndSeat.exe into the game (only if it changed).</summary>
        public static PluginInstallResult InstallPlugin(string gameFolder, GameInfo game)
        {
            using var embedded = OpenEmbedded();
            if (embedded == null) return PluginInstallResult.NoEmbeddedPlugin;

            byte[] data;
            using (var ms = new MemoryStream()) { embedded.CopyTo(ms); data = ms.ToArray(); }

            var target = PluginPath(gameFolder);
            try
            {
                foreach (var old in Directory.Exists(Path.GetDirectoryName(target))
                             ? Directory.GetFiles(Path.GetDirectoryName(target), "secondseat.dll.old-*") : Array.Empty<string>())
                    try { File.Delete(old); } catch { /* still in use by the game: next time */ }

                if (File.Exists(target) && SameHash(File.ReadAllBytes(target), data))
                    return PluginInstallResult.AlreadyUpToDate;

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.WriteAllBytes(target, data);
                return PluginInstallResult.Installed;
            }
            catch (IOException) when (IsGameRunning(game))
            {
                // The game has the old DLL open. Windows lets us rename an open DLL, so move it
                // aside and put the new one in place: the game picks it up next time it starts.
                try
                {
                    var aside = target + ".old-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    File.Move(target, aside);
                    File.WriteAllBytes(target, data);
                    return PluginInstallResult.InstalledRestartGame;
                }
                catch (Exception ex)
                {
                    Log.Write("Plugin swap while game running failed: " + ex.Message);
                    return PluginInstallResult.GameRunning;
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Write("Plugin install access denied: " + ex.Message);
                return PluginInstallResult.Failed;
            }
            catch (Exception ex)
            {
                Log.Write("Plugin install failed: " + ex);
                return PluginInstallResult.Failed;
            }
        }

        private static bool SameHash(byte[] a, byte[] b) =>
            SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b));

        // ---------------- Steam ----------------

        private static IEnumerable<string> SteamLibraries()
        {
            var found = new List<string>();
            var steam = SteamRoot();
            if (steam != null)
            {
                found.Add(steam);
                var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    try
                    {
                        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                            found.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                    }
                    catch { }
                }
            }

            // Common fallbacks if the registry is missing.
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                found.Add(Path.Combine(drive.RootDirectory.FullName, "SteamLibrary"));
                found.Add(Path.Combine(drive.RootDirectory.FullName, "Program Files (x86)", "Steam"));
                found.Add(Path.Combine(drive.RootDirectory.FullName, "Steam"));
            }
            return found.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists);
        }

        private static string SteamRoot()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                var path = key?.GetValue("SteamPath") as string;
                if (!string.IsNullOrEmpty(path)) return path.Replace('/', '\\');
            }
            catch { }
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
                return key?.GetValue("InstallPath") as string;
            }
            catch { return null; }
        }
    }
}
