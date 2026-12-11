using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// A neural upscaler's portable build (one of nihui's ncnn-vulkan programs and its models, run on the GPU through Vulkan),
/// fetched from its GitHub release into MMUCS's own folder (<see cref="InstallFolder"/>) or found on the PATH, and run on
/// a batch of pictures. It isn't part of MMUCS: a separate program the user installs from the Modding Tools.
/// <see cref="Esrgan"/> is Real-ESRGAN (more ready-made models to fetch), <see cref="Cugan"/> Real-CUGAN (trained on anime
/// drawings: cleaner lines and flat fills), <see cref="Waifu2x"/> waifu2x. <see cref="BuiltIn"/> isn't neural nor a
/// program: MMUCS's own pixel-art scalers (xBRZ and Trace), offered in the same list, with nothing to install.
/// </summary>
/// <remarks>
/// The program's own handling of see-through pixels isn't relied on: each picture goes in twice, once with its colours
/// spread out over the see-through pixels (so edges don't blend with a background colour) and once as its alpha in grey,
/// and the two results are put back together (<see cref="Bleed"/>, <see cref="AlphaAsGrey"/>, <see cref="Combine"/>).
/// An opaque picture (a background) goes in once.
/// </remarks>
public abstract class NeuralUpscaler
{
    /// <summary>Real-ESRGAN (realesrgan-ncnn-vulkan).</summary>
    public static readonly NeuralUpscaler Esrgan = new RealEsrganUpscaler();

    /// <summary>Real-CUGAN (realcugan-ncnn-vulkan).</summary>
    public static readonly NeuralUpscaler Cugan = new RealCuganUpscaler();

    /// <summary>waifu2x (waifu2x-ncnn-vulkan): cleans up and doubles drawings, flat colours with clean edges.</summary>
    public static readonly NeuralUpscaler Waifu2x = new Waifu2xUpscaler();

    /// <summary>MMUCS's own scalers (<see cref="XbrzScaler"/>, <see cref="PixelTracer"/>), run in this process: no program, no GPU.</summary>
    public static readonly NeuralUpscaler BuiltIn = new BuiltInUpscaler();

    /// <summary>Every upscaler, in the order the Modding Tools offer them.</summary>
    public static IReadOnlyList<NeuralUpscaler> All { get; } = [Esrgan, Cugan, Waifu2x, BuiltIn];

    /// <summary>Whether it's part of MMUCS (<see cref="BuiltIn"/>): nothing to install or choose, and <see cref="Find"/> always has it.</summary>
    public virtual bool IsBuiltIn => false;

    /// <summary>
    /// Models that can be fetched one at a time into the program's models folder, ready to run as they are (already ncnn
    /// files, nothing to convert); none for most.
    /// </summary>
    public virtual IReadOnlyList<ExtraModel> ExtraModels => [];

    /// <summary>Where <see cref="ExtraModels"/> go for <paramref name="program"/>, or null when it takes none.</summary>
    protected virtual string ExtraModelsFolder(string program) => null;

    /// <summary>The extensions of a model's files (an ncnn model's .param and .bin), each fetched from its URL with the extension added.</summary>
    protected virtual IReadOnlyList<string> ModelFiles => [".param", ".bin"];

    /// <summary>Whether <paramref name="model"/> is already beside <paramref name="program"/>.</summary>
    public bool HasModel(string program, ExtraModel model) =>
        ExtraModelsFolder(program) is { } dir && ModelFiles.All(ext => File.Exists(Path.Combine(dir, model.Name + ext)));

    /// <summary>Fetches <paramref name="model"/>'s files into <paramref name="program"/>'s models folder (each written whole, or not at all).</summary>
    public async Task InstallModelAsync(HttpClient http, string program, ExtraModel model, IProgress<(long Done, long? Total)> progress = null,
                                        CancellationToken cancel = default)
    {
        string dir = ExtraModelsFolder(program) ?? throw new InvalidOperationException($"{Title} takes no other models");
        Directory.CreateDirectory(dir);
        long before = 0;
        foreach (string ext in ModelFiles)
        {
            string file = Path.Combine(dir, model.Name + ext), part = file + ".part";
            try
            {
                using (var response = await http.GetAsync(new Uri(model.Url + ext), HttpCompletionOption.ResponseHeadersRead, cancel))
                {
                    response.EnsureSuccessStatusCode();
                    long? total = response.Content.Headers.ContentLength;
                    await using var from = await response.Content.ReadAsStreamAsync(cancel);
                    await using var to = File.Create(part);
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    int n;
                    while ((n = await from.ReadAsync(buffer, cancel)) > 0)
                    {
                        await to.WriteAsync(buffer.AsMemory(0, n), cancel);
                        done += n;
                        progress?.Report((before + done, total is long t ? before + t : null));
                    }
                    before += done;
                }
                File.Move(part, file, overwrite: true);
            }
            finally
            {
                try { File.Delete(part); } catch (IOException) { }
            }
        }
    }

    /// <summary>Its name, for messages ("Real-ESRGAN").</summary>
    public abstract string Title { get; }

    /// <summary>What it's good at, for the list it's picked from.</summary>
    public abstract string About { get; }

    /// <summary>The release fetched.</summary>
    public abstract string Release { get; }

    /// <summary>About how big its download is, for the install button's note.</summary>
    public abstract string DownloadSize { get; }

    /// <summary>The model picked when none has been: one that suits the game's drawings.</summary>
    public abstract string DefaultModel { get; }

    /// <summary>The program's name without an extension.</summary>
    protected abstract string Program { get; }

    /// <summary>The release's zip for this system, given "windows", "ubuntu" or "macos".</summary>
    protected abstract Uri Download(string platform);

    /// <summary>Its folder under MMUCS's tools folder.</summary>
    protected abstract string FolderName { get; }

    /// <summary>The models beside a program (a folder of its).</summary>
    public abstract List<UpscaleModel> Models(string program);

    /// <summary>The arguments that pick <paramref name="model"/> at <paramref name="scale"/> for <paramref name="program"/>.</summary>
    protected abstract IEnumerable<string> ModelArguments(string program, string model, int scale);

    /// <summary>The program's file name on this system.</summary>
    public string ProgramName => OperatingSystem.IsWindows() ? Program + ".exe" : Program;

    /// <summary>What Install does, for the note shown while it isn't installed.</summary>
    public string InstallNote =>
        $"Not installed. Install fetches its portable build ({Release}, {DownloadSize}, from its GitHub release) into {InstallFolder}. It runs on the GPU through Vulkan.";

    /// <summary>Where <see cref="InstallAsync"/> puts it: MMUCS's folder/tools/&lt;its folder&gt;.</summary>
    public string InstallFolder => Path.Combine(CorePaths.Root, "tools", FolderName);

    /// <summary>The release's zip for this system (Windows, Linux or macOS), or null for another.</summary>
    public Uri DownloadUrl() => !IsBuiltIn && Platform() is { } p ? Download(p) : null;

    private static string Platform() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "ubuntu" : OperatingSystem.IsMacOS() ? "macos" : null;

    public override string ToString() => $"{Title}: {About}";

    /// <summary>
    /// The program: <paramref name="chosen"/> when it's a file, else the installed copy (anywhere under
    /// <see cref="InstallFolder"/>), else one on the PATH; null when there's none.
    /// </summary>
    public string Find(string chosen = null)
    {
        if (IsBuiltIn) return BuiltInUpscaler.ProgramMarker;
        if (!string.IsNullOrWhiteSpace(chosen) && File.Exists(chosen)) return chosen;
        if (Directory.Exists(InstallFolder))
            foreach (string file in Directory.EnumerateFiles(InstallFolder, ProgramName, SearchOption.AllDirectories))
                return file;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string file = Path.Combine(dir, ProgramName);
            if (File.Exists(file)) return file;
        }
        return null;
    }

    /// <summary>The folder a program is in.</summary>
    protected static string FolderOf(string program) => Path.GetDirectoryName(Path.GetFullPath(program));

    /// <summary>
    /// Fetches the release's zip for this system and unpacks it into <see cref="InstallFolder"/> (replacing what's
    /// there), the program made runnable; returns the program. <paramref name="progress"/> gets the bytes fetched and the
    /// total when the server gives it.
    /// </summary>
    public async Task<string> InstallAsync(HttpClient http, IProgress<(long Done, long? Total)> progress = null, CancellationToken cancel = default)
    {
        var url = DownloadUrl() ?? throw new PlatformNotSupportedException($"{Title}'s release has builds for Windows, Linux and macOS only");
        string zip = Path.Combine(Path.GetTempPath(), $"mmucs-{FolderName}-{Guid.NewGuid():N}.zip");
        try
        {
            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel))
            {
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;
                await using var from = await response.Content.ReadAsStreamAsync(cancel);
                await using var to = File.Create(zip);
                var buffer = new byte[1 << 16];
                long done = 0;
                int n;
                while ((n = await from.ReadAsync(buffer, cancel)) > 0)
                {
                    await to.WriteAsync(buffer.AsMemory(0, n), cancel);
                    done += n;
                    progress?.Report((done, total));
                }
            }
            if (Directory.Exists(InstallFolder)) Directory.Delete(InstallFolder, true);
            Directory.CreateDirectory(InstallFolder);
            ZipFile.ExtractToDirectory(zip, InstallFolder);
        }
        finally
        {
            try { File.Delete(zip); } catch (IOException) { }
        }
        string program = Find() is { } found && found.StartsWith(InstallFolder, StringComparison.Ordinal) ? found
            : throw new InvalidDataException($"the release's zip has no {ProgramName}");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(program, File.GetUnixFileMode(program) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        return program;
    }

    /// <summary>
    /// <paramref name="pictures"/> (ARGB, each with its size) upscaled by <paramref name="scale"/> with
    /// <paramref name="model"/>: all of them in two runs of the program (colours, then alpha), so the model is loaded twice
    /// however many there are; with <paramref name="opaque"/>, one run on the colours and every pixel comes back opaque.
    /// Returns them in order, each <paramref name="scale"/> times the size. Throws when the program fails, with what it
    /// printed.
    /// </summary>
    public virtual List<uint[]> Upscale(string program, IReadOnlyList<(uint[] Argb, int Width, int Height)> pictures, string model, int scale,
                                CancellationToken cancel = default, bool opaque = false)
    {
        if (pictures.Count == 0) return [];
        string dir = Path.Combine(Path.GetTempPath(), $"mmucs-{FolderName}-" + Guid.NewGuid().ToString("N"));
        string colourIn = Path.Combine(dir, "colour"), alphaIn = Path.Combine(dir, "alpha");
        string colourOut = Path.Combine(dir, "colour-out"), alphaOut = Path.Combine(dir, "alpha-out");
        foreach (string d in new[] { colourIn, alphaIn, colourOut, alphaOut }) Directory.CreateDirectory(d);
        try
        {
            for (int i = 0; i < pictures.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var (argb, w, h) = pictures[i];
                // Colour only: the alpha goes in as its own grey picture (and waifu2x scrambles a big picture with alpha).
                WriteRgbPng(Path.Combine(colourIn, $"{i:D5}.png"), opaque ? argb : Bleed(argb, w, h), w, h);
                if (!opaque) WriteRgbPng(Path.Combine(alphaIn, $"{i:D5}.png"), AlphaAsGrey(argb), w, h);
            }
            RunFolder(program, colourIn, colourOut, model, scale, cancel);
            if (!opaque) RunFolder(program, alphaIn, alphaOut, model, scale, cancel);
            var result = new List<uint[]>(pictures.Count);
            for (int i = 0; i < pictures.Count; i++)
            {
                var (_, w, h) = pictures[i];
                var colour = ReadPng(Path.Combine(colourOut, $"{i:D5}.png"), w * scale, h * scale);
                if (opaque)
                {
                    for (int p = 0; p < colour.Length; p++) colour[p] |= 0xFF000000u;
                    result.Add(colour);
                    continue;
                }
                var alpha = ReadPng(Path.Combine(alphaOut, $"{i:D5}.png"), w * scale, h * scale);
                result.Add(Combine(colour, alpha));
            }
            return result;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Upscales every PNG in <paramref name="input"/> into a PNG of the same name in <paramref name="output"/>: the program run on the folder.</summary>
    protected virtual void RunFolder(string program, string input, string output, string model, int scale, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = FolderOf(program),
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in new[] { "-i", input, "-o", output, "-f", "png" }) start.ArgumentList.Add(a);
        foreach (string a in ModelArguments(program, model, scale)) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new IOException($"{program} didn't start");
        var said = new System.Text.StringBuilder();
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (said) said.AppendLine(e.Data); };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (said) said.AppendLine(e.Data); };
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        using (cancel.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } }))
            process.WaitForExit();
        cancel.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            string text;
            lock (said) text = said.ToString().Trim();
            // The progress lines ("0.00%") say nothing; the last few others say what went wrong.
            var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !Regex.IsMatch(l, @"^[\d.]+%$")).TakeLast(6);
            throw new IOException($"{Title} failed (exit {process.ExitCode}): {string.Join(" / ", lines)}");
        }
    }

    /// <summary>
    /// The picture's colours, opaque, with each see-through pixel taking the colour of the nearest pixel that isn't
    /// (4-joined steps; black where there's none), so an upscaler blends the edges with the picture's own colours.
    /// </summary>
    public static uint[] Bleed(uint[] argb, int width, int height)
    {
        var colour = new uint[argb.Length];
        var done = new bool[argb.Length];
        var ring = new List<int>();
        for (int i = 0; i < argb.Length; i++)
            if (argb[i] >> 24 != 0) { colour[i] = argb[i] & 0xFFFFFF; done[i] = true; ring.Add(i); }
        while (ring.Count > 0)
        {
            var next = new List<int>();
            foreach (int i in ring)
            {
                int x = i % width, y = i / width;
                void Spread(int j)
                {
                    if (done[j]) return;
                    done[j] = true;
                    colour[j] = colour[i];
                    next.Add(j);
                }
                if (x > 0) Spread(i - 1);
                if (y > 0) Spread(i - width);
                if (x + 1 < width) Spread(i + 1);
                if (y + 1 < height) Spread(i + width);
            }
            ring = next;
        }
        for (int i = 0; i < colour.Length; i++) colour[i] |= 0xFF000000u;
        return colour;
    }

    /// <summary>The picture's alpha as an opaque grey picture (see-through black, opaque white).</summary>
    public static uint[] AlphaAsGrey(uint[] argb)
    {
        var grey = new uint[argb.Length];
        for (int i = 0; i < argb.Length; i++)
        {
            uint a = argb[i] >> 24;
            grey[i] = 0xFF000000u | a << 16 | a << 8 | a;
        }
        return grey;
    }

    /// <summary>The upscaled colours with the upscaled grey's brightness (its average channel) as their alpha.</summary>
    public static uint[] Combine(uint[] colour, uint[] grey)
    {
        var argb = new uint[colour.Length];
        for (int i = 0; i < argb.Length; i++)
        {
            uint g = grey[i];
            uint a = (((g >> 16) & 0xFF) + ((g >> 8) & 0xFF) + (g & 0xFF) + 1) / 3;
            argb[i] = a << 24 | colour[i] & 0xFFFFFF;
        }
        return argb;
    }

    /// <summary>RGBA bytes as ARGB pixels.</summary>
    public static uint[] ToArgb(byte[] rgba, int count)
    {
        var argb = new uint[count];
        for (int i = 0; i < count; i++)
            argb[i] = (uint)rgba[i * 4 + 3] << 24 | (uint)rgba[i * 4] << 16 | (uint)rgba[i * 4 + 1] << 8 | rgba[i * 4 + 2];
        return argb;
    }

    /// <summary>ARGB pixels as RGBA bytes.</summary>
    public static byte[] ToRgba(uint[] argb)
    {
        var rgba = new byte[argb.Length * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
        }
        return rgba;
    }

    private static void WriteRgbPng(string file, uint[] argb, int w, int h)
    {
        using var stream = File.Create(file);
        PngWriter.WriteRgb(stream, w, h, ToRgba(argb));
    }

    private uint[] ReadPng(string file, int w, int h)
    {
        if (!File.Exists(file)) throw new IOException($"{Title} wrote no {Path.GetFileName(file)}");
        var png = PngReader.Load(file);
        if (png.Width != w || png.Height != h)
            throw new InvalidDataException($"{Title} gave a {png.Width}×{png.Height} picture, not {w}×{h}: does the model run at that scale?");
        return png.ToArgb();
    }
}

/// <summary>A model <see cref="NeuralUpscaler.InstallModelAsync"/> fetches: its name (its files' names), what it's for, and where its files are (without .param or .bin).</summary>
public sealed record ExtraModel(string Name, string About, string Size, string Url)
{
    public override string ToString() => $"{Name}: {About} ({Size})";
}

/// <summary>A model an upscaler can run, and the scales it runs at.</summary>
public sealed record UpscaleModel(string Name, IReadOnlyList<int> Scales)
{
    public override string ToString() => $"{Name} (×{string.Join(", ×", Scales)})";

    /// <summary>The scale it's run at by default: 4 where it has that, else its biggest.</summary>
    public int PreferredScale => Scales.Count == 0 ? 4 : Scales.Contains(4) ? 4 : Scales.Max();
}

/// <summary>Real-ESRGAN: its models in one folder, a scale in a name (realesr-animevideov3-x2) or ×4.</summary>
internal sealed class RealEsrganUpscaler : NeuralUpscaler
{
    private const string Build = "realesrgan-ncnn-vulkan-20220424";

    public override string Title => "Real-ESRGAN";
    public override string About => "general and anime models, more to fetch";
    public override string Release => "v0.2.5.0";
    public override string DownloadSize => "about 45 MB";
    public override string DefaultModel => "realesrgan-x4plus-anime";
    protected override string Program => "realesrgan-ncnn-vulkan";
    protected override string FolderName => "realesrgan";

    protected override Uri Download(string platform) =>
        new($"https://github.com/xinntao/Real-ESRGAN/releases/download/{Release}/{Build}-{platform}.zip");

    /// <summary>
    /// The models beside <paramref name="program"/> (its models folder's .param files): one with a scale in its name
    /// (realesr-animevideov3-x2, -x3, -x4) is one model at those scales; the others (realesrgan-x4plus, -anime) run at 4.
    /// </summary>
    public override List<UpscaleModel> Models(string program)
    {
        string dir = ModelsFolder(program);
        if (dir == null) return [];
        var scales = new SortedDictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(dir, "*.param"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            var m = Regex.Match(name, @"^(.*)-x(\d)$");
            (string baseName, int scale) = m.Success ? (m.Groups[1].Value, int.Parse(m.Groups[2].Value)) : (name, 4);
            if (!scales.TryGetValue(baseName, out var set)) scales[baseName] = set = [];
            set.Add(scale);
        }
        return [.. scales.Select(kv => new UpscaleModel(kv.Key, [.. kv.Value]))];
    }

    private const string CustomModels = "https://raw.githubusercontent.com/upscayl/custom-models/main/models/";

    /// <summary>
    /// Upscayl's custom models (github.com/upscayl/custom-models), already ncnn files Real-ESRGAN's program runs as they
    /// are: the ones for drawings and clean-up. Each is its author's, under their own licence.
    /// </summary>
    public override IReadOnlyList<ExtraModel> ExtraModels { get; } =
    [
        new("4xHFA2k", "anime and hand-drawn art", "33 MB", CustomModels + "4xHFA2k"),
        new("RealESRGAN_General_WDN_x4_v3", "general, with denoise", "2.4 MB", CustomModels + "RealESRGAN_General_WDN_x4_v3"),
        new("RealESRGAN_General_x4_v3", "general, small", "2.4 MB", CustomModels + "RealESRGAN_General_x4_v3"),
        new("uniscale_restore", "restores damaged pictures", "33 MB", CustomModels + "uniscale_restore"),
        new("4xNomos8kSC", "sharp, keeps fine detail", "33 MB", CustomModels + "4xNomos8kSC"),
        new("4xLSDIRCompactC3", "compact, light clean-up", "1.2 MB", CustomModels + "4xLSDIRCompactC3"),
        new("4x_NMKD-Siax_200k", "sharp, strong clean-up", "67 MB", CustomModels + "4x_NMKD-Siax_200k"),
    ];

    protected override string ExtraModelsFolder(string program) => program == null ? null : Path.Combine(FolderOf(program), "models");

    private static string ModelsFolder(string program)
    {
        if (program == null) return null;
        string dir = Path.Combine(FolderOf(program), "models");
        return Directory.Exists(dir) ? dir : null;
    }

    protected override IEnumerable<string> ModelArguments(string program, string model, int scale)
    {
        // realesr-animevideov3 is a file per scale (-x2, -x3, -x4): the program adds the scale to its name itself.
        yield return "-n";
        yield return model;
        yield return "-s";
        yield return scale.ToString();
        if (ModelsFolder(program) is { } models)
        {
            yield return "-m";
            yield return models;
        }
    }
}

/// <summary>
/// Real-CUGAN: its models in sets beside the program (models-se, models-pro, models-nose), each file one scale and denoise
/// level (up2x-conservative, up4x-denoise3x, up2x-no-denoise). A model here is a set and a level ("se conservative"),
/// at the scales the set has it.
/// </summary>
internal sealed class RealCuganUpscaler : NeuralUpscaler
{
    private const string Build = "realcugan-ncnn-vulkan-20220728";

    public override string Title => "Real-CUGAN";
    public override string About => "trained on anime: clean lines, flat fills";
    public override string Release => "20220728";
    public override string DownloadSize => "about 46 MB";
    public override string DefaultModel => "se conservative";
    protected override string Program => "realcugan-ncnn-vulkan";
    protected override string FolderName => "realcugan";

    protected override Uri Download(string platform) =>
        new($"https://github.com/nihui/realcugan-ncnn-vulkan/releases/download/{Release}/{Build}-{platform}.zip");

    public override List<UpscaleModel> Models(string program)
    {
        if (program == null) return [];
        string dir = FolderOf(program);
        if (!Directory.Exists(dir)) return [];
        var scales = new SortedDictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        foreach (string set in Directory.EnumerateDirectories(dir, "models-*"))
            foreach (string file in Directory.EnumerateFiles(set, "up*x-*.param"))
            {
                var m = Regex.Match(Path.GetFileNameWithoutExtension(file), @"^up(\d)x-(.+)$");
                if (!m.Success || Level(m.Groups[2].Value) == null) continue;
                string name = $"{Path.GetFileName(set)["models-".Length..]} {m.Groups[2].Value}";
                if (!scales.TryGetValue(name, out var s)) scales[name] = s = [];
                s.Add(int.Parse(m.Groups[1].Value));
            }
        return [.. scales.Select(kv => new UpscaleModel(kv.Key, [.. kv.Value]))];
    }

    /// <summary>The program's -n for a model's level: no-denoise -1, conservative 0, denoiseNx N; null for another.</summary>
    private static int? Level(string level) => level switch
    {
        "no-denoise" => -1,
        "conservative" => 0,
        _ when Regex.Match(level, @"^denoise(\d)x$") is { Success: true } m => int.Parse(m.Groups[1].Value),
        _ => null,
    };

    protected override IEnumerable<string> ModelArguments(string program, string model, int scale)
    {
        string[] parts = (model ?? "").Split(' ', 2);
        if (parts.Length != 2 || Level(parts[1]) is not int level) throw new ArgumentException($"\"{model}\" isn't one of Real-CUGAN's models");
        yield return "-m";
        yield return Path.Combine(FolderOf(program), "models-" + parts[0]);
        yield return "-n";
        yield return level.ToString();
        yield return "-s";
        yield return scale.ToString();
    }
}

/// <summary>
/// waifu2x: its models in folders beside the program (models-cunet, models-upconv_7_anime_style_art_rgb,
/// models-upconv_7_photo), each at a denoise level (-1 none to 3 strong). A model here is a folder and a level
/// ("cunet denoise1x", "cunet no-denoise"), at ×2 or ×4 (two passes).
/// </summary>
internal sealed class Waifu2xUpscaler : NeuralUpscaler
{
    public override string Title => "waifu2x";
    public override string About => "cleans up drawings: flat colours, clean edges";
    public override string Release => "20250915";
    public override string DownloadSize => "about 35 MB";
    public override string DefaultModel => "cunet denoise1x";
    protected override string Program => "waifu2x-ncnn-vulkan";
    protected override string FolderName => "waifu2x";

    protected override Uri Download(string platform) =>
        new($"https://github.com/nihui/waifu2x-ncnn-vulkan/releases/download/{Release}/waifu2x-ncnn-vulkan-{Release}-{(platform == "ubuntu" ? "linux" : platform)}.zip");

    public override List<UpscaleModel> Models(string program)
    {
        if (program == null) return [];
        string dir = FolderOf(program);
        if (!Directory.Exists(dir)) return [];
        var models = new List<UpscaleModel>();
        foreach (string set in Directory.EnumerateDirectories(dir, "models-*").Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(set)["models-".Length..];
            if (File.Exists(Path.Combine(set, "scale2.0x_model.param"))) models.Add(new UpscaleModel($"{name} no-denoise", [2, 4]));
            for (int level = 0; level <= 3; level++)
                if (File.Exists(Path.Combine(set, $"noise{level}_scale2.0x_model.param"))) models.Add(new UpscaleModel($"{name} denoise{level}x", [2, 4]));
        }
        return models;
    }

    protected override IEnumerable<string> ModelArguments(string program, string model, int scale)
    {
        int split = (model ?? "").LastIndexOf(' ');
        string level = split > 0 ? model[(split + 1)..] : "";
        int? noise = level == "no-denoise" ? -1 : Regex.Match(level, @"^denoise(\d)x$") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
        if (noise is not int n) throw new ArgumentException($"\"{model}\" isn't one of waifu2x's models");
        yield return "-m";
        yield return Path.Combine(FolderOf(program), "models-" + model[..split]);
        yield return "-n";
        yield return n.ToString();
        yield return "-s";
        yield return scale.ToString();
    }
}

/// <summary>
/// MMUCS's own scalers as an upscaler: xBRZ (pixel art with its edges rounded, ×2–6) and Trace (each colour traced to
/// smooth shapes, like a vector drawing), run here on the CPU, a picture per core. They keep see-through pixels as they
/// are, so a picture goes in once, alpha and all.
/// </summary>
internal sealed class BuiltInUpscaler : NeuralUpscaler
{
    /// <summary>What <see cref="NeuralUpscaler.Find"/> gives for it: there's no program, but it's always there.</summary>
    public const string ProgramMarker = "(built in)";

    public const string Xbrz = "xBRZ";
    public const string Trace = "Trace";

    public override bool IsBuiltIn => true;
    public override string Title => "Built-in";
    public override string About => "MMUCS's own pixel-art scalers (xBRZ, Trace): nothing to install";
    public override string Release => "";
    public override string DownloadSize => "";
    public override string DefaultModel => Xbrz;
    protected override string Program => "builtin";
    protected override string FolderName => "builtin";
    protected override Uri Download(string platform) => null;

    public override List<UpscaleModel> Models(string program) =>
    [
        new(Xbrz, [.. Enumerable.Range(XbrzScaler.MinScale, XbrzScaler.MaxScale - XbrzScaler.MinScale + 1)]),
        new(Trace, [2, 3, 4, 5, 6, 8]),
    ];

    protected override IEnumerable<string> ModelArguments(string program, string model, int scale) => [];

    public override List<uint[]> Upscale(string program, IReadOnlyList<(uint[] Argb, int Width, int Height)> pictures, string model, int scale,
                                         CancellationToken cancel = default, bool opaque = false)
    {
        var method = model switch
        {
            Xbrz => UpscaleMethod.Xbrz,
            Trace => UpscaleMethod.Trace,
            _ => throw new ArgumentException($"\"{model}\" isn't one of the built-in scalers"),
        };
        if (method == UpscaleMethod.Xbrz && (scale < XbrzScaler.MinScale || scale > XbrzScaler.MaxScale))
            throw new ArgumentException($"xBRZ scales by {XbrzScaler.MinScale} to {XbrzScaler.MaxScale}, not {scale}");
        var result = new uint[pictures.Count][];
        Parallel.For(0, pictures.Count, new ParallelOptions { CancellationToken = cancel }, i =>
        {
            var (argb, w, h) = pictures[i];
            var scaled = Upscaler.Scale(argb, w, h, method, scale);
            if (opaque) for (int p = 0; p < scaled.Length; p++) scaled[p] |= 0xFF000000u;
            result[i] = scaled;
        });
        return [.. result];
    }
}
