using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Imaging.Vector;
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
            Assert.True(File.Exists(Path.Combine(mod, named)));
            Assert.True(File.Exists(Path.Combine(mod, b.Folder, ScummExporters.CelFile(celB))));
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
    public async Task Icons_upscales_a_mod_in_place_a_picture_at_a_time_or_all_and_check_mods_names_a_disc_copy_folder_once()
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
            static byte[] Picture(byte red)
            {
                var px = new byte[4 * 3 * 4];
                for (int i = 0; i < 12; i++) (px[i * 4], px[i * 4 + 3]) = (i % 2 == 0 ? red : (byte)0, i % 3 == 0 ? (byte)0 : (byte)255);
                return px;
            }
            string a = Path.Combine(mod, "rooms", first, "objects", objects[0]), b = Path.Combine(mod, "rooms", first, "objects", objects[1]);
            string aCopy = Path.Combine(mod, "rooms", copy, "objects", objects[0]);
            foreach (var (file, red) in new[] { (a, (byte)200), (aCopy, (byte)200), (b, (byte)90) })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                Png(file, 4, 3, Picture(red));
            }

            var vm = new ModdingToolsViewModel(root, Path.Combine(dir, "COMI.LA0"), null, ModdingTool.Icons);
            var tool = vm.Icons;
            Assert.True(vm.IsIcons);
            Assert.Equal(mod, tool.ModFolder);
            Assert.Equal(4, tool.Scale);
            Assert.Equal(UpscaleMethod.Trace, tool.Method.Method);
            Assert.Equal("3 pictures, none upscaled yet.", tool.FolderHint);
            Assert.True(tool.CanUpscale);

            // One picture to try: the first, written to disc 2's copy too; the start moves on.
            tool.OnlySome = true;
            tool.Count = 1;
            await tool.UpscaleAsync();
            for (int i = 0; i < 100 && tool.Rows.Count < 1; i++) await Task.Delay(10);
            var row = Assert.Single(tool.Rows);
            Assert.Equal(ModCheck.Level.Ok, row.Level);
            Assert.Equal("4×3 → 16×12", row.Size);
            Assert.Equal($"Also written to rooms/{copy}/objects/{objects[0]}.", row.Detail);
            Assert.StartsWith("Upscaled 1 of 2 distinct pictures (#0–#0) by trace at ×4", tool.Summary);
            Assert.Equal(1, tool.Start);
            Assert.Equal(16, PngReader.Load(a).Width);
            Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(aCopy));
            Assert.Equal(4, PngReader.Load(b).Width);

            // All of them by xBRZ: each from its original in _source, never upscaled twice.
            tool.OnlySome = false;
            tool.Method = tool.Methods.Single(m => m.Method == UpscaleMethod.Xbrz);
            await tool.UpscaleAsync();
            for (int i = 0; i < 100 && tool.Rows.Count < 2; i++) await Task.Delay(10);
            Assert.Equal(2, tool.Rows.Count);
            Assert.StartsWith("Upscaled 2 of 2 distinct pictures by xbrz at ×4", tool.Summary);
            foreach (string file in new[] { a, b, aCopy }) Assert.Equal(16, PngReader.Load(file).Width);
            Assert.Equal("3 pictures, 3 upscaled before (the originals are in _source, and are what's upscaled again).", tool.FolderHint);
            tool.Method = tool.Methods.Single(m => m.Method == UpscaleMethod.Xbrz);
            tool.Scale = 8;
            Assert.False(tool.CanUpscale); // xBRZ goes to 6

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
    public async Task Svg_cels_previews_a_cel_traced_from_each_picture_and_writes_the_chosen_cels_into_a_mod()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-svgcels-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var vm = new ModdingToolsViewModel(root, Path.Combine(dir, "COMI.LA0"), null, ModdingTool.SvgCels);
            var tool = vm.Svg;
            Assert.True(vm.IsSvgCels);
            Assert.Equal(2, tool.Costume);
            Assert.Equal(687, tool.Cel);
            Assert.Equal(Path.Combine(dir, "_mods", "SvgCels"), tool.Destination);

            // Each of MMUCS's own pictures, at 2× zoom: the three images are the cel's size times the zoom.
            tool.Zoom = 2;
            foreach (var source in new[] { CelSource.Game, CelSource.Nearest, CelSource.Xbrz })
            {
                tool.Source = tool.Sources.Single(x => x.Source == source);
                tool.Tolerance = 0.5;
                await tool.RefreshAsync();
                var preview = tool.Preview;
                Assert.NotNull(preview);
                Assert.Null(tool.PreviewStatus);
                Assert.Equal((150, 542), (preview.Game.Width, preview.Game.Height));
                Assert.Equal((150, 542), (preview.Svg.Width, preview.Svg.Height));
                Assert.Equal(source == CelSource.Game, preview.Picture == null);
                Assert.StartsWith("Cel 687, 75×271: ", preview.Stats);
                // Pixels repeated and traced at the default tolerance come back exactly.
                if (source == CelSource.Nearest) Assert.Contains("Back at the game's size 0 of ", preview.Stats);
                // The SVG's shadow is the game's 40% black where the game's pixels are, not its raw palette colour.
                int shadow = 0, black = 0;
                for (int i = 0; i < preview.Game.Data.Length; i += 4)
                {
                    if (preview.Game.Data[i + 3] != 0x66) continue;
                    shadow++;
                    var svgPx = preview.Svg.Data.AsSpan(i, 4);
                    if (svgPx[0] < 0x10 && svgPx[1] < 0x10 && svgPx[2] < 0x10 && svgPx[3] is > 0x40 and < 0x90) black++;
                }
                Assert.True(shadow > 0, "cel 687 has shadow");
                Assert.True(black > shadow * 0.8, $"{black} of {shadow} shadow pixels are 40% black in the SVG");
            }

            // A cel the costume hasn't says so.
            tool.Cel = 5000;
            await tool.RefreshAsync();
            Assert.StartsWith("Costume 2 has no cel 5000", tool.PreviewStatus);
            tool.Cel = 687;

            // A mod's cels: one missing says so.
            string upscaled = Path.Combine(dir, "Upscaled");
            Directory.CreateDirectory(upscaled);
            File.WriteAllText(Path.Combine(upscaled, "mod.json"), "{ \"scale\": 4 }");
            tool.Source = tool.Sources.Single(x => x.Source == CelSource.Mod);
            tool.ModFolder = upscaled;
            await tool.RefreshAsync();
            Assert.StartsWith("The mod has no ", tool.PreviewStatus);

            // Two cels by xBRZ at merge 16 and clipped, into the mod folder; they read back as SVG cels.
            tool.Source = tool.Sources.Single(x => x.Source == CelSource.Xbrz);
            tool.Merge = 16;
            tool.Clip = true;
            tool.Costumes = "2";
            tool.Animations = "";
            tool.Cels = "682, 683";
            Assert.True(tool.CanWrite);
            await tool.WriteAsync();
            Assert.True(tool.HasWritten);
            Assert.StartsWith("Wrote 2 SVG cels of costume 2 (merge 16 + clip, from xBRZ) in ", tool.WriteSummary);
            string folder = Directory.GetDirectories(Path.Combine(tool.Destination, "rooms"), "akos_*", SearchOption.AllDirectories).Single();
            var written = Directory.GetFiles(folder).Select(Path.GetFileName).Order().ToArray();
            Assert.Equal(["cel_682.svg", "cel_683.svg"], written);
            Assert.Equal(4, Upscaler.ModScale(tool.Destination));
            var svg = MMUCS.Core.Imaging.Vector.SvgCel.Load(Path.Combine(folder, "cel_682.svg"));
            Assert.Equal(69, svg.PixelWidth);
            Assert.Contains(svg.Fills, f => f.Clip != null);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Svg_cels_previews_the_cel_the_costume_viewer_shows_and_shows_the_game_pixels_before_upscaling()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var viewer = new AkosViewModel();
        var vm = new ModdingToolsViewModel(root, null, null, ModdingTool.SvgCels, viewer);
        var tool = vm.Svg;
        Assert.False(tool.IsFollowing);
        Assert.StartsWith("Costume 2, cel 687. Choose a costume", tool.CelText);
        Assert.True(tool.HasViewer);
        Assert.Contains(tool.CostumeChoices, c => c.Label.StartsWith("3"));

        // The viewer's costume and cel are the preview's.
        var akos = RoomActors.CostumeBlock(root, 3);
        Assert.NotNull(akos);
        viewer.Block = akos;
        Assert.False(tool.IsFollowing);
        viewer.SelectedCel = new CelItem(4, 0, 0);
        Assert.True(tool.IsFollowing);
        Assert.Equal((3, 4), ((int)tool.Costume, (int)tool.Cel));
        Assert.StartsWith("Costume 3, cel 4: the one the Costume viewer shows", tool.CelText);

        // A picture that has to be made: the game's pixels show first, alone, then the rest.
        tool.Source = tool.Sources.Single(x => x.Source == CelSource.Xbrz);
        var shown = new List<SvgCelPreview>();
        tool.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(tool.Preview)) shown.Add(tool.Preview); };
        await tool.RefreshAsync();
        Assert.Null(tool.PreviewStatus);
        Assert.Equal(2, shown.Count);
        Assert.NotNull(shown[0].Game);
        Assert.Null(shown[0].Svg);
        Assert.NotNull(shown[1].Svg);
        // Again: the picture is kept, so it traces straight away.
        shown.Clear();
        tool.Tolerance = 2;
        await tool.RefreshAsync();
        Assert.Single(shown);

        // Real-ESRGAN's input: the shadow a flat opaque colour none of the cel's is near, put back as 40% black after.
        var costume = CostumeTracing.Open(root, 2);
        var cel = costume.Cel(687);
        Assert.True(costume.HasShadow(cel));
        uint key = costume.ShadowKey(cel);
        var keyed = costume.Argb(cel, key);
        Assert.All(keyed, c => Assert.True(c >> 24 is 0 or 0xFF));
        Assert.Contains(0xFF000000u | key, keyed);
        var big = CostumeTracing.Repeat(keyed, cel.Width, cel.Height, 4);
        // A fringe of the shadow's colour far from any shadow (an upscaler's ringing) isn't shadow; a half-opaque edge is opaque.
        int far = Enumerable.Range(0, cel.Width * cel.Height).First(i =>
            Enumerable.Range(-2, 5).All(dy => Enumerable.Range(-2, 5).All(dx =>
                i % cel.Width + dx is var x && i / cel.Width + dy is var y && (x < 0 || y < 0 || x >= cel.Width || y >= cel.Height ||
                cel.Pixels[y * cel.Pitch + x] is var v && (v == costume.Transparent || !costume.IsShadow(v))))) &&
            cel.Pixels[i / cel.Width * cel.Pitch + i % cel.Width] != costume.Transparent);
        int farBig = far / cel.Width * 4 * cel.Width * 4 + far % cel.Width * 4;
        uint was = big[farBig];
        big[farBig] = 0xFF000000u | key;
        big[farBig + 1] = (big[farBig + 1] & 0xFFFFFF) | 0x90000000u;
        costume.RestoreShadow(big, cel, key);
        Assert.Equal(0xFF000000u | key, big[farBig]);
        Assert.Equal(0xFFu, big[farBig + 1] >> 24);
        big[farBig] = was;
        Assert.Equal(CostumeTracing.Repeat(costume.Argb(cel), cel.Width, cel.Height, 4), big);

        // A chore's step in the viewer: the preview is that frame, its cels placed as the step places them.
        await viewer.LoadAsync(RoomActors.CostumeBlock(root, 2));
        Assert.Equal(2, (int)tool.Costume);
        Assert.Equal("2", tool.ViewerCostume?.Label.Split(' ')[0]);
        var step = viewer.Chores.SelectMany(Flatten).First(n => n.StepPos >= 0);
        viewer.SelectedChoreNode = step;
        Assert.NotNull(viewer.ShownFrame);
        Assert.NotNull(tool.Frame);
        Assert.Equal(viewer.ShownFrame.Cels.Select(c => c.Cel), tool.Frame.Select(c => c.Cel));
        Assert.Contains("the frame the Costume viewer shows", tool.CelText);
        tool.Source = tool.Sources.Single(x => x.Source == CelSource.Nearest);
        tool.Zoom = 2;
        await tool.RefreshAsync();
        Assert.Null(tool.PreviewStatus);
        Assert.StartsWith("Frame of cel", tool.Preview.Stats);
        var (l, t, r, b) = (tool.Frame.Min(c => c.X), tool.Frame.Min(c => c.Y), tool.Frame.Max(c => c.X + c.Width), tool.Frame.Max(c => c.Y + c.Height));
        Assert.Equal(((r - l) * 2, (b - t) * 2), (tool.Preview.Svg.Width, tool.Preview.Svg.Height));
        // A cel selected again: that cel alone.
        viewer.SelectedCel = viewer.Cels.First(c => c.Index == 596);
        Assert.Null(tool.Frame);
        Assert.Equal(596, (int)tool.Cel);

        // Closed, the window no longer follows.
        vm.Detach();
        viewer.SelectedCel = new CelItem(5, 0, 0);
        Assert.Equal(596, (int)tool.Cel);
    }

    private static IEnumerable<ChoreNode> Flatten(ChoreNode node) => node.Children.SelectMany(Flatten).Prepend(node);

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
}
