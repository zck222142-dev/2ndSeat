using System;
using System.Collections.Generic;

namespace SecondSeat.Vision
{
    /// <summary>A lane line as x = A·y² + B·y + C in the top-down picture (y = rows up from the bottom).</summary>
    public struct LineFit
    {
        public double A, B, C;
        public bool Valid;
        public double X(double yFromBottom) => A * yFromBottom * yFromBottom + B * yFromBottom + C;
    }

    /// <summary>A possible lane line found in the picture.</summary>
    public sealed class Candidate
    {
        public LineFit Fit;
        public int Hits;           // windows (of NWin) with paint
        public double YellowShare; // 0..1 of its paint that was yellow
        public bool Double;        // part of a double line (we keep the stripe nearest the truck)
        public double X0 => Fit.X(0);
    }

    /// <summary>What the detector found in one picture.</summary>
    public sealed class LaneResult
    {
        public LineFit Left, Right, Center;
        public double Confidence;          // 0..1
        public string Status;              // short reason, for the window
        public byte[] TopDown;             // grey top-down picture (W×H), for the window
        public byte[] Marks;               // 255 = white-ish paint, 128 = yellow paint
        public int LeftHits, RightHits;    // windows (of NWin) that found paint
        public double WidthPx;             // lane width seen at the bottom row
        public List<Candidate> Candidates = new List<Candidate>();
        public bool LeftReal, RightReal;   // false = filled in from the other line and the lane width
        public int ConePixels;             // orange (cone / barrel) pixels inside our lane, near half
        public int FarConePixels;          // the same, further ahead (daylight only)
        public bool ConesInLane;
    }

    /// <summary>
    /// Finds the lane lines of the truck's own lane. All our own maths, no outside libraries.
    ///  1. Warp the road ahead into a top-down picture using the 4 calibration points.
    ///     In it every lane is about the same width (LanePx) and lines are near-vertical.
    ///  2. Mark paint: thin stripes brighter than the road on both sides (relative to local
    ///     brightness, so light concrete and night both work), plus thin stripes that are
    ///     clearly yellow. The cut-off adapts to each picture (the brightest few percent).
    ///  3. Find every candidate line (columns with paint near the bottom) and follow each one up
    ///     with narrow windows that lock onto the strongest stripe, so a yellow line next to a
    ///     white one doesn't get averaged into one.
    ///  4. Choose the PAIR of lines that is about one lane wide, has the truck between them,
    ///     stays parallel and agrees with the last picture. Lines that spread apart (exit ramps)
    ///     don't count as a lane: follow the one that carries straight on.
    /// </summary>
    public sealed class LaneDetector
    {
        public const int W = 180, H = 240;            // top-down picture size
        public const int LaneLeftX = 60, LaneRightX = 120, LanePx = LaneRightX - LaneLeftX;
        public const int NWin = 12;
        private const int WinH = H / NWin, WinHalf = 7;
        private const int RidgeGap = 4;                // pixels to each side when testing for a stripe
        private const double TruckX = W / 2.0;

        private float[] _quad;
        private int _mapW, _mapH, _stride;
        private int[] _srcIndex;
        private LineFit _prevL, _prevR;
        private double _widthPx = LanePx;
        private double _conf;
        private DateTime _now, _lastBothUtc = DateTime.MinValue, _lastSeenUtc = DateTime.MinValue;

        // Hills: the far calibration points are moved up/down the picture (pitch) so the lane keeps
        // its width far ahead. Learned slowly from pictures where both lines are clear.
        private double _pitchOffset, _appliedPitch;   // picture pixels
        // "Home" pitch: where the camera sits on flat road (learned slowly from clean straight lanes).
        // Hills move the pitch away from home for a while; it always glides back when nothing backs it up.
        private double _homePitch;
        private DateTime _lastLearnUtc = DateTime.MinValue, _lastFrameUtc = DateTime.MinValue;
        private DateTime? _splitSinceUtc, _coneSinceUtc, _farConeSinceUtc;
        private bool _bentAway;
        private DateTime _coneWarnUntilUtc = DateTime.MinValue;
        private double[] _h;                          // top-down -> picture, as currently built
        private const int FarW = W / 2, FarRows = 240;  // far strip for cones (2 top-down units per pixel)
        private int[] _farIndex;
        private int _frameW, _frameH;

        /// <summary>Shape the map expects for the lane centre in the top-down picture (A, B; C ignored),
        /// or invalid when the map has no advice. Set before each Process call.</summary>
        public LineFit MapShape;

        public bool Calibrated => _quad != null;

        /// <summary>Hill adjustment currently applied (picture pixels), for recordings.</summary>
        public double PitchOffset => _pitchOffset;

        /// <summary>Top-down → picture map as currently built (null until the first picture).</summary>
        internal double[] CurrentHomography => _h;

        // ---- Hints from the driving side (lane changes, exits) ----
        /// <summary>At a split, follow this side: +1 = left branch, -1 = right branch (an exit you signalled for), 0 = run straight.</summary>
        public volatile int PreferSplitSide;
        /// <summary>A lane change is under way: being over a line is expected, not a reason to doubt.</summary>
        public volatile bool LaneChanging;
        /// <summary>Counts each time our lane jumped to a neighbour (the truck crossed a line).</summary>
        public int JumpCount { get; private set; }
        /// <summary>Which way the last jump went: +1 = to the lane on the left, -1 = right.</summary>
        public int LastJumpDir { get; private set; }

        /// <summary>Lane width in the top-down picture, as learned while driving.</summary>
        public double LaneWidthPx => _widthPx;

        /// <summary>The second look found our lane somewhere else: start tracking from there.</summary>
        public void ForceLane(LineFit left, LineFit right)
        {
            if (!left.Valid || !right.Valid) return;
            _prevL = left; _prevR = right;
            _lastSeenUtc = _now; _lastBothUtc = _now;
        }

        /// <summary>Points in 0..1 of the picture: near-left, near-right, far-left, far-right (x, y each).</summary>
        public void SetCalibration(float[] quad)
        {
            _quad = quad != null && quad.Length == 8 ? (float[])quad.Clone() : null;
            _srcIndex = null;
            _prevL = default; _prevR = default; _conf = 0; _widthPx = LanePx;
            _pitchOffset = 0; _appliedPitch = 0; _homePitch = 0; _splitSinceUtc = null;
        }

        // ------------------------------------------------------------------ 1. top-down warp

        private void BuildMap(int fw, int fh)
        {
            var q = _quad;
            double p = _pitchOffset;
            var src = new (double X, double Y)[]
            {
                (q[0] * fw, q[1] * fh), (q[2] * fw, q[3] * fh), (q[4] * fw, q[5] * fh + p), (q[6] * fw, q[7] * fh + p),
            };
            var dst = new (double U, double V)[] { (LaneLeftX, H - 1), (LaneRightX, H - 1), (LaneLeftX, 0), (LaneRightX, 0) };
            var h = Homography(dst, src);   // top-down (u, v) -> picture (x, y)
            _h = h; _frameW = fw; _frameH = fh; _appliedPitch = p;

            var map = new int[W * H];
            for (int v = 0; v < H; v++)
                for (int u = 0; u < W; u++)
                {
                    double d = h[6] * u + h[7] * v + 1;
                    int x = (int)Math.Round((h[0] * u + h[1] * v + h[2]) / d);
                    int y = (int)Math.Round((h[3] * u + h[4] * v + h[5]) / d);
                    map[v * W + u] = d > 0 && x >= 0 && y >= 0 && x < fw && y < fh ? y * _stride + x * 4 : -1;
                }
            _srcIndex = map; _mapW = fw; _mapH = fh;

            // Far strip, cones only: the same view carried on past the far edge, at half
            // resolution (row 0 = farthest). Reaches about three times as far ahead.
            var far = new int[FarW * FarRows];
            for (int k = 0; k < FarRows; k++)
            {
                double v = -(FarRows - k) * 2.0;
                for (int c = 0; c < FarW; c++)
                {
                    double u = c * 2.0;
                    double d = h[6] * u + h[7] * v + 1;
                    int x = (int)Math.Round((h[0] * u + h[1] * v + h[2]) / d);
                    int y = (int)Math.Round((h[3] * u + h[4] * v + h[5]) / d);
                    far[k * FarW + c] = d > 0 && x >= 0 && y >= 0 && x < fw && y < fh ? y * _stride + x * 4 : -1;
                }
            }
            _farIndex = far;
        }

        /// <summary>3×3 perspective map (h8 = 1) taking from[i] to to[i], for 4 point pairs.</summary>
        public static double[] Homography((double, double)[] from, (double, double)[] to)
        {
            var m = new double[8, 9];
            for (int i = 0; i < 4; i++)
            {
                var (u, v) = from[i];
                var (x, y) = to[i];
                int r = i * 2;
                m[r, 0] = u; m[r, 1] = v; m[r, 2] = 1; m[r, 6] = -u * x; m[r, 7] = -v * x; m[r, 8] = x;
                m[r + 1, 3] = u; m[r + 1, 4] = v; m[r + 1, 5] = 1; m[r + 1, 6] = -u * y; m[r + 1, 7] = -v * y; m[r + 1, 8] = y;
            }
            for (int c = 0; c < 8; c++)
            {
                int p = c;
                for (int r = c + 1; r < 8; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
                if (Math.Abs(m[p, c]) < 1e-12) throw new InvalidOperationException("Calibration points are in a line");
                if (p != c) for (int k = 0; k < 9; k++) (m[c, k], m[p, k]) = (m[p, k], m[c, k]);
                for (int r = 0; r < 8; r++)
                {
                    if (r == c) continue;
                    double f = m[r, c] / m[c, c];
                    if (f == 0) continue;
                    for (int k = c; k < 9; k++) m[r, k] -= f * m[c, k];
                }
            }
            var h = new double[8];
            for (int i = 0; i < 8; i++) h[i] = m[i, 8] / m[i, i];
            return h;
        }

        // ------------------------------------------------------------------ main

        public LaneResult Process(CaptureFrame f)
        {
            var res = new LaneResult { TopDown = new byte[W * H], Marks = new byte[W * H] };
            _now = f.CapturedUtc;
            if (_quad == null) { res.Status = "Not calibrated"; return res; }
            if (_srcIndex == null || _mapW != f.Width || _mapH != f.Height || _stride != f.Stride || Math.Abs(_pitchOffset - _appliedPitch) > 0.5)
            {
                _stride = f.Stride;
                try { BuildMap(f.Width, f.Height); }
                catch (Exception ex) { res.Status = "Calibration problem: " + ex.Message; return res; }
            }

            // Grey and "yellowness" top-down pictures.
            var g = res.TopDown;
            var yel = new byte[W * H];
            var obj = new byte[W * H];   // 1 = cone orange, 2 = red (fire truck, tail lights): never paint
            var rgb = new int[W * H];    // top-down colour, for the cone check
            var px = f.Bgra;
            long sum = 0; int valid = 0, laneValid = 0, laneTotal = 0;
            for (int i = 0; i < W * H; i++)
            {
                int u = i % W;
                bool inLane = u >= LaneLeftX - 10 && u <= LaneRightX + 10;
                if (inLane) laneTotal++;
                int s = _srcIndex[i];
                if (s < 0 || s + 2 >= px.Length) continue;
                int b = px[s], gr = px[s + 1], r = px[s + 2];
                int grey = (b * 29 + gr * 150 + r * 77) >> 8;
                g[i] = (byte)grey;
                yel[i] = Yellowness(r, gr, b);
                obj[i] = NotPaintColour(r, gr, b);
                rgb[i] = (r << 16) | (gr << 8) | b;
                sum += grey; valid++;
                if (inLane) laneValid++;
            }
            if (laneValid < laneTotal * 3 / 4) { res.Status = "Your lane is off the picture: show vision your lane again"; return res; }
            double mean = (double)sum / Math.Max(1, valid);
            if (mean < 2) { res.Status = "Picture is black: set the game to borderless or windowed"; Decay(res); return res; }

            // 2. Paint: stripes in brightness (relative) or in yellowness, dots removed.
            if (!ComputeMarks(g, yel, W, H, res.Marks)) { res.Status = "No lane paint visible"; Decay(res); return res; }
            ClearAroundObjects(obj, W, H, res.Marks);

            // 3. Candidate lines (also always try where our lane's lines should be).
            var seeds = new List<int> { LaneLeftX, LaneRightX };
            if (_prevL.Valid && _prevR.Valid) { seeds.Add((int)Math.Round(_prevL.X(0))); seeds.Add((int)Math.Round(_prevR.X(0))); }
            res.Candidates = FindCandidates(res.Marks, seeds);
            // Lane lines run along the road. Steep diagonals are gore-area hatching, crossings,
            // shadows: drop lines leaning far more than our lane does (or the map expects).
            double expB = MapShape.Valid ? MapShape.B : _prevL.Valid && _prevR.Valid ? (_prevL.B + _prevR.B) / 2 : 0;
            res.Candidates.RemoveAll(c => Math.Abs(c.Fit.B - expB) > 0.3);

            // 4. Pick our lane.
            Choose(res, mean);
            CheckCones(res, rgb, f);
            return res;
        }

        /// <summary>
        /// How yellow a pixel is, for yellow paint only. Yellow paint has red ≈ green (well under
        /// 30 apart); traffic cones, barrels and red vehicles have far more red than green, and grass
        /// more green than red, so those fade out instead of counting as paint.
        /// </summary>
        internal static byte Yellowness(int r, int g, int b)
        {
            int y = (r + g) / 2 - b;
            if (y <= 0) return 0;
            int rg = r - g;
            double k = rg > 30 ? Math.Clamp((55 - rg) / 25.0, 0, 1) : rg < -20 ? Math.Clamp((rg + 45) / 25.0, 0, 1) : 1;
            return (byte)Math.Clamp(y * k, 0, 255);
        }

        /// <summary>1 = cone / barrel orange, 2 = strong red (emergency vehicles, tail lights), else 0.</summary>
        internal static byte NotPaintColour(int r, int g, int b)
        {
            int rg = r - g;
            if (r > 120 && rg > 55 && rg < 145 && g > 50 && r - b > 90) return 1;
            if (r > 100 && rg >= 145 && r - b > 100) return 2;
            return 0;
        }

        /// <summary>
        /// Cones and red vehicles carry white reflective bands that look just like short paint
        /// stripes: wipe out any paint marks on or right next to them.
        /// </summary>
        internal static void ClearAroundObjects(byte[] obj, int w, int h, byte[] marks)
        {
            for (int v = 0; v < h; v++)
                for (int u = 0; u < w; u++)
                {
                    if (obj[v * w + u] == 0) continue;
                    for (int dv = -4; dv <= 4; dv++)
                    {
                        int vv = v + dv; if (vv < 0 || vv >= h) continue;
                        for (int du = -3; du <= 3; du++)
                        {
                            int uu = u + du; if (uu < 0 || uu >= w) continue;
                            marks[vv * w + uu] = 0;
                        }
                    }
                }
        }

        /// <summary>
        /// Cones inside our lane (not on its lines) in the near half: lane closed ahead. Vision
        /// stops claiming it's fine, so the arbiter hands the wheel back.
        ///  - Colours are first balanced against the road's own colour, so streetlights, warm
        ///    headlights and lit forecourts (which turn the whole road orange) don't look like cones.
        ///  - Only narrow, upright blobs count: a cone stretches into a thin streak in the top-down
        ///    picture; lit pavement and car bodies are wide.
        ///  - Must last 0.15 s (no one-picture blips), and the warning holds for a second.
        /// </summary>
        private void CheckCones(LaneResult res, int[] rgb, CaptureFrame f)
        {
            if (!res.Left.Valid || !res.Right.Valid) { _coneSinceUtc = null; return; }
            // Road colour: average of our lane's middle (bright glare left out).
            long sr = 0, sg = 0, sb = 0; int cnt = 0;
            for (int v = H / 3; v < H; v += 2)
                for (int u = LaneLeftX + 10; u <= LaneRightX - 10; u += 2)
                {
                    int c = rgb[v * W + u]; int r = c >> 16 & 255, g = c >> 8 & 255, b = c & 255;
                    if (c == 0 || r > 235) continue;
                    sr += r; sg += g; sb += b; cnt++;
                }
            if (cnt < 50) { _coneSinceUtc = null; return; }
            double rr = Math.Max(20, (double)sr / cnt), rg = Math.Max(20, (double)sg / cnt), rb = Math.Max(20, (double)sb / cnt);
            double avg = (rr + rg + rb) / 3, kr = avg / rr, kg = avg / rg, kb = avg / rb;

            // Cone-coloured pixels anywhere in the near half.
            int y0 = H / 2;   // rows 0..y0 from the bottom
            var mask = new bool[W * H];
            for (int v = H - 1 - y0; v < H; v++)
                for (int u = 0; u < W; u++)
                {
                    int c = rgb[v * W + u]; int r = c >> 16 & 255, g = c >> 8 & 255, b = c & 255;
                    if (r <= 100 || r - g <= 40) continue;
                    double rn = r * kr;
                    if (g * kg < rn * 0.62 && b * kb < rn * 0.65) mask[v * W + u] = true;
                }

            // Keep narrow upright blobs only, and count their pixels inside our lane.
            int n = 0;
            var seen = new bool[W * H];
            var stack = new Stack<int>(); var blob = new List<int>();
            for (int i = 0; i < W * H; i++)
            {
                if (!mask[i] || seen[i]) continue;
                blob.Clear(); stack.Push(i); seen[i] = true;
                int uMin = W, uMax = -1, vMin = H, vMax = -1;
                while (stack.Count > 0)
                {
                    int k = stack.Pop(); blob.Add(k);
                    int u = k % W, v = k / W;
                    if (u < uMin) uMin = u; if (u > uMax) uMax = u; if (v < vMin) vMin = v; if (v > vMax) vMax = v;
                    if (u > 0 && mask[k - 1] && !seen[k - 1]) { seen[k - 1] = true; stack.Push(k - 1); }
                    if (u < W - 1 && mask[k + 1] && !seen[k + 1]) { seen[k + 1] = true; stack.Push(k + 1); }
                    if (v > 0 && mask[k - W] && !seen[k - W]) { seen[k - W] = true; stack.Push(k - W); }
                    if (v < H - 1 && mask[k + W] && !seen[k + W]) { seen[k + W] = true; stack.Push(k + W); }
                }
                int bw = uMax - uMin + 1, bh = vMax - vMin + 1;
                if (bw > 8 || blob.Count < 4 || bh < bw) continue;
                foreach (int k in blob)
                {
                    int u = k % W, y = H - 1 - k / W;
                    double l = res.Left.X(y), r = res.Right.X(y), m = (r - l) * 0.2;
                    if (u >= l + m && u <= r - m) n++;
                }
            }
            res.ConePixels = n;

            if (n >= 20) _coneSinceUtc ??= _now; else _coneSinceUtc = null;
            if (_coneSinceUtc.HasValue && (_now - _coneSinceUtc.Value).TotalSeconds >= 0.15) _coneWarnUntilUtc = _now.AddSeconds(1);

            // Further ahead (about 3-4 s at town speeds), daylight only: at night tail lights,
            // emergency lights and streetlights far away look too much like cones.
            int nf = Daylight(f) ? FarCones(res, f, kr, kg, kb) : 0;
            res.FarConePixels = nf;
            if (nf >= 40) _farConeSinceUtc ??= _now; else _farConeSinceUtc = null;
            if (_farConeSinceUtc.HasValue && (_now - _farConeSinceUtc.Value).TotalSeconds >= 0.35) _coneWarnUntilUtc = _now.AddSeconds(1.5);

            if (_now < _coneWarnUntilUtc)
            {
                res.ConesInLane = true;
                res.Confidence = Math.Min(res.Confidence, 0.4);
                res.Status += n >= 20 ? " · cones in your lane: take over" : " · cones ahead in your lane: take over";
            }
        }

        /// <summary>Bright sky in the top of the picture = daytime.</summary>
        private static bool Daylight(CaptureFrame f)
        {
            long sum = 0; int cnt = 0;
            for (int y = f.Height / 20; y < f.Height / 4; y += 8)
                for (int x = f.Width / 5; x < f.Width * 4 / 5; x += 8)
                {
                    int i = y * f.Stride + x * 4;
                    if (i + 2 >= f.Bgra.Length) continue;
                    sum += (f.Bgra[i] * 29 + f.Bgra[i + 1] * 150 + f.Bgra[i + 2] * 77) >> 8; cnt++;
                }
            return cnt > 0 && sum / cnt > 80;
        }

        /// <summary>Cone pixels (narrow upright blobs) inside our lane, carried on straight past the far edge.</summary>
        private int FarCones(LaneResult res, CaptureFrame f, double kr, double kg, double kb)
        {
            if (_farIndex == null) return 0;
            var px = f.Bgra;
            var mask = new bool[FarW * FarRows];
            for (int i = 0; i < mask.Length; i++)
            {
                int s = _farIndex[i];
                if (s < 0 || s + 2 >= px.Length) continue;
                int b = px[s], g = px[s + 1], r = px[s + 2];
                if (r <= 100 || r - g <= 40) continue;
                double rn = r * kr, gn = g * kg;
                if (gn < rn * 0.62 && gn > rn * 0.36 && b * kb < rn * 0.65) mask[i] = true;
            }
            // Lane edges, carried on in a straight line from the far edge of the near view.
            double yb = H - 1;
            double lx = res.Left.X(yb), ls = 2 * res.Left.A * yb + res.Left.B;
            double rx = res.Right.X(yb), rs = 2 * res.Right.A * yb + res.Right.B;
            int n = 0;
            var seen = new bool[mask.Length];
            var stack = new Stack<int>(); var blob = new List<int>();
            for (int i = 0; i < mask.Length; i++)
            {
                if (!mask[i] || seen[i]) continue;
                blob.Clear(); stack.Push(i); seen[i] = true;
                int cMin = FarW, cMax = -1, kMin = FarRows, kMax = -1;
                while (stack.Count > 0)
                {
                    int q = stack.Pop(); blob.Add(q);
                    int c = q % FarW, k = q / FarW;
                    if (c < cMin) cMin = c; if (c > cMax) cMax = c; if (k < kMin) kMin = k; if (k > kMax) kMax = k;
                    if (c > 0 && mask[q - 1] && !seen[q - 1]) { seen[q - 1] = true; stack.Push(q - 1); }
                    if (c < FarW - 1 && mask[q + 1] && !seen[q + 1]) { seen[q + 1] = true; stack.Push(q + 1); }
                    if (k > 0 && mask[q - FarW] && !seen[q - FarW]) { seen[q - FarW] = true; stack.Push(q - FarW); }
                    if (k < FarRows - 1 && mask[q + FarW] && !seen[q + FarW]) { seen[q + FarW] = true; stack.Push(q + FarW); }
                }
                int bw = cMax - cMin + 1, bh = kMax - kMin + 1;
                if (bw > 5 || blob.Count < 3 || bh < bw) continue;
                foreach (int q in blob)
                {
                    int c = q % FarW, k = q / FarW;
                    double y = (H - 1) + (FarRows - k) * 2.0;   // top-down rows from the bottom
                    double l = lx + ls * (y - yb), r = rx + rs * (y - yb), m = (r - l) * 0.2;
                    double u = c * 2.0;
                    if (u >= l + m && u <= r - m) n++;
                }
            }
            return n;
        }

        /// <summary>
        /// Paint marks for a top-down picture of any width: thin stripes brighter than the road on
        /// both sides (relative to local brightness) or clearly yellow, with an adaptive cut-off and
        /// dots (reflectors, glare) removed. Writes 255 = white-ish, 128 = yellow into marks.
        /// Returns false if there's nothing stripe-like at all.
        /// </summary>
        internal static bool ComputeMarks(byte[] g, byte[] yel, int w, int h, byte[] marks)
        {
            var ridge = new float[w * h];
            var isYellow = new bool[w * h];
            var hist = new int[256];
            int positives = 0;
            for (int v = 0; v < h; v++)
            {
                int row = v * w;
                for (int u = RidgeGap + 1; u < w - RidgeGap - 1; u++)
                {
                    double rg = Stripe(g, row, u, relative: true);
                    double ry = Stripe(yel, row, u, relative: false) * 1.5;
                    double best = Math.Max(rg, ry);
                    if (best <= 0) continue;
                    ridge[row + u] = (float)best;
                    isYellow[row + u] = ry > rg;
                    hist[Math.Min(255, (int)best)]++;
                    positives++;
                }
            }
            if (positives == 0) return false;
            // Cut-off from the strongest ~5% of stripes, set low enough for faint paint on light
            // concrete; random texture that slips through is removed by the dot filter below.
            // Worked out per lane-wide strip too, so faint paint next to strong edges (barriers,
            // rails) still counts, but never below 60% of the whole-picture cut-off.
            double global = Math.Clamp(Percentile95(hist, positives) * 0.6, 8, 25);
            var colThreshold = new double[w];
            for (int s0 = 0; s0 < w; s0 += LanePx)
            {
                int s1 = Math.Min(w, s0 + LanePx);
                var sh = new int[256]; int sp = 0;
                for (int v = 0; v < h; v++)
                    for (int u = s0; u < s1; u++)
                    {
                        float rv = ridge[v * w + u];
                        if (rv > 0) { sh[Math.Min(255, (int)rv)]++; sp++; }
                    }
                double t = sp > 0 ? Math.Max(global * 0.6, Math.Clamp(Percentile95(sh, sp) * 0.6, 8, 25)) : global;
                for (int u = s0; u < s1; u++) colThreshold[u] = t;
            }
            var raw = new byte[w * h];
            for (int i = 0; i < w * h; i++)
                if (ridge[i] > 0 && ridge[i] >= colThreshold[i % w]) raw[i] = (byte)(isYellow[i] ? 128 : 255);

            // Drop dots (reflectors, cat's eyes, glare): paint has to run along the road for at
            // least 5 of the 7 rows around it (allowing a pixel of sideways drift).
            for (int v = 3; v < h - 3; v++)
                for (int u = 1; u < w - 1; u++)
                {
                    int i = v * w + u;
                    if (raw[i] == 0) continue;
                    int rows = 0;
                    for (int dv = -3; dv <= 3; dv++)
                    {
                        int j = (v + dv) * w + u;
                        if (raw[j - 1] != 0 || raw[j] != 0 || raw[j + 1] != 0) rows++;
                    }
                    if (rows >= 5) marks[i] = raw[i];
                }
            return true;
        }

        private static int Percentile95(int[] hist, int count)
        {
            int want = (int)(count * 0.05), acc = 0;
            for (int k = 255; k >= 0; k--) { acc += hist[k]; if (acc >= want) return k; }
            return 255;
        }

        /// <summary>How much brighter a pixel is than the road a few pixels to both sides.</summary>
        private static double Stripe(byte[] img, int row, int u, bool relative)
        {
            // Centre: smoothed, but a 1-pixel line (far away / thin paint) keeps its full brightness.
            double c = Math.Max((img[row + u - 1] + img[row + u] * 2 + img[row + u + 1]) / 4.0, img[row + u]);
            double l = (img[row + u - RidgeGap - 1] + img[row + u - RidgeGap] + img[row + u - RidgeGap + 1]) / 3.0;
            double r = (img[row + u + RidgeGap - 1] + img[row + u + RidgeGap] + img[row + u + RidgeGap + 1]) / 3.0;
            double diff = c - Math.Max(l, r);
            if (diff <= 0) return 0;
            return relative ? diff * 100 / ((l + r) / 2 + 20) : diff;
        }

        // ------------------------------------------------------------------ 3. candidates

        private static List<Candidate> FindCandidates(byte[] marks, List<int> seeds)
        {
            // Paint per column over the whole height (dashes may be missing near the truck), smoothed.
            var col = new double[W];
            for (int u = 0; u < W; u++)
            {
                int c = 0;
                for (int v = 0; v < H; v++) if (marks[v * W + u] != 0) c++;
                col[u] = c;
            }
            var sm = new double[W];
            for (int u = 1; u < W - 1; u++) sm[u] = (col[u - 1] + col[u] * 2 + col[u + 1]) / 4;

            var peaks = new List<(int X, double Count)>();
            for (int u = 2; u < W - 2; u++)
                if (sm[u] >= 4 && sm[u] >= sm[u - 1] && sm[u] >= sm[u + 1] && sm[u] >= sm[u - 2] && sm[u] >= sm[u + 2])
                    peaks.Add((u, sm[u]));
            peaks.Sort((a, b) => b.Count.CompareTo(a.Count));

            var chosen = new List<int>();
            foreach (var p in peaks)
            {
                bool near = false;
                foreach (var c in chosen) if (Math.Abs(c - p.X) < 5) { near = true; break; }
                if (!near) chosen.Add(p.X);
                if (chosen.Count >= 8) break;
            }

            foreach (var sd in seeds) if (sd > 1 && sd < W - 2) chosen.Add(sd);
            var list = new List<Candidate>();
            foreach (var x in chosen)
            {
                var cand = Follow(marks, x);
                if (cand != null) list.Add(cand);
            }
            list.Sort((a, b) => a.X0.CompareTo(b.X0));
            // Two starts that ended up on the same stripe: keep one.
            for (int i = list.Count - 1; i > 0; i--)
                if (Math.Abs(list[i].X0 - list[i - 1].X0) < 2.5) list.RemoveAt(list[i].Hits > list[i - 1].Hits ? i - 1 : i);

            // Double lines: two parallel stripes close together are one lane edge. Keep the
            // stripe nearest the truck (the inner edge of the lane).
            var merged = new List<Candidate>();
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (i + 1 < list.Count)
                {
                    var n = list[i + 1];
                    double gap0 = n.X0 - c.X0, gapMid = n.Fit.X(H * 0.5) - c.Fit.X(H * 0.5);
                    if (gap0 < 14 && Math.Abs(gapMid - gap0) < 5)
                    {
                        var keep = (c.X0 + n.X0) / 2 < TruckX ? n : c;   // left of truck: the right one; right of truck: the left one
                        keep.Double = true;
                        keep.Hits = Math.Max(c.Hits, n.Hits);
                        merged.Add(keep);
                        i++;
                        continue;
                    }
                }
                merged.Add(c);
            }
            return merged;
        }

        /// <summary>Follow one line upward. Each window looks where the line so far is heading
        /// (so curves and slanted lines are followed), locking onto the strongest stripe near there.</summary>
        internal static Candidate Follow(byte[] marks, int startX) => Follow(marks, startX, W);

        internal static Candidate Follow(byte[] marks, int startX, int W)
        {
            var xs = new List<double>(); var ys = new List<double>();
            var centres = new List<(double Y, double X)>();
            int hits = 0, yellow = 0, total = 0;
            double cx = startX;
            for (int win = 0; win < NWin; win++)
            {
                int yTop = H - (win + 1) * WinH, yBot = H - win * WinH;
                double yMid = win * WinH + WinH / 2.0;
                double pred = cx;
                if (centres.Count >= 2)
                {
                    // Straight line through the last few window centres.
                    int from = Math.Max(0, centres.Count - 4), n = centres.Count - from;
                    double sy = 0, sx = 0, syy = 0, sxy = 0;
                    for (int k = from; k < centres.Count; k++) { var (y, x) = centres[k]; sy += y; sx += x; syy += y * y; sxy += y * x; }
                    double den = n * syy - sy * sy;
                    if (Math.Abs(den) > 1e-9) { double b = (n * sxy - sy * sx) / den; pred = (sx - b * sy) / n + b * yMid; }
                }
                int x0 = (int)Math.Max(1, pred - WinHalf - 1), x1 = (int)Math.Min(W - 2, pred + WinHalf + 1);
                if (x1 < x0) break;
                int bestU = -1, bestCount = 0, nearU = -1, nearCount = 0;
                for (int u = x0; u <= x1; u++)
                {
                    int c = 0;
                    for (int v = yTop; v < yBot; v++)
                        for (int du = -1; du <= 1; du++)
                            if (marks[v * W + u + du] != 0) c++;
                    if (c > bestCount) { bestCount = c; bestU = u; }
                    if (Math.Abs(u - pred) <= 3 && c > nearCount) { nearCount = c; nearU = u; }
                }
                if (nearU >= 0 && nearCount >= bestCount * 0.7) { bestU = nearU; bestCount = nearCount; }
                if (bestCount >= 3)
                {
                    hits++;
                    centres.Add((yMid, bestU));
                    for (int v = yTop; v < yBot; v++)
                        for (int u = Math.Max(0, bestU - 2); u <= Math.Min(W - 1, bestU + 2); u++)
                        {
                            byte m = marks[v * W + u];
                            if (m == 0) continue;
                            xs.Add(u); ys.Add(H - 1 - v); total++;
                            if (m == 128) yellow++;
                        }
                    cx = bestU;
                }
                else cx = pred;   // gap (dashed line): carry on where the line was heading
                if (cx < 0 || cx >= W) break;
            }
            if (hits < 3 || xs.Count < 6) return null;

            var fit = FitRobust(xs, ys);
            return new Candidate { Fit = fit, Hits = hits, YellowShare = total > 0 ? (double)yellow / total : 0 };
        }

        // ------------------------------------------------------------------ 4. choose our lane

        private void Choose(LaneResult res, double mean)
        {
            var cands = res.Candidates;
            double expW = _widthPx;
            bool havePrev = _prevL.Valid && _prevR.Valid;
            double yMid = H * 0.6;

            // Best pair: one lane wide, truck between, parallel, continuous with last picture.
            Candidate bestA = null, bestB = null;
            double bestScore = double.MaxValue, bestParallel = 0, bestW = 0;
            for (int i = 0; i < cands.Count; i++)
                for (int j = i + 1; j < cands.Count; j++)
                {
                    var a = cands[i]; var b = cands[j];
                    double w0 = b.X0 - a.X0;
                    if (Math.Abs(w0 - expW) > expW * 0.3) continue;
                    if (a.X0 > TruckX + 6 || b.X0 < TruckX - 6) continue;          // truck must be in this lane
                    double wMid = b.Fit.X(yMid) - a.Fit.X(yMid);
                    double parallel = Math.Abs(wMid - w0) / expW;
                    double cont = havePrev ? (Math.Abs(a.X0 - _prevL.X(0)) + Math.Abs(b.X0 - _prevR.X(0))) / expW : 0.3;
                    double score = Math.Abs(w0 - expW) / expW * 2 + Math.Min(parallel, 1) * 1.5
                                 + (2.0 * NWin - a.Hits - b.Hits) / (2.0 * NWin) + Math.Min(cont, 1.5)
                                 + MapDisagreement((a.Fit.A + b.Fit.A) / 2, (a.Fit.B + b.Fit.B) / 2);
                    if (score < bestScore) { bestScore = score; bestA = a; bestB = b; bestParallel = parallel; bestW = w0; }
                }

            double conf;
            LineFit left = default, right = default;
            if (bestA != null && bestParallel <= 0.3)
            {
                left = bestA.Fit; right = bestB.Fit;
                // One line bending away from the other (an exit ramp's edge, a lane opening up):
                // the lane's shape comes from the line that carries on (or the side you signalled
                // for), so the lane centre doesn't curve off with the ramp.
                // An exit looks like: the lines spread apart, and only ONE of them changed shape
                // (the other carries on as before). Lines closing in, or both bending alike
                // (a curve, a hill), are not exits.
                double opening = (right.X(H - 1) - left.X(H - 1)) - (right.X(0) - left.X(0));
                double devL = 0, devR = 0;
                if (havePrev)
                {
                    double prevA = (_prevL.A + _prevR.A) / 2, prevB = (_prevL.B + _prevR.B) / 2;
                    devL = Math.Abs(left.A - prevA) * H * H + Math.Abs(left.B - prevB) * H;
                    devR = Math.Abs(right.A - prevA) * H * H + Math.Abs(right.B - prevB) * H;
                }
                bool oneSided = havePrev && Math.Max(devL, devR) > expW * 0.15 && Math.Min(devL, devR) < 0.4 * Math.Max(devL, devR);
                if (opening > expW * 0.2 && (oneSided || PreferSplitSide != 0))
                {
                    bool keepLeft = PreferSplitSide != 0 ? PreferSplitSide > 0 : devL <= devR;
                    if (keepLeft) right = new LineFit { A = left.A, B = left.B, C = left.C + bestW, Valid = true };
                    else left = new LineFit { A = right.A, B = right.B, C = right.C - bestW, Valid = true };
                    _bentAway = true;
                }
                else _bentAway = false;
                res.LeftReal = res.RightReal = true;
                res.LeftHits = bestA.Hits; res.RightHits = bestB.Hits;
                res.WidthPx = bestW;
                _widthPx = Math.Clamp(_widthPx * 0.95 + bestW * 0.05, LanePx * 0.75, LanePx * 1.3);
                conf = Math.Min(1, (bestA.Hits + bestB.Hits) / (2.0 * 9)) * (1 - Math.Abs(bestW - expW) / expW)
                     * Math.Clamp(1 - bestParallel * 1.5, 0.4, 1);
                res.Status = bestA.Double || bestB.Double ? "Both lines (double line)" : "Both lines";
                if (_bentAway) res.Status += " · one line bends away: following the one that carries on";
                _lastBothUtc = _now;
                LearnPitch(bestA.Fit, bestB.Fit, bestA.Hits, bestB.Hits, bestParallel);
            }
            else
            {
                // A pair that only fails because it opens (or closes) evenly on both sides is a hill,
                // not an exit: an exit has one line running straight and the other bending away.
                // Learn the hill from it so the lines come back parallel.
                if (bestA != null && bestParallel <= 0.9 && bestA.Hits >= 6 && bestB.Hits >= 6)
                {
                    double cB = havePrev ? (_prevL.B + _prevR.B) / 2 : (bestA.Fit.B + bestB.Fit.B) / 2;
                    double da = bestA.Fit.B - cB, db = bestB.Fit.B - cB;
                    if (da * db < 0 && Math.Min(Math.Abs(da), Math.Abs(db)) >= 0.4 * Math.Max(Math.Abs(da), Math.Abs(db)))
                        LearnPitch(bestA.Fit, bestB.Fit, bestA.Hits, bestB.Hits, 1);
                }

                // One trustworthy line: the one that carries on from last picture (or, at a split,
                // the one that runs straight), then fill in the other from the lane width.
                Candidate one = null; bool isLeft = true; double oneScore = double.MaxValue;
                foreach (var c in cands)
                {
                    bool leftSide = c.X0 <= TruckX;
                    double dist = leftSide ? Math.Abs(c.X0 - (havePrev ? _prevL.X(0) : LaneLeftX))
                                           : Math.Abs(c.X0 - (havePrev ? _prevR.X(0) : LaneRightX));
                    if (dist > expW * 0.35) continue;
                    double straight = Math.Abs(c.Fit.B) + Math.Abs(c.Fit.A) * H;    // bending away = likely a ramp edge
                    // Signalled for an exit: follow the line on that side, which bends off with the ramp.
                    double sideTerm = PreferSplitSide == 0 ? straight * 0.5 : (leftSide == (PreferSplitSide > 0) ? 0 : 1.0);
                    double s = dist / expW + sideTerm + (NWin - c.Hits) / (double)NWin;
                    if (s < oneScore) { oneScore = s; one = c; isLeft = leftSide; }
                }
                if (one != null)
                {
                    var fit = one.Fit;
                    var other = new LineFit { A = fit.A, B = fit.B, C = fit.C + (isLeft ? expW : -expW), Valid = true };
                    if (isLeft) { left = fit; right = other; res.LeftReal = true; res.LeftHits = one.Hits; }
                    else { right = fit; left = other; res.RightReal = true; res.RightHits = one.Hits; }
                    res.WidthPx = expW;
                    // Saw both lines a moment ago (a side road, a gap in the paint): trust the lane width.
                    bool recent = (_now - _lastBothUtc).TotalSeconds < 2.5;
                    conf = Math.Min(1, one.Hits / 8.0) * (recent ? 0.9 : 0.6);
                    res.Status = bestA != null
                        ? (PreferSplitSide < 0 ? "Road splits: taking the exit on the right" : PreferSplitSide > 0 ? "Road splits: taking the left branch" : "Road splits ahead (exit?): following the straight line")
                                               : isLeft ? "Left line only" : "Right line only";
                }
                else if (havePrev && (_now - _lastSeenUtc).TotalSeconds < 0.5)
                {
                    // Both lines gone for a moment (junction mouth, faded paint): hold the last lane briefly.
                    left = _prevL; right = _prevR;
                    res.WidthPx = expW;
                    conf = 0.5;
                    res.Status = "Lines gone for a moment: holding the lane";
                }
                else
                {
                    conf = 0;
                    res.Status = mean < 25 ? "Too dark to see the lines" : "Can't find your lane's lines";
                }
            }
            if (res.LeftReal || res.RightReal) _lastSeenUtc = _now;
            SettlePitch(res.Status != null && res.Status.StartsWith("Road splits"));

            // The map's idea of the road's shape (curves) is a strong check: vision picking the
            // wrong lines usually bends the wrong way.
            if (left.Valid && right.Valid && MapShape.Valid)
            {
                double dis = MapDisagreement((left.A + right.A) / 2, (left.B + right.B) / 2);
                double agree = Math.Clamp(1.3 - dis, 0.3, 1);
                conf *= agree;
                if (agree < 0.75) res.Status += " · doesn't match the map's road shape";
            }

            // Driving over a line (between lanes): which lane is "ours" is a guess, so be less sure.
            if (left.Valid && right.Valid)
            {
                double off = Math.Abs((left.X(0) + right.X(0)) / 2 - TruckX) / expW;   // 0.5 = right on the line
                if (!LaneChanging)
                {
                    conf *= Math.Clamp(1 - (off - 0.3) * 2, 0.45, 1);
                    if (off > 0.38) res.Status += " · you're over a line";
                }
            }

            if (left.Valid && right.Valid)
            {
                // Smooth with the last picture unless the lane jumped (a lane change happened).
                bool jumped = havePrev && Math.Abs((left.X(0) + right.X(0)) / 2 - (_prevL.X(0) + _prevR.X(0)) / 2) > expW * 0.4;
                if (!jumped && havePrev) { left = Blend(left, _prevL); right = Blend(right, _prevR); }
                if (jumped)
                {
                    if (!LaneChanging) conf *= 0.7;
                    JumpCount++;
                    LastJumpDir = (left.X(0) + right.X(0)) / 2 < (_prevL.X(0) + _prevR.X(0)) / 2 ? +1 : -1;
                }
                res.Left = left; res.Right = right;
                res.Center = new LineFit { A = (left.A + right.A) / 2, B = (left.B + right.B) / 2, C = (left.C + right.C) / 2, Valid = true };
                _prevL = left; _prevR = right;
            }
            else { _prevL = default; _prevR = default; }

            _conf = _conf * 0.6 + Math.Clamp(conf, 0, 1) * 0.4;
            res.Confidence = Math.Clamp(_conf, 0, 1);
        }

        /// <summary>How differently (in lane widths, at the far end) a centre line of shape (a, b)
        /// bends compared with what the map expects. 0 when the map has no advice.</summary>
        private double MapDisagreement(double a, double b)
        {
            if (!MapShape.Valid) return 0;
            double y = H - 1;
            double dx = (a - MapShape.A) * y * y + (b - MapShape.B) * y;
            return Math.Abs(dx) / LanePx;
        }

        /// <summary>
        /// Hills (camera pitch): two lane lines are parallel on the road, so in a correct top-down
        /// view they stay the same distance apart from near to far. Spreading apart in the distance
        /// = the pitch guess is too high; closing in = too low. Nudge it until they're parallel.
        /// Lane width doesn't matter here (the old method assumed every lane was as wide as the
        /// calibration lane, and drifted badly on wider or narrower roads). Straight road only, so
        /// exit ramps and curves can't drag it.
        /// </summary>
        private void LearnPitch(LineFit left, LineFit right, int hitsL, int hitsR, double parallel)
        {
            if (_h == null || _quad == null || hitsL < 6 || hitsR < 6) return;
            if (Math.Abs(left.A) * H * H > 12 || Math.Abs(right.A) * H * H > 12) return;   // curving: skip
            double opening = (right.X(H - 1) - left.X(H - 1)) - (right.X(0) - left.X(0));
            if (Math.Abs(opening) > _widthPx) return;                                       // nonsense pair
            double lim = 0.035 * _frameH;
            _pitchOffset = Math.Clamp(_pitchOffset - 0.1 * opening, _homePitch - lim, _homePitch + lim);
            _lastLearnUtc = _now;
            if (Math.Abs(opening) < 0.05 * _widthPx && hitsL >= 8 && hitsR >= 8)
                _homePitch = Math.Clamp(_homePitch * 0.98 + _pitchOffset * 0.02, -0.04 * _frameH, 0.04 * _frameH);
        }

        /// <summary>
        /// Keeps the hill guess honest. Without fresh proof it glides back to home (about a second),
        /// and if the "road splits" look lasts over 1.5 s it snaps home: a wrong pitch makes every
        /// pair of lines look like they open up, which used to lock vision in "Road splits" for minutes.
        /// </summary>
        private void SettlePitch(bool splitLook)
        {
            double dt = _lastFrameUtc == DateTime.MinValue ? 0 : Math.Clamp((_now - _lastFrameUtc).TotalSeconds, 0, 0.5);
            _lastFrameUtc = _now;
            if ((_now - _lastLearnUtc).TotalSeconds > 0.6)
                _pitchOffset += (_homePitch - _pitchOffset) * Math.Min(1, dt / 1.0);
            if (splitLook) _splitSinceUtc ??= _now; else _splitSinceUtc = null;
            if (_splitSinceUtc.HasValue && (_now - _splitSinceUtc.Value).TotalSeconds > 1.5)
            {
                _pitchOffset = _homePitch;
                _splitSinceUtc = _now;
            }
        }

        private (double A, double B) PictureLine(LineFit f)
        {
            double sy = 0, sx = 0, syy = 0, sxy = 0; int n = 0;
            for (int k = 0; k < 10; k++)
            {
                double v = (H - 1) - k * (H * 0.7 / 9);     // bottom 70% of the top-down picture
                double u = f.X(H - 1 - v);
                double d = _h[6] * u + _h[7] * v + 1;
                double x = (_h[0] * u + _h[1] * v + _h[2]) / d, y = (_h[3] * u + _h[4] * v + _h[5]) / d;
                sy += y; sx += x; syy += y * y; sxy += y * x; n++;
            }
            double den = n * syy - sy * sy;
            if (Math.Abs(den) < 1e-9) return (0, sx / n);
            double a = (n * sxy - sy * sx) / den;
            return (a, (sx - a * sy) / n);
        }

        private static LineFit Blend(LineFit now, LineFit prev)
        {
            const double k = 0.55;
            return new LineFit { A = prev.A * (1 - k) + now.A * k, B = prev.B * (1 - k) + now.B * k, C = prev.C * (1 - k) + now.C * k, Valid = true };
        }

        private void Decay(LaneResult res)
        {
            _pitchOffset += (_homePitch - _pitchOffset) * 0.05;
            _conf *= 0.5;
            res.Confidence = _conf;
            _prevL = default; _prevR = default;
        }

        // ------------------------------------------------------------------ fitting

        /// <summary>Curve fit, then drop points more than 4 px off and fit again.</summary>
        private static LineFit FitRobust(List<double> xs, List<double> ys)
        {
            var fit = Fit(xs, ys);
            var kx = new List<double>(); var ky = new List<double>();
            for (int i = 0; i < xs.Count; i++)
                if (Math.Abs(xs[i] - fit.X(ys[i])) <= 4) { kx.Add(xs[i]); ky.Add(ys[i]); }
            return kx.Count >= 6 && kx.Count < xs.Count ? Fit(kx, ky) : fit;
        }

        private static LineFit Fit(List<double> xs, List<double> ys)
        {
            double minY = double.MaxValue, maxY = double.MinValue;
            foreach (var y in ys) { if (y < minY) minY = y; if (y > maxY) maxY = y; }
            return Fit(xs, ys, maxY - minY > H * 0.35);
        }

        /// <summary>Least squares x = a·y² + b·y + c (or a straight line).</summary>
        private static LineFit Fit(List<double> xs, List<double> ys, bool curve)
        {
            int n = xs.Count;
            if (!curve)
            {
                double sy = 0, sx = 0, syy = 0, sxy = 0;
                for (int i = 0; i < n; i++) { sy += ys[i]; sx += xs[i]; syy += ys[i] * ys[i]; sxy += ys[i] * xs[i]; }
                double den = n * syy - sy * sy;
                if (Math.Abs(den) < 1e-9) return new LineFit { C = sx / n, Valid = true };
                double b = (n * sxy - sy * sx) / den;
                return new LineFit { B = b, C = (sx - b * sy) / n, Valid = true };
            }

            double s0 = n, s1 = 0, s2 = 0, s3 = 0, s4 = 0, t0 = 0, t1 = 0, t2 = 0;
            for (int i = 0; i < n; i++)
            {
                double y = ys[i], y2 = y * y, x = xs[i];
                s1 += y; s2 += y2; s3 += y2 * y; s4 += y2 * y2;
                t0 += x; t1 += x * y; t2 += x * y2;
            }
            var m = new double[,] { { s4, s3, s2, t2 }, { s3, s2, s1, t1 }, { s2, s1, s0, t0 } };
            for (int c = 0; c < 3; c++)
            {
                int p = c;
                for (int r = c + 1; r < 3; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
                if (Math.Abs(m[p, c]) < 1e-9) return Fit(xs, ys, false);
                if (p != c) for (int k = 0; k < 4; k++) (m[c, k], m[p, k]) = (m[p, k], m[c, k]);
                for (int r = 0; r < 3; r++)
                {
                    if (r == c) continue;
                    double fct = m[r, c] / m[c, c];
                    for (int k = c; k < 4; k++) m[r, k] -= fct * m[c, k];
                }
            }
            var fit = new LineFit { A = m[0, 3] / m[0, 0], B = m[1, 3] / m[1, 1], C = m[2, 3] / m[2, 2], Valid = true };
            if (Math.Abs(fit.A) * H * H > LanePx * 1.5) return Fit(xs, ys, false);
            return fit;
        }
    }
}
