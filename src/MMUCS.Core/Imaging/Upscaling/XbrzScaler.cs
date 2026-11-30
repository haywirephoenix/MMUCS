using System;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// Scales pixel art by 2–6 the way xBRZ does: written for MMUCS from the idea, not ported from xBRZ's code. Each
/// pixel is copied to its block, then each of its four corners can take some of a neighbour's colour where an edge
/// runs past it.
/// <list type="number">
/// <item>Every 2×2 block of the picture looks at the 4×4 around it and asks which diagonal is the edge: the one whose
/// colours change least along it (weighted sums of colour distances). Where one diagonal wins, the two pixels off
/// it get that corner marked for blending, "dominant" when it wins by <see cref="DominantRatio"/>.</item>
/// <item>Each pixel then visits its four corners (the same code, rotated). A marked corner takes the nearer of the two
/// neighbours touching it, and blends it in over an area: a line at 45°, a shallow or steep line (2:1, when the
/// neighbours along it say the edge goes on that way), both, or only the corner's tip when blending the whole line
/// would break a shape (an L, or a corner another blend already took).</item>
/// </list>
/// The blended areas are geometric (<see cref="Area"/>): each output pixel's share of the area is measured by
/// sampling, so any scale gets the same shapes. Colours are compared in Y'CbCr with alpha counted, and blended with
/// premultiplied alpha, so transparent pixels never tint an edge.
/// </summary>
public static class XbrzScaler
{
    public const int MinScale = 2, MaxScale = 6;

    /// <summary>One diagonal is "dominant" when its colour changes are this many times smaller than the other's.</summary>
    private const double DominantRatio = 3.6;
    /// <summary>A line is shallow (or steep) when the colours along it are this many times nearer than across.</summary>
    private const double SteepRatio = 2.2;
    /// <summary>Colours nearer than this (on a 0–255 scale) count as the same.</summary>
    private const double EqualTolerance = 30;
    /// <summary>The middle of the 4×4 counts this much more than its rim in choosing the edge.</summary>
    private const double CentreWeight = 4;

    private enum Blend : byte { None, Normal, Dominant }

    /// <summary>The areas a corner's blend covers, in the pixel's square [0,1]² with the corner at (1,1).</summary>
    private enum Area { Corner, Diagonal, Shallow, Steep, ShallowAndSteep }

    /// <summary><paramref name="argb"/> (0xAARRGGBB, <paramref name="width"/> × <paramref name="height"/>) scaled by
    /// <paramref name="scale"/>.</summary>
    public static uint[] Scale(uint[] argb, int width, int height, int scale)
    {
        if (scale < MinScale || scale > MaxScale) throw new ArgumentOutOfRangeException(nameof(scale), $"xBRZ scales by {MinScale} to {MaxScale}");
        if (argb.Length != width * height) throw new ArgumentException("the pixels don't fill the size");
        var weights = Weights(scale);
        var corners = MarkCorners(argb, width, height);
        int ow = width * scale;
        var output = new uint[ow * height * scale];
        Span<double> block = stackalloc double[scale * scale * 4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            uint e = argb[y * width + x];
            for (int i = 0; i < scale * scale; i++) SetPremultiplied(block, i, e);
            for (int rotation = 0; rotation < 4; rotation++) BlendCorner(argb, width, height, x, y, rotation, corners, weights, scale, block);
            for (int sy = 0; sy < scale; sy++)
            for (int sx = 0; sx < scale; sx++)
                output[(y * scale + sy) * ow + x * scale + sx] = Unpremultiply(block, sy * scale + sx);
        }
        return output;
    }

    // --- Step 1: which corners blend --------------------------------------------------------------------------------

    /// <summary>Each pixel's four corners (index 0 top-left, 1 top-right, 2 bottom-right, 3 bottom-left, clockwise).</summary>
    private static Blend[] MarkCorners(uint[] p, int w, int h)
    {
        var corners = new Blend[w * h * 4];
        // The block whose top-left is (x, y):  F G  in the 4×4   - B C -
        //                                     J K                E F G H
        //                                                        I J K L
        //                                                        - N O -
        for (int y = -1; y < h; y++)
        for (int x = -1; x < w; x++)
        {
            uint f = At(p, w, h, x, y), g = At(p, w, h, x + 1, y), j = At(p, w, h, x, y + 1), k = At(p, w, h, x + 1, y + 1);
            if ((f == g && j == k) || (f == j && g == k)) continue; // flat, or a straight edge: nothing to round
            uint b = At(p, w, h, x, y - 1), c = At(p, w, h, x + 1, y - 1), e = At(p, w, h, x - 1, y), hh = At(p, w, h, x + 2, y);
            uint i = At(p, w, h, x - 1, y + 1), l = At(p, w, h, x + 2, y + 1), n = At(p, w, h, x, y + 2), o = At(p, w, h, x + 1, y + 2);
            double jg = Distance(i, f) + Distance(f, c) + Distance(n, k) + Distance(k, hh) + CentreWeight * Distance(j, g);
            double fk = Distance(e, j) + Distance(j, o) + Distance(b, g) + Distance(g, l) + CentreWeight * Distance(f, k);
            if (jg < fk)
            {
                // The edge runs along J–G: F's and K's corners on it blend.
                var kind = DominantRatio * jg < fk ? Blend.Dominant : Blend.Normal;
                if (f != g && f != j) Mark(corners, w, h, x, y, 2, kind);
                if (k != j && k != g) Mark(corners, w, h, x + 1, y + 1, 0, kind);
            }
            else if (fk < jg)
            {
                var kind = DominantRatio * fk < jg ? Blend.Dominant : Blend.Normal;
                if (j != f && j != k) Mark(corners, w, h, x, y + 1, 1, kind);
                if (g != f && g != k) Mark(corners, w, h, x + 1, y, 3, kind);
            }
        }
        return corners;
    }

    private static void Mark(Blend[] corners, int w, int h, int x, int y, int corner, Blend kind)
    {
        if (x >= 0 && y >= 0 && x < w && y < h) corners[(y * w + x) * 4 + corner] = kind;
    }

    // --- Step 2: blend each corner ----------------------------------------------------------------------------------

    /// <summary>The pixel's corner that is bottom-right after turning the picture <paramref name="rotation"/> quarter
    /// turns: neighbours are named in that turned frame  a b c / d e f / g h i.</summary>
    private static void BlendCorner(uint[] p, int w, int h, int x, int y, int rotation, Blend[] corners, double[][,] weights, int scale, Span<double> block)
    {
        int ci = (y * w + x) * 4;
        Blend bottomRight = corners[ci + (2 + rotation) % 4];
        if (bottomRight == Blend.None) return;
        Blend topRight = corners[ci + (1 + rotation) % 4], bottomLeft = corners[ci + (3 + rotation) % 4];

        uint N(int dx, int dy)
        {
            // Turn the frame's offset clockwise by the rotation: (dx, dy) → (−dy, dx) per quarter turn.
            for (int r = 0; r < rotation; r++) (dx, dy) = (-dy, dx);
            return At(p, w, h, x + dx, y + dy);
        }
        uint e = N(0, 0), b = N(0, -1), c = N(1, -1), d = N(-1, 0), f = N(1, 0), g = N(-1, 1), hh = N(0, 1), i = N(1, 1);

        bool lineBlend = bottomRight == Blend.Dominant ||
                         !((topRight != Blend.None && !Same(e, g)) ||          // a blend at the next corner would clash
                           (bottomLeft != Blend.None && !Same(e, c)) ||
                           (!Same(e, i) && Same(g, hh) && Same(hh, i) && Same(i, f) && Same(f, c))); // an L: round its tip only
        uint colour = Distance(e, f) <= Distance(e, hh) ? f : hh;
        Area area = Area.Corner;
        if (lineBlend)
        {
            double fg = Distance(f, g), hc = Distance(hh, c);
            bool shallow = SteepRatio * fg <= hc && e != g && d != g;
            bool steep = SteepRatio * hc <= fg && e != c && b != c;
            area = shallow && steep ? Area.ShallowAndSteep : shallow ? Area.Shallow : steep ? Area.Steep : Area.Diagonal;
        }

        var table = weights[(int)area];
        for (int sy = 0; sy < scale; sy++)
        for (int sx = 0; sx < scale; sx++)
        {
            double weight = table[sx, sy];
            if (weight <= 0) continue;
            // The frame's output pixel (sx, sy), turned back to the block's own.
            int tx = sx, ty = sy;
            for (int r = 0; r < rotation; r++) (tx, ty) = (scale - 1 - ty, tx);
            BlendInto(block, ty * scale + tx, colour, weight);
        }
    }

    /// <summary>Each area's share of each output pixel, for this scale (output pixel (sx, sy) of the block, corner at
    /// bottom-right), measured with 16×16 samples a pixel.</summary>
    private static double[][,] Weights(int scale)
    {
        lock (WeightCache)
        {
            if (WeightCache[scale] != null) return WeightCache[scale];
            var tables = new double[5][,];
            const int Samples = 16;
            for (int a = 0; a < 5; a++)
            {
                var t = new double[scale, scale];
                for (int sy = 0; sy < scale; sy++)
                for (int sx = 0; sx < scale; sx++)
                {
                    int inside = 0;
                    for (int qy = 0; qy < Samples; qy++)
                    for (int qx = 0; qx < Samples; qx++)
                        if (Covers((Area)a, (sx + (qx + 0.5) / Samples) / scale, (sy + (qy + 0.5) / Samples) / scale)) inside++;
                    t[sx, sy] = inside / (double)(Samples * Samples);
                }
                tables[a] = t;
            }
            return WeightCache[scale] = tables;
        }
    }

    private static readonly double[][][,] WeightCache = new double[MaxScale + 1][][,];

    /// <summary>Whether the point (u, v) of the pixel's square is in the area. The edge enters the pixel at the middle
    /// of its right side, its bottom side, or both, and leaves toward the neighbour the line runs to.</summary>
    private static bool Covers(Area area, double u, double v) => area switch
    {
        // Outside the circle the pixel's middle half fills: the corner's tip.
        Area.Corner => u > 0.5 && v > 0.5 && (u - 0.5) * (u - 0.5) + (v - 0.5) * (v - 0.5) > 0.25,
        Area.Diagonal => u + v > 1.5,             // (1, ½) to (½, 1)
        Area.Shallow => v + 0.5 * u > 1,          // (0, 1) to (1, ½): the line goes on through the left neighbour
        Area.Steep => u + 0.5 * v > 1,            // (1, 0) to (½, 1): through the one above
        Area.ShallowAndSteep => v + 0.5 * u > 1 || u + 0.5 * v > 1,
        _ => false,
    };

    // --- Colours ---------------------------------------------------------------------------------------------------

    private static uint At(uint[] p, int w, int h, int x, int y) =>
        p[Math.Clamp(y, 0, h - 1) * w + Math.Clamp(x, 0, w - 1)];

    private static bool Same(uint a, uint b) => Distance(a, b) < EqualTolerance;

    /// <summary>How far apart two colours are, 0–255ish: the Y'CbCr distance (BT.2020 weights) of what both show, plus
    /// how differently they cover.</summary>
    private static double Distance(uint a, uint b)
    {
        if (a == b) return 0;
        int aa = (int)(a >> 24), ab = (int)(b >> 24);
        if (aa == 0 && ab == 0) return 0;
        if (aa == 0 || ab == 0) return 255;
        const double Kb = 0.0593, Kr = 0.2627;
        double dr = (int)((a >> 16) & 0xFF) - (int)((b >> 16) & 0xFF);
        double dg = (int)((a >> 8) & 0xFF) - (int)((b >> 8) & 0xFF);
        double db = (int)(a & 0xFF) - (int)(b & 0xFF);
        double y = Kr * dr + (1 - Kr - Kb) * dg + Kb * db;
        double cb = 0.5 / (1 - Kb) * (db - y), cr = 0.5 / (1 - Kr) * (dr - y);
        double colour = Math.Sqrt(y * y + cb * cb + cr * cr);
        return Math.Min(aa, ab) / 255.0 * colour + Math.Abs(aa - ab);
    }

    private static void SetPremultiplied(Span<double> block, int i, uint c)
    {
        double a = (c >> 24) / 255.0;
        block[i * 4] = ((c >> 16) & 0xFF) * a;
        block[i * 4 + 1] = ((c >> 8) & 0xFF) * a;
        block[i * 4 + 2] = (c & 0xFF) * a;
        block[i * 4 + 3] = a;
    }

    private static void BlendInto(Span<double> block, int i, uint c, double weight)
    {
        double a = (c >> 24) / 255.0;
        block[i * 4] += (((c >> 16) & 0xFF) * a - block[i * 4]) * weight;
        block[i * 4 + 1] += (((c >> 8) & 0xFF) * a - block[i * 4 + 1]) * weight;
        block[i * 4 + 2] += ((c & 0xFF) * a - block[i * 4 + 2]) * weight;
        block[i * 4 + 3] += (a - block[i * 4 + 3]) * weight;
    }

    private static uint Unpremultiply(Span<double> block, int i)
    {
        double a = block[i * 4 + 3];
        if (a <= 0.5 / 255) return 0;
        static uint Channel(double v) => (uint)Math.Clamp((int)Math.Round(v), 0, 255);
        return (Channel(a * 255) << 24) | (Channel(block[i * 4] / a) << 16) | (Channel(block[i * 4 + 1] / a) << 8) | Channel(block[i * 4 + 2] / a);
    }
}
