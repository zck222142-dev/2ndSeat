using System;
using SecondSeat.Vision;
using System.Linq;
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

        private readonly LaneKeeper _keeper = new LaneKeeper();
        public LaneKeeper Keeper => _keeper;
        private DateTime? _splitSinceUtc;

        // ---- Lane changes and exits, driven by the blinker ----
        public double LaneWidth = 3.7;                 // metres, from settings
        /// <summary>For vision: +1/-1 = take that branch at a split (signalled exit), 0 = run straight.</summary>
        public int PreferSplitSide { get; private set; }
        /// <summary>For vision: a lane change is under way.</summary>
        public bool LaneChanging => _lcDir != 0;
        private bool _prevBlinkL, _prevBlinkR;
        private int _lcDir;                 // +1 = moving to the lane on the left, -1 = right, 0 = none
        private DateTime _lcStart;
        private double _lcDuration;
        private int _lcJumpsAtStart;
        private bool _lcSwitched;
        private bool _lcAborting;
        private double _lcAbortFrom;
        private DateTime _lcAbortStart;
        private int _exitDir;               // exit we're taking: +1 left, -1 right, 0 none
        private RoadMemory.Exit _exitTarget;
        private DateTime _exitSince;
        /// <summary>Exits remembered between drives (shared with the engine so it can save on exit).</summary>
        public RoadMemory Memory = new RoadMemory();
        /// <summary>Training: work out what 2S would do while you drive, without touching the controls.</summary>
        public bool Shadow;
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
            bool leftOn = truck?.BlinkerLeft == true, rightOn = truck?.BlinkerRight == true;
            bool leftPressed = leftOn && !_prevBlinkL, rightPressed = rightOn && !_prevBlinkR;
            _prevBlinkL = leftOn; _prevBlinkR = rightOn;
            bool active = Mode != DriveMode.Off || Shadow;
            if (!active) { leftPressed = rightPressed = false; }

            if (Mode == DriveMode.Off && !Shadow) return Reset(null);
            if (truck == null || (now - truck.ReceivedUtc).TotalMilliseconds > MaxStateAgeMs)
                return Reset("No fresh data from the game");
            if (truck.Paused) return Reset("Game paused");

            // 1. Player takeover.
            float playerBrake = InputIncludesSeat ? truck.InBrake - _last.Brake : truck.InBrake;
            if (Mode != DriveMode.Off && playerBrake > 0.1f) return Reset("You pressed the brake");
            // Pressing the throttle in full drive also takes over (you want to go faster / it's holding you back).
            float playerThrottle = InputIncludesSeat ? truck.InThrottle - _last.Throttle : truck.InThrottle;
            if (Mode == DriveMode.Full && playerThrottle > 0.15f) return Reset("You pressed the throttle");

            // Blinker: 2nd|Seat keeps holding your lane. To change lanes, steer: any stick or
            // wheel input takes over. (It used to let go of the wheel silently with the blinker on,
            // and a blinker left on meant nobody was steering.)

            // 2. Vision has to see the lane.
            if (vision == null) return Reset("Vision isn't running");
            if ((now - vision.CapturedUtc).TotalMilliseconds > MaxVisionAgeMs) return Reset("Vision fell behind");
            if (vision.LanePath == null) return Reset("Vision can't see the lane: " + vision.Status);
            // Lane changes and exits: started by the blinker.
            TrackExits(truck, vision.Scene, now);
            string lcProblem = UpdateSignals(truck, vision, now, leftOn, rightOn, leftPressed, rightPressed, why);
            if (lcProblem != null) return Reset(lcProblem);

            float minConf = LaneChanging ? 0.35f : MinVisionConfidence;   // crossing a line makes vision less sure, as expected
            if (vision.Confidence < minConf) return Reset($"Vision isn't sure ({vision.Confidence:P0}): {vision.Status}");

            // A split (exit, lane ending) means picking a lane, and that may mean moving over without
            // checking traffic. Until 2S knows the route and the mirrors, that's the driver's call.
            if (!LaneChanging && PreferSplitSide == 0 && vision.Status != null && vision.Status.StartsWith("Road splits"))
            {
                _splitSinceUtc ??= now;
                if ((now - _splitSinceUtc.Value).TotalSeconds >= 0.4)
                {
                    _splitSinceUtc = null;
                    return Reset("Road splits ahead (exit or lane ending): you take this one");
                }
            }
            else _splitSinceUtc = null;

            // 3. Steering: the lane keeper holds the wanted spot in the lane (centre, a lane over
            // during a lane change, a little to the outside on big map curves).
            bool mapKnowsRoad = map?.Readout?.OnRoad == true;
            double wanted = 0;
            if (mapKnowsRoad && Math.Abs(map.CurveBias) > 0.01)
            {
                wanted += map.CurveBias;
                why.Add(map.CurveBias > 0 ? "leaning left for the curve" : "leaning right for the curve");
            }
            // Lane change plan, read where it will be once the wheel has caught up (~0.35 s), with
            // its sideways speed and acceleration so the keeper steers into it and eases off.
            const double lcLead = 0.35, hStep = 0.05;
            var at = now.AddSeconds(lcLead);
            double w0 = LaneChangeOffset(at), wp = LaneChangeOffset(at.AddSeconds(hStep)), wm = LaneChangeOffset(at.AddSeconds(-hStep));
            double wRate = 0, wAcc = 0;
            if (Math.Abs(wp - wm) < 2) { wRate = (wp - wm) / (2 * hStep); wAcc = (wp - 2 * w0 + wm) / (hStep * hStep); }   // skip the moment the lane flips
            wanted += w0;
            float? steer = _keeper.Steer(truck, vision.LanePath, vision.CapturedUtc, vision.LaneJumps, wanted, now, wRate, wAcc);
            if (steer == null) return Reset("Lost the lane ahead");

            var scene = vision.Scene;
            if (scene != null && (DateTime.UtcNow - scene.TakenUtc).TotalSeconds < 2)
            {
                if (scene.ExitSide != null) why.Add($"exit / split {scene.ExitSide}" + (scene.ExitIn is double ex ? $" in {ex:0} m" : ""));
                if (scene.MergeSide != null) why.Add($"merge on the {scene.MergeSide}");
            }

            if (Mode == DriveMode.LaneAssist || Mode == DriveMode.Off)   // Off here = training shadow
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
            _lcDir = 0; _lcAborting = false; _exitDir = 0; _exitTarget = null; PreferSplitSide = 0;
            _keeper.Reset();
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
        // ------------------------------------------------------------------ lane changes & exits

        /// <summary>
        /// Blinker = what you want 2nd|Seat to do next:
        ///  - left / right: move one lane over, if there is a lane there behind a dashed line
        ///    (you check the mirrors: signalling is you saying it's clear)
        ///  - right (or left) with an exit coming up on that side and no lane to move into:
        ///    take the exit at the split
        /// Exits without a signal are never taken. Returns a reason to hand back, or null.
        /// </summary>
        private string UpdateSignals(TruckState truck, VisionReport vision, DateTime now,
                                     bool leftOn, bool rightOn, bool leftPressed, bool rightPressed, List<string> why)
        {
            var scene = vision.Scene != null && (now - vision.Scene.TakenUtc).TotalSeconds < 2.5 ? vision.Scene : null;

            // A lane change under way.
            if (_lcDir != 0)
            {
                if (!_lcSwitched && vision.LaneJumps > _lcJumpsAtStart && vision.LastJumpDir == _lcDir) _lcSwitched = true;
                bool stillSignalling = _lcDir > 0 ? leftOn : rightOn;
                double t = (now - _lcStart).TotalSeconds;
                if (_lcAborting)
                {
                    if ((now - _lcAbortStart).TotalSeconds >= 1.5) { _lcDir = 0; _lcAborting = false; why.Add("lane change cancelled"); }
                    else why.Add("cancelling the lane change");
                }
                else if (!stillSignalling && !_lcSwitched)
                {
                    _lcAborting = true; _lcAbortStart = now; _lcAbortFrom = LaneChangeOffsetRaw(now);
                    why.Add("blinker off: back to your lane");
                }
                else if (_lcSwitched && t >= _lcDuration)
                {
                    int dir = _lcDir;
                    _lcDir = 0;
                    why.Add("lane change done");
                    // Still signalling and an exit on that side with no further lane: take it.
                    if (stillSignalling) TryStartExit(truck, scene, dir, why);
                }
                else if (t >= _lcDuration + 2.5)
                    return "Lane change didn't finish (vision never saw the new lane): you take it";
                else why.Add(_lcDir > 0 ? "changing to the left lane" : "changing to the right lane");
            }
            else if (leftPressed || rightPressed)
            {
                int dir = leftPressed ? +1 : -1;
                string side = dir > 0 ? "left" : "right";
                var exit = NextExit(truck, dir, 400);
                string laneProblem = LaneOpen(scene, dir);
                if (exit != null && laneProblem != null) TryStartExit(truck, scene, dir, why);
                else if (laneProblem == null)
                {
                    if (Math.Abs(truck.Speed) < 8) why.Add("too slow for 2nd|Seat to change lanes: you steer");
                    else
                    {
                        _lcDir = dir; _lcStart = now; _lcSwitched = false; _lcAborting = false;
                        _lcJumpsAtStart = vision.LaneJumps;
                        _lcDuration = Math.Clamp(2.5 + Math.Abs(truck.Speed) * 0.07, 3.0, 5.0);
                        why.Add($"changing to the {side} lane");
                    }
                }
                else why.Add($"no lane change: {laneProblem}");
            }

            // Taking an exit.
            if (_exitDir != 0)
            {
                bool signalling = _exitDir > 0 ? leftOn : rightOn;
                bool passed = _exitTarget != null && AheadOf(truck, _exitTarget) < -120;
                if (passed) Memory.MarkTaken(_exitTarget, now);
                if (passed || (now - _exitSince).TotalSeconds > 60) { _exitDir = 0; _exitTarget = null; }
                else if (!signalling && (_exitTarget == null || AheadOf(truck, _exitTarget) > 15)) { _exitDir = 0; _exitTarget = null; why.Add("blinker off: not taking the exit"); }
                else why.Add($"taking exit #{_exitTarget?.Id} on the {(_exitDir > 0 ? "left" : "right")}");
            }
            PreferSplitSide = _exitDir;
            // Signalling (and not mid lane change): at a split, take that side. Never quit on a
            // split you've signalled for.
            int blinkSide = leftOn ? +1 : rightOn ? -1 : 0;
            if (PreferSplitSide == 0 && _lcDir == 0 && blinkSide != 0) PreferSplitSide = blinkSide;
            // A remembered exit coming up that you're not signalling for: keep to the through lane,
            // as long as there's a lane beyond ours on that side (so ours isn't the one turning off).
            if (PreferSplitSide == 0 && _lcDir == 0)
                foreach (int d in new[] { -1, +1 })
                    if (NextExit(truck, d, 120) is RoadMemory.Exit ex && blinkSide != d && LaneOpen(scene, d) == null)
                    {
                        PreferSplitSide = -d;
                        why.Add($"staying on the main road past exit #{ex.Id}");
                        break;
                    }

            // Exits coming up (never taken without a signal).
            if (_exitDir == 0)
                foreach (int d in new[] { -1, +1 })
                    if (NextExit(truck, d, 400) is RoadMemory.Exit e)
                        why.Add($"exit #{e.Id} on the {(d > 0 ? "left" : "right")} in {AheadOf(truck, e):0} m: signal {(d > 0 ? "left" : "right")} to take it");
            return null;
        }

        private void TryStartExit(TruckState truck, SceneLayout scene, int dir, List<string> why)
        {
            var exit = NextExit(truck, dir, 400);
            if (exit == null) return;
            if (LaneOpen(scene, dir) == null) return;   // a lane to move into first: that's a lane change
            _exitDir = dir; _exitTarget = exit; _exitSince = DateTime.UtcNow;
            why.Add($"taking exit #{exit.Id} on the {(dir > 0 ? "left" : "right")}");
        }

        /// <summary>Null if there's a lane on that side behind a dashed line, else why not.</summary>
        private static string LaneOpen(SceneLayout scene, int dir)
        {
            if (scene == null || scene.Lanes.Count == 0) return "can't see the lanes beside you yet";
            var lanes = scene.Lanes.OrderBy(l => l.Left.X0).ToList();
            int i = lanes.FindIndex(l => l.Ours);
            if (i < 0) return "not sure which lane you're in";
            int j = i - dir;   // left (+1) = the lane before ours in left-to-right order
            if (j < 0 || j >= lanes.Count) return $"no lane on the {(dir > 0 ? "left" : "right")}";
            var line = dir > 0 ? lanes[i].Left : lanes[i].Right;
            if (line.Yellow) return "that's the edge of the road";
            if (line.Double) return "double line";
            if (!line.Dashed && !line.Guessed) return "solid line";
            return null;
        }

        private void TrackExits(TruckState truck, SceneLayout scene, DateTime now)
        {
            Memory.EnsureGame(truck.Game);
            if (scene == null || (now - scene.TakenUtc).TotalSeconds > 1 || scene.ExitSide == null || scene.ExitIn is not double dist) return;
            int side = scene.ExitSide == "left" ? +1 : -1;
            var (fx, fz) = truck.Forward;
            Memory.Note(side, truck.X + fx * dist, truck.Z + fz * dist, fx, fz, now);
        }

        private RoadMemory.Exit NextExit(TruckState truck, int side, double within) => Memory.Next(truck, side, within);

        private static double AheadOf(TruckState truck, RoadMemory.Exit e) => RoadMemory.Ahead(truck, e);

        /// <summary>Sideways shift of the path for the lane change (metres, left positive).</summary>
        private double LaneChangeOffset(DateTime now)
        {
            if (_lcDir == 0) return 0;
            if (_lcAborting)
            {
                double k = Math.Clamp((now - _lcAbortStart).TotalSeconds / 1.5, 0, 1);
                return _lcAbortFrom * (1 - Smooth(k));
            }
            return LaneChangeOffsetRaw(now);
        }

        private double LaneChangeOffsetRaw(DateTime now)
        {
            double k = Math.Clamp((now - _lcStart).TotalSeconds / _lcDuration, 0, 1);
            double d = _lcDir * LaneWidth * Smooth(k);
            return _lcSwitched ? d - _lcDir * LaneWidth : d;   // after the jump vision's lane IS the new lane
        }

        private static double Smooth(double k) => k * k * (3 - 2 * k);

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
