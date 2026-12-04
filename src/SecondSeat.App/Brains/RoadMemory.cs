using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SecondSeat.Core;

namespace SecondSeat.Brains
{
    /// <summary>
    /// Exits and splits 2nd|Seat has seen, pinned to their spot in the world and kept between
    /// drives (per game). Each one keeps its number, so "exit #12" is the same exit next time.
    /// Vision only sees ~40 m ahead; once an exit is remembered, 2S knows about it hundreds of
    /// metres early: it keeps to the through lane if you don't signal, and takes it if you do.
    /// </summary>
    public sealed class RoadMemory
    {
        public sealed class Exit
        {
            public int Id { get; set; }
            public int Side { get; set; }              // +1 left, -1 right
            public double X { get; set; }              // world metres where it splits off
            public double Z { get; set; }
            public double DirX { get; set; }           // travel direction when seen
            public double DirZ { get; set; }
            public int Seen { get; set; }              // passes where vision saw it
            public int Taken { get; set; }             // times you took it
            public DateTime LastSeenUtc { get; set; }
        }

        private sealed class FileData
        {
            public int NextId { get; set; } = 1;
            public List<Exit> Exits { get; set; } = new List<Exit>();
        }

        private FileData _data = new FileData();
        private string _game;
        private DateTime _lastSave = DateTime.MinValue;
        private bool _dirty;

        public int Count => _data.Exits.Count;

        private static string PathFor(string game) => System.IO.Path.Combine(AppInfo.DataDir, $"road-memory-{game}.json");

        public void EnsureGame(string game)
        {
            game = string.IsNullOrEmpty(game) ? "ats" : game;
            if (game == _game) return;
            SaveNow();
            _game = game;
            _data = new FileData();
            try
            {
                var p = PathFor(game);
                if (File.Exists(p)) _data = JsonSerializer.Deserialize<FileData>(File.ReadAllText(p)) ?? new FileData();
            }
            catch (Exception ex) { Log.Write("Road memory: couldn't read: " + ex.Message); }
        }

        /// <summary>Vision saw an exit / split here. Returns the remembered exit (new or matched).</summary>
        public Exit Note(int side, double x, double z, double dirX, double dirZ, DateTime now)
        {
            var e = _data.Exits.FirstOrDefault(q => q.Side == side && (q.X - x) * (q.X - x) + (q.Z - z) * (q.Z - z) < 70 * 70
                                                    && q.DirX * dirX + q.DirZ * dirZ > 0.7);
            if (e == null)
            {
                e = new Exit { Id = _data.NextId++, Side = side, X = x, Z = z, DirX = dirX, DirZ = dirZ, Seen = 1, LastSeenUtc = now };
                _data.Exits.Add(e);
            }
            else
            {
                if ((now - e.LastSeenUtc).TotalSeconds > 30) e.Seen++;   // a new pass
                double k = Math.Max(0.1, 1.0 / Math.Min(20, e.Seen + 1));
                e.X += (x - e.X) * k; e.Z += (z - e.Z) * k;
                e.LastSeenUtc = now;
            }
            _dirty = true;
            MaybeSave(now);
            return e;
        }

        public void MarkTaken(Exit e, DateTime now)
        {
            if (e == null) return;
            e.Taken++; _dirty = true; MaybeSave(now);
        }

        /// <summary>Nearest remembered exit on that side ahead of the truck (same travel direction), within the distance.</summary>
        public Exit Next(TruckState truck, int side, double within)
        {
            var (fx, fz) = truck.Forward;
            Exit best = null; double bestD = double.MaxValue;
            foreach (var e in _data.Exits)
            {
                if (e.Side != side || e.DirX * fx + e.DirZ * fz < 0.7) continue;
                double ahead = Ahead(truck, e);
                double sideways = Math.Abs((e.X - truck.X) * fz - (e.Z - truck.Z) * fx);
                if (ahead < -10 || ahead > within || sideways > 25) continue;
                if (ahead < bestD) { bestD = ahead; best = e; }
            }
            return best;
        }

        public static double Ahead(TruckState truck, Exit e)
        {
            var (fx, fz) = truck.Forward;
            return (e.X - truck.X) * fx + (e.Z - truck.Z) * fz;
        }

        private void MaybeSave(DateTime now)
        {
            if (_dirty && (now - _lastSave).TotalSeconds > 20) SaveNow();
        }

        public void SaveNow()
        {
            if (!_dirty || _game == null) return;
            try
            {
                Directory.CreateDirectory(AppInfo.DataDir);
                File.WriteAllText(PathFor(_game), JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true }));
                _dirty = false; _lastSave = DateTime.UtcNow;
            }
            catch (Exception ex) { Log.Write("Road memory: couldn't save: " + ex.Message); }
        }
    }
}
