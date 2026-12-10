using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using MMUCS.Runtime;
using MMUCS.Runtime.Scripts;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// Sprite sheets in a mod (<see cref="ModSheets"/>): an upscaled sheet, with its layout file, in a costume's or objects
/// folder gives the mod the images it holds, read at their own paths without cutting it up. The game tests need MMUCS_GAME.
/// </summary>
public class ModSheetTests : IDisposable
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private static readonly Lazy<ScummBlock> Root = new(() => ScummProject.Load(ScummProject.FindRelatedFiles(Game), null));

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-mod-sheets-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    /// <summary>Writes <paramref name="rgba"/> (<paramref name="w"/>×<paramref name="h"/>) as a PNG.</summary>
    private static void Png(string file, int w, int h, byte[] rgba)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var f = File.Create(file);
        PngWriter.Write(f, w, h, rgba);
    }

    /// <summary>
    /// A 2× sheet of a 16×8 layout in <paramref name="folder"/> ("rooms/001_logo/costumes/akos_0"), with cel_000 (3×2 at
    /// 2,2) red with an upscaler's alpha (250 inside, a speck of 3, a 40% shadow) and cel_001 (2×2 at 8,2) blue.
    /// </summary>
    private string Sheet(string folder, int scale = 2, string name = "sheet")
    {
        string dir = Path.Combine(_dir, folder);
        const int LW = 16, LH = 8;
        int w = LW * scale, h = LH * scale;
        var rgba = new byte[w * h * 4];
        void Fill(int gx, int gy, int gw, int gh, byte r, byte g, byte b, byte a)
        {
            for (int y = gy * scale; y < (gy + gh) * scale; y++)
                for (int x = gx * scale; x < (gx + gw) * scale; x++)
                    (rgba[(y * w + x) * 4], rgba[(y * w + x) * 4 + 1], rgba[(y * w + x) * 4 + 2], rgba[(y * w + x) * 4 + 3]) = (r, g, b, a);
        }
        Fill(2, 2, 3, 2, 200, 0, 0, 250);
        Fill(4, 3, 1, 1, 0, 0, 0, 102);
        rgba[((2 * scale) * w + 2 * scale) * 4 + 3] = 3;
        Fill(8, 2, 2, 2, 0, 0, 200, 255);
        Png(Path.Combine(dir, name + ".png"), w, h, rgba);
        string rel = folder.Replace('\\', '/');
        SpriteSheet.WriteLayout(Path.Combine(dir, name + SpriteSheet.LayoutExtension), new SpriteSheet.Layout("costume", LW, LH,
            [new SpriteSheet.Rect($"{rel}/cel_000.png", 2, 2, 3, 2), new SpriteSheet.Rect($"{rel}/cel_001.png", 8, 2, 2, 2)]));
        return dir;
    }

    [Fact]
    public void A_sheet_gives_its_folder_the_images_it_lists_at_their_own_paths_cut_at_its_scale_with_the_alpha_tidied()
    {
        string dir = Sheet("rooms/001_logo/costumes/akos_0");
        string cel0 = Path.Combine(dir, "cel_000.png"), cel1 = Path.Combine(dir, "cel_001.png");
        Assert.True(ModSheets.IsSheet(Path.Combine(dir, "sheet.png")));
        Assert.Empty(ModSheets.In(dir).Problems);
        Assert.True(ModSheets.Exists(cel0));
        Assert.False(ModSheets.Exists(Path.Combine(dir, "cel_002.png")));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(dir, "sheet.png")), ModSheets.Written(cel0));

        var red = ModSheets.Load(cel0);
        Assert.Equal((6, 4), (red.Width, red.Height));
        var argb = red.ToArgb();
        // 250 comes up to opaque, the speck of 3 goes, the shadow stays as it is.
        Assert.Equal(0u, argb[0] >> 24);
        Assert.Equal(0xFFC80000u, argb[1]);
        Assert.Equal(0x66000000u, argb[3 * 6 + 4]);
        Assert.Equal(0xFF0000C8u, ModSheets.Load(cel1).ToArgb()[0]);

        // A PNG of its own comes before the sheet's.
        Png(cel1, 1, 1, [0, 255, 0, 255]);
        Assert.Equal(0xFF00FF00u, ModSheets.Load(cel1).ToArgb()[0]);
        Assert.Throws<FileNotFoundException>(() => ModSheets.Load(Path.Combine(dir, "cel_002.png")));
    }

    [Fact]
    public void A_sheet_that_isn_t_a_whole_scale_of_its_layout_or_has_lost_its_alpha_or_lists_another_folder_s_images_is_a_problem()
    {
        string dir = Sheet("rooms/001_logo/costumes/akos_1");
        Png(Path.Combine(dir, "sheet.png"), 33, 16, new byte[33 * 16 * 4]);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "sheet.png"), DateTime.UtcNow.AddSeconds(30));
        Assert.Contains(ModSheets.In(dir).Problems, p => p.StartsWith("sheet.png: 33×16, but its layout is 16×8"));
        Assert.Empty(ModSheets.In(dir).Frames);

        // RGB, no alpha: ComfyUI's tensors dropped it.
        Png(Path.Combine(dir, "sheet.png"), 32, 16, Enumerable.Repeat((byte)255, 32 * 16 * 4).ToArray());
        string rgb = Path.Combine(dir, "sheet.png");
        using (var bitmap = SkiaSharp.SKBitmap.Decode(rgb))
        using (var opaque = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(32, 16, SkiaSharp.SKColorType.Rgb888x)))
        {
            bitmap.CopyTo(opaque, SkiaSharp.SKColorType.Rgb888x);
            using var data = opaque.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(rgb, data.ToArray());
        }
        File.SetLastWriteTimeUtc(rgb, DateTime.UtcNow.AddMinutes(1));
        Assert.Contains(ModSheets.In(dir).Problems, p => p.StartsWith("sheet.png: has no see-through pixels"));

        // A layout naming another costume's cels: not this folder's.
        string other = Sheet("rooms/001_logo/costumes/akos_2");
        File.Copy(Path.Combine(other, "sheet" + SpriteSheet.LayoutExtension), Path.Combine(dir, "sheet" + SpriteSheet.LayoutExtension), true);
        File.Copy(Path.Combine(other, "sheet.png"), rgb, true);
        File.SetLastWriteTimeUtc(rgb, DateTime.UtcNow.AddMinutes(2));
        Assert.Contains(ModSheets.In(dir).Problems, p => p == "sheet.png: 2 of its images belong in another folder (the layout names their files): not used here.");
        Assert.Empty(ModSheets.In(dir).Frames);
    }

    [Fact]
    public void A_costume_sheet_is_drawn_as_its_cels_are_at_its_own_scale_and_mod_check_counts_them()
    {
        if (Game == null) return;
        var akos = RoomActors.CostumeBlock(Root.Value, 140);
        var game = AkosParser.Parse(akos);
        var cel = AkosDecoders.DecodeCel(game, 48, default);
        string rel = CostumeCelMods.FolderOf(akos).Replace('\\', '/');
        string modDir = Path.Combine(_dir, "_mods", "Upscaled");
        string dir = Path.Combine(modDir, CostumeCelMods.FolderOf(akos));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(modDir, "mod.json"), """{ "enabled": true, "scale": 4 }""");
        File.WriteAllText(Path.Combine(_dir, "COMI.LA0"), "");

        // Cel 48 on a sheet, pure green where the game's cel has a colour and the shadow where it has one, at 2× in the 4× mod.
        const int S = 2, Pad = 4;
        int lw = (cel.Width + 2 * Pad + 7) / 8 * 8, lh = (cel.Height + 2 * Pad + 7) / 8 * 8, w = lw * S, h = lh * S;
        var rgba = new byte[w * h * 4];
        var akpl = game.Palette.Span;
        for (int y = 0; y < cel.Height * S; y++)
            for (int x = 0; x < cel.Width * S; x++)
            {
                byte local = cel.Pixels[y / S * cel.Pitch + x / S];
                if (local == game.TransparentIndex) continue;
                int o = (((Pad * S) + y) * w + Pad * S + x) * 4;
                if (AkosFrames.Global(local, akpl, game.IsPassthroughPalette) is > 0 and < 8) { rgba[o + 3] = 102; continue; }
                (rgba[o + 1], rgba[o + 3]) = (255, 253);
            }
        Png(Path.Combine(dir, "sheet.png"), w, h, rgba);
        SpriteSheet.WriteLayout(Path.Combine(dir, "sheet" + SpriteSheet.LayoutExtension),
            new SpriteSheet.Layout("costume", lw, lh, [new SpriteSheet.Rect($"{rel}/cel_048.png", Pad, Pad, cel.Width, cel.Height)]));

        var mods = CostumeCelMods.Load(Path.Combine(_dir, "COMI.LA0"));
        var data = new ScriptStore(Root.Value) { CostumeMods = mods }.Costume(140).Data;
        Assert.Empty(mods.Problems);
        var hi = data.ModCels[48];
        Assert.Equal(Path.Combine(dir, "cel_048.png"), hi.File);
        Assert.Equal((S, cel.Width, cel.Height), (hi.HiRes.Scale, hi.HiRes.Width, hi.HiRes.Height));
        for (int y = 0; y < cel.Height; y++)
            for (int x = 0; x < cel.Width; x++)
            {
                byte local = cel.Pixels[y * cel.Pitch + x];
                bool colour = local != game.TransparentIndex && AkosFrames.Global(local, akpl, game.IsPassthroughPalette) is not (> 0 and < 8);
                Assert.Equal(colour, hi.HiResCovers(x, y));
            }

        // The game view's picture: the sheet's part, at its 2×, opaque green where it's drawn.
        var picture = HiResImages.Cel(hi.HiRes);
        Assert.NotNull(picture);
        Assert.Equal((cel.Width * S, cel.Height * S), (picture.Width, picture.Height));
        using var bitmap = SkiaSharp.SKBitmap.FromImage(picture);
        bool green = false;
        for (int y = 0; y < bitmap.Height && !green; y++)
            for (int x = 0; x < bitmap.Width && !green; x++)
                green = bitmap.GetPixel(x, y) == new SkiaSharp.SKColor(0, 255, 0, 255);
        Assert.True(green);

        var check = ModCheck.Run(Root.Value, Path.Combine(_dir, "COMI.LA0"));
        var up = check.Mods.Single(x => x.Id == "Upscaled");
        // At the sheet's ×2, not the mod's ×4.
        Assert.Contains(up.Lines, l => l.Text == "Replaces 1 costume cel in 1 costume at ×2 (drawn over any palette mod's).");
        Assert.DoesNotContain(up.Lines, l => l.Text.Contains("sheet.png"));
    }
}
