using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// A stand-in for an ncnn upscaler program: it enlarges each PNG of the folder by repeating its pixels, in C#, and counts
/// its runs. Nothing neural is run in the tests.
/// </summary>
internal sealed class NearestUpscaler : NeuralUpscaler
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
    public override List<UpscaleModel> Models(string program) => [new("nearest", [2, 3, 4])];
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

/// <summary>
/// <see cref="NeuralUpscaler"/>'s side of running an ncnn upscaler: how a picture goes in (its colours spread over the
/// see-through pixels, its alpha as grey) and comes back together, an opaque one in a single run, and how the models
/// beside each program are read. The programs themselves aren't run here.
/// </summary>
public class NeuralUpscalerTests
{
    [Fact]
    public void A_picture_goes_in_as_its_colours_spread_over_the_see_through_pixels_and_its_alpha_as_grey_and_comes_back_whole()
    {
        // A row: clear, red, clear, clear, 40% black (shadow), clear.
        uint[] argb = [0, 0xFFFF0000, 0, 0, 0x66000000, 0];
        var colour = NeuralUpscaler.Bleed(argb, 6, 1);
        Assert.Equal([0xFFFF0000, 0xFFFF0000, 0xFFFF0000, 0xFF000000, 0xFF000000, 0xFF000000], colour);
        var grey = NeuralUpscaler.AlphaAsGrey(argb);
        Assert.Equal([0xFF000000, 0xFFFFFFFF, 0xFF000000, 0xFF000000, 0xFF666666, 0xFF000000], grey);
        Assert.Equal([0x00FF0000, 0xFFFF0000, 0x00FF0000, 0x00000000, 0x66000000, 0x00000000], NeuralUpscaler.Combine(colour, grey));
        // Nothing opaque at all: black.
        Assert.Equal([0xFF000000, 0xFF000000], NeuralUpscaler.Bleed([0, 0], 2, 1));
    }

    [Fact]
    public void A_batch_runs_the_program_twice_for_colour_and_alpha_and_an_opaque_one_once()
    {
        var upscaler = new NearestUpscaler();
        uint[] cel = [0, 0xFFFF0000, 0x66000000, 0];
        var made = upscaler.Upscale("nearest", [(cel, 2, 2), ([0xFF00FF00], 1, 1)], "nearest", 2);
        Assert.Equal(2, upscaler.Runs);
        Assert.Equal(2, made.Count);
        // The cel's top-right pixel, now 2×2 at (2,0)…(3,1) of a 4-wide picture: red, opaque.
        Assert.Equal(0xFFFF0000, made[0][2]);
        Assert.Equal(0xFFFF0000, made[0][4 + 3]);
        // Its bottom-left is the shadow, 40% black; its corners stay see-through.
        Assert.Equal(0x66000000u, made[0][2 * 4]);
        Assert.Equal(0u, made[0][0] >> 24);
        Assert.Equal(0u, made[0][15] >> 24);
        Assert.Equal([0xFF00FF00, 0xFF00FF00, 0xFF00FF00, 0xFF00FF00], made[1]);

        var background = upscaler.Upscale("nearest", [([0x00123456, 0xFFABCDEF], 2, 1)], "nearest", 3, opaque: true);
        Assert.Equal(3, upscaler.Runs);
        // Opaque: its colours as they are (no bleeding), every pixel opaque.
        Assert.Equal(0xFF123456, background[0][0]);
        Assert.Equal(0xFFABCDEF, background[0][5]);
        Assert.Empty(upscaler.Upscale("nearest", [], "nearest", 2));
        Assert.Equal(3, upscaler.Runs);
    }

    [Fact]
    public void Pixels_go_to_RGBA_bytes_and_back()
    {
        uint[] argb = [0x80112233, 0xFFFFFFFF, 0];
        var rgba = NeuralUpscaler.ToRgba(argb);
        Assert.Equal([0x11, 0x22, 0x33, 0x80, 255, 255, 255, 255, 0, 0, 0, 0], rgba);
        Assert.Equal(argb, NeuralUpscaler.ToArgb(rgba, 3));
    }

    [Fact]
    public void Real_ESRGAN_s_models_beside_the_program_are_one_each_with_the_scales_their_names_give()
    {
        var esrgan = NeuralUpscaler.Esrgan;
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-esrgan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "models"));
        try
        {
            string program = Path.Combine(dir, esrgan.ProgramName);
            File.WriteAllText(program, "");
            foreach (string name in new[] { "realesr-animevideov3-x2", "realesr-animevideov3-x3", "realesr-animevideov3-x4", "realesrgan-x4plus", "realesrgan-x4plus-anime" })
            {
                File.WriteAllText(Path.Combine(dir, "models", name + ".param"), "");
                File.WriteAllText(Path.Combine(dir, "models", name + ".bin"), "");
            }
            var models = esrgan.Models(program);
            Assert.Equal(["realesr-animevideov3 (×2, ×3, ×4)", "realesrgan-x4plus (×4)", "realesrgan-x4plus-anime (×4)"], models.Select(m => m.ToString()));
            Assert.Equal(3, new UpscaleModel("x", [2, 3]).PreferredScale);
            Assert.Equal(program, esrgan.Find(program));
            Assert.Equal("realesrgan-x4plus-anime", esrgan.DefaultModel);
            Assert.EndsWith(OperatingSystem.IsWindows() ? "-windows.zip" : OperatingSystem.IsLinux() ? "-ubuntu.zip" : "-macos.zip", esrgan.DownloadUrl().ToString());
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
            Assert.Contains("nihui/realcugan-ncnn-vulkan/releases/download/20220728/realcugan-ncnn-vulkan-20220728-", cugan.DownloadUrl().ToString());
            Assert.NotEqual(NeuralUpscaler.Esrgan.InstallFolder, cugan.InstallFolder);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Waifu2x_s_models_are_a_folder_and_a_denoise_level_at_2_and_4()
    {
        var waifu = NeuralUpscaler.Waifu2x;
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-waifu2x-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string program = Path.Combine(dir, waifu.ProgramName);
            File.WriteAllText(program, "");
            Directory.CreateDirectory(Path.Combine(dir, "models-cunet"));
            foreach (string name in new[] { "scale2.0x_model", "noise1_scale2.0x_model", "noise3_scale2.0x_model", "noise2_model" })
                File.WriteAllText(Path.Combine(dir, "models-cunet", name + ".param"), "");
            var models = waifu.Models(program);
            Assert.Equal(["cunet no-denoise (×2, ×4)", "cunet denoise1x (×2, ×4)", "cunet denoise3x (×2, ×4)"], models.Select(m => m.ToString()));
            Assert.EndsWith(OperatingSystem.IsWindows() ? "-windows.zip" : OperatingSystem.IsLinux() ? "-linux.zip" : "-macos.zip", waifu.DownloadUrl().ToString());
            Assert.Empty(waifu.ExtraModels);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Real_ESRGAN_s_extra_models_are_ready_made_files_that_show_as_models_once_beside_it()
    {
        var esrgan = NeuralUpscaler.Esrgan;
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-esrgan-extra-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "models"));
        try
        {
            string program = Path.Combine(dir, esrgan.ProgramName);
            File.WriteAllText(program, "");
            var hfa = esrgan.ExtraModels.Single(m => m.Name == "4xHFA2k");
            Assert.StartsWith("https://raw.githubusercontent.com/upscayl/custom-models/main/models/", hfa.Url);
            Assert.False(esrgan.HasModel(program, hfa));
            foreach (string ext in new[] { ".param", ".bin" }) File.WriteAllText(Path.Combine(dir, "models", hfa.Name + ext), "");
            Assert.True(esrgan.HasModel(program, hfa));
            Assert.Equal(4, esrgan.Models(program).Single(m => m.Name == "4xHFA2k").PreferredScale);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_picture_written_as_RGB_reads_back_as_its_colours_opaque()
    {
        const int W = 117, H = 5;
        var rgba = new byte[W * H * 4];
        for (int i = 0; i < W * H; i++) (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)i, (byte)(i * 3), (byte)(i * 7), (byte)(i % 2 * 255));
        using var stream = new MemoryStream();
        PngWriter.WriteRgb(stream, W, H, rgba);
        var back = PngReader.Read(stream.ToArray()).ToArgb();
        for (int i = 0; i < W * H; i++) Assert.Equal(0xFF000000u | (uint)(rgba[i * 4] << 16 | rgba[i * 4 + 1] << 8 | rgba[i * 4 + 2]), back[i]);
    }
}
