using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>The ways <see cref="Upscaler"/> can enlarge a picture.</summary>
public enum UpscaleMethod
{
    /// <summary><see cref="XbrzScaler"/>: pixel art with its edges rounded, scales 2–6.</summary>
    Xbrz,
    /// <summary><see cref="PixelTracer"/>: each colour traced to smooth shapes and drawn at the scale, like a vector drawing.</summary>
    Trace,
}

/// <summary>
/// Upscales the game-size PNGs of a hi-res mod folder (an export's layout, such as the UpscaledIcons template) to the
/// mod's scale, in place. The first time a picture is upscaled its game-size original is moved to
/// <c>_source/&lt;same path&gt;</c>, and every later run reads it from there, so a run can be repeated (another method,
/// a fix) or done in chunks (<see cref="Options.Start"/>, <see cref="Options.Limit"/>) without enlarging a picture twice.
/// The mods leave <c>_source</c> alone, as they leave <c>_unplaced</c>. Pictures with the same game-size pixels (a
/// room's copy on each disc) are upscaled once and the result written to each (<see cref="Distinct"/>), and the
/// chunks count those once.
/// </summary>
public static class Upscaler
{
    public const string SourceFolder = "_source";

    public sealed record Options(UpscaleMethod Method, int Scale, int Start = 0, int? Limit = null);

    /// <summary>One picture done: its place in the list of distinct pictures, that list's length, its path under the
    /// folder, the other paths with the same game-size picture that got the same result, its size before and after,
    /// and how long it took (or why it failed).</summary>
    public sealed record Progress(int Index, int Count, string Name, IReadOnlyList<string> Copies, int Width, int Height, int OutWidth, int OutHeight, TimeSpan Time, string Error);

    /// <summary>Pictures whose game-size pixels are the same (such as a room's copy on each disc, 003_icons and
    /// 003_icons_comi.la2): <see cref="Name"/>, the first by path, is upscaled and the result written to the
    /// <see cref="Copies"/> too.</summary>
    public sealed record Picture(string Name, IReadOnlyList<string> Copies);

    /// <summary>The scale <paramref name="modFolder"/>'s mod.json gives, or null.</summary>
    public static int? ModScale(string modFolder)
    {
        string file = Path.Combine(modFolder, "mod.json");
        if (!File.Exists(file)) return null;
        try { return JsonNode.Parse(File.ReadAllText(file))?["scale"]?.GetValue<int>(); }
        catch (Exception) { return null; }
    }

    /// <summary>The pictures to upscale, by their path under <paramref name="modFolder"/> ('/'-separated), sorted: the
    /// PNGs under rooms/ and those already moved to _source.</summary>
    public static List<string> Pictures(string modFolder)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        string rooms = Path.Combine(modFolder, "rooms");
        if (Directory.Exists(rooms))
            foreach (var f in Directory.EnumerateFiles(rooms, "*.png", SearchOption.AllDirectories))
                names.Add(Path.GetRelativePath(modFolder, f).Replace('\\', '/'));
        string source = Path.Combine(modFolder, SourceFolder);
        if (Directory.Exists(source))
            foreach (var f in Directory.EnumerateFiles(source, "*.png", SearchOption.AllDirectories))
                names.Add(Path.GetRelativePath(source, f).Replace('\\', '/'));
        return names.ToList();
    }

    /// <summary>The pictures under <paramref name="modFolder"/> (<see cref="Pictures"/>), those with the same game-size
    /// pixels made one, in order of their first path. One that won't read stands alone (and fails when upscaled).</summary>
    public static List<Picture> Distinct(string modFolder)
    {
        var groups = new List<(string Name, List<string> Copies)>();
        var byPixels = new Dictionary<string, int>();
        foreach (string name in Pictures(modFolder))
        {
            string key;
            try
            {
                var png = PngReader.Load(Original(modFolder, name));
                var argb = png.ToArgb();
                var bytes = new byte[8 + argb.Length * 4];
                BitConverter.TryWriteBytes(bytes.AsSpan(0), png.Width);
                BitConverter.TryWriteBytes(bytes.AsSpan(4), png.Height);
                Buffer.BlockCopy(argb, 0, bytes, 8, argb.Length * 4);
                key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                key = "unreadable:" + name;
            }
            if (byPixels.TryGetValue(key, out int g)) groups[g].Copies.Add(name);
            else
            {
                byPixels[key] = groups.Count;
                groups.Add((name, []));
            }
        }
        return groups.Select(g => new Picture(g.Name, g.Copies)).ToList();
    }

    /// <summary>How many of the pictures have been upscaled already (their originals are in _source).</summary>
    public static int Upscaled(string modFolder)
    {
        string source = Path.Combine(modFolder, SourceFolder);
        return Directory.Exists(source) ? Directory.EnumerateFiles(source, "*.png", SearchOption.AllDirectories).Count() : 0;
    }

    /// <summary>Where <paramref name="name"/>'s game-size original is: in _source once it has been upscaled.</summary>
    private static string Original(string modFolder, string name)
    {
        string source = Path.Combine(modFolder, SourceFolder, name);
        return File.Exists(source) ? source : Path.Combine(modFolder, name);
    }

    /// <summary>Upscales the distinct pictures (<see cref="Distinct"/>) from <see cref="Options.Start"/> (0-based), at
    /// most <see cref="Options.Limit"/> of them, each written to its copies too, reporting each as it's done. Returns
    /// how many failed. <paramref name="cancel"/> stops it between pictures.</summary>
    public static int Run(string modFolder, Options options, Action<Progress> report, System.Threading.CancellationToken cancel = default)
    {
        if (options.Method == UpscaleMethod.Xbrz && (options.Scale < XbrzScaler.MinScale || options.Scale > XbrzScaler.MaxScale))
            throw new ArgumentException($"xbrz scales by {XbrzScaler.MinScale} to {XbrzScaler.MaxScale}, not {options.Scale}");
        if (options.Scale < 2) throw new ArgumentException($"scale {options.Scale}: 2 or more");
        var all = Distinct(modFolder);
        int end = options.Limit is int limit ? Math.Min(all.Count, options.Start + limit) : all.Count;
        int failed = 0;
        for (int index = options.Start; index < end; index++)
        {
            cancel.ThrowIfCancellationRequested();
            var picture = all[index];
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var (w, h, ow, oh) = UpscaleOne(modFolder, picture, options);
                report(new Progress(index, all.Count, picture.Name, picture.Copies, w, h, ow, oh, sw.Elapsed, null));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                failed++;
                report(new Progress(index, all.Count, picture.Name, picture.Copies, 0, 0, 0, 0, sw.Elapsed, ex.Message));
            }
        }
        return failed;
    }

    private static (int W, int H, int OW, int OH) UpscaleOne(string modFolder, Picture picture, Options options)
    {
        // Every copy's original goes to _source first, so each later run finds them all there.
        foreach (string name in picture.Copies.Prepend(picture.Name))
        {
            string target = Path.Combine(modFolder, name), source = Path.Combine(modFolder, SourceFolder, name);
            if (File.Exists(source)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(source));
            File.Move(target, source);
        }
        var png = PngReader.Load(Path.Combine(modFolder, SourceFolder, picture.Name));
        uint[] scaled = Scale(png.ToArgb(), png.Width, png.Height, options.Method, options.Scale);
        int ow = png.Width * options.Scale, oh = png.Height * options.Scale;
        using var encoded = new MemoryStream();
        PngWriter.Write(encoded, ow, oh, ToRgba(scaled));
        foreach (string name in picture.Copies.Prepend(picture.Name))
        {
            string target = Path.Combine(modFolder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string temp = target + ".tmp";
            File.WriteAllBytes(temp, encoded.ToArray());
            File.Move(temp, target, overwrite: true);
        }
        return (png.Width, png.Height, ow, oh);
    }

    /// <summary><paramref name="argb"/> scaled by <paramref name="scale"/> with <paramref name="method"/>.</summary>
    public static uint[] Scale(uint[] argb, int width, int height, UpscaleMethod method, int scale) => method switch
    {
        UpscaleMethod.Xbrz => XbrzScaler.Scale(argb, width, height, scale),
        UpscaleMethod.Trace => PixelTracer.Scale(argb, width, height, scale),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    private static byte[] ToRgba(uint[] argb)
    {
        var rgba = new byte[argb.Length * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            rgba[i * 4] = (byte)(c >> 16);
            rgba[i * 4 + 1] = (byte)(c >> 8);
            rgba[i * 4 + 2] = (byte)c;
            rgba[i * 4 + 3] = (byte)(c >> 24);
        }
        return rgba;
    }
}
