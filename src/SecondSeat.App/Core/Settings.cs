using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace SecondSeat.Core
{
    /// <summary>Things you can put on a key.</summary>
    public static class HotkeyActions
    {
        public const string LaneAssist = "lane_assist";
        public const string Full = "full";
        public const string Stop = "stop";
        public const string SpeedUp = "speed_up";
        public const string SpeedDown = "speed_down";
        public const string GapUp = "gap_up";
        public const string GapDown = "gap_down";
        public const string InputTest = "input_test";

        /// <summary>(id, label shown in the app), in display order.</summary>
        public static readonly (string Id, string Label)[] All =
        {
            (LaneAssist, "Lane assist on / off"),
            (Full,       "Full drive on / off"),
            (Stop,       "STOP (hand back now)"),
            (SpeedUp,    "Set speed +"),
            (SpeedDown,  "Set speed -"),
            (GapUp,      "Following gap +"),
            (GapDown,    "Following gap -"),
            (InputTest,  "Run input test"),
        };
    }

    /// <summary>A key plus optional Ctrl / Alt / Shift / Win.</summary>
    public sealed class Hotkey
    {
        public Key Key { get; set; }
        public ModifierKeys Modifiers { get; set; }

        public Hotkey() { }
        public Hotkey(Key key, ModifierKeys mods = ModifierKeys.None) { Key = key; Modifiers = mods; }

        public override string ToString()
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            parts.Add(KeyName(Key));
            return string.Join(" + ", parts);
        }

        private static string KeyName(Key k) => k switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(k - Key.D0)).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (int)(k - Key.NumPad0),
            Key.OemPlus => "=",
            Key.OemMinus => "-",
            Key.Pause => "Pause",
            Key.Next => "Page Down",
            Key.Prior => "Page Up",
            _ => k.ToString(),
        };
    }

    /// <summary>Saved in %AppData%\2ndSeat\settings.json.</summary>
    public sealed class Settings
    {
        public Dictionary<string, Hotkey> Hotkeys { get; set; } = Defaults();

        /// <summary>Speed for full drive, m/s. Limits and the map can only lower it.</summary>
        public double SetSpeed { get; set; } = 25;   // ≈ 56 mph / 90 km/h

        /// <summary>Following distance in seconds.</summary>
        public double TimeGap { get; set; } = 3.0;

        /// <summary>Defaults picked to stay clear of the game's own keys. Change them in the app.</summary>
        public static Dictionary<string, Hotkey> Defaults() => new Dictionary<string, Hotkey>
        {
            [HotkeyActions.LaneAssist] = new Hotkey(Key.L, ModifierKeys.Control | ModifierKeys.Alt),
            [HotkeyActions.Full]       = new Hotkey(Key.A, ModifierKeys.Control | ModifierKeys.Alt),
            [HotkeyActions.Stop]       = new Hotkey(Key.Pause),
            [HotkeyActions.SpeedUp]    = new Hotkey(Key.Up, ModifierKeys.Control | ModifierKeys.Alt),
            [HotkeyActions.SpeedDown]  = new Hotkey(Key.Down, ModifierKeys.Control | ModifierKeys.Alt),
            [HotkeyActions.GapUp]      = new Hotkey(Key.Right, ModifierKeys.Control | ModifierKeys.Alt),
            [HotkeyActions.GapDown]    = new Hotkey(Key.Left, ModifierKeys.Control | ModifierKeys.Alt),
            [HotkeyActions.InputTest]  = new Hotkey(Key.T, ModifierKeys.Control | ModifierKeys.Alt),
        };

        private static string FilePath => Path.Combine(AppInfo.DataDir, "settings.json");

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
                    s.Hotkeys ??= new Dictionary<string, Hotkey>();
                    // Actions added in newer versions get their default key (unless that key is taken).
                    foreach (var (id, hk) in Defaults())
                        if (!s.Hotkeys.ContainsKey(id) && !s.Hotkeys.Values.Any(v => v?.Key == hk.Key && v.Modifiers == hk.Modifiers))
                            s.Hotkeys[id] = hk;
                    return s;
                }
            }
            catch (Exception ex) { Log.Write("Settings unreadable, using defaults: " + ex.Message); }
            return new Settings();
        }

        public void Save()
        {
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json)); }
            catch (Exception ex) { Log.Write("Settings save failed: " + ex.Message); }
        }
    }
}
