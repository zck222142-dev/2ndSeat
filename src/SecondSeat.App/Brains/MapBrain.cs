using System;
using System.Collections.Generic;
using System.Linq;
using HaulCore.Map;
using SecondSeat.Control;
using SecondSeat.Core;

namespace SecondSeat.Brains
{
    /// <summary>
    /// What the map brain expects ahead: the "warns ahead of time" brain. Advice only: vision
    /// drives the lane; the map suggests speed for curves, a lean before big curves, and warns
    /// about junctions. If it doesn't know the road, it simply has no advice.
    /// </summary>
    public sealed class Horizon
    {
        /// <summary>Lane centre ahead of the truck, nearest first.</summary>
        public IReadOnlyList<PathPoint> Path { get; init; }

        /// <summary>Speed that's comfortable for what's coming (curves), m/s, capped by the limit.</summary>
        public double ComfortSpeed { get; init; }

        /// <summary>Short reasons for the window / phone page, e.g. "curve in 300 m".</summary>
        public IReadOnlyList<string> Notes { get; init; }

        /// <summary>True when the map knows this road and has advice.</summary>
        public bool Usable { get; init; }

        /// <summary>Suggested sideways lean in the lane before a big curve, metres, left positive
        /// (towards the outside, because the trailer cuts in). 0 = none.</summary>
        public double CurveBias { get; init; }

        /// <summary>Details for the window: which road and lane, how far off centre, etc.</summary>
        public MapReadout Readout { get; init; }
    }

    public sealed class MapReadout
    {
        public bool OnRoad { get; init; }
        public int Lane { get; init; }            // 1 = lane next to the centre line
        public int LaneCount { get; init; }       // lanes going our way
        public double Offset { get; init; }       // truck vs lane centre, metres, left positive
        public double LaneWidth { get; init; }
        public bool LookFromGame { get; init; }   // false = default lane guess
        public string LookName { get; init; }
        public double PathLength { get; init; }
        public double? JunctionIn { get; init; }  // metres to a junction we can't drive through
        public int JunctionsCrossed { get; init; }
    }

    public interface IMapBrain
    {
        Horizon Look(TruckState truck);
    }

    /// <summary>
    /// Lane-level map from the player's own game files (HaulCore's RoadNet).
    ///  1. Find the road and lane the truck is in, from its position and heading.
    ///  2. Walk ahead along that lane, road to road, straight through simple junctions.
    ///  3. Work out a comfortable speed for the curves ahead.
    /// Thread use: Load/Look from the drive loop, Nearby from the window; the network and
    /// index never change after loading, so reading them from two threads is fine.
    /// </summary>
    public sealed class MapBrain : IMapBrain
    {
        public const double LookAhead = 400;          // metres of path to build
        public const double LateralAccel = 1.6;       // m/s² that feels fine in a truck
        public const double ComfortDecel = 1.0;       // m/s² to slow for a curve
        public const double MaxLean = 0.3;            // metres towards the outside of big curves
        public const double MinComfortSpeed = 11;     // m/s (~25 mph): the slowest the map's curve advice goes
        public const double RoadMatch = 12;           // metres: how far from a road's lanes still counts as "on it"
        private const double CellSize = 100;

        private RoadNet _net;
        private Dictionary<ulong, int> _roadIndex;
        private Dictionary<(int, int), List<(int Road, int Seg)>> _grid;
        private Dictionary<ulong, List<ulong>> _prefabNodes;

        /// <summary>When true (driving), stick to the lane we're in instead of re-picking.</summary>
        public volatile bool LockLane;

        public bool Loaded => _net != null;
        public string Game => _net?.Game;
        public string BuildNotes => _net?.BuildNotes;
        public int RoadCount => _net?.Roads.Count ?? 0;

        private int _lockedLane = -1;
        private int _lastRoad = -1;

        // ------------------------------------------------------------------ loading

        /// <summary>Loads the road network built for this game. Slow: call off the window's thread.</summary>
        public bool Load(string game)
        {
            var net = RoadNet.Load(RoadNet.FileFor(game));
            if (net == null || net.Roads.Count == 0) { Unload(); return false; }

            var roadIndex = new Dictionary<ulong, int>(net.Roads.Count);
            var grid = new Dictionary<(int, int), List<(int, int)>>();
            for (int r = 0; r < net.Roads.Count; r++)
            {
                roadIndex[net.Roads[r].Uid] = r;
                var p = net.Roads[r].Points;
                for (int s = 0; s + 3 < p.Length; s += 2)
                {
                    int x0 = Cell(Math.Min(p[s], p[s + 2])), x1 = Cell(Math.Max(p[s], p[s + 2]));
                    int z0 = Cell(Math.Min(p[s + 1], p[s + 3])), z1 = Cell(Math.Max(p[s + 1], p[s + 3]));
                    for (int cx = x0; cx <= x1; cx++)
                        for (int cz = z0; cz <= z1; cz++)
                        {
                            if (!grid.TryGetValue((cx, cz), out var list)) grid[(cx, cz)] = list = new List<(int, int)>();
                            list.Add((r, s / 2));
                        }
                }
            }

            var prefabNodes = new Dictionary<ulong, List<ulong>>();
            foreach (var n in net.Nodes.Values)
            {
                if (net.Prefabs.Contains(n.Forward)) AddTo(prefabNodes, n.Forward, n.Uid);
                if (net.Prefabs.Contains(n.Backward)) AddTo(prefabNodes, n.Backward, n.Uid);
            }

            _roadIndex = roadIndex; _grid = grid; _prefabNodes = prefabNodes;
            _net = net;   // last: Look() only runs once everything is ready
            return true;
        }

        public void Unload() { _net = null; }

        private static int Cell(double v) => (int)Math.Floor(v / CellSize);

        private static void AddTo(Dictionary<ulong, List<ulong>> d, ulong k, ulong v)
        {
            if (!d.TryGetValue(k, out var l)) d[k] = l = new List<ulong>(4);
            if (!l.Contains(v)) l.Add(v);
        }

        // ------------------------------------------------------------------ the horizon

        public Horizon Look(TruckState truck)
        {
            var net = _net;
            if (net == null)
                return NotUsable("Map not built (optional: gives curve and junction hints)", truck, null);
            if (net.Game != truck.Game)
                return NotUsable("Map is for the other game", truck, null);

            if (!LockLane) _lockedLane = -1;
            var fix = Locate(net, truck);
            if (fix == null)
                return NotUsable("No map hints for this road", truck, new MapReadout { OnRoad = false });
            if (LockLane && _lockedLane < 0) _lockedLane = fix.Lane;
            _lastRoad = fix.RoadIdx;

            var walk = WalkAhead(net, fix, truck);
            var (comfort, curveNote, lean) = ComfortSpeed(walk.Points, truck);
            if (truck.SpeedLimit > 0) comfort = Math.Min(comfort, truck.SpeedLimit);

            var readout = new MapReadout
            {
                OnRoad = true, Lane = fix.Lane + 1, LaneCount = fix.LaneCount, Offset = fix.Offset,
                LaneWidth = fix.Look.LaneWidth, LookFromGame = fix.Look.FromGameFiles, LookName = fix.Look.Name,
                PathLength = walk.Length, JunctionIn = walk.JunctionIn, JunctionsCrossed = walk.JunctionsCrossed,
            };

            var notes = new List<string>();
            if (curveNote != null) notes.Add(curveNote);
            if (walk.JunctionsCrossed > 0) notes.Add("through a junction ahead (map guess)");

            // Junction coming up: a heads-up only. Vision decides whether it can still see the lane.
            if (walk.JunctionIn is double j && j < Math.Max(150, Math.Abs(truck.Speed) * 8))
                notes.Add($"junction in {j:0} m");

            return new Horizon { Path = walk.Points, ComfortSpeed = comfort, Notes = notes, Usable = true, Readout = readout, CurveBias = lean };
        }

        private static Horizon NotUsable(string why, TruckState truck, MapReadout readout) => new Horizon
        {
            Path = null, ComfortSpeed = truck.SpeedLimit, Notes = new[] { why }, Usable = false, Readout = readout,
        };

        // ------------------------------------------------------------------ 1. where are we

        private sealed class Fix
        {
            public int RoadIdx;
            public int Seg;            // segment index within the road's points
            public double T;           // 0..1 along that segment
            public int Dir;            // +1 = start -> end, -1 = end -> start
            public int Lane;           // 0 = next to the centre line
            public int LaneCount;
            public RoadLook Look;
            public double Offset;      // truck vs lane centre, left positive (travel frame)
            public double TravelOffset;// lane centre vs road centre line, left positive (travel frame)
        }

        /// <summary>Lane centre's sideways distance from the road's centre line, in the travel
        /// direction's frame (left positive). Our lanes are always on the right: negative.</summary>
        public static double LaneOffset(RoadLook look, int lane) =>
            -(look.CenterGap / 2 + (lane + 0.5) * look.LaneWidth);

        private Fix Locate(RoadNet net, TruckState t)
        {
            var (fx, fz) = t.Forward;
            int cx = Cell(t.X), cz = Cell(t.Z);
            Fix best = null;
            double bestScore = double.MaxValue;
            var seen = new HashSet<(int, int)>();

            for (int gx = cx - 1; gx <= cx + 1; gx++)
                for (int gz = cz - 1; gz <= cz + 1; gz++)
                {
                    if (!_grid.TryGetValue((gx, gz), out var segs)) continue;
                    foreach (var (r, s) in segs)
                    {
                        if (!seen.Add((r, s))) continue;
                        var road = net.Roads[r];
                        var p = road.Points;
                        double ax = p[s * 2], az = p[s * 2 + 1], bx = p[s * 2 + 2], bz = p[s * 2 + 3];
                        double dx = bx - ax, dz = bz - az, len2 = dx * dx + dz * dz;
                        if (len2 < 1e-6) continue;
                        double tt = Math.Clamp(((t.X - ax) * dx + (t.Z - az) * dz) / len2, 0, 1);
                        double px = ax + dx * tt, pz = az + dz * tt;
                        double ex = t.X - px, ez = t.Z - pz;
                        if (ex * ex + ez * ez > 20 * 20) continue;

                        double len = Math.Sqrt(len2), ux = dx / len, uz = dz / len;
                        double align = ux * fx + uz * fz;
                        int dir = align > 0.6 ? 1 : align < -0.6 ? -1 : 0;
                        if (dir == 0) continue;

                        // Sideways position in the travel frame (left positive).
                        double tdx = ux * dir, tdz = uz * dir;
                        double lateral = ex * tdz - ez * tdx;

                        var look = net.Looks[road.Look];
                        int lanes = dir > 0 ? look.LanesRight : look.LanesLeft;
                        if (lanes <= 0) continue;

                        for (int lane = 0; lane < lanes; lane++)
                        {
                            double laneOff = LaneOffset(look, lane);
                            double err = Math.Abs(lateral - laneOff);
                            double score = err;
                            // Stickiness: prefer the lane / road we were on.
                            if (_lockedLane >= 0) score += lane == Math.Min(_lockedLane, lanes - 1) ? 0 : 1.5;
                            if (r == _lastRoad) score -= 0.2;
                            score += (1 - Math.Abs(align)) * 4;   // prefer roads pointing our way
                            if (score < bestScore)
                            {
                                bestScore = score;
                                best = new Fix
                                {
                                    RoadIdx = r, Seg = s, T = tt, Dir = dir, Lane = lane, LaneCount = lanes, Look = look,
                                    Offset = lateral - laneOff, TravelOffset = laneOff,
                                };
                            }
                        }
                    }
                }

            // Road-level match is enough: lanes in the map are only a guide.
            if (best == null || Math.Abs(best.Offset) > RoadMatch) return null;
            return best;
        }

        // ------------------------------------------------------------------ 2. walk ahead

        private sealed class Walk
        {
            public List<PathPoint> Points = new List<PathPoint>();
            public double Length;
            public double? JunctionIn;
            public int JunctionsCrossed;
        }

        private Walk WalkAhead(RoadNet net, Fix fix, TruckState truck)
        {
            var w = new Walk();
            int lane = fix.Lane;
            int roadIdx = fix.RoadIdx, dir = fix.Dir;
            double lastX = truck.X, lastZ = truck.Z;
            bool first = true;

            void Add(double x, double z)
            {
                double d = Math.Sqrt((x - lastX) * (x - lastX) + (z - lastZ) * (z - lastZ));
                if (d < 0.5 && w.Points.Count > 0) return;
                w.Length += d;
                w.Points.Add(new PathPoint(x, z));
                lastX = x; lastZ = z;
            }

            for (int hop = 0; hop < 40 && w.Length < LookAhead; hop++)
            {
                var road = net.Roads[roadIdx];
                var look = net.Looks[road.Look];
                int lanes = dir > 0 ? look.LanesRight : look.LanesLeft;
                if (lanes <= 0) { w.JunctionIn = w.Length; break; }   // one-way the other way: stop
                double off = LaneOffset(look, Math.Min(lane, lanes - 1));
                var pts = OffsetLine(road.Points, dir, off);   // in travel order, lane centre

                int n = pts.Count;
                int startIdx = 0;
                if (first)
                {
                    // Our segment in travel order: forward segment s -> travel index s (dir+) or (segCount-1-s) (dir-).
                    int segCount = n - 1;
                    int travelSeg = dir > 0 ? fix.Seg : segCount - 1 - fix.Seg;
                    startIdx = travelSeg + 1;
                    first = false;
                }
                for (int i = startIdx; i < n && w.Length < LookAhead; i++) Add(pts[i].X, pts[i].Z);
                if (w.Length >= LookAhead) break;

                // What's after this road?
                ulong endUid = dir > 0 ? road.EndNode : road.StartNode;
                if (!net.Nodes.TryGetValue(endUid, out var endNode)) { w.JunctionIn = w.Length; break; }
                // Travel direction at the end node, and the item in front of us there.
                double hx = dir > 0 ? endNode.DirX : -endNode.DirX, hz = dir > 0 ? endNode.DirZ : -endNode.DirZ;
                ulong next = dir > 0 ? endNode.Forward : endNode.Backward;

                if (next != 0 && net.Prefabs.Contains(next))
                {
                    // Junction: drive straight through only if there's a clear exit straight ahead.
                    var exit = StraightExit(net, next, endNode, hx, hz);
                    if (exit == null) { w.JunctionIn = w.Length; break; }
                    var ex = exit.Value;
                    bool exitForward = ex.DirX * hx + ex.DirZ * hz > 0;
                    double exhx = exitForward ? ex.DirX : -ex.DirX, exhz = exitForward ? ex.DirZ : -ex.DirZ;

                    // Curve from entry to exit at the same sideways offset (Hermite, like the roads).
                    double entryOff = off;   // keep the lane we're in
                    // left of heading (hx,hz) is (hz,-hx); lane offset is left-positive.
                    double sx = endNode.X + hz * entryOff, sz = endNode.Z - hx * entryOff;
                    double tx = ex.X + exhz * entryOff, tz = ex.Z - exhx * entryOff;
                    double dist = Math.Sqrt((tx - sx) * (tx - sx) + (tz - sz) * (tz - sz));
                    int steps = Math.Clamp((int)(dist / 10), 2, 30);
                    for (int i = 1; i <= steps; i++)
                    {
                        double t = (double)i / steps, t2 = t * t, t3 = t2 * t;
                        double h00 = 2 * t3 - 3 * t2 + 1, h10 = t3 - 2 * t2 + t, h01 = -2 * t3 + 3 * t2, h11 = t3 - t2;
                        Add(h00 * sx + h10 * hx * dist + h01 * tx + h11 * exhx * dist,
                            h00 * sz + h10 * hz * dist + h01 * tz + h11 * exhz * dist);
                    }
                    w.JunctionsCrossed++;
                    endNode = ex;
                    hx = exhx; hz = exhz;
                    next = exitForward ? ex.Forward : ex.Backward;
                    endUid = ex.Uid;
                }

                if (next == 0 || !_roadIndex.TryGetValue(next, out var nextIdx)) { w.JunctionIn = w.Length; break; }
                var nr = net.Roads[nextIdx];
                if (nr.StartNode == endUid) dir = 1;
                else if (nr.EndNode == endUid) dir = -1;
                else { w.JunctionIn = w.Length; break; }
                roadIdx = nextIdx;
            }
            return w;
        }

        /// <summary>The prefab's other node that lies straight ahead and points the same way.</summary>
        private NetNode? StraightExit(RoadNet net, ulong prefab, NetNode entry, double hx, double hz)
        {
            if (!_prefabNodes.TryGetValue(prefab, out var uids)) return null;
            NetNode? best = null;
            double bestDist = double.MaxValue;
            foreach (var uid in uids)
            {
                if (uid == entry.Uid || !net.Nodes.TryGetValue(uid, out var n)) continue;
                double vx = n.X - entry.X, vz = n.Z - entry.Z;
                double ahead = vx * hx + vz * hz;
                if (ahead < 5 || ahead > 500) continue;
                double side = Math.Abs(vx * hz - vz * hx);
                if (side > Math.Max(8, ahead * 0.08)) continue;              // roughly straight on
                if (Math.Abs(n.DirX * hx + n.DirZ * hz) < 0.97) continue;    // within ~14° of our heading
                if (ahead < bestDist) { bestDist = ahead; best = n; }
            }
            return best;
        }

        /// <summary>The road's centre line shifted sideways by <paramref name="travelOffset"/>
        /// (left positive in the travel direction), returned in travel order.</summary>
        private static List<PathPoint> OffsetLine(float[] p, int dir, double travelOffset)
        {
            int n = p.Length / 2;
            var list = new List<PathPoint>(n);
            for (int k = 0; k < n; k++)
            {
                int i = dir > 0 ? k : n - 1 - k;
                int iPrev = dir > 0 ? Math.Max(i - 1, 0) : Math.Min(i + 1, n - 1);
                int iNext = dir > 0 ? Math.Min(i + 1, n - 1) : Math.Max(i - 1, 0);
                double dx = p[iNext * 2] - p[iPrev * 2], dz = p[iNext * 2 + 1] - p[iPrev * 2 + 1];
                double len = Math.Sqrt(dx * dx + dz * dz);
                if (len < 1e-6) { list.Add(new PathPoint(p[i * 2], p[i * 2 + 1])); continue; }
                dx /= len; dz /= len;
                // left of (dx, dz) is (dz, -dx)
                list.Add(new PathPoint(p[i * 2] + dz * travelOffset, p[i * 2 + 1] - dx * travelOffset));
            }
            return list;
        }

        // ------------------------------------------------------------------ 3. comfortable speed

        private static (double Speed, string Note, double Lean) ComfortSpeed(List<PathPoint> pts, TruckState truck)
        {
            double lean = 0;
            const double MaxSpeed = 40;
            double allowed = MaxSpeed, dist = 0;
            string note = null;
            double tightest = 0, tightestAt = 0;

            // Points about 10 m apart; curvature from points 20 m either side.
            var even = Resample(pts, 10);
            for (int i = 0; i < even.Count; i++)
            {
                if (i > 0) dist += 10;
                if (i < 2 || i + 2 >= even.Count) continue;
                double k = Curvature(even[i - 2], even[i], even[i + 2]);
                if (k < 1e-4) continue;
                double vCurve = Math.Min(MaxSpeed, Math.Sqrt(LateralAccel / k));
                double vHere = Math.Sqrt(vCurve * vCurve + 2 * ComfortDecel * dist);
                if (vHere < allowed) allowed = vHere;
                if (k > tightest) { tightest = k; tightestAt = dist; }

                // Lean to the outside when a big curve is close (within ~6 s) and tight (radius < 500 m).
                if (lean == 0 && k > 1 / 500.0 && dist < Math.Max(60, Math.Abs(truck.Speed) * 6))
                {
                    var a = even[i - 2]; var b = even[i]; var c = even[i + 2];
                    double dx = b.X - a.X, dz = b.Z - a.Z;
                    bool turnsLeft = (c.X - b.X) * dz - (c.Z - b.Z) * dx > 0;   // (c-b) · left(b-a), left of (dx,dz) = (dz,-dx)
                    lean = turnsLeft ? -MaxLean : MaxLean;                        // outside of a left curve is right
                }
            }
            if (tightest > 1 / 600.0)
            {
                double vCurve = Math.Sqrt(LateralAccel / tightest);
                if (vCurve < Math.Abs(truck.Speed) + 3)
                    note = $"curve in {tightestAt:0} m";
            }
            // A kink in the map's path (junction guesses, odd road pieces) can look like a hairpin.
            // The map only advises: never ask for less than a slow, safe crawl from curves alone.
            return (Math.Max(allowed, MinComfortSpeed), note, lean);
        }

        private static List<PathPoint> Resample(List<PathPoint> pts, double step)
        {
            var outPts = new List<PathPoint>();
            if (pts.Count == 0) return outPts;
            outPts.Add(pts[0]);
            double carry = 0;
            for (int i = 1; i < pts.Count; i++)
            {
                double ax = pts[i - 1].X, az = pts[i - 1].Z, bx = pts[i].X, bz = pts[i].Z;
                double seg = Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
                double pos = step - carry;
                while (pos <= seg)
                {
                    double t = pos / seg;
                    outPts.Add(new PathPoint(ax + (bx - ax) * t, az + (bz - az) * t));
                    pos += step;
                }
                carry = seg - (pos - step);
            }
            return outPts;
        }

        /// <summary>1 / radius of the circle through three points.</summary>
        private static double Curvature(PathPoint a, PathPoint b, PathPoint c)
        {
            double ab = Dist(a, b), bc = Dist(b, c), ca = Dist(c, a);
            double area2 = Math.Abs((b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X));
            double denom = ab * bc * ca;
            return denom < 1e-9 ? 0 : 2 * area2 / denom;
        }

        private static double Dist(PathPoint a, PathPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        // ------------------------------------------------------------------ for the window's mini map

        /// <summary>Road centre lines near a point (for drawing).</summary>
        public List<float[]> Nearby(double x, double z, double radius)
        {
            var net = _net;
            var result = new List<float[]>();
            if (net == null) return result;
            int r = (int)Math.Ceiling(radius / CellSize);
            var roads = new HashSet<int>();
            for (int gx = Cell(x) - r; gx <= Cell(x) + r; gx++)
                for (int gz = Cell(z) - r; gz <= Cell(z) + r; gz++)
                    if (_grid.TryGetValue((gx, gz), out var segs))
                        foreach (var (road, _) in segs) roads.Add(road);
            foreach (var i in roads) result.Add(net.Roads[i].Points);
            return result;
        }
    }
}
