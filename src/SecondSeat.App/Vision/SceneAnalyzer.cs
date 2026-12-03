using System;
using System.Collections.Generic;

namespace SecondSeat.Vision
{
    /// <summary>One painted line in the scene.</summary>
    public sealed class SceneLine
    {
        public LineFit Fit;
        public double X0 => Fit.X(0);
        public double Coverage;     // 0..1 of its length that has paint
        public bool Dashed => Coverage < 0.7;
        public bool Yellow;
        public bool Double;
        public bool Guessed;        // not seen: inferred from the lanes either side
    }

    /// <summary>A lane: the space between two lines about one lane apart.</summary>
    public sealed class SceneLane
    {
        public SceneLine Left, Right;
        public bool Ours;
    }

    /// <summary>The road layout from the second look.</summary>
    public sealed class SceneLayout
    {
        public DateTime TakenUtc;
        public List<SceneLine> Lines = new List<SceneLine>();
        public List<SceneLane> Lanes = new List<SceneLane>();
        public int? OurLaneNumber;        // 1 = leftmost lane going our way (counted from the yellow edge if seen)
        public int VisibleLanesOurWay;    // lanes we can see going our way (vision sees about 3 lane widths)
        public bool SawLeftEdge;          // the yellow line (left edge of our side) is in view
        public string ExitSide;           // "right" / "left" when lines spread apart, else null
        public double? ExitIn;            // metres ahead where it splits off
        public string MergeSide;          // lines coming together
        public bool TrackerReset;         // this look moved the fast tracker to the lane it found
        public string Summary = "";       // "2 lanes · you're in lane 2 · exit right in 60 m"

        // The wide top-down picture this look used (whole road width), for the window.
        public byte[] WideGrey, WideMarks;
    }

    /// <summary>
    /// The second look: every few pictures, a slower pass that doesn't assume where the lane is.
    /// It makes its own WIDE top-down picture from the whole game picture (7 lane widths across,
    /// instead of the 3 the fast tracker uses), so neighbouring lanes, shoulders and exits are in view. It finds every line, works out what kind it is (solid,
    /// dashed, yellow, double), groups lines into lanes, finds our lane, and spots exits and
    /// merges from the shape (lines spreading apart or coming together). If it keeps finding our
    /// lane somewhere other than where the fast tracker is, it moves the tracker.
    /// </summary>
    public sealed class SceneAnalyzer
    {
        public const int Side = 2 * LaneDetector.LanePx;     // extra width each side: 2 lane widths
        public const int WideW = LaneDetector.W + 2 * Side;   // 420 = 7 lane widths
        private const int W = WideW, H = LaneDetector.H;
        private const double TruckX = W / 2.0;
        private int _disagreeCount;

        private int[] _map;
        private double[] _mapFor;
        private int _mapW, _mapH, _mapStride;

        public SceneLayout Analyze(CaptureFrame f, LaneResult fast, LaneDetector detector, double nearM, double farM, DateTime now)
        {
            var scene = new SceneLayout { TakenUtc = now };
            var h = detector.CurrentHomography;
            if (f == null || h == null || fast?.Marks == null) { scene.Summary = "Nothing to look at yet"; return scene; }
            double expW = detector.LaneWidthPx;

            // Wide top-down picture: same view as the fast tracker, extended 2 lanes each side.
            if (!ReferenceEquals(_mapFor, h) || _mapW != f.Width || _mapH != f.Height || _mapStride != f.Stride)
            {
                _map = new int[W * H];
                for (int v = 0; v < H; v++)
                    for (int uw = 0; uw < W; uw++)
                    {
                        double u = uw - Side;
                        double d = h[6] * u + h[7] * v + 1;
                        int x = (int)Math.Round((h[0] * u + h[1] * v + h[2]) / d);
                        int y = (int)Math.Round((h[3] * u + h[4] * v + h[5]) / d);
                        _map[v * W + uw] = d > 0 && x >= 0 && y >= 0 && x < f.Width && y < f.Height ? y * f.Stride + x * 4 : -1;
                    }
                _mapFor = h; _mapW = f.Width; _mapH = f.Height; _mapStride = f.Stride;
            }
            var grey = new byte[W * H]; var yel = new byte[W * H]; var obj = new byte[W * H];
            var px = f.Bgra;
            for (int i = 0; i < W * H; i++)
            {
                int sIdx = _map[i];
                if (sIdx < 0 || sIdx + 2 >= px.Length) continue;
                int b = px[sIdx], g = px[sIdx + 1], r = px[sIdx + 2];
                grey[i] = (byte)((b * 29 + g * 150 + r * 77) >> 8);
                yel[i] = LaneDetector.Yellowness(r, g, b);
                obj[i] = LaneDetector.NotPaintColour(r, g, b);
            }
            var marks = new byte[W * H];
            LaneDetector.ComputeMarks(grey, yel, W, H, marks);
            LaneDetector.ClearAroundObjects(obj, W, H, marks);
            scene.WideGrey = grey; scene.WideMarks = marks;

            // 1. Every line in the picture.
            var raw = FindAllLines(marks);

            // 2. Double lines become one edge (the stripe nearest the truck).
            var lines = new List<SceneLine>();
            for (int i = 0; i < raw.Count; i++)
            {
                var l = raw[i];
                if (i + 1 < raw.Count)
                {
                    var n = raw[i + 1];
                    double g0 = n.X0 - l.X0, gm = n.Fit.X(H * 0.5) - l.Fit.X(H * 0.5);
                    if (g0 < 14 && Math.Abs(gm - g0) < 5)
                    {
                        var keep = (l.X0 + n.X0) / 2 < TruckX ? n : l;
                        keep.Double = true;
                        keep.Yellow = l.Yellow || n.Yellow;
                        lines.Add(keep);
                        i++;
                        continue;
                    }
                }
                lines.Add(l);
            }

            // 3. Lanes between neighbouring lines; a gap of two lane widths is two lanes with an
            //    unseen line between (worn or dashed-gap middle line).
            for (int i = 0; i + 1 < lines.Count; i++)
            {
                var a = lines[i]; var b = lines[i + 1];
                double w0 = b.X0 - a.X0, wm = b.Fit.X(H * 0.6) - a.Fit.X(H * 0.6);
                double spread = (wm - w0) / expW;
                if (w0 >= 0.7 * expW && w0 <= 1.35 * expW)
                {
                    if (Math.Abs(spread) <= 0.3) scene.Lanes.Add(new SceneLane { Left = a, Right = b });
                    else NoteSplit(scene, a, b, spread, expW, nearM, farM);
                }
                else if (w0 > 1.7 * expW && w0 < 2.35 * expW && Math.Abs(spread) <= 0.4)
                {
                    var mid = new SceneLine
                    {
                        Fit = new LineFit { A = (a.Fit.A + b.Fit.A) / 2, B = (a.Fit.B + b.Fit.B) / 2, C = (a.Fit.C + b.Fit.C) / 2, Valid = true },
                        Coverage = 0, Guessed = true,
                    };
                    scene.Lanes.Add(new SceneLane { Left = a, Right = mid });
                    scene.Lanes.Add(new SceneLane { Left = mid, Right = b });
                }
                else if (w0 < 0.7 * expW && wm > 0.75 * expW)
                    NoteSplit(scene, a, b, spread, expW, nearM, farM);   // a lane opening up beside us
            }
            scene.Lines = lines;

            // 4. Our lane, and counting from the left edge of our side (the yellow line).
            int ours = -1;
            for (int k = 0; k < scene.Lanes.Count; k++)
                if (scene.Lanes[k].Left.X0 - 6 <= TruckX && TruckX <= scene.Lanes[k].Right.X0 + 6) { ours = k; break; }
            int start = 0;
            for (int k = 0; k < scene.Lanes.Count; k++)
                if (scene.Lanes[k].Left.Yellow && !scene.Lanes[k].Left.Dashed) { start = k; scene.SawLeftEdge = true; }
            if (ours >= 0)
            {
                scene.Lanes[ours].Ours = true;
                if (ours >= start) scene.OurLaneNumber = ours - start + 1;
            }
            // Our side ends at the first solid white line to the right (beyond it is shoulder).
            int end = scene.Lanes.Count;
            for (int k = start + 1; k < scene.Lanes.Count; k++)
            {
                var l = scene.Lanes[k].Left;
                if (!l.Guessed && !l.Dashed && !l.Yellow) { end = k; break; }
            }
            scene.VisibleLanesOurWay = Math.Max(0, end - start);
            if (ours >= end) scene.OurLaneNumber = null;   // we're on the shoulder side of the edge line

            // 5. Compare with the fast tracker; move it if it keeps disagreeing.
            if (ours >= 0)
            {
                var lane = scene.Lanes[ours];
                bool bothSeen = !lane.Left.Guessed && !lane.Right.Guessed;
                double sceneMid = (lane.Left.X0 + lane.Right.X0) / 2 - Side;   // in the fast tracker's picture
                double fastMid = fast.Center.Valid ? fast.Center.X(0) : double.NaN;
                bool disagree = double.IsNaN(fastMid) || Math.Abs(sceneMid - fastMid) > expW * 0.35;
                _disagreeCount = disagree && bothSeen ? _disagreeCount + 1 : 0;
                if (_disagreeCount >= 3)
                {
                    detector.ForceLane(Shift(lane.Left.Fit, -Side), Shift(lane.Right.Fit, -Side));
                    scene.TrackerReset = true;
                    _disagreeCount = 0;
                }
            }
            else _disagreeCount = 0;

            scene.Summary = Describe(scene);
            return scene;
        }

        private static LineFit Shift(LineFit f, double dx) => new LineFit { A = f.A, B = f.B, C = f.C + dx, Valid = f.Valid };

        private static void NoteSplit(SceneLayout scene, SceneLine a, SceneLine b, double spread, double expW, double nearM, double farM)
        {
            // Which side of us, and where the gap passes 1.25 lane widths.
            string side = (a.X0 + b.X0) / 2 >= TruckX ? "right" : "left";
            if (spread > 0)
            {
                double? at = null;
                for (int y = 0; y < H; y += 4)
                    if (b.Fit.X(y) - a.Fit.X(y) > expW * 1.25) { at = nearM + (double)y / (H - 1) * (farM - nearM); break; }
                if (scene.ExitSide == null || side == "right") { scene.ExitSide = side; scene.ExitIn = at; }
            }
            else scene.MergeSide ??= side;
        }

        private static string Describe(SceneLayout s)
        {
            var parts = new List<string>();
            if (s.Lanes.Count == 0) parts.Add("No clear lanes");
            else
            {
                parts.Add(s.VisibleLanesOurWay == 1 ? "1 lane in view" : $"{s.VisibleLanesOurWay} lanes in view");
                if (s.OurLaneNumber is int n) parts.Add(s.SawLeftEdge ? $"you're in lane {n} from the left" : $"you're in lane {n} of those");
            }
            if (s.ExitSide != null) parts.Add($"exit / split on the {s.ExitSide}" + (s.ExitIn is double m ? $" in {m:0} m" : ""));
            if (s.MergeSide != null) parts.Add($"lanes merging on the {s.MergeSide}");
            if (s.TrackerReset) parts.Add("moved tracking to this lane");
            return string.Join(" · ", parts);
        }

        /// <summary>Every line in the picture, with how much paint it has and whether it's yellow.</summary>
        private static List<SceneLine> FindAllLines(byte[] marks)
        {
            var col = new double[W];
            for (int u = 0; u < W; u++)
            {
                int c = 0;
                for (int v = 0; v < H; v++) if (marks[v * W + u] != 0) c++;
                col[u] = c;
            }
            var sm = new double[W];
            for (int u = 1; u < W - 1; u++) sm[u] = (col[u - 1] + col[u] * 2 + col[u + 1]) / 4;
            var peaks = new List<(int X, double C)>();
            for (int u = 2; u < W - 2; u++)
                if (sm[u] >= 4 && sm[u] >= sm[u - 1] && sm[u] >= sm[u + 1] && sm[u] >= sm[u - 2] && sm[u] >= sm[u + 2])
                    peaks.Add((u, sm[u]));
            peaks.Sort((a, b) => b.C.CompareTo(a.C));
            var starts = new List<int>();
            foreach (var p in peaks)
            {
                bool near = false;
                foreach (var s in starts) if (Math.Abs(s - p.X) < 4) { near = true; break; }
                if (!near) starts.Add(p.X);
                if (starts.Count >= 16) break;
            }

            var lines = new List<SceneLine>();
            foreach (var x in starts)
            {
                var c = LaneDetector.Follow(marks, x, W);
                if (c == null) continue;
                int rows = 0, paint = 0, yellow = 0;
                for (int v = 0; v < H; v++)
                {
                    double fx = c.Fit.X(H - 1 - v);
                    if (fx < 1 || fx > W - 2) continue;
                    rows++;
                    bool any = false, yel = false;
                    for (int u = Math.Max(0, (int)fx - 2); u <= Math.Min(W - 1, (int)fx + 2); u++)
                    {
                        byte m = marks[v * W + u];
                        if (m != 0) any = true;
                        if (m == 128) yel = true;
                    }
                    if (any) { paint++; if (yel) yellow++; }
                }
                if (rows < H * 0.3) continue;
                lines.Add(new SceneLine { Fit = c.Fit, Coverage = (double)paint / rows, Yellow = paint > 0 && yellow * 2 > paint });
            }
            lines.Sort((a, b) => a.X0.CompareTo(b.X0));
            for (int i = lines.Count - 1; i > 0; i--)
                if (Math.Abs(lines[i].X0 - lines[i - 1].X0) < 3)
                    lines.RemoveAt(lines[i].Coverage > lines[i - 1].Coverage ? i - 1 : i);
            return lines;
        }
    }
}
