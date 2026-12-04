using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SecondSeat.Brains;
using SecondSeat.Net;
using SecondSeat.Services;
using HaulCore.Map;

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
        public Horizon Horizon { get; init; } // what the map brain sees right now
        public string MapState { get; init; } // "ready", "loading", "not built", "building 40%: ..."
        public bool MapBuilding { get; init; }
        public bool MapStale { get; init; }    // game files changed since the map was built
        public string MapNotes { get; init; }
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
        public MapBrain Map => _map;
        private Horizon _horizon;
        private volatile string _mapState = "not built";
        private volatile bool _mapBuilding, _mapLoading, _mapStale;
        private string _mapTriedGame;
        private readonly VisionBrain _vision;
        public Recorder Recorder { get; } = new Recorder();
        public Trainer Trainer { get; }
        public int RememberedExits => _arbiter.Memory.Count;

        /// <summary>Training mode: you drive, 2S rides along and learns (see Trainer).</summary>
        public void ToggleTraining()
        {
            lock (_gate)
            {
                if (Trainer.On) { Trainer.Stop(); _arbiter.Shadow = false; return; }
                if (_arbiter.Mode != DriveMode.Off) return;   // only while you're driving
                _arbiter.Shadow = true;
                Trainer.Start(_settings);
            }
        }
        private int _loopCount;
        public VisionBrain Vision => _vision;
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
            Trainer = new Trainer(Recorder);
            _vision = new VisionBrain(settings, () => _link.Latest, () => _horizon);
            _vision.FrameProcessed += (f, rep) => Recorder.AddPicture(f, rep, _link.Latest, _horizon, _arbiter.Mode);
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
                        Horizon = _horizon,
                        MapState = _mapState,
                        MapBuilding = _mapBuilding,
                        MapStale = _mapStale,
                        MapNotes = _map.BuildNotes,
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
            // Plugins before 0.3.0 can't steer relative-steering (gamepad) setups at all.
            if (_link.PluginVersion != null && Version.TryParse(_link.PluginVersion, out var pv) && pv < new Version(0, 3, 0))
                return "The game is still running the old 2nd|Seat game plugin: restart the game so the new one loads";
            // Tell the plugin how this profile's controls expect steering (relative / absolute, sign).
            var controls = Services.GameControls.Read(_link.Latest?.Game ?? "ats");
            var problem = controls.Problem();
            if (problem != null) return problem;
            _link.Configure(controls.SteerRelative, controls.SteerSign);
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
                        _arbiter.LaneWidth = _settings.LaneWidth;
                        _arbiter.VisionFps = _settings.VisionFps;

                        var truck = _link.Latest;
                        if (truck != null) EnsureMapFor(truck.Game);
                        _map.LockLane = _arbiter.Mode != DriveMode.Off;
                        var horizon = truck == null ? null : _map.Look(truck);
                        _horizon = horizon;
                        var decision = _arbiter.Decide(truck, horizon, _vision.Latest);
                        _vision.SetDriveHints(_arbiter.PreferSplitSide, _arbiter.LaneChanging);
                        var kp = _arbiter.Keeper;
                        Recorder.KeeperNote = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.000},{1:0.0000},{2:0.00000},{3:0.0}",
                            kp.Offset, kp.HeadingError, kp.Curvature, _settings.VisionFar);
                        if (Recorder.Recording && ++_loopCount % 3 == 0) Recorder.AddTelemetry(truck, _arbiter.Mode, decision);

                        // The plugin let go by itself (game window lost focus, menu, watchdog).
                        if (_arbiter.Mode != DriveMode.Off && truck != null && !truck.Engaged
                            && DateTime.UtcNow - _engagedAtUtc > TimeSpan.FromMilliseconds(300))
                        {
                            decision = Decision.HandBack(truck.InputActive ? "The game plugin let go" : "Game window lost focus");
                        }
                        _why = decision.Why;
                        _targetSpeed = decision.TargetSpeed;

                        if (_arbiter.Mode == DriveMode.Off)
                        {
                            // Not driving: in training, this was 2S's shadow decision. Never sent.
                            if (Trainer.On) Trainer.Observe(truck, decision, _settings, DateTime.UtcNow);
                        }
                        else if (decision.Command is DriveCommand cmd)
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

        // ------------------------------------------------------------------ map

        private static GameInfo GameFor(string telemetryGame) => telemetryGame == "eut2" ? GameInstaller.Ets2 : GameInstaller.Ats;

        /// <summary>Loads the road network for the game being played (once), in the background.</summary>
        private void EnsureMapFor(string game)
        {
            if (string.IsNullOrEmpty(game) || _mapBuilding || _mapLoading) return;
            if (_map.Loaded && _map.Game == game) return;
            if (_mapTriedGame == game) return;   // tried already: not built yet
            _mapTriedGame = game;
            _mapLoading = true;
            _mapState = "loading...";
            Task.Run(() =>
            {
                try
                {
                    bool ok = _map.Load(game);
                    _mapState = ok ? $"ready ({_map.RoadCount:N0} roads)" : "not built";
                    CheckStale(game);
                }
                catch (Exception ex)
                {
                    Log.Write("Map load: " + ex);
                    _mapState = "couldn't load (see 2ndseat.log)";
                }
                finally { _mapLoading = false; }
            });
        }

        private void CheckStale(string game)
        {
            try
            {
                var folder = GameInstaller.FindGameFolder(GameFor(game));
                var id = RoadNet.ReadId(RoadNet.FileFor(game));
                _mapStale = folder != null && id != null && id != FullMapBuilder.Fingerprint(folder);
            }
            catch { _mapStale = false; }
        }

        /// <summary>
        /// Builds the lane map from the game's own files (SCS's own unpacking tool). Takes a few
        /// minutes. Uses the game being played, or ATS if none is connected.
        /// </summary>
        public async Task<string> BuildMapAsync()
        {
            if (_mapBuilding) return "Already building.";
            var game = _link.Latest?.Game ?? "ats";
            var info = GameFor(game);
            var folder = GameInstaller.FindGameFolder(info);
            if (folder == null) return $"Couldn't find {info.Name} in Steam on this PC.";

            Stop();
            _mapBuilding = true;
            _mapState = "building: starting...";
            try
            {
                await Task.Run(() => FullMapBuilder.BuildAsync(folder, info.Id,
                    p => _mapState = $"building {p.Fraction:P0}: {p.Text}",
                    Log.Write, CancellationToken.None, withRoadNet: true));
                _map.Unload();
                _mapTriedGame = null;   // load the new one
                _mapStale = false;
                _mapState = "built, loading...";
                return null;
            }
            catch (Exception ex)
            {
                Log.Write("Map build failed: " + ex);
                _mapState = "build failed: " + ex.Message;
                return "Map build failed: " + ex.Message;
            }
            finally { _mapBuilding = false; }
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
            try { _arbiter.Memory.SaveNow(); } catch { }
        }
    }
}
