using System;
using SecondSeat.Brains;

namespace SecondSeat.Core
{
    /// <summary>
    /// Training mode: you drive, 2nd|Seat rides along. Every moment it works out what it would do
    /// (without touching the controls) and compares it with what you did:
    ///  - "lessons" are the moments it disagreed (would have steered differently for a while, or
    ///    would have quit), plus any moment you mark with the hotkey
    ///  - everything is recorded (in 10-minute parts), with the lessons listed in events.jsonl,
    ///    so the recordings can be used to tune and teach it
    ///  - exits it sees go into road memory right away (that part learns on its own)
    /// </summary>
    public sealed class Trainer
    {
        public bool On { get; private set; }
        public int Lessons { get; private set; }
        public string LastLesson { get; private set; }
        public DateTime LastLessonUtc { get; private set; }
        /// <summary>Share of driving where 2S would have steered like you (0..1), NaN before there's data.</summary>
        public double Agreement => _n < 30 ? double.NaN : _agree;

        private double _agree = 1; private int _n;
        private DateTime _differSince = DateTime.MinValue, _lastAutoLesson = DateTime.MinValue;
        private readonly Recorder _rec;

        public Trainer(Recorder rec) { _rec = rec; }

        public void Start(Settings settings)
        {
            On = true; Lessons = 0; LastLesson = null; _agree = 1; _n = 0;
            if (!_rec.Recording) _rec.Start(settings);
            _rec.AddEvent("training started");
            Log.Write("Training mode on");
        }

        public void Stop()
        {
            if (!On) return;
            _rec.AddEvent($"training stopped ({Lessons} lessons)");
            On = false;
            Log.Write($"Training mode off ({Lessons} lessons)");
        }

        /// <summary>Called every engine loop while training (2S not driving).</summary>
        public void Observe(TruckState t, Decision d, Settings settings, DateTime now)
        {
            if (!On || t == null) return;
            if (!_rec.Recording) _rec.Start(settings);           // next 10-minute part
            if (t.Paused || Math.Abs(t.Speed) < 8) { _differSince = DateTime.MinValue; return; }

            if (d?.HandBackReason != null)
            {
                Auto(now, "2S would have quit: " + d.HandBackReason);
                _differSince = DateTime.MinValue;
                return;
            }
            if (d?.Command is not DriveCommand c) return;
            bool signalling = t.BlinkerLeft || t.BlinkerRight;
            double diff = Math.Abs(c.Steer - t.EffSteer);
            bool same = diff < 0.012;
            _agree = _agree * 0.995 + (same ? 0.005 : 0); _n++;

            if (!same && diff > 0.025 && !signalling)
            {
                if (_differSince == DateTime.MinValue) _differSince = now;
                else if ((now - _differSince).TotalSeconds > 1.0)
                {
                    Auto(now, $"2S would steer differently: 2S {c.Steer:+0.000;-0.000} vs you {t.EffSteer:+0.000;-0.000}");
                    _differSince = DateTime.MinValue;
                }
            }
            else _differSince = DateTime.MinValue;
        }

        /// <summary>You pressed "mark this moment".</summary>
        public void Mark()
        {
            if (!On) return;
            Add(DateTime.UtcNow, "marked by you");
        }

        private void Auto(DateTime now, string what)
        {
            // One lesson per moment; the same ongoing problem only counts again after 20 s.
            string kind = what.Length > 40 ? what.Substring(0, 40) : what;
            double since = (now - _lastAutoLesson).TotalSeconds;
            if (since < 5 || (kind == _lastKind && since < 20)) return;
            _lastAutoLesson = now; _lastKind = kind;
            Add(now, what);
        }
        private string _lastKind;

        private void Add(DateTime now, string what)
        {
            Lessons++; LastLesson = what; LastLessonUtc = now;
            _rec.AddEvent("lesson: " + what);
        }
    }
}
