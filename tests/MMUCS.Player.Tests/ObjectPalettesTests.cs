using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// Hi-res object images made from the export that drew each object in palette 0 (or 1 when 640 wide) whatever the scripts
/// show it in (<see cref="ObjectPalettes"/>): an objects pack older than version 4 is flagged, checked as it's packed again
/// (the images made in the wrong palette taken out, the rest kept and the pack made version 4), left out of a lower-scale
/// copy, and upscaled again by the upscaler. stancrpt (room 69) shows the paper and Stan's desk in palette 1, and the
/// cemetery door in palette 0. Needs the game (MMUCS_GAME).
/// </summary>
public class ObjectPalettesTests : IDisposable
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;
    private static readonly Lazy<ScummBlock> Root = new(() => ScummProject.Load(ScummProject.FindRelatedFiles(Game), null));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-object-palettes-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static (RoomModel Room, string BaseName) Stancrpt =>
        ScummExporters.RoomFolders(Root.Value).Where(r => r.Room.RoomNo == 69).Select(r => (r.Room, r.BaseName)).First();

    private static RoomObject Obj(string name) => Stancrpt.Room.Objects.Single(o => o.Name == name);

    /// <summary>An object's frame 0 as the export drew it in <paramref name="palette"/>.</summary>
    private static SpriteSheet.Frame Frame(string name, int palette)
    {
        var obj = Obj(name);
        var game = ObimCache.GetCachedObimAsync(obj.Block, 0, palette, bakeImage: true, default).GetAwaiter().GetResult().ExecutedImage;
        return new SpriteSheet.Frame(ScummExporters.ObjectFrameFile(obj, 0), game);
    }

    /// <summary>The PNG at <paramref name="file"/> written again at ×<paramref name="s"/>, each pixel a block: an upscale of it, as the upscaler writes a sheet (its layout in game pixels).</summary>
    private static void Enlarge(string file, int s)
    {
        var png = PngReader.Load(file);
        var argb = png.ToArgb();
        int w = png.Width * s, h = png.Height * s;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint c = argb[y / s * png.Width + x / s];
                int i = (y * w + x) * 4;
                (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
            }
        using var f = File.Create(file);
        PngWriter.Write(f, w, h, rgba);
    }

    private const string Paper = "generic-paper-object", Desk = "stans-crypt-desk-anim-object", Door = "stans-crypt-cemetery-door";

    /// <summary>
    /// A ×<paramref name="scale"/> mod (2 unless said) at <paramref name="mod"/> with stancrpt's objects folder packed as a version 3 pack (from before the
    /// palette fix): the paper in <paramref name="paperPalette"/>, the desk in palette 1 (right), the door in 0 (right).
    /// </summary>
    private static string OldPack(string mod, int paperPalette, int scale = 2)
    {
        string folder = Path.Combine(mod, "rooms", Stancrpt.BaseName, "objects");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(mod, "mod.json"), $"{{ \"scale\": {scale} }}");
        foreach (string written in SpriteSheet.Write(Path.Combine(folder, ScummExporters.SheetName), "objects",
                     [Frame(Paper, paperPalette), Frame(Desk, 1), Frame(Door, 0)], anchored: false))
            if (written.EndsWith(".png")) Enlarge(written, scale);
        ModPacker.Pack(folder, scale);
        string packFile = Path.Combine(folder, ModPack.FileName);
        var made = ModPack.Open(packFile);
        ModPack.Write(packFile + ".v3", made.Sheets, [.. made.Entries.Select(e => new ModPack.Item(e, ModPack.StoredPixels(e), ModPack.StoredSmall(e)))], version: 3);
        File.Move(packFile + ".v3", packFile, overwrite: true);
        Assert.False(ModPack.Open(packFile).PalettesChecked);
        return folder;
    }

    private static string Name(string obj) => ScummExporters.ObjectFrameFile(Obj(obj), 0);

    [Fact]
    public void The_old_export_drew_stans_desk_and_paper_and_the_credit_pages_in_another_palette()
    {
        if (Game == null) return;
        // The office is 640 wide: the old export gave it palette 1, as the game shows it.
        Assert.Equal([Paper, Desk], ObjectPalettes.Changed(Stancrpt.Room).Select(c => c.Obj.Name).Order());
        var credits = ScummExporters.RoomFolders(Root.Value).First(r => r.Room.RoomNo == 91).Room;
        Assert.Equal(["credit-page-3", "credit-page-4", "credit-page-5", "credit-page-6"],
            ObjectPalettes.Changed(credits).Select(c => c.Obj.Name).Order());
    }

    [Fact]
    public void An_old_pack_loses_the_images_made_in_the_wrong_palette_as_it_is_packed_again()
    {
        if (Game == null) return;
        var fixes = new ExportFixes(Root.Value);
        string folder = OldPack(_dir, paperPalette: 0);
        Assert.True(ModPacker.NeedsCheck(folder, fixes));
        Assert.Equal(1, ModPacker.State(_dir, fixes).Unchecked);
        Assert.Equal(0, ModPacker.State(_dir).Unchecked);
        Assert.Equal(0, ModPacker.PackMod(_dir, 2).Folders); // nothing to check it by: left alone

        var result = ModPacker.PackMod(_dir, 2, fixes: fixes);

        Assert.Single(result.Removed);
        Assert.Contains($"{Name(Paper)}: made in palette 0, shown in 1", result.Removed[0]);
        var pack = ModPack.Open(Path.Combine(folder, ModPack.FileName));
        Assert.True(pack.PalettesChecked);
        Assert.Equal(new[] { Name(Door), Name(Desk) }.Order(), pack.Entries.Select(e => e.Name).Order());
        // Unpacked, the sheet's layout no longer has the paper, so it isn't drawn see-through over the game's.
        ModPacker.Unpack(folder);
        var layout = SpriteSheet.ReadLayout(SpriteSheet.LayoutOf(Path.Combine(folder, SpriteSheet.PagePicture(ScummExporters.SheetName, 0))));
        Assert.DoesNotContain(layout.Frames, f => f.File.EndsWith(Name(Paper)));
        Assert.Equal(2, layout.Frames.Count);
    }

    [Fact]
    public void An_old_pack_made_in_the_right_palettes_is_kept_and_made_version_4()
    {
        if (Game == null) return;
        var fixes = new ExportFixes(Root.Value);
        string folder = OldPack(_dir, paperPalette: 1);
        var before = ModPack.Open(Path.Combine(folder, ModPack.FileName)).Entries.Select(e => e.Name).ToList();

        var result = ModPacker.PackMod(_dir, 2, fixes: fixes);

        Assert.Empty(result.Removed);
        var pack = ModPack.Open(Path.Combine(folder, ModPack.FileName));
        Assert.Equal(4, pack.FileVersion);
        Assert.Equal(before, pack.Entries.Select(e => e.Name));
        Assert.Equal(0, ModPacker.State(_dir, fixes).Unchecked);
        Assert.Equal(0, ModPacker.PackMod(_dir, 2, fixes: fixes).Folders);
    }

    [Fact]
    public void A_lower_scale_copy_leaves_out_an_image_made_in_the_wrong_palette()
    {
        if (Game == null) return;
        var fixes = new ExportFixes(Root.Value);
        OldPack(_dir, paperPalette: 0, scale: 4);
        string dest = Path.Combine(Path.GetDirectoryName(_dir)!, Path.GetFileName(_dir) + "-copy");
        try
        {
            var copy = ModPacker.RescaleMod(_dir, dest, 2, "copy", fixes: fixes);
            Assert.Single(copy.Removed);
            var pack = ModPack.Open(Path.Combine(dest, "rooms", Stancrpt.BaseName, "objects", ModPack.FileName));
            Assert.True(pack.PalettesChecked);
            Assert.DoesNotContain(pack.Entries, e => e.Name == Name(Paper));
            Assert.Contains(pack.Entries, e => e.Name == Name(Desk));
        }
        finally { if (Directory.Exists(dest)) Directory.Delete(dest, true); }
    }

    [Fact]
    public void The_upscaler_does_again_a_room_whose_objects_pack_has_an_image_in_the_wrong_palette()
    {
        if (Game == null) return;
        var job = ModUpscaler.Plan(Root.Value, false, true, false).First(j => j.Kind == ModUpscaler.Kind.Objects && j.Room.RoomNo == 69);
        string stale = Path.Combine(_dir, "stale"), good = Path.Combine(_dir, "good");
        OldPack(stale, paperPalette: 0);
        OldPack(good, paperPalette: 1);

        Assert.True(ModUpscaler.MadeFromOldExport(stale, job));
        Assert.False(ModUpscaler.IsDone(stale, job));
        Assert.False(ModUpscaler.MadeFromOldExport(good, job));
        Assert.True(ModUpscaler.IsDone(good, job));
    }
}
