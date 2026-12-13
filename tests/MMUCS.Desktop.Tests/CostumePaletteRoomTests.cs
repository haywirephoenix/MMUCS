using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core;
using MMUCS.Core.Scumm;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>
/// A costume is drawn in the palettes of the room the scripts show it in (<see cref="RoomPalettes.ShownIn"/>), not of the
/// room it's kept in when that's another: the ship (costume 169) is kept in room 30 (voodoo-i), but global script 226 loads
/// room 14 (fortbase) and dresses actor 12 in it. In room 30's colours it was orange and olive, so its export, and the hi-res
/// mod upscaled from it, were too. Its pixels are palette indices as they are (a passthrough costume), so the colours are
/// the room's; a costume with its own colours (RGBS) keeps them wherever it's drawn.
/// </summary>
public class CostumePaletteRoomTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private static IEnumerable<byte> Push(int v) => new byte[] { 0x01 }.Concat(BitConverter.GetBytes(v));

    /// <summary>"actor A costume C" as v8 code: setCurActor, then setCostume.</summary>
    private static IEnumerable<byte> Dress(int actor, int costume) =>
        Push(actor).Concat(new byte[] { 0xAC, 0x7A }).Concat(Push(costume)).Concat(new byte[] { 0xAC, 0x64 });

    private static IEnumerable<byte> LoadRoom(int room) => Push(room).Append((byte)0x9D);

    private static IEnumerable<byte> CameraFollow(int actor) => Push(actor).Append((byte)0x8D);

    [Fact]
    public void A_costume_dressed_after_a_room_is_loaded_is_given_that_room()
    {
        var code = new byte[8].Concat(Dress(1, 15)).Concat(LoadRoom(14)).Concat(Dress(12, 169)).Concat(LoadRoom(53)).Concat(Dress(12, 377)).ToArray();
        var sets = RoomActors.CostumesAfterLoadRoom(code);
        Assert.Equal([(15, (int?)null), (169, 14), (377, 53)], sets);
    }

    [Fact]
    public void A_camera_follow_after_the_load_leaves_the_room_unknown()
    {
        // Script 179: current-room 89 (the comb), camera-follow 1 back to Guybrush's room, then Rottingham in costume 128.
        var code = new byte[8].Concat(LoadRoom(89)).Concat(CameraFollow(1)).Concat(Dress(2, 128)).ToArray();
        Assert.Equal([(128, (int?)null)], RoomActors.CostumesAfterLoadRoom(code));
    }

    [Fact]
    public void The_ship_kept_in_room_30_is_drawn_in_room_14_s_palette_and_guybrush_s_costumes_in_their_own()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var palettes = RoomPalettes.For(root);
        Assert.Equal(14, palettes.ShownIn(169));
        // Global scripts dress Guybrush in 15 wherever he is, as well as after loading room 33.
        Assert.Null(palettes.ShownIn(15));
        // Script 179 shows room 89's comb, then follows Guybrush back to the barber's (21) and dresses Rottingham in 128 there.
        Assert.Null(palettes.ShownIn(128));

        var ship = RoomActors.CostumeBlock(root, 169);
        Assert.Equal(14, (int)AkosParser.PaletteRoom(ship).GetMetaDataDict()[MetaValue.From(ScummMeta.LFLF.roomNo)]);
        var fortbase = AkosParser.PaletteRoom(ship).FindChild(ScummTag.ROOM).FindChildrenRecursive(ScummTag.APAL)[0];
        var colours = ScummDecoders.ExtractPalette(fortbase);
        // Its pixels are the room palette's indices (a passthrough costume), so it's drawn in room 14's colours.
        var d = AkosParser.Parse(ship);
        Assert.True(d.IsPassthroughPalette);
        for (int i = 0; i < 255; i++) Assert.Equal(colours[i], d.ResolvedColors[i]);
    }

    [Fact]
    public void A_local_colour_that_is_the_palette_s_black_is_exported_opaque()
    {
        // Costume 318 (Goodsoup hungover, room 61) draws its outlines in local 1, which its AKPL makes global 0: black. Global
        // 0 was made see-through as the colours were resolved (meant for local 0, the see-through one), so every export of
        // its cels, and the hi-res mod upscaled from them, had gaps for outlines.
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var d = AkosParser.Parse(RoomActors.CostumeBlock(root, 318));
        Assert.False(d.IsPassthroughPalette);
        Assert.Equal(0, d.Palette.Span[1]);
        Assert.Equal(1f, d.ResolvedColors[0].A);
        var cel = AkosCelCache.GetCachedCelAsync(d, 0, bakeImages: true, cacheDisabled: true, default).GetAwaiter().GetResult();
        var image = IndexedRenderer.RenderWithConfig(cel.ShaderDataImage, d.ResolvedColors, new CelExportConfig());
        var surface = AkosDecoders.DecodeCel(d, 0, default);
        var rgba = image.GetData();
        int black = 0;
        for (int i = 0; i < surface.Pixels.Length; i++)
        {
            byte local = surface.Pixels[i];
            int global = AkosFrames.Global(local, d.Palette.Span, false);
            // See-through, the export's 40% shadow (globals 1–7), or opaque.
            Assert.Equal(local == d.TransparentIndex ? 0 : global is > 0 and < 8 ? 102 : 255, rgba[i * 4 + 3]);
            if (surface.Pixels[i] == 1) { black++; Assert.Equal((0, 0, 0), (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2])); }
        }
        Assert.True(black > 100, $"{black} black pixels");
    }

    [Fact]
    public void Stans_desk_and_paper_are_in_the_office_s_palette_and_the_crypt_s_coffins_in_the_room_s()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var palettes = RoomPalettes.For(root);
        // stancrpt's entry (local 2012) sets palette 1 for the office and turns the paper on; his office cutscenes
        // (locals 2007 and 2008) turn on the desk with the paper, and nothing sets palette 0 again.
        Assert.Equal(1, palettes.Object(69, "stans-office"));
        Assert.Equal(1, palettes.Object(69, "generic-paper-object"));
        Assert.Equal(1, palettes.Object(69, "stans-crypt-desk-anim-object"));
        // Turned on by the entry in palette 0, before the office is there.
        Assert.Equal(0, palettes.Object(69, "guybrushs-animation-coffin"));
        Assert.Equal(0, palettes.Object(69, "stans-crypt-cemetery-door"));
    }
}
