using MMUCS.Core.Scumm;
using MMUCS.Runtime.Scripts;
using Xunit;

namespace MMUCS.Runtime.Tests;

/// <summary>
/// The screen's colours as ScummVM's v8 engine keeps them: intensity and saturation scale the room's own
/// colours (the darken base), not the scaled ones, so a fade comes back to the room; single colours set
/// the base too; transforms step once a frame; shadow tables and remapped costumes pick the nearest
/// colour. With the game (MMUCS_GAME), room 9's light and global 130's fade from black.
/// </summary>
public class PaletteTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private static byte[] Ramp()
    {
        var rgb = new byte[768];
        for (int i = 0; i < 256; i++) (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) = ((byte)i, (byte)(255 - i), 200);
        return rgb;
    }

    [Fact]
    public void Intensity_scales_the_room_s_colours_and_comes_back_to_them()
    {
        var p = new ScreenPalette();
        p.Set(Ramp());
        int version = p.Version;
        p.Darken(0, 0, 0, 24, 255);
        Assert.Equal(((byte)0, (byte)0, (byte)0), p[100]);
        Assert.Equal(((byte)10, (byte)245, (byte)200), p[10]); // outside the range
        Assert.True(p.Version > version);
        p.Darken(128, 255, 510, 24, 255); // from the base, not from black; at most 255
        Assert.Equal(((byte)(100 * 128 / 255), (byte)155, (byte)255), p[100]);
        p.Darken(255, 255, 255, 24, 255);
        Assert.Equal(((byte)100, (byte)155, (byte)200), p[100]);

        version = p.Version;
        p.Darken(255, 255, 255, 24, 255); // nothing changes: the version stays
        Assert.Equal(version, p.Version);

        p.SetColour(100, 40, 80, 120); // a set colour is the new base
        p.Darken(128, 128, 128, 100, 100);
        Assert.Equal(((byte)20, (byte)40, (byte)60), p[100]);
    }

    [Fact]
    public void Intensity_is_kept_per_colour_for_black_colours_too()
    {
        var p = new ScreenPalette();
        var rgb = Ramp();
        rgb[50 * 3] = rgb[50 * 3 + 1] = rgb[50 * 3 + 2] = 0; // a black colour: dimming it changes no colour
        p.Set(rgb);
        Assert.All(p.Intensity, b => Assert.Equal(255, b));

        int version = p.Version;
        p.Darken(0, 0, 0, 24, 255);
        Assert.True(p.Version > version);
        Assert.Equal([0, 0, 0], p.Intensity[(50 * 3)..(50 * 3 + 3)]);
        Assert.Equal([0, 0, 0], p.Intensity[(100 * 3)..(100 * 3 + 3)]);
        Assert.Equal([255, 255, 255], p.Intensity[(10 * 3)..(10 * 3 + 3)]); // the game's fixed colours stay lit

        // Only a black colour brought back: no colour changes, but the intensity does, and so does the version.
        p.Darken(0, 0, 0, 24, 255);
        version = p.Version;
        p.Darken(255, 128, 510, 50, 50);
        Assert.True(p.Version > version);
        Assert.Equal([255, 128, 255], p.Intensity[(50 * 3)..(50 * 3 + 3)]);

        p.SetColour(100, 1, 2, 3); // a set colour shows as it is
        Assert.Equal([255, 255, 255], p.Intensity[(100 * 3)..(100 * 3 + 3)]);
        p.Set(Ramp()); // and so does a new palette
        Assert.All(p.Intensity, b => Assert.Equal(255, b));
    }

    [Fact]
    public void Saturation_turns_grey_and_a_transform_moves_over_frames()
    {
        var p = new ScreenPalette();
        p.Set(Ramp());
        p.Desaturate(255, 0, 255, 50, 50); // no saturation: grey (to 1, the engine's integer HLS) at the colour's lightness
        var (r, g, b) = p[50];
        Assert.True(Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 1, $"{r},{g},{b}");
        p.Desaturate(255, 255, 255, 50, 50); // unscaled: the colour again, to the engine's rounding
        Assert.InRange(p[50].R, 48, 52);

        var target = new byte[768];
        p.StartTransform(target, 0, 10, 4);
        Assert.True(p.IsTransforming);
        p.Step();
        Assert.Equal(6, p[8].R); // 8 → 0 a quarter of the way
        for (int i = 0; i < 3; i++) p.Step();
        Assert.Equal(((byte)0, (byte)0, (byte)0), p[8]);
        Assert.Equal(((byte)10, (byte)245, (byte)200), p[10]); // the end isn't included
        Assert.False(p.IsTransforming);
    }

    [Fact]
    public void Shadow_tables_and_remapped_colours_pick_the_nearest_screen_colour()
    {
        var p = new ScreenPalette();
        var rgb = new byte[768];
        for (int i = 0; i < 256; i++) rgb[i * 3] = rgb[i * 3 + 1] = rgb[i * 3 + 2] = (byte)i;
        p.Set(rgb);
        Assert.Equal(128, p.Nearest(128, 128, 128));
        Assert.Equal(24, p.Nearest(0, 0, 0)); // 0–23 are never picked
        p.SetShadow(6, 128, 128, 128, 0, 229);
        Assert.Equal(100, p.Shadows[6 * 256 + 200]);
        Assert.Equal(240, p.Shadows[6 * 256 + 240]); // outside the range: itself
    }

    [Fact]
    public void A_shadow_table_keeps_the_colours_it_changes_and_a_save_from_before_finds_them_from_the_tables()
    {
        var p = new ScreenPalette();
        Assert.Equal(new byte[] { 0, 255 }, p.ShadowRanges[4..6]); // a cleared table: every colour to black
        p.SetShadow(2, 126, 156, 148, 231, 255); // room 71's blob: the actors' colours only
        p.SetShadow(6, 190, 190, 190, 0, 229);
        Assert.Equal(new byte[] { 231, 255 }, p.ShadowRanges[4..6]);
        Assert.Equal(new byte[] { 0, 229 }, p.ShadowRanges[12..14]);
        p.ClearShadows();
        Assert.All(p.ShadowRanges.Chunk(2), r => Assert.Equal(new byte[] { 0, 255 }, r));

        // A save from before the ranges were kept has only the tables: each one's first and last colour not left as it was.
        var old = new ScreenPalette();
        for (int t = 0; t < ScreenPalette.ShadowSlots; t++)
            for (int i = 0; i < 256; i++) old.Shadows[t * 256 + i] = (byte)i;
        for (int i = 231; i <= 255; i++) old.Shadows[2 * 256 + i] = 40;
        Assert.Equal(new byte[] { 231, 255 }, old.ShadowRanges[4..6]);
        Assert.Equal(new byte[] { 0, 255 }, old.ShadowRanges[6..8]); // one that changes nothing
    }

    [Fact]
    public void A_shadow_table_over_256_brightens_as_light()
    {
        var p = new ScreenPalette();
        p.SetShadow(2, 550, 550, 550, 0, 255); // room 20's spotlight beams
        p.SetShadow(6, 189, 189, 189, 0, 255);
        Assert.Equal(new byte[] { 255, 255, 255 }, p.ShadowFactors[6..9]);
        Assert.Equal(new byte[] { 137, 137, 137 }, p.ShadowGains[6..9]); // dodge by 137/255: ×550/256
        Assert.Equal(new byte[] { 0, 0, 0 }, p.ShadowGains[18..21]);     // a shadow: no gain
        Assert.Equal(188, p.ShadowFactors[18]);
    }

    [Fact]
    public void A_table_that_brightens_some_channels_darkens_the_others()
    {
        var p = new ScreenPalette();
        p.SetShadow(4, 2100, 2100, 0, 0, 255); // room 58's firefly glow: brighter, and no blue
        var shadow = new AkosShadow(3, p.ShadowFactors, p.ShadowGains);
        shadow.Start(1, 1);
        shadow.Shade(0, 4);
        Assert.Equal(new byte[] { 255, 255, 0, 255 }, shadow.Image.Data);  // blue multiplied out
        Assert.Equal(0, shadow.Light.Data[2]);                              // red and green dodged
        Assert.True(shadow.Light.Data[0] > 200);
    }

    [Fact]
    public void A_room_change_turns_the_shadow_tables_black()
    {
        var code = new Asm()
            .Push(0).Push(108).Push(4).Push(2100).Push(2100).Push(0).Push(0).Push(255).Push(7).Op(0xba) // build-palette-shadow 4
            .End().Global(1);
        var vm = new ScriptVm(ScriptStore.Of(code), new VmState(GameLimits.Comi));
        vm.Palette.Set(Ramp());
        vm.RunScript(1);
        Assert.NotEqual(0, vm.Palette.ShadowGains[12]);
        vm.StartScene(0);
        Assert.All(vm.Palette.ShadowGains, g => Assert.Equal(0, g));
        Assert.All(vm.Palette.ShadowFactors, f => Assert.Equal(0, f));
        Assert.All(vm.Palette.Shadows, c => Assert.Equal(0, c));
    }

    [Fact]
    public void Room_20_s_spotlight_beams_draw_as_light_not_shadow()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var data = new ScriptStore(root).Costume(107).Data;
        var frame = AkosFrames.Compose(data, 14 * 8 + 4); // a beam (anim 14), facing south
        var p = new ScreenPalette();
        p.SetShadow(2, 550, 550, 550, 0, 255);
        var lit = new AkosShadow(3, p.ShadowFactors, p.ShadowGains);
        AkosFrames.Render(data, frame, out _, out _, shadow: lit);
        Assert.Null(lit.Image);
        Assert.NotNull(lit.Light);

        var shaded = new AkosShadow(3, p.ShadowFactors); // without the gains, as before: a shade that does nothing
        AkosFrames.Render(data, frame, out _, out _, shadow: shaded);
        Assert.NotNull(shaded.Image);
        Assert.Null(shaded.Light);
    }

    [Fact]
    public void Room_instructions_change_the_screen_s_colours()
    {
        var code = new Asm()
            .Push(1).Push(2).Push(3).Push(40).Sub(0xab, 0x52)                      // room palette 40 is rgb 1,2,3
            .Push(0).Push(0).Push(255).Push(100).Push(110).Sub(0xab, 0x58)         // palette-intensity 0,0,255 slots 100 to 110
            .Push(0).Push(108).Push(6).Push(128).Push(128).Push(128).Push(0).Push(229).Push(7).Op(0xba) // build-palette-shadow
            .End().Global(1);
        var vm = new ScriptVm(ScriptStore.Of(code), new VmState(GameLimits.Comi));
        var faults = new List<ScriptFault>();
        vm.Faulted += faults.Add;
        vm.Palette.Set(Ramp());
        vm.RunScript(1);
        Assert.Empty(faults);
        Assert.Empty(vm.UnhandledCounts);
        Assert.Equal(((byte)1, (byte)2, (byte)3), vm.Palette[40]);
        Assert.Equal(((byte)0, (byte)0, (byte)200), vm.Palette[105]);
        Assert.Equal(((byte)99, (byte)156, (byte)200), vm.Palette[99]);
        Assert.NotEqual(200, vm.Palette.Shadows[6 * 256 + 200]);
    }

    [Fact]
    public void Room_9_fades_in_from_black_and_lights_guybrush_by_the_lamp()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var vm = new ScriptVm(new ScriptStore(root), new VmState(GameLimits.Read(root)));
        var faults = new List<ScriptFault>();
        vm.Faulted += faults.Add;
        vm.Boot();
        var loop = new FrameLoop(vm);
        for (int i = 0; i < 60; i++) loop.Tick();
        var hard = vm.RoomObjects.First(o => o.Id == 1364); // Mega-Monkey
        loop.Mouse = (hard.X + hard.Width / 2, hard.Y + hard.Height / 2);
        loop.Press(MouseButton.Left);
        for (int i = 0; i < 6; i++) loop.Tick();
        loop.Release(MouseButton.Left);
        for (int i = 0; i < 60 * 120 && !vm.IsScriptRunning(130); i++) loop.Tick();
        Assert.True(vm.IsScriptRunning(130));

        // Global 130 blacks out room 9 and raises it 6 a frame to 252, the lamp's slots warm and dimmer.
        var room = vm.RoomPalettes(9)[0];
        int Level(int slot) => room[slot * 3] == 0 ? -1 : vm.Palette.Current[slot * 3] * 255 / room[slot * 3];
        for (int i = 0; i < 60 * 30 && vm.CurrentRoom != 9; i++) loop.Tick();
        var levels = new List<int>();
        for (int i = 0; i < 60 * 15; i++)
        {
            loop.Tick();
            if (levels.Count == 0 || levels[^1] != Level(100)) levels.Add(Level(100));
        }
        Assert.Equal(9, vm.CurrentRoom);
        Assert.True(levels.Count > 10, string.Join(",", levels));
        Assert.True(levels.Zip(levels.Skip(1)).All(p => p.First <= p.Second), string.Join(",", levels)); // only ever brighter
        Assert.InRange(levels[^1], 250, 253);
        Assert.InRange(Level(240), 195, 205); // the lamp's red: 200 of 255
        Assert.True(vm.Palette.Current[240 * 3 + 2] < room[240 * 3 + 2] * 140 / 255); // and its blue, 130
        Assert.Empty(faults);
    }
}
