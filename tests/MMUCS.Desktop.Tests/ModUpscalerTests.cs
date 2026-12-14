using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.ViewModels;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>
/// The Modding Tools' "Upscale with a model" (<see cref="ModUpscaler"/>), on the game's own rooms and costumes, with a
/// stand-in for the upscaler program that repeats pixels (nothing neural is run): what it plans, the mod it writes (a
/// background at the mod's scale, sprite sheets the game reads as they are), and a second run skipping what's there.
/// Needs MMUCS_GAME.
/// </summary>
public partial class ModUpscalerTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private sealed class NearestUpscaler : NeuralUpscaler
    {
        public int Runs;
        public override string Title => "Nearest";
        public override string About => "repeats pixels (tests)";
        public override string Release => "test";
        public override string DownloadSize => "0";
        public override string DefaultModel => "nearest";
        protected override string Program => "nearest";
        protected override string FolderName => "nearest";
        protected override Uri Download(string platform) => new("https://example.invalid/nearest.zip");
        public override List<UpscaleModel> Models(string program) => [new("nearest", [2])];
        protected override IEnumerable<string> ModelArguments(string program, string model, int scale) => [];

        protected override void RunFolder(string program, string input, string output, string model, int scale, CancellationToken cancel)
        {
            Interlocked.Increment(ref Runs);
            foreach (string file in Directory.EnumerateFiles(input, "*.png"))
            {
                var png = PngReader.Load(file);
                var argb = png.ToArgb();
                int w = png.Width * scale, h = png.Height * scale;
                var rgba = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        uint c = argb[y / scale * png.Width + x / scale];
                        int i = (y * w + x) * 4;
                        (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, 255);
                    }
                using var stream = File.Create(Path.Combine(output, Path.GetFileName(file)));
                PngWriter.Write(stream, w, h, rgba);
            }
        }
    }

    [Fact]
    public async Task A_model_upscales_a_background_and_object_and_costume_sheets_into_a_mod_the_game_reads_then_skips_them()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var jobs = ModUpscaler.Plan(root, backgrounds: true, objects: true, costumes: true);
        // Each mod file is planned once, though a room or costume on both discs is in the game twice.
        Assert.Equal(jobs.Count, jobs.Select(j => j.Output).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(jobs, j => j.Kind == ModUpscaler.Kind.Background);
        Assert.Contains(jobs, j => j.Kind == ModUpscaler.Kind.Objects);
        Assert.All(jobs.Where(j => j.Kind == ModUpscaler.Kind.Costume), j => Assert.Matches(@"^rooms/[^/]+/costumes/akos_[0-9A-F]{8}/sheet\.png$", j.Output));
        Assert.Empty(ModUpscaler.Plan(root, false, false, false));
        Assert.All(ModUpscaler.Plan(root, false, false, true), j => Assert.Equal(ModUpscaler.Kind.Costume, j.Kind));

        var bg = jobs.First(j => j.Kind == ModUpscaler.Kind.Background && j.Room.RoomNo == 14);
        var objects = jobs.First(j => j.Kind == ModUpscaler.Kind.Objects && j.Room.RoomNo != ModUpscaler.IconsRoom);
        var costume = jobs.First(j => j.Kind == ModUpscaler.Kind.Costume);
        ModUpscaler.Job[] some = [bg, objects, costume];

        string mod = Path.Combine(Path.GetTempPath(), "mmucs-mod-upscaler-" + Guid.NewGuid().ToString("N"));
        try
        {
            var upscaler = new NearestUpscaler();
            var options = new ModUpscaler.Options(upscaler, "nearest", "nearest", 2);
            var done = new List<ModUpscaler.Progress>();
            await ModUpscaler.RunAsync(some, mod, options, done.Add);

            Assert.Equal(2, MMUCS.Core.Imaging.Upscaling.Upscaler.ModScale(mod));
            Assert.Equal(3, done.Count);
            Assert.All(done, p => Assert.Null(p.Error));
            // The background alone (opaque, colours only), then the sheets together (colours and alpha).
            Assert.Equal(3, upscaler.Runs);

            var background = PngReader.Load(Path.Combine(mod, bg.Output));
            Assert.Equal((bg.Room.Width * 2, bg.Room.Height * 2), (background.Width, background.Height));
            Assert.All(background.ToArgb(), c => Assert.Equal(0xFFu, c >> 24));

            foreach (var job in new[] { objects, costume })
            {
                var sheets = ModSheets.In(Path.Combine(mod, Path.GetDirectoryName(job.Output)));
                Assert.Empty(sheets.Problems);
                Assert.NotEmpty(sheets.Frames);
                Assert.All(sheets.Frames.Values, f => Assert.Equal(2, f.Scale));
            }
            // An object image is found by the game under its own name, on the sheet.
            string objectsDir = Path.Combine(mod, Path.GetDirectoryName(objects.Output));
            var anObject = objects.Room.Objects.First(o => o.ImageCount > 0);
            Assert.True(ModSheets.Exists(Path.Combine(objectsDir, ScummExporters.ObjectFrameFile(anObject, 0))));

            // Again: everything's there, so nothing is upscaled.
            done.Clear();
            await ModUpscaler.RunAsync(some, mod, options, done.Add);
            Assert.All(done, p => Assert.True(p.Skipped));
            Assert.Equal(3, upscaler.Runs);

            // Redo: the costume again, and a page left from an earlier run that it no longer has goes.
            string costumeDir = Path.Combine(mod, Path.GetDirectoryName(costume.Output));
            int pages = Directory.EnumerateFiles(costumeDir, "sheet*.png").Count();
            string stale = Path.Combine(costumeDir, SpriteSheet.PagePicture(ScummExporters.SheetName, pages));
            File.Copy(Path.Combine(mod, costume.Output), stale);
            File.Copy(SpriteSheet.LayoutOf(Path.Combine(mod, costume.Output)), SpriteSheet.LayoutOf(stale));
            done.Clear();
            await ModUpscaler.RunAsync([costume], mod, options with { Force = true }, done.Add);
            Assert.False(done.Single().Skipped);
            Assert.False(File.Exists(stale));
            Assert.False(File.Exists(SpriteSheet.LayoutOf(stale)));
            Assert.Empty(ModSheets.In(costumeDir).Problems);

            // A chunk: only the second job.
            done.Clear();
            await ModUpscaler.RunAsync(some, mod, options with { Force = true, Start = 1, Limit = 1 }, done.Add);
            Assert.Equal(objects, done.Single().Job);

            // Packed: the sheet's picture is in the folder's pack, not beside it, and the job is still done.
            Assert.Empty(ModPacker.Pack(costumeDir, 2).Problems);
            Assert.False(File.Exists(Path.Combine(mod, costume.Output)));
            Assert.True(File.Exists(Path.Combine(costumeDir, ModPack.FileName)));
            Assert.True(ModUpscaler.IsDone(mod, costume));
            done.Clear();
            await ModUpscaler.RunAsync([costume], mod, options, done.Add);
            Assert.True(done.Single().Skipped);
            // A pack that won't read doesn't count.
            File.WriteAllText(Path.Combine(costumeDir, ModPack.FileName), "not a pack");
            Assert.False(ModUpscaler.IsDone(mod, costume));
        }
        finally
        {
            if (Directory.Exists(mod)) Directory.Delete(mod, true);
        }
    }

    [Fact]
    public async Task The_icons_are_a_job_of_their_own_the_inventory_backdrop_goes_with_the_backgrounds_and_the_logo_room_has_only_costumes()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var all = ModUpscaler.Plan(root, backgrounds: true, objects: true, costumes: true);
        // The logo room is never shown: its costumes (the verb coin's) are upscaled, its background and objects aren't.
        Assert.DoesNotContain(all, j => j.Room.RoomNo == ModUpscaler.LogoRoom && j.Kind != ModUpscaler.Kind.Costume);
        Assert.Contains(all, j => j.Room.RoomNo == ModUpscaler.LogoRoom && j.Kind == ModUpscaler.Kind.Costume);
        Assert.DoesNotContain(all, j => j.Kind == ModUpscaler.Kind.Icons);
        // The low-res rooms: nothing of theirs, though the game has them, costumes and all.
        Assert.Equal([73, 76], ModUpscaler.LowResRooms.Order());
        foreach (int no in ModUpscaler.LowResRooms)
        {
            var (lflf, room, _, _) = ScummExporters.RoomFolders(root).First(r => r.Room.RoomNo == no);
            Assert.True(room.Width > 0 && lflf.Children.Any(c => c.Tag == ScummTag.AKOS));
            Assert.DoesNotContain(all, j => j.Room.RoomNo == no);
        }

        var icons = Assert.Single(ModUpscaler.Plan(root, false, false, false, icons: true));
        Assert.Equal(ModUpscaler.Kind.Icons, icons.Kind);
        Assert.Equal("rooms/003_icons/objects/icons.png", icons.Output);
        var backdrop = all.Single(j => j.Kind == ModUpscaler.Kind.Objects && j.Room.RoomNo == ModUpscaler.IconsRoom);
        Assert.Equal("rooms/003_icons/objects/sheet.png", backdrop.Output);

        string mod = Path.Combine(Path.GetTempPath(), "mmucs-mod-icons-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new ModUpscaler.Options(new NearestUpscaler(), "nearest", "nearest", 2);
            var done = new List<ModUpscaler.Progress>();
            await ModUpscaler.RunAsync([backdrop, icons], mod, options, done.Add);
            Assert.All(done, p => Assert.Null(p.Error));

            // Both sheets in the one folder; each object image is on one of them, by its size.
            string folder = Path.Combine(mod, "rooms", "003_icons", "objects");
            var sheets = ModSheets.In(folder);
            Assert.Empty(sheets.Problems);
            // A sheet's stem: the icons fill more than one page (icons.png, icons_p1.png…).
            string Of(string file) => SheetStemRegex().Replace(Path.GetFileNameWithoutExtension(sheets.Frames[file].Picture), "");
            foreach (var obj in backdrop.Room.Objects.Where(o => o.ImageCount > 0))
                Assert.Equal(ModUpscaler.IsIcon(obj) ? "icons" : "sheet", Of(ScummExporters.ObjectFrameFile(obj, 0)));
            var bg = backdrop.Room.Objects.Single(o => o.Name == "inventory-bg-object");
            Assert.False(ModUpscaler.IsIcon(bg));
            Assert.Equal("sheet", Of(ScummExporters.ObjectFrameFile(bg, 0)));
        }
        finally
        {
            if (Directory.Exists(mod)) Directory.Delete(mod, true);
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("_p\\d+$")]
    private static partial System.Text.RegularExpressions.Regex SheetStemRegex();

    [Fact]
    public void Backgrounds_and_Actors_upscale_with_a_model_by_default_into_their_own_mods()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-model-upscale-" + Guid.NewGuid().ToString("N"));
        // No root (no game) and no settings: nothing runs and nothing is saved.
        var vm = new ModdingToolsViewModel(null, Path.Combine(dir, "COMI.LA0"), null);
        Assert.False(vm.HaveUpscaled);
        Assert.False(vm.Actors.HaveUpscaled);
        Assert.Equal(["Real-ESRGAN", "Real-CUGAN", "waifu2x", "Built-in"], vm.Upscalers.Select(u => u.Title));
        Assert.Equal(Path.Combine(dir, "_mods", "UpscaledIcons"), vm.IconsUpscale.DestinationFolder);
        Assert.True(vm.Upscalers.Single(u => u.IsBuiltIn).HasProgram);
        Assert.False(vm.Upscalers.Single(u => u.IsBuiltIn).CanInstall);
        Assert.Equal(Path.Combine(dir, "_mods", "UpscaledBackgrounds"), vm.BackgroundsUpscale.DestinationFolder);
        Assert.Equal(Path.Combine(dir, "_mods", "UpscaledActors"), vm.ActorsUpscale.DestinationFolder);
        Assert.Contains("background.png", vm.BackgroundsUpscale.What);
        Assert.Contains("objects/sheet.png", vm.BackgroundsUpscale.What);
        Assert.DoesNotContain("costumes", vm.BackgroundsUpscale.What);
        Assert.Contains("costumes/akos_…/sheet.png", vm.ActorsUpscale.What);
        Assert.False(vm.BackgroundsUpscale.CanRun);
        Assert.Equal(vm.BackgroundsUpscale.Upscaler.Upscaler, vm.ActorsUpscale.Upscaler.Upscaler);

        // Built-in: its default model at ×4. Each list box is told its new list before what's picked from it, and a null
        // it writes back meanwhile (an int scale can't take it) changes nothing.
        var icons = vm.IconsUpscale;
        icons.Scale = 4;
        // From another upscaler: with no neural one installed, Built-in is already the one picked and choosing it says nothing.
        icons.Upscaler = vm.Upscalers.First(u => !u.IsBuiltIn);
        var said = new List<string>();
        icons.PropertyChanged += (_, e) => said.Add(e.PropertyName);
        icons.Upscaler = vm.Upscalers.Single(u => u.IsBuiltIn);
        Assert.Equal("xBRZ", icons.Model.Name);
        Assert.Equal(4, icons.Scale);
        Assert.Equal(4, icons.SelectedScale);
        Assert.Same(icons.Model, icons.SelectedModel);
        Assert.True(said.IndexOf(nameof(icons.Scales)) < said.LastIndexOf(nameof(icons.SelectedScale)));
        Assert.True(said.IndexOf(nameof(icons.Models)) < said.LastIndexOf(nameof(icons.SelectedModel)));
        icons.SelectedScale = null;
        icons.SelectedModel = null;
        Assert.Equal(4, icons.Scale);
        Assert.Equal("xBRZ", icons.Model.Name);
        icons.SelectedModel = icons.Models.Single(m => m.Name == "Trace");
        icons.SelectedScale = 8;
        Assert.Equal(("Trace", 8), (icons.Model.Name, icons.Scale));
        // xBRZ goes to 6: back to it, the scale is its preferred one.
        icons.SelectedModel = icons.Models.Single(m => m.Name == "xBRZ");
        Assert.Equal(4, icons.SelectedScale);
    }
}
