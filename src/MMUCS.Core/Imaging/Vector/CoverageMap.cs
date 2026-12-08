using System;
using System.Collections.Generic;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// How much of each pixel each colour covers: up to two colours a pixel (a hand-anti-aliased ramp pixel is a blend of the
/// two colours either side of an edge) and the first's share. <see cref="CelTracer"/> moves its traced boundaries to where
/// the colours either side cover equally (<see cref="Options.Contour"/>), between the pixels, rather than along them.
/// </summary>
public sealed class CoverageMap
{
    public int Width { get; }
    public int Height { get; }

    /// <summary>
    /// The traced picture's pixels to one of the map's: 1 when the map is the picture's own, the picture's scale when it's
    /// the game's pixels read under an upscaled picture (points are given in the picture's pixels either way).
    /// </summary>
    public double Scale { get; set; } = 1;

    /// <summary>Only blends move edges (<see cref="IsBlendNear"/>): the game's pixels under an upscaled picture, whose hard edges the picture has smoothed.</summary>
    public bool BlendsOnly { get; set; }

    /// <summary>The value outside the picture (see-through).</summary>
    public byte Outside { get; }

    private readonly byte[] _a, _b;
    private readonly float[] _share;

    private CoverageMap(int width, int height, byte outside)
    {
        (Width, Height, Outside) = (width, height, outside);
        _a = new byte[width * height];
        _b = new byte[width * height];
        _share = new float[width * height];
    }

    /// <summary>Each pixel wholly its own value.</summary>
    public static CoverageMap Pure(byte[] pixels, int width, int height, byte outside)
    {
        var map = new CoverageMap(width, height, outside);
        for (int i = 0; i < pixels.Length; i++) map.Set(i, pixels[i], pixels[i], 1);
        return map;
    }

    /// <summary>Pixel <paramref name="i"/> as <paramref name="share"/> of <paramref name="a"/> and the rest <paramref name="b"/>.</summary>
    public void Set(int i, byte a, byte b, double share) => (_a[i], _b[i], _share[i]) = (a, b, (float)share);

    /// <summary>A copy.</summary>
    public CoverageMap Clone()
    {
        var map = new CoverageMap(Width, Height, Outside);
        Array.Copy(_a, map._a, _a.Length);
        Array.Copy(_b, map._b, _b.Length);
        Array.Copy(_share, map._share, _share.Length);
        return map;
    }

    private double Pixel(byte value, int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return value == Outside ? 1 : 0;
        int i = y * Width + x;
        double c = 0;
        if (_a[i] == value) c += _share[i];
        if (_b[i] == value) c += 1 - _share[i];
        return c;
    }

    /// <summary>How much <paramref name="value"/> covers the point <paramref name="x"/>,<paramref name="y"/> (pixel corners at whole numbers), blended between pixel middles.</summary>
    public double At(byte value, double x, double y)
    {
        double fx = x / Scale - 0.5, fy = y / Scale - 0.5;
        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
        double tx = fx - x0, ty = fy - y0;
        return (1 - ty) * ((1 - tx) * Pixel(value, x0, y0) + tx * Pixel(value, x0 + 1, y0))
             + ty * ((1 - tx) * Pixel(value, x0, y0 + 1) + tx * Pixel(value, x0 + 1, y0 + 1));
    }

    /// <summary>Whether one of the four pixels nearest the point (in the picture's pixels) is a blend of two colours.</summary>
    public bool IsBlendNear(double x, double y)
    {
        int x0 = (int)Math.Floor(x / Scale - 0.5), y0 = (int)Math.Floor(y / Scale - 0.5);
        for (int yy = y0; yy <= y0 + 1; yy++)
            for (int xx = x0; xx <= x0 + 1; xx++)
            {
                if (xx < 0 || yy < 0 || xx >= Width || yy >= Height) continue;
                int i = yy * Width + xx;
                if (_a[i] != _b[i] && _share[i] < 1) return true;
            }
        return false;
    }

    /// <summary>A blend nearer one colour than this share is read as that colour.</summary>
    private const double MinShare = 0.12;

    /// <summary>
    /// A game cel's pixels with its ramps read as blends: each pixel that's a blend of two other colours around it (not
    /// shadow) becomes the one it's mostly, and the map records how much of each it is. Returns those pixels (the cel's
    /// own colours less its ramp colours where they blend) and the map. <paramref name="blend"/> (RGB levels a channel) is
    /// how far a pixel may be from its two colours' mix and still be read as one; a pixel with more than
    /// <paramref name="rampWidth"/> pixels of its own colour among the 9 around it is an area, not a ramp.
    /// </summary>
    public static (byte[] Pixels, CoverageMap Map) FromCel(IndexedSurface cel, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb,
                                                           double blend = 10, int rampWidth = 5)
    {
        double mixResidual = 9 * blend * blend;
        int w = cel.Width, h = cel.Height;
        var src = new byte[w * h];
        for (int y = 0; y < h; y++) Array.Copy(cel.Pixels, y * cel.Pitch, src, y * w, w);
        var labels = (byte[])src.Clone();
        var map = Pure(src, w, h, transparent);
        bool Colour(byte v) => v != transparent && !isShadow(v);
        var near = new List<byte>(8);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                byte p = src[i];
                if (!Colour(p)) continue;
                near.Clear();
                int same = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        byte c = src[ny * w + nx];
                        if (c == p) { same++; continue; }
                        if (Colour(c) && !near.Contains(c)) near.Add(c);
                    }
                if (same > rampWidth || near.Count < 2) continue;
                uint pc = rgb(p);
                int pr = (int)(pc >> 16 & 0xFF), pg = (int)(pc >> 8 & 0xFF), pb = (int)(pc & 0xFF);
                double bestResidual = mixResidual, bestT = 0;
                byte ba = 0, bb = 0;
                for (int m = 0; m < near.Count; m++)
                    for (int k = m + 1; k < near.Count; k++)
                    {
                        uint ac = rgb(near[m]), bc = rgb(near[k]);
                        double dr = (int)(ac >> 16 & 0xFF) - (int)(bc >> 16 & 0xFF), dg = (int)(ac >> 8 & 0xFF) - (int)(bc >> 8 & 0xFF), db = (int)(ac & 0xFF) - (int)(bc & 0xFF);
                        double er = pr - (int)(bc >> 16 & 0xFF), eg = pg - (int)(bc >> 8 & 0xFF), eb = pb - (int)(bc & 0xFF);
                        double len = 3 * dr * dr + 4 * dg * dg + 2 * db * db;
                        if (len < 1) continue;
                        double t = (3 * er * dr + 4 * eg * dg + 2 * eb * db) / len;
                        if (t < MinShare || t > 1 - MinShare) continue;
                        double rr = er - t * dr, rg = eg - t * dg, rb = eb - t * db;
                        double residual = 3 * rr * rr + 4 * rg * rg + 2 * rb * rb;
                        if (residual < bestResidual) (bestResidual, bestT, ba, bb) = (residual, t, near[m], near[k]);
                    }
                if (bestT <= 0) continue;
                // Mostly the first or the second.
                if (bestT >= 0.5) { labels[i] = ba; map.Set(i, ba, bb, bestT); }
                else { labels[i] = bb; map.Set(i, bb, ba, 1 - bestT); }
            }
        return (labels, map);
    }
}
