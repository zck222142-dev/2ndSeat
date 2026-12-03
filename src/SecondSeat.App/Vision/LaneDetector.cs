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

        public bool Calibrated => _quad != null;

        /// <summary>Points in 0..1 of the picture: near-left, near-right, far-left, far-right (x, y each).</summary>
        public void SetCalibration(float[] quad)
        {
            _quad = quad != null && quad.Length == 8 ? (float[])quad.Clone() : null;
            _srcIndex = null;
            _prevL = default; _prevR = default; _conf = 0; _widthPx = LanePx;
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
            if (_srcIndex == null || _mapW != f.Width || _mapH != f.Height || _stride != f.Stride)
            {
                _stride = f.Stride;
                try { BuildMap(f.Width, f.Height); }
                catch (Exception ex) { res.Status = "Calibration problem: " + ex.Message; return res; }
            }

            // Grey and "yellowness" top-down pictures.
            var g = res.TopDown;
            var yel = new byte[W * H];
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
                int y = (r + gr) / 2 - b;                      // yellow: red+green high, blue low
                yel[i] = (byte)Math.Clamp(y, 0, 255);
                sum += grey; valid++;
                if (inLane) laneValid++;
            }
            if (laneValid < laneTotal * 3 / 4) { res.Status = "Your lane is off the picture: show vision your lane again"; return res; }
            double mean = (double)sum / Math.Max(1, valid);
            if (mean < 2) { res.Status = "Picture is black: set the game to borderless or windowed"; Decay(res); return res; }

            // 2. Paint: stripes in brightness (relative) or in yellowness.
            var ridge = new float[W * H];
            var isYellow = new bool[W * H];
            var hist = new int[256];
            int positives = 0;
            for (int v = 0; v < H; v++)
            {
                int row = v * W;
                for (int u = RidgeGap + 1; u < W - RidgeGap - 1; u++)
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
            if (positives == 0) { res.Status = "No lane paint visible"; Decay(res); return res; }
            // Keep the strongest ~5% of stripes, but never accept faint noise or reject strong paint.
            int want = (int)(positives * 0.05), acc = 0, p95 = 255;
            for (int k = 255; k >= 0; k--) { acc += hist[k]; if (acc >= want) { p95 = k; break; } }
            double threshold = Math.Clamp(p95, 10, 40);
            var raw = new byte[W * H];
            for (int i = 0; i < W * H; i++)
                if (ridge[i] >= threshold) raw[i] = (byte)(isYellow[i] ? 128 : 255);

            // Drop dots (reflectors, cat's eyes, glare): paint has to run along the road for at
            // least 5 of the 7 rows around it (allowing a pixel of sideways drift).
            for (int v = 3; v < H - 3; v++)
                for (int u = 1; u < W - 1; u++)
                {
                    int i = v * W + u;
                    if (raw[i] == 0) continue;
                    int rows = 0;
                    for (int dv = -3; dv <= 3; dv++)
                    {
                        int j = (v + dv) * W + u;
                        if (raw[j - 1] != 0 || raw[j] != 0 || raw[j + 1] != 0) rows++;
                    }
                    if (rows >= 5) res.Marks[i] = raw[i];
                }

            // 3. Candidate lines.
            res.Candidates = FindCandidates(res.Marks);

            // 4. Pick our lane.
            Choose(res, mean);
            return res;
        }

        /// <summary>How much brighter a pixel is than the road a few pixels to both sides.</summary>
        private static double Stripe(byte[] img, int row, int u, bool relative)
        {
            double c = (img[row + u - 1] + img[row + u] * 2 + img[row + u + 1]) / 4.0;
            double l = (img[row + u - RidgeGap - 1] + img[row + u - RidgeGap] + img[row + u - RidgeGap + 1]) / 3.0;
            double r = (img[row + u + RidgeGap - 1] + img[row + u + RidgeGap] + img[row + u + RidgeGap + 1]) / 3.0;
            double diff = c - Math.Max(l, r);
            if (diff <= 0) return 0;
            return relative ? diff * 100 / ((l + r) / 2 + 20) : diff;
        }

        // ------------------------------------------------------------------ 3. candidates

        private static List<Candidate> FindCandidates(byte[] marks)
        {
            // Paint per column in the bottom 45%, lightly smoothed.
            var col = new double[W];
            for (int u = 0; u < W; u++)
            {
                int c = 0;
                for (int v = (int)(H * 0.55); v < H; v++) if (marks[v * W + u] != 0) c++;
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

        /// <summary>Follow one line upward with narrow windows that lock onto the strongest stripe.</summary>
        private static Candidate Follow(byte[] marks, int startX)
        {
            var xs = new List<double>(); var ys = new List<double>();
            int hits = 0, yellow = 0, total = 0;
            double cx = startX, step = 0;
            for (int win = 0; win < NWin; win++)
            {
                int yTop = H - (win + 1) * WinH, yBot = H - win * WinH;
                int x0 = (int)Math.Max(1, cx - WinHalf), x1 = (int)Math.Min(W - 2, cx + WinHalf);
                // Strongest column (with neighbours) inside the window, but stay on our own stripe
                // when a neighbour (the other half of a double line) is only about as strong.
                int bestU = -1, bestCount = 0, nearU = -1, nearCount = 0;
                for (int u = x0; u <= x1; u++)
                {
                    int c = 0;
                    for (int v = yTop; v < yBot; v++)
                        for (int du = -1; du <= 1; du++)
                            if (marks[v * W + u + du] != 0) c++;
                    if (c > bestCount) { bestCount = c; bestU = u; }
                    if (Math.Abs(u - cx) <= 3 && c > nearCount) { nearCount = c; nearU = u; }
                }
                if (nearU >= 0 && nearCount >= bestCount * 0.7) { bestU = nearU; bestCount = nearCount; }
                if (bestCount >= 3)
                {
                    hits++;
                    for (int v = yTop; v < yBot; v++)
                        for (int u = Math.Max(0, bestU - 2); u <= Math.Min(W - 1, bestU + 2); u++)
                        {
                            byte m = marks[v * W + u];
                            if (m == 0) continue;
                            xs.Add(u); ys.Add(H - 1 - v); total++;
                            if (m == 128) yellow++;
                        }
                    step = Math.Clamp(bestU - cx, -3, 3);   // lane lines run nearly straight up; a road turning off sideways escapes
                    cx = bestU;
                }
                else cx += step;   // carry on through gaps (dashed lines)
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
                                 + (2.0 * NWin - a.Hits - b.Hits) / (2.0 * NWin) + Math.Min(cont, 1.5);
                    if (score < bestScore) { bestScore = score; bestA = a; bestB = b; bestParallel = parallel; bestW = w0; }
                }

            double conf;
            LineFit left = default, right = default;
            if (bestA != null && bestParallel <= 0.3)
            {
                left = bestA.Fit; right = bestB.Fit;
                res.LeftReal = res.RightReal = true;
                res.LeftHits = bestA.Hits; res.RightHits = bestB.Hits;
                res.WidthPx = bestW;
                _widthPx = Math.Clamp(_widthPx * 0.95 + bestW * 0.05, LanePx * 0.75, LanePx * 1.3);
                conf = Math.Min(1, (bestA.Hits + bestB.Hits) / (2.0 * 9)) * (1 - Math.Abs(bestW - expW) / expW);
                res.Status = bestA.Double || bestB.Double ? "Both lines (double line)" : "Both lines";
                _lastBothUtc = _now;
            }
            else
            {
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
                    double s = dist / expW + straight * 0.5 + (NWin - c.Hits) / (double)NWin;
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
                    res.Status = bestA != null ? "Road splits ahead (exit?): following the straight line"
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

            if (left.Valid && right.Valid)
            {
                // Smooth with the last picture unless the lane jumped (a lane change happened).
                bool jumped = havePrev && Math.Abs((left.X(0) + right.X(0)) / 2 - (_prevL.X(0) + _prevR.X(0)) / 2) > expW * 0.4;
                if (!jumped && havePrev) { left = Blend(left, _prevL); right = Blend(right, _prevR); }
                if (jumped) conf *= 0.7;
                res.Left = left; res.Right = right;
                res.Center = new LineFit { A = (left.A + right.A) / 2, B = (left.B + right.B) / 2, C = (left.C + right.C) / 2, Valid = true };
                _prevL = left; _prevR = right;
            }
            else { _prevL = default; _prevR = default; }

            _conf = _conf * 0.6 + Math.Clamp(conf, 0, 1) * 0.4;
            res.Confidence = Math.Clamp(_conf, 0, 1);
        }

        private static LineFit Blend(LineFit now, LineFit prev)
        {
            const double k = 0.55;
            return new LineFit { A = prev.A * (1 - k) + now.A * k, B = prev.B * (1 - k) + now.B * k, C = prev.C * (1 - k) + now.C * k, Valid = true };
        }

        private void Decay(LaneResult res)
        {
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
