using System;
using System.Collections.Generic;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// Upscales hand-anti-aliased art without a model by reading its in-between colours as where its edges fall. A pixel
/// whose colour is a mix of two colours beside it (a ramp pixel between skin and outline, say) is taken as covered that
/// much by each: a quarter-way mix is an edge a quarter of the way across. Each colour then has a coverage at every game
/// pixel (1 inside it, its share in a mix, 0 elsewhere), each coverage is blended smoothly between pixels (Catmull-Rom), and
/// every upscaled pixel takes the colour that covers it most: so each edge runs where its coverage crosses half, between
/// the pixels, not along their staircase. The picture has only the cel's main colours, ready to trace.
/// </summary>
/// <remarks>
/// It recovers what the anti-aliasing recorded; an edge drawn with no in-between colour stays where its pixels put it,
/// and detail lost to the downscale isn't invented (a neural upscaler's job). A tie, where a thin diagonal line meets
/// itself corner to corner, goes to the darker colour, so ink lines stay joined.
/// </remarks>
public static class CoverageUpscaler
{
    /// <summary>A mix nearer one colour than this share is read as that colour.</summary>
    private const double MinShare = 0.12;

    /// <summary>
    /// <paramref name="argb"/> (<paramref name="width"/>×<paramref name="height"/>) at <paramref name="scale"/>× its size.
    /// <paramref name="blend"/> (RGB levels a channel) is how far a pixel may be from a mix of two colours beside it and
    /// still be read as one; a pixel with more than <paramref name="rampWidth"/> of its own colour among the 9 around it is
    /// an area, not a ramp.
    /// </summary>
    public static uint[] Upscale(uint[] argb, int width, int height, int scale, double blend = 10, int rampWidth = 5)
    {
        double mixResidual = 9 * blend * blend;
        int n = width * height;
        // Each game pixel's coverage: up to two colours and the first's share (the second has the rest).
        var first = new uint[n];
        var second = new uint[n];
        var share = new double[n];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                uint p = argb[i];
                (first[i], second[i], share[i]) = (p, p, 1);
                if (p >> 24 != 0xFF) continue;
                var (a, b, t) = Unmix(argb, width, height, x, y, mixResidual, rampWidth);
                if (t > 0) (first[i], second[i], share[i]) = (a, b, t);
            }

        double Coverage(uint colour, int x, int y)
        {
            if (x < 0 || y < 0 || x >= width || y >= height) return colour == 0 ? 1 : 0;
            int i = y * width + x;
            double c = 0;
            if (first[i] == colour) c += share[i];
            if (second[i] == colour) c += 1 - share[i];
            return c;
        }

        static double[] Weights(double t) =>
        [
            ((-t + 2) * t - 1) * t / 2,
            ((3 * t - 5) * t * t + 2) / 2,
            ((-3 * t + 4) * t + 1) * t / 2,
            (t - 1) * t * t / 2,
        ];

        int W = width * scale, H = height * scale;
        var o = new uint[W * H];
        var candidates = new List<uint>(8);
        var darkness = new Dictionary<uint, double>();
        double Dark(uint c)
        {
            if (!darkness.TryGetValue(c, out double d))
                darkness[c] = d = c >> 24 == 0 ? 0 : 1 - (0.299 * (c >> 16 & 0xFF) + 0.587 * (c >> 8 & 0xFF) + 0.114 * (c & 0xFF)) / 255;
            return d;
        }
        for (int Y = 0; Y < H; Y++)
        {
            double fy = (Y + 0.5) / scale - 0.5;
            int y0 = (int)Math.Floor(fy);
            var wy = Weights(fy - y0);
            for (int X = 0; X < W; X++)
            {
                double fx = (X + 0.5) / scale - 0.5;
                int x0 = (int)Math.Floor(fx);
                var wx = Weights(fx - x0);
                // The colours near enough to cover it.
                candidates.Clear();
                for (int dy = 0; dy <= 1; dy++)
                    for (int dx = 0; dx <= 1; dx++)
                    {
                        int sx = Math.Clamp(x0 + dx, 0, width - 1), sy = Math.Clamp(y0 + dy, 0, height - 1), i = sy * width + sx;
                        if (!candidates.Contains(first[i])) candidates.Add(first[i]);
                        if (!candidates.Contains(second[i])) candidates.Add(second[i]);
                    }
                uint best = candidates[0];
                if (candidates.Count > 1)
                {
                    double most = double.MinValue;
                    foreach (uint c in candidates)
                    {
                        double sum = 0;
                        for (int j = 0; j < 4; j++)
                        {
                            double row = 0;
                            for (int k = 0; k < 4; k++) row += wx[k] * Coverage(c, x0 - 1 + k, y0 - 1 + j);
                            sum += wy[j] * row;
                        }
                        sum += 1e-3 * Dark(c);
                        if (sum > most) (most, best) = (sum, c);
                    }
                }
                o[Y * W + X] = best;
            }
        }
        return o;
    }

    /// <summary>
    /// The pixel at <paramref name="x"/>,<paramref name="y"/> as a mix of two other colours around it (opaque ones), and
    /// the first's share; a share of 0 when it isn't one (it's in an area of its own colour, or matches no blend).
    /// </summary>
    private static (uint A, uint B, double Share) Unmix(uint[] argb, int w, int h, int x, int y, double mixResidual, int rampWidth)
    {
        uint p = argb[y * w + x];
        var near = new List<uint>(8);
        int same = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                uint c = argb[ny * w + nx];
                if (c == p) { same++; continue; }
                if (c >> 24 == 0xFF && !near.Contains(c)) near.Add(c);
            }
        if (same > rampWidth || near.Count < 2) return (0, 0, 0);
        int pr = (int)(p >> 16 & 0xFF), pg = (int)(p >> 8 & 0xFF), pb = (int)(p & 0xFF);
        (uint, uint, double) best = (0, 0, 0);
        double bestResidual = mixResidual;
        for (int i = 0; i < near.Count; i++)
            for (int j = i + 1; j < near.Count; j++)
            {
                uint a = near[i], b = near[j];
                int ar = (int)(a >> 16 & 0xFF), ag = (int)(a >> 8 & 0xFF), ab = (int)(a & 0xFF);
                int br = (int)(b >> 16 & 0xFF), bg = (int)(b >> 8 & 0xFF), bb = (int)(b & 0xFF);
                // p ≈ t·a + (1−t)·b, weighted 3:4:2.
                double dr = ar - br, dg = ag - bg, db = ab - bb;
                double er = pr - br, eg = pg - bg, eb = pb - bb;
                double len = 3 * dr * dr + 4 * dg * dg + 2 * db * db;
                if (len < 1) continue;
                double t = (3 * er * dr + 4 * eg * dg + 2 * eb * db) / len;
                if (t < MinShare || t > 1 - MinShare) continue;
                double rr = er - t * dr, rg = eg - t * dg, rb = eb - t * db;
                double residual = 3 * rr * rr + 4 * rg * rg + 2 * rb * rb;
                if (residual < bestResidual) (bestResidual, best) = (residual, (a, b, t));
            }
        return best;
    }
}
