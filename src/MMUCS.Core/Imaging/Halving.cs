using System;

namespace MMUCS.Core.Imaging;

/// <summary>
/// Pictures halved as mipmaps are made: the game view's smaller hi-res cels (<c>HiResImages</c>) and a mod copied at a lower
/// scale (<see cref="ModPacker.RescaleMod"/>) halve the same way.
/// </summary>
public static class Halving
{
    /// <summary>
    /// <paramref name="from"/> (<paramref name="width"/>×<paramref name="height"/>, BGRA unpremultiplied) halved into
    /// <paramref name="to"/> (half as wide and high, rounded up): each pixel the average of the 2×2 under it, their colours
    /// weighted by their alpha, as mipmaps are made. Skia's ScalePixels, which this took the place of, averages unpremultiplied
    /// colours as they are, so the colour kept in a see-through pixel (an upscale's leftovers) bled into the edge beside it.
    /// </summary>
    public static void Halve(ReadOnlySpan<uint> from, int width, int height, Span<uint> to)
    {
        int tw = (width + 1) / 2, th = (height + 1) / 2;
        for (int y = 0; y < th; y++)
        {
            int r0 = 2 * y * width, r1 = Math.Min(2 * y + 1, height - 1) * width;
            for (int x = 0; x < tw; x++)
            {
                int x0 = 2 * x, x1 = Math.Min(x0 + 1, width - 1);
                uint p0 = from[r0 + x0], p1 = from[r0 + x1], p2 = from[r1 + x0], p3 = from[r1 + x1];
                uint a0 = p0 >> 24, a1 = p1 >> 24, a2 = p2 >> 24, a3 = p3 >> 24, alpha = a0 + a1 + a2 + a3;
                to[y * tw + x] = alpha == 0 ? 0 : (alpha + 2) / 4 << 24 | Channel(16) << 16 | Channel(8) << 8 | Channel(0);

                uint Channel(int shift) =>
                    (((p0 >> shift) & 0xFF) * a0 + ((p1 >> shift) & 0xFF) * a1 + ((p2 >> shift) & 0xFF) * a2 + ((p3 >> shift) & 0xFF) * a3 + alpha / 2) / alpha;
            }
        }
    }
}
