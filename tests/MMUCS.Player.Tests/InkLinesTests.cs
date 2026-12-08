using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Vector;
using MMUCS.Core.Scumm;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// Ink lines (<see cref="InkLines"/>): a cel's dark lines thinned to their middles, broken ones joined, smoothed and drawn as
/// strokes; and the work cache that keeps upscaled pictures and traces between runs (<see cref="WorkCache"/>, <see cref="TraceCache"/>).
/// </summary>
public class InkLinesTests
{
    private static (byte[] Pixels, bool[] Ink) Canvas(int w, int h, Action<Action<int, int>> draw)
    {
        var pixels = new byte[w * h];
        var ink = new bool[w * h];
        draw((x, y) => { pixels[y * w + x] = 9; ink[y * w + x] = true; });
        return (pixels, ink);
    }

    [Theory]
    [InlineData(2.0, 1)]
    [InlineData(0.0, 2)]
    public void A_line_broken_by_a_small_gap_is_joined_into_one_stroke_of_the_ink_s_width(double join, int strokes)
    {
        // At 4× a game pixel: a line 4 pixels thick along y 18–21, broken at x 40–45 (1.5 game pixels).
        const int W = 90, H = 40;
        var (pixels, ink) = Canvas(W, H, set =>
        {
            for (int x = 4; x < 86; x++)
                if (x is < 40 or >= 46)
                    for (int y = 18; y < 22; y++) set(x, y);
        });
        var found = InkLines.Find(pixels, W, H, ink, 4, join, 0.3);
        Assert.Equal(strokes, found.Count);
        Assert.All(found, s => Assert.Equal(9, s.Index));
        Assert.All(found, s => Assert.All(s.Points, p => Assert.InRange(p.Y, 19, 21)));
        // Its width is the ink's, give or take a pixel.
        Assert.All(found, s => Assert.InRange(s.Widths.Average(), 3, 5.5));
        if (strokes == 1) Assert.True(found[0].Points.Max(p => p.X) - found[0].Points.Min(p => p.X) > 70);
    }

    [Fact]
    public void A_ring_of_ink_is_one_closed_stroke_drawn_as_a_ring()
    {
        const int W = 60, H = 60;
        var (pixels, ink) = Canvas(W, H, set =>
        {
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    double d = Math.Sqrt((x + 0.5 - 30) * (x + 0.5 - 30) + (y + 0.5 - 30) * (y + 0.5 - 30));
                    if (d is >= 18 and < 22) set(x, y);
                }
        });
        var found = InkLines.Find(pixels, W, H, ink, 4, 2, 0.3);
        var ring = Assert.Single(found);
        Assert.True(ring.Closed);
        Assert.All(ring.Points, p => Assert.InRange(Math.Sqrt((p.X - 30) * (p.X - 30) + (p.Y - 30) * (p.Y - 30)), 18.5, 21.5));
        // Filled as a ring: the middle and the outside empty, the ink covered.
        var svg = new SvgCel(0, 0, W, H, InkLines.Fills(found, _ => 0));
        var back = svg.Rasterize(_ => 1, 0);
        Assert.Equal(0, back[30 * W + 30]);
        Assert.Equal(0, back[2 * W + 2]);
        int covered = 0, inked = 0;
        for (int i = 0; i < ink.Length; i++)
            if (ink[i]) { inked++; if (back[i] == 1) covered++; }
        Assert.True(covered > inked * 0.9, $"{covered} of {inked} ink pixels covered");
    }

    [Fact]
    public void A_dark_area_wider_than_a_line_stays_a_fill_and_the_line_out_of_it_stays_ink()
    {
        // A 30×30 block and a line 4 pixels thick running out of it to the right.
        const int W = 100, H = 40;
        var (_, ink) = Canvas(W, H, set =>
        {
            for (int y = 5; y < 35; y++) for (int x = 5; x < 35; x++) set(x, y);
            for (int y = 18; y < 22; y++) for (int x = 35; x < 95; x++) set(x, y);
        });
        var lines = InkLines.Thin(ink, W, H, 10);
        Assert.False(lines[20 * W + 20]);
        Assert.False(lines[6 * W + 6]);
        Assert.True(lines[20 * W + 70]);
    }

    [Fact]
    public void An_upscaled_cel_traced_with_ink_lines_draws_its_ink_as_strokes_over_colours_that_meet_under_them()
    {
        // A game cel 12×12: colour 5 (light) inside an outline of 9 (black) a pixel wide; 0 see-through. Its picture at 4×.
        const int G = 12, S = 4;
        var game = new IndexedSurface { Width = G, Height = G, Pitch = G, Pixels = new byte[G * G] };
        for (int y = 1; y < 11; y++)
            for (int x = 1; x < 11; x++) game.Pixels[y * G + x] = (byte)(x is 1 or 10 || y is 1 or 10 ? 9 : 5);
        uint Rgb(byte v) => v == 9 ? 0x101010u : 0xF0D0B0u;
        var picture = new uint[G * S * G * S];
        for (int y = 0; y < G * S; y++)
            for (int x = 0; x < G * S; x++)
                if (game.Pixels[y / S * G + x / S] is var v && v != 0) picture[y * G * S + x] = 0xFF000000u | Rgb(v);
        var svg = CelTracer.TraceUpscaled(picture, G * S, G * S, S, game, 0, _ => false, Rgb, new CelTracer.Options(Ink: true));
        var last = svg.Fills[^1];
        Assert.Equal(9, last.Index);
        Assert.Contains(svg.Fills, f => f.Index == 5);
        // Back at the game's size, the outline is ink and the middle colour 5.
        var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, 0);
        Assert.Equal(5, back[6 * G + 6]);
        int outline = 0, ink = 0;
        for (int i = 0; i < back.Length; i++)
            if (game.Pixels[i] == 9) { outline++; if (back[i] == 9) ink++; }
        Assert.True(ink > outline * 0.8, $"{ink} of {outline} outline pixels ink");
    }

    [Fact]
    public void A_traced_cel_is_kept_exactly_and_its_shared_clip_stays_shared()
    {
        var clip = new List<SvgCel.Segment>
        {
            new(SvgCel.Op.Move, 0.1, 0.2), new(SvgCel.Op.Line, 5.123456789, 0.2), new(SvgCel.Op.Quad, 5, 5, 0.1, 5), new(SvgCel.Op.Close),
        };
        var svg = new SvgCel(0, 0, 6, 6,
        [
            new SvgCel.Fill([new(SvgCel.Op.Move, 1, 1), new(SvgCel.Op.Cubic, 1, 2, 3, 4, 5.000001, 1.333333333), new(SvgCel.Op.Close)], 7, false, 0x123456, true, clip),
            new SvgCel.Fill([new(SvgCel.Op.Move, 2, 2), new(SvgCel.Op.Line, 3, 3), new(SvgCel.Op.Close)], -1, true, 0, false, clip),
            new SvgCel.Fill([new(SvgCel.Op.Move, 0, 0), new(SvgCel.Op.Line, 1, 0), new(SvgCel.Op.Line, 1, 1), new(SvgCel.Op.Close)], 3, false, 0xABCDEF, false),
        ]);
        using var stream = new MemoryStream();
        TraceCache.Write(stream, svg);
        stream.Position = 0;
        var back = TraceCache.Read(stream);
        Assert.Equal((svg.X, svg.Y, svg.Width, svg.Height), (back.X, back.Y, back.Width, back.Height));
        Assert.Equal(svg.Fills.Count, back.Fills.Count);
        for (int i = 0; i < svg.Fills.Count; i++)
        {
            var (a, b) = (svg.Fills[i], back.Fills[i]);
            Assert.Equal((a.Index, a.Shadow, a.Rgb, a.EvenOdd), (b.Index, b.Shadow, b.Rgb, b.EvenOdd));
            Assert.Equal(a.Path, b.Path);
            Assert.Equal(a.Clip == null, b.Clip == null);
            if (a.Clip != null) Assert.Equal(a.Clip, b.Clip);
        }
        Assert.Same(back.Fills[0].Clip, back.Fills[1].Clip);
    }

    [Fact]
    public void The_work_cache_names_work_by_what_it_s_made_from_and_keeps_it_between_runs()
    {
        string Key(uint first) { using var h = new WorkCache.Hasher(); return h.Add("test").Add(4).Add([first, 2u, 3u]).Finish(); }
        string key = Key(1);
        Assert.Equal(key, Key(1));
        Assert.NotEqual(key, Key(9));
        Assert.Equal(32, key.Length);
        if (WorkCache.Root == null) return;
        string kind = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Assert.Null(WorkCache.Find(kind, key, ".bin"));
            WorkCache.Save(kind, key, ".bin", s => s.Write([1, 2, 3]));
            var file = WorkCache.Find(kind, key, ".bin");
            Assert.NotNull(file);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(file));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file), "*.part"));
        }
        finally
        {
            string dir = Path.Combine(WorkCache.Root, kind);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
