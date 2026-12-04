using System;
using System.Collections.Generic;
using System.Linq;

namespace SecondSeat.Vision
{
    /// <summary>
    /// Measures how far the top-down view really reaches, from the dashed lane lines.
    /// Highway dashes repeat at a fixed spacing (US: 10 ft paint + 30 ft gap = 12.19 m), so the
    /// number of top-down rows between one dash and the next gives rows per metre directly.
    /// The calibration's far-distance guess was about 2x short on the first test setup, which
    /// made every lane angle and curve look twice as sharp: this replaces the guess with a
    /// measurement, on any setup, without the player doing anything.
    /// </summary>
    public sealed class DistanceScale
    {
        public double DashCycleMetres = 12.19;
        private readonly Queue<int> _periods = new Queue<int>();
        private const int Keep = 120, Need = 30;

        /// <summary>Rows per metre once enough dashes agree, else null.</summary>
        public double? RowsPerMetre { get; private set; }
        public int Samples => _periods.Count;

        /// <summary>Feed one processed picture (only call when the lane is clear and the truck is moving).</summary>
        public void Add(LaneResult lane)
        {
            if (lane?.Marks == null || !lane.Left.Valid || !lane.Right.Valid) return;
            foreach (var fit in new[] { lane.Left, lane.Right })
            {
                int p = Period(lane.Marks, fit);
                if (p <= 0) continue;
                _periods.Enqueue(p);
                while (_periods.Count > Keep) _periods.Dequeue();
            }
            if (_periods.Count >= Need)
            {
                var s = _periods.OrderBy(x => x).ToArray();
                double med = s[s.Length / 2], q1 = s[s.Length / 4], q3 = s[s.Length * 3 / 4];
                if ((q3 - q1) / med < 0.2) RowsPerMetre = med / DashCycleMetres;
            }
        }

        /// <summary>Rows from one dash to the next along this line, or 0 if it isn't a clear dashed line.</summary>
        private static int Period(byte[] marks, LineFit fit)
        {
            int H = LaneDetector.H, W = LaneDetector.W;
            var prof = new double[H];
            int on = 0;
            for (int v = 0; v < H; v++)
            {
                int y = H - 1 - v;
                int x = (int)Math.Round(fit.X(y));
                if (x < 2 || x >= W - 2) continue;
                byte m = 0;
                for (int dx = -2; dx <= 2; dx++) m = Math.Max(m, marks[v * W + x + dx]);
                prof[v] = m > 0 ? 1 : 0;
                if (m > 0) on++;
            }
            double frac = on / (double)H;
            if (frac < 0.15 || frac > 0.8) return 0;      // empty, or a solid line
            double mean = prof.Average();
            for (int i = 0; i < H; i++) prof[i] -= mean;
            double ac0 = prof.Sum(x => x * x);
            if (ac0 < 1e-6) return 0;
            double Ac(int lag) { double s = 0; for (int i = 0; i + lag < H; i++) s += prof[i] * prof[i + lag]; return s / ac0; }
            int lo = 1;
            while (lo < 200 && Ac(lo) >= 0) lo++;
            if (lo >= 200) return 0;
            int best = -1; double bestV = 0.3;
            for (int lag = lo; lag < 230; lag++) { double a = Ac(lag); if (a > bestV) { bestV = a; best = lag; } }
            return best > 0 && best < 229 ? best : 0;
        }
    }
}
