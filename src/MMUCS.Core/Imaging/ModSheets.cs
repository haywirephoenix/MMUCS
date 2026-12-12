using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MMUCS.Core.Imaging;

/// <summary>
/// A mod's sprite sheets (<see cref="SpriteSheet"/>): a sheet's PNG with its "&lt;same name&gt;.sheet.json" in a costume's
/// or a room's objects folder of a mod gives the mod the images its layout lists there, in place of a PNG apiece, so an
/// upscaled sheet goes into a mod as it comes out of the upscaler, without cutting it up first. The picture is the
/// layout's size times a whole number, its scale (a 4× sheet of a 984×840 layout is 3936×3360), whatever the mod's
/// mod.json says, and has its see-through pixels (an upscaler that keeps the alpha, as the ComfyUI workflow does). A mod image is still found at its own path
/// (".../costumes/akos_005F5BFB/cel_004.png"), which names it, its folder's meta.json and its place; <see cref="Load"/>
/// reads the PNG there when there is one, else cuts the image from the sheet that lists it. A sheet's picture is decoded
/// once and kept while its images are read (<see cref="MaxBytes"/>), and its alpha tidied (<see cref="TidyAlpha"/>).
/// </summary>
public static class ModSheets
{
    /// <summary>
    /// An image on a sheet: the sheet's picture, its place in the layout's (game) pixels, and the picture's scale to them;
    /// or an image in the folder's pack (<see cref="ModPack"/>), <see cref="Packed"/>, whose "picture" is the pack.
    /// </summary>
    public sealed record Frame(string Picture, int X, int Y, int W, int H, int Scale, ModPack.Entry Packed = null);

    /// <summary>A folder's sheets: the images they hold by file name, and what's wrong with them.</summary>
    public sealed record Folder(IReadOnlyDictionary<string, Frame> Frames, IReadOnlyList<string> Problems);

    private static readonly Folder None = new(new Dictionary<string, Frame>(), []);

    /// <summary>
    /// The most the kept sheet pictures take (their pixels): a sixteenth of the memory the process may use, from 256 MB to 1 GB
    /// (a 4× costume sheet is some 50 MB decoded, and a costume can have twenty).
    /// </summary>
    public static readonly long MaxBytes = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 16, 256L << 20, 1024L << 20);

    /// <summary>An alpha this low or lower is see-through: an upscaler's faint specks round an image.</summary>
    public const int AlphaFloor = 8;

    /// <summary>An alpha this high or higher is opaque: an upscaler's solid areas come back a little under 255.</summary>
    public const int AlphaCeiling = 247;

    private static readonly Dictionary<string, (string Stamp, Folder Folder)> Folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Lazy<PngImage>> Decoding = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string File, DateTime Written, PngImage Image)> Kept = [];

    /// <summary>Whether <paramref name="png"/> is a sheet's picture: it has a layout file beside it.</summary>
    public static bool IsSheet(string png) => File.Exists(SpriteSheet.LayoutOf(png));

    /// <summary>
    /// The sheets in <paramref name="dir"/>: each image their layouts list in this folder, by file name (the first sheet by
    /// name that has it), and a line for each sheet that can't be used. Read again when a sheet changes.
    /// </summary>
    public static Folder In(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return None;
        List<string> layouts;
        try { layouts = Directory.EnumerateFiles(dir, "*" + SpriteSheet.LayoutExtension).Order(StringComparer.Ordinal).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return None; }
        string pack = Path.Combine(dir, ModPack.FileName);
        bool packed = File.Exists(pack);
        if (layouts.Count == 0 && !packed) return None;
        string stamp = string.Join("|", layouts.Select(l => $"{l}:{File.GetLastWriteTimeUtc(l).Ticks}:{File.GetLastWriteTimeUtc(PictureOf(l)).Ticks}")) +
                       (packed ? $"|{pack}:{File.GetLastWriteTimeUtc(pack).Ticks}:{new FileInfo(pack).Length}" : "");
        lock (Folders)
            if (Folders.TryGetValue(dir, out var kept) && kept.Stamp == stamp) return kept.Folder;
        var folder = Read(dir, layouts, packed ? pack : null);
        lock (Folders) Folders[dir] = (stamp, folder);
        return folder;
    }

    /// <summary>
    /// Reads the sheets of every enabled mod beside <paramref name="gameFile"/> ahead of the game (their layouts, and their
    /// pictures' headers, not their pixels), on several threads, so the game's first look at each folder finds them read.
    /// <paramref name="progress"/> hears how many folders are read of how many. Returns how many sheet images there are.
    /// </summary>
    public static int ReadAll(string gameFile, Action<int, int> progress = null, System.Threading.CancellationToken token = default)
    {
        var dirs = new List<string>();
        foreach (var mod in GameMods.Load(gameFile))
        {
            string rooms = Path.Combine(mod.Folder, "rooms");
            if (!mod.Enabled || !Directory.Exists(rooms)) continue;
            try
            {
                foreach (string room in Directory.EnumerateDirectories(rooms))
                {
                    string objects = Path.Combine(room, "objects"), costumes = Path.Combine(room, "costumes");
                    if (Directory.Exists(objects)) dirs.Add(objects);
                    if (Directory.Exists(costumes)) dirs.AddRange(Directory.EnumerateDirectories(costumes));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        int done = 0, images = 0;
        progress?.Invoke(0, dirs.Count);
        System.Threading.Tasks.Parallel.ForEach(dirs, new System.Threading.Tasks.ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, dir =>
        {
            System.Threading.Interlocked.Add(ref images, In(dir).Frames.Count);
            int n = System.Threading.Interlocked.Increment(ref done);
            if (n % 16 == 0 || n == dirs.Count) progress?.Invoke(n, dirs.Count);
        });
        return images;
    }

    /// <summary>The sheet's picture beside a layout file.</summary>
    private static string PictureOf(string layout) => layout[..^SpriteSheet.LayoutExtension.Length] + ".png";

    private static Folder Read(string dir, List<string> layouts, string pack)
    {
        var frames = new Dictionary<string, Frame>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        string here = dir.Replace('\\', '/').TrimEnd('/');
        foreach (string layoutFile in layouts)
        {
            string picture = PictureOf(layoutFile), name = Path.GetFileName(picture);
            if (!File.Exists(picture)) { problems.Add($"{Path.GetFileName(layoutFile)}: its sheet, {name}, isn't there."); continue; }
            SpriteSheet.Layout layout;
            try { layout = SpriteSheet.ReadLayout(layoutFile); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { problems.Add($"{Path.GetFileName(layoutFile)}: {ex.Message}"); continue; }
            if (Header(picture) is not var (w, h, alpha)) { problems.Add($"{name}: won't read as a PNG."); continue; }
            int scale = w / layout.Width;
            if (scale < 1 || w != layout.Width * scale || h != layout.Height * scale)
            {
                problems.Add($"{name}: {w}×{h}, but its layout is {layout.Width}×{layout.Height}: the sheet must be that times a whole number (its scale).");
                continue;
            }
            if (!alpha)
            {
                problems.Add($"{name}: has no see-through pixels (an upscaler that dropped the alpha): cut it with Sheets, which takes them from the exported sheet.");
                continue;
            }
            int elsewhere = 0;
            foreach (var r in layout.Frames)
            {
                string file = r.File.Replace('\\', '/');
                int slash = file.LastIndexOf('/');
                if (slash >= 0 && !here.EndsWith("/" + file[..slash], StringComparison.OrdinalIgnoreCase) && !here.Equals(file[..slash], StringComparison.OrdinalIgnoreCase))
                {
                    elsewhere++;
                    continue;
                }
                frames.TryAdd(file[(slash + 1)..], new Frame(picture, r.X, r.Y, r.W, r.H, scale));
            }
            if (elsewhere > 0) problems.Add($"{name}: {elsewhere} of its images belong in another folder (the layout names their files): not used here.");
        }
        // The pack's images after the sheets': a sheet beside it (one unpacked, or new) comes first.
        if (pack != null)
            try
            {
                foreach (var e in ModPack.Open(pack).Entries) frames.TryAdd(e.Name, new Frame(pack, e.X, e.Y, e.W, e.H, e.Scale, e));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { problems.Add($"{ModPack.FileName}: {ex.Message}"); }
        return new Folder(frames, problems);
    }

    /// <summary>The sheet image that stands for <paramref name="file"/> (a mod image's path), or null.</summary>
    public static Frame Find(string file) =>
        string.IsNullOrEmpty(file) ? null : In(Path.GetDirectoryName(file)).Frames.GetValueOrDefault(Path.GetFileName(file));

    /// <summary>Whether <paramref name="file"/> is a PNG or on a sheet of its folder.</summary>
    public static bool Exists(string file) => File.Exists(file) || Find(file) != null;

    /// <summary>When <paramref name="file"/> was last written: the PNG's time, else its sheet's picture's.</summary>
    public static DateTime Written(string file) => File.GetLastWriteTimeUtc(WrittenFile(file));

    /// <summary>The file whose time <see cref="Written"/> gives for <paramref name="file"/>: its PNG, else its sheet's picture or pack.</summary>
    public static string WrittenFile(string file) => File.Exists(file) || Find(file) is not { } frame ? file : frame.Picture;

    /// <summary>
    /// The mod image <paramref name="file"/>: its PNG, else its part of the sheet that has it (at the sheet's scale), else
    /// its pixels in the folder's pack (<see cref="ModPack"/>). It
    /// throws as <see cref="PngReader.Load"/> does, and <see cref="FileNotFoundException"/> when it's neither.
    /// </summary>
    public static PngImage Load(string file)
    {
        if (File.Exists(file)) return PngReader.Load(file);
        if (Find(file) is not { } frame) throw new FileNotFoundException($"{Path.GetFileName(file)} isn't there or on a sheet", file);
        if (frame.Packed is { } entry)
        {
            var pixels = ModPack.Pixels(entry);
            if (entry.TidyOnRead) TidyAlpha(pixels);
            return new PngImage { Width = entry.Width, Height = entry.Height, Argb = pixels };
        }
        var sheet = Picture(frame.Picture);
        int s = frame.Scale, w = frame.W * s, h = frame.H * s, x0 = frame.X * s, y0 = frame.Y * s;
        if (x0 + w > sheet.Width || y0 + h > sheet.Height) throw new InvalidDataException($"{Path.GetFileName(file)} is past the edge of {Path.GetFileName(frame.Picture)}");
        var argb = new uint[w * h];
        for (int y = 0; y < h; y++) Array.Copy(sheet.Argb, (y0 + y) * sheet.Width + x0, argb, y * w, w);
        return new PngImage { Width = w, Height = h, Argb = argb };
    }

    /// <summary>A sheet's picture decoded, its alpha tidied, kept while it's the same file.</summary>
    private static PngImage Picture(string file)
    {
        var written = File.GetLastWriteTimeUtc(file);
        lock (Kept)
            for (var node = Kept.First; node != null; node = node.Next)
                if (string.Equals(node.Value.File, file, StringComparison.OrdinalIgnoreCase) && node.Value.Written == written)
                {
                    Kept.Remove(node);
                    Kept.AddFirst(node);
                    return node.Value.Image;
                }
        // One decode of a sheet however many threads ask for it at once (Apply reads a costume's sheets in parallel, the view its cels).
        Lazy<PngImage> decoding;
        string key = file + "|" + written.Ticks;
        lock (Decoding)
            if (!Decoding.TryGetValue(key, out decoding))
                Decoding[key] = decoding = new Lazy<PngImage>(() => Decode(file), System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
        try
        {
            var image = decoding.Value;
            lock (Kept)
            {
                if (!Kept.Any(k => ReferenceEquals(k.Image, image))) Kept.AddFirst((file, written, image));
                while (Kept.Count > 1 && Kept.Sum(k => (long)k.Image.Width * k.Image.Height * 4) > MaxBytes) Kept.RemoveLast();
            }
            return image;
        }
        finally
        {
            lock (Decoding) Decoding.Remove(key);
        }
    }

    /// <summary>
    /// A faster decoder for the sheets' pictures than <see cref="PngReader"/> (the player gives Skia's, some 2.5× faster on a
    /// 4× sheet), or null; it returns null for a file it won't decode, which <see cref="PngReader"/> then reads.
    /// </summary>
    public static Func<string, PngImage> Decoder { get; set; }

    private static PngImage Decode(string file)
    {
        var png = Decoder?.Invoke(file) ?? PngReader.Load(file);
        var argb = png.IsIndexed ? png.ToArgb() : png.Argb;
        TidyAlpha(argb);
        return new PngImage { Width = png.Width, Height = png.Height, Argb = argb };
    }

    /// <summary>
    /// An upscaled alpha made exact where it should be: at or under <see cref="AlphaFloor"/> see-through, at or over
    /// <see cref="AlphaCeiling"/> opaque. An upscaler that runs the alpha through the model (the workflow's second ESRGAN
    /// pass) brings a sheet's solid areas back at 252–254 and leaves faint specks round its images; the rest (soft
    /// edges, the 40% shadows) is kept as it is.
    /// </summary>
    public static void TidyAlpha(uint[] argb) => TidyAlpha(argb.AsSpan());

    /// <summary><see cref="TidyAlpha(uint[])"/> in place in <paramref name="argb"/>.</summary>
    public static void TidyAlpha(Span<uint> argb)
    {
        for (int i = 0; i < argb.Length; i++)
        {
            uint a = argb[i] >> 24;
            if (a is > 0 and <= AlphaFloor) argb[i] &= 0x00FFFFFF;
            else if (a is >= AlphaCeiling and < 255) argb[i] |= 0xFF000000;
        }
    }

    /// <summary><see cref="TidyAlpha(uint[])"/> for RGBA pixels.</summary>
    public static void TidyAlpha(RgbaImage image)
    {
        var data = image.Data;
        for (int i = 3; i < data.Length; i += 4)
            if (data[i] is > 0 and <= AlphaFloor) data[i] = 0;
            else if (data[i] is >= AlphaCeiling and < 255) data[i] = 255;
    }

    /// <summary>
    /// A PNG's size from its header and whether it has see-through pixels (an alpha channel, or a tRNS chunk before its
    /// pixels); null when it isn't a PNG.
    /// </summary>
    private static (int W, int H, bool Alpha)? Header(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> head = stackalloc byte[33];
            if (stream.ReadAtLeast(head, 33, throwOnEndOfStream: false) < 33) return null;
            if (head[0] != 0x89 || head[1] != (byte)'P' || head[2] != (byte)'N' || head[3] != (byte)'G' || head[12] != (byte)'I' || head[13] != (byte)'H') return null;
            int w = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[16..]);
            int h = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[20..]);
            int type = head[25];
            if (w <= 0 || h <= 0) return null;
            if (type is 4 or 6) return (w, h, true);
            // Greyscale, RGB or indexed: see-through only with a tRNS chunk, which comes before the pixels.
            Span<byte> chunk = stackalloc byte[8];
            while (stream.ReadAtLeast(chunk, 8, throwOnEndOfStream: false) == 8)
            {
                int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(chunk);
                string tag = System.Text.Encoding.ASCII.GetString(chunk[4..]);
                if (tag == "tRNS") return (w, h, true);
                if (tag is "IDAT" or "IEND" || len < 0) break;
                stream.Seek(len + 4L, SeekOrigin.Current);
            }
            return (w, h, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
