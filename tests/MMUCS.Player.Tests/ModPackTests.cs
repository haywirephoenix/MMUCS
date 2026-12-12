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
        Assert.Equal([ModPack.FileName, "meta.json"], Directory.EnumerateFiles(dir).Select(Path.GetFileName).Order().ToArray());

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
        var png = Images(room, ModPacker.BackgroundFile)[ModPacker.BackgroundFile];
        Assert.Contains(room, ModPacker.Folders(_dir));

        ModPacker.PackMod(_dir, 4);

        Assert.False(File.Exists(file));
        Assert.True(File.Exists(Path.Combine(room, ModPack.FileName)));
        Assert.True(ModSheets.Exists(file)); // as HiResMods.Background finds it
        var picture = HiResImages.Get(file);
        Assert.NotNull(picture);
        var argb = new uint[64 * 24];
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(argb, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            Assert.True(picture.ReadPixels(new SkiaSharp.SKImageInfo(64, 24, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul), pinned.AddrOfPinnedObject(), 64 * 4));
        }
        finally { pinned.Free(); }
        Assert.Equal(png.Argb, argb);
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
        Assert.Equal((1, 0, 1), ModPacker.State(_dir));

        var result = ModPacker.PackMod(_dir, 2);

        Assert.Empty(result.Problems);
        Assert.Equal(1, result.Folders);
        Assert.True(result.BytesAfter < result.BytesBefore);
        var pack = ModPack.Open(Path.Combine(dir, ModPack.FileName));
        Assert.True(pack.Cleaned);
        Assert.Equal(Shown(dirty), ModPack.Pixels(pack.Entries.Single()));
        Assert.Equal((1, 0, 0), ModPacker.State(_dir));
        Assert.Equal(0, ModPacker.PackMod(_dir, 2).Folders);
    }

    [Fact]
    public void An_opaque_background_is_kept_without_its_alpha_and_reads_back_the_same_and_so_does_an_older_packs()
    {
        uint Opaque(int x, int y) => 0xFF000000u | (uint)((x * 977 + y * 131 + x * y) & 0xFFFFFF);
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
    public void A_folder_with_a_broken_sheet_is_left_as_it_is()
    {
        string dir = Costume();
        File.Delete(Path.Combine(dir, "sheet.png"));
        var result = ModPacker.Pack(dir, 2);
        Assert.Single(result.Problems);
        Assert.False(File.Exists(Path.Combine(dir, ModPack.FileName)));
        Assert.True(File.Exists(Path.Combine(dir, "cel_002.png")));
    }
}
