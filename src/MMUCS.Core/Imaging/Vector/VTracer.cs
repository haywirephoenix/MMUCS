using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>Which tracer turns a cel's picture into shapes (<see cref="CelTracer.Options.Tracer"/>).</summary>
public enum TracerEngine
{
    /// <summary>MMUCS's own (<see cref="CelTracer"/>): shared boundaries, potrace-style fitting, and its options.</summary>
    Mmucs,
    /// <summary>VTracer (visioncortex's vectorizer, a separate program): stacked shapes, its own curve fitting.</summary>
    VTracer,
}

/// <summary>
/// VTracer (github.com/visioncortex/vtracer), the vectorizer the COMI 60 FPS test traced its redrawn cels with: a separate
/// program fetched from its GitHub release into MMUCS's tools folder (or found on the PATH), run on a cel's reading.
/// </summary>
/// <remarks>
/// It traces the picture as MMUCS reads it (<see cref="CelTracer.Read"/>: every pixel already one of the cel's own colours,
/// specks gone), each colour given to it in an RGB of its own and as its fixed palette, so the shapes it makes come back as
/// the costume's colours exactly; the game's colours are the colours, not its own clustering's. Shapes are stacked (each
/// drawn under the ones inside it, so neighbours leave no gap). Shadow is traced alone afterwards, as shapes of its own drawn
/// last, so a stacked shape never puts shadow under the colours.
/// </remarks>
public static class VTracer
{
    /// <summary>The release fetched.</summary>
    public const string Release = "1.0.0";

    /// <summary>About how big its download is.</summary>
    public const string DownloadSize = "about 1 MB";

    /// <summary>Its curve-fitting modes, as its -m takes them.</summary>
    public static readonly IReadOnlyList<string> Modes = ["spline", "polygon", "pixel"];

    /// <summary>The program's file name on this system.</summary>
    public static string ProgramName => OperatingSystem.IsWindows() ? "vtracer.exe" : "vtracer";

    /// <summary>Where <see cref="InstallAsync"/> puts it: MMUCS's folder/tools/vtracer.</summary>
    public static string InstallFolder => Path.Combine(CorePaths.Root, "tools", "vtracer");

    /// <summary>The release's archive for this system, or null for one it has no build for.</summary>
    public static Uri DownloadUrl()
    {
        var arm = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        string asset = OperatingSystem.IsWindows() ? "vtracer-x86_64-pc-windows-msvc.zip"
            : OperatingSystem.IsLinux() ? (arm ? "vtracer-aarch64-unknown-linux-musl.tar.gz" : "vtracer-x86_64-unknown-linux-musl.tar.gz")
            : OperatingSystem.IsMacOS() ? (arm ? "vtracer-aarch64-apple-darwin.tar.gz" : "vtracer-x86_64-apple-darwin.tar.gz")
            : null;
        return asset == null ? null : new Uri($"https://github.com/visioncortex/vtracer/releases/download/{Release}/{asset}");
    }

    /// <summary>The program: <paramref name="chosen"/> when it's a file, else the installed copy, else one on the PATH; null when there's none.</summary>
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

    /// <summary>Fetches the release's archive for this system and unpacks it into <see cref="InstallFolder"/> (replacing what's there); returns the program.</summary>
    public static async Task<string> InstallAsync(HttpClient http, IProgress<(long Done, long? Total)> progress = null, CancellationToken cancel = default)
    {
        var url = DownloadUrl() ?? throw new PlatformNotSupportedException("VTracer's release has builds for Windows, Linux and macOS only");
        string archive = Path.Combine(Path.GetTempPath(), $"mmucs-vtracer-{Guid.NewGuid():N}");
        try
        {
            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel))
            {
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;
                await using var from = await response.Content.ReadAsStreamAsync(cancel);
                await using var to = File.Create(archive);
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
            if (url.AbsolutePath.EndsWith(".zip", StringComparison.Ordinal)) ZipFile.ExtractToDirectory(archive, InstallFolder);
            else
            {
                await using var file = File.OpenRead(archive);
                await using var gz = new GZipStream(file, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(gz, InstallFolder, overwriteFiles: true, cancel);
            }
        }
        finally
        {
            try { File.Delete(archive); } catch (IOException) { }
        }
        string program = Find() is { } found && found.StartsWith(InstallFolder, StringComparison.Ordinal) ? found
            : throw new InvalidDataException($"the release's archive has no {ProgramName}");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(program, File.GetUnixFileMode(program) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        return program;
    }

    /// <summary>
    /// A reading (<see cref="CelTracer.Read"/>) of <paramref name="game"/>'s picture traced by VTracer (<paramref name="program"/>),
    /// as <paramref name="options"/> say (<see cref="CelTracer.Options.VtMode"/>, <see cref="CelTracer.Options.VtSpeckle"/>,
    /// <see cref="CelTracer.Options.VtSimplify"/>): its shapes in the cel's colours, in game pixels.
    /// </summary>
    public static SvgCel Trace(string program, CelTracer.Reading reading, IndexedSurface game, byte transparent, Func<byte, bool> isShadow,
                               Func<byte, uint> rgb, CelTracer.Options options = null)
    {
        options ??= reading.Options ?? new CelTracer.Options();
        if (program == null || !File.Exists(program))
            throw new InvalidOperationException("VTracer isn't installed: Install it, or choose its program.");
        var pixels = reading.Surface.Pixels;
        int w = reading.Width, h = reading.Height;
        var used = new SortedSet<byte>();
        bool shadow = false;
        foreach (byte v in pixels)
            if (v != transparent)
            {
                if (isShadow(v)) shadow = true;
                else used.Add(v);
            }
        var key = KeyColours(used, rgb);
        var fills = new List<SvgCel.Fill>();
        if (key.Count > 0)
        {
            var argb = new uint[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
                if (key.TryGetValue(pixels[i], out uint c)) argb[i] = 0xFF000000u | c;
            var index = key.ToDictionary(kv => kv.Value, kv => kv.Key);
            fills.AddRange(FromSvg(Run(program, argb, w, h, [.. key.Values], options), reading.Scale, index, rgb));
        }
        if (shadow)
        {
            byte s = pixels.First(v => v != transparent && isShadow(v));
            var argb = new uint[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
                if (pixels[i] != transparent && isShadow(pixels[i])) argb[i] = 0xFF000000u;
            fills.AddRange(FromSvg(Run(program, argb, w, h, [0u], options), reading.Scale, new Dictionary<uint, byte> { [0] = s }, rgb));
        }
        return new SvgCel(0, 0, game.Width, game.Height, fills);
    }

    /// <summary>Each colour an RGB of its own: its room colour, or the nearest one free when another colour has that already.</summary>
    public static Dictionary<byte, uint> KeyColours(IEnumerable<byte> colours, Func<byte, uint> rgb)
    {
        var key = new Dictionary<byte, uint>();
        var taken = new HashSet<uint>();
        foreach (byte v in colours)
        {
            uint c = rgb(v) & 0xFFFFFF;
            for (int step = 1; taken.Contains(c); step++)
            {
                // Nudged a level or two in blue then green, the way the eye minds least.
                int b = (int)(c & 0xFF), g = (int)(c >> 8 & 0xFF);
                b = b + step <= 255 ? b + step : b - step;
                if (b is < 0 or > 255) { b = (int)(c & 0xFF); g = g < 255 ? g + 1 : g - 1; }
                c = (c & 0xFF0000) | (uint)g << 8 | (uint)b;
            }
            taken.Add(c);
            key[v] = c;
        }
        return key;
    }

    /// <summary>
    /// VTracer's SVG (in the reading's pixels) as fills in game pixels: each path divided by <paramref name="scale"/>, its fill
    /// the colour <paramref name="index"/> gives its RGB (or the nearest of them). In VTracer's order: it stacks the shapes.
    /// </summary>
    public static List<SvgCel.Fill> FromSvg(string svg, int scale, IReadOnlyDictionary<uint, byte> index, Func<byte, uint> rgb)
    {
        SvgCel parsed;
        try { parsed = SvgCel.Parse(svg); }
        catch (InvalidDataException ex)
        {
            // VTracer before 1.0 moves each path with a transform, which SvgCel doesn't read.
            throw new InvalidDataException($"VTracer's SVG couldn't be read ({ex.Message}): VTracer {Release} or later is needed.", ex);
        }
        double k = 1.0 / Math.Max(1, scale);
        var fills = new List<SvgCel.Fill>();
        foreach (var f in parsed.Fills)
        {
            uint c = f.Rgb & 0xFFFFFF;
            if (!index.TryGetValue(c, out byte v)) v = index.MinBy(kv => Distance(kv.Key, c)).Value;
            var path = f.Path.Select(s => s with
            {
                X1 = (s.X1 - parsed.X) * k, Y1 = (s.Y1 - parsed.Y) * k, X2 = (s.X2 - parsed.X) * k,
                Y2 = (s.Y2 - parsed.Y) * k, X3 = (s.X3 - parsed.X) * k, Y3 = (s.Y3 - parsed.Y) * k,
            }).ToList();
            fills.Add(new SvgCel.Fill(path, v, false, rgb(v) & 0xFFFFFF, f.EvenOdd));
        }
        return fills;
    }

    private static long Distance(uint a, uint b)
    {
        int dr = (int)(a >> 16 & 0xFF) - (int)(b >> 16 & 0xFF), dg = (int)(a >> 8 & 0xFF) - (int)(b >> 8 & 0xFF), db = (int)(a & 0xFF) - (int)(b & 0xFF);
        return 3L * dr * dr + 4L * dg * dg + 2L * db * db;
    }

    /// <summary>The arguments VTracer is run with for <paramref name="options"/> and a fixed <paramref name="palette"/> (0xRRGGBB).</summary>
    public static List<string> Arguments(CelTracer.Options options, IReadOnlyList<uint> palette)
    {
        var args = new List<string>
        {
            "--mode", Modes.Contains(options.VtMode) ? options.VtMode : "spline",
            "--filter-speckle", Math.Clamp(options.VtSpeckle, 0, 128).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--hierarchical", "stacked",
            "--path-precision", "3",
            "--palette", string.Join(",", palette.Select(c => $"#{c & 0xFFFFFF:X6}")),
        };
        if (options.VtSimplify > 0)
        {
            args.Add("--simplify");
            args.Add(options.VtSimplify.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        }
        return args;
    }

    private static string Run(string program, uint[] argb, int w, int h, IReadOnlyList<uint> palette, CelTracer.Options options)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"mmucs-vtracer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string input = Path.Combine(dir, "in.png"), output = Path.Combine(dir, "out.svg");
            var rgba = new byte[argb.Length * 4];
            for (int i = 0; i < argb.Length; i++)
            {
                uint c = argb[i];
                (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
            }
            using (var stream = File.Create(input)) PngWriter.Write(stream, w, h, rgba);
            var start = new ProcessStartInfo(program)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string a in new[] { "-i", input, "-o", output }.Concat(Arguments(options, palette))) start.ArgumentList.Add(a);
            using var process = Process.Start(start) ?? throw new IOException($"{program} didn't start");
            var said = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (said) said.AppendLine(e.Data); };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (said) said.AppendLine(e.Data); };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            if (!process.WaitForExit(60_000))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                throw new IOException("VTracer took over a minute on one cel");
            }
            process.WaitForExit();
            if (process.ExitCode != 0 || !File.Exists(output))
            {
                string text;
                lock (said) text = said.ToString().Trim();
                throw new IOException($"VTracer failed (exit {process.ExitCode}): {text}");
            }
            return File.ReadAllText(output);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
