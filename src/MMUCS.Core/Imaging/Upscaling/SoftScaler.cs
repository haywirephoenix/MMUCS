using System;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// Bicubic (Catmull–Rom) enlarging: each pixel blended from the 4×4 nearest, colours weighted by how opaque they are. It
/// keeps no hard steps, so a neural upscaler given it sees the soft low-resolution picture it was trained to sharpen, and
/// redraws the lines, where a picture of hard blocks (nearest) at ×3 or ×4 is kept as blocks.
/// </summary>
public static class SoftScaler
{
    /// <summary><paramref name="argb"/> (<paramref name="width"/>×<paramref name="height"/>) at <paramref name="scale"/> times the size.</summary>
    public static uint[] Scale(uint[] argb, int width, int height, int scale)
    {
        int W = width * scale, H = height * scale;
        var big = new uint[W * H];
        if (width == 0 || height == 0) return big;
        // The four weights and first source column (row) for each output column (row): the same for every row (column).
        var (xs, xw) = Taps(width, scale);
        var (ys, yw) = Taps(height, scale);
        for (int Y = 0; Y < H; Y++)
            for (int X = 0; X < W; X++)
            {
                double a = 0, r = 0, g = 0, b = 0;
                for (int j = 0; j < 4; j++)
                {
                    int sy = Math.Clamp(ys[Y] + j, 0, height - 1);
                    double wy = yw[Y * 4 + j];
                    for (int i = 0; i < 4; i++)
                    {
                        uint c = argb[sy * width + Math.Clamp(xs[X] + i, 0, width - 1)];
                        double wgt = wy * xw[X * 4 + i], ca = (c >> 24) * wgt;
                        a += ca;
                        r += ca * (c >> 16 & 0xFF);
                        g += ca * (c >> 8 & 0xFF);
                        b += ca * (c & 0xFF);
                    }
                }
                if (a <= 0.5) continue;
                big[Y * W + X] = Byte(a) << 24 | Byte(r / a) << 16 | Byte(g / a) << 8 | Byte(b / a);
            }
        return big;
    }

    private static uint Byte(double v) => (uint)Math.Clamp((int)Math.Round(v), 0, 255);

    private static (int[] First, double[] Weights) Taps(int size, int scale)
    {
        int n = size * scale;
        var first = new int[n];
        var weights = new double[n * 4];
        for (int o = 0; o < n; o++)
        {
            double s = (o + 0.5) / scale - 0.5;
            int f = (int)Math.Floor(s);
            double t = s - f;
            first[o] = f - 1;
            weights[o * 4] = CatmullRom(1 + t);
            weights[o * 4 + 1] = CatmullRom(t);
            weights[o * 4 + 2] = CatmullRom(1 - t);
            weights[o * 4 + 3] = CatmullRom(2 - t);
        }
        return (first, weights);
    }

    private static double CatmullRom(double x)
    {
        x = Math.Abs(x);
        return x < 1 ? 1.5 * x * x * x - 2.5 * x * x + 1
             : x < 2 ? -0.5 * x * x * x + 2.5 * x * x - 4 * x + 2
             : 0;
    }
}
