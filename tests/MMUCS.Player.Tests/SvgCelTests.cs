using MMUCS.Core;
using MMUCS.Core.Imaging.Vector;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using MMUCS.Runtime;
using MMUCS.Runtime.Scripts;
using SkiaSharp;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// SVG costume cels (<see cref="SvgCel"/>, <see cref="CelTracer"/>, <see cref="SvgCelArt"/>): read in a small subset of SVG,
/// fills naming costume colours, brought down to game pixels for everything but the game view, which fills the paths live
/// in the screen's colours where the game's cel lands, cut by its plane, the shadow in the shadow layer. The game tests
/// need MMUCS_GAME.
/// </summary>
public class SvgCelTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private static readonly Lazy<ScummBlock> Root = new(() => ScummProject.Load(ScummProject.FindRelatedFiles(Game), null));

    [Fact]
    public void Dropping_thin_shadow_leaves_out_a_ring_a_pixel_wide_and_keeps_a_shadow_area()
    {
        // 12×10, 0 see-through: a colour (5) ringed by shadow (7) a pixel wide, a 4×2 shadow area (too thin too),
        // and a 4×3 area, which a 3×3 square covers.
        const int W = 12, H = 10;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H] };
        for (int y = 0; y < 5; y++)
            for (int x = 0; x < 6; x++)
                cel.Pixels[y * W + x] = (byte)(x is 0 or 5 || y is 0 or 4 ? 7 : 5);
        for (int y = 6; y < 9; y++)
            for (int x = 7; x < 11; x++) cel.Pixels[y * W + x] = 7;
        for (int x = 0; x < 4; x++) { cel.Pixels[7 * W + x] = 7; cel.Pixels[8 * W + x] = 7; }
        var dropped = CelTracer.DropThinShadow(cel, 0, v => v == 7);
        Assert.NotSame(cel, dropped);
        Assert.Equal(0, dropped.Pixels[0]);
        Assert.Equal(5, dropped.Pixels[1 * W + 1]);
        Assert.Equal(0, dropped.Pixels[7 * W + 1]);
        Assert.Equal(12, dropped.Pixels.Count(v => v == 7));
        Assert.Equal(7, cel.Pixels[0]);
        // Without thin shadow, the cel itself.
        Assert.Same(dropped, CelTracer.DropThinShadow(dropped, 0, v => v == 7));
        Assert.Equal("merge 4, no thin shadow", new CelTracer.Options(4, DropThinShadow: true).ToString());
    }

    [Fact]
    public void Despeckle_gives_small_patches_of_any_value_the_value_around_them_and_leaves_bigger_ones()
    {
        // 8×8 of 1 with: a lone 2 (a speck), a 2×2 of 3 (bigger than the area), a lone 0 (a hole in the outside's value too).
        const int W = 8;
        var pixels = Enumerable.Repeat((byte)1, W * W).ToArray();
        pixels[1 * W + 1] = 2;
        foreach (int i in new[] { 4 * W + 4, 4 * W + 5, 5 * W + 4, 5 * W + 5 }) pixels[i] = 3;
        pixels[6 * W + 1] = 0;
        var clean = CelTracer.Despeckle(pixels, W, W, 3);
        Assert.Equal(1, clean[1 * W + 1]);
        Assert.Equal(1, clean[6 * W + 1]);
        Assert.Equal(3, clean[4 * W + 4]);
        Assert.Equal(4, clean.Count(v => v == 3));
        // The source is left alone, and an area under 1 changes nothing.
        Assert.Equal(2, pixels[1 * W + 1]);
        Assert.Same(pixels, CelTracer.Despeckle(pixels, W, W, 0));
    }

    [Fact]
    public void The_subset_reads_path_data_classes_and_fills_and_refuses_what_it_does_not_read()
    {
        var svg = SvgCel.Parse("""
            <?xml version="1.0"?>
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 4 2" width="16" height="8">
              <title>t</title>
              <g>
                <path class="p23 extra" fill="#c08040" d="M0 0H2V2H0Z"/>
                <path class="shadow" style="fill:#000;fill-rule:evenodd" d="m2 0 2 0 0 2-2 0z"/>
                <path fill="#fff" d="M0,0 Q1,1 2,0 T4,0 C4 1 3 2 2 2 S0 1 0 0z"/>
                <path fill="none" d="M0 0h1v1z"/>
              </g>
            </svg>
            """);
        Assert.Equal((0, 0, 4, 2, 4, 2), (svg.X, svg.Y, svg.Width, svg.Height, svg.PixelWidth, svg.PixelHeight));
        Assert.Equal(3, svg.Fills.Count);
        Assert.Equal((23, false, 0xc08040u, false), (svg.Fills[0].Index, svg.Fills[0].Shadow, svg.Fills[0].Rgb, svg.Fills[0].EvenOdd));
        Assert.Equal((-1, true, true), (svg.Fills[1].Index, svg.Fills[1].Shadow, svg.Fills[1].EvenOdd));
        Assert.Equal(-1, svg.Fills[2].Index);
        // H/V and relative moves as lines; T and S with their reflected controls.
        Assert.Equal(new SvgCel.Segment(SvgCel.Op.Line, 2, 0), svg.Fills[0].Path[1]);
        Assert.Equal(new SvgCel.Segment(SvgCel.Op.Line, 4, 0), svg.Fills[1].Path[1]);
        Assert.Equal(new SvgCel.Segment(SvgCel.Op.Quad, 3, -1, 4, 0), svg.Fills[2].Path[2]);
        Assert.Equal(new SvgCel.Segment(SvgCel.Op.Cubic, 1, 2, 0, 1, 0, 0), svg.Fills[2].Path[4]);
        // Sampled at pixel centres, the last fill over a pixel wins.
        var pixels = new SvgCel(0, 0, 4, 2, [.. svg.Fills.Take(2)]).Rasterize(i => (byte)(i + 1), 0);
        Assert.Equal([1, 1, 2, 2, 1, 1, 2, 2], pixels);

        foreach (var bad in new[]
        {
            """<svg viewBox="0 0 2 2"><path transform="scale(2)" d="M0 0h1v1z"/></svg>""",
            """<svg viewBox="0 0 2 2"><rect width="1" height="1"/></svg>""",
            """<svg viewBox="0 0 2 2"><path d="M0 0A1 1 0 0 1 1 1z"/></svg>""",
            """<svg><path d="M0 0h1v1z"/></svg>""",
            """<html/>""",
        })
            Assert.Throws<InvalidDataException>(() => SvgCel.Parse(bad));
    }

    [Fact]
    public void A_traced_cel_written_and_read_back_comes_down_to_its_own_pixels_the_outline_colour_as_the_silhouette()
    {
        // Index 5 an outline round a block of 6 with a 7 (a shadow colour here) below; 0 see-through.
        const int W = 12, H = 10;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H] };
        for (int y = 1; y < 7; y++)
            for (int x = 1; x < 11; x++)
                cel.Pixels[y * W + x] = (byte)(x is 1 or 10 || y is 1 or 6 ? 5 : 6);
        for (int x = 2; x < 10; x++) cel.Pixels[8 * W + x] = 7;
        var svg = CelTracer.Trace(cel, 0, v => v == 7, v => v * 0x101010u);
        // The silhouette in the outline colour first, then the inside, then the shadow.
        Assert.Equal([5, 6, 7], svg.Fills.Select(f => f.Index));
        var text = svg.Write(4, f => f.Index == 7);
        Assert.Contains("viewBox=\"0 0 12 10\"", text);
        Assert.Contains("class=\"p7\" fill=\"#000\" fill-opacity=\".4\"", text);
        var back = SvgCel.Parse(text);
        Assert.Equal(cel.Pixels, back.Rasterize(i => (byte)back.Fills[i].Index, 0));
    }

    [Fact]
    public void An_upscaled_cel_is_read_back_in_the_cel_s_own_colours_and_traced_to_a_view_box_in_game_pixels()
    {
        // The same cel as above, each pixel repeated 4×4 (no smoothing) in its colours, the shadow as an export's 40% black.
        const int W = 12, H = 10, S = 4;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H] };
        for (int y = 1; y < 7; y++)
            for (int x = 1; x < 11; x++)
                cel.Pixels[y * W + x] = (byte)(x is 1 or 10 || y is 1 or 6 ? 5 : 6);
        for (int x = 2; x < 10; x++) cel.Pixels[8 * W + x] = 7;
        static uint Rgb(byte v) => v * 0x101010u;
        var big = new uint[W * S * H * S];
        for (int y = 0; y < H * S; y++)
            for (int x = 0; x < W * S; x++)
                big[y * W * S + x] = cel.Pixels[y / S * W + x / S] switch { 0 => 0u, 7 => 0x66000000u, var v => 0xFF000000u | Rgb(v) };
        // A dark blend comes back as the colour the cel has there (only 5 near the corner); a white (no colour of the cel's)
        // where 5 and 6 meet as the nearer of those; a faint pixel as nothing.
        int white = 2 * S * W * S + 2 * S;
        big[0] = 0xFF333333u;
        big[white] = 0xFFFFFFFFu;
        big[2] = 0x40FFFFFFu;
        var read = CelTracer.Quantize(big, W * S, H * S, cel, 0, v => v == 7, Rgb);
        Assert.Equal([5, 0], new[] { read.Pixels[0], read.Pixels[2] });
        Assert.Equal(6, read.Pixels[white]);
        (big[0], big[white], big[2]) = (0, 0xFF000000u | Rgb(6), 0);

        // A soft edge between a line (5, black) and a fill (6) is read as whichever it's mostly made of, not as the ramp colour
        // (4, half way) the cel also has there; a pixel that is the ramp colour, or near it, stays it.
        static uint Ramp(byte v) => v switch { 5 => 0x000000u, 6 => 0xF0C0A0u, _ => 0x786050u };
        var ramp = new IndexedSurface { Width = 3, Height = 1, Pitch = 3, Pixels = [5, 4, 6] };
        uint Mix(double t) => 0xFF000000u | (uint)Math.Round(0xF0 * t) << 16 | (uint)Math.Round(0xC0 * t) << 8 | (uint)Math.Round(0xA0 * t);
        foreach (var (t, want) in new[] { (0.3, 5), (0.5, 4), (0.55, 4), (0.75, 6) })
        {
            var one = CelTracer.Quantize([0, Mix(t), 0], 3, 1, ramp, 0, _ => false, Ramp);
            Assert.True(want == one.Pixels[1], $"a mix {t} of the line and the fill: {one.Pixels[1]}, not {want}");
        }

        var svg = CelTracer.TraceUpscaled(big, W * S, H * S, S, cel, 0, v => v == 7, Rgb);
        Assert.Equal((0.0, 0.0, 12.0, 10.0), (svg.X, svg.Y, svg.Width, svg.Height));
        Assert.Equal([5, 6, 7], svg.Fills.Select(f => f.Index));
        Assert.Equal(cel.Pixels, svg.Rasterize(i => (byte)svg.Fills[i].Index, 0));

        // A looser tolerance (in the picture's pixels) fits fewer sides and still comes down to the same pixels here.
        var loose = CelTracer.TraceUpscaled(big, W * S, H * S, S, cel, 0, v => v == 7, Rgb, new CelTracer.Options(Tolerance: 2));
        Assert.True(loose.Fills.Sum(f => f.Path.Count) <= svg.Fills.Sum(f => f.Path.Count));
        Assert.Equal(cel.Pixels, loose.Rasterize(i => (byte)loose.Fills[i].Index, 0));
        Assert.Equal("exact, tolerance 2", new CelTracer.Options(Tolerance: 2).ToString());

        // Scaled keeps a clip shared between fills shared.
        var clipped = CelTracer.TraceUpscaled(big, W * S, H * S, S, cel, 0, v => v == 7, Rgb, new CelTracer.Options(Clip: true));
        Assert.Equal(cel.Pixels, clipped.Rasterize(i => (byte)clipped.Fills[i].Index, 0));
        var shared = clipped.Fills.Where(f => f.Clip != null).ToList();
        Assert.NotEmpty(shared);
        Assert.All(shared, f => Assert.Same(shared[0].Clip, f.Clip));
    }

    [Fact]
    public void A_clip_path_keeps_the_paths_it_covers_inside_it_and_is_written_back_once()
    {
        var svg = SvgCel.Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 4 2">
              <path class="p1" d="M0 0H4V2H0Z"/>
              <g clip-path="url(#c)">
                <path class="p2" d="M0 0H4V2H0Z"/>
                <path class="p3" style="fill:#fff" d="M3 0H4V1H3Z"/>
              </g>
              <path class="p4" clip-path="url('#c')" d="M0 1H4V2H0Z"/>
              <defs><clipPath id="c"><path d="M0 0H2V2H0Z"/></clipPath></defs>
            </svg>
            """);
        Assert.Null(svg.Fills[0].Clip);
        Assert.NotNull(svg.Fills[1].Clip);
        Assert.Same(svg.Fills[1].Clip, svg.Fills[2].Clip);
        Assert.Same(svg.Fills[1].Clip, svg.Fills[3].Clip);
        // Clipped to the left half: the 3 (right half only) isn't drawn at all, the 4 only bottom left.
        Assert.Equal([2, 2, 1, 1, 4, 4, 1, 1], svg.Rasterize(i => (byte)svg.Fills[i].Index, 0));
        var text = svg.Write(4);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "<clipPath"));
        var back = SvgCel.Parse(text);
        Assert.Equal(svg.Rasterize(i => (byte)svg.Fills[i].Index, 0), back.Rasterize(i => (byte)back.Fills[i].Index, 0));

        foreach (var bad in new[]
        {
            """<svg viewBox="0 0 2 2"><path clip-path="url(#none)" d="M0 0h1v1z"/></svg>""",
            """<svg viewBox="0 0 2 2"><clipPath><path d="M0 0h1v1z"/></clipPath></svg>""",
            """<svg viewBox="0 0 2 2"><clipPath id="c"><path d="M0 0h1v1z"/></clipPath><g clip-path="url(#c)"><path clip-path="url(#c)" d="M0 0h1v1z"/></g></svg>""",
        })
            Assert.Throws<InvalidDataException>(() => SvgCel.Parse(bad));
    }

    [Fact]
    public void Merging_gives_small_patches_the_nearest_colour_of_a_bigger_one_beside_them_and_leaves_outside_and_shadow()
    {
        // A row: 1 1 1 1 | 2 (a speck near 3's colour) | 3 3 3 3 3 | 7 (shadow, a speck) | 0 (outside).
        byte[] row = [1, 1, 1, 1, 2, 3, 3, 3, 3, 3, 7, 0];
        static uint Rgb(byte v) => v switch { 1 => 0x000000u, 2 => 0xE0E0E0u, 3 => 0xFFFFFFu, _ => 0x808080u };
        var merged = CelTracer.Merge(row, row.Length, 1, v => v is not (0 or 7), Rgb, 2);
        Assert.Equal([1, 1, 1, 1, 3, 3, 3, 3, 3, 3, 7, 0], merged);
        // A speck between two big patches nearer the first's colour takes it.
        row[4] = 9;
        Assert.Equal(1, CelTracer.Merge(row, row.Length, 1, v => v is not (0 or 7), v => v == 9 ? 0x101010u : Rgb(v), 2)[4]);
    }

    [Fact]
    public void Traced_with_clip_the_silhouette_is_one_shape_and_the_colours_are_clipped_to_it()
    {
        // An outline (5) with a block of 6 that reaches the right edge of the figure (the outside), and a 7 (shadow).
        const int W = 12, H = 10;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H] };
        for (int y = 1; y < 7; y++)
            for (int x = 1; x < 9; x++)
                cel.Pixels[y * W + x] = (byte)(x == 1 || y is 1 or 6 ? 5 : 6);
        for (int x = 2; x < 9; x++) cel.Pixels[8 * W + x] = 7;
        var svg = CelTracer.Trace(cel, 0, v => v == 7, v => v * 0x101010u, new CelTracer.Options(Clip: true));
        Assert.Equal([5, 6, 7], svg.Fills.Select(f => f.Index));
        Assert.Null(svg.Fills[0].Clip);
        Assert.Same(svg.Fills[0].Path, svg.Fills[1].Clip);
        Assert.Null(svg.Fills[2].Clip);
        // Its pixels come back, the 6 cut at the silhouette's edge.
        var back = SvgCel.Parse(svg.Write(4));
        Assert.Equal(cel.Pixels, back.Rasterize(i => (byte)back.Fills[i].Index, 0));
    }

    /// <summary>
    /// A game folder with a scale-4 mod "Vector" holding <paramref name="number"/>'s cels traced to SVGs by
    /// <see cref="CelTracer"/>, as <c>mprobe trace</c> writes them.
    /// </summary>
    private sealed class Mods : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "mmucs-svg-cels-" + Guid.NewGuid().ToString("N"));
        public readonly ScummBlock Akos;
        public readonly AkosData Game;
        public readonly string Folder;
        public string GameFile => Path.Combine(Dir, "COMI.LA0");

        public Mods(int number, params int[] cels) : this(number, null, cels) { }

        public Mods(int number, CelTracer.Options options, params int[] cels)
        {
            Akos = RoomActors.CostumeBlock(Root.Value, number);
            Game = AkosParser.Parse(Akos);
            Folder = Path.Combine(Dir, "_mods", "Vector", CostumeCelMods.FolderOf(Akos));
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Dir, "_mods", "Vector", "mod.json"), """{ "enabled": true, "scale": 4 }""");
            var akpl = Game.Palette.Span.ToArray();
            foreach (int cel in cels)
            {
                var surface = AkosDecoders.DecodeCel(Game, cel, default);
                var svg = CelTracer.Trace(surface, Game.TransparentIndex, v => IsShadow(v), _ => 0x808080, options);
                File.WriteAllText(Path.Combine(Folder, $"cel_{cel:D3}.svg"), svg.Write(4));
            }
        }

        public bool IsShadow(byte local) => AkosFrames.Global(local, Game.Palette.Span, Game.IsPassthroughPalette) is > 0 and < 8;

        public void Dispose() => Directory.Delete(Dir, true);
    }

    /// <summary>A costume's colours as the screen's: index i in its resolved colour i, times <paramref name="brightness"/>.</summary>
    private static byte[] Screen(AkosData d, double brightness = 1)
    {
        var screen = new byte[256 * 3];
        for (int i = 0; i < 256 && i < d.ResolvedColors.Length; i++)
        {
            var c = d.ResolvedColors[i];
            (screen[i * 3], screen[i * 3 + 1], screen[i * 3 + 2]) =
                ((byte)Math.Round(c.R * 255 * brightness), (byte)Math.Round(c.G * 255 * brightness), (byte)Math.Round(c.B * 255 * brightness));
        }
        return screen;
    }

    [Fact]
    public void An_svg_cel_loads_with_its_drawing_brought_down_to_game_pixels_and_a_png_beside_it_wins()
    {
        if (Game == null) return;
        using var m = new Mods(140, 48);
        var data = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140).Data;
        var cel = data.ModCels[48];
        var game = AkosDecoders.DecodeCel(m.Game, 48, default);
        Assert.NotNull(cel.HiRes.Vector);
        Assert.Equal((0, 0, 4, game.Width, game.Height), (cel.OffsetX, cel.OffsetY, cel.HiRes.Scale, cel.HiRes.Width, cel.HiRes.Height));
        // Brought down it's (nearly) the game's cel, in the costume's own colours: the curves sample a few edge pixels otherwise.
        int same = 0, opaque = 0;
        for (int y = 0; y < game.Height; y++)
            for (int x = 0; x < game.Width; x++)
            {
                byte g = game.Pixels[y * game.Pitch + x];
                if (g == m.Game.TransparentIndex) continue;
                opaque++;
                if (cel.Surface.Pixels[y * cel.Surface.Pitch + x] == g) same++;
                // Shadow pixels are covered too: the SVG draws its own shadow.
                if (cel.Surface.Pixels[y * cel.Surface.Pitch + x] == g) Assert.True(cel.HiResCovers(x, y));
            }
        Assert.True(same > opaque * 0.97, $"{same} of {opaque} pixels come back");

        // A PNG of the cel beside the SVG is drawn instead, and the check says so.
        var rgba = new byte[game.Width * 4 * game.Height * 4 * 4];
        Array.Fill(rgba, (byte)255);
        using (var f = File.Create(Path.Combine(m.Folder, "cel_048.png")))
            MMUCS.Core.Imaging.PngWriter.Write(f, game.Width * 4, game.Height * 4, rgba);
        var both = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140).Data;
        Assert.EndsWith(".png", both.ModCels[48].File);
        Assert.Null(both.ModCels[48].HiRes.Vector);
        var check = ModCheck.Run(Root.Value, m.GameFile).Mods.Single(x => x.Id == "Vector");
        Assert.Contains(check.Lines, l => l.Text.EndsWith("cel_048.svg: the PNG beside it is drawn instead."));
    }

    [Fact]
    public void Mod_check_counts_svg_cels_and_leaves_a_palette_mod_s_svgs_unread()
    {
        if (Game == null) return;
        using var m = new Mods(140, 48, 44);
        var check = ModCheck.Run(Root.Value, m.GameFile).Mods.Single(x => x.Id == "Vector");
        Assert.Contains(check.Lines, l => l.Text == "Replaces 2 costume cels in 1 costume at ×4, as SVGs (drawn over any palette mod's).");
        File.WriteAllText(Path.Combine(m.Dir, "_mods", "Vector", "mod.json"), """{ "enabled": true }""");
        var palette = ModCheck.Run(Root.Value, m.GameFile).Mods.Single(x => x.Id == "Vector");
        Assert.Contains(palette.Lines, l => l.Text.Contains("cel_048.svg: not used: SVG cels are read only in a hi-res mod"));
        Assert.Null(new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140).Data.ModCels);
    }

    /// <summary>Draws a scene of one actor at 4×, over <paramref name="under"/>, the room's plane 1 <paramref name="mask"/>.</summary>
    private static SKBitmap Draw(SceneActor actor, byte[] screen, SKImage mask, SKColor under)
    {
        int w = actor.Image.Width, h = actor.Image.Height;
        var scene = new RoomScene { Width = w, Height = h, ZMasks = mask == null ? [] : [mask], Palette = PaletteImages.Strip(screen), Actors = [actor with { X = 0, Y = 0, ZPlane = mask == null ? 0 : 1 }] };
        var bitmap = new SKBitmap(w * 4, h * 4);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(under);
        canvas.Scale(4);
        scene.Draw(canvas, new SKSamplingOptions(SKFilterMode.Nearest));
        return bitmap;
    }

    /// <summary>
    /// Whether the picture's pixel and those up to 2 away are covered by the plan's art in one colour (the SVG brought down;
    /// its curves stray up to a pixel from the cel's edges, and nothing blends with an edge there).
    /// </summary>
    private static bool Inside(AkosFrames.HiResFrame plan, int x, int y)
    {
        if (x < 2 || y < 2 || x >= plan.Width - 2 || y >= plan.Height - 2) return false;
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                int i = (y + dy) * plan.Width + x + dx;
                if (plan.Base[i * 4 + 3] != 255 || plan.Indices[i] != plan.Indices[y * plan.Width + x]) return false;
            }
        return true;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public void The_game_view_fills_an_svg_cel_where_the_game_s_lands_in_the_screen_s_colours_cut_by_its_plane(int merge, bool clip)
    {
        if (Game == null) return;
        using var m = new Mods(140, new CelTracer.Options(merge, clip), 48);
        var costume = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140);
        var frame = AkosFrames.CelInPlace(costume.Data, 48);
        foreach (var mirror in new[] { false, true })
        {
            var picture = new ActorPicture(1, costume, frame, mirror, 255, 0, 0, 1, false, 0, 0);
            var actor = Assert.Single(RoomSceneBuilder.SceneActors([picture], 1, indexed: true));
            var step = Assert.Single(actor.HiRes.Steps);
            Assert.IsType<SvgCelArt>(step.Art);
            int w = actor.Image.Width, h = actor.Image.Height;
            Assert.Equal(new SKSize(w * 4, h * 4), step.Art.Size);
            var plan = AkosFrames.HiResPlan(costume.Data, frame, 255, mirror);
            // The game's frame in its colours, to compare with.
            var game = AkosFrames.Render(m.Game, frame, out _, out _, mirror, Screen(costume.Data));

            var hides = new byte[w * h];
            // A plane over the top half of the frame.
            for (int y = 0; y < h / 2; y++)
                for (int x = 0; x < w; x++) hides[y * w + x] = 255;
            using var mask = SKImage.FromPixelCopy(new SKImageInfo(w, h, SKColorType.Alpha8, SKAlphaType.Premul), hides, w);
            byte[] lit3 = Screen(costume.Data), half = Screen(costume.Data, 0.5);
            using var lit = Draw(actor, lit3, mask, SKColors.Transparent);
            using var faded = Draw(actor, half, null, SKColors.Transparent);
            int shown = 0, same = 0, cut = 0;
            for (int y = 2; y < h - 2; y++)
                for (int x = 2; x < w - 2; x++)
                {
                    if (!Inside(plan, x, y)) continue;
                    if (plan.Indices[y * w + x] is > 0 and < 8) continue;
                    var c = lit.GetPixel(x * 4 + 2, y * 4 + 2);
                    if (y < h / 2) { Assert.Equal(0, c.Alpha); cut++; continue; }
                    shown++;
                    // The game's own colour for the pixel (not a tint of the file's grey), and half as bright in the fade.
                    int o = (y * w + x) * 4;
                    if ((c.Red, c.Green, c.Blue) == (game.Data[o], game.Data[o + 1], game.Data[o + 2])) same++;
                    // Away from its edges, exactly the screen's colour for the SVG's own colour there; half as bright in the fade.
                    var f = faded.GetPixel(x * 4 + 2, y * 4 + 2);
                    int g = plan.Indices[y * w + x];
                    Assert.Equal((lit3[g * 3], lit3[g * 3 + 1], lit3[g * 3 + 2]), (c.Red, c.Green, c.Blue));
                    Assert.Equal((half[g * 3], half[g * 3 + 1], half[g * 3 + 2]), (f.Red, f.Green, f.Blue));
                }
            Assert.True(shown > 50 && cut > 50, $"mirror {mirror}: {shown} shown, {cut} cut");
            // Merging recolours the antialiasing, so only the exact colours are the game's nearly everywhere.
            if (merge == 0) Assert.True(same > shown * 0.95, $"mirror {mirror}: {same} of {shown} in the game's colour");
            else Assert.True(same > shown * 0.6, $"mirror {mirror}: {same} of {shown} in the game's colour");
        }
    }

    [Fact]
    public void An_svg_cel_follows_the_actor_s_own_colours()
    {
        if (Game == null) return;
        using var m = new Mods(140, 48);
        var costume = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140);
        var frame = AkosFrames.CelInPlace(costume.Data, 48);
        // The colour the cel draws most, remapped to the room colour 254.
        var game = AkosDecoders.DecodeCel(m.Game, 48, default);
        byte most = game.Pixels.Where(v => v != m.Game.TransparentIndex && !m.IsShadow(v)).GroupBy(v => v).MaxBy(g => g.Count()).Key;
        var remap = Enumerable.Repeat(0xFF, 256).ToArray();
        remap[most] = 254;
        var screen = Screen(costume.Data);
        (screen[254 * 3], screen[254 * 3 + 1], screen[254 * 3 + 2]) = (1, 2, 3);
        var picture = new ActorPicture(1, costume, frame, false, 255, 0, 0, 1, false, 0, 0) { Remap = remap };
        var actor = Assert.Single(RoomSceneBuilder.SceneActors([picture], 1, indexed: true));
        var plan = AkosFrames.HiResPlan(costume.Data, frame, 255, false, remap);
        using var drawn = Draw(actor, screen, null, SKColors.Transparent);
        int remapped = 0;
        for (int y = 1; y < plan.Height - 1; y++)
            for (int x = 1; x < plan.Width - 1; x++)
                if (Inside(plan, x, y) && plan.Indices[y * plan.Width + x] == 254)
                {
                    var c = drawn.GetPixel(x * 4 + 2, y * 4 + 2);
                    Assert.True((c.Red, c.Green, c.Blue, c.Alpha) == (1, 2, 3, 255), $"{x},{y}: {c}, most {most}");
                    remapped++;
                }
        Assert.True(remapped > 20, $"{remapped} remapped pixels");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_svg_cel_s_shadow_goes_into_the_shadow_layer_in_mode_3(bool clip)
    {
        if (Game == null) return;
        // Guybrush (costume 2): his walk cels have shadow pixels.
        var akos = RoomActors.CostumeBlock(Root.Value, 2);
        var parsed = AkosParser.Parse(akos);
        int cel = Enumerable.Range(681, 7).First(c => AkosDecoders.DecodeCel(parsed, c, default).Pixels
            .Any(v => v != parsed.TransparentIndex && AkosFrames.Global(v, parsed.Palette.Span, parsed.IsPassthroughPalette) is > 0 and < 8));
        using var m = new Mods(2, new CelTracer.Options(Clip: clip), cel);
        var costume = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(2);
        var frame = AkosFrames.CelInPlace(costume.Data, cel);
        var shadows = new byte[8 * 3];
        Array.Fill(shadows, (byte)128);
        var picture = new ActorPicture(1, costume, frame, false, 255, 0, 0, 1, false, 0, 0, ShadowMode: 3);
        var actor = Assert.Single(RoomSceneBuilder.SceneActors([picture], 1, shadowFactors: shadows, indexed: true));
        Assert.True(actor.HiRes.HasShadow);
        var step = Assert.Single(actor.HiRes.Steps, s => s.Art != null);
        Assert.Same(step.Art, step.Shadow);
        // The game picture's shadow is left to the SVG: none of it is drawn in game pixels.
        Assert.Null(actor.Shadow);
        var plan = AkosFrames.HiResPlan(costume.Data, frame, 255, false, shadowLayer: true);

        // Over white, the shadow multiplies it to the table's 128 grey; the cel's colours are drawn as they are.
        using var drawn = Draw(actor, Screen(costume.Data), null, SKColors.White);
        int shaded = 0;
        for (int y = 1; y < plan.Height - 1; y++)
            for (int x = 1; x < plan.Width - 1; x++)
                if (Inside(plan, x, y) && plan.Indices[y * plan.Width + x] is > 0 and < 8)
                {
                    var c = drawn.GetPixel(x * 4 + 2, y * 4 + 2);
                    Assert.Equal((128, 128, 128), (c.Red, c.Green, c.Blue));
                    shaded++;
                }
        Assert.True(shaded > 10, $"{shaded} shaded pixels");
    }
}
