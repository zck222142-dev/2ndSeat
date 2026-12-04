using System;
using System.Collections.Generic;
using System.Diagnostics;
using SecondSeat.Control;
using SecondSeat.Core;
using SecondSeat.Services;
using SecondSeat.Vision;

namespace SecondSeat.Brains
{
    /// <summary>
    /// What vision sees right now: the brain that makes the final call.
    /// </summary>
    public sealed class VisionReport
    {
        public DateTime CapturedUtc { get; init; }

        /// <summary>0..1: how sure vision is about this picture. Low = dark, lines worn, odd scene.</summary>
        public float Confidence { get; init; }

        /// <summary>Short reason for the window: "Both lines", "Too dark to see the lines"...</summary>
        public string Status { get; init; }

        /// <summary>Truck's sideways offset from the lane centre, metres (left positive). Null if lanes not seen.</summary>
        public float? LaneOffset { get; init; }

        /// <summary>Lane centre ahead in world coordinates (nearest first), from what vision sees.</summary>
        public IReadOnlyList<PathPoint> LanePath { get; init; }

        /// <summary>Furthest distance ahead the lane path reaches, metres.</summary>
        public double SeeDistance { get; init; }

        // Coming in later versions (cars, lights, hazards); always empty for now.
        public float? LeadDistance { get; init; }
        public float? LeadClosingSpeed { get; init; }
        public bool LeadBrakeLights { get; init; }
        public bool CutIn { get; init; }
        public bool StopLight { get; init; }
        public float? StopLightDistance { get; init; }
        public bool Hazard { get; init; }
        public string HazardKind { get; init; }

        /// <summary>How well the picture matches the calibrated camera view (1 = same), and the hill adjustment.</summary>
        public double ViewMatch { get; init; } = 1;
        public double PitchOffset { get; init; }
        public int LaneJumps { get; init; }        // how many times our lane jumped to a neighbour so far
        public int LastJumpDir { get; init; }      // +1 = to the left, -1 = to the right

        /// <summary>The detector's raw result (top-down picture, lines), for the window.</summary>
        public LaneResult Lane { get; init; }

        /// <summary>Road layout from the latest second look (every few pictures).</summary>
        public SceneLayout Scene { get; init; }
    }

    public interface IVisionBrain : IDisposable
    {
        VisionReport Latest { get; }
        double FramesPerSecond { get; }
        double ProcessMs { get; }
        string CaptureState { get; }
        void Start();
    }

    /// <summary>
    /// Captures the game window at the chosen scan rate and finds the lane in each picture.
    /// Starts capturing by itself when the game window appears.
    /// </summary>
    public sealed class VisionBrain : IVisionBrain
    {
        private readonly Settings _settings;
        private readonly Func<TruckState> _truck;
        private readonly Func<Horizon> _map;
        private readonly GameCapture _capture = new GameCapture();
        private readonly LaneDetector _detector = new LaneDetector();
        private readonly DistanceScale _scale = new DistanceScale();
        private DateTime _lastScaleSaveUtc = DateTime.MinValue;
        /// <summary>How far the view reaches, measured from lane dashes (null until enough are seen).</summary>
        public double? MeasuredFar => _scale.RowsPerMetre is double r ? _settings.VisionNear + (LaneDetector.H - 1) / r : null;

        /// <summary>From the arbiter: which branch to take at a split, and whether a lane change is under way.</summary>
        public void SetDriveHints(int preferSplitSide, bool laneChanging)
        {
            _detector.PreferSplitSide = preferSplitSide;
            _detector.LaneChanging = laneChanging;
        }
        private readonly SceneAnalyzer _scene = new SceneAnalyzer();
        private SceneLayout _lastScene;
        private double _viewMatch = 1;

        // ---- camera switch detection ----
        private const double CutBelow = 0.25;          // whole-picture similarity between pictures; driving stays far above
        private float[] _lastThumb;
        private int _lastCamKey;
        private bool _verifying = true;                // start out unproven (could be in any camera)
        private DateTime _verifySince = DateTime.UtcNow;
        private int _healthy, _linesSeen;
        private bool _afterCut;                         // false = just started / back from a menu, true = the picture jumped
        private bool _wasPaused;
        private DateTime _resumedUtc = DateTime.MinValue;
        private double _goodCentre = double.NaN, _goodWidth = double.NaN, _lastCentre = double.NaN;

        private void OnPictureCut()
        {
            if (!_verifying) { _verifying = true; _verifySince = DateTime.UtcNow; _healthy = 0; _linesSeen = 0; _afterCut = (DateTime.UtcNow - _resumedUtc).TotalSeconds > 2; }
        }

        /// <summary>
        /// After a camera switch (or at start): only trust vision again once it clearly sees a lane
        /// for about a second, steady, the usual width, and agreeing with the map. If the lane right
        /// after the switch is exactly where it was before, it was the same camera (an overpass
        /// flash, say) and it carries straight on. Returns a message while not trusted, else null.
        /// </summary>
        private string CheckView(LaneResult lane)
        {
            bool both = lane.LeftReal && lane.RightReal && lane.Center.Valid;
            double centre = lane.Center.Valid ? lane.Center.X(0) : double.NaN;
            double width = lane.Left.Valid && lane.Right.Valid ? lane.Right.X(0) - lane.Left.X(0) : double.NaN;
            bool mapOk = !(lane.Status ?? "").Contains("doesn't match the map");

            if (_verifying)
            {
                // Same lane as just before the switch: same camera.
                if (both && !double.IsNaN(_goodCentre) && Math.Abs(centre - _goodCentre) < LaneDetector.LanePx * 0.2 &&
                    Math.Abs(width - _goodWidth) < LaneDetector.LanePx * 0.15 && (DateTime.UtcNow - _verifySince).TotalSeconds < 0.5)
                    _verifying = false;
                else
                {
                    bool steady = !double.IsNaN(_lastCentre) && !double.IsNaN(centre) && Math.Abs(centre - _lastCentre) < 3;
                    bool usualWidth = !double.IsNaN(width) && Math.Abs(width - LaneDetector.LanePx) < LaneDetector.LanePx * 0.25;
                    _healthy = both && lane.Confidence >= 0.75 && steady && usualWidth && mapOk ? _healthy + 1 : 0;
                    if (_healthy >= Math.Max(5, _settings.VisionFps)) _verifying = false;   // about a second
                }
            }
            _lastCentre = centre;

            if (!_verifying)
            {
                if (both && lane.Confidence >= 0.6) { _goodCentre = centre; _goodWidth = width; }
                return null;
            }
            // Say what's actually going on. Parking lots, towns and yards often just have no lane lines;
            // only blame the camera when the picture jumped and lines are there but don't add up.
            if (lane.LeftReal || lane.RightReal) _linesSeen++; else _linesSeen = Math.Max(0, _linesSeen - 1);
            bool someLines = _linesSeen >= 3;
            if (!_afterCut)
                return someLines ? "Waiting for a clear, steady lane before trusting vision..." : "No clear lane lines in view yet: vision will take over on a marked road";
            if ((DateTime.UtcNow - _verifySince).TotalSeconds < 3) return "Camera changed? Checking the view...";
            return someLines
                ? "Lane unclear since the picture changed: if you switched cameras, switch back to your driving camera"
                : "Camera changed and no clear lane lines in view: if you switched cameras, switch back to your driving camera";
        }

        /// <summary>32×18 grey thumbnail of the whole picture.</summary>
        private static float[] Thumbnail(CaptureFrame f)
        {
            const int TW = 32, TH = 18;
            var t = new float[TW * TH];
            for (int y = 0; y < TH; y++)
                for (int x = 0; x < TW; x++)
                {
                    int i = (int)((y + 0.5) * f.Height / TH) * f.Stride + (int)((x + 0.5) * f.Width / TW) * 4;
                    if (i + 2 < f.Bgra.Length) t[y * TW + x] = (f.Bgra[i] * 29 + f.Bgra[i + 1] * 150 + f.Bgra[i + 2] * 77) >> 8;
                }
            return t;
        }

        /// <summary>Which game camera is active (from its keys).</summary>
        public CameraWatcher Camera { get; } = new CameraWatcher();
        private int _goodFrames;

        /// <summary>Remember the current picture as "my driving camera view" (called after calibration).</summary>
        public void TakeViewReference()
        {
            var f = LastFrame;
            if (f == null) return;
            _settings.VisionViewRef = ViewCheck.Signature(f, _settings.VisionQuad);
            _viewMatch = 1;
        }
        private int _frameCount;

        /// <summary>Pictures between second looks.</summary>
        public const int SecondLookEvery = 6;
        private readonly System.Threading.Timer _watch;
        private float[] _appliedQuad;

        private volatile VisionReport _latest;
        private readonly Queue<DateTime> _frameTimes = new Queue<DateTime>();
        private double _processMs;
        private volatile string _captureState = "Waiting for the game window...";

        public VisionReport Latest => _latest;

        /// <summary>Raised after each picture is processed (on the capture thread).</summary>
        public event Action<CaptureFrame, VisionReport> FrameProcessed;
        public double ProcessMs => _processMs;
        public string CaptureState => _captureState;
        public double FramesPerSecond
        {
            get
            {
                lock (_frameTimes)
                {
                    while (_frameTimes.Count > 0 && (DateTime.UtcNow - _frameTimes.Peek()).TotalSeconds > 2) _frameTimes.Dequeue();
                    return _frameTimes.Count / 2.0;
                }
            }
        }

        /// <summary>Last raw picture, kept for calibration.</summary>
        public CaptureFrame LastFrame { get; private set; }

        public VisionBrain(Settings settings, Func<TruckState> truck, Func<Horizon> map = null)
        {
            _settings = settings;
            _truck = truck;
            _map = map ?? (() => null);
            _capture.FrameReady += OnFrame;
            _watch = new System.Threading.Timer(_ => Watch(), null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
        }

        public void Start() => _watch.Change(0, 1000);

        /// <summary>Once a second: keep capture running on the game window, apply setting changes.</summary>
        private void Watch()
        {
            try
            {
                _capture.Fps = _settings.VisionFps;
                if (!ReferenceEquals(_appliedQuad, _settings.VisionQuad))
                {
                    _appliedQuad = _settings.VisionQuad;
                    _detector.SetCalibration(_appliedQuad);
                }

                if (!GameCapture.Supported) { _captureState = "Screen capture isn't supported on this Windows version"; return; }
                var hwnd = GameFocus.FindGameWindow();
                if (hwnd == IntPtr.Zero)
                {
                    if (_capture.Running) _capture.Stop();
                    _captureState = "Waiting for the game window...";
                    return;
                }
                bool whole = _settings.CaptureWholeScreen;
                if (!_capture.Running || _capture.Window != hwnd || _capture.WholeScreen != whole)
                {
                    _capture.Start(hwnd, whole);
                }
                _captureState = (whole ? "Capturing the whole screen" : "Capturing the game window") +
                                (string.IsNullOrEmpty(_capture.LastInfo) ? "" : " · " + _capture.LastInfo);
            }
            catch (Exception ex)
            {
                _captureState = "Capture failed: " + ex.Message;
                Log.Write("Vision capture: " + ex);
            }
        }

        private void OnFrame(CaptureFrame f)
        {
            var sw = Stopwatch.StartNew();
            LastFrame = f;
            lock (_frameTimes) _frameTimes.Enqueue(DateTime.UtcNow);

            var truck = _truck();

            // Menus / pause: nothing to drive on.
            if (truck != null && truck.Paused)
            {
                _latest = new VisionReport { CapturedUtc = f.CapturedUtc, Confidence = 0, Status = "Game paused or in a menu" };
                _wasPaused = true;
                try { FrameProcessed?.Invoke(f, _latest); } catch { }
                return;
            }

            // Camera switches (keyboard, controller, wheel - any way) show up as an instant change
            // of the whole picture. After one, vision has to prove it's looking at your lane again.
            if (_wasPaused) { _wasPaused = false; _resumedUtc = DateTime.UtcNow; }
            var thumb = Thumbnail(f);
            if (_lastThumb != null && ViewCheck.Match(thumb, _lastThumb) < CutBelow) OnPictureCut();
            _lastThumb = thumb;

            // Keyboard camera keys give a definite answer when used.
            int cam = Camera.Current;
            if (cam != _lastCamKey) { _lastCamKey = cam; if (cam > 0) OnPictureCut(); }
            if (_settings.DrivingCamera > 0 && cam > 0 && cam != _settings.DrivingCamera)
            {
                _latest = new VisionReport
                {
                    CapturedUtc = f.CapturedUtc, Confidence = 0,
                    Status = $"You're in camera {cam}: vision works in camera {_settings.DrivingCamera} (the one you set it up with)",
                };
                try { FrameProcessed?.Invoke(f, _latest); } catch { }
                return;
            }
            // Picture comparison is kept for recordings only (too unreliable to stop vision).
            var sig = ViewCheck.Signature(f, _settings.VisionQuad);
            if (_settings.VisionViewRef != null) _viewMatch = _viewMatch * 0.7 + ViewCheck.Match(sig, _settings.VisionViewRef) * 0.3;

            _detector.MapShape = MapShapeFor(truck, _map());
            var lane = _detector.Process(f);
            string viewNote = CheckView(lane);

            // Real distance: measured from the dashes (the calibration's far distance is only a guess).
            if (viewNote == null && lane.Confidence > 0.85 && truck != null && Math.Abs(truck.Speed) > 10)
            {
                _scale.Add(lane);
                if (_scale.RowsPerMetre is double rpm)
                {
                    double far = _settings.VisionNear + (LaneDetector.H - 1) / rpm;
                    if (far > 10 && far < 150 && Math.Abs(far - _settings.VisionFar) / _settings.VisionFar > 0.05
                        && (DateTime.UtcNow - _lastScaleSaveUtc).TotalSeconds > 20)
                    {
                        Log.Write($"Distance check: the view reaches {far:0.0} m (was {_settings.VisionFar:0.0} m), measured from {_scale.Samples} lane dashes");
                        _settings.VisionFar = far;
                        _settings.Save();
                        _lastScaleSaveUtc = DateTime.UtcNow;
                    }
                }
            }

            // No reference yet (set up before this version): take one after a few seconds of
            // clearly seeing the lane, assuming that's the calibrated view.
            if (_settings.VisionViewRef == null && sig != null)
            {
                _goodFrames = lane.Confidence > 0.8 ? _goodFrames + 1 : 0;
                if (_goodFrames > 3 * Math.Max(5, _settings.VisionFps)) { _settings.VisionViewRef = sig; _settings.Save(); _goodFrames = 0; }
            }

            // Second look: every few pictures, read the whole road layout without assuming where
            // our lane is, compare with the map, and correct the fast tracker if it's wandered off.
            if (++_frameCount % SecondLookEvery == 0)
            {
                var scene = _scene.Analyze(f, lane, _detector, _settings.VisionNear, _settings.VisionFar, f.CapturedUtc);
                var map = _map();
                if (map?.Readout?.OnRoad == true && map.Readout.LookFromGame && scene.SawLeftEdge &&
                    scene.VisibleLanesOurWay > 0 && map.Readout.LaneCount > 0 && scene.VisibleLanesOurWay > map.Readout.LaneCount)
                    scene.Summary += $" · map says {map.Readout.LaneCount} lane(s) here";
                _lastScene = scene;
            }
            var path = new List<PathPoint>();
            float? offset = null;
            double see = 0;

            if (lane.Center.Valid && truck != null)
            {
                double near = _settings.VisionNear, far = _settings.VisionFar;
                double pxPerM = LaneDetector.LanePx / Math.Max(2.0, _settings.LaneWidth);
                var (fx, fz) = truck.Forward;
                double lx = fz, lz = -fx;   // left of forward
                const int Steps = 16;
                for (int k = 0; k <= Steps; k++)
                {
                    double yb = (double)k / Steps * (LaneDetector.H - 1);
                    double ahead = near + yb / (LaneDetector.H - 1) * (far - near);
                    double lateral = (LaneDetector.W / 2.0 - lane.Center.X(yb)) / pxPerM;
                    path.Add(new PathPoint(truck.X + fx * ahead + lx * lateral, truck.Z + fz * ahead + lz * lateral));
                    if (k == 0) offset = (float)(-lateral);
                }
                see = far;
            }

            bool verified = viewNote == null;
            _latest = new VisionReport
            {
                CapturedUtc = f.CapturedUtc,
                Confidence = verified ? (float)lane.Confidence : 0f,
                Status = verified ? lane.Status : viewNote,
                LaneOffset = offset,
                LanePath = verified && path.Count > 1 ? path : null,
                SeeDistance = see,
                Lane = lane,
                Scene = _lastScene,
                ViewMatch = _viewMatch,
                PitchOffset = _detector.PitchOffset,
                LaneJumps = _detector.JumpCount,
                LastJumpDir = _detector.LastJumpDir,
            };
            _processMs = _processMs * 0.8 + sw.Elapsed.TotalMilliseconds * 0.2;
            try { FrameProcessed?.Invoke(f, _latest); } catch (Exception ex) { Log.Write("Frame listener: " + ex.Message); }
        }

        /// <summary>
        /// The road shape the map expects, drawn into vision's top-down picture: the map's path
        /// ahead in truck terms, fitted as x = A·y² + B·y. Only the bend matters (not the sideways
        /// position, which the map only knows roughly).
        /// </summary>
        private LineFit MapShapeFor(TruckState truck, Horizon map)
        {
            if (truck == null || map?.Readout?.OnRoad != true || map.Path == null || map.Path.Count < 3) return default;
            double near = _settings.VisionNear, far = _settings.VisionFar;
            double pxPerM = LaneDetector.LanePx / Math.Max(2.0, _settings.LaneWidth);
            var (fx, fz) = truck.Forward;
            double lx = fz, lz = -fx;
            var xs = new List<double>(); var ys = new List<double>();
            foreach (var p in map.Path)
            {
                double rx = p.X - truck.X, rz = p.Z - truck.Z;
                double ahead = rx * fx + rz * fz, lateral = rx * lx + rz * lz;
                if (ahead < near - 5 || ahead > far + 5) continue;
                ys.Add((ahead - near) / (far - near) * (LaneDetector.H - 1));
                xs.Add(LaneDetector.W / 2.0 - lateral * pxPerM);
            }
            if (xs.Count < 3) return default;
            // Least squares x = a·y² + b·y + c.
            double s0 = xs.Count, s1 = 0, s2 = 0, s3 = 0, s4 = 0, t0 = 0, t1 = 0, t2 = 0;
            for (int i = 0; i < xs.Count; i++)
            {
                double y = ys[i], y2 = y * y;
                s1 += y; s2 += y2; s3 += y2 * y; s4 += y2 * y2; t0 += xs[i]; t1 += xs[i] * y; t2 += xs[i] * y2;
            }
            var m = new double[,] { { s4, s3, s2, t2 }, { s3, s2, s1, t1 }, { s2, s1, s0, t0 } };
            for (int c = 0; c < 3; c++)
            {
                int piv = c;
                for (int r = c + 1; r < 3; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
                if (Math.Abs(m[piv, c]) < 1e-9) return default;
                if (piv != c) for (int k = 0; k < 4; k++) (m[c, k], m[piv, k]) = (m[piv, k], m[c, k]);
                for (int r = 0; r < 3; r++)
                {
                    if (r == c) continue;
                    double f = m[r, c] / m[c, c];
                    for (int k = c; k < 4; k++) m[r, k] -= f * m[c, k];
                }
            }
            return new LineFit { A = m[0, 3] / m[0, 0], B = m[1, 3] / m[1, 1], C = 0, Valid = true };
        }

        public void Dispose()
        {
            Camera.Dispose();
            _watch.Dispose();
            _capture.Dispose();
        }
    }
}
