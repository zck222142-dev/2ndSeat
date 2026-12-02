using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SecondSeat.Brains;
using SecondSeat.Net;
using SecondSeat.Services;

namespace SecondSeat.Core
{
    /// <summary>Snapshot of what 2nd|Seat is doing, for the window and (later) the phone page.</summary>
    public sealed class EngineStatus
    {
        public bool GameConnected { get; init; }
        public DriveMode Mode { get; init; }
        public TruckState Truck { get; init; }
        public string LastHandBack { get; init; }
        public DateTime LastHandBackUtc { get; init; }
        public IReadOnlyList<string> Why { get; init; }
        public double TargetSpeed { get; init; }
        public bool TestRunning { get; init; }
        public bool Starting { get; init; }   // bringing the game to the front before engaging
    }

    /// <summary>
    /// The driving loop: 60 times a second, ask the brains, then drive or hand back.
    /// Runs on its own thread so the window can never slow it down.
    /// </summary>
    public sealed class Engine : IDisposable
    {
        private const int LoopHz = 60;

        public event Action<string> Notice;
        /// <summary>Raised (on the engine thread) when it hands control back.</summary>
        public event Action<string> HandedBack;

        private readonly PluginLink _link = new PluginLink();
        private readonly MapBrain _map = new MapBrain();
        private readonly IVisionBrain _vision = new VisionBrain();
        private readonly Arbiter _arbiter = new Arbiter();
        private readonly Settings _settings;
        private readonly object _gate = new object();

        private Thread _thread;
        private volatile bool _run;
        private volatile bool _testRunning;
        private volatile bool _starting;
        private DateTime _engagedAtUtc;
        private string _lastHandBack;
        private DateTime _lastHandBackUtc;
        private IReadOnlyList<string> _why = Array.Empty<string>();
        private double _targetSpeed;

        public Engine(Settings settings)
        {
            _settings = settings;
            _link.Notice += m => Notice?.Invoke(m);
        }

        public void Start()
        {
            _link.Start();
            _vision.Start();
            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "2ndSeat drive loop", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public EngineStatus Status
        {
            get
            {
                lock (_gate)
                    return new EngineStatus
                    {
                        GameConnected = _link.Connected,
                        Mode = _arbiter.Mode,
                        Truck = _link.Latest,
                        LastHandBack = _lastHandBack,
                        LastHandBackUtc = _lastHandBackUtc,
                        Why = _why,
                        TargetSpeed = _targetSpeed,
                        TestRunning = _testRunning,
                        Starting = _starting,
                    };
            }
        }

        /// <summary>Turn a mode on, or off if it's already on. Turning on brings the game to
        /// the front first (it only takes our inputs then), then arms the plugin.</summary>
        public async void Toggle(DriveMode mode)
        {
            lock (_gate)
            {
                if (_testRunning || _starting) return;
                if (_arbiter.Mode == mode) { Stop(); return; }
                if (_arbiter.Mode != DriveMode.Off)
                {
                    _arbiter.Mode = mode;   // switching between lane assist and full: already armed
                    return;
                }
                _starting = true;
            }

            string failure = await PrepareGameAsync();
            lock (_gate)
            {
                _starting = false;
                if (failure != null) { SetHandBack(failure); }
                else
                {
                    _link.Engage();
                    _engagedAtUtc = DateTime.UtcNow;
                    _lastHandBack = null;
                    _arbiter.Mode = mode;
                }
            }
            if (failure != null) HandedBack?.Invoke(failure);
        }

        /// <summary>Puts the game in front and waits until it takes our inputs. Returns an error or null.</summary>
        private async Task<string> PrepareGameAsync()
        {
            if (!_link.Connected) return "The game isn't connected";
            GameFocus.BringToFront();
            var end = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < end)
            {
                if (_link.Latest is { InputActive: true, Paused: false } && GameFocus.IsGameInFront()) return null;
                await Task.Delay(50);
            }
            return _link.Latest?.Paused == true ? "Game is paused" : "Couldn't bring the game to the front";
        }

        private void SetHandBack(string reason)
        {
            _lastHandBack = reason;
            _lastHandBackUtc = DateTime.UtcNow;
        }

        public void Stop()
        {
            lock (_gate)
            {
                _arbiter.Mode = DriveMode.Off;
                _link.Release();
            }
        }

        private void Loop()
        {
            var tick = TimeSpan.FromSeconds(1.0 / LoopHz);
            var clock = Stopwatch.StartNew();
            var next = clock.Elapsed;

            while (_run)
            {
                if (!_testRunning)
                {
                    string handBack = null;
                    lock (_gate)
                    {
                        _arbiter.SetSpeed = _settings.SetSpeed;
                        _arbiter.TimeGapSeconds = _settings.TimeGap;

                        var truck = _link.Latest;
                        var decision = _arbiter.Decide(truck, truck == null ? null : _map.Look(truck), _vision.Latest);

                        // The plugin let go by itself (game window lost focus, menu, watchdog).
                        if (_arbiter.Mode != DriveMode.Off && truck != null && !truck.Engaged
                            && DateTime.UtcNow - _engagedAtUtc > TimeSpan.FromMilliseconds(300))
                        {
                            decision = Decision.HandBack(truck.InputActive ? "The game plugin let go" : "Game window lost focus");
                        }
                        _why = decision.Why;
                        _targetSpeed = decision.TargetSpeed;

                        if (decision.Command is DriveCommand cmd)
                        {
                            _link.Drive(cmd);
                        }
                        else if (_arbiter.Mode != DriveMode.Off)
                        {
                            _link.Release();
                            _arbiter.Mode = DriveMode.Off;   // never re-engage by itself
                            SetHandBack(decision.HandBackReason);
                            handBack = decision.HandBackReason;
                        }
                    }
                    if (handBack != null) HandedBack?.Invoke(handBack);
                }

                next += tick;
                var wait = next - clock.Elapsed;
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                else next = clock.Elapsed;   // fell behind: don't try to catch up
            }
        }

        /// <summary>
        /// Steers right, left, then centre while stopped. Returns lines describing what the
        /// game applied, so we can confirm the plugin's controls work and which way is which.
        /// </summary>
        public async Task<List<string>> InputTestAsync()
        {
            var lines = new List<string>();
            var s = _link.Latest;
            if (s == null) { lines.Add("The game isn't connected yet."); return lines; }
            if (Math.Abs(s.Speed) > 0.5f) { lines.Add("Stop the truck first."); return lines; }

            Stop();
            _testRunning = true;
            try
            {
                var failure = await PrepareGameAsync();
                if (failure != null) { lines.Add(failure + "."); return lines; }
                _link.Engage();

                foreach (var steer in new[] { 0.3f, -0.3f, 0f })
                {
                    var end = DateTime.UtcNow.AddSeconds(1.5);
                    while (DateTime.UtcNow < end)
                    {
                        _link.Drive(new DriveCommand(steer, 0, 0));
                        await Task.Delay(1000 / LoopHz);
                    }
                    var now = _link.Latest;
                    lines.Add($"Sent {steer:+0.00;-0.00;0.00}  →  input {now?.InSteer:0.000}   effective {now?.EffSteer:0.000}");
                }
            }
            finally
            {
                _link.Release();
                _testRunning = false;
            }
            lines.Add("If 'effective' followed what was sent, the controls work. +0.30 should turn the wheel left.");
            return lines;
        }

        public void Dispose()
        {
            _run = false;
            _thread?.Join(500);
            _link.Dispose();
            _vision.Dispose();
        }
    }
}
