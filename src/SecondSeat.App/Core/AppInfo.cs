using System;
using System.IO;
using System.Reflection;

namespace SecondSeat.Core
{
    public static class AppInfo
    {
        public const string RepoOwner = "zck222142-dev";
        public const string RepoName = "2ndSeat";
        public const string ReleaseAssetName = "2ndSeat.exe";

        // Ports (HaulDeck uses 47800-47805, so both apps can run side by side)
        public const int GamePluginPort = 47811; // app <-> game plugin (localhost)
        public const int PhonePort = 47815;      // phone page (home network)

        public static Version Version
        {
            get
            {
                var v = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
                return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
            }
        }

        public static string VersionText => Version.Major == 0 && Version.Minor == 0 && Version.Build == 0
            ? "dev build"
            : "v" + Version.ToString(3);

        public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "2ndSeat.exe");

        public static string DataDir
        {
            get
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "2ndSeat");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }
    }

    public static class Log
    {
        private static readonly object Gate = new object();

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                    File.AppendAllText(Path.Combine(AppInfo.DataDir, "2ndseat.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch { /* logging must never crash the app */ }
        }
    }
}
