using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SecondSeat.Brains;
using SecondSeat.Core;
using SecondSeat.Net;
using SecondSeat.Services;

namespace SecondSeat
{
    /// <summary>
    /// Development console for 2nd|Seat (2S). A proper window and the phone page come later.
    ///
    /// Keys:
    ///   T      input test (truck must be stopped): steers right, left, centre and shows
    ///          what the game applied. Use it to confirm the plugin's controls work.
    ///   1      lane assist     2  full (needs vision)     SPACE  off     Q  quit
    ///   U      update to the newest release (when one is offered)
    /// </summary>
    public static class Program
    {
        private const int LoopHz = 60;

        public static void Main()
        {
            Console.Title = "2nd|Seat";
            Console.WriteLine($"2nd|Seat (2S) {AppInfo.VersionText}: map + vision driving assist");
            Console.WriteLine("This is a game assist only. Stay at the controls; the brake always takes over.\n");

            var warnings = ResourceCheck.Warnings();
            if (warnings.Count > 0)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Before you drive:");
                foreach (var w in warnings) Console.WriteLine("  - " + w);
                Console.ResetColor();
                Console.WriteLine();
            }

            InstallGamePlugins();

            UpdateInfo update = null;
            _ = Task.Run(async () =>
            {
                update = await Updater.CheckAsync();
                if (update?.IsNewer == true)
                {
                    Console.ForegroundColor = ConsoleColor.Cyan;
                    Console.WriteLine($"Update {update.Tag} is available. Press U to update now.");
                    Console.ResetColor();
                }
            });

            using var link = new PluginLink();
            link.Notice += msg => Console.WriteLine("[game] " + msg);
            link.Start();

            var map = new MapBrain();
            using IVisionBrain vision = new VisionBrain();
            vision.Start();
            var arbiter = new Arbiter();

            Console.WriteLine("Keys: T input test | 1 lane assist | 2 full | SPACE off | U update | Q quit\n");

            string lastReason = null;
            var tick = TimeSpan.FromSeconds(1.0 / LoopHz);
            var clock = Stopwatch.StartNew();
            var next = clock.Elapsed;

            while (true)
            {
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(true).Key;
                    if (key == ConsoleKey.Q) break;
                    if (key == ConsoleKey.Spacebar) { arbiter.Mode = DriveMode.Off; link.Release(); Console.WriteLine("Off."); }
                    if (key == ConsoleKey.D1) { arbiter.Mode = DriveMode.LaneAssist; Console.WriteLine("Lane assist requested."); }
                    if (key == ConsoleKey.D2) { arbiter.Mode = DriveMode.Full; Console.WriteLine("Full requested."); }
                    if (key == ConsoleKey.T) { arbiter.Mode = DriveMode.Off; InputTest(link); }
                    if (key == ConsoleKey.U)
                    {
                        if (update?.IsNewer != true) { Console.WriteLine("No update available."); continue; }
                        arbiter.Mode = DriveMode.Off;
                        link.Release();
                        Console.WriteLine($"Downloading {update.Tag}...");
                        if (Updater.DownloadAndRestartAsync(update, null).GetAwaiter().GetResult())
                        {
                            Console.WriteLine("Restarting with the new version.");
                            return;
                        }
                        Console.WriteLine("Update failed (see 2ndseat.log). Still on the current version.");
                    }
                }

                var truck = link.Latest;
                var decision = arbiter.Decide(truck, truck == null ? null : map.Look(truck), vision.Latest);

                if (decision.Command is DriveCommand cmd)
                {
                    link.Drive(cmd);
                    lastReason = null;
                }
                else if (arbiter.Mode != DriveMode.Off)
                {
                    link.Release();
                    arbiter.Mode = DriveMode.Off;   // never re-engage by itself
                    if (decision.HandBackReason != lastReason)
                    {
                        Console.ForegroundColor = ConsoleColor.Red;
                        Console.WriteLine("Your truck: " + decision.HandBackReason);
                        Console.ResetColor();
                        lastReason = decision.HandBackReason;
                    }
                }

                next += tick;
                var wait = next - clock.Elapsed;
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                else next = clock.Elapsed;   // fell behind: don't try to catch up
            }

            link.Release();
        }

        /// <summary>
        /// Puts the plugin carried inside 2ndSeat.exe into every ATS / ETS2 found in Steam.
        /// Runs every start, so an app update also updates the plugin.
        /// </summary>
        private static void InstallGamePlugins()
        {
            foreach (var game in new[] { GameInstaller.Ats, GameInstaller.Ets2 })
            {
                var folder = GameInstaller.FindGameFolder(game);
                if (folder == null) continue;
                var result = GameInstaller.InstallPlugin(folder, game);
                switch (result)
                {
                    case PluginInstallResult.Installed:
                        Console.WriteLine($"{game.Name}: game plugin installed."); break;
                    case PluginInstallResult.InstalledRestartGame:
                        Console.WriteLine($"{game.Name}: game plugin updated. Restart the game to load it."); break;
                    case PluginInstallResult.AlreadyUpToDate:
                        break;
                    case PluginInstallResult.NoEmbeddedPlugin:
                        Console.WriteLine("Dev build without the game plugin inside: copy secondseat.dll yourself."); return;
                    default:
                        Console.WriteLine($"{game.Name}: couldn't install the game plugin ({result}). See 2ndseat.log."); break;
                }
            }
        }

        /// <summary>Steer right, left, then centre while stopped, printing what the game applied.</summary>
        private static void InputTest(PluginLink link)
        {
            var s = link.Latest;
            if (s == null) { Console.WriteLine("Input test: game not connected."); return; }
            if (Math.Abs(s.Speed) > 0.5f) { Console.WriteLine("Input test: stop the truck first."); return; }

            Console.WriteLine("Input test: steering +0.3, then -0.3, then centre...");
            foreach (var steer in new[] { 0.3f, -0.3f, 0f })
            {
                var end = DateTime.UtcNow.AddSeconds(1.5);
                while (DateTime.UtcNow < end)
                {
                    link.Drive(new DriveCommand(steer, 0, 0));
                    Thread.Sleep(1000 / LoopHz);
                }
                var now = link.Latest;
                Console.WriteLine($"  sent {steer,5:0.00} -> input {now?.InSteer,6:0.000}  effective {now?.EffSteer,6:0.000}");
            }
            link.Release();
            Console.WriteLine("If 'effective' followed what was sent, the controls work. Note which way +0.3 turned the wheel.");
        }
    }
}
