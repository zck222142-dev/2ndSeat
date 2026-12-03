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

    /// <summary>What the detector found in one picture.</summary>
    public sealed class LaneResult
    {
        public LineFit Left, Right, Center;
        public double Confidence;          // 0..1
        public string Status;              // short reason, for the window
        public byte[] TopDown;             // grey top-down picture (W×H), for the window
        public byte[] Marks;               // 255 where lane paint was found
        public int LeftHits, RightHits;    // windows (of NWin) that found paint
        public double WidthPx;             // lane width seen at the bottom row
    }

    /// <summary>
    /// Finds the lane lines of the truck's own lane. All our own maths, no outside libraries:
    ///  1. Warp the road ahead into a top-down picture using the 4 points from calibration
    ///     (your lane's lines, near and far). In it the lane is a fixed width and lines are straight-ish.
    ///  2. Mark thin bright stripes: pixels clearly brighter than the road on BOTH sides, measured
    ///     relative to local brightness, so it works in shade and with headlights at night.
    ///  3. Follow each line upward with sliding windows, then fit a gentle curve.
    ///  4. Score how sure we are: how much of each line was seen, whether the lane width looks
    ///     right, and whether it agrees with the last picture.
    /// </summary>
    public sealed class LaneDetector
    {
        public const int W = 180, H = 240;            // top-down picture size
        public const int LaneLeftX = 60, LaneRightX = 120, LanePx = LaneRightX - LaneLeftX;
        private const int NWin = 12, WinH = H / NWin, WinHalf = 12;
        private const int RidgeGap = 4;                // pixels to each side when testing for a stripe

        private float[] _quad;                         // calibration, 8 values 0..1
        private int _mapW, _mapH, _stride;
        private int[] _srcIndex;                       // top-down pixel -> source pixel offset (or -1)
        private LineFit _prevL, _prevR;
        private double _widthPx = LanePx;
        private double _conf;
        private double _prevCenterX = double.NaN;

        public bool Calibrated => _quad != null;

        /// <summary>Points in 0..1 of the picture: near-left, near-right, far-left, far-right (x, y each).</summary>
        public void SetCalibration(float[] quad)
        {
            _quad = quad != null && quad.Length == 8 ? (float[])quad.Clone() : null;
            _srcIndex = null;
            _prevL = default; _prevR = default; _conf = 0;
        }

        // ------------------------------------------------------------------ 1. top-down warp

        private void BuildMap(int fw, int fh)
        {
            var q = _quad;
            var src = new (double X, double Y)[]
            {
                (q[0] * fw, q[1] * fh), (q[2] * fw, q[3] * fh), (q[4] * fw, q[5] * fh), (q[6] * fw, q[7] * fh),
            };
            var dst = new (double U, double V)[] { (LaneLeftX, H - 1), (LaneRightX, H - 1), (LaneLeftX, 0), (LaneRightX, 0) };
            var h = Homography(dst, src);   // top-down (u, v) -> picture (x, y)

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
            // Gaussian elimination with partial pivoting.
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
            if (_quad == null) { res.Status = "Not calibrated"; return res; }
            if (_srcIndex == null || _mapW != f.Width || _mapH != f.Height || _stride != f.Stride)
            {
                _stride = f.Stride;
                try { BuildMap(f.Width, f.Height); }
                catch (Exception ex) { res.Status = "Calibration problem: " + ex.Message; return res; }
            }

            // Grey top-down picture.
            var g = res.TopDown;
            var px = f.Bgra;
            long sum = 0; int valid = 0, laneValid = 0, laneTotal = 0;
            for (int i = 0; i < W * H; i++)
            {
                int u = i % W;
                bool inLane = u >= LaneLeftX - 10 && u <= LaneRightX + 10;
                if (inLane) laneTotal++;
                int s = _srcIndex[i];
                if (s < 0 || s + 2 >= px.Length) continue;
                int grey = (px[s] * 29 + px[s + 1] * 150 + px[s + 2] * 77) >> 8;
                g[i] = (byte)grey;
                sum += grey; valid++;
                if (inLane) laneValid++;
            }
            // Only our own lane has to be in the picture; the sides may fall off the screen edges.
            if (laneValid < laneTotal * 3 / 4) { res.Status = "Your lane is off the picture: show vision your lane again"; return res; }
            double mean = (double)sum / valid;
            if (mean < 2) { res.Status = "Picture is black: set the game to borderless or windowed"; Decay(res); return res; }

            // 2. Stripe filter, relative to local brightness.
            var ridge = new float[W * H];
            double rs = 0, rs2 = 0; int rn = 0;
            for (int v = 0; v < H; v++)
            {
                int row = v * W;
                for (int u = RidgeGap + 1; u < W - RidgeGap - 1; u++)
                {
                    double c = (g[row + u - 1] + g[row + u] * 2 + g[row + u + 1]) / 4.0;
                    double l = (g[row + u - RidgeGap - 1] + g[row + u - RidgeGap] + g[row + u - RidgeGap + 1]) / 3.0;
                    double r = (g[row + u + RidgeGap - 1] + g[row + u + RidgeGap] + g[row + u + RidgeGap + 1]) / 3.0;
                    double diff = c - Math.Max(l, r);
                    if (diff <= 0) continue;
                    double norm = diff * 100 / ((l + r) / 2 + 20);
                    ridge[row + u] = (float)norm;
                    rs += norm; rs2 += norm * norm; rn++;
                }
            }
            if (rn == 0) { res.Status = "No lane paint visible"; Decay(res); return res; }
            double rMean = rs / rn, rStd = Math.Sqrt(Math.Max(0, rs2 / rn - rMean * rMean));
            double threshold = Math.Max(15, rMean + 2 * rStd);
            for (int i = 0; i < W * H; i++) if (ridge[i] >= threshold) res.Marks[i] = 255;

            // 3. Follow each line.
            res.Left = Follow(res.Marks, _prevL, LaneLeftX, out res.LeftHits);
            res.Right = Follow(res.Marks, _prevR, LaneRightX, out res.RightHits);
            res.Left = Smooth(res.Left, _prevL);
            res.Right = Smooth(res.Right, _prevR);

            // 4. Centre line and confidence.
            double conf;
            if (res.Left.Valid && res.Right.Valid)
            {
                double w = res.Right.X(0) - res.Left.X(0);
                res.WidthPx = w;
                bool widthOk = Math.Abs(w - LanePx) / LanePx < 0.35;
                if (widthOk) _widthPx = _widthPx * 0.9 + w * 0.1;
                res.Center = new LineFit
                {
                    A = (res.Left.A + res.Right.A) / 2, B = (res.Left.B + res.Right.B) / 2, C = (res.Left.C + res.Right.C) / 2, Valid = true,
                };
                conf = (res.LeftHits + res.RightHits) / (2.0 * NWin) * (widthOk ? 1.0 : 0.4);
                res.Status = widthOk ? "Both lines" : "Lane width looks wrong";
            }
            else if (res.Left.Valid || res.Right.Valid)
            {
                var side = res.Left.Valid ? res.Left : res.Right;
                double shift = res.Left.Valid ? _widthPx / 2 : -_widthPx / 2;
                res.Center = new LineFit { A = side.A, B = side.B, C = side.C + shift, Valid = true };
                conf = (res.Left.Valid ? res.LeftHits : res.RightHits) / (double)NWin * 0.6;
                res.Status = res.Left.Valid ? "Left line only" : "Right line only";
            }
            else
            {
                conf = 0;
                res.Status = mean < 25 ? "Too dark to see the lines" : "Can't find the lines";
            }

            // A big jump from the last picture is suspicious.
            if (res.Center.Valid && !double.IsNaN(_prevCenterX) && Math.Abs(res.Center.X(0) - _prevCenterX) > LanePx * 0.25) conf *= 0.6;
            _prevCenterX = res.Center.Valid ? res.Center.X(0) : double.NaN;

            _conf = _conf * 0.6 + conf * 0.4;
            res.Confidence = Math.Clamp(_conf, 0, 1);
            _prevL = res.Left.Valid ? res.Left : default;
            _prevR = res.Right.Valid ? res.Right : default;
            return res;
        }

        private void Decay(LaneResult res)
        {
            _conf *= 0.5;
            res.Confidence = _conf;
            _prevL = default; _prevR = default;
        }

        private static LineFit Smooth(LineFit now, LineFit prev)
        {
            if (!now.Valid || !prev.Valid) return now;
            const double k = 0.5;
            return new LineFit { A = prev.A * (1 - k) + now.A * k, B = prev.B * (1 - k) + now.B * k, C = prev.C * (1 - k) + now.C * k, Valid = true };
        }

        /// <summary>Sliding windows from the bottom up, then a least-squares curve.</summary>
        private static LineFit Follow(byte[] marks, LineFit prev, int expectedX, out int hits)
        {
            hits = 0;
            double cx;
            if (prev.Valid) cx = prev.X(0);
            else
            {
                // Strongest column of paint near where this line should be, in the bottom third.
                int best = -1, bestCount = 0;
                for (int u = Math.Max(0, expectedX - 30); u < Math.Min(W, expectedX + 30); u++)
                {
                    int count = 0;
                    for (int v = H * 2 / 3; v < H; v++) if (marks[v * W + u] != 0) count++;
                    if (count > bestCount) { bestCount = count; best = u; }
                }
                if (best < 0 || bestCount < 5) return default;
                cx = best;
            }

            var xs = new List<double>(); var ys = new List<double>();
            double step = 0;
            for (int win = 0; win < NWin; win++)
            {
                int yTop = H - (win + 1) * WinH, yBot = H - win * WinH;
                if (prev.Valid) cx = prev.X(win * WinH + WinH / 2.0);   // follow last picture's curve
                int x0 = (int)Math.Max(0, cx - WinHalf), x1 = (int)Math.Min(W - 1, cx + WinHalf);
                double sx = 0; int n = 0;
                for (int v = yTop; v < yBot; v++)
                    for (int u = x0; u <= x1; u++)
                        if (marks[v * W + u] != 0) { xs.Add(u); ys.Add(H - 1 - v); sx += u; n++; }
                if (n >= 4)
                {
                    hits++;
                    double nx = sx / n;
                    step = nx - cx;
                    cx = nx;
                }
                else cx += step;   // carry on in the same direction through gaps (dashed lines)
                if (cx < 0 || cx >= W) break;
            }
            if (hits < 3) return default;

            double minY = double.MaxValue, maxY = double.MinValue;
            foreach (var y in ys) { if (y < minY) minY = y; if (y > maxY) maxY = y; }
            bool curve = maxY - minY > H * 0.35;
            return Fit(xs, ys, curve);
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

            // Normal equations for [a b c].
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
            // A curve bending wildly is noise: fall back to straight.
            if (Math.Abs(fit.A) * H * H > LanePx * 1.5) return Fit(xs, ys, false);
            return fit;
        }
    }
}
