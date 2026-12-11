using MMUCS.Core.Imaging;
using MMUCS.Desktop.ViewModels;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>The mod tools' "Pack the mod when done": on by default, and packs what a tool wrote at the mod's scale.</summary>
public class PackWhenDoneTests
{
    [Fact]
    public async Task Each_section_packs_by_default_and_a_written_mod_is_packed_at_its_scale()
    {
        var vm = new ModdingToolsViewModel(null, null, null);
        Assert.True(vm.BackgroundsUpscale.PackWhenDone);
        Assert.True(vm.ActorsUpscale.PackWhenDone);
        Assert.True(vm.IconsUpscale.PackWhenDone);

        string mod = Path.Combine(Path.GetTempPath(), "mmucs-pack-when-done-" + Guid.NewGuid().ToString("N"));
        try
        {
            string costume = Path.Combine(mod, "rooms", "001_logo", "costumes", "akos_0");
            Directory.CreateDirectory(costume);
            File.WriteAllText(Path.Combine(mod, "mod.json"), "{ \"enabled\": true, \"scale\": 2 }");
            using (var f = File.Create(Path.Combine(costume, "cel_000.png")))
                PngWriter.Write(f, 4, 4, Enumerable.Repeat(new byte[] { 200, 10, 10, 255 }, 16).SelectMany(p => p).ToArray());

            string said = await vm.PackWrittenAsync(mod, default);

            Assert.Contains("Packed 1 image in 1 folder.", said);
            Assert.False(File.Exists(Path.Combine(costume, "cel_000.png")));
            var frame = ModSheets.Find(Path.Combine(costume, "cel_000.png"));
            Assert.NotNull(frame?.Packed);
            Assert.Equal(2, frame.Scale);
            Assert.Equal(0xFFC80A0Au, ModSheets.Load(Path.Combine(costume, "cel_000.png")).ToArgb()[0]);
        }
        finally
        {
            if (Directory.Exists(mod)) Directory.Delete(mod, true);
        }
    }
}
