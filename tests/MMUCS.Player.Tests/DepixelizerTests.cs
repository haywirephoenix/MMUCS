using MMUCS.Core.Imaging.Upscaling;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// <see cref="Depixelizer"/>: Kopf and Lischinski's depixelizing, written for MMUCS. It keeps the picture's own colours,
/// keeps a one-pixel diagonal line joined, rounds a lone pixel, and smooths a staircase.
/// </summary>
public class DepixelizerTests
{
    private const uint K = 0xFF000000, Wh = 0xFFFFFFFF;

    private static uint[] Picture(params string[] rows)
    {
        int w = rows[0].Length;
        var argb = new uint[w * rows.Length];
        for (int y = 0; y < rows.Length; y++)
            for (int x = 0; x < w; x++)
                argb[y * w + x] = rows[y][x] switch { '#' => K, '.' => Wh, _ => 0 };
        return argb;
    }

    private static uint[] Repeat(uint[] argb, int w, int h, int s)
    {
        var big = new uint[w * s * h * s];
        for (int y = 0; y < h * s; y++)
            for (int x = 0; x < w * s; x++)
                big[y * w * s + x] = argb[y / s * w + x / s];
        return big;
    }

    /// <summary>Whether the <paramref name="colour"/> pixels of a picture are one 4-joined piece.</summary>
    private static bool OnePiece(uint[] big, int w, int h, uint colour)
    {
        int start = Array.IndexOf(big, colour);
        if (start < 0) return false;
        var seen = new bool[big.Length];
        var stack = new Stack<int>();
        stack.Push(start);
        seen[start] = true;
        int count = 0;
        while (stack.Count > 0)
        {
            int p = stack.Pop();
            count++;
            int x = p % w, y = p / w;
            foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
            {
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                int q = ny * w + nx;
                if (seen[q] || big[q] != colour) continue;
                seen[q] = true;
                stack.Push(q);
            }
        }
        return count == big.Count(c => c == colour);
    }

    [Fact]
    public void A_one_pixel_diagonal_line_stays_one_joined_line()
    {
        var argb = Picture(
            "......",
            ".#....",
            "..#...",
            "...#..",
            "....#.",
            "......");
        const int S = 6;
        var big = Depixelizer.Scale(argb, 6, 6, S);
        Assert.True(OnePiece(big, 36, 36, K), "the line broke");
        // Nearest neighbour leaves it touching only at corners: not one 4-joined piece.
        Assert.False(OnePiece(Repeat(argb, 6, 6, S), 36, 36, K));
    }

    [Fact]
    public void A_lone_pixel_is_rounded_and_keeps_about_its_area()
    {
        var argb = Picture(
            ".....",
            ".....",
            "..#..",
            ".....",
            ".....");
        const int S = 8;
        var big = Depixelizer.Scale(argb, 5, 5, S);
        int dark = big.Count(c => c == K);
        // Not the square: its corners cut.
        Assert.Equal(K, big[20 * 40 + 20]);
        Assert.Equal(Wh, big[16 * 40 + 16]);
        Assert.InRange(dark, S * S * 0.6, S * S * 1.1);
    }

    [Fact]
    public void A_staircase_is_smoothed_and_only_the_picture_s_colours_come_out()
    {
        var argb = Picture(
            "........",
            "##......",
            "####....",
            "######..",
            "########",
            "########");
        const int S = 4;
        var big = Depixelizer.Scale(argb, 8, 6, S);
        Assert.All(big, c => Assert.True(c == K || c == Wh));
        Assert.NotEqual(Repeat(argb, 8, 6, S), big);
        // A solid area's inside is untouched.
        Assert.Equal(K, big[(5 * S + 2) * 32 + 3 * S]);
    }

    [Fact]
    public void See_through_stays_see_through_and_a_silhouette_is_smoothed_too()
    {
        var argb = Picture(
            "    ",
            " ## ",
            " ## ",
            "    ");
        var big = Depixelizer.Scale(argb, 4, 4, 8);
        Assert.Equal(0u, big[0]);
        Assert.Equal(K, big[16 * 32 + 16]);
        // The square's corner rounded off.
        Assert.Equal(0u, big[8 * 32 + 8]);
    }
}
