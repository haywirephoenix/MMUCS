using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// Real-ESRGAN's portable build (realesrgan-ncnn-vulkan: one program and its models, run on the GPU through Vulkan),
/// fetched from its GitHub release into MMUCS's own folder (<see cref="InstallFolder"/>) or found on the PATH, and run on
/// a batch of pictures. It isn't part of MMUCS: a separate program the user installs from the Modding Tools, used to
/// make upscaled pictures for tracing (<see cref="Vector.CelTracer.TraceUpscaled"/>).
/// </summary>
/// <remarks>
/// The program's own handling of see-through pixels isn't relied on: each picture goes in twice, once with its colours
/// spread out over the see-through pixels (so edges don't blend with a background colour) and once as its alpha in grey,
/// and the two results are put back together (<see cref="Bleed"/>, <see cref="AlphaAsGrey"/>, <see cref="Combine"/>).
/// </remarks>
public static class RealEsrgan
{
    /// <summary>The release fetched: the last portable build.</summary>
    public const string Release = "v0.2.5.0";

    private const string Build = "realesrgan-ncnn-vulkan-20220424";

    /// <summary>The program's file name on this system.</summary>
    public static string ProgramName => OperatingSystem.IsWindows() ? "realesrgan-ncnn-vulkan.exe" : "realesrgan-ncnn-vulkan";

    /// <summary>Where <see cref="InstallAsync"/> puts it: MMUCS's folder/tools/realesrgan.</summary>
    public static string InstallFolder => Path.Combine(CorePaths.Root, "tools", "realesrgan");

    /// <summary>The release's zip for this system (Windows, Linux or macOS), or null for another.</summary>
    public static Uri DownloadUrl() => Platform() is { } p
        ? new Uri($"https://github.com/xinntao/Real-ESRGAN/releases/download/{Release}/{Build}-{p}.zip")
        : null;

    private static string Platform() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "ubuntu" : OperatingSystem.IsMacOS() ? "macos" : null;

    /// <summary>
    /// The program: <paramref name="chosen"/> when it's a file, else the installed copy (anywhere under
    /// <see cref="InstallFolder"/>), else one on the PATH; null when there's none.
    /// </summary>
    public static string Find(string chosen = null)
    {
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

    /// <summary>A model the program can run, and the scales it runs at.</summary>
    public sealed record Model(string Name, IReadOnlyList<int> Scales)
    {
        public override string ToString() => $"{Name} (×{string.Join(", ×", Scales)})";
    }

    /// <summary>
    /// The models beside <paramref name="program"/> (its models folder's .param files): one with a scale in its name
    /// (realesr-animevideov3-x2, -x3, -x4) is one model at those scales; the others (realesrgan-x4plus, -anime) run at 4.
    /// </summary>
    public static List<Model> Models(string program)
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
        return [.. scales.Select(kv => new Model(kv.Key, [.. kv.Value]))];
    }

    private static string ModelsFolder(string program)
    {
        if (program == null) return null;
        string dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(program)), "models");
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>
    /// Fetches the release's zip for this system and unpacks it into <see cref="InstallFolder"/> (replacing what's
    /// there), the program made runnable; returns the program. <paramref name="progress"/> gets the bytes fetched and the
    /// total when the server gives it.
    /// </summary>
    public static async Task<string> InstallAsync(HttpClient http, IProgress<(long Done, long? Total)> progress = null, CancellationToken cancel = default)
    {
        var url = DownloadUrl() ?? throw new PlatformNotSupportedException("Real-ESRGAN's release has builds for Windows, Linux and macOS only");
        string zip = Path.Combine(Path.GetTempPath(), $"mmucs-{Build}-{Guid.NewGuid():N}.zip");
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
    /// however many there are. Returns them in order, each <paramref name="scale"/> times the size. Throws when the
    /// program fails, with what it printed.
    /// </summary>
    public static List<uint[]> Upscale(string program, IReadOnlyList<(uint[] Argb, int Width, int Height)> pictures, string model, int scale,
                                       CancellationToken cancel = default)
    {
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-esrgan-" + Guid.NewGuid().ToString("N"));
        string colourIn = Path.Combine(dir, "colour"), alphaIn = Path.Combine(dir, "alpha");
        string colourOut = Path.Combine(dir, "colour-out"), alphaOut = Path.Combine(dir, "alpha-out");
        foreach (string d in new[] { colourIn, alphaIn, colourOut, alphaOut }) Directory.CreateDirectory(d);
        try
        {
            for (int i = 0; i < pictures.Count; i++)
            {
                var (argb, w, h) = pictures[i];
                WritePng(Path.Combine(colourIn, $"{i:D5}.png"), Bleed(argb, w, h), w, h);
                WritePng(Path.Combine(alphaIn, $"{i:D5}.png"), AlphaAsGrey(argb), w, h);
            }
            Run(program, colourIn, colourOut, model, scale, cancel);
            Run(program, alphaIn, alphaOut, model, scale, cancel);
            var result = new List<uint[]>(pictures.Count);
            for (int i = 0; i < pictures.Count; i++)
            {
                var (_, w, h) = pictures[i];
                var colour = ReadPng(Path.Combine(colourOut, $"{i:D5}.png"), w * scale, h * scale);
                var alpha = ReadPng(Path.Combine(alphaOut, $"{i:D5}.png"), w * scale, h * scale);
                result.Add(Combine(colour, alpha));
            }
            return result;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static void Run(string program, string input, string output, string model, int scale, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(program)),
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in new[] { "-i", input, "-o", output, "-n", model, "-s", scale.ToString(), "-f", "png" }) start.ArgumentList.Add(a);
        if (ModelsFolder(program) is { } models) { start.ArgumentList.Add("-m"); start.ArgumentList.Add(models); }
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
            throw new IOException($"Real-ESRGAN failed (exit {process.ExitCode}): {string.Join(" / ", lines)}");
        }
    }

    /// <summary>
    /// The picture's colours, opaque, with each see-through pixel taking the colour of the nearest pixel that isn't
    /// (4-joined steps; black where there's none), so an upscaler blends the edges with the cel's own colours.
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

    private static void WritePng(string file, uint[] argb, int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
        }
        using var stream = File.Create(file);
        PngWriter.Write(stream, w, h, rgba);
    }

    private static uint[] ReadPng(string file, int w, int h)
    {
        if (!File.Exists(file)) throw new IOException($"Real-ESRGAN wrote no {Path.GetFileName(file)}");
        var png = PngReader.Load(file);
        if (png.Width != w || png.Height != h)
            throw new InvalidDataException($"Real-ESRGAN gave a {png.Width}×{png.Height} picture, not {w}×{h}: does the model run at that scale?");
        return png.ToArgb();
    }
}
