using MMUCS.Core.Imaging.Vector;
using MMUCS.Core.Scumm;
using Xunit;
using Xunit.Abstractions;

namespace MMUCS.Player.Tests;

/// <summary>
/// Line art (<see cref="LineArt"/>, <see cref="CelTracer.Options.LineArt"/>): a cel's dark lines traced from its own pixels
/// as centrelines drawn at one width, the colours meeting under them. The drawing here is in the style it's for: solid
/// colours, lines a pixel wide, one-pixel pupils.
/// </summary>
public class LineArtTests(ITestOutputHelper output)
{
    private const byte Clear = 0, Ink = 1, Skin = 2, White = 3, Shirt = 4;

    private static uint Rgb(byte v) => v switch { Ink => 0x101010, Skin => 0xF0C090, White => 0xFFFFFF, Shirt => 0x3060C0, _ => 0xFF00FF };

    /// <summary>A head and a body, each a fill with a one-pixel black outline; two eyes with one-pixel pupils, a mouth and a diagonal crease.</summary>
    private static IndexedSurface Drawing(int shift = 0)
    {
        const int W = 41, H = 60;
        var p = new byte[W * H];
        void Set(int x, int y, byte v) { if (x + shift >= 0 && x + shift < W && y >= 0 && y < H) p[y * W + x + shift] = v; }
        byte Get(int x, int y) => x + shift < 0 || x + shift >= W || y < 0 || y >= H ? Clear : p[y * W + x + shift];
        // Filled shapes, then every pixel of one beside the outside (4-joined) made ink.
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W - 1; x++)
            {
                double dx = x + 0.5 - 20, dy = y + 0.5 - 17;
                if (dx * dx + dy * dy <= 14 * 14) Set(x, y, Skin);
                if (x >= 9 && x <= 30 && y >= 32 && y <= 58) Set(x, y, Shirt);
            }
        var edge = new List<(int, int)>();
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W - 1; x++)
                if (Get(x, y) != Clear && (Get(x - 1, y) == Clear || Get(x + 1, y) == Clear || Get(x, y - 1) == Clear || Get(x, y + 1) == Clear)) edge.Add((x, y));
        foreach (var (x, y) in edge) Set(x, y, Ink);
        // Where head meets body: a line across.
        for (int x = 9; x <= 30; x++) Set(x, 32, Ink);
        // Eyes: 5×5 whites, each with a one-pixel pupil.
        foreach (int ex in new[] { 13, 23 })
        {
            for (int y = 12; y < 17; y++) for (int x = ex; x < ex + 5; x++) Set(x, y, White);
            Set(ex + 2, 14, Ink);
        }
        // A mouth, and a diagonal crease down the shirt (8-joined steps).
        for (int x = 15; x <= 25; x++) Set(x, 23, Ink);
        for (int k = 0; k <= 16; k++) Set(12 + k, 36 + k, Ink);
        return new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = p };
    }

    private static List<double> RenderedWidths(SvgCel svg, IndexedSurface cel)
    {
        const int N = 8;
        var samples = svg.Rasterize(i => (byte)svg.Fills[i].Index, Clear, N);
        var mask = samples.Select(v => v == Ink).ToArray();
        return LineArt.MeasureWidths(mask, cel.Width * N, cel.Height * N, N, 2.5);
    }

    private static List<double> GameWidths(IndexedSurface cel)
    {
        const int N = 8;
        int w = cel.Width * N, h = cel.Height * N;
        var mask = new bool[w * h];
        for (int i = 0; i < mask.Length; i++) mask[i] = cel.Pixels[i / w / N * cel.Pitch + i % w / N] == Ink;
        return LineArt.MeasureWidths(mask, w, h, N, 2.5);
    }

    [Fact]
    public void A_one_pixel_drawing_is_drawn_at_one_width_steadier_than_its_pixels()
    {
        var cel = Drawing();
        var art = LineArt.Find(cel, Clear, _ => false, Rgb, new CelTracer.Options(LineArt: true));
        Assert.InRange(art.Width, 0.875, 1.125);
        var svg = CelTracer.TraceLineArt(cel, Clear, _ => false, Rgb);
        var (median, quartiles, spread) = LineArt.Spread(RenderedWidths(svg, cel));
        var (gameMedian, gameQuartiles, gameSpread) = LineArt.Spread(GameWidths(cel));
        output.WriteLine($"line art {median:0.00} px, quartiles {quartiles:0.00} apart, deciles {spread:0.00}; the pixels {gameMedian:0.00}, {gameQuartiles:0.00}, {gameSpread:0.00}");
        Assert.InRange(median, 0.85, 1.15);
        Assert.True(spread <= 0.25, $"line widths spread {spread:0.00}");
        Assert.True(spread < gameSpread, $"line art {spread:0.00} against the pixels' {gameSpread:0.00}");
        // The old outline ring isn't drawn with it.
        Assert.DoesNotContain(svg.Fills, f => f.EvenOdd);
    }

    [Fact]
    public void A_one_pixel_pupil_stays_a_dot_in_its_white()
    {
        var cel = Drawing();
        var svg = CelTracer.TraceLineArt(cel, Clear, _ => false, Rgb);
        var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, Clear);
        int W = cel.Width;
        foreach (int px in new[] { 15, 25 })
        {
            Assert.Equal(Ink, back[14 * W + px]);
            foreach (var (dx, dy) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
                Assert.Equal(White, back[(14 + dy) * W + px + dx]);
        }
    }

    [Fact]
    public void The_fills_meet_the_lines_with_no_gap_and_come_back_to_the_drawing()
    {
        var cel = Drawing();
        var svg = CelTracer.TraceLineArt(cel, Clear, _ => false, Rgb);
        const int N = 8;
        int w = cel.Width, h = cel.Height;
        var samples = svg.Rasterize(i => (byte)svg.Fills[i].Index, Clear, N);
        // Inside the silhouette (a pixel and all round it opaque) nothing is left uncovered.
        int holes = 0;
        for (int y = 1; y + 1 < h; y++)
            for (int x = 1; x + 1 < w; x++)
            {
                bool inside = true;
                for (int dy = -1; dy <= 1 && inside; dy++)
                    for (int dx = -1; dx <= 1 && inside; dx++) inside = cel.Pixels[(y + dy) * w + x + dx] != Clear;
                if (!inside) continue;
                for (int sy = 0; sy < N; sy++)
                    for (int sx = 0; sx < N; sx++)
                        if (samples[(y * N + sy) * w * N + x * N + sx] == Clear) holes++;
            }
        Assert.Equal(0, holes);
        // Back at game size nearly every pixel is the drawing's (a 1-pixel pen redrawn smooth moves a few steps' pixels).
        var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, Clear);
        int differ = 0, opaque = 0;
        for (int i = 0; i < back.Length; i++)
        {
            if (cel.Pixels[i] != Clear) opaque++;
            if (back[i] != cel.Pixels[i]) differ++;
        }
        output.WriteLine($"{differ} of {opaque} pixels differ");
        Assert.True(differ <= opaque * 0.05, $"{differ} of {opaque} pixels differ");
    }

    [Fact]
    public void The_drawing_moved_a_pixel_comes_out_the_same()
    {
        var a = Drawing();
        var b = Drawing(shift: 1);
        var options = new CelTracer.Options(LineArt: true);
        var artA = LineArt.Find(a, Clear, _ => false, Rgb, options);
        var artB = LineArt.Find(b, Clear, _ => false, Rgb, options);
        Assert.Equal(artA.Width, artB.Width);
        Assert.Equal(artA.Lines.Count, artB.Lines.Count);
        // Every line's points, moved back a pixel, where the other's are.
        var pointsA = artA.Lines.SelectMany(l => l.Points).Select(p => (Math.Round(p.X, 3), Math.Round(p.Y, 3))).OrderBy(p => p).ToList();
        var pointsB = artB.Lines.SelectMany(l => l.Points).Select(p => (Math.Round(p.X - 1, 3), Math.Round(p.Y, 3))).OrderBy(p => p).ToList();
        Assert.Equal(pointsA, pointsB);
    }

    [Fact]
    public void A_ramp_between_ink_and_a_fill_is_read_as_its_share_of_ink()
    {
        // Black, a colour half way to skin, skin.
        static uint Colour(byte v) => v switch { 1 => 0x000000, 2 => 0xF0C090, 5 => 0x786048, _ => 0 };
        var pixels = new byte[] { 1, 5, 2 };
        var share = LineArt.InkShare(pixels, 3, 1, 0, _ => false, Colour, [1], 10);
        Assert.Equal(1, share[0]);
        Assert.InRange(share[1], 0.4, 0.6);
        Assert.Equal(0, share[2]);
    }

    [Fact]
    public void With_the_outline_a_shape_with_no_dark_edge_gets_a_line_all_round_in_its_own_colour()
    {
        // A blue disc with no outline: line art alone finds no line; with the outline, its edge is one closed line.
        const int W = 30;
        var cel = new IndexedSurface { Width = W, Height = W, Pitch = W, Pixels = new byte[W * W] };
        for (int y = 0; y < W; y++)
            for (int x = 0; x < W; x++)
                if ((x + 0.5 - 15) * (x + 0.5 - 15) + (y + 0.5 - 15) * (y + 0.5 - 15) <= 11 * 11) cel.Pixels[y * W + x] = Shirt;
        Assert.Empty(LineArt.Find(cel, Clear, _ => false, Rgb, new CelTracer.Options(LineArt: true)).Lines);
        var art = LineArt.Find(cel, Clear, _ => false, Rgb, new CelTracer.Options(LineArt: true, Outline: true));
        var ring = Assert.Single(art.Lines);
        Assert.True(ring.Closed);
        Assert.Equal(Shirt, ring.Index);
        // Its middle runs half a pixel in from the pixels' edge, all round.
        Assert.All(ring.Points, p => Assert.InRange(Math.Sqrt((p.X - 15) * (p.X - 15) + (p.Y - 15) * (p.Y - 15)), 9.6, 11.2));
    }

    [Fact]
    public void Line_art_is_an_option_of_its_own_and_the_old_trace_is_unchanged_without_it()
    {
        var plain = new CelTracer.Options();
        Assert.False(plain.LineArt);
        Assert.NotEqual(plain.Key, (plain with { LineArt = true }).Key);
        Assert.NotEqual((plain with { LineArt = true }).Key, (plain with { LineArt = true, LineWidth = 1.5 }).Key);
        var cel = Drawing();
        // Without it, the ink stays the pixels' own fills; with it, the lines are strokes over the colours.
        var old = CelTracer.Trace(cel, Clear, _ => false, Rgb);
        var art = CelTracer.TraceLineArt(cel, Clear, _ => false, Rgb, new CelTracer.Options(LineWidth: 1.5));
        Assert.Equal(Ink, art.Fills[^1].Index);
        var (median, _, _) = LineArt.Spread(RenderedWidths(art, cel));
        Assert.InRange(median, 1.35, 1.65);
        Assert.NotEmpty(old.Fills);
    }
}
