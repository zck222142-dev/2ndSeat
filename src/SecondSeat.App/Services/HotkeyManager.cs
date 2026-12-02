using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using SecondSeat.Core;

namespace SecondSeat.Services
{
    /// <summary>
    /// System-wide hotkeys (Windows RegisterHotKey), so they work while the game has focus.
    /// A key taken here doesn't reach the game, which is why the defaults use Ctrl + Alt.
    /// </summary>
    public sealed class HotkeyManager : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public event Action<string> Pressed;

        private readonly HwndSource _source;
        private readonly Dictionary<int, string> _byId = new Dictionary<int, string>();
        private int _nextId = 1;

        public HotkeyManager(Window window)
        {
            var handle = new WindowInteropHelper(window).EnsureHandle();
            _source = HwndSource.FromHwnd(handle);
            _source.AddHook(WndProc);
        }

        /// <summary>Registers every bind. Returns the actions whose key couldn't be taken
        /// (another program already owns it).</summary>
        public List<string> Apply(IDictionary<string, Hotkey> binds)
        {
            Clear();
            var failed = new List<string>();
            foreach (var (action, hk) in binds)
            {
                if (hk == null || hk.Key == Key.None) continue;
                int id = _nextId++;
                uint vk = (uint)KeyInterop.VirtualKeyFromKey(hk.Key);
                if (RegisterHotKey(_source.Handle, id, ToNative(hk.Modifiers) | MOD_NOREPEAT, vk))
                    _byId[id] = action;
                else
                    failed.Add(action);
            }
            return failed;
        }

        public void Clear()
        {
            foreach (var id in _byId.Keys) UnregisterHotKey(_source.Handle, id);
            _byId.Clear();
        }

        private static uint ToNative(ModifierKeys m) =>
            (m.HasFlag(ModifierKeys.Alt) ? MOD_ALT : 0) |
            (m.HasFlag(ModifierKeys.Control) ? MOD_CONTROL : 0) |
            (m.HasFlag(ModifierKeys.Shift) ? MOD_SHIFT : 0) |
            (m.HasFlag(ModifierKeys.Windows) ? MOD_WIN : 0);

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && _byId.TryGetValue(wParam.ToInt32(), out var action))
            {
                handled = true;
                Pressed?.Invoke(action);
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            Clear();
            _source.RemoveHook(WndProc);
        }
    }
}
