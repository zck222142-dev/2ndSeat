using System;
using System.Collections.Generic;
using SecondSeat.Control;
using SecondSeat.Core;

namespace SecondSeat.Brains
{
    public enum DriveMode
    {
        Off,          // not driving
        LaneAssist,   // 2nd|Seat steers, player does throttle / brake
        Full,         // 2nd|Seat steers and controls speed (needs vision)
    }

    /// <summary>
    /// The decision for one frame: either a command, or "hand control back" with a reason.
    /// </summary>
    public sealed class Decision
    {
        public DriveCommand? Command { get; init; }
        public string HandBackReason { get; init; }
        public double TargetSpeed { get; init; }
        public IReadOnlyList<string> Why { get; init; } = Array.Empty<string>();

        public static Decision HandBack(string reason) => new Decision { HandBackReason = reason };
    }

    /// <summary>
    /// Puts the two brains together. The rules, in order:
    ///   1. The player always wins: touching the brake hands control back.
    ///   2. Anything stale or unsure -> slow down / hand back, never guess.
    ///   3. Map sets the plan (path, comfort speed). Vision can only make it MORE careful
    ///      (slower, more gap, brake), never faster than the map allows.
    ///   4. If map and vision disagree about where the lane is, vision wins; if they
    ///      disagree by a lot, hand back.
    /// </summary>
    public sealed class Arbiter
    {
        public DriveMode Mode = DriveMode.Off;

        public double MaxStateAgeMs = 100;        // truck state older than this = stale
        public double MaxVisionAgeMs = 150;       // vision frame older than this = vision fell behind
        public float MinVisionConfidence = 0.6f;
        public double MaxLaneDisagreement = 1.2;  // metres between map and vision lane centres
        public double TimeGapSeconds = 3.0;       // following distance in seconds
        public double SetSpeed = 25;              // m/s the player asked for (≈ 56 mph); capped by limits

        /// <summary>TODO(verify on first test): does the game's input_brake include our own device's brake?</summary>
        public bool InputIncludesSeat = true;

        private readonly PurePursuit _steer = new PurePursuit();
        private readonly SpeedController _speed = new SpeedController();
        private DriveCommand _last = DriveCommand.Coast;
        private DateTime _lastUpdate = DateTime.UtcNow;

        public Decision Decide(TruckState truck, Horizon map, VisionReport vision)
        {
            var now = DateTime.UtcNow;
            double dt = Math.Clamp((now - _lastUpdate).TotalSeconds, 0.001, 0.1);
            _lastUpdate = now;
            var why = new List<string>();

            if (Mode == DriveMode.Off) return Reset(null);
            if (truck == null || (now - truck.ReceivedUtc).TotalMilliseconds > MaxStateAgeMs)
                return Reset("No fresh data from the game");
            if (truck.Paused) return Reset("Game paused");

            // 1. Player takeover.
            float playerBrake = InputIncludesSeat ? truck.InBrake - _last.Brake : truck.InBrake;
            if (playerBrake > 0.1f) return Reset("You pressed the brake");

            // 2. Freshness / confidence.
            bool visionOk = vision != null
                && (now - vision.CapturedUtc).TotalMilliseconds <= MaxVisionAgeMs
                && vision.Confidence >= MinVisionConfidence;
            if (Mode == DriveMode.Full && !visionOk)
                return Reset("Vision is behind or unsure");
            if (map == null || !map.Usable)
                return Reset(map?.Notes is { Count: > 0 } ? map.Notes[0] : "Map can't guide here");

            // 3/4. Steering: follow the map's path, nudged by vision's lane offset.
            var path = map.Path;
            if (visionOk && vision.LaneOffset is float seenOffset)
            {
                // Map's own idea of our offset vs. vision's. Big gap = one of them is wrong.
                double mapOffset = LateralOffset(truck, path);
                double gap = seenOffset - mapOffset;
                if (Math.Abs(gap) > MaxLaneDisagreement) return Reset("Map and vision disagree about the lane");
                // Vision says we're further left than the map thinks -> the real lane is to our right.
                path = Shift(truck, path, -gap);   // trust vision for the fine position
                if (Math.Abs(gap) > 0.2) why.Add($"vision corrected lane by {gap:0.0} m");
            }

            float? steer = _steer.Steer(truck, path);
            if (steer == null) return Reset("Lost the path ahead");

            if (Mode == DriveMode.LaneAssist)
            {
                _last = new DriveCommand(steer.Value, 0, 0);
                return new Decision { Command = _last, Why = why };
            }

            // Full: speed = the most careful of everything.
            double target = Math.Min(SetSpeed, map.ComfortSpeed);
            if (truck.SpeedLimit > 0) target = Math.Min(target, truck.SpeedLimit);
            if (map.Notes != null) why.AddRange(map.Notes);

            if (vision.LeadDistance is float lead)
            {
                double wantGap = Math.Max(10, truck.Speed * TimeGapSeconds);
                if (lead < wantGap)
                {
                    target = Math.Min(target, Math.Max(0, truck.Speed - (wantGap - lead) * 0.3));
                    why.Add($"car ahead at {lead:0} m");
                }
                if (vision.LeadBrakeLights) { target = Math.Min(target, truck.Speed - 2); why.Add("brake lights ahead"); }
            }
            if (vision.CutIn) { target = Math.Min(target, truck.Speed - 3); why.Add("someone cutting in"); }
            if (vision.StopLight) { target = Math.Min(target, StopSpeed(truck, vision.StopLightDistance)); why.Add("red light"); }
            if (vision.Hazard) { target = Math.Min(target, 8); why.Add(vision.HazardKind ?? "hazard ahead"); }

            target = Math.Max(0, target);
            var (throttle, brake) = _speed.Update(truck.Speed, target, dt);
            _last = new DriveCommand(steer.Value, throttle, brake);
            return new Decision { Command = _last, TargetSpeed = target, Why = why };
        }

        private Decision Reset(string reason)
        {
            _speed.Reset();
            _last = DriveCommand.Coast;
            return reason == null ? new Decision() : Decision.HandBack(reason);
        }

        /// <summary>Speed that lets us stop comfortably (~1.5 m/s²) before the light.</summary>
        private static double StopSpeed(TruckState truck, float? distance)
        {
            if (distance is not float d) return truck.Speed - 3;
            return Math.Sqrt(2 * 1.5 * Math.Max(0, d - 5));
        }

        /// <summary>Truck's sideways distance from the path (left positive), using the nearest point.</summary>
        private static double LateralOffset(TruckState truck, IReadOnlyList<PathPoint> path)
        {
            var (fx, fz) = truck.Forward;
            double best = double.MaxValue, offset = 0;
            foreach (var p in path)
            {
                double dx = truck.X - p.X, dz = truck.Z - p.Z;
                double d2 = dx * dx + dz * dz;
                if (d2 < best) { best = d2; offset = dx * fz - dz * fx; }
            }
            return offset;
        }

        /// <summary>Moves the whole path sideways (relative to the truck's heading) by 'metres', left positive.</summary>
        private static IReadOnlyList<PathPoint> Shift(TruckState truck, IReadOnlyList<PathPoint> path, double metres)
        {
            var (fx, fz) = truck.Forward;
            double lx = fz, lz = -fx;   // left of forward
            var shifted = new PathPoint[path.Count];
            for (int i = 0; i < path.Count; i++)
                shifted[i] = new PathPoint(path[i].X + lx * metres, path[i].Z + lz * metres);
            return shifted;
        }
    }
}
