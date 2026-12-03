using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SecondSeat.Vision;

namespace SecondSeat.UI
{
    /// <summary>
    /// "What vision sees": the top-down picture vision works on. Paint it found is teal,
    /// the lane lines it fitted are yellow, the lane centre it would follow is white.
    /// </summary>
    public sealed class VisionView : Image
    {
        private readonly WriteableBitmap _bmp = new WriteableBitmap(LaneDetector.W, LaneDetector.H, 96, 96, PixelFormats.Bgr32, null);
        private readonly int[] _px = new int[LaneDetector.W * LaneDetector.H];

        public VisionView()
        {
            Source = _bmp;
            Width = LaneDetector.W * 1.5;
            Height = LaneDetector.H * 1.5;
            Stretch = Stretch.Fill;
            HorizontalAlignment = HorizontalAlignment.Left;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        }

        public void Update(LaneResult r, SceneLayout scene = null)
        {
            const int W = LaneDetector.W, H = LaneDetector.H;
            if (r?.TopDown == null) { Array.Clear(_px); Write(); return; }

            for (int i = 0; i < W * H; i++)
            {
                int g = r.TopDown[i] / 2;   // dim the picture so the overlays stand out
                _px[i] = r.Marks[i] == 255 ? Rgb(63, 193, 201) : r.Marks[i] == 128 ? Rgb(230, 140, 40) : Rgb(g, g, g);
            }
            foreach (var c in r.Candidates) Line(c.Fit, Rgb(110, 110, 120), dashed: false, thin: true);
            // Second look: lanes it found, lightly tinted (ours green, others blue), and its lines.
            if (scene != null)
            {
                foreach (var lane in scene.Lanes) Tint(lane, lane.Ours ? Rgb(30, 70, 40) : Rgb(25, 35, 70));
                foreach (var l in scene.Lines) Line(l.Fit, l.Yellow ? Rgb(200, 150, 40) : Rgb(170, 170, 180), dashed: l.Dashed, thin: true);
            }
            if (r.Left.Valid) Line(r.Left, Rgb(242, 200, 60), dashed: !r.LeftReal);
            if (r.Right.Valid) Line(r.Right, Rgb(242, 200, 60), dashed: !r.RightReal);
            if (r.Center.Valid) Line(r.Center, Rgb(255, 255, 255));

            // Where the truck's centre is (calibrated with the truck centred in its lane).
            for (int v = H - 12; v < H; v++) _px[v * W + W / 2] = Rgb(240, 80, 80);
            Write();
        }

        private void Line(LineFit f, int colour, bool dashed = false, bool thin = false)
        {
            const int W = LaneDetector.W, H = LaneDetector.H;
            for (int v = 0; v < H; v++)
            {
                if (dashed && (v / 6) % 2 == 1) continue;
                int x = (int)Math.Round(f.X(H - 1 - v));
                for (int dx = 0; dx < (thin ? 1 : 2); dx++)
                    if (x + dx >= 0 && x + dx < W) _px[v * W + x + dx] = colour;
            }
        }

        /// <summary>Adds a colour to the dark (road) pixels between a lane's two lines.</summary>
        private void Tint(SceneLane lane, int colour)
        {
            const int W = LaneDetector.W, H = LaneDetector.H;
            int tr = (colour >> 16) & 255, tg = (colour >> 8) & 255, tb = colour & 255;
            for (int v = 0; v < H; v++)
            {
                double y = H - 1 - v;
                int x0 = (int)Math.Ceiling(lane.Left.Fit.X(y)) + 2, x1 = (int)Math.Floor(lane.Right.Fit.X(y)) - 2;
                for (int x = Math.Max(0, x0); x <= Math.Min(W - 1, x1); x++)
                {
                    int p = _px[v * W + x];
                    int r = Math.Min(255, ((p >> 16) & 255) + tr), g = Math.Min(255, ((p >> 8) & 255) + tg), b = Math.Min(255, (p & 255) + tb);
                    _px[v * W + x] = Rgb(r, g, b);
                }
            }
        }

        private static int Rgb(int r, int g, int b) => (r << 16) | (g << 8) | b;

        private void Write() =>
            _bmp.WritePixels(new Int32Rect(0, 0, LaneDetector.W, LaneDetector.H), _px, LaneDetector.W * 4, 0);
    }
}
