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

        /// <summary>The detector's raw result (top-down picture, lines), for the window.</summary>
        public LaneResult Lane { get; init; }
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
        private readonly GameCapture _capture = new GameCapture();
        private readonly LaneDetector _detector = new LaneDetector();
        private readonly System.Threading.Timer _watch;
        private float[] _appliedQuad;

        private volatile VisionReport _latest;
        private readonly Queue<DateTime> _frameTimes = new Queue<DateTime>();
        private double _processMs;
        private volatile string _captureState = "Waiting for the game window...";

        public VisionReport Latest => _latest;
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

        public VisionBrain(Settings settings, Func<TruckState> truck)
        {
            _settings = settings;
            _truck = truck;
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

            var lane = _detector.Process(f);
            var truck = _truck();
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

            _latest = new VisionReport
            {
                CapturedUtc = f.CapturedUtc,
                Confidence = (float)lane.Confidence,
                Status = lane.Status,
                LaneOffset = offset,
                LanePath = path.Count > 1 ? path : null,
                SeeDistance = see,
                Lane = lane,
            };
            _processMs = _processMs * 0.8 + sw.Elapsed.TotalMilliseconds * 0.2;
        }

        public void Dispose()
        {
            _watch.Dispose();
            _capture.Dispose();
        }
    }
}
