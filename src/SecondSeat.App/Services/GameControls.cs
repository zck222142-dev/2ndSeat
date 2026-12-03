using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SecondSeat.Core;

namespace SecondSeat.Services
{
    /// <summary>
    /// What the player's own controls.sii says about steering, so the plugin can feed the
    /// game the way this profile expects:
    ///  - relative steering (c_relatsteer = 1, gamepads): the axis is how fast the wheel turns
    ///  - absolute (wheels, some setups): the axis is where the wheel is
    ///  - the sign 2S's channel has in the steering mix ("- semantical.steering" = -1)
    /// Reads the most recently changed profile (the one you played last).
    /// </summary>
    public sealed class GameControls
    {
        public string File;
        public bool Found;
        public bool SteerRelative = true;
        public float SteerSign = -1;
        public bool HasSteerChannel = true;
        public bool HasThrottleChannel = true;
        public bool HasBrakeChannel = true;

        private static GameControls _cached;
        private static string _cachedKey;

        public static GameControls Read(string game)
        {
            string folder = game == "eut2" ? "Euro Truck Simulator 2" : "American Truck Simulator";
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), folder);
            FileInfo newest = null;
            foreach (var sub in new[] { "steam_profiles", "profiles" })
            {
                var dir = Path.Combine(root, sub);
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "controls.sii", SearchOption.AllDirectories).Select(p => new FileInfo(p)))
                        if (newest == null || f.LastWriteTimeUtc > newest.LastWriteTimeUtc) newest = f;
                }
                catch (Exception) { }
            }
            if (newest == null) return new GameControls();

            string key = newest.FullName + "|" + newest.LastWriteTimeUtc.Ticks;
            if (key == _cachedKey && _cached != null) return _cached;

            var r = new GameControls { File = newest.FullName };
            try
            {
                var text = System.IO.File.ReadAllText(newest.FullName);
                if (!text.Contains("config_lines")) return r;   // not plain text: keep defaults
                r.Found = true;

                var rel = Regex.Match(text, @"constant\s+c_relatsteer\s+([-0-9.]+)");
                if (rel.Success && double.TryParse(rel.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    r.SteerRelative = v >= 0.5;

                var steer = MixLine(text, "steering");
                var m = steer == null ? null : Regex.Match(steer, @"([-+])?\s*semantical\.steering\b");
                r.HasSteerChannel = m != null && m.Success;
                if (r.HasSteerChannel) r.SteerSign = m.Groups[1].Value == "-" ? -1 : 1;

                r.HasThrottleChannel = MixLine(text, "aforward")?.Contains("semantical.aforward") ?? false;
                r.HasBrakeChannel = MixLine(text, "abackward")?.Contains("semantical.abackward") ?? false;
                Log.Write($"Controls: {newest.FullName} relative={r.SteerRelative} sign={r.SteerSign} steer={r.HasSteerChannel} throttle={r.HasThrottleChannel} brake={r.HasBrakeChannel}");
            }
            catch (Exception ex) { Log.Write("Controls: couldn't read " + newest.FullName + ": " + ex.Message); }

            _cached = r; _cachedKey = key;
            return r;
        }

        private static string MixLine(string text, string name)
        {
            var m = Regex.Match(text, "\"mix " + Regex.Escape(name) + " `([^`]*)`\"");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>A problem worth stopping for, or null.</summary>
        public string Problem()
        {
            if (!Found) return null;
            if (!HasSteerChannel)
                return "Your game controls don't listen to 2nd|Seat's steering. In the game: Options → Controls → Reset to defaults (or re-run the input wizard), then try again";
            return null;
        }
    }
}
