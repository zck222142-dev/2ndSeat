using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using SecondSeat.Brains;
using SecondSeat.Control;
using SecondSeat.Core;

namespace SecondSeat.UI
{
    /// <summary>
    /// "What the map sees": a small top-down view, truck at the bottom pointing up.
    /// Grey = road centre lines nearby, teal = the lane path 2nd|Seat would follow.
    /// </summary>
    public sealed class LaneView : FrameworkElement
    {
        private const double Scale = 1.6;   // pixels per metre

        private TruckState _truck;
        private IReadOnlyList<PathPoint> _path;
        private List<float[]> _roads = new List<float[]>();
        private bool _usable;

        private static readonly Pen RoadPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(70, 76, 84)), 2));
        private static readonly Pen PathPen = Frozen(new Pen(Ui.Accent, 4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
        private static readonly Pen PathPenOff = Frozen(new Pen(Ui.Muted, 3) { DashStyle = DashStyles.Dash });

        private static Pen Frozen(Pen p) { p.Freeze(); return p; }

        public LaneView()
        {
            Height = 260;
            ClipToBounds = true;
        }

        public void Update(TruckState truck, Horizon horizon, List<float[]> roads)
        {
            _truck = truck;
            _path = horizon?.Path;
            _usable = horizon?.Usable == true;
            _roads = roads ?? new List<float[]>();
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRoundedRectangle(Ui.Bg, null, new Rect(0, 0, ActualWidth, ActualHeight), 8, 8);
            if (_truck == null)
            {
                var ft = new FormattedText("Waiting for the game...", System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface(Ui.Font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 13, Ui.Muted, 1.0);
                dc.DrawText(ft, new Point(12, 10));
                return;
            }

            double cx = ActualWidth / 2, cy = ActualHeight * 0.8;
            var (fx, fz) = _truck.Forward;
            double lx = fz, lz = -fx;   // left of forward
            Point ToScreen(double x, double z)
            {
                double rx = x - _truck.X, rz = z - _truck.Z;
                double ahead = rx * fx + rz * fz, left = rx * lx + rz * lz;
                return new Point(cx - left * Scale, cy - ahead * Scale);
            }

            var roads = new StreamGeometry();
            using (var ctx = roads.Open())
                foreach (var l in _roads)
                {
                    if (l.Length < 4) continue;
                    ctx.BeginFigure(ToScreen(l[0], l[1]), false, false);
                    for (int i = 2; i + 1 < l.Length; i += 2) ctx.LineTo(ToScreen(l[i], l[i + 1]), true, false);
                }
            roads.Freeze();
            dc.DrawGeometry(null, RoadPen, roads);

            if (_path != null && _path.Count > 1)
            {
                var path = new StreamGeometry();
                using (var ctx = path.Open())
                {
                    ctx.BeginFigure(ToScreen(_path[0].X, _path[0].Z), false, false);
                    for (int i = 1; i < _path.Count; i++) ctx.LineTo(ToScreen(_path[i].X, _path[i].Z), true, false);
                }
                path.Freeze();
                dc.DrawGeometry(null, _usable ? PathPen : PathPenOff, path);
            }

            // Truck: a triangle, about 2.5 m wide and 8 m long at this scale.
            var truck = new StreamGeometry();
            using (var ctx = truck.Open())
            {
                ctx.BeginFigure(new Point(cx, cy - 8 * Scale), true, true);
                ctx.LineTo(new Point(cx + 1.4 * Scale * 2, cy + 3 * Scale), true, false);
                ctx.LineTo(new Point(cx - 1.4 * Scale * 2, cy + 3 * Scale), true, false);
            }
            truck.Freeze();
            dc.DrawGeometry(Ui.Text, null, truck);
        }
    }
}
