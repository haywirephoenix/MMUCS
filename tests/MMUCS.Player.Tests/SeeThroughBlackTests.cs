using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// Hi-res costume cels made from the export that made the palette's black see-through (<see cref="SeeThroughBlack"/>):
/// a costume pack older than version 3 is flagged, checked as it's packed again (taken out when it has the gaps, kept
/// and made version 3 when it hasn't), left out of a lower-scale copy, and upscaled again by the upscaler. Costume 318
/// (Goodsoup hungover, room 61) draws its outlines black; the cels here are its cel 0 at ×2, black see-through or not.
/// Needs the game (MMUCS_GAME).
/// </summary>
public class SeeThroughBlackTests : IDisposable
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;
    private static readonly Lazy<ScummBlock> Root = new(() => ScummProject.Load(ScummProject.FindRelatedFiles(Game), null));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-see-through-black-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static ScummBlock Akos318 => RoomActors.CostumeBlock(Root.Value, 318);

    /// <summary>Costume 318's cel 0 at ×2 as an export drew it: with its black see-through (the old export) or opaque.</summary>
    private static (uint[] Argb, int Width, int Height) Cel(bool seeThroughBlack)
    {
        var d = AkosParser.Parse(Akos318);
        var game = AkosDecoders.DecodeCel(d, 0, default);
        var black = SeeThroughBlack.BlackLocals(d);
        int w = game.Width * 2, h = game.Height * 2;
        var argb = new uint[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte local = game.Pixels[y / 2 * game.Pitch + x / 2];
                if (local == d.TransparentIndex || seeThroughBlack && black[local]) continue;
                int global = AkosFrames.Global(local, d.Palette.Span, false);
                if (global is > 0 and < 8) { argb[y * w + x] = 0x66000000; continue; }
                var c = d.ResolvedColors[global];
                argb[y * w + x] = 0xFF000000u | (uint)(c.R * 255) << 16 | (uint)(c.G * 255) << 8 | (uint)(c.B * 255);
            }
        return (argb, w, h);
    }

    private static void WritePng(string file, (uint[] Argb, int Width, int Height) cel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var rgba = new byte[cel.Argb.Length * 4];
        for (int i = 0; i < cel.Argb.Length; i++)
        {
            uint c = cel.Argb[i];
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
        }
        using var f = File.Create(file);
        PngWriter.Write(f, cel.Width, cel.Height, rgba);
    }

    /// <summary>A ×2 mod at <paramref name="mod"/> with costume 318's folder packed as a version 2 pack (from before the fix) of its cel 0.</summary>
    private static string OldPack(string mod, bool seeThroughBlack)
    {
        string folder = Path.Combine(mod, CostumeCelMods.FolderOf(Akos318)!);
        WritePng(Path.Combine(folder, "cel_000.png"), Cel(seeThroughBlack));
        File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"scale\": 2 }");
        ModPacker.Pack(folder, 2);
        // Written again as version 2: the same layout, but from before the export's black was fixed.
        string packFile = Path.Combine(folder, ModPack.FileName);
        var made = ModPack.Open(packFile);
        var items = made.Entries.Select(e => new ModPack.Item(e, ModPack.StoredPixels(e), ModPack.StoredSmall(e))).ToList();
        ModPack.Write(packFile + ".v2", made.Sheets, items, version: 2);
        File.Move(packFile + ".v2", packFile, overwrite: true);
        Assert.False(ModPack.Open(packFile).BlackChecked);
        return folder;
    }

    [Fact]
    public void An_old_pack_with_see_through_black_is_flagged_and_taken_out_as_it_is_packed_again()
    {
        if (Game == null) return;
        var check = new ExportFixes(Root.Value);
        string folder = OldPack(_dir, seeThroughBlack: true);
        var found = check.Black.Check(folder, ModPack.Open(Path.Combine(folder, ModPack.FileName)))!;
        Assert.True(found.MadeSeeThrough);
        Assert.Equal(found.Black, found.Gaps);
        Assert.True(ModPacker.NeedsCheck(folder, check));
        Assert.Equal(1, ModPacker.State(_dir, check).Unchecked);
        // Without the game to check by, it's neither flagged nor touched.
        Assert.Equal(0, ModPacker.State(_dir).Unchecked);
        Assert.Equal(0, ModPacker.PackMod(_dir, 2).Folders);

        var result = ModPacker.PackMod(_dir, 2, fixes: check);

        Assert.Single(result.Removed);
        Assert.Contains("akos_02C2EA73", result.Removed[0]);
        Assert.False(File.Exists(Path.Combine(folder, ModPack.FileName)));
        Assert.Equal(0, ModPacker.State(_dir, check).Unchecked);
    }

    [Fact]
    public void An_old_pack_without_the_gaps_is_kept_and_made_the_current_version()
    {
        if (Game == null) return;
        var check = new ExportFixes(Root.Value);
        string folder = OldPack(_dir, seeThroughBlack: false);
        string packFile = Path.Combine(folder, ModPack.FileName);
        var before = ModPack.StoredPixels(ModPack.Open(packFile).Entries[0]);
        Assert.False(check.Black.Check(folder, ModPack.Open(packFile))!.MadeSeeThrough);
        Assert.Equal(1, ModPacker.State(_dir, check).Unchecked);

        var result = ModPacker.PackMod(_dir, 2, fixes: check);

        Assert.Empty(result.Removed);
        var after = ModPack.Open(packFile);
        Assert.True(after.BlackChecked);
        Assert.Equal(ModPack.Version, after.FileVersion);
        Assert.Equal(before, ModPack.StoredPixels(after.Entries[0]));
        Assert.Equal(0, ModPacker.State(_dir, check).Unchecked);
        Assert.Equal(0, ModPacker.PackMod(_dir, 2, fixes: check).Folders); // nothing left to do
    }

    [Fact]
    public void A_cel_upscaled_again_beside_an_old_pack_with_the_gaps_is_packed_without_the_old_images()
    {
        if (Game == null) return;
        var check = new ExportFixes(Root.Value);
        string folder = OldPack(_dir, seeThroughBlack: true);
        WritePng(Path.Combine(folder, "cel_001.png"), Cel(seeThroughBlack: false)); // the new art (its name aside)

        var result = ModPacker.PackMod(_dir, 2, fixes: check);

        Assert.Single(result.Removed);
        var pack = ModPack.Open(Path.Combine(folder, ModPack.FileName));
        Assert.True(pack.BlackChecked);
        Assert.Equal(["cel_001.png"], pack.Entries.Select(e => e.Name));
    }

    [Fact]
    public void A_lower_scale_copy_leaves_out_a_costume_made_with_see_through_black()
    {
        if (Game == null) return;
        var check = new ExportFixes(Root.Value);
        string mod = Path.Combine(_dir, "Actors");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"scale\": 4 }");
        string folder = Path.Combine(mod, CostumeCelMods.FolderOf(Akos318)!);
        var (Argb, Width, Height) = Cel(seeThroughBlack: true);
        // At ×4: the ×2 cel doubled.
        var big = new uint[Width * 2 * Height * 2];
        for (int y = 0; y < Height * 2; y++)
            for (int x = 0; x < Width * 2; x++) big[y * Width * 2 + x] = Argb[y / 2 * Width + x / 2];
        WritePng(Path.Combine(folder, "cel_000.png"), (big, Width * 2, Height * 2));
        ModPacker.Pack(folder, 4);
        string packFile = Path.Combine(folder, ModPack.FileName);
        var made = ModPack.Open(packFile);
        ModPack.Write(packFile + ".v2", made.Sheets, [.. made.Entries.Select(e => new ModPack.Item(e, ModPack.StoredPixels(e), ModPack.StoredSmall(e)))], version: 2);
        File.Move(packFile + ".v2", packFile, overwrite: true);

        var unchecked_ = ModPacker.RescaleMod(mod, Path.Combine(_dir, "Unchecked_2x"), 2, "x");
        var copy = ModPacker.RescaleMod(mod, Path.Combine(_dir, "Actors_2x"), 2, "Actors ×2", fixes: check);

        // Without a check it's copied, and stays unchecked; with one, it's left out.
        Assert.Empty(unchecked_.Removed);
        Assert.False(ModPack.Open(Path.Combine(_dir, "Unchecked_2x", CostumeCelMods.FolderOf(Akos318)!, ModPack.FileName)).BlackChecked);
        Assert.Single(copy.Removed);
        Assert.False(File.Exists(Path.Combine(_dir, "Actors_2x", CostumeCelMods.FolderOf(Akos318)!, ModPack.FileName)));
    }

    [Fact]
    public void The_upscaler_does_again_a_costume_whose_pack_was_made_with_see_through_black()
    {
        if (Game == null) return;
        var job = ModUpscaler.Plan(Root.Value, false, false, true).Single(j => j.Akos == Akos318);
        string stale = Path.Combine(_dir, "stale"), good = Path.Combine(_dir, "good");
        OldPack(stale, seeThroughBlack: true);
        OldPack(good, seeThroughBlack: false);
        // The pack has cel_000 alone, not the job's sheet: name it as the job's own image so the pack counts as done.
        foreach (string mod in new[] { stale, good })
        {
            string packFile = Path.Combine(mod, CostumeCelMods.FolderOf(Akos318)!, ModPack.FileName);
            var made = ModPack.Open(packFile);
            var e = made.Entries[0];
            var renamed = new ModPack.Entry { Name = Path.GetFileName(job.Output), Scale = e.Scale, W = e.W, H = e.H, Width = e.Width, Height = e.Height, Opaque = e.Opaque };
            ModPack.Write(packFile + ".v2", [], [new ModPack.Item(renamed, ModPack.StoredPixels(e), null), new ModPack.Item(e, ModPack.StoredPixels(e), ModPack.StoredSmall(e))], version: 2);
            File.Move(packFile + ".v2", packFile, overwrite: true);
        }

        Assert.True(ModUpscaler.MadeFromOldExport(stale, job));
        Assert.False(ModUpscaler.IsDone(stale, job));
        Assert.False(ModUpscaler.MadeFromOldExport(good, job));
        Assert.True(ModUpscaler.IsDone(good, job));
    }
}
