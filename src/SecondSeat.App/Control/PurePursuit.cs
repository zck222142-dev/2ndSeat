using System;
using System.Collections.Generic;
using SecondSeat.Core;

namespace SecondSeat.Control
{
    /// <summary>A point on the path we want to follow, in world x/z metres.</summary>
    public readonly struct PathPoint
    {
        public readonly double X, Z;
        public PathPoint(double x, double z) { X = x; Z = z; }
    }

    /// <summary>
    /// Pure pursuit steering: pick a point on the path a little way ahead, work out the
    /// arc that would carry the truck through it, and steer for that arc.
    /// Lookahead grows with speed so the truck doesn't weave on the highway.
    ///
    /// Tuning numbers are starting guesses: expect to adjust them on the first test drives.
    /// </summary>
    public sealed class PurePursuit
    {
        public double Wheelbase = 5.5;          // metres, typical tractor; refine per truck later
        public double MaxSteerAngle = 0.6;      // radians at full lock (game value, to be measured)
        public double MinLookahead = 8;         // metres
        public double LookaheadSeconds = 1.2;   // extra lookahead per m/s of speed
        public double SteerSign = 1;            // confirmed in game: positive = left
        public double MaxLookahead = 25;        // never look further than vision can see

        /// <summary>
        /// Returns steering -1..1, or null if the path is unusable (too short, behind us).
        /// </summary>
        public float? Steer(TruckState truck, IReadOnlyList<PathPoint> path)
        {
            if (path == null || path.Count < 2) return null;

            double lookahead = Math.Min(MaxLookahead, Math.Max(MinLookahead, Math.Abs(truck.Speed) * LookaheadSeconds));
            var (fx, fz) = truck.Forward;

            // First path point that is ahead of the truck and at least 'lookahead' away.
            PathPoint? target = null;
            foreach (var p in path)
            {
                double dx = p.X - truck.X, dz = p.Z - truck.Z;
                double ahead = dx * fx + dz * fz;
                if (ahead <= 0) continue;
                if (dx * dx + dz * dz >= lookahead * lookahead) { target = p; break; }
            }
            if (target == null) return null;

            // Target in truck-local coordinates: forward and sideways (left positive).
            double tx = target.Value.X - truck.X, tz = target.Value.Z - truck.Z;
            double forward = tx * fx + tz * fz;
            double left = tx * fz - tz * fx;   // forward rotated 90° counter-clockwise (seen from above)
            double dist2 = forward * forward + left * left;
            if (dist2 < 1e-6) return null;

            // Arc through the target: curvature = 2 * sideways / distance².
            double curvature = 2 * left / dist2;
            double angle = Math.Atan(curvature * Wheelbase);
            return (float)Math.Clamp(SteerSign * angle / MaxSteerAngle, -1, 1);
        }
    }
}
