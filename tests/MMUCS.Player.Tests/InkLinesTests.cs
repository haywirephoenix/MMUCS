using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Coverage_puts_an_edge_where_its_anti_aliasing_says_between_the_pixels(bool mixed)
    {
        // Rows of A A M B B B: M a quarter of the way from A to B (or plain A), so the edge sits a third of the way from
        // M's middle to B's (x ≈ 2.83 game pixels) rather than at M's far side (x = 3).
        const uint A = 0xFF000000, B = 0xFFFFFFFF, M = 0xFF404040;
        const int W = 6, H = 6, S = 4;
        var argb = new uint[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++) argb[y * W + x] = x < 2 ? A : x == 2 ? (mixed ? M : A) : B;
        var big = CoverageUpscaler.Upscale(argb, W, H, S);
        uint At(double gx, int gy) => big[(gy * S + 1) * W * S + (int)(gx * S)];
        Assert.DoesNotContain(M, big);
        Assert.Equal(A, At(2.6, 3));
        Assert.Equal(B, At(3.1, 3));
        Assert.Equal(mixed ? B : A, At(2.9, 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sub_pixel_edges_put_a_ramp_s_edge_part_way_across_it_and_leave_its_colour_out(bool contour)
    {
        // Columns 1 1 2 3 3 3 3 3 in a see-through border: 2 is a quarter of the way from 1 (black) to 3 (white), so its
        // edge sits at x ≈ 2.83.
        const int W = 10, H = 8;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H] };
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                cel.Pixels[y * W + x] = (byte)(x == 0 || y == 0 || x == W - 1 || y == H - 1 ? 0 : x < 3 ? 1 : x == 3 ? 2 : 3);
        uint Rgb(byte v) => v switch { 1 => 0x000000u, 2 => 0x404040u, _ => 0xFFFFFFu };
        var svg = CelTracer.Trace(cel, 0, _ => false, Rgb, new CelTracer.Options(Contour: contour));
        const int N = 20;
        var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, 0, N);
        byte At(double x) => back[(4 * N + N / 2) * W * N + (int)(x * N)];
        if (contour)
        {
            Assert.DoesNotContain(svg.Fills, f => f.Index == 2);
            Assert.Equal(1, At(3.7));
            Assert.Equal(3, At(3.95));
        }
        else
        {
            Assert.Equal(2, At(3.7));
            Assert.Equal(2, At(3.95));
        }
    }

    [Fact]
    public void Smoothing_turns_a_staircase_edge_into_a_straight_one()
    {
        // 1 left of a staircase at a slope of a pixel across every three down, 3 right of it, in a see-through border.
        const int W = 20, H = 32;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H] };
        for (int y = 1; y < H - 1; y++)
            for (int x = 1; x < W - 1; x++) cel.Pixels[y * W + x] = (byte)(x < 4 + y / 3 ? 1 : 3);
        uint Rgb(byte v) => v == 1 ? 0x000000u : 0xFFFFFFu;
        // How far the edge strays from the straight line through it, rows 6–25, at 8 samples a pixel (scanned from x = 3, inside 1).
        double Stray(double smooth)
        {
            var svg = CelTracer.Trace(cel, 0, _ => false, Rgb, new CelTracer.Options(Tolerance: 0.2, Smooth: smooth));
            const int N = 8;
            var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, 0, N);
            var xs = new List<(double Y, double X)>();
            for (int sy = 6 * N; sy < 26 * N; sy++)
            {
                int sx = 3 * N;
                while (sx < (W - 1) * N && back[sy * W * N + sx] == 1) sx++;
                xs.Add(((sy + 0.5) / N, (double)sx / N));
            }
            double my = xs.Average(p => p.Y), mx = xs.Average(p => p.X);
            double slope = xs.Sum(p => (p.Y - my) * (p.X - mx)) / xs.Sum(p => (p.Y - my) * (p.Y - my));
            return xs.Max(p => Math.Abs(p.X - (mx + slope * (p.Y - my))));
        }
        double plain = Stray(0), smoothed = Stray(1.5);
        Assert.True(smoothed < plain * 0.6, $"strays {smoothed:0.000} smoothed, {plain:0.000} plain");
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

    [Fact]
    public void Colours_either_side_of_a_line_meet_under_its_middle_as_drawn_not_the_ink_s()
    {
        // Colour 1 above, 2 below, an ink band 8 pixels thick (y 10–17) between; the stroke's middle line is drawn at y 12.
        const int W = 40, H = 28;
        var pixels = new byte[W * H];
        var ink = new bool[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                (pixels[i], ink[i]) = y < 10 ? ((byte)1, false) : y < 18 ? ((byte)9, true) : ((byte)2, false);
            }
        var stroke = new InkLines.Stroke([(0.0, 12.5), (40.0, 12.5)], [8.0, 8.0], false, 9);
        var plain = InkLines.Bleed(pixels, W, H, ink);
        var follow = InkLines.BleedTo(pixels, W, H, ink, [stroke]);
        int Edge(byte[] p) => Enumerable.Range(0, H).First(y => p[y * W + 20] == 2);
        Assert.Equal(14, Edge(plain));
        Assert.InRange(Edge(follow), 12, 13);
        Assert.DoesNotContain((byte)9, follow);
    }

    [Fact]
    public void By_thickness_every_colour_s_thin_strands_are_ink_and_its_areas_are_fills()
    {
        // At 4×: a wide area of colour 3 with a 4-pixel strand of colour 5 (light) across it, and a wide area of 5.
        const int W = 60, H = 60;
        var pixels = new byte[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                pixels[y * W + x] = y is >= 20 and < 24 ? (byte)5 : x >= 40 && y >= 30 ? (byte)5 : (byte)3;
        var surface = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = pixels, TransparentIndex = 0 };
        var options = new CelTracer.Options(Ink: true, InkByWidth: true);
        var reading = new CelTracer.Reading(surface, W, H, 4, options);
        var ink = CelTracer.InkMask(reading, 0, _ => false, v => v == 5 ? 0xF0F0F0u : 0x202020u);
        Assert.True(ink[22 * W + 10]);
        Assert.False(ink[45 * W + 50]);
        Assert.False(ink[10 * W + 10]);
        // By darkness, the light strand isn't ink.
        var dark = CelTracer.InkMask(reading with { Options = options with { InkByWidth = false } }, 0, _ => false, v => v == 5 ? 0xF0F0F0u : 0x202020u);
        Assert.False(dark[22 * W + 10]);
    }

    /// <summary>A cel <paramref name="w"/>×<paramref name="h"/> of colour 1, colour 2 where <paramref name="two"/> says, see-through (0) round it.</summary>
    private static IndexedSurface Cel(int w, int h, Func<int, int, bool> two)
    {
        var pixels = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                pixels[y * w + x] = x == 0 || y == 0 || x == w - 1 || y == h - 1 ? (byte)0 : two(x, y) ? (byte)2 : (byte)1;
        return new IndexedSurface { Width = w, Height = h, Pitch = w, Pixels = pixels, TransparentIndex = 0 };
    }

    private static IReadOnlyList<SvgCel.Segment> PathOf(SvgCel svg, int index) => svg.Fills.Single(f => f.Index == index).Path;

    private static List<(double X, double Y)> Anchors(IReadOnlyList<SvgCel.Segment> path) =>
        [.. path.Where(s => s.Op != SvgCel.Op.Close).Select(s => s.Op switch
        {
            SvgCel.Op.Cubic => (s.X3, s.Y3),
            SvgCel.Op.Quad => (s.X2, s.Y2),
            _ => (s.X1, s.Y1),
        })];

    private static SvgCel TraceWith(IndexedSurface cel, double cleanUp) =>
        CelTracer.Trace(cel, 0, _ => false, v => v * 0x404040u, new CelTracer.Options(CleanUp: cleanUp));

    [Fact]
    public void Clean_up_reads_a_staircase_as_the_straight_edge_it_steps_along()
    {
        // Colour 2 under a line falling one pixel every three: a staircase of 1-pixel steps.
        var cel = Cel(64, 30, (x, y) => y > 4 + x / 3);
        int plain = Anchors(PathOf(TraceWith(cel, 0), 2)).Count, clean = Anchors(PathOf(TraceWith(cel, 0.6), 2)).Count;
        Assert.True(clean * 2 <= plain, $"{clean} points cleaned up, {plain} plain");
        Assert.True(clean <= 8, $"{clean} points");
    }

    [Fact]
    public void Clean_up_keeps_a_square_s_corners_sharp()
    {
        var cel = Cel(30, 30, (x, y) => x is >= 10 and < 20 && y is >= 10 and < 20);
        var anchors = Anchors(PathOf(TraceWith(cel, 0.5), 2));
        foreach (var (cx, cy) in new[] { (10.0, 10.0), (20.0, 10.0), (20.0, 20.0), (10.0, 20.0) })
            Assert.Contains(anchors, a => Math.Abs(a.X - cx) < 0.05 && Math.Abs(a.Y - cy) < 0.05);
        Assert.True(anchors.Count <= 6, $"{anchors.Count} points");
    }

    [Fact]
    public void Clean_up_draws_a_disc_as_a_few_curves_that_keep_its_size()
    {
        // As an upscaled picture is traced: at 4× a game pixel, a disc 10 game pixels across.
        var cel = Cel(100, 100, (x, y) => (x + 0.5 - 50) * (x + 0.5 - 50) + (y + 0.5 - 50) * (y + 0.5 - 50) <= 1600);
        var path = CelTracer.Trace(cel, 0, _ => false, v => v * 0x404040u, new CelTracer.Options(CleanUp: 0.5), scale: 4).Fills.Single(f => f.Index == 2).Path;
        Assert.True(path.Count(s => s.Op == SvgCel.Op.Cubic) <= 8, $"{path.Count(s => s.Op == SvgCel.Op.Cubic)} curves");
        Assert.DoesNotContain(path, s => s.Op == SvgCel.Op.Line);
        Assert.All(Anchors(path), a => Assert.InRange(Math.Sqrt((a.X - 50) * (a.X - 50) + (a.Y - 50) * (a.Y - 50)), 38, 42));
    }

    private static byte[] AbsorbedCel(int w, int h, Func<int, int, byte> at, Func<byte, uint> rgb, out SvgCel svg)
    {
        var cel = new IndexedSurface { Width = w, Height = h, Pitch = w, Pixels = new byte[w * h] };
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++) cel.Pixels[y * w + x] = at(x, y);
        svg = CelTracer.Trace(cel, 0, _ => false, rgb, new CelTracer.Options(Absorb: true));
        var drawn = svg;
        return svg.Rasterize(f => (byte)drawn.Fills[f].Index, 0);
    }

    [Fact]
    public void Absorb_splits_an_edge_s_in_between_colours_between_the_colours_either_side_by_which_each_leans_toward()
    {
        // Red | a reddish mix | a bluish mix | blue: the anti-aliased edge a model keeps as a stripe of its own colours.
        const int W = 30, H = 12;
        uint Rgb(byte v) => v switch { 2 => 0xFF0000u, 3 => 0x0000FFu, 4 => 0xBF0040u, _ => 0x4000BFu };
        var pixels = AbsorbedCel(W, H, (x, _) => (byte)(x < 14 ? 2 : x == 14 ? 4 : x == 15 ? 5 : 3), Rgb, out var svg);
        Assert.DoesNotContain(svg.Fills, f => f.Index is 4 or 5);
        for (int y = 1; y < H - 1; y++)
        {
            Assert.Equal(2, pixels[y * W + 14]);
            Assert.Equal(3, pixels[y * W + 15]);
        }
    }

    [Fact]
    public void Absorb_leaves_a_line_in_a_colour_that_s_no_mix_and_a_detail_drawn_inside_one_colour()
    {
        // Yellow over skin with a black line between (black is no mix of them), and a dark brown mark on the skin
        // (a mix of skin and black, but beside skin alone: an eyebrow, not an edge).
        const int W = 30, H = 20;
        uint Rgb(byte v) => v switch { 1 => 0x000000u, 2 => 0xFFBF40u, 3 => 0xFFC8B0u, _ => 0x806458u };
        var pixels = AbsorbedCel(W, H, (x, y) => (byte)(y < 10 ? 2 : y == 10 ? 1 : x is 10 or 11 && y == 15 ? 4 : 3), Rgb, out var svg);
        Assert.Contains(svg.Fills, f => f.Index == 1);
        Assert.Equal(1, pixels[10 * W + 15]);
        Assert.Equal(4, pixels[15 * W + 10]);
        Assert.Equal(4, pixels[15 * W + 11]);
    }

    [Fact]
    public void Details_keep_a_small_shape_true_under_a_clean_up_that_loosens_a_big_one()
    {
        // At 4× a game pixel: a big square and a small disc (an eye, 6 game pixels across), cleaned up hard.
        var cel = Cel(160, 80, (x, y) => x is >= 8 and < 72 && y is >= 8 and < 72
                                         || (x + 0.5 - 120) * (x + 0.5 - 120) + (y + 0.5 - 40) * (y + 0.5 - 40) <= 144);
        SvgCel Traced(double detail) => CelTracer.Trace(cel, 0, _ => false, v => v * 0x404040u,
            new CelTracer.Options(CleanUp: 1.5, DetailSize: detail, DetailKeep: 0.1), scale: 4);
        // How far the disc's drawn edge strays from its circle (sampled along each piece).
        static double Stray(SvgCel svg)
        {
            var pixels = svg.Rasterize(f => (byte)svg.Fills[f].Index, 0, 4);
            int w = svg.PixelWidth * 4;
            double most = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                double x = (i % w + 0.5) / 4, y = (i / w + 0.5) / 4;
                if (x < 90) continue;
                double r = Math.Sqrt((x - 120) * (x - 120) + (y - 40) * (y - 40));
                if ((pixels[i] == 2) != (r <= 12)) most = Math.Max(most, Math.Abs(r - 12));
            }
            return most;
        }
        double plain = Stray(Traced(0)), kept = Stray(Traced(10));
        Assert.True(kept < plain && kept <= 1, $"{kept:0.##} kept, {plain:0.##} plain");
        Assert.Contains(Anchors(PathOf(Traced(10), 2)), a => Math.Abs(a.X - 8) < 0.05 && Math.Abs(a.Y - 8) < 0.05);
    }

    [Fact]
    public void The_outline_is_measured_from_the_edge_and_drawn_as_one_ring_of_that_width_over_the_colours()
    {
        // A square of skin with a black outline 2 pixels wide, but for a gap on its left side where the skin reaches the edge.
        const int W = 40, H = 40;
        uint Rgb(byte v) => v == 1 ? 0x000000u : 0xFFC8B0u;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H] };
        for (int y = 5; y < 35; y++)
            for (int x = 5; x < 35; x++)
                cel.Pixels[y * W + x] = (byte)((x < 7 && y is < 15 or > 25) || x >= 33 || y < 7 || y >= 33 ? 1 : 2);
        var pixels = new byte[W * H];
        Array.Copy(cel.Pixels, pixels, pixels.Length);
        Assert.Equal(2, CelTracer.MeasureOutline(pixels, W, H, v => v != 0, Rgb, 1));
        var svg = CelTracer.Trace(cel, 0, _ => false, Rgb, new CelTracer.Options(Outline: true));
        var drawn = svg.Rasterize(f => (byte)svg.Fills[f].Index, 0);
        // The gap is closed with the measured width, and the skin inside is left as it was.
        Assert.Equal(1, drawn[20 * W + 5]);
        Assert.Equal(1, drawn[20 * W + 6]);
        Assert.Equal(2, drawn[20 * W + 7]);
        Assert.Equal(2, drawn[20 * W + 20]);
        Assert.Contains(svg.Fills, f => f.EvenOdd && f.Index == 1);
    }
}
