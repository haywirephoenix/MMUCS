using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.ViewModels;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>
/// The Modding Tools window's Backgrounds and Check mods, on a set made from the game's own rooms at ×2: one room
/// whole, a wide room in two halves, an image of noise and a file that isn't an image. Needs MMUCS_GAME.
/// </summary>
public class ModdingToolsTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private static RgbaImage Background(RoomModel room) =>
        ScummBackgroundCache.GetCachedBackgroundAsync(room.RoomNo, room.Rmhd, room.Room, cacheDisabled: true, 0, CancellationToken.None).GetAwaiter().GetResult().ExecutedImage;

    /// <summary>Columns <paramref name="x0"/> to <paramref name="x1"/> of <paramref name="image"/>, each pixel made <paramref name="scale"/>×<paramref name="scale"/>.</summary>
    private static byte[] Upscale(RgbaImage image, int x0, int x1, int scale)
    {
        int w = (x1 - x0) * scale, h = image.Height * scale;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int src = (y / scale) * image.Stride + (x0 + x / scale) * 4, dst = (y * w + x) * 4;
                Array.Copy(image.Data, src, rgba, dst, 4);
                rgba[dst + 3] = 255;
            }
        return rgba;
    }

    private static void Png(string file, int w, int h, byte[] rgba)
    {
        using var stream = File.Create(file);
        PngWriter.Write(stream, w, h, rgba);
    }

    [Fact]
    public async Task Backgrounds_matches_an_unnamed_upscaled_set_to_its_rooms_writes_the_mod_and_check_mods_reports_it()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var rooms = new List<RoomModel>();
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
            if (RoomModel.TryCreate(lflf, out var r)) rooms.Add(r);
        var fort = rooms.First(r => r.RoomNo == 14);
        // A wide room whose halves are each wider than the screen's quarter, so neither is taken for an object.
        var wide = rooms.First(r => r.Width >= 1280 && r.Height == 480 && r.Width % 16 == 0);
        const int scale = 2;

        string dir = Path.Combine(Path.GetTempPath(), "mmucs-modding-tools-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(dir, "upscaled");
        Directory.CreateDirectory(source);
        try
        {
            var fortBg = Background(fort);
            var wideBg = Background(wide);
            Png(Path.Combine(source, "1 - abc.png"), fort.Width * scale, fort.Height * scale, Upscale(fortBg, 0, fort.Width, scale));
            int half = wide.Width / 2;
            Png(Path.Combine(source, "2 - left.png"), half * scale, wide.Height * scale, Upscale(wideBg, 0, half, scale));
            Png(Path.Combine(source, "3 - right.png"), (wide.Width - half) * scale, wide.Height * scale, Upscale(wideBg, half, wide.Width, scale));
            var noise = new byte[640 * scale * 480 * scale * 4];
            new Random(7).NextBytes(noise);
            for (int i = 3; i < noise.Length; i += 4) noise[i] = 255;
            Png(Path.Combine(source, "4 - noise.png"), 640 * scale, 480 * scale, noise);
            File.WriteAllText(Path.Combine(source, "5 - broken.jpg"), "not a picture");

            // No settings: a test mustn't save the user's.
            var vm = new ModdingToolsViewModel(root, Path.Combine(dir, "COMI.LA0"), null);
            Assert.Equal(Path.Combine(dir, "_mods", "UpscaledBackgrounds"), vm.DestinationFolder);
            Assert.False(vm.CanMatch);
            vm.SourceFolder = source;
            vm.Scale = scale;
            Assert.Equal("5 images to match.", vm.SourceHint);
            Assert.False(vm.CanWrite);

            await vm.MatchAsync();
            string fortFolder = ScummExporters.RoomFolderName(fort), wideFolder = ScummExporters.RoomFolderName(wide);
            var rows = vm.BackgroundRows.ToDictionary(r => r.Image);
            Assert.Equal($"rooms/{fortFolder}/background.png", rows["1 - abc.png"].Target);
            Assert.Equal($"rooms/{wideFolder}/background.png", rows["2 - left.png"].Target);
            Assert.Equal($"rooms/{wideFolder}/background.png", rows["3 - right.png"].Target);
            Assert.Equal("_unplaced/4 - noise.png", rows["4 - noise.png"].Target);
            Assert.Equal(ModCheck.Level.Warning, rows["4 - noise.png"].Level);
            Assert.Equal(ModCheck.Level.Problem, rows["5 - broken.jpg"].Level);
            Assert.StartsWith("4 images: 2 room backgrounds (1 joined from several images), 0 object images, 1 unplaced, 1 unreadable.", vm.MatchSummary);
            Assert.True(vm.CanWrite);

            // A changed scale needs a match again before writing.
            vm.Scale = 3;
            Assert.False(vm.CanWrite);
            vm.Scale = scale;
            Assert.True(vm.CanWrite);

            // The PNGs as written, looked at here: packing them when done has its own tests (PackWhenDoneTests).
            vm.BackgroundsUpscale.PackWhenDone = false;
            await vm.WriteAsync();
            Assert.True(vm.HasWritten);
            string mod = vm.DestinationFolder;
            var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(mod, "mod.json"))).RootElement;
            Assert.Equal(scale, json.GetProperty("scale").GetInt32());
            Assert.True(json.GetProperty("enabled").GetBoolean());
            // The wide room's halves joined at their places, as the whole room upscaled.
            var joined = PngReader.Load(Path.Combine(mod, "rooms", wideFolder, "background.png"));
            Assert.Equal((wide.Width * scale, wide.Height * scale), (joined.Width, joined.Height));
            string expected = Path.Combine(dir, "expected.png");
            Png(expected, wide.Width * scale, wide.Height * scale, Upscale(wideBg, 0, wide.Width, scale));
            Assert.Equal(PngReader.Load(expected).ToArgb(), joined.ToArgb());
            Assert.True(File.Exists(Path.Combine(mod, "rooms", fortFolder, "background.png")));
            Assert.True(File.Exists(Path.Combine(mod, "_unplaced", "4 - noise.png")));

            // Check mods sees it as the game will: two backgrounds, and what's left in _unplaced.
            await vm.CheckAsync();
            var row = vm.CheckRows.Single(r => r.Subtitle.StartsWith("UpscaledBackgrounds"));
            Assert.Equal($"Hi-res ×{scale}: 2 room backgrounds and 0 object images.", row.Lines[0].Text);
            Assert.Contains(row.Lines, l => l.Level == ModCheck.Level.Note && l.Text.StartsWith("_unplaced holds 1 image"));
            Assert.Equal(ModCheck.Level.Note, row.Level);

            // A background at the wrong size, and one under a folder that's no room, are warned of.
            Png(Path.Combine(mod, "rooms", fortFolder, "background.png"), fort.Width, fort.Height, Upscale(fortBg, 0, fort.Width, 1));
            Directory.CreateDirectory(Path.Combine(mod, "rooms", "999_nowhere"));
            Png(Path.Combine(mod, "rooms", "999_nowhere", "background.png"), 16, 16, new byte[16 * 16 * 4]);
            await vm.CheckAsync();
            row = vm.CheckRows.Single(r => r.Subtitle.StartsWith("UpscaledBackgrounds"));
            Assert.Equal(ModCheck.Level.Warning, row.Level);
            Assert.Contains(row.Lines, l => l.Level == ModCheck.Level.Warning && l.Text.StartsWith($"rooms/{fortFolder}/background.png: {fort.Width}×{fort.Height}, but room 14 is"));
            Assert.Contains(row.Lines, l => l.Level == ModCheck.Level.Warning && l.Text.StartsWith("rooms/999_nowhere/background.png: not drawn"));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A costume's cels as the export writes them (null: empty).</summary>
    private static RgbaImage[] Cels(ScummBlock akos)
    {
        var d = AkosParser.Parse(akos);
        var cels = new RgbaImage[d.CelOffsets.Length];
        for (int i = 0; i < cels.Length; i++)
        {
            var cel = AkosCelCache.GetCachedCelAsync(d, i, bakeImages: true, cacheDisabled: true, CancellationToken.None).GetAwaiter().GetResult();
            cels[i] = IndexedRenderer.RenderWithConfig(cel.ShaderDataImage, d.ResolvedColors, new CelExportConfig());
        }
        return cels;
    }

    /// <summary><paramref name="image"/> with <paramref name="pad"/> see-through columns on its left, each pixel made <paramref name="scale"/>×<paramref name="scale"/>, keeping its alpha.</summary>
    private static (int W, int H, byte[] Rgba) UpscaleCel(RgbaImage image, int scale, int pad = 0)
    {
        int w = (image.Width + pad) * scale, h = image.Height * scale;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = pad * scale; x < w; x++)
                Array.Copy(image.Data, (y / scale) * image.Stride + (x / scale - pad) * 4, rgba, (y * w + x) * 4, 4);
        return (w, h, rgba);
    }

    private static bool Busy(RgbaImage image)
    {
        if (image == null || image.Width < 12 || image.Height < 12) return false;
        var colours = new HashSet<int>();
        for (int i = 0; i < image.Data.Length; i += 4) if (image.Data[i + 3] > 200) colours.Add(BitConverter.ToInt32(image.Data, i));
        return colours.Count >= 6;
    }

    [Fact]
    public async Task Actors_places_cels_by_their_export_names_and_by_picture_writes_the_mod_and_check_mods_reports_it()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        // Two costumes in rooms with at least three cels with something to match on.
        var costumes = root.FindChildrenRecursive(ScummTag.AKOS).Where(a => CostumeCelMods.FolderOf(a) != null)
            .Select(a => (Akos: a, Folder: CostumeCelMods.FolderOf(a).Replace('\\', '/'), Cels: Cels(a)))
            .Where(c => c.Cels.Count(Busy) >= 3).Take(2).ToList();
        var (a, b) = (costumes[0], costumes[1]);
        int[] busyA = [.. Enumerable.Range(0, a.Cels.Length).Where(i => Busy(a.Cels[i])).Take(2)];
        int celB = Enumerable.Range(0, b.Cels.Length).First(i => Busy(b.Cels[i]));
        const int scale = 2;

        string dir = Path.Combine(Path.GetTempPath(), "mmucs-modding-actors-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(dir, "upscaled");
        try
        {
            // One cel in the export's folders; one drawn out 3 pixels to the left, with its offset in a meta.json beside it;
            // one named anyhow; noise; a broken file.
            string exported = Path.Combine(source, a.Folder);
            Directory.CreateDirectory(exported);
            var (w, h, px) = UpscaleCel(a.Cels[busyA[0]], scale);
            Png(Path.Combine(exported, ScummExporters.CelFile(busyA[0])), w, h, px);
            (w, h, px) = UpscaleCel(a.Cels[busyA[1]], scale, pad: 3);
            Png(Path.Combine(exported, ScummExporters.CelFile(busyA[1])), w, h, px);
            File.WriteAllText(Path.Combine(exported, "meta.json"), $$"""{ "cels": { "cel_{{busyA[1]:D3}}": { "x": -3, "y": 0 } } }""");
            Directory.CreateDirectory(Path.Combine(source, "loose"));
            (w, h, px) = UpscaleCel(b.Cels[celB], scale);
            Png(Path.Combine(source, "loose", "guy 1.png"), w, h, px);
            var noise = new byte[37 * scale * 23 * scale * 4];
            new Random(7).NextBytes(noise);
            Png(Path.Combine(source, "loose", "noise.png"), 37 * scale, 23 * scale, noise);
            File.WriteAllText(Path.Combine(source, "loose", "broken.png"), "not a picture");

            var vm = new ModdingToolsViewModel(root, Path.Combine(dir, "COMI.LA0"), null, ModdingTool.Actors);
            var actors = vm.Actors;
            Assert.True(vm.IsActors);
            Assert.Equal(Path.Combine(dir, "_mods", "UpscaledActors"), actors.DestinationFolder);
            Assert.False(actors.CanMatch);
            actors.SourceFolder = source;
            actors.Scale = scale;
            Assert.Equal("5 images to match.", actors.SourceHint);

            await actors.MatchAsync();
            var rows = actors.Rows.ToDictionary(r => r.Image);
            string named = $"{a.Folder}/{ScummExporters.CelFile(busyA[0])}", wider = $"{a.Folder}/{ScummExporters.CelFile(busyA[1])}";
            Assert.Equal(named, rows[named].Target);
            Assert.Equal("1.000", rows[named].Score);
            Assert.Equal(ModCheck.Level.Ok, rows[named].Level);
            Assert.Equal(wider, rows[wider].Target);
            Assert.Equal(ModCheck.Level.Note, rows[wider].Level);
            Assert.Contains("placed at -3,0 by its meta.json", rows[wider].Detail);
            // By picture: to costume B's cel, and to any other cel that is the same drawing.
            Assert.StartsWith($"{b.Folder}/{ScummExporters.CelFile(celB)}", rows["loose/guy 1.png"].Target.Split(" and ")[0]);
            Assert.Equal("1.000", rows["loose/guy 1.png"].Score);
            Assert.Equal(ModCheck.Level.Warning, rows["loose/noise.png"].Level);
            Assert.Equal("_unplaced/loose/noise.png", rows["loose/noise.png"].Target);
            Assert.Equal(ModCheck.Level.Problem, rows["loose/broken.png"].Level);
            Assert.StartsWith("4 images: 2 by name, 1 by picture, 1 unplaced, 1 unreadable.", actors.MatchSummary);
            Assert.True(actors.CanWrite);
            actors.Scale = 3;
            Assert.False(actors.CanWrite);
            actors.Scale = scale;

            await actors.WriteAsync();
            Assert.True(actors.HasWritten);
            string mod = actors.DestinationFolder;
            Assert.Equal(scale, System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(mod, "mod.json"))).RootElement.GetProperty("scale").GetInt32());
            // Packed when done (the default): each costume folder's cels are in its pack, found at their own paths.
            Assert.True(vm.ActorsUpscale.PackWhenDone);
            Assert.Contains(" Packed ", actors.WriteSummary);
            foreach (string folder in new[] { a.Folder, b.Folder })
                Assert.True(File.Exists(Path.Combine(mod, folder, ModPack.FileName)));
            Assert.True(ModSheets.Exists(Path.Combine(mod, named)));
            Assert.True(ModSheets.Exists(Path.Combine(mod, b.Folder, ScummExporters.CelFile(celB))));
            Assert.True(File.Exists(Path.Combine(mod, "_unplaced", "loose", "noise.png")));
            var meta = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(mod, a.Folder, "meta.json"))).RootElement;
            Assert.Equal(-3, meta.GetProperty("cels").GetProperty($"cel_{busyA[1]:D3}").GetProperty("x").GetInt32());

            // Check mods reads it as the game will: hi-res cels at ×2.
            await vm.CheckAsync();
            var row = vm.CheckRows.Single(r => r.Subtitle.StartsWith("UpscaledActors"));
            Assert.Contains(row.Lines, l => l.Text.StartsWith("Replaces ") && l.Text.Contains($"at ×{scale}"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Icons_writes_its_own_mod_and_check_mods_names_a_disc_copy_folder_once()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        // Room 3 (the icons) is on both discs: the export's folder for the second copy has the file's name added.
        var icons = ScummExporters.RoomFolders(root).Where(r => r.Room.RoomNo == 3).ToList();
        string first = icons.Single(r => r.Folder == r.BaseName).Folder, copy = icons.First(r => r.Folder != r.BaseName).Folder;
        var objects = icons[0].Room.Objects.Where(o => o.ImageCount > 0).Take(2).Select(o => ScummExporters.ObjectFrameFile(o, 0)).ToList();

        string dir = Path.Combine(Path.GetTempPath(), "mmucs-modding-icons-" + Guid.NewGuid().ToString("N"));
        string mod = Path.Combine(dir, "_mods", "UpscaledIcons");
        try
        {
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(mod).FullName, "mod.json"), """{ "enabled": true, "name": "Upscaled Icons", "scale": 4 }""");
            var vm = new ModdingToolsViewModel(root, Path.Combine(dir, "COMI.LA0"), null, ModdingTool.Icons);
            Assert.True(vm.IsIcons);
            Assert.Equal(mod, vm.IconsUpscale.DestinationFolder);
            Assert.Contains("icons.png", vm.IconsUpscale.What);

            // Two icons at ×4, and disc 2's copy of the first.
            var px = new byte[16 * 12 * 4];
            for (int k = 3; k < px.Length; k += 4) px[k] = 255;
            foreach (string file in new[] { Path.Combine(mod, "rooms", first, "objects", objects[0]), Path.Combine(mod, "rooms", first, "objects", objects[1]),
                                            Path.Combine(mod, "rooms", copy, "objects", objects[0]) })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                Png(file, 16, 12, px);
            }

            // Check mods: the two icons are drawn; disc 2's folder is one line saying the game never reads it.
            await vm.CheckAsync();
            var check = vm.CheckRows.Single(r => r.Subtitle.StartsWith("UpscaledIcons"));
            Assert.Contains(check.Lines, l => l.Text == "Hi-res ×4: 0 room backgrounds and 2 object images.");
            Assert.Contains(check.Lines, l => l.Level == ModCheck.Level.Warning && l.Text.StartsWith($"rooms/{copy}: not used (1 picture): it's the export's folder for room 3's copy on the other disc, and the game draws rooms/{first} for both."));
            Assert.DoesNotContain(check.Lines, l => l.Text.Contains("not drawn"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Check_mods_says_when_there_is_no_mods_folder_and_skips_a_mod_that_is_off()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-modcheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var root = new ScummBlock();
            var none = ModCheck.Run(root, Path.Combine(dir, "COMI.LA0"));
            Assert.Empty(none.Mods);
            Assert.StartsWith("There's no _mods folder beside the game", Assert.Single(none.General).Text);

            Directory.CreateDirectory(Path.Combine(dir, "_mods", "Off"));
            File.WriteAllText(Path.Combine(dir, "_mods", "Off", "mod.json"), """{ "enabled": false, "name": "Switched off", "scale": 4 }""");
            Directory.CreateDirectory(Path.Combine(dir, "_mods", "Broken"));
            File.WriteAllText(Path.Combine(dir, "_mods", "Broken", "mod.json"), "{ not json");
            var check = ModCheck.Run(root, Path.Combine(dir, "COMI.LA0"));
            var off = Assert.Single(check.Mods);
            Assert.Equal(("Off", "Switched off", false), (off.Id, off.Name, off.Enabled));
            Assert.Equal("Off: the game doesn't load it, so it isn't checked.", Assert.Single(off.Lines).Text);
            // The broken mod.json is said once, though every loader reads it.
            var problem = Assert.Single(check.General);
            Assert.Equal(ModCheck.Level.Problem, problem.Level);
            Assert.StartsWith("Broken/mod.json:", problem.Text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Pack_copies_a_hi_res_mod_at_half_its_scale_and_turns_the_original_off()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-modding-tools-" + Guid.NewGuid().ToString("N"));
        string mods = Path.Combine(dir, "_mods"), mod = Path.Combine(mods, "Actors"), game = Path.Combine(dir, "COMI.LA0");
        try
        {
            string costume = Path.Combine(mod, "rooms", "001_logo", "costumes", "akos_0");
            Directory.CreateDirectory(costume);
            File.WriteAllText(game, "");
            File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"enabled\": true, \"name\": \"Actors\", \"scale\": 4 }");
            var rgba = new byte[16 * 8 * 4];
            for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)(i % 4 == 3 ? 255 : i * 37);
            Png(Path.Combine(costume, "cel_000.png"), 16, 8, rgba);
            Directory.CreateDirectory(Path.Combine(mods, "Taken"));
            File.WriteAllText(Path.Combine(mods, "Taken", "x"), "");

            // Opened on another tool, so the Pack tool lists the mods once, here (shown, it lists them on its own as well).
            var vm = new ModdingToolsViewModel(null, game, null, ModdingTool.CheckMods);
            await vm.Pack.RefreshAsync();
            vm.Pack.Selected = vm.Pack.Mods.Single();
            Assert.True(vm.Pack.HasLowerScales);
            Assert.Equal(["×2"], vm.Pack.RescaleScales.Select(s => s.ToString()));
            Assert.Equal("Actors ×2", vm.Pack.RescaleName);
            Assert.Equal("Actors_2x", vm.Pack.RescaleFolder);
            Assert.True(vm.Pack.CanRescale);
            Assert.Equal("Make copy", vm.Pack.RescaleAction);
            vm.Pack.RescaleFolder = "Taken"; // has something in it
            Assert.False(vm.Pack.CanRescale);
            vm.Pack.RescaleFolder = "../Actors_2x";
            Assert.False(vm.Pack.CanRescale);
            vm.Pack.RescaleFolder = "Actors_2x";

            await vm.Pack.RescaleAsync();

            Assert.Contains("Actors is off", vm.Pack.Summary);
            var copy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(mods, "Actors_2x", "mod.json")))!;
            Assert.Equal(2, (int)copy["scale"]!);
            Assert.Equal("Actors ×2", (string)copy["name"]!);
            Assert.False((bool)System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "mod.json")))!["enabled"]!);
            var cel = ModSheets.Load(Path.Combine(mods, "Actors_2x", "rooms", "001_logo", "costumes", "akos_0", "cel_000.png"));
            Assert.Equal((8, 4), (cel.Width, cel.Height));
            Assert.True(File.Exists(Path.Combine(costume, "cel_000.png"))); // the original only read
            Assert.Equal(2, vm.Pack.Mods.Count);
            Assert.DoesNotContain(vm.Pack.Mods, r => r.Mod.Scale == 2 && ModPacker.LowerScales(r.Mod.Scale).Count > 0);

            // The copy is there now: the button makes it again, keeping the copy's name and that it's on.
            vm.Pack.Selected = vm.Pack.Mods.Single(r => r.Mod.Folder == mod);
            Assert.True(vm.Pack.Rebuilds);
            Assert.Equal("Rebuild copy", vm.Pack.RescaleAction);
            Assert.True(vm.Pack.CanRescale);
            Assert.Equal("Actors ×2", vm.Pack.RescaleName);
            File.Delete(Path.Combine(mods, "Actors_2x", "rooms", "001_logo", "costumes", "akos_0", ModPack.FileName));
            vm.Pack.TurnOffOriginal = false;

            await vm.Pack.RescaleAsync();

            Assert.StartsWith("Rebuilt the copy of Actors at ×2", vm.Pack.Summary);
            Assert.True(vm.Pack.HasResult);
            vm.Pack.Lines.Add(new LevelLine(ModCheck.Level.Warning, "a line"));
            vm.Pack.ClearResult(); // the summary and its lines go
            Assert.False(vm.Pack.HasResult);
            Assert.Empty(vm.Pack.Lines);
            Assert.True(File.Exists(Path.Combine(mods, "Actors_2x", "rooms", "001_logo", "costumes", "akos_0", ModPack.FileName)));
            Assert.True((bool)System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(mods, "Actors_2x", "mod.json")))!["enabled"]!);
            Assert.Equal(2, vm.Pack.Mods.Count);
            vm.Pack.RescaleFolder = "Taken"; // not a copy: still refused
            Assert.False(vm.Pack.CanRescale);
            Assert.Equal("Make copy", vm.Pack.RescaleAction);
        }
        finally { Directory.Delete(dir, true); }
    }
}
