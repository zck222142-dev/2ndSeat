using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SecondSeat.Services
{
    /// <summary>
    /// Keeps track of which ATS / ETS2 camera is active by watching the camera keys 1–8 while
    /// the game is in front (Windows GetAsyncKeyState: reads key state, takes nothing from the game).
    /// Used alongside the picture-cut detection in VisionBrain, which catches camera switches from
    /// controllers and wheels too; the keys just give a definite camera number when used.
    /// </summary>
    public sealed class CameraWatcher : IDisposable
    {
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

        private const int VK_CONTROL = 0x11, VK_MENU = 0x12, VK_SHIFT = 0x10;
        private readonly Timer _timer;
        private readonly bool[] _down = new bool[9];

        /// <summary>Last camera key pressed (1–8), or 0 if none seen yet.</summary>
        public volatile int Current;
        public DateTime ChangedUtc { get; private set; } = DateTime.MinValue;

        public CameraWatcher() { _timer = new Timer(_ => Poll(), null, 0, 40); }

        private void Poll()
        {
            try
            {
                if (!GameFocus.IsGameInFront()) return;
                bool modifier = Pressed(VK_CONTROL) || Pressed(VK_MENU) || Pressed(VK_SHIFT);
                for (int k = 1; k <= 8; k++)
                {
                    bool now = Pressed(0x30 + k) || Pressed(0x60 + k);   // top-row digit or numpad
                    if (now && !_down[k] && !modifier) { Current = k; ChangedUtc = DateTime.UtcNow; }
                    _down[k] = now;
                }
            }
            catch { }
        }

        private static bool Pressed(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        public void Dispose() => _timer.Dispose();
    }
}
