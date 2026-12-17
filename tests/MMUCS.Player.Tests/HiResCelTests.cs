using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using MMUCS.Runtime;
using MMUCS.Runtime.Scripts;
using SkiaSharp;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// Hi-res costume cels (a mod with "scale" over 1, <see cref="CostumeCelMods"/>): brought down to game pixels for
/// everything but the game view, which draws the PNG at its resolution over the frame's picture, placed, scaled, cut by
/// z-planes and shaded as the game's cel is. The game tests need MMUCS_GAME.
/// </summary>
public class HiResCelTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private static readonly Lazy<ScummBlock> Root = new(() => ScummProject.Load(ScummProject.FindRelatedFiles(Game), null));

    // Guybrush's colours (painted) and room 15's screen colours for them, as the game has them: the room dims his colours to
    // about seven tenths, but keeps its own near black at 232 (his shirt's beige) and a blue at 26 (his white).
    private static readonly (int Index, (byte, byte, byte) Painted, (byte, byte, byte) Room15, (byte, byte, byte) Greyed)[] Guybrush =
    [
        (26, (255, 255, 255), (91, 143, 235), (175, 219, 95)),
        (232, (192, 187, 167), (15, 15, 15), (148, 149, 149)),
        (235, (247, 247, 231), (169, 169, 158), (198, 198, 197)),
        (236, (227, 227, 211), (155, 155, 144), (181, 181, 181)),
        (237, (255, 199, 175), (175, 136, 120), (180, 176, 175)),
        (238, (223, 191, 171), (153, 131, 117), (164, 162, 162)),
        (239, (255, 191, 67), (175, 131, 45), (137, 134, 129)),
        (240, (203, 163, 119), (139, 111, 81), (134, 133, 132)),
        (246, (175, 31, 31), (120, 21, 21), (87, 83, 83)),
    ];

    private static (byte[] Strip, byte[] Painted) Colours(Func<((byte, byte, byte) Painted, (byte, byte, byte) Room15, (byte, byte, byte) Greyed), (byte, byte, byte)> screen)
    {
        var strip = new byte[256 * 4];
        var painted = new byte[256 * 4];
        foreach (var (index, colour, room15, greyed) in Guybrush)
        {
            (strip[index * 4], strip[index * 4 + 1], strip[index * 4 + 2], strip[index * 4 + 3]) = (screen((colour, room15, greyed)).Item1, screen((colour, room15, greyed)).Item2, screen((colour, room15, greyed)).Item3, 255);
            (painted[index * 4], painted[index * 4 + 1], painted[index * 4 + 2], painted[index * 4 + 3]) = (colour.Item1, colour.Item2, colour.Item3, 255);
        }
        return (strip, painted);
    }

    [Fact]
    public void A_colour_the_room_keeps_for_its_own_tints_an_actor_as_the_rest_of_its_colours_do()
    {
        var (strip, painted) = Colours(c => c.Room15);
        Assert.True(HiResActor.Unclashed(strip, painted));
        // 232's beige and 26's white, dimmed as the room dims the rest (about seven tenths), not black and blue.
        Assert.InRange(strip[232 * 4], 125, 145);
        Assert.InRange(strip[232 * 4 + 2], 105, 125);
        Assert.InRange(strip[26 * 4], 165, 185);
        Assert.InRange(strip[26 * 4 + 2], 165, 190);
        // The others as the room has them.
        Assert.Equal((169, 169, 158), (strip[235 * 4], strip[235 * 4 + 1], strip[235 * 4 + 2]));
        Assert.Equal((120, 21, 21), (strip[246 * 4], strip[246 * 4 + 1], strip[246 * 4 + 2]));
    }

    [Fact]
    public void Colours_taken_out_together_dont_clash()
    {
        // Room 14 fading in from grey: every colour greyed, each its own way, and none put right but 26, where room 14 too
        // keeps a colour of its own (a green, for Guybrush's white).
        var (strip, painted) = Colours(c => c.Greyed);
        var before = strip.ToArray();
        Assert.True(HiResActor.Unclashed(strip, painted));
        for (int i = 0; i < 256 * 4; i++)
            if (i / 4 != 26) Assert.Equal(before[i], strip[i]);
        Assert.True(strip[26 * 4 + 1] - strip[26 * 4 + 2] < 20); // grey, not green
    }

    [Fact]
    public void A_remapped_colour_isnt_put_right()
    {
        // The actor's remap puts its beige at 232, where the screen has black: the remap's, so left (Painted has none there).
        var (strip, painted) = Colours(c => c.Room15);
        painted[232 * 4 + 3] = 0;
        HiResActor.Unclashed(strip, painted);
        Assert.Equal((15, 15, 15), (strip[232 * 4], strip[232 * 4 + 1], strip[232 * 4 + 2]));
    }

    // Lafoot (costume 382) at night in room 78: his skin (226) and white (225) outside the range the room lights, his skin
    // shading (242, 243) in it, at 150,200,180 of 255. Pixels as his cels have them, about.
    private static readonly (int Index, (byte, byte, byte) Colour, int Pixels, bool Lit)[] Lafoot =
    [
        (226, (140, 117, 101), 21015, false),
        (225, (137, 148, 150), 13176, false),
        (242, (135, 107, 83), 596, true),
        (243, (123, 107, 83), 1532, true),
        (227, (32, 32, 32), 3684, false), // dark: not counted, changed with the rest
    ];

    private static (byte[] Strip, byte[] Painted, int[] Pixels, short[] Light) Night()
    {
        var (strip, painted, pixels, light) = (new byte[256 * 4], new byte[256 * 4], new int[256], new short[256 * 3]);
        Array.Fill(light, (short)255);
        foreach (var (i, (r, g, b), n, lit) in Lafoot)
        {
            (painted[i * 4], painted[i * 4 + 1], painted[i * 4 + 2], painted[i * 4 + 3]) = (r, g, b, 255);
            (strip[i * 4], strip[i * 4 + 1], strip[i * 4 + 2], strip[i * 4 + 3]) = lit ? ((byte)(r * 150 / 255), (byte)(g * 200 / 255), (byte)(b * 180 / 255), (byte)255) : (r, g, b, (byte)255);
            if (lit) (light[i * 3], light[i * 3 + 1], light[i * 3 + 2]) = (150, 200, 180);
            pixels[i] = n;
        }
        return (strip, painted, pixels, light);
    }

    [Fact]
    public void An_actor_the_room_lights_only_in_some_colours_is_tinted_evenly()
    {
        var (strip, painted, pixels, light) = Night();
        Assert.True(HiResActor.Evenly(strip, painted, pixels, light));
        // His shading no longer olive against his skin: every colour changed alike, by the share of him that's lit (a twentieth).
        double Ratio(int i, int c) => strip[i * 4 + c] / (double)painted[i * 4 + c];
        foreach (int i in new[] { 226, 225, 242, 243 })
        {
            Assert.InRange(Ratio(i, 0), 0.95, 0.99);
            Assert.InRange(Ratio(i, 1), 0.98, 1.0);
            Assert.Equal(Ratio(226, 0), Ratio(i, 0), 1);
        }
        Assert.InRange(strip[227 * 4], 30, 32);
    }

    [Fact]
    public void An_actor_the_room_lights_whole_keeps_the_room_s_light()
    {
        // Guybrush is all in the lit range: tinted evenly is tinted as the game tints him.
        var (strip, painted, pixels, light) = Night();
        foreach (var (i, (r, g, b), _, _) in Lafoot)
        {
            (strip[i * 4], strip[i * 4 + 1], strip[i * 4 + 2]) = ((byte)(r * 150 / 255), (byte)(g * 200 / 255), (byte)(b * 180 / 255));
            (light[i * 3], light[i * 3 + 1], light[i * 3 + 2]) = (150, 200, 180);
        }
        var game = strip.ToArray();
        HiResActor.Evenly(strip, painted, pixels, light);
        for (int k = 0; k < strip.Length; k++) Assert.InRange(strip[k] - game[k], -2, 2);
    }

    [Fact]
    public void Even_tint_leaves_a_remapped_colour_as_the_screen_has_it()
    {
        var (strip, painted, pixels, light) = Night();
        painted[243 * 4 + 3] = 0; // the actor's remap put another colour at 243: not Painted's
        pixels[243] = 0;
        var screen = (strip[243 * 4], strip[243 * 4 + 1], strip[243 * 4 + 2]);
        HiResActor.Evenly(strip, painted, pixels, light);
        Assert.Equal(screen, (strip[243 * 4], strip[243 * 4 + 1], strip[243 * 4 + 2]));
    }

    [Fact]
    public void Even_tint_keeps_an_effect_on_one_colour_as_the_screen_has_it()
    {
        // Bill choking in room 21: palette-intensity 255,255,400 on 224 alone, his skin, goes purple; not light, so his
        // skin stays as the screen has it, not averaged away over the rest of him.
        var (strip, painted, pixels, light) = Night();
        (painted[224 * 4], painted[224 * 4 + 1], painted[224 * 4 + 2], painted[224 * 4 + 3]) = (211, 131, 83, 255);
        (strip[224 * 4], strip[224 * 4 + 1], strip[224 * 4 + 2], strip[224 * 4 + 3]) = (211, 131, 130, 255);
        pixels[224] = 15899;
        HiResActor.Evenly(strip, painted, pixels, light);
        double lit = strip[226 * 4] / (double)painted[226 * 4];
        Assert.Equal((byte)(211 * lit + 0.5), strip[224 * 4]);
        Assert.InRange(strip[224 * 4 + 2], 125, 131);
        Assert.Null(HiResActor.FlatRatio(strip, painted, pixels));
    }

    [Fact]
    public void Palette_intensity_over_a_few_colours_is_an_effect_not_light()
    {
        var palette = new MMUCS.Runtime.Scripts.ScreenPalette();
        palette.Set(Enumerable.Repeat((byte)100, 256 * 3).ToArray());
        palette.Darken(255, 255, 400, 224, 224);
        palette.Darken(150, 200, 300, 230, 255);
        Assert.Equal((short)255, palette.Light[224 * 3 + 2]);
        Assert.Equal((byte)156, palette.Current[224 * 3 + 2]);
        Assert.Equal(new short[] { 150, 200, 300 }, palette.Light.AsSpan(230 * 3, 3).ToArray());
        palette.SetColour(230, 1, 2, 3);
        Assert.Equal((short)255, palette.Light[230 * 3]);
    }

    [Fact]
    public void A_few_colours_lit_as_the_colours_beside_them_are_part_of_their_light()
    {
        // Room 9 during global 130: the room at 252, the lamp's colours in pieces, 200 (Wally's skin) a little brighter.
        var palette = new MMUCS.Runtime.Scripts.ScreenPalette();
        palette.Set(Enumerable.Repeat((byte)100, 256 * 3).ToArray());
        palette.Darken(252, 252, 252, 24, 229);
        palette.Darken(180, 195, 180, 197, 199);
        Assert.Equal((short)255, palette.Light[197 * 3]); // three colours, beside others lit otherwise: an effect so far
        palette.Darken(180, 195, 180, 201, 207);
        palette.Darken(215, 235, 215, 200, 200);
        Assert.Equal(new short[] { 215, 235, 215 }, palette.Light.AsSpan(200 * 3, 3).ToArray());
        Assert.Equal(new short[] { 180, 195, 180 }, palette.Light.AsSpan(197 * 3, 3).ToArray());
        Assert.Equal(new short[] { 180, 195, 180 }, palette.Light.AsSpan(207 * 3, 3).ToArray());
        Assert.Equal(new short[] { 252, 252, 252 }, palette.Light.AsSpan(208 * 3, 3).ToArray());

        // Its local 2014: 197–207 as light, then 200 alone.
        palette.Darken(180, 195, 180, 197, 207);
        palette.Darken(215, 235, 215, 200, 200);
        Assert.Equal(new short[] { 215, 235, 215 }, palette.Light.AsSpan(200 * 3, 3).ToArray());

        // Bill's glow in room 21, the room dimmed round it: blue alone, an effect still.
        palette.Darken(200, 200, 200, 24, 229);
        palette.Darken(200, 200, 120, 224, 224);
        Assert.Equal((short)255, palette.Light[224 * 3 + 2]);
    }

    [Fact]
    public void A_halved_cel_takes_no_colour_from_its_see_through_pixels()
    {
        // Opaque red beside see-through pixels that keep green (an upscale's leftovers), and an odd width's last column.
        const uint Red = 0xFFFF0000, HiddenGreen = 0x0000FF00, HalfBlue = 0x800000FF;
        uint[] from =
        [
            Red, HiddenGreen, Red,
            HiddenGreen, HiddenGreen, HalfBlue,
        ];
        var to = new uint[2];
        MMUCS.Core.Imaging.Halving.Halve(from, 3, 2, to);
        Assert.Equal(0x40FF0000u, to[0]); // red at a quarter's alpha: no green
        // Red twice (its column repeated) over half-blue twice: alpha 255·2 + 128·2 of 4, colours weighted by it.
        Assert.Equal((uint)((510 + 256 + 2) / 4) << 24 | (uint)((255 * 510 + 383) / 766) << 16 | (uint)((255 * 256 + 383) / 766), to[1]);
    }

    [Fact]
    public void A_halved_cel_left_see_through_is_clear()
    {
        var to = new uint[1];
        MMUCS.Core.Imaging.Halving.Halve([0x00FF00FFu, 0x0000FF00u, 0x00123456u, 0u], 2, 2, to);
        Assert.Equal(0u, to[0]);
    }

    [Fact]
    public void A_hi_res_cel_comes_down_to_game_pixels_by_blocks_its_shadow_kept_apart_from_an_outline_s_soft_edge()
    {
        // 4× blocks, left to right: opaque red; the export's shadow; a soft dark outline edge beside opaque black;
        // a one-pixel line; nothing; erased.
        const int S = 4, W = 6 * S, H = S;
        var argb = new uint[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                argb[y * W + x] = (x / S) switch
                {
                    0 => 0xFFFF0000,
                    1 => 0x66000000,
                    2 => x % S < 2 ? 0xFF000000 : 0x80101010,
                    3 => x % S == 0 ? 0xFF00FF00 : 0,
                    5 => ModOverlay.Erase,
                    _ => 0,
                };
        var erased = ModOverlay.TakeErased(argb);
        var small = CostumeCelMods.DownScale(argb, W, H, S, erased);
        Assert.Equal((6, 1), (small.Width, small.Height));
        Assert.Equal(0xFFFF0000, small.Argb[0]);
        Assert.Equal([true, false, true, false, false, false], small.Covers);
        Assert.Equal([false, true, false, false, false, false], small.Shadow);
        Assert.Equal(0x66000000u, small.Argb[1]);
        // The outline's block is half opaque black: a colour (its soft half doesn't make it shadow).
        Assert.Equal(0xFF000000u, small.Argb[2]);
        Assert.Equal(0u, small.Argb[3]);
        Assert.True(small.Erased[5]);
        // A PNG's size that isn't a multiple of the scale is rounded up.
        Assert.Equal(2, CostumeCelMods.DownScale(new uint[5 * 4], 5, 4, 4).Width);
    }

    /// <summary>
    /// A game folder whose mods hold costume 140's cel 48 (room 22's Haggis): a palette mod "Wide" with it 13 px wider and cel
    /// 44 as it is, and a scale-4 mod "Upscaled" with cel 48 four times the size, pure green where the game's cel has a colour
    /// and the export's shadow where it has a shadow.
    /// </summary>
    private sealed class Mods : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "mmucs-hires-cels-" + Guid.NewGuid().ToString("N"));
        public readonly ScummBlock Akos;
        public readonly AkosData Game;
        public readonly IndexedSurface Cel;
        public string GameFile => Path.Combine(Dir, "COMI.LA0");

        public Mods()
        {
            Akos = RoomActors.CostumeBlock(Root.Value, 140);
            Game = AkosParser.Parse(Akos);
            Cel = AkosDecoders.DecodeCel(Game, 48, default);
            string rel = CostumeCelMods.FolderOf(Akos);
            string wide = Path.Combine(Dir, "_mods", "Wide", rel), up = Path.Combine(Dir, "_mods", "Upscaled", rel);
            Directory.CreateDirectory(wide);
            Directory.CreateDirectory(up);
            File.WriteAllText(Path.Combine(Dir, "_mods", "Wide", "mod.json"), """{ "enabled": true }""");
            File.WriteAllText(Path.Combine(Dir, "_mods", "Upscaled", "mod.json"), """{ "enabled": true, "scale": 4 }""");
            Png(Path.Combine(wide, "cel_048.png"), Cel, 1, 13, Export);
            Png(Path.Combine(wide, "cel_044.png"), AkosDecoders.DecodeCel(Game, 44, default), 1, 0, Export);
            File.WriteAllText(Path.Combine(wide, "meta.json"), """{ "cels": { "cel_048": { "x": -13, "y": 0 } } }""");
            Png(Path.Combine(up, "cel_048.png"), Cel, 4, 0, _ => (0, 255, 0));
        }

        private (byte, byte, byte) Export(int global)
        {
            var c = Game.ResolvedColors[global];
            return ((byte)Math.Round(c.R * 255), (byte)Math.Round(c.G * 255), (byte)Math.Round(c.B * 255));
        }

        /// <summary>A cel as a PNG at <paramref name="scale"/>, widened by <paramref name="pad"/> game pixels on the left, its colours by <paramref name="colour"/>.</summary>
        private void Png(string file, IndexedSurface cel, int scale, int pad, Func<int, (byte, byte, byte)> colour)
        {
            int w = (cel.Width + pad) * scale, h = cel.Height * scale;
            var rgba = new byte[w * h * 4];
            var akpl = Game.Palette.Span;
            for (int y = 0; y < h; y++)
                for (int x = pad * scale; x < w; x++)
                {
                    byte local = cel.Pixels[y / scale * cel.Pitch + x / scale - pad];
                    if (local == Game.TransparentIndex) continue;
                    int global = AkosFrames.Global(local, akpl, Game.IsPassthroughPalette), o = (y * w + x) * 4;
                    if (global is > 0 and < 8) { rgba[o + 3] = 102; continue; }
                    (rgba[o], rgba[o + 1], rgba[o + 2]) = colour(global);
                    rgba[o + 3] = 255;
                }
            using var f = File.Create(file);
            PngWriter.Write(f, w, h, rgba);
        }

        public void Dispose() => Directory.Delete(Dir, true);
    }

    [Fact]
    public void A_hi_res_mod_s_cel_wins_over_a_palette_mod_s_and_the_palette_mod_keeps_the_cels_it_alone_has()
    {
        if (Game == null) return;
        using var m = new Mods();
        var mods = CostumeCelMods.Load(m.GameFile);
        Assert.Equal(["Upscaled", "Wide"], mods.Mods);
        var data = new ScriptStore(Root.Value) { CostumeMods = mods }.Costume(140).Data;
        Assert.Empty(mods.Problems);

        var hi = data.ModCels[48];
        Assert.Contains("Upscaled", hi.File);
        Assert.Equal((0, 0, m.Cel.Width, m.Cel.Height), (hi.OffsetX, hi.OffsetY, hi.Surface.Width, hi.Surface.Height));
        Assert.Equal((4, m.Cel.Width, m.Cel.Height), (hi.HiRes.Scale, hi.HiRes.Width, hi.HiRes.Height));
        // Brought down, it's the game's cel: it covers where the game's has a colour, and is its shadow where it has one.
        var akpl = m.Game.Palette.Span;
        for (int y = 0; y < m.Cel.Height; y++)
            for (int x = 0; x < m.Cel.Width; x++)
            {
                byte local = m.Cel.Pixels[y * m.Cel.Pitch + x];
                int global = AkosFrames.Global(local, akpl, m.Game.IsPassthroughPalette);
                bool colour = local != m.Game.TransparentIndex && global is not (> 0 and < 8);
                bool shadow = local != m.Game.TransparentIndex && global is > 0 and < 8;
                Assert.Equal(colour, hi.HiResCovers(x, y));
                Assert.Equal(shadow, hi.HiRes.Shadow[y * hi.HiRes.Width + x]);
            }
        Assert.Equal(CostumeCelMods.Place(m.Cel, hi.Surface, m.Game.TransparentIndex) is { } at ? (at.X, at.Y) : (99, 99), (0, 0));

        // Cel 44 only the palette mod has: drawn from it, in game pixels.
        Assert.Contains("Wide", data.ModCels[44].File);
        Assert.Null(data.ModCels[44].HiRes);

        // With the hi-res mod off the palette mod's cel 48 is back, 13 px wider.
        File.WriteAllText(Path.Combine(m.Dir, "_mods", "Upscaled", "mod.json"), """{ "enabled": false, "scale": 4 }""");
        var off = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140).Data;
        Assert.Equal((-13, m.Cel.Width + 13), (off.ModCels[48].OffsetX, off.ModCels[48].Surface.Width));
        Assert.Null(off.ModCels[48].HiRes);
    }

    [Fact]
    public void A_frame_s_hi_res_cel_is_drawn_where_the_game_s_lands_at_the_actor_s_scale_and_mirrored_with_holes_under_it()
    {
        if (Game == null) return;
        using var m = new Mods();
        var data = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140).Data;
        var frame = AkosFrames.CelInPlace(data, 48);
        var placed = Assert.Single(frame.Cels);

        foreach (var (scale, mirror) in new[] { (255, false), (255, true), (128, false), (128, true) })
        {
            var game = AkosFrames.RenderScaled(m.Game, frame, scale, out int gx, out int gy, mirror);
            var picture = AkosFrames.RenderScaled(data, frame, scale, out int ox, out int oy, mirror, hiRes: true);
            var plan = AkosFrames.HiResPlan(data, frame, scale, mirror);
            // The same picture and origin as the game's cel; the PNG over all of it, at its scale.
            Assert.Equal((game.Width, game.Height, gx, gy), (picture.Width, picture.Height, ox, oy));
            Assert.Equal((picture.Width, picture.Height, ox, oy, 4), (plan.Width, plan.Height, plan.OriginX, plan.OriginY, plan.Scale));
            var step = Assert.Single(plan.Steps);
            Assert.Equal((0, 0, picture.Width, picture.Height, mirror), (step.Left, step.Top, step.Right, step.Bottom, step.Mirror));
            // The picture's covered pixels are holes; what's left is the game's shadow (as translucent black, without a shadow
            // mode), which scaled down can land on a covered pixel, where a column the scale drops is drawn over the one before.
            for (int i = 0; i < picture.Width * picture.Height; i++)
            {
                bool covered = plan.Base[i * 4 + 3] == 255;
                if (covered) Assert.NotEqual(255, picture.Data[i * 4 + 3]);
                if (covered && scale == 255) Assert.Equal(0, picture.Data[i * 4 + 3]);
                if (game.Data[i * 4 + 3] == 255) Assert.True(covered, $"scale {scale}, mirror {mirror}: pixel {i} isn't covered");
            }
        }
        // Half size draws the cel about half as wide.
        var half = AkosFrames.HiResPlan(data, frame, 128, false).Steps[0];
        Assert.InRange(half.Right - half.Left, placed.Width / 2 - 1, placed.Width / 2 + 1);
        // Without a hi-res cel there's no plan, and the picture has no holes.
        Assert.Null(AkosFrames.HiResPlan(m.Game, frame, 255, false));
    }

    /// <summary>Costume 140's colours as the screen's: index i in the costume's resolved colour i.</summary>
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
    public void Even_tint_s_flat_filter_draws_what_the_tint_shader_draws_when_the_screen_dims_every_colour_alike()
    {
        if (Game == null) return;
        using var m = new Mods();
        var costume = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140);
        var frame = AkosFrames.CelInPlace(costume.Data, 48);
        var screen = Screen(costume.Data, 0.7);
        var picture = new ActorPicture(1, costume, frame, false, 255, 0, 0, 1, false, 0, 0);
        var actor = Assert.Single(RoomSceneBuilder.SceneActors([picture], 1, screen: screen, indexed: true));
        Assert.NotNull(actor.HiRes);
        using var strip = PaletteImages.Strip(screen);
        int w = actor.Width * 4, h = actor.Height * 4;
        byte[] Drawn(bool even)
        {
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            surface.Canvas.Clear(SKColors.Transparent);
            actor.HiRes.Draw(surface.Canvas, new SKRect(0, 0, w, h), strip, evenTint: even);
            using var image = surface.Snapshot();
            using var pixels = image.PeekPixels();
            return pixels.GetPixelSpan().ToArray();
        }
        var shader = Drawn(false);
        var flat = Drawn(true);
        // Every colour dimmed to seven tenths: one tint, each pixel's alike but for the shader keeping dark colours a little
        // nearer what they were.
        int far = 0, drawn = 0;
        for (int i = 0; i < shader.Length; i += 4)
        {
            if (shader[i + 3] == 0) continue;
            drawn++;
            int most = Math.Max(Math.Abs(shader[i] - flat[i]), Math.Max(Math.Abs(shader[i + 1] - flat[i + 1]), Math.Abs(shader[i + 2] - flat[i + 2])));
            if (most > 6) far++;
            Assert.InRange(most, 0, 24);
        }
        Assert.True(drawn > 1000);
        Assert.True(far < drawn / 50, $"{far} of {drawn} pixels more than 6 apart");
    }

    [Fact]
    public void A_costume_made_after_the_mods_are_read_again_has_frames_of_its_own_not_those_made_from_the_mods_before()
    {
        if (Game == null) return;
        using var m = new Mods();
        var store = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) };
        var before = store.Costume(140);
        var frame = AkosFrames.CelInPlace(before.Data, 48);
        string key = new ActorPicture(1, before, frame, false, 255, 0, 0, 1, false, 0, 0).Key;

        // A 2× pack switched for a 4× one: the same costume and cel, other pixels. A view's frame cached from the
        // costume before (an idle actor, drawn while the game was paused) mustn't stand for the new one's.
        store.ReplaceCostumeMods(CostumeCelMods.Load(m.GameFile));
        var after = store.Costume(140);
        Assert.NotSame(before, after);
        Assert.NotEqual(before.Mods, after.Mods);
        Assert.NotEqual(key, new ActorPicture(1, after, frame, false, 255, 0, 0, 1, false, 0, 0).Key);
        Assert.Same(after, store.Costume(140)); // kept: the same frames from then on
    }

    [Fact]
    public void An_actor_whose_colours_make_its_hi_res_cel_a_shadow_is_shaded_in_game_pixels_not_drawn_from_the_PNG()
    {
        if (Game == null) return;
        using var m = new Mods();
        var costume = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140);
        var frame = AkosFrames.CelInPlace(costume.Data, 48);
        var shadows = new byte[8 * 3];
        Array.Fill(shadows, (byte)128);
        // Room 71's actor 18: Guybrush's costume with every colour made 3, his shadow on the wall. The PNG, tinted to
        // colour 3, drew him in brown with his outlines.
        var remap = Enumerable.Repeat(3, costume.Data.Palette.Length).ToArray();
        var picture = new ActorPicture(18, costume, frame, false, 255, 0, 0, 1, false, 0, 0, remap, ShadowMode: 3);
        var actor = Assert.Single(RoomSceneBuilder.SceneActors([picture], 1, shadowFactors: shadows, indexed: true));
        Assert.Null(actor.HiRes);
        using (var picture18 = SKBitmap.FromImage(actor.Image)) Assert.All(picture18.Pixels, c => Assert.Equal(0, c.Alpha)); // nothing painted
        Assert.NotNull(actor.Shadow);
        int shaded = 0;
        foreach (byte v in m.Cel.Pixels) if (v != m.Game.TransparentIndex) shaded++;
        using var layer = SKBitmap.FromImage(actor.Shadow);
        Assert.Equal(shaded, layer.Pixels.Count(c => c.Alpha == 255 && c.Red == 128));
        Assert.Null(AkosFrames.HiResPlan(costume.Data, frame, 255, false, remap, shadowLayer: true));
    }

    [Fact]
    public void The_game_view_draws_a_hi_res_cel_at_its_resolution_cut_by_its_plane_tinted_by_a_fade_and_shaded_by_the_game_s_shadow()
    {
        if (Game == null) return;
        using var m = new Mods();
        var costume = new ScriptStore(Root.Value) { CostumeMods = CostumeCelMods.Load(m.GameFile) }.Costume(140);
        var frame = AkosFrames.CelInPlace(costume.Data, 48);
        var shadows = new byte[8 * 3];
        Array.Fill(shadows, (byte)128);
        var picture = new ActorPicture(1, costume, frame, false, 255, 0, 0, 1, false, 0, 0, ShadowMode: 3);
        var actor = Assert.Single(RoomSceneBuilder.SceneActors([picture], 1, shadowFactors: shadows, indexed: true));
        Assert.NotNull(actor.HiRes);
        int w = actor.Width, h = actor.Height; // the frame's (its PNG covers it whole: no picture of its own)
        // The PNG is drawn live, through a matrix that puts its 4× pixels over the frame's picture.
        var step = Assert.Single(actor.HiRes.Steps);
        Assert.Equal(new SKSize(w * 4, h * 4), step.Art.Size);
        // Sent to the GPU ahead of its first draw: the cel, and the frame's own indices and base the tint reads.
        Assert.Equal([((ImageCelArt)step.Art).Image, actor.HiRes.Indices, actor.HiRes.Base], actor.HiRes.Pictures());
        Assert.Equal((0.25f, 0.25f, 0f, 0f), (step.Matrix.ScaleX, step.Matrix.ScaleY, step.Matrix.TransX, step.Matrix.TransY));
        var plan = AkosFrames.HiResPlan(costume.Data, frame, 255, false, shadowLayer: true);

        // The game's shadow is a layer, and the PNG leaves its shadow out for it.
        bool anyShadow = false;
        var akpl = m.Game.Palette.Span;
        foreach (byte v in m.Cel.Pixels) anyShadow |= v != m.Game.TransparentIndex && AkosFrames.Global(v, akpl, m.Game.IsPassthroughPalette) is > 0 and < 8;
        Assert.Equal(anyShadow, actor.Shadow != null);

        // A plane over the left half of the frame; the actor at the room's top left.
        var hides = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w / 2; x++) hides[y * w + x] = 255;
        var mask = SKImage.FromPixelCopy(new SKImageInfo(w, h, SKColorType.Alpha8, SKAlphaType.Premul), hides, w);
        SKBitmap Draw(byte[] screen)
        {
            var scene = new RoomScene { Width = w, Height = h, ZMasks = [mask], Palette = PaletteImages.Strip(screen), Actors = [actor with { X = 0, Y = 0 }] };
            var bitmap = new SKBitmap(w * 4, h * 4);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(4);
            scene.Draw(canvas, new SKSamplingOptions(SKFilterMode.Nearest));
            return bitmap;
        }
        using var lit = Draw(Screen(costume.Data));
        using var faded = Draw(Screen(costume.Data, 0.5));
        int shown = 0, cut = 0;
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                // A covered pixel with covered pixels all round (no blending with the edge) and nothing drawn after it.
                bool inside = true;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++) inside &= plan.Base[((y + dy) * w + x + dx) * 4 + 3] == 255;
                if (!inside) continue;
                var c = lit.GetPixel(x * 4 + 2, y * 4 + 2);
                if (x < w / 2)
                {
                    Assert.Equal(0, c.Alpha);
                    cut++;
                    continue;
                }
                // The PNG's own green, not the costume colour the cel came down to; half as bright in the fade.
                Assert.Equal((0, 255, 0, 255), (c.Red, c.Green, c.Blue, c.Alpha));
                var f = faded.GetPixel(x * 4 + 2, y * 4 + 2);
                Assert.InRange(f.Green, 110, 145);
                shown++;
            }
        Assert.True(shown > 10 && cut > 10, $"{shown} shown, {cut} cut");
    }

    [Fact]
    public void Mod_check_counts_a_hi_res_mod_s_costume_cels_at_its_scale()
    {
        if (Game == null) return;
        using var m = new Mods();
        var check = ModCheck.Run(Root.Value, m.GameFile);
        var up = check.Mods.Single(x => x.Id == "Upscaled");
        Assert.Contains(up.Lines, l => l.Text == "Replaces 1 costume cel in 1 costume at ×4 (drawn over any palette mod's).");
        var wide = check.Mods.Single(x => x.Id == "Wide");
        // The palette mod's cel 48 is drawn instead of by the hi-res one, which comes first.
        Assert.Contains(wide.Lines, l => l.Text.Contains("cel_048.png: another mod's cel is drawn instead"));
        Assert.Contains(wide.Lines, l => l.Text.StartsWith("Replaces 1 costume cel"));
    }

    [Fact]
    public void The_game_view_s_cel_lookup_never_decodes_it_loads_a_missing_cel_on_a_worker_and_keeps_it()
    {
        // A 4× cel of 2×1 game pixels: red, then the export's shadow.
        string dir = Directory.CreateTempSubdirectory("mmucs-trycel").FullName;
        try
        {
            string file = Path.Combine(dir, "cel_000.png");
            var rgba = new byte[8 * 4 * 4];
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 8; x++)
                {
                    int o = (y * 8 + x) * 4;
                    if (x < 4) (rgba[o], rgba[o + 3]) = (255, 255);
                    else rgba[o + 3] = 0x66;
                }
            using (var stream = File.Create(file)) PngWriter.Write(stream, 8, 4, rgba);
            var cel = new AkosHiResCel(file, 4, 2, 1, [true, false], [false, true]);

            using var loaded = new ManualResetEventSlim();
            void onLoaded() => loaded.Set();
            HiResImages.Loaded += onLoaded;
            try
            {
                Assert.False(HiResImages.TryCel(cel, out var none)); // not kept: asked for, not decoded here
                Assert.Null(none);
                Assert.True(loaded.Wait(TimeSpan.FromSeconds(10)));
                for (int i = 0; i < 100 && HiResImages.Loading; i++) Thread.Sleep(10);
                Assert.True(HiResImages.TryCel(cel, out var image));
                Assert.Equal((8, 4), (image.Width, image.Height));
                Assert.Same(image, HiResImages.Cel(cel)); // the one kept
                // The shadow's pixels are left to the game's shadow: see-through in the picture drawn.
                using var bitmap = SKBitmap.FromImage(image);
                Assert.Equal(255, bitmap.GetPixel(0, 0).Alpha);
                Assert.Equal(0, bitmap.GetPixel(6, 0).Alpha);
            }
            finally { HiResImages.Loaded -= onLoaded; }
        }
        finally { Directory.Delete(dir, true); }
    }
}
