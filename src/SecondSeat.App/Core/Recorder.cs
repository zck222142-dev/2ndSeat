using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SecondSeat.Brains;
using SecondSeat.Control;
using SecondSeat.Vision;

namespace SecondSeat.Core
{
    /// <summary>
    /// Records a drive for testing: game pictures (half size, a few per second) plus everything
    /// 2nd|Seat thought about each one (vision, second look, map, truck data, decisions), and the
    /// truck's telemetry 20 times a second. Stop packs it all into one zip in
    /// %AppData%\2ndSeat\recordings, ready to send.
    /// </summary>
    public sealed class Recorder
    {
        public const double PicturesPerSecond = 5;
        public static readonly TimeSpan MaxLength = TimeSpan.FromMinutes(10);

        public bool Recording { get; private set; }
        public DateTime StartedUtc { get; private set; }
        public int Pictures => _pictures;
        public string LastZip { get; private set; }

        private string _dir;
        private int _pictures;
        private DateTime _lastPicture = DateTime.MinValue;
        private StreamWriter _frames, _telemetry, _events;
        private readonly object _gate = new object();
        private readonly BlockingCollection<(string Path, CaptureFrame Frame, bool Ahead)> _jpegQueue = new BlockingCollection<(string, CaptureFrame, bool)>(30);
        private bool _fullSize;
        private Thread _writer;

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = false };

        public void Start(Settings settings)
        {
            lock (_gate)
            {
                if (Recording) return;
                var root = Path.Combine(AppInfo.DataDir, "recordings");
                _dir = Path.Combine(root, "drive-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(Path.Combine(_dir, "pictures"));
                _frames = new StreamWriter(Path.Combine(_dir, "frames.jsonl"), false, new UTF8Encoding(false));
                _events = new StreamWriter(Path.Combine(_dir, "events.jsonl"), false, new UTF8Encoding(false)) { AutoFlush = true };
                _telemetry = new StreamWriter(Path.Combine(_dir, "telemetry.csv"), false, new UTF8Encoding(false));
                _telemetry.WriteLine("t,x,z,heading,speed_ms,limit_ms,in_steer,eff_steer,in_throttle,eff_throttle,in_brake,eff_brake,gear,blink_l,blink_r,paused,engaged,mode,command_steer,command_throttle,command_brake,handback,sent_steer,keeper_e,keeper_h,keeper_curv,view_far");
                try
                {
                    File.WriteAllText(Path.Combine(_dir, "info.json"), JsonSerializer.Serialize(new
                    {
                        app = AppInfo.VersionText,
                        startedUtc = DateTime.UtcNow,
                        quad = settings.VisionQuad,
                        near = settings.VisionNear,
                        far = settings.VisionFar,
                        laneWidth = settings.LaneWidth,
                        fps = settings.VisionFps,
                        topDown = new { w = LaneDetector.W, h = LaneDetector.H, laneLeftX = LaneDetector.LaneLeftX, laneRightX = LaneDetector.LaneRightX },
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch { }
                _pictures = 0;
                _fullSize = settings.RecordFullSize;
                StartedUtc = DateTime.UtcNow;
                _writer = new Thread(WriteJpegs) { IsBackground = true, Name = "2ndSeat recorder" };
                _writer.SetApartmentState(ApartmentState.STA);   // WPF picture encoders like STA threads
                _writer.Start();
                Recording = true;
                Log.Write("Recording started: " + _dir);
            }
        }

        /// <summary>One processed picture (called from vision). Saves a few per second.</summary>
        public void AddPicture(CaptureFrame f, VisionReport v, TruckState truck, Horizon map, DriveMode mode)
        {
            if (!Recording || f == null) return;
            var now = DateTime.UtcNow;
            if ((now - _lastPicture).TotalSeconds < 1.0 / PicturesPerSecond) return;
            _lastPicture = now;

            int n;
            lock (_gate)
            {
                if (!Recording) return;
                n = ++_pictures;
                var name = $"{n:00000}.jpg";
                if (!_jpegQueue.TryAdd((Path.Combine(_dir, "pictures", name), f, false))) name = null;   // writer behind: skip the picture, keep the data
                // Training data for the ahead view: every third picture, the sign/traffic band at full size.
                string ahead = null;
                if (_fullSize && n % 3 == 0)
                {
                    ahead = $"ahead-{n:00000}.jpg";
                    if (!_jpegQueue.TryAdd((Path.Combine(_dir, "pictures", ahead), f, true))) ahead = null;
                }

                var lane = v?.Lane;
                var scene = v?.Scene;
                var record = new Dictionary<string, object>
                {
                    ["n"] = n,
                    ["t"] = Math.Round((now - StartedUtc).TotalSeconds, 3),
                    ["picture"] = name,
                    ["ahead"] = ahead,
                    ["mode"] = mode.ToString(),
                    ["truck"] = truck == null ? null : new
                    {
                        x = truck.X, z = truck.Z, heading = truck.Heading, speed = truck.Speed, limit = truck.SpeedLimit,
                        steerIn = truck.InSteer, steerEff = truck.EffSteer, throttle = truck.InThrottle, brake = truck.InBrake,
                        blinkL = truck.BlinkerLeft, blinkR = truck.BlinkerRight, gear = truck.Gear,
                    },
                    ["vision"] = v == null ? null : new
                    {
                        conf = Math.Round(v.Confidence, 3), status = v.Status, offset = v.LaneOffset, see = v.SeeDistance,
                        viewMatch = Math.Round(v.ViewMatch, 3), pitch = Math.Round(v.PitchOffset, 1),
                        left = Fit(lane?.Left), right = Fit(lane?.Right), center = Fit(lane?.Center),
                        leftReal = lane?.LeftReal, rightReal = lane?.RightReal, widthPx = lane?.WidthPx, cones = lane?.ConePixels, farCones = lane?.FarConePixels,
                        candidates = lane?.Candidates.Select(c => new { fit = Fit(c.Fit), hits = c.Hits, dbl = c.Double }).ToList(),
                    },
                    ["scene"] = scene == null ? null : new
                    {
                        summary = scene.Summary, ourLane = scene.OurLaneNumber, lanes = scene.VisibleLanesOurWay,
                        exit = scene.ExitSide, exitIn = scene.ExitIn, merge = scene.MergeSide, reset = scene.TrackerReset,
                        lines = scene.Lines.Select(l => new { fit = Fit(l.Fit), cov = Math.Round(l.Coverage, 2), yellow = l.Yellow, dbl = l.Double, guessed = l.Guessed }).ToList(),
                    },
                    ["map"] = map == null ? null : new
                    {
                        usable = map.Usable, comfort = map.ComfortSpeed, lean = map.CurveBias, notes = map.Notes,
                        onRoad = map.Readout?.OnRoad, lane = map.Readout?.Lane, laneCount = map.Readout?.LaneCount,
                        offset = map.Readout?.Offset, junctionIn = map.Readout?.JunctionIn, look = map.Readout?.LookName,
                        path = truck == null || map.Path == null ? null : Local(truck, map.Path, 40),
                    },
                    ["visionPath"] = truck == null || v?.LanePath == null ? null : Local(truck, v.LanePath, 20),
                };
                try { _frames.WriteLine(JsonSerializer.Serialize(record, Json)); } catch { }
            }
            if (now - StartedUtc > MaxLength) Stop();
        }

        /// <summary>Truck data and what 2nd|Seat did, ~20 times a second (called from the drive loop).</summary>
        public void AddTelemetry(TruckState t, DriveMode mode, Decision d)
        {
            if (!Recording || t == null) return;
            lock (_gate)
            {
                if (!Recording) return;
                var c = d?.Command;
                var inv = CultureInfo.InvariantCulture;
                string line = string.Join(",",
                    ((DateTime.UtcNow - StartedUtc).TotalSeconds).ToString("0.000", inv),
                    t.X.ToString("0.00", inv), t.Z.ToString("0.00", inv), t.Heading.ToString("0.00000", inv),
                    t.Speed.ToString("0.00", inv), t.SpeedLimit.ToString("0.0", inv),
                    t.InSteer.ToString("0.0000", inv), t.EffSteer.ToString("0.0000", inv),
                    t.InThrottle.ToString("0.000", inv), t.EffThrottle.ToString("0.000", inv),
                    t.InBrake.ToString("0.000", inv), t.EffBrake.ToString("0.000", inv),
                    t.Gear, t.BlinkerLeft ? 1 : 0, t.BlinkerRight ? 1 : 0, t.Paused ? 1 : 0, t.Engaged ? 1 : 0, mode,
                    c?.Steer.ToString("0.0000", inv) ?? "", c?.Throttle.ToString("0.000", inv) ?? "", c?.Brake.ToString("0.000", inv) ?? "",
                    Csv(d?.HandBackReason), t.SentSteer.ToString("0.0000", inv), KeeperNote ?? ",,,");
                try { _telemetry.WriteLine(line); } catch { }
            }
        }

        /// <summary>Stops and packs everything into one zip. Returns the zip's path (or null).</summary>
        /// <summary>A moment worth looking at (training lessons, marks), written to events.jsonl.</summary>
        public void AddEvent(string what)
        {
            lock (_gate)
            {
                if (!Recording || _events == null) return;
                try { _events.WriteLine(JsonSerializer.Serialize(new { t = Math.Round((DateTime.UtcNow - StartedUtc).TotalSeconds, 3), what })); } catch { }
            }
        }

        /// <summary>Lane keeper state and measured view distance, written with each telemetry line (4 CSV fields).</summary>
        public static string KeeperNote;

        public string Stop()
        {
            string dir;
            lock (_gate)
            {
                if (!Recording) return null;
                Recording = false;
                dir = _dir;
                try { _frames.Dispose(); } catch { }
                try { _telemetry.Dispose(); } catch { }
                try { _events?.Dispose(); } catch { }
            }
            _jpegQueue.Add((null, null, false));     // tell the writer to finish
            _writer?.Join(10000);

            try
            {
                var settings = Path.Combine(AppInfo.DataDir, "settings.json");
                if (File.Exists(settings)) File.Copy(settings, Path.Combine(dir, "settings.json"), true);
                var log = Path.Combine(AppInfo.DataDir, "2ndseat.log");
                if (File.Exists(log))
                {
                    var lines = File.ReadAllLines(log);
                    File.WriteAllLines(Path.Combine(dir, "log-tail.txt"), lines.Skip(Math.Max(0, lines.Length - 300)));
                }
                var zip = dir + ".zip";
                if (File.Exists(zip)) File.Delete(zip);
                ZipFile.CreateFromDirectory(dir, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
                Directory.Delete(dir, true);
                LastZip = zip;
                Log.Write($"Recording saved: {zip} ({new FileInfo(zip).Length / 1048576.0:0.0} MB)");
                return zip;
            }
            catch (Exception ex)
            {
                Log.Write("Recording save failed: " + ex);
                LastZip = dir;   // the folder is still there
                return dir;
            }
        }

        private void WriteJpegs()
        {
            foreach (var (path, f, aheadCrop) in _jpegQueue.GetConsumingEnumerable())
            {
                if (path == null) break;
                try
                {
                    var src = BitmapSource.Create(f.Width, f.Height, 96, 96, PixelFormats.Bgr32, null, f.Bgra, f.Stride);
                    BitmapSource pic = aheadCrop
                        ? new CroppedBitmap(src, new System.Windows.Int32Rect(0, f.Height / 5, f.Width, f.Height * 3 / 4 - f.Height / 5))
                        : new TransformedBitmap(src, new ScaleTransform(0.5, 0.5));
                    var enc = new JpegBitmapEncoder { QualityLevel = aheadCrop ? 88 : 80 };
                    enc.Frames.Add(BitmapFrame.Create(pic));
                    using var fs = File.Create(path);
                    enc.Save(fs);
                }
                catch (Exception ex) { Log.Write("Recording picture: " + ex.Message); }
            }
        }

        private static object Fit(LineFit? f) =>
            f is LineFit l && l.Valid ? new[] { Math.Round(l.A, 7), Math.Round(l.B, 5), Math.Round(l.C, 3) } : null;

        /// <summary>Path points in truck terms: [ahead m, left m].</summary>
        private static List<double[]> Local(TruckState t, IReadOnlyList<PathPoint> path, int max)
        {
            var (fx, fz) = t.Forward;
            double lx = fz, lz = -fx;
            var list = new List<double[]>();
            foreach (var p in path)
            {
                double rx = p.X - t.X, rz = p.Z - t.Z;
                list.Add(new[] { Math.Round(rx * fx + rz * fz, 2), Math.Round(rx * lx + rz * lz, 2) });
                if (list.Count >= max) break;
            }
            return list;
        }

        private static string Csv(string s) => string.IsNullOrEmpty(s) ? "" : "\"" + s.Replace("\"", "'") + "\"";
    }
}
