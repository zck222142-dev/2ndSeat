using System;

namespace SecondSeat.Vision
{
    /// <summary>
    /// "Is this still the camera view you set up?" Compares the bottom of the picture (the hood,
    /// gauges and HUD, which don't move in your driving camera) with a small reference taken from
    /// your calibrated view. Switching to the cab interior, a chase camera or a menu changes it
    /// completely, and vision must not try to find lanes on a dashboard.
    /// Brightness-independent (normalised correlation), so day and night both match.
    /// </summary>
    public static class ViewCheck
    {
        public const int GridW = 48, GridH = 12;
        public const double MatchNeeded = 0.35;   // recorded drive: hood view 0.4-0.85, cab / chase / menu 0.23 or less

        /// <summary>Grey samples on a grid below the near calibration line (where the truck itself is).</summary>
        public static float[] Signature(CaptureFrame f, float[] quad)
        {
            if (f == null || quad == null || quad.Length != 8) return null;
            double top = Math.Max(quad[1], quad[3]) + 0.04, bottom = 0.99;
            if (top >= bottom - 0.03) top = bottom - 0.08;
            var sig = new float[GridW * GridH];
            for (int gy = 0; gy < GridH; gy++)
            {
                int y = (int)((top + (bottom - top) * (gy + 0.5) / GridH) * f.Height);
                for (int gx = 0; gx < GridW; gx++)
                {
                    int x = (int)((0.08 + 0.84 * (gx + 0.5) / GridW) * f.Width);
                    int i = y * f.Stride + x * 4;
                    if (i + 2 >= f.Bgra.Length) continue;
                    sig[gy * GridW + gx] = (f.Bgra[i] * 29 + f.Bgra[i + 1] * 150 + f.Bgra[i + 2] * 77) >> 8;
                }
            }
            return sig;
        }

        /// <summary>Normalised correlation -1..1 between two signatures (1 = same view).</summary>
        public static double Match(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return 1;
            double ma = 0, mb = 0;
            for (int i = 0; i < a.Length; i++) { ma += a[i]; mb += b[i]; }
            ma /= a.Length; mb /= b.Length;
            double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                double da = a[i] - ma, db = b[i] - mb;
                sab += da * db; saa += da * da; sbb += db * db;
            }
            if (saa < 1e-6 || sbb < 1e-6) return 0;
            return sab / Math.Sqrt(saa * sbb);
        }
    }
}
