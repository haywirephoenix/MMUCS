using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Imaging.Vector;
using MMUCS.Core.Scumm;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// VTracer as SVG cels' other tracer (<see cref="VTracer"/>): the colours it's given, how its SVG comes back as the cel's
/// colours in game pixels, and the arguments it's run with. The program itself is run only when it's installed.
/// </summary>
public class VTracerTests
{
    [Fact]
    public void Colours_that_share_an_RGB_are_each_given_one_of_their_own()
    {
        // 1 and 2 are both pure red; 3 is white, which can only be nudged downwards.
        uint Rgb(byte v) => v == 3 ? 0xFFFFFFu : 0xFF0000u;
        var key = VTracer.KeyColours([1, 2, 3], Rgb);
        Assert.Equal(3, key.Values.Distinct().Count());
        Assert.Equal(0xFF0000u, key[1]);
        Assert.Equal(0xFFFFFFu, key[3]);
        // The nudge is a level or so, not another colour.
        uint c = key[2];
        Assert.True(System.Math.Abs((int)(c & 0xFF) - 0) <= 2 && (c >> 16) == 0xFF);
    }

    [Fact]
    public void Its_SVG_comes_back_in_game_pixels_and_the_cels_colours()
    {
        const string svg = """
            <?xml version="1.0" encoding="UTF-8"?>
            <svg version="1.1" xmlns="http://www.w3.org/2000/svg" width="16" height="8">
            <path d="M0,0L16,0L16,8L0,8Z" fill="#FF0000"/>
            <path d="M4,4c0,2,4,2,4,0Z" fill="#00FF02"/>
            </svg>
            """;
        uint Rgb(byte v) => v == 5 ? 0xFF0000u : 0x00FF00u;
        var index = new Dictionary<uint, byte> { [0xFF0000] = 5, [0x00FF00] = 9 };
        var fills = VTracer.FromSvg(svg, 4, index, Rgb);
        Assert.Equal(2, fills.Count);
        Assert.Equal(5, fills[0].Index);
        // Not one of the colours given: the nearest.
        Assert.Equal(9, fills[1].Index);
        Assert.Equal(0x00FF00u, fills[1].Rgb);
        // A quarter the size: the picture was 4× the cel.
        var corner = fills[0].Path.First(s => s.Op == SvgCel.Op.Line && s.X1 > 3);
        Assert.Equal(4, corner.X1, 6);
        var cubic = fills[1].Path.First(s => s.Op == SvgCel.Op.Cubic);
        Assert.Equal(2, cubic.X3, 6);
        Assert.Equal(1, cubic.Y3, 6);
        Assert.All(fills, f => Assert.False(f.Shadow));
    }

    [Fact]
    public void An_SVG_with_transforms_says_which_VTracer_it_needs()
    {
        const string svg = """<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4"><path d="M0,0L1,0L1,1Z" fill="#FF0000" transform="translate(1,1)"/></svg>""";
        var ex = Assert.Throws<System.IO.InvalidDataException>(() => VTracer.FromSvg(svg, 1, new Dictionary<uint, byte> { [0xFF0000] = 1 }, _ => 0xFF0000));
        Assert.Contains(VTracer.Release, ex.Message);
    }

    [Fact]
    public void It_is_run_stacked_with_the_cels_colours_as_its_palette()
    {
        var options = new CelTracer.Options(Tracer: TracerEngine.VTracer, VtMode: "polygon", VtSpeckle: 3, VtSimplify: 1.5);
        var args = VTracer.Arguments(options, [0x112233u, 0xABCDEFu]);
        string text = string.Join(" ", args);
        Assert.Contains("--mode polygon", text);
        Assert.Contains("--filter-speckle 3", text);
        Assert.Contains("--hierarchical stacked", text);
        Assert.Contains("--palette #112233,#ABCDEF", text);
        Assert.Contains("--simplify 1.5", text);
        Assert.DoesNotContain("--simplify", string.Join(" ", VTracer.Arguments(options with { VtSimplify = 0 }, [0u])));
        // An unknown mode is spline.
        Assert.Contains("spline", VTracer.Arguments(options with { VtMode = "bogus" }, [0u]));
    }

    [Fact]
    public void Its_settings_are_part_of_the_key_and_the_program_is_not()
    {
        var mmucs = new CelTracer.Options();
        var vt = mmucs with { Tracer = TracerEngine.VTracer };
        Assert.NotEqual(mmucs.Key, vt.Key);
        Assert.NotEqual(vt.Key, (vt with { VtSpeckle = 5 }).Key);
        Assert.Equal(vt.Key, (vt with { VtProgram = "elsewhere/vtracer.exe" }).Key);
    }

    [Fact]
    public void A_cel_is_traced_in_its_own_colours_with_its_shadow_last_when_VTracer_is_installed()
    {
        if (VTracer.Find() is not { } program) return;
        // 0 see-through, 1 a shadow colour, 4 orange, 6 dark: a dark ring round an orange disc, shadow under it.
        const int W = 12, H = 12;
        var cel = new IndexedSurface { Width = W, Height = H, Pitch = W, Pixels = new byte[W * H], TransparentIndex = 0 };
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                double d = System.Math.Sqrt((x - 5.5) * (x - 5.5) + (y - 4.5) * (y - 4.5));
                cel.Pixels[y * W + x] = y >= 10 && x is >= 2 and < 10 ? (byte)1 : d < 3 ? (byte)4 : d < 4.5 ? (byte)6 : (byte)0;
            }
        uint Rgb(byte v) => v == 4 ? 0xD07030u : v == 6 ? 0x201010u : 0;
        bool IsShadow(byte v) => v == 1;
        var big = new uint[W * 4 * H * 4];
        for (int y = 0; y < H * 4; y++)
            for (int x = 0; x < W * 4; x++)
            {
                byte v = cel.Pixels[y / 4 * W + x / 4];
                big[y * W * 4 + x] = v == 0 ? 0 : IsShadow(v) ? 0x66000000u : 0xFF000000u | Rgb(v);
            }
        var reading = CelTracer.Read(big, W * 4, H * 4, 4, cel, 0, IsShadow, Rgb);
        var svg = VTracer.Trace(program, reading, cel, 0, IsShadow, Rgb, new CelTracer.Options(Tracer: TracerEngine.VTracer));
        Assert.Equal(W, svg.PixelWidth);
        Assert.Contains(svg.Fills, f => f.Index == 4);
        Assert.Contains(svg.Fills, f => f.Index == 6);
        Assert.Equal(1, svg.Fills[^1].Index);
        Assert.All(svg.Fills, f => Assert.Contains(f.Index, new[] { 1, 4, 6 }));
        // Brought back to game pixels it's the cel, near enough.
        var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, 0);
        int differ = Enumerable.Range(0, W * H).Count(i => back[i] != cel.Pixels[i]);
        Assert.True(differ <= W * H / 8, $"{differ} pixels differ");
    }
}
