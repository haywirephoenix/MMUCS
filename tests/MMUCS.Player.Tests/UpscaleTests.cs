using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// The upscalers (<see cref="XbrzScaler"/>, <see cref="PixelTracer"/>) and <see cref="Upscaler"/>, which runs them over a
/// hi-res mod folder of game-size PNGs. The pictures are drawn here from text: '.' transparent, '#' black, 'r' red,
/// 'w' white.
/// </summary>
public class UpscaleTests
{
    private const uint Black = 0xFF000000, Red = 0xFFFF0000, White = 0xFFFFFFFF;

    private static (uint[] Argb, int W, int H) Draw(params string[] rows)
    {
        int w = rows[0].Length, h = rows.Length;
        var argb = new uint[w * h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            argb[y * w + x] = rows[y][x] switch { '#' => Black, 'r' => Red, 'w' => White, _ => 0u };
        return (argb, w, h);
    }

    private static uint Alpha(uint c) => c >> 24;

    /// <summary>The output pixel at the middle of game pixel (x, y)'s block.</summary>
    private static uint Middle(uint[] output, int w, int scale, int x, int y) =>
        output[(y * scale + scale / 2) * w * scale + x * scale + scale / 2];

    [Theory]
    [InlineData(UpscaleMethod.Xbrz)]
    [InlineData(UpscaleMethod.Trace)]
    public void A_flat_picture_stays_flat_and_its_size_is_times_the_scale(UpscaleMethod method)
    {
        var (argb, w, h) = Draw("rrrr", "rrrr", "rrrr");
        var output = Upscaler.Scale(argb, w, h, method, 4);
        Assert.Equal(w * 4 * h * 4, output.Length);
        Assert.All(output, c => Assert.Equal(Red, c));
    }

    [Theory]
    [InlineData(UpscaleMethod.Xbrz)]
    [InlineData(UpscaleMethod.Trace)]
    public void Each_pixel_keeps_its_colour_at_its_middle_and_edges_over_transparency_keep_their_colour(UpscaleMethod method)
    {
        // An arrow-ish shape: black outline, red inside, on transparency.
        var (argb, w, h) = Draw(
            "..........",
            "....##....",
            "...#rr#...",
            "..#rrrr#..",
            ".#rrrrrr#.",
            "..#rrrr#..",
            "...#rr#...",
            "....##....",
            "..........");
        var output = Upscaler.Scale(argb, w, h, method, 4);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (argb[y * w + x] != Red) continue;
            uint got = Middle(output, w, 4, x, y);
            // Tracing keeps a pixel's middle exactly its colour; xBRZ blends a little into the middle of a feature two
            // pixels wide, but it stays nearer red than black.
            if (method == UpscaleMethod.Trace) Assert.Equal(Red, got);
            else Assert.True(Alpha(got) == 255 && ((got >> 16) & 0xFF) >= 128 && (got & 0xFFFF) == 0, $"({x}, {y}) is {got:X8}");
        }
        // Anything partly transparent is a mix of black and red, never tinted by the transparent pixels' (black) channels
        // as an unpremultiplied blend would: so a partly transparent pixel's colour is black or red or between them.
        foreach (uint c in output)
        {
            if (Alpha(c) is 0 or 255) continue;
            Assert.Equal(0u, c & 0xFFFF); // no green or blue
        }
        // Brought back down by 4×4 blocks (opaque when half is), the shape is the game's but for a pixel or two at its
        // tips, where rounding is the point.
        int differ = 0;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int opaque = 0;
            for (int sy = 0; sy < 4; sy++)
            for (int sx = 0; sx < 4; sx++)
                if (Alpha(output[(y * 4 + sy) * w * 4 + x * 4 + sx]) >= 128) opaque++;
            if (opaque >= 8 != Alpha(argb[y * w + x]) > 0) differ++;
        }
        Assert.InRange(differ, 0, 4);
    }

    [Fact]
    public void Xbrz_rounds_a_staircase_with_blended_pixels_where_nearest_neighbour_has_none()
    {
        var (argb, w, h) = Draw(
            "##......",
            "####....",
            "######..",
            "########");
        var output = XbrzScaler.Scale(argb, w, h, 4);
        Assert.Contains(output, c => Alpha(c) is > 0 and < 255);
        Assert.Throws<ArgumentOutOfRangeException>(() => XbrzScaler.Scale(argb, w, h, 7));
    }

    [Fact]
    public void Trace_keeps_a_diagonal_line_joined_corner_to_corner_and_straight()
    {
        var (argb, w, h) = Draw(
            "#.....",
            ".#....",
            "..#...",
            "...#..",
            "....#.",
            ".....#");
        const int S = 4;
        var output = PixelTracer.Scale(argb, w, h, S);
        int ow = w * S;
        // Where two pixels of the line meet at a corner, the line goes on through it: opaque there.
        for (int i = 1; i < w; i++)
            Assert.True(Alpha(output[(i * S) * ow + i * S]) > 128, $"the line breaks at corner {i}");
        // And it's a straight band: a pixel's block corners off the line (top-right, bottom-left) are transparent.
        for (int i = 1; i < w - 1; i++)
        {
            Assert.Equal(0u, Alpha(output[(i * S) * ow + i * S + S - 1]));
            Assert.Equal(0u, Alpha(output[(i * S + S - 1) * ow + i * S]));
        }
    }

    [Fact]
    public void Trace_rounds_a_lone_pixel_and_keeps_a_box_s_corners_sharp()
    {
        var (argb, w, h) = Draw(
            ".......",
            ".#.....",
            ".......",
            "..rrrr.",
            "..rrrr.",
            "..rrrr.",
            ".......");
        const int S = 4;
        var output = PixelTracer.Scale(argb, w, h, S);
        int ow = w * S;
        uint At(int x, int y) => output[y * ow + x];
        // The lone pixel: its middle is black, its block's corners aren't.
        Assert.Equal(Black, Middle(output, w, S, 1, 1));
        Assert.True(Alpha(At(1 * S, 1 * S)) < 128);
        Assert.True(Alpha(At(2 * S - 1, 2 * S - 1)) < 128);
        // The 4×3 box: its corner output pixels are as red as its sides'.
        Assert.Equal(Red, At(2 * S, 3 * S));
        Assert.Equal(Red, At(6 * S - 1, 3 * S));
        Assert.Equal(Red, At(2 * S, 6 * S - 1));
        Assert.Equal(Red, At(6 * S - 1, 6 * S - 1));
    }

    [Fact]
    public void Trace_draws_three_colours_meeting_without_gaps()
    {
        // Red, white and black meet; no output pixel inside the picture is see-through.
        var (argb, w, h) = Draw(
            "rrrwww",
            "rrrwww",
            "rr#www",
            "r###ww",
            "######");
        var output = PixelTracer.Scale(argb, w, h, 4);
        Assert.All(output, c => Assert.Equal(255u, Alpha(c)));
    }

    [Fact]
    public void The_built_in_upscaler_is_offered_with_the_others_has_xbrz_and_trace_and_keeps_alpha_unless_opaque()
    {
        var builtIn = NeuralUpscaler.BuiltIn;
        Assert.Contains(builtIn, NeuralUpscaler.All);
        Assert.True(builtIn.IsBuiltIn);
        Assert.NotNull(builtIn.Find());
        Assert.Null(builtIn.DownloadUrl());
        var models = builtIn.Models(builtIn.Find());
        Assert.Equal(["xBRZ", "Trace"], models.Select(m => m.Name));
        Assert.Equal(builtIn.DefaultModel, models[0].Name);
        Assert.DoesNotContain(8, models[0].Scales);

        var (argb, w, h) = Draw(".r.", "r#r", ".r.");
        foreach (var model in models)
        {
            var (see, opaque) = (builtIn.Upscale(null, [(argb, w, h)], model.Name, 3)[0], builtIn.Upscale(null, [(argb, w, h)], model.Name, 3, opaque: true)[0]);
            Assert.Equal(w * 3 * h * 3, see.Length);
            Assert.Contains(see, c => Alpha(c) == 0);
            Assert.All(opaque, c => Assert.Equal(255u, Alpha(c)));
        }
        Assert.Throws<ArgumentException>(() => builtIn.Upscale(null, [(argb, w, h)], "xBRZ", 8));
    }

    [Fact]
    public void Upscaling_a_mod_keeps_the_originals_in_source_reads_them_again_does_chunks_and_upscales_copies_once()
    {
        string mod = Path.Combine(Path.GetTempPath(), "mmucs-upscale-" + Guid.NewGuid().ToString("N"));
        string objects = Path.Combine(mod, "rooms", "003_icons", "objects");
        string disc2 = Path.Combine(mod, "rooms", "003_icons_comi.la2", "objects");
        Directory.CreateDirectory(objects);
        Directory.CreateDirectory(disc2);
        string Source(string file) => Path.Combine(mod, "_source", Path.GetRelativePath(mod, file));
        try
        {
            File.WriteAllText(Path.Combine(mod, "mod.json"), """{ "enabled": true, "scale": 3 }""");
            void Save(string file, params string[] rows)
            {
                var (argb, w, h) = Draw(rows);
                var rgba = new byte[w * h * 4];
                for (int i = 0; i < argb.Length; i++)
                {
                    rgba[i * 4] = (byte)(argb[i] >> 16);
                    rgba[i * 4 + 1] = (byte)(argb[i] >> 8);
                    rgba[i * 4 + 2] = (byte)argb[i];
                    rgba[i * 4 + 3] = (byte)(argb[i] >> 24);
                }
                using var f = File.Create(file);
                PngWriter.Write(f, w, h, rgba);
            }
            string a = Path.Combine(objects, "000_a_f0.png"), b = Path.Combine(objects, "001_b_f0.png"), c = Path.Combine(objects, "002_c_f0.png");
            string b2 = Path.Combine(disc2, "001_b_f0.png");
            Save(a, "#r", "r#");
            Save(b, "r#", "#r");
            Save(c, "rr", "##");
            Save(b2, "r#", "#r"); // disc 2's copy of b

            Assert.Equal(3, Upscaler.ModScale(mod));
            Assert.Equal(4, Upscaler.Pictures(mod).Count);
            var distinct = Upscaler.Distinct(mod);
            Assert.Equal(["rooms/003_icons/objects/000_a_f0.png", "rooms/003_icons/objects/001_b_f0.png", "rooms/003_icons/objects/002_c_f0.png"],
                         distinct.Select(p => p.Name));
            Assert.Equal(["rooms/003_icons_comi.la2/objects/001_b_f0.png"], distinct[1].Copies);

            // The middle one alone: b, and its copy with it.
            var seen = new List<Upscaler.Progress>();
            Assert.Equal(0, Upscaler.Run(mod, new Upscaler.Options(UpscaleMethod.Xbrz, 3, Start: 1, Limit: 1), seen.Add));
            Assert.Equal(1, Assert.Single(seen).Index);
            Assert.Equal(3, seen[0].Count);
            Assert.Equal("rooms/003_icons/objects/001_b_f0.png", seen[0].Name);
            Assert.Equal(6, PngReader.Load(b).Width);
            Assert.Equal(File.ReadAllBytes(b), File.ReadAllBytes(b2));
            Assert.Equal(2, PngReader.Load(a).Width);
            Assert.True(File.Exists(Source(b)) && File.Exists(Source(b2)));
            // Still three distinct pictures, read from _source.
            Assert.Equal(3, Upscaler.Distinct(mod).Count);

            // All of them with the other method: each from its original, so 6 wide, never 18.
            seen.Clear();
            Assert.Equal(0, Upscaler.Run(mod, new Upscaler.Options(UpscaleMethod.Trace, 3), seen.Add));
            Assert.Equal(3, seen.Count);
            foreach (string file in new[] { a, b, c, b2 })
            {
                Assert.Equal(6, PngReader.Load(file).Width);
                Assert.Equal(2, PngReader.Load(Source(file)).Width);
            }
            Assert.Equal(File.ReadAllBytes(b), File.ReadAllBytes(b2));
            Assert.Throws<ArgumentException>(() => Upscaler.Run(mod, new Upscaler.Options(UpscaleMethod.Xbrz, 8), _ => { }));

            // Packing the mod leaves the game's own art in _source out.
            string zip = Path.Combine(mod + "-zips", "mod.zip");
            ModRepository.Pack(mod, zip, Path.GetDirectoryName(zip));
            using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
            Assert.Contains(archive.Entries, e => e.FullName.EndsWith("objects/001_b_f0.png"));
            Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains("_source"));
        }
        finally
        {
            Directory.Delete(mod, true);
            if (Directory.Exists(mod + "-zips")) Directory.Delete(mod + "-zips", true);
        }
    }
}
