using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SecondSeat.Services
{
    /// <summary>
    /// The game only takes 2nd|Seat's inputs while its window is in front, so after you
    /// click a button in 2nd|Seat this puts the game back in front for you.
    /// Windows allows that because 2nd|Seat is the window you just clicked.
    /// </summary>
    public static class GameFocus
    {
        private static readonly string[] GameProcesses = { "amtrucks", "eurotrucks2" };

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

        private const int SW_RESTORE = 9;

        private static IntPtr FindGameWindow()
        {
            foreach (var name in GameProcesses)
                foreach (var p in Process.GetProcessesByName(name))
                    if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
            return IntPtr.Zero;
        }

        public static bool IsGameInFront()
        {
            var game = FindGameWindow();
            return game != IntPtr.Zero && GetForegroundWindow() == game;
        }

        /// <summary>Returns false if the game isn't running.</summary>
        public static bool BringToFront()
        {
            var game = FindGameWindow();
            if (game == IntPtr.Zero) return false;
            if (IsIconic(game)) ShowWindow(game, SW_RESTORE);
            return SetForegroundWindow(game);
        }
    }
}
