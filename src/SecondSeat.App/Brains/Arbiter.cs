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
        Full,         // 2nd|Seat steers and controls speed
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
    /// Puts the two brains together. Vision drives; the map only advises. The rules, in order:
    ///   1. The player always wins: touching the brake hands control back.
    ///   2. Vision must see the lane, recently and confidently. If not: hand back, never guess.
    ///   3. Steering follows the lane vision sees. The map may nudge it: lean a little to the
    ///      outside before a big curve (the trailer cuts in).
    ///   4. Speed (full drive): the most careful of set speed, speed limit, the map's
    ///      comfortable curve speed (if the map knows the road), and vision's confidence.
    ///   Blinker on: 2nd|Seat stops steering so you can change lanes; it picks up the new lane after.
    ///   5. The map never stops 2nd|Seat on its own: if it doesn't know the road, it just
    ///      gives no hints.
    /// </summary>
    public sealed class Arbiter
    {
        public DriveMode Mode = DriveMode.Off;

        public double MaxStateAgeMs = 100;        // truck state older than this = stale
        public float MinVisionConfidence = 0.55f;
        public double TimeGapSeconds = 3.0;       // following distance in seconds (used once vision sees cars)
        public double SetSpeed = 25;              // m/s the player asked for; capped by limits
        public int VisionFps = 30;

        /// <summary>Confirmed behaviour still to check: does the game's input_brake include our own device's brake?</summary>
        public bool InputIncludesSeat = true;

        private DateTime? _splitSinceUtc;
        private readonly PurePursuit _steer = new PurePursuit();
        private readonly SpeedController _speed = new SpeedController();
        private DriveCommand _last = DriveCommand.Coast;
        private double _smoothTarget = double.NaN;   // target speed after comfort limits

        public const double ComfortSlowDown = 1.2;   // m/s per second: how fast the target may drop
        public const double ComfortSpeedUp = 0.8;    // m/s per second: how fast it may rise
        private DateTime _lastUpdate = DateTime.UtcNow;

        /// <summary>Oldest vision picture we accept: a bit more than two scan intervals.</summary>
        private double MaxVisionAgeMs => Math.Max(150, 2200.0 / Math.Max(1, VisionFps));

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
            // Pressing the throttle in full drive also takes over (you want to go faster / it's holding you back).
            float playerThrottle = InputIncludesSeat ? truck.InThrottle - _last.Throttle : truck.InThrottle;
            if (Mode == DriveMode.Full && playerThrottle > 0.15f) return Reset("You pressed the throttle");

            // Blinker on = you're changing lanes or turning: 2nd|Seat lets go of the wheel (lines
            // crossing under the truck won't make it hand back) and keeps the lane you're in after.
            if (truck.BlinkerLeft || truck.BlinkerRight)
            {
                why.Add("blinker on: you steer");
                if (Mode == DriveMode.LaneAssist)
                {
                    _last = new DriveCommand(0, 0, 0);
                    return new Decision { Command = _last, Why = why };
                }
                double hold = SetSpeed;
                if (truck.SpeedLimit > 0) hold = Math.Min(hold, truck.SpeedLimit);
                if (map?.Readout?.OnRoad == true) hold = Math.Min(hold, map.ComfortSpeed);
                if (double.IsNaN(_smoothTarget)) _smoothTarget = Math.Max(truck.Speed, 0);
                _smoothTarget = hold < _smoothTarget ? Math.Max(hold, _smoothTarget - ComfortSlowDown * dt) : Math.Min(hold, _smoothTarget + ComfortSpeedUp * dt);
                hold = _smoothTarget;
                var (th, br) = _speed.Update(truck.Speed, hold, dt);
                _last = new DriveCommand(0, th, br);
                return new Decision { Command = _last, TargetSpeed = hold, Why = why };
            }

            // 2. Vision has to see the lane.
            if (vision == null) return Reset("Vision isn't running");
            if ((now - vision.CapturedUtc).TotalMilliseconds > MaxVisionAgeMs) return Reset("Vision fell behind");
            if (vision.LanePath == null) return Reset("Vision can't see the lane: " + vision.Status);
            if (vision.Confidence < MinVisionConfidence) return Reset($"Vision isn't sure ({vision.Confidence:P0}): {vision.Status}");

            // A split (exit, lane ending) means picking a lane, and that may mean moving over without
            // checking traffic. Until 2S knows the route and the mirrors, that's the driver's call.
            if (vision.Status != null && vision.Status.StartsWith("Road splits"))
            {
                _splitSinceUtc ??= now;
                if ((now - _splitSinceUtc.Value).TotalSeconds >= 0.4)
                {
                    _splitSinceUtc = null;
                    return Reset("Road splits ahead (exit or lane ending): you take this one");
                }
            }
            else _splitSinceUtc = null;

            // 3. Steering along what vision sees, with the map's lean for curves.
            IReadOnlyList<PathPoint> path = vision.LanePath;
            bool mapKnowsRoad = map?.Readout?.OnRoad == true;
            if (mapKnowsRoad && Math.Abs(map.CurveBias) > 0.01)
            {
                path = Shift(truck, path, map.CurveBias);
                why.Add(map.CurveBias > 0 ? "leaning left for the curve" : "leaning right for the curve");
            }
            _steer.MaxLookahead = Math.Max(_steer.MinLookahead + 1, vision.SeeDistance * 0.9);
            float? steer = _steer.Steer(truck, path);
            if (steer == null) return Reset("Lost the lane ahead");

            var scene = vision.Scene;
            if (scene != null && (DateTime.UtcNow - scene.TakenUtc).TotalSeconds < 2)
            {
                if (scene.ExitSide != null) why.Add($"exit / split {scene.ExitSide}" + (scene.ExitIn is double ex ? $" in {ex:0} m" : ""));
                if (scene.MergeSide != null) why.Add($"merge on the {scene.MergeSide}");
            }

            if (Mode == DriveMode.LaneAssist)
            {
                if (mapKnowsRoad && map.Notes != null) why.AddRange(map.Notes);
                _last = new DriveCommand(steer.Value, 0, 0);
                return new Decision { Command = _last, Why = why };
            }

            // 4. Full drive: speed = the most careful of everything.
            double target = SetSpeed;
            if (truck.SpeedLimit > 0) target = Math.Min(target, truck.SpeedLimit);
            if (mapKnowsRoad)
            {
                if (map.ComfortSpeed < target) { target = map.ComfortSpeed; }
                if (map.Notes != null) why.AddRange(map.Notes);
            }
            // Less sure = slower (down to 70% at the lowest confidence we accept).
            double sure = Math.Clamp((vision.Confidence - MinVisionConfidence) / (1 - MinVisionConfidence), 0, 1);
            if (sure < 0.99)
            {
                target *= 0.7 + 0.3 * sure;
                if (sure < 0.5) why.Add("vision unsure: slower");
            }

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
            // A wobble in vision or a sudden lower number must never mean slamming the brakes:
            // the target speed glides down (and up) at a comfortable rate.
            if (double.IsNaN(_smoothTarget)) _smoothTarget = Math.Max(truck.Speed, 0);
            _smoothTarget = target < _smoothTarget
                ? Math.Max(target, _smoothTarget - ComfortSlowDown * dt)
                : Math.Min(target, _smoothTarget + ComfortSpeedUp * dt);
            target = _smoothTarget;
            var (throttle, brake) = _speed.Update(truck.Speed, target, dt);
            _last = new DriveCommand(steer.Value, throttle, brake);
            return new Decision { Command = _last, TargetSpeed = target, Why = why };
        }

        private Decision Reset(string reason)
        {
            _speed.Reset();
            _last = DriveCommand.Coast;
            _smoothTarget = double.NaN;
            return reason == null ? new Decision() : Decision.HandBack(reason);
        }

        /// <summary>Speed that lets us stop comfortably (~1.5 m/s²) before the light.</summary>
        private static double StopSpeed(TruckState truck, float? distance)
        {
            if (distance is not float d) return truck.Speed - 3;
            return Math.Sqrt(2 * 1.5 * Math.Max(0, d - 5));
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
