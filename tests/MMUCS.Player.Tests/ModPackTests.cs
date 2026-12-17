using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// Packed mod folders (<see cref="ModPack"/>, <see cref="ModPacker"/>): a folder's sheets and PNGs go into one pack, read
/// at their own paths with the same pixels (but nothing kept under alpha 0), a file in the folder comes before the pack's,
/// and unpacking gives them back.
/// </summary>
public class ModPackTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-mod-pack-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static void Png(string file, int w, int h, Func<int, int, uint> pixel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint c = pixel(x, y);
                int o = (y * w + x) * 4;
                (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
            }
        using var f = File.Create(file);
        PngWriter.Write(f, w, h, rgba);
    }

    /// <summary>A pattern with every kind of pixel: see-through, faint, an upscaler's near-opaque, half, shadow-dark and opaque.</summary>
    private static uint Pattern(int x, int y, int seed) =>
        ((x + y + seed) % 6) switch
        {
            0 => 0u,
            1 => 0x05FF0000u,
            2 => 0xFA00FF00u | (uint)(x * 7 & 0xFF),
            3 => 0x80123456u,
            4 => 0x66000000u,
            _ => 0xFF000000u | (uint)((x * 31 + y * 17 + seed) & 0xFFFFFF),
        };

    /// <summary>A 2× costume folder: a sheet of cel_000 and cel_001, a lone cel_002, and meta.json drawing cel_001 over the game's.</summary>
    private string Costume()
    {
        string dir = Path.Combine(_dir, "rooms", "001_logo", "costumes", "akos_0");
        const int LW = 20, LH = 10, S = 2;
        Png(Path.Combine(dir, "sheet.png"), LW * S, LH * S, (x, y) => Pattern(x, y, 1));
        SpriteSheet.WriteLayout(Path.Combine(dir, "sheet" + SpriteSheet.LayoutExtension), new SpriteSheet.Layout("costume", LW, LH,
            [new SpriteSheet.Rect("cel_000.png", 2, 2, 5, 4), new SpriteSheet.Rect("cel_001.png", 10, 1, 6, 7)]));
        Png(Path.Combine(dir, "cel_002.png"), 8, 6, (x, y) => x == 3 && y == 3 ? 0x01000000u : Pattern(x, y, 2));
        CostumeCelMods.SaveOffsets(dir, new Dictionary<string, (int, int)> { ["cel_001"] = (0, 0) }, overGame: true);
        return dir;
    }

    /// <summary>Pixels as packing leaves them: the same, but nothing kept under alpha 0 (<see cref="ModPacker.Clean"/>).</summary>
    private static uint[] Shown(uint[] argb) => [.. argb.Select(c => c >> 24 == 0 ? 0u : c)];

    private static Dictionary<string, (int W, int H, uint[] Argb)> Images(string dir, params string[] names) =>
        names.ToDictionary(n => n, n => ModSheets.Load(Path.Combine(dir, n)) is var p ? (p.Width, p.Height, p.ToArgb()) : default);

    [Fact]
    public void A_packed_folder_reads_the_same_pixels_and_cels_as_its_files_did_and_unpacks_to_them()
    {
        string dir = Costume();
        string[] names = ["cel_000.png", "cel_001.png", "cel_002.png"];
        var before = Images(dir, names);
        var frames = ModSheets.In(dir).Frames;
        var smallBefore = names.Select(n => Small(dir, n)).ToList();

        var packed = ModPacker.Pack(dir, 2);
        Assert.Empty(packed.Problems);
        Assert.Equal(3, packed.Images);
        Assert.Equal([ModPack.FileName, "meta.json"], [.. Directory.EnumerateFiles(dir).Select(Path.GetFileName).Order()]);

        Assert.Empty(ModSheets.In(dir).Problems);
        Assert.Equal(before.Keys.Order(), ModSheets.In(dir).Frames.Keys.Order());
        foreach (var n in names)
        {
            Assert.True(ModSheets.Exists(Path.Combine(dir, n)));
            var after = ModSheets.Load(Path.Combine(dir, n));
            Assert.Equal(before[n].W, after.Width);
            Assert.Equal(before[n].H, after.Height);
            Assert.Equal(Shown(before[n].Argb), after.ToArgb());
            Assert.Equal(frames.GetValueOrDefault(n)?.Scale ?? 2, ModSheets.Find(Path.Combine(dir, n))!.Scale);
        }
        // The game-pixel cels the pack keeps are those reading the pixels works out.
        for (int i = 0; i < names.Length; i++)
        {
            var entry = ModSheets.Find(Path.Combine(dir, names[i]))!.Packed!;
            var small = ModPack.Small(entry, 2, names[i] == "cel_001.png");
            Assert.NotNull(small);
            Same(smallBefore[i], small);
            Assert.Null(ModPack.Small(entry, 2, names[i] != "cel_001.png")); // worked out for the other: not used
        }

        var unpacked = ModPacker.Unpack(dir);
        Assert.Empty(unpacked.Problems);
        Assert.False(File.Exists(Path.Combine(dir, ModPack.FileName)));
        Assert.True(File.Exists(Path.Combine(dir, "sheet.png")));
        Assert.True(File.Exists(Path.Combine(dir, "cel_002.png")));
        foreach (var n in names) Assert.Equal(Shown(before[n].Argb), ModSheets.Load(Path.Combine(dir, n)).ToArgb());
    }

    private static CostumeCelMods.Small Small(string dir, string name)
    {
        var png = ModSheets.Load(Path.Combine(dir, name));
        var argb = png.ToArgb();
        var erased = name == "cel_001.png" ? ModOverlay.TakeErased(argb) : null;
        return CostumeCelMods.DownScale(argb, png.Width, png.Height, 2, erased);
    }

    private static void Same(CostumeCelMods.Small a, CostumeCelMods.Small b)
    {
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        Assert.Equal(a.Argb, b.Argb);
        Assert.Equal(a.Covers, b.Covers);
        Assert.Equal(a.Shadow, b.Shadow);
        Assert.Equal(a.Erased, b.Erased);
    }

    [Fact]
    public void A_rooms_background_is_packed_in_its_folder_and_its_picture_unpacked_from_there_the_same()
    {
        string room = Path.Combine(_dir, "rooms", "015_town"), file = Path.Combine(room, ModPacker.BackgroundFile);
        Png(file, 64, 24, (x, y) => Pattern(x, y, 3));
        var (W, H, Argb) = Images(room, ModPacker.BackgroundFile)[ModPacker.BackgroundFile];
        Assert.Contains(room, ModPacker.Folders(_dir));

        ModPacker.PackMod(_dir, 4);

        Assert.False(File.Exists(file));
        Assert.True(File.Exists(Path.Combine(room, ModPack.FileName)));
        Assert.True(ModSheets.Exists(file)); // as HiResMods.Background finds it
        var picture = HiResImages.Get(file);
        Assert.NotNull(picture);
        Assert.Equal(Premultiplied(Argb), Read(picture, 64, 24));
    }

    [Fact]
    public void A_file_put_in_a_packed_folder_comes_first_and_packing_again_takes_it_in()
    {
        string dir = Costume();
        ModPacker.Pack(dir, 2);
        Png(Path.Combine(dir, "cel_000.png"), 4, 4, (_, _) => 0xFF0000FFu);
        Png(Path.Combine(dir, "cel_003.png"), 2, 2, (_, _) => 0xFF00FF00u);
        Assert.Equal(0xFF0000FFu, ModSheets.Load(Path.Combine(dir, "cel_000.png")).ToArgb()[0]);
        Assert.True(ModSheets.Exists(Path.Combine(dir, "cel_001.png")));

        var again = ModPacker.Pack(dir, 2);
        Assert.Empty(again.Problems);
        Assert.False(File.Exists(Path.Combine(dir, "cel_000.png")));
        Assert.Equal(0xFF0000FFu, ModSheets.Load(Path.Combine(dir, "cel_000.png")).ToArgb()[0]);
        Assert.Equal(0xFF00FF00u, ModSheets.Load(Path.Combine(dir, "cel_003.png")).ToArgb()[0]);
        Assert.Equal(4, ModSheets.Load(Path.Combine(dir, "cel_000.png")).Width);

        // Unpacked, the sheet comes back whole, and the lone cel_000 (which came first) with it.
        ModPacker.Unpack(dir);
        Assert.True(File.Exists(Path.Combine(dir, "sheet.png")));
        Assert.Equal(0xFF0000FFu, ModSheets.Load(Path.Combine(dir, "cel_000.png")).ToArgb()[0]);
    }

    [Fact]
    public void Unpacking_with_the_players_png_encoder_gives_the_same_pixels()
    {
        string dir = Costume();
        string[] names = ["cel_000.png", "cel_001.png", "cel_002.png"];
        var before = Images(dir, names);
        ModPacker.Pack(dir, 2);
        ModPacker.Encoder = HiResImages.EncodePng;
        try { ModPacker.Unpack(dir); }
        finally { ModPacker.Encoder = null; }
        foreach (var n in names) Assert.Equal(Shown(before[n].Argb), ModSheets.Load(Path.Combine(dir, n)).ToArgb());
    }

    /// <summary>An upscaler's leftovers: colour under alpha 0, a faint pixel, "opaque" at 254, an eraser, and drawn pixels.</summary>
    private static uint Leftovers(int x, int y) =>
        ((x * 3 + y) % 7) switch
        {
            0 or 1 => 0x00000000u | (uint)((x * 977 + y * 131) & 0xFFFFFF),
            2 => 0x05FF8800u,
            3 => 0xFE000000u | (uint)((x * 31 + y * 7) & 0xFFFFFF),
            4 => x == 5 ? 0x01000000u : 0x80123456u,
            5 => 0x66000000u,
            _ => 0xFF000000u | (uint)((x * 31 + y * 17) & 0xFFFFFF),
        };

    [Fact]
    public void Packing_cleans_what_the_game_never_shows_and_reads_back_as_the_files_did()
    {
        string dir = Path.Combine(_dir, "rooms", "001_logo", "costumes", "akos_0");
        Png(Path.Combine(dir, "sheet.png"), 40, 20, Leftovers);
        SpriteSheet.WriteLayout(Path.Combine(dir, "sheet" + SpriteSheet.LayoutExtension), new SpriteSheet.Layout("costume", 20, 10,
            [new SpriteSheet.Rect("cel_000.png", 2, 2, 6, 5)]));
        Png(Path.Combine(dir, "cel_001.png"), 12, 10, Leftovers);
        CostumeCelMods.SaveOffsets(dir, new Dictionary<string, (int, int)> { ["cel_001"] = (0, 0) }, overGame: true);
        string[] names = ["cel_000.png", "cel_001.png"];
        var before = Images(dir, names);
        var smallBefore = names.Select(n => Small(dir, n)).ToList();
        Assert.Contains(before["cel_001.png"].Argb, c => c >> 24 == 0 && c != 0);

        Assert.Empty(ModPacker.Pack(dir, 2).Problems);

        Assert.True(ModPack.Open(Path.Combine(dir, ModPack.FileName)).Cleaned);
        for (int i = 0; i < names.Length; i++)
        {
            // Read as the files were (a sheet's alpha tidied as it's read), but nothing left under alpha 0.
            var after = ModSheets.Load(Path.Combine(dir, names[i])).ToArgb();
            Assert.Equal(Shown(before[names[i]].Argb), after);
            var entry = ModSheets.Find(Path.Combine(dir, names[i]))!.Packed!;
            Same(smallBefore[i], ModPack.Small(entry, 2, names[i] == "cel_001.png")!);
            Same(smallBefore[i], CostumeCelMods.DownScale(after, before[names[i]].W, before[names[i]].H, 2,
                names[i] == "cel_001.png" ? ModOverlay.TakeErased(after) : null));
        }
        // A sheet's image is stored tidied; a lone PNG's alpha is kept as drawn (its eraser and its 254s too).
        var sheetPixels = ModPack.Pixels(ModSheets.Find(Path.Combine(dir, "cel_000.png"))!.Packed!);
        Assert.DoesNotContain(sheetPixels, c => c >> 24 is > 0 and <= ModSheets.AlphaFloor or >= ModSheets.AlphaCeiling and < 255);
        var lonePixels = ModPack.Pixels(ModSheets.Find(Path.Combine(dir, "cel_001.png"))!.Packed!);
        Assert.Contains(lonePixels, c => c >> 24 == 0xFE);
        Assert.Contains(lonePixels, ModOverlay.Erases);
    }

    [Fact]
    public void An_older_pack_is_cleaned_when_its_mod_is_packed_again_and_then_left_alone()
    {
        string dir = Path.Combine(_dir, "rooms", "001_logo", "costumes", "akos_0");
        Directory.CreateDirectory(dir);
        const int W = 96, H = 64;
        var dirty = new uint[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                dirty[y * W + x] = Leftovers(x, y);
        var entry = new ModPack.Entry { Name = "cel_000.png", Scale = 2, W = W / 2, H = H / 2, Width = W, Height = H };
        ModPack.Write(Path.Combine(dir, ModPack.FileName), [], [new ModPack.Item(entry, ModPack.PackPixels(dirty), null)], version: 1);
        Assert.False(ModPack.Open(Path.Combine(dir, ModPack.FileName)).Cleaned);
        Assert.Equal((1, 0, 1, 0), ModPacker.State(_dir));

        var result = ModPacker.PackMod(_dir, 2);

        Assert.Empty(result.Problems);
        Assert.Equal(1, result.Folders);
        Assert.True(result.BytesAfter < result.BytesBefore);
        var pack = ModPack.Open(Path.Combine(dir, ModPack.FileName));
        Assert.True(pack.Cleaned);
        Assert.Equal(Shown(dirty), ModPack.Pixels(pack.Entries.Single()));
        Assert.Equal((1, 0, 0, 0), ModPacker.State(_dir));
        Assert.Equal(0, ModPacker.PackMod(_dir, 2).Folders);
    }

    [Fact]
    public void An_opaque_background_is_kept_without_its_alpha_and_reads_back_the_same_and_so_does_an_older_packs()
    {
        static uint Opaque(int x, int y) => 0xFF000000u | (uint)((x * 977 + y * 131 + x * y) & 0xFFFFFF);
        const int W = 64, H = 24;
        var expected = new uint[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                expected[y * W + x] = Opaque(x, y);

        // Packed from its PNG.
        string room = Path.Combine(_dir, "rooms", "015_town"), file = Path.Combine(room, ModPacker.BackgroundFile);
        Png(file, W, H, Opaque);
        ModPacker.PackMod(_dir, 4);
        var entry = ModSheets.Find(file)!.Packed!;
        Assert.True(entry.Opaque);
        Assert.True(entry.PixelsLength < ModPack.PackPixels(expected).Length);
        Assert.Equal(expected, ModPack.Pixels(entry));
        Assert.Equal(expected, ModSheets.Load(file).ToArgb());
        var picture = HiResImages.Get(file);
        Assert.NotNull(picture);
        var argb = new uint[W * H];
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(argb, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            Assert.True(picture.ReadPixels(new SkiaSharp.SKImageInfo(W, H, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul), pinned.AddrOfPinnedObject(), W * 4));
        }
        finally { pinned.Free(); }
        Assert.Equal(expected, argb);

        // An older pack of it, its alpha kept: packing again leaves it out.
        string other = Path.Combine(_dir, "rooms", "014_fortbase");
        Directory.CreateDirectory(other);
        var old = new ModPack.Entry { Name = ModPacker.BackgroundFile, Scale = 4, W = W / 4, H = H / 4, Width = W, Height = H };
        ModPack.Write(Path.Combine(other, ModPack.FileName), [], [new ModPack.Item(old, ModPack.PackPixels(expected), null)], version: 1);
        Assert.Equal(1, ModPacker.PackMod(_dir, 4).Folders);
        var repacked = ModPack.Open(Path.Combine(other, ModPack.FileName)).Entries.Single();
        Assert.True(repacked.Opaque);
        Assert.Equal(expected, ModPack.Pixels(repacked));
    }

    [Fact]
    public void A_sheets_image_is_tidied_as_its_read_only_from_an_older_pack_a_newer_one_having_been_tidied_as_it_was_packed()
    {
        // From an older pack: as it was drawn, tidied as it's read, in the game view's picture too.
        string dir = Path.Combine(_dir, "rooms", "001_logo", "objects");
        Directory.CreateDirectory(dir);
        uint[] drawn = [0xFE112233u, 0x05445566u, 0x80778899u, 0xFFAABBCCu];
        uint[] tidied = [0xFF112233u, 0x00445566u, 0x80778899u, 0xFFAABBCCu];
        var entry = new ModPack.Entry { Name = "obj.png", Sheet = 0, X = 0, Y = 0, W = 2, H = 2, Scale = 1, Width = 2, Height = 2 };
        string layout = "{ \"width\": 2, \"height\": 2 }";
        ModPack.Write(Path.Combine(dir, ModPack.FileName), [new ModPack.Sheet("sheet.png", layout, 1)], [new ModPack.Item(entry, ModPack.PackPixels(drawn), null)], version: 1);
        var old = ModSheets.Find(Path.Combine(dir, "obj.png"))!.Packed!;
        Assert.True(old.TidyOnRead);
        Assert.Equal(drawn, ModPack.Pixels(old));
        Assert.Equal(tidied, ModSheets.Load(Path.Combine(dir, "obj.png")).ToArgb());
        Assert.Equal(Premultiplied(tidied), Read(HiResImages.Get(Path.Combine(dir, "obj.png"))!, 2, 2));

        // Packed again: tidied (and cleaned) in the pack, so read as it is.
        ModPacker.PackMod(_dir, 1);
        var cleaned = ModSheets.Find(Path.Combine(dir, "obj.png"))!.Packed!;
        Assert.False(cleaned.TidyOnRead);
        Assert.Equal(Shown(tidied), ModPack.Pixels(cleaned));
        Assert.Equal(Shown(tidied), ModSheets.Load(Path.Combine(dir, "obj.png")).ToArgb());
    }

    /// <summary>Pixels as the game view keeps a picture's (<see cref="HiResImages.Premultiply"/>).</summary>
    private static uint[] Premultiplied(uint[] argb)
    {
        var copy = (uint[])argb.Clone();
        HiResImages.Premultiply(copy);
        return copy;
    }

    /// <summary>A game view picture's pixels as it keeps them: premultiplied (<see cref="HiResImages.Premultiply"/>).</summary>
    private static uint[] Read(SkiaSharp.SKImage picture, int w, int h)
    {
        var argb = new uint[w * h];
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(argb, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { Assert.True(picture.ReadPixels(new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul), pinned.AddrOfPinnedObject(), w * 4)); }
        finally { pinned.Free(); }
        return argb;
    }

    [Fact]
    public void A_folder_with_a_broken_sheet_is_left_as_it_is()
    {
        string dir = Costume();
        File.Delete(Path.Combine(dir, "sheet.png"));
        var result = ModPacker.Pack(dir, 2);
        Assert.Single(result.Problems);
        Assert.False(File.Exists(Path.Combine(dir, ModPack.FileName)));
        Assert.True(File.Exists(Path.Combine(dir, "cel_002.png")));
    }

    [Fact]
    public void A_hi_res_mod_is_copied_at_half_its_scale_halved_as_the_game_halves_and_the_original_left_as_it_was()
    {
        string mod = Path.Combine(_dir, "Actors"), dest = Path.Combine(_dir, "Actors_2x");
        string costume = Path.Combine(mod, "rooms", "001_logo", "costumes", "akos_0"), room = Path.Combine(mod, "rooms", "015_town");
        Png(Path.Combine(costume, "sheet.png"), 40, 20, Leftovers);
        SpriteSheet.WriteLayout(Path.Combine(costume, "sheet" + SpriteSheet.LayoutExtension), new SpriteSheet.Layout("costume", 10, 5,
            [new SpriteSheet.Rect("cel_000.png", 1, 1, 4, 3)]));
        // An overlay with a 4×4 block of erasing pixels: a 2×2 block of them at ×2.
        Png(Path.Combine(costume, "cel_001.png"), 16, 12, (x, y) => x is >= 4 and < 8 && y is >= 4 and < 8 ? 0x01000000u : Leftovers(x, y));
        CostumeCelMods.SaveOffsets(costume, new Dictionary<string, (int, int)> { ["cel_001"] = (0, 0) }, overGame: true);
        Png(Path.Combine(room, ModPacker.BackgroundFile), 32, 16, (x, y) => 0xFF000000u | (uint)(x * 7919 + y * 104729));
        Directory.CreateDirectory(Path.Combine(mod, "rooms", "001_logo", "costumes", "akos_1"));
        File.WriteAllText(Path.Combine(mod, "rooms", "001_logo", "costumes", "akos_1", ".gitkeep"), "");
        Directory.CreateDirectory(Path.Combine(mod, "music"));
        File.WriteAllText(Path.Combine(mod, "music", "a.flac"), "not really");
        File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"enabled\": true, \"name\": \"Actors\", \"category\": \"Hi-res\", \"scale\": 4 }");
        ModPacker.PackMod(mod, 4);
        Png(Path.Combine(costume, "cel_002.png"), 8, 8, Leftovers); // put in after packing: a file before the pack's

        // What each picture should come to: as the original reads, halved, as packing leaves it.
        var pictures = new[] { (costume, "cel_000.png", false), (costume, "cel_001.png", true), (costume, "cel_002.png", false), (room, ModPacker.BackgroundFile, false) };
        var expected = pictures.ToDictionary(p => p.Item2, p =>
        {
            var png = ModSheets.Load(Path.Combine(p.Item1, p.Item2));
            var (argb, w, h) = ModPacker.Halved(png.ToArgb(), png.Width, png.Height, 1);
            return (W: w, H: h, Argb: Shown(argb));
        });
        var original = Directory.EnumerateFiles(mod, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

        var result = ModPacker.RescaleMod(mod, dest, 2, "Actors ×2");

        Assert.Empty(result.Problems);
        Assert.Equal(original.Keys.Order(), Directory.EnumerateFiles(mod, "*", SearchOption.AllDirectories).Order());
        foreach (var (file, bytes) in original) Assert.Equal(bytes, File.ReadAllBytes(file));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(dest, "mod.json")))!;
        Assert.Equal(2, (int)json["scale"]!);
        Assert.Equal("Actors ×2", (string)json["name"]!);
        Assert.Equal("Hi-res", (string)json["category"]!);
        Assert.True((bool)json["enabled"]!);
        Assert.True(File.Exists(Path.Combine(dest, "rooms", "001_logo", "costumes", "akos_1", ".gitkeep")));
        Assert.Equal("not really", File.ReadAllText(Path.Combine(dest, "music", "a.flac")));
        Assert.True(File.Exists(Path.Combine(dest, "rooms", "001_logo", "costumes", "akos_0", "meta.json")));

        string destCostume = Path.Combine(dest, "rooms", "001_logo", "costumes", "akos_0"), destRoom = Path.Combine(dest, "rooms", "015_town");
        Assert.Empty(Directory.EnumerateFiles(destCostume, "*.png"));
        Assert.Empty(Directory.EnumerateFiles(destRoom, "*.png"));
        foreach (var (dir, name, over) in pictures)
        {
            string file = Path.Combine(dir == costume ? destCostume : destRoom, name);
            var after = ModSheets.Load(file);
            Assert.Equal((expected[name].W, expected[name].H), (after.Width, after.Height));
            Assert.Equal(expected[name].Argb, after.ToArgb());
            var entry = ModSheets.Find(file)!.Packed!;
            Assert.Equal(2, entry.Scale);
            if (dir != costume) continue;
            // Its game-pixel cel the original's: game pixels don't change with the scale.
            Same(ModPack.Small(ModSheets.Find(Path.Combine(dir, name))?.Packed ?? Packed(dir, name), 4, over)!, ModPack.Small(entry, 2, over)!);
        }
        var cel1 = ModSheets.Load(Path.Combine(destCostume, "cel_001.png")).ToArgb();
        Assert.True(ModOverlay.Erases(cel1[2 * 8 + 2]) && ModOverlay.Erases(cel1[3 * 8 + 3]));
        Assert.True(ModSheets.Find(Path.Combine(destRoom, ModPacker.BackgroundFile))!.Packed!.Opaque);
        // The sheet's layout is in game pixels, so it's kept as it was; only its scale is halved.
        var sheet = ModPack.Open(Path.Combine(destCostume, ModPack.FileName)).Sheets.Single();
        Assert.Equal(ModPack.Open(Path.Combine(costume, ModPack.FileName)).Sheets.Single().Layout, sheet.Layout);
        Assert.Equal(2, sheet.Scale);
    }

    /// <summary>A packed image's entry, or for a loose PNG one packed from it in a scratch folder (to get its game-pixel cel as packing works it out).</summary>
    private ModPack.Entry Packed(string dir, string name)
    {
        string scratch = Path.Combine(_dir, "scratch-" + Guid.NewGuid().ToString("N"), "rooms", "001_logo", "costumes", "akos_0");
        Directory.CreateDirectory(scratch);
        File.Copy(Path.Combine(dir, name), Path.Combine(scratch, name));
        if (File.Exists(Path.Combine(dir, "meta.json"))) File.Copy(Path.Combine(dir, "meta.json"), Path.Combine(scratch, "meta.json"));
        ModPacker.Pack(scratch, 4);
        return ModPack.Open(Path.Combine(scratch, ModPack.FileName)).Entries.Single();
    }

    [Fact]
    public void A_cels_dark_outline_at_its_edge_reads_in_game_pixels_at_2x_as_it_did_at_4x()
    {
        // A cel at ×4: a brown body and, beside it, an opaque black line 2 pixels wide a pixel into its game pixels (half of
        // each opaque at ×4), which halving mixes with the see-through either side of it into dark part see-through pixels:
        // the export's shadow, to DownScale.
        const int W = 4, H = 3, S = 4;
        static uint Cel(int x, int y) => x is 1 or 2 ? 0xFF000000u : x >= 8 ? 0xFF7D4827u : 0u;
        string mod = Path.Combine(_dir, "Actors"), costume = Path.Combine(mod, "rooms", "001_logo", "costumes", "akos_0");
        Png(Path.Combine(costume, "cel_000.png"), W * S, H * S, Cel);
        File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"scale\": 4 }");
        ModPacker.PackMod(mod, 4);
        var original = ModPack.Small(ModSheets.Find(Path.Combine(costume, "cel_000.png"))!.Packed!, 4, false)!;
        Assert.DoesNotContain(original.Shadow, s => s);

        ModPacker.RescaleMod(mod, Path.Combine(_dir, "Actors_2x"), 2, "Actors ×2");

        string copy = Path.Combine(_dir, "Actors_2x", "rooms", "001_logo", "costumes", "akos_0", "cel_000.png");
        Same(original, ModPack.Small(ModSheets.Find(copy)!.Packed!, 2, false)!);
        // Worked out from the halved pixels instead, the outline's blocks would be shadow.
        var halved = ModSheets.Load(copy);
        Assert.Contains(CostumeCelMods.DownScale(halved.ToArgb(), halved.Width, halved.Height, 2).Shadow, s => s);
    }

    [Fact]
    public void A_copy_is_made_again_in_its_place_keeping_whether_it_is_on()
    {
        string mod = Path.Combine(_dir, "Actors"), costume = Path.Combine(mod, "rooms", "001_logo", "costumes", "akos_0");
        Png(Path.Combine(costume, "cel_000.png"), 16, 8, (x, y) => 0xFF7D4827u);
        File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"scale\": 4 }");
        string copy = Path.Combine(_dir, "Actors_2x");
        ModPacker.RescaleMod(mod, copy, 2, "Actors ×2");
        Assert.True(ModPacker.IsCopyAt(mod, copy, 2));
        Assert.False(ModPacker.IsCopyAt(mod, copy, 4));
        Assert.False(ModPacker.IsCopyAt(mod, mod, 4));
        Assert.False(ModPacker.IsCopyAt(mod, Path.Combine(_dir, "nothing"), 2));
        var json = GameMods.ReadForEdit(Path.Combine(copy, "mod.json"));
        json["enabled"] = false;
        GameMods.WriteEdited(Path.Combine(copy, "mod.json"), json);
        File.WriteAllText(Path.Combine(copy, "stale.txt"), ""); // something the source doesn't have: gone with the old copy
        Png(Path.Combine(costume, "cel_001.png"), 16, 8, (x, y) => 0xFF203040u); // the source changed

        var result = ModPacker.RebuildCopy(mod, copy, 2, "Actors small");

        Assert.Equal(2, result.Images);
        var rebuilt = GameMods.ReadForEdit(Path.Combine(copy, "mod.json"));
        Assert.Equal("Actors small", (string)rebuilt["name"]!);
        Assert.Equal(2, (int)rebuilt["scale"]!);
        Assert.False((bool)rebuilt["enabled"]!);
        Assert.False(File.Exists(Path.Combine(copy, "stale.txt")));
        var cel = ModSheets.Load(Path.Combine(copy, "rooms", "001_logo", "costumes", "akos_0", "cel_001.png"));
        Assert.Equal((8, 4), (cel.Width, cel.Height));
        Assert.Equal(["Actors", "Actors_2x"], Directory.GetDirectories(_dir).Select(Path.GetFileName).Order()); // nothing hidden left

        // Cancelled, the copy is as it was and nothing's left beside it.
        File.WriteAllText(Path.Combine(copy, "kept.txt"), "");
        Assert.ThrowsAny<OperationCanceledException>(() => ModPacker.RebuildCopy(mod, copy, 2, "x", token: new CancellationToken(true)));
        Assert.True(File.Exists(Path.Combine(copy, "kept.txt")));
        Assert.Equal(["Actors", "Actors_2x"], Directory.GetDirectories(_dir).Select(Path.GetFileName).Order());
        // Only a copy at the scale is made again.
        Assert.Throws<IOException>(() => ModPacker.RebuildCopy(mod, mod, 2, "x"));
        Assert.Throws<IOException>(() => ModPacker.RebuildCopy(mod, Path.Combine(_dir, "nothing"), 2, "x"));
    }

    [Fact]
    public void A_mod_is_copied_only_at_a_scale_it_halves_to_and_only_into_an_empty_folder()
    {
        Assert.Equal([2], ModPacker.LowerScales(4));
        Assert.Equal([4, 2], ModPacker.LowerScales(8));
        Assert.Empty(ModPacker.LowerScales(3));
        Assert.Empty(ModPacker.LowerScales(2));
        Assert.Empty(ModPacker.LowerScales(1));

        string mod = Path.Combine(_dir, "Actors");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"scale\": 4 }");
        Assert.Throws<ArgumentException>(() => ModPacker.RescaleMod(mod, Path.Combine(_dir, "a"), 3, "x"));
        Assert.Throws<ArgumentException>(() => ModPacker.RescaleMod(mod, Path.Combine(_dir, "b"), 1, "x"));
        Directory.CreateDirectory(Path.Combine(_dir, "full"));
        File.WriteAllText(Path.Combine(_dir, "full", "something"), "");
        Assert.Throws<IOException>(() => ModPacker.RescaleMod(mod, Path.Combine(_dir, "full"), 2, "x"));
        Assert.Throws<IOException>(() => ModPacker.RescaleMod(mod, mod, 2, "x"));
        Assert.Equal("", File.ReadAllText(Path.Combine(_dir, "full", "something")));
    }
}
