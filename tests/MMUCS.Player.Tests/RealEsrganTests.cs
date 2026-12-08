using MMUCS.Core.Imaging.Upscaling;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// <see cref="RealEsrgan"/>'s side of running Real-ESRGAN: how a cel goes in (its colours spread over the see-through
/// pixels, its alpha as grey) and comes back together, and how the models beside the program are read. The program
/// itself isn't run here.
/// </summary>
public class RealEsrganTests
{
    [Fact]
    public void A_cel_goes_in_as_its_colours_spread_over_the_see_through_pixels_and_its_alpha_as_grey_and_comes_back_whole()
    {
        // A row: clear, red, clear, clear, 40% black (shadow), clear.
        uint[] argb = [0, 0xFFFF0000, 0, 0, 0x66000000, 0];
        var colour = RealEsrgan.Bleed(argb, 6, 1);
        Assert.Equal([0xFFFF0000, 0xFFFF0000, 0xFFFF0000, 0xFF000000, 0xFF000000, 0xFF000000], colour);
        var grey = RealEsrgan.AlphaAsGrey(argb);
        Assert.Equal([0xFF000000, 0xFFFFFFFF, 0xFF000000, 0xFF000000, 0xFF666666, 0xFF000000], grey);
        Assert.Equal([0x00FF0000, 0xFFFF0000, 0x00FF0000, 0x00000000, 0x66000000, 0x00000000], RealEsrgan.Combine(colour, grey));
        // Nothing opaque at all: black.
        Assert.Equal([0xFF000000, 0xFF000000], RealEsrgan.Bleed([0, 0], 2, 1));
    }

    [Fact]
    public void The_models_beside_the_program_are_one_each_with_the_scales_their_names_give()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-esrgan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "models"));
        try
        {
            string program = Path.Combine(dir, RealEsrgan.ProgramName);
            File.WriteAllText(program, "");
            foreach (string name in new[] { "realesr-animevideov3-x2", "realesr-animevideov3-x3", "realesr-animevideov3-x4", "realesrgan-x4plus", "realesrgan-x4plus-anime" })
            {
                File.WriteAllText(Path.Combine(dir, "models", name + ".param"), "");
                File.WriteAllText(Path.Combine(dir, "models", name + ".bin"), "");
            }
            var models = RealEsrgan.Models(program);
            Assert.Equal(["realesr-animevideov3 (×2, ×3, ×4)", "realesrgan-x4plus (×4)", "realesrgan-x4plus-anime (×4)"], models.Select(m => m.ToString()));
            Assert.Equal(program, RealEsrgan.Find(program));
            Assert.Empty(RealEsrgan.Models(Path.Combine(dir, "models", "nothing-here")));
            Assert.EndsWith(OperatingSystem.IsWindows() ? "-windows.zip" : OperatingSystem.IsLinux() ? "-ubuntu.zip" : "-macos.zip", RealEsrgan.DownloadUrl().ToString());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Real_CUGAN_s_models_are_a_set_and_a_denoise_level_at_the_scales_the_set_has_it()
    {
        var cugan = NeuralUpscaler.Cugan;
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-cugan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string program = Path.Combine(dir, cugan.ProgramName);
            File.WriteAllText(program, "");
            var files = new Dictionary<string, string[]>
            {
                ["models-se"] = ["up2x-conservative", "up2x-denoise1x", "up3x-conservative", "up4x-conservative", "up4x-no-denoise"],
                ["models-pro"] = ["up2x-conservative", "up3x-conservative"],
                ["models-nose"] = ["up2x-no-denoise", "up2x-something-else"],
            };
            foreach (var (set, names) in files)
            {
                Directory.CreateDirectory(Path.Combine(dir, set));
                foreach (string name in names)
                    foreach (string ext in new[] { ".param", ".bin" }) File.WriteAllText(Path.Combine(dir, set, name + ext), "");
            }
            var models = cugan.Models(program);
            Assert.Equal(["nose no-denoise (×2)", "pro conservative (×2, ×3)", "se conservative (×2, ×3, ×4)", "se denoise1x (×2)", "se no-denoise (×4)"],
                         models.Select(m => m.ToString()));
            Assert.Equal(4, models.Single(m => m.Name == "se conservative").PreferredScale);
            Assert.Equal(3, models.Single(m => m.Name == "pro conservative").PreferredScale);
            Assert.Equal(program, cugan.Find(program));
            Assert.Equal("Real-CUGAN", cugan.Title);
            Assert.Contains("nihui/realcugan-ncnn-vulkan/releases/download/20220728/realcugan-ncnn-vulkan-20220728-", cugan.DownloadUrl().ToString());
            Assert.NotEqual(NeuralUpscaler.Esrgan.InstallFolder, cugan.InstallFolder);
        }
        finally { Directory.Delete(dir, true); }
    }
}
