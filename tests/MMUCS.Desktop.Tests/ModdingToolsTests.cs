using MMUCS.Core;
using MMUCS.Core.Imaging;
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
