using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SecondSeat.Vision;

namespace SecondSeat.UI
{
    /// <summary>
    /// Shows one picture from the game and asks for 4 clicks on your own lane's lines:
    /// near left, near right, far left, far right. That teaches vision your camera view.
    /// </summary>
    public sealed class CalibrationWindow : Window
    {
        // Any click order works: the points are sorted into near/far and left/right afterwards.
        private static readonly string[] Steps =
        {
            "Click the 4 corners of your lane on the ROAD AHEAD of the truck (not beside it), in any order. 0 of 4.",
            "Click the 4 corners of your lane on the ROAD AHEAD of the truck (not beside it), in any order. 1 of 4.",
            "Click the 4 corners of your lane on the ROAD AHEAD of the truck (not beside it), in any order. 2 of 4.",
            "Click the 4 corners of your lane on the ROAD AHEAD of the truck (not beside it), in any order. 3 of 4.",
        };

        private readonly CaptureFrame _frame;
        private readonly Image _image;
        private readonly Canvas _overlay;
        private readonly TextBlock _prompt;
        private readonly Button _save;
        private readonly List<Point> _points = new List<Point>();   // 0..1 of the picture

        /// <summary>The result, if saved: 8 values (x, y for each of the 4 points), 0..1.</summary>
        public float[] Quad { get; private set; }

        /// <summary>Lane width near ÷ lane width far, in the picture (≈ far distance ÷ near distance).</summary>
        public double WidthRatio { get; private set; }

        public CalibrationWindow(CaptureFrame frame)
        {
            _frame = frame;
            Title = "2nd|Seat: show vision your lane";
            // Fill the screen (small screens with scaling, like handhelds, have little room).
            var work = SystemParameters.WorkArea;
            Left = work.Left; Top = work.Top; Width = work.Width; Height = work.Height;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowState = WindowState.Maximized;
            Background = Ui.Bg; FontFamily = Ui.Font;

            _prompt = Ui.Body(Steps[0], Ui.Text);
            _prompt.FontSize = 16;
            var tip = Ui.Body("Near corners: on the lane's lines just above the hood / in front of the truck's nose. " +
                              "Far corners: about halfway between there and the horizon (not right at the horizon: far-away road bends a lot on hills). " +
                              "Take this picture on a straight, flat road, with the truck in the middle of its lane.");

            var bmp = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null, frame.Bgra, frame.Stride);
            bmp.Freeze();
            _image = new Image { Source = bmp, Stretch = Stretch.Uniform, Cursor = Cursors.Cross };
            _overlay = new Canvas { IsHitTestVisible = false };
            // The picture is scaled down to fit the window (Uniform), whatever the game's resolution.
            var holder = new Grid();
            holder.Children.Add(_image);
            holder.Children.Add(_overlay);
            var grid = new Grid { Margin = new Thickness(0, 8, 0, 8), ClipToBounds = true };
            grid.Children.Add(holder);
            _image.MouseLeftButtonDown += OnClick;
            _image.SizeChanged += (_, __) => Redraw();

            var retry = Ui.Secondary("Start over", () => { _points.Clear(); Redraw(); });
            _save = Ui.Primary("Save", () =>
            {
                Quad = ToQuad();
                // How much narrower the lane looks far away tells how far away it is (about).
                double nearW = Math.Abs(Quad[2] - Quad[0]), farW = Math.Abs(Quad[6] - Quad[4]);
                WidthRatio = farW > 1e-6 ? nearW / farW : 0;
                if (WidthRatio > 4.5 &&
                    MessageBox.Show("The far corners are very far away (the lane is " + WidthRatio.ToString("0.0") +
                                    "× narrower there). Hills and curves get exaggerated that far out.\n\n" +
                                    "Pick the far corners closer (about halfway up the road)?", "2nd|Seat",
                                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    var keep = Sorted();
                    _points.Clear(); _points.Add(keep[0]); _points.Add(keep[1]);
                    Redraw();
                    return;
                }
                DialogResult = true;
            });
            _save.IsEnabled = false;
            var cancel = Ui.Secondary("Cancel", () => DialogResult = false);

            var dock = new DockPanel { Margin = new Thickness(16) };
            var top = Ui.Stack(_prompt, tip);
            DockPanel.SetDock(top, Dock.Top);
            var bottom = Ui.Row(_save, retry, cancel);
            bottom.Margin = new Thickness(0);
            DockPanel.SetDock(bottom, Dock.Bottom);
            dock.Children.Add(top);
            dock.Children.Add(bottom);
            dock.Children.Add(grid);
            Content = dock;
        }

        private void OnClick(object sender, MouseButtonEventArgs e)
        {
            if (_points.Count >= 4) return;
            var r = ImageRect();
            var p = e.GetPosition(_image);
            double x = (p.X - r.X) / r.Width, y = (p.Y - r.Y) / r.Height;
            if (x < 0 || y < 0 || x > 1 || y > 1) return;
            _points.Add(new Point(x, y));
            Redraw();
        }

        /// <summary>Where the picture actually sits inside the Image control (Uniform keeps its shape).</summary>
        private Rect ImageRect()
        {
            double cw = _image.ActualWidth, ch = _image.ActualHeight;
            double scale = Math.Min(cw / _frame.Width, ch / _frame.Height);
            double w = _frame.Width * scale, h = _frame.Height * scale;
            return new Rect((cw - w) / 2, (ch - h) / 2, w, h);
        }

        private void Redraw()
        {
            _overlay.Children.Clear();
            var r = ImageRect();
            var offset = _image.TranslatePoint(new Point(0, 0), _overlay);
            Point Screen(Point p) => new Point(offset.X + r.X + p.X * r.Width, offset.Y + r.Y + p.Y * r.Height);

            if (_points.Count == 4)
            {
                var o = Sorted();   // near-left, near-right, far-left, far-right
                var poly = new Polygon
                {
                    Points = new PointCollection { Screen(o[0]), Screen(o[1]), Screen(o[3]), Screen(o[2]) },
                    Stroke = Ui.Accent, StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(50, 63, 193, 201)),
                };
                _overlay.Children.Add(poly);
            }
            for (int i = 0; i < _points.Count; i++)
            {
                var s = Screen(_points[i]);
                var dot = new Ellipse { Width = 12, Height = 12, Fill = Ui.Accent, Stroke = Brushes.Black, StrokeThickness = 1 };
                Canvas.SetLeft(dot, s.X - 6); Canvas.SetTop(dot, s.Y - 6);
                _overlay.Children.Add(dot);
                var label = new TextBlock { Text = (i + 1).ToString(), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
                Canvas.SetLeft(label, s.X + 8); Canvas.SetTop(label, s.Y - 10);
                _overlay.Children.Add(label);
            }

            _prompt.Text = _points.Count < 4
                ? (_points.Count == 2 && _points[0].Y > 0.5 && _points[1].Y > 0.5 ? "Now the 2 FAR corners, about halfway up the road. " + Steps[2] : Steps[_points.Count])
                : "Looks right? Press Save. (The shape should cover just your lane.)";
            _save.IsEnabled = _points.Count == 4;
        }

        /// <summary>The 4 clicks as near-left, near-right, far-left, far-right, whatever order they came in.
        /// Near = lower in the picture.</summary>
        private Point[] Sorted()
        {
            var byHeight = new List<Point>(_points);
            byHeight.Sort((a, b) => b.Y.CompareTo(a.Y));          // lowest on screen (nearest) first
            var near = new[] { byHeight[0], byHeight[1] };
            var far = new[] { byHeight[2], byHeight[3] };
            Array.Sort(near, (a, b) => a.X.CompareTo(b.X));
            Array.Sort(far, (a, b) => a.X.CompareTo(b.X));
            return new[] { near[0], near[1], far[0], far[1] };
        }

        private float[] ToQuad()
        {
            var o = Sorted();
            var q = new float[8];
            for (int i = 0; i < 4; i++) { q[i * 2] = (float)o[i].X; q[i * 2 + 1] = (float)o[i].Y; }
            return q;
        }
    }
}
