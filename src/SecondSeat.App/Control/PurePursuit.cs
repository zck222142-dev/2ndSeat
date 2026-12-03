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
        public double MaxSteerAngle = 0.57;     // radians at full lock: measured from drives (yaw rate vs effective steering)
        public double MinLookahead = 8;         // metres
        public double LookaheadSeconds = 1.2;   // extra lookahead per m/s of speed
        public double SteerSign = 1;            // confirmed in game: positive = left
        public double MaxLookahead = 45;        // metres; past the end of what vision sees the lane is carried on straight
        /// <summary>
        /// How far ahead in time to plan from: the truck keeps moving while the picture is
        /// processed and the wheel turns (relative steering), about half a second in all.
        /// Steering from where the truck WILL be stops the weave at highway speed.
        /// </summary>
        public double PredictSeconds = 0.5;

        /// <summary>
        /// Returns steering -1..1, or null if the path is unusable (too short, behind us).
        /// </summary>
        public float? Steer(TruckState truck, IReadOnlyList<PathPoint> path)
        {
            if (path == null || path.Count < 2) return null;

            double speed = Math.Abs(truck.Speed);
            double lookahead = Math.Min(MaxLookahead, Math.Max(MinLookahead, speed * LookaheadSeconds));

            // Where the truck will be in PredictSeconds, turning as the wheel is turned now.
            double theta = truck.Heading * 2 * Math.PI;           // CCW, 0 = north (-z)
            double yawRate = truck.Speed * Math.Tan(truck.EffSteer * MaxSteerAngle) / Wheelbase;
            double px = truck.X, pz = truck.Z;
            const int steps = 10;
            double h = PredictSeconds / steps;
            for (int i = 0; i < steps; i++)
            {
                px += truck.Speed * -Math.Sin(theta) * h;
                pz += truck.Speed * -Math.Cos(theta) * h;
                theta += yawRate * h;
            }
            double fx = -Math.Sin(theta), fz = -Math.Cos(theta);

            // First path point ahead of the predicted truck and at least 'lookahead' away.
            PathPoint? target = null;
            PathPoint? lastAhead = null, prevAhead = null;
            foreach (var p in path)
            {
                double dx = p.X - px, dz = p.Z - pz;
                double ahead = dx * fx + dz * fz;
                if (ahead <= 0) continue;
                prevAhead = lastAhead; lastAhead = p;
                if (dx * dx + dz * dz >= lookahead * lookahead) { target = p; break; }
            }
            // Path ends sooner (vision sees ~20 m): carry its last stretch on in a straight line.
            if (target == null && lastAhead != null && prevAhead != null)
            {
                double ex = lastAhead.Value.X - prevAhead.Value.X, ez = lastAhead.Value.Z - prevAhead.Value.Z;
                double el = Math.Sqrt(ex * ex + ez * ez);
                if (el > 1e-3)
                {
                    ex /= el; ez /= el;
                    for (double s = 1; s <= 80; s += 1)
                    {
                        double qx = lastAhead.Value.X + ex * s, qz = lastAhead.Value.Z + ez * s;
                        double dx = qx - px, dz = qz - pz;
                        if (dx * dx + dz * dz >= lookahead * lookahead) { target = new PathPoint(qx, qz); break; }
                    }
                }
            }
            if (target == null) return null;

            // Target in truck-local coordinates: forward and sideways (left positive).
            double tx = target.Value.X - px, tz = target.Value.Z - pz;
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
