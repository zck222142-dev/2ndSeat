using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SecondSeat.Vision;

namespace SecondSeat.UI
{
    /// <summary>
    /// "The step-back view": the wide top-down picture the second look uses (7 lane widths of
    /// road, from the whole game picture), with the lanes it found tinted (yours green) and its
    /// lines drawn (yellow / white, dashed where the paint is dashed).
    /// </summary>
    public sealed class SceneView : Image
    {
        private const int W = SceneAnalyzer.WideW, H = LaneDetector.H;
        private readonly WriteableBitmap _bmp = new WriteableBitmap(W, H, 96, 96, PixelFormats.Bgr32, null);
        private readonly int[] _px = new int[W * H];
        private SceneLayout _shown;

        public SceneView()
        {
            Source = _bmp;
            Width = W;
            Height = H;
            Stretch = Stretch.Fill;
            HorizontalAlignment = HorizontalAlignment.Left;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        }

        public void Update(SceneLayout s)
        {
            if (ReferenceEquals(s, _shown)) return;   // only redraw when a new look comes in
            _shown = s;
            if (s?.WideGrey == null) { Array.Clear(_px); Write(); return; }

            for (int i = 0; i < W * H; i++)
            {
                int g = s.WideGrey[i] / 2;
                _px[i] = s.WideMarks[i] == 255 ? Rgb(63, 193, 201) : s.WideMarks[i] == 128 ? Rgb(230, 140, 40) : Rgb(g, g, g);
            }
            foreach (var lane in s.Lanes) Tint(lane, lane.Ours ? Rgb(30, 70, 40) : Rgb(25, 35, 70));
            foreach (var l in s.Lines)
                Line(l.Fit, l.Guessed ? Rgb(120, 120, 120) : l.Yellow ? Rgb(242, 200, 60) : Rgb(235, 235, 240), dashed: l.Dashed || l.Guessed);
            for (int v = H - 12; v < H; v++) _px[v * W + W / 2] = Rgb(240, 80, 80);   // your truck
            Write();
        }

        private void Tint(SceneLane lane, int colour)
        {
            int tr = (colour >> 16) & 255, tg = (colour >> 8) & 255, tb = colour & 255;
            for (int v = 0; v < H; v++)
            {
                double y = H - 1 - v;
                int x0 = (int)Math.Ceiling(lane.Left.Fit.X(y)) + 2, x1 = (int)Math.Floor(lane.Right.Fit.X(y)) - 2;
                for (int x = Math.Max(0, x0); x <= Math.Min(W - 1, x1); x++)
                {
                    int p = _px[v * W + x];
                    _px[v * W + x] = Rgb(Math.Min(255, ((p >> 16) & 255) + tr), Math.Min(255, ((p >> 8) & 255) + tg), Math.Min(255, (p & 255) + tb));
                }
            }
        }

        private void Line(LineFit f, int colour, bool dashed)
        {
            for (int v = 0; v < H; v++)
            {
                if (dashed && (v / 6) % 2 == 1) continue;
                int x = (int)Math.Round(f.X(H - 1 - v));
                if (x >= 0 && x < W) _px[v * W + x] = colour;
            }
        }

        private static int Rgb(int r, int g, int b) => (r << 16) | (g << 8) | b;

        private void Write() => _bmp.WritePixels(new Int32Rect(0, 0, W, H), _px, W * 4, 0);
    }
}
