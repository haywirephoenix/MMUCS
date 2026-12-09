using MMUCS.Core;
using MMUCS.Core.Scumm;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Imaging.Vector;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// What helps a neural upscaler keep a small cel's details: a prepass that enlarges the cel before the model and averages
/// its picture back down (<see cref="Prepass"/>, <see cref="CostumeTracing.Average"/>), and pinning the cel's smallest
/// patches back into the picture's reading (<see cref="CelTracer.Options.Pin"/>). The models themselves aren't run here.
/// </summary>
public class PrepassTests
{
    // 0 see-through, 1 black (a pupil), 2 white (the eye), 3 grey.
    private static uint Rgb(byte v) => v switch { 1 => 0x000000u, 2 => 0xFFFFFFu, _ => 0x808080u };

    /// <summary>A 9×9 cel: a white eye with a one-pixel pupil at 4,4 and a three-pixel grey streak at 1–3,7, see-through round it.</summary>
    private static IndexedSurface Eye()
    {
        const int W = 9;
        var cel = new IndexedSurface { Width = W, Height = W, Pitch = W, Pixels = new byte[W * W] };
        for (int y = 1; y < 8; y++)
            for (int x = 1; x < 8; x++)
                cel.Pixels[y * W + x] = 2;
        cel.Pixels[4 * W + 4] = 1;
        for (int x = 1; x <= 3; x++) cel.Pixels[7 * W + x] = 3;
        return cel;
    }

    /// <summary>The eye at ×<paramref name="s"/> as an upscaler that lost its pupil and streak would give it: all white.</summary>
    private static uint[] LostDetails(IndexedSurface cel, int s)
    {
        var big = new uint[cel.Width * s * cel.Height * s];
        for (int y = 0; y < cel.Height * s; y++)
            for (int x = 0; x < cel.Width * s; x++)
                if (cel.Pixels[y / s * cel.Pitch + x / s] != 0) big[y * cel.Width * s + x] = 0xFFFFFFFFu;
        return big;
    }

    private static int Count(byte[] pixels, byte v) => pixels.Count(p => p == v);

    [Fact]
    public void A_one_pixel_pupil_the_upscaler_lost_is_pinned_back_as_a_disc_a_game_pixel_across()
    {
        const int S = 4;
        var cel = Eye();
        var picture = LostDetails(cel, S);
        var plain = CelTracer.Read(picture, 9 * S, 9 * S, S, cel, 0, _ => false, Rgb);
        Assert.Equal(0, Count(plain.Surface.Pixels, 1));

        var pinned = CelTracer.Read(picture, 9 * S, 9 * S, S, cel, 0, _ => false, Rgb, new CelTracer.Options(Pin: true));
        // The disc inscribed in the pupil's 4×4 block: all but its corners.
        Assert.Equal(12, Count(pinned.Surface.Pixels, 1));
        for (int y = 0; y < 9 * S; y++)
            for (int x = 0; x < 9 * S; x++)
                if (pinned.Surface.Pixels[y * 9 * S + x] == 1)
                    Assert.True(x / S == 4 && y / S == 4, $"pinned at {x},{y}, outside the pupil's game pixel");
        // The three-pixel streak is bigger than the size pinned.
        Assert.Equal(0, Count(pinned.Surface.Pixels, 3));

        // Traced, the pupil is a fill of its own.
        var svg = CelTracer.TraceUpscaled(picture, 9 * S, 9 * S, S, cel, 0, _ => false, Rgb, new CelTracer.Options(Pin: true));
        Assert.Contains(svg.Fills, f => f.Index == 1);
    }

    [Fact]
    public void A_bigger_pin_size_takes_the_streak_too_and_the_eye_itself_never()
    {
        const int S = 4;
        var cel = Eye();
        var pinned = CelTracer.Read(LostDetails(cel, S), 9 * S, 9 * S, S, cel, 0, _ => false, Rgb, new CelTracer.Options(Pin: true, PinSize: 3));
        Assert.Equal(12, Count(pinned.Surface.Pixels, 1));
        Assert.Equal(3 * 12, Count(pinned.Surface.Pixels, 3));
    }

    [Fact]
    public void A_shadow_pixel_is_never_pinned()
    {
        const int S = 4;
        var cel = Eye();
        cel.Pixels[2 * 9 + 2] = 7;
        var pinned = CelTracer.Read(LostDetails(cel, S), 9 * S, 9 * S, S, cel, 0, v => v == 7, Rgb, new CelTracer.Options(Pin: true));
        Assert.Equal(0, Count(pinned.Surface.Pixels, 7));
        Assert.Equal(12, Count(pinned.Surface.Pixels, 1));
    }

    [Fact]
    public void Pinning_is_part_of_the_options_key_and_text()
    {
        Assert.NotEqual(new CelTracer.Options().Key, new CelTracer.Options(Pin: true).Key);
        Assert.NotEqual(new CelTracer.Options(Pin: true).Key, new CelTracer.Options(Pin: true, PinSize: 2).Key);
        Assert.Contains("pinned", new CelTracer.Options(Pin: true, PinSize: 2).ToString());
    }

    [Fact]
    public void The_model_s_picture_is_averaged_down_with_see_through_not_darkening_an_edge()
    {
        // 4×2, by 2: a block of red and see-through, half and half, and a block of white and black.
        uint[] argb =
        [
            0xFFFF0000, 0, 0xFFFFFFFF, 0xFF000000,
            0xFFFF0000, 0, 0xFFFFFFFF, 0xFF000000,
        ];
        var small = CostumeTracing.Average(argb, 4, 2, 2);
        Assert.Equal(2, small.Length);
        Assert.Equal(0x80FF0000u, small[0]);
        Assert.Equal(0xFF808080u, small[1]);
        // All see-through stays see-through.
        Assert.Equal([0u], CostumeTracing.Average([0, 0, 0, 0], 2, 2, 2));
    }

    [Theory]
    [InlineData("xbrz:3", CelSource.Xbrz, 3)]
    [InlineData("XBRZ", CelSource.Xbrz, 2)]
    [InlineData("nearest:2", CelSource.Nearest, 2)]
    [InlineData("trace:4", CelSource.PixelTracer, 4)]
    [InlineData("coverage", CelSource.Coverage, 2)]
    [InlineData("depixel:3", CelSource.Depixelize, 3)]
    [InlineData("Depixelize", CelSource.Depixelize, 2)]
    [InlineData("soft:4", CelSource.Soft, 4)]
    public void A_prepass_is_read_as_mprobe_takes_it(string text, CelSource source, int scale) =>
        Assert.Equal(new Prepass(source, scale), Prepass.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("none")]
    public void No_prepass_is_null(string text) => Assert.Null(Prepass.Parse(text));

    [Theory]
    [InlineData("esrgan")]
    [InlineData("xbrz:9")]
    [InlineData("xbrz:x")]
    public void A_prepass_that_isn_t_one_of_mmucs_s_upscalers_or_scales_is_refused(string text) =>
        Assert.Throws<ArgumentException>(() => Prepass.Parse(text));

    [Fact]
    public void A_prepass_of_1_enlarges_nothing() => Assert.False(new Prepass(CelSource.Xbrz, 1).Enlarges);

    [Fact]
    public void Soft_blends_a_lone_pixel_into_a_soft_dot_with_no_hard_step()
    {
        // A black pixel in the middle of white, ×4: darkest at its middle, lighter step by step outward, never a block.
        uint white = 0xFFFFFFFF, black = 0xFF000000;
        var cel = new uint[25];
        Array.Fill(cel, white);
        cel[12] = black;
        var big = SoftScaler.Scale(cel, 5, 5, 4);
        int Grey(int x, int y) => (int)(big[y * 20 + x] & 0xFF);
        Assert.True(Grey(9, 9) < 64 && Grey(10, 10) < 64);
        int[] row = [.. Enumerable.Range(10, 8).Select(x => Grey(x, 10))];
        for (int i = 1; i < row.Length; i++) Assert.True(row[i] >= row[i - 1], $"grey {row[i - 1]} then {row[i]}");
        Assert.True(row[1] > row[0] && row[3] > row[1], "it fades, not a step");
        Assert.Equal(white, big[0]);
    }

    [Fact]
    public void Soft_keeps_a_flat_colour_and_its_see_through_exactly()
    {
        uint red = 0xFFC02020;
        uint[] cel = [red, red, 0, red, red, 0, 0, 0, 0];
        var big = SoftScaler.Scale(cel, 3, 3, 2);
        Assert.Equal(red, big[0]);
        Assert.True(big[5 * 6 + 5] >> 24 < 16, "far from the colour, (nearly) see-through");
        // At the edge the colour isn't darkened by the see-through beside it, only made less opaque.
        uint edge = big[1 * 6 + 4];
        Assert.Equal(red & 0xFFFFFF, edge & 0xFFFFFF);
    }

    [Fact]
    public void Flatten_puts_the_see_through_on_flat_grey()
    {
        uint[] argb = [0xFF102030, 0, 0x80405060];
        Assert.Equal([0xFF102030u, 0xFF808080u, 0xFF405060u], NeuralUpscaler.Flatten(argb));
    }
}
