using System;
using System.Collections.Generic;
using SecondSeat.Core;

namespace SecondSeat.Control
{
    /// <summary>
    /// Keeps the truck in its lane the way real lane-keeping systems do, from the signals that
    /// proved reliable in the recordings:
    ///  - e: how far the truck is from the lane centre (vision, metres, left positive)
    ///  - h: which way the truck points relative to the lane (vision's lane angle, heavily
    ///       smoothed, and carried between pictures by the truck's exact turning from the game)
    ///  - the lane's curve (vision), as a gentle feed-forward
    /// Steering = lane curve − ω²/v²·(e − wanted e) − 2ζω/v·h: a calm, critically damped pull back
    /// to the centre over ~6-8 s at any speed. It plans from where the truck will be once the wheel
    /// has turned (about a third of a second), so the delay can't build into a weave.
    /// Simulated with the measured delays and noise: steady from 25 to 65 mph, and still steady
    /// with twice the delay or a lane angle twice too big.
    /// </summary>
    public sealed class LaneKeeper
    {
        public double Wheelbase = 5.5;
        public double MaxSteerAngle = 0.57;    // measured: radians at full lock
        public double Omega = 0.7;             // how briskly it returns to the centre (rad/s)
        public double Zeta = 0.9;              // damping: just under 1 = no overshoot
        public double WheelLag = 0.35;         // seconds for the wheel to follow a command (relative steering loop)
        public double AngleSmoothing = 0.3;    // seconds: vision's lane angle is noisy
        public double OffsetSmoothing = 0.1;   // seconds
        public double MaxSteer = 0.5;          // never more than half lock from lane keeping
        public double CurveSmoothing = 0.8;    // seconds

        private double _e, _h, _curv;
        private bool _have;
        private DateTime _lastVision = DateTime.MinValue, _lastTick = DateTime.MinValue;
        private float _lastHeading;
        private int _lastJumps;
        private double _lastCmd;

        /// <summary>What the keeper believes, for the UI and recordings.</summary>
        public double Offset => _e;
        public double HeadingError => _h;
        public double Curvature => _curv;

        public void Reset() { _have = false; _lastCmd = 0; }

        /// <summary>
        /// One control step. path = lane centre ahead in world metres (from vision), nearM = how far
        /// ahead its first point is. wantedOffset = where to sit (lane change, curve lean), left positive.
        /// Returns steering -1..1, or null when there's no usable lane.
        /// </summary>
        public float? Steer(TruckState truck, IReadOnlyList<PathPoint> path, DateTime capturedUtc, int laneJumps,
                            double wantedOffset, DateTime now, double wantedRate = 0, double wantedAccel = 0)
        {
            double v = Math.Max(5, Math.Abs(truck.Speed));
            double dt = _lastTick == DateTime.MinValue ? 0 : Math.Clamp((now - _lastTick).TotalSeconds, 0, 0.1);
            _lastTick = now;

            // Exact turning from the game: heading change since last step.
            double dyaw = (((truck.Heading - _lastHeading) % 1 + 1.5) % 1 - 0.5) * 2 * Math.PI;
            if (!_have || dt == 0) dyaw = 0;
            _lastHeading = truck.Heading;

            // Carry the estimate forward between pictures.
            if (_have && dt > 0)
            {
                _e += truck.Speed * _h * dt;
                _h += dyaw - _curv * truck.Speed * dt;
            }

            // A new picture: blend in what vision sees.
            if (capturedUtc != _lastVision && path != null && path.Count >= 3)
            {
                double vdt = _lastVision == DateTime.MinValue ? 1 : Math.Clamp((capturedUtc - _lastVision).TotalSeconds, 0, 1);
                _lastVision = capturedUtc;
                if (Fit(truck, path, out double near, out double off, out double angle, out double curv))
                {
                    double hVis = -angle;                       // lane angled right = truck pointing left of it
                    double age = Math.Clamp((now - capturedUtc).TotalSeconds, 0, 0.3);
                    double eVis = off - near * hVis + truck.Speed * hVis * age;   // at the truck, now
                    bool jumped = laneJumps != _lastJumps;
                    _lastJumps = laneJumps;
                    if (!_have || jumped) { _e = eVis; _h = hVis; _curv = curv; _have = true; }
                    else
                    {
                        double ah = Math.Exp(-vdt / AngleSmoothing), ae = Math.Exp(-vdt / OffsetSmoothing);
                        _h = ah * _h + (1 - ah) * hVis;
                        _e = ae * _e + (1 - ae) * eVis;
                        // The lane's curve changes slowly on real roads: a ramp edge bending away for
                        // a moment must not drag the truck with it.
                        double ac = Math.Exp(-vdt / CurveSmoothing);
                        _curv = ac * _curv + (1 - ac) * curv;
                    }
                }
            }
            if (!_have) return null;
            if ((now - _lastVision).TotalSeconds > 0.6) return null;   // vision stalled

            // Plan from where the truck will be once the wheel has followed (relative steering lag).
            double ep = _e, hp = _h, wheel = truck.EffSteer;
            const int steps = 8;
            double step = WheelLag / steps;
            for (int i = 0; i < steps; i++)
            {
                wheel += (_lastCmd - wheel) * Math.Min(1, step / WheelLag);
                double k = Math.Tan(wheel * MaxSteerAngle) / Wheelbase;
                ep += truck.Speed * hp * step;
                hp += (k - _curv) * truck.Speed * step;
            }

            // Moving the wanted spot (lane change): steer into the move from the start and ease off
            // as it ends (rate and acceleration of the planned move), instead of chasing it.
            double hWanted = Math.Clamp(wantedRate / v, -0.08, 0.08);
            double kWanted = Math.Clamp(wantedAccel / (v * v), -0.01, 0.01);
            double kc = _curv + kWanted - Omega * Omega / (v * v) * (ep - wantedOffset) - 2 * Zeta * Omega / v * (hp - hWanted);
            double cmd = Math.Clamp(Math.Atan(kc * Wheelbase) / MaxSteerAngle, -MaxSteer, MaxSteer);
            _lastCmd = cmd;
            return (float)cmd;
        }

        /// <summary>Lane centre in truck coordinates (ahead, left), fitted as left = a + b·ahead + c·ahead².</summary>
        private static bool Fit(TruckState truck, IReadOnlyList<PathPoint> path, out double near, out double off, out double angle, out double curv)
        {
            var (fx, fz) = truck.Forward;
            double lx = fz, lz = -fx;
            int n = path.Count;
            double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, t0 = 0, t1 = 0, t2 = 0;
            near = double.MaxValue;
            for (int i = 0; i < n; i++)
            {
                double dx = path[i].X - truck.X, dz = path[i].Z - truck.Z;
                double a = dx * fx + dz * fz, l = dx * lx + dz * lz;
                near = Math.Min(near, a);
                double a2 = a * a;
                s0 += 1; s1 += a; s2 += a2; s3 += a2 * a; s4 += a2 * a2;
                t0 += l; t1 += l * a; t2 += l * a2;
            }
            // Solve the 3x3 normal equations.
            double[,] m = { { s0, s1, s2, t0 }, { s1, s2, s3, t1 }, { s2, s3, s4, t2 } };
            for (int c = 0; c < 3; c++)
            {
                int p = c;
                for (int r = c + 1; r < 3; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
                if (Math.Abs(m[p, c]) < 1e-9) { off = angle = curv = 0; return false; }
                for (int k = 0; k < 4; k++) (m[c, k], m[p, k]) = (m[p, k], m[c, k]);
                for (int r = 0; r < 3; r++)
                {
                    if (r == c) continue;
                    double f = m[r, c] / m[c, c];
                    for (int k = c; k < 4; k++) m[r, k] -= f * m[c, k];
                }
            }
            double ca = m[0, 3] / m[0, 0], cb = m[1, 3] / m[1, 1], cc = m[2, 3] / m[2, 2];
            near = Math.Max(0, near);
            off = -(ca + cb * near + cc * near * near);          // truck left of the lane centre = positive
            angle = Math.Atan(cb + 2 * cc * near);                // lane direction vs truck, left positive
            curv = Math.Clamp(2 * cc, -1.0 / 150, 1.0 / 150);    // lane curvature, left positive
            return true;
        }
    }
}
