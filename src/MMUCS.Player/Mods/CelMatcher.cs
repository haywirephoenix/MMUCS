using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using SkiaSharp;

namespace MMUCS.Player.Mods;

/// <summary>
/// Finds the costume cel each image in a folder (PNG or JPEG, an upscaled cel, read with its subfolders) stands for,
/// for a hi-res cel mod. An image under the export's own names (…/akos_&lt;offset&gt;/cel_NNN.png) goes to that cel, and
/// is compared with it only to say how alike they are; any other image is shrunk by the scale to the game's size and
/// compared, in colour over black and over white (so its outline and see-through parts count), with every game cel of
/// that size. Identical game cels (one drawing used by several costumes) are compared once and an image matching
/// them goes to all of them. <see cref="Result.Write"/> writes the mod. <c>mprobe actors</c> and the Modding Tools
/// window run this.
/// </summary>
public static partial class CelMatcher
{
    /// <summary>Below this an image matched by its picture isn't taken as the cel's.</summary>
    public const double Sure = 0.95;

    /// <summary>Where an image ended up: at the cel its path names, at the cels its picture matches, or nowhere.</summary>
    public enum Placement { Named, Matched, Unplaced }

    /// <summary>
    /// One image: its size, where it goes (<see cref="Targets"/>, files in the mod such as
    /// "rooms/015_town/costumes/akos_0123ABCD/cel_004.png"), how alike it and the cel are, and the runner-up cel.
    /// </summary>
    public sealed class Image
    {
        public string File { get; init; }
        /// <summary>Its path under the source folder, with '/'.</summary>
        public string Name { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public Placement Placement { get; internal set; }
        public List<string> Targets { get; } = [];
        /// <summary>How alike it is to its cel (0 to 1), or null when they aren't one size and it wasn't compared.</summary>
        public double? Score { get; internal set; }
        /// <summary>The best other cel (a target), and its score.</summary>
        public string Second { get; internal set; }
        public double SecondScore { get; internal set; }
        /// <summary>For a named image of another size than the cel's: its offset from its folder's meta.json, if it has one.</summary>
        public (int X, int Y)? Offset { get; internal set; }
        /// <summary>What's worth knowing: why it's unplaced, that it's another size, that another image won its cel.</summary>
        public string Note { get; internal set; }

        internal float[] Small;
        internal int SmallW, SmallH;

        public override string ToString() =>
            $"{Name,-40} {(Targets.Count == 0 ? "-" : Targets[0] + (Targets.Count > 1 ? $" (+{Targets.Count - 1})" : "")),-58} " +
            $"{(Score is { } s ? s.ToString("0.000") : "     ")}{(Second != null ? $"   next {Second} {SecondScore:0.000}" : "")}{(Note != null ? "   " + Note : "")}";
    }

    /// <summary>What a run found. <see cref="Write"/> makes the mod from it.</summary>
    public sealed class Result
    {
        public string Folder { get; init; }
        public int Scale { get; init; }
        /// <summary>Every image read, by path.</summary>
        public List<Image> Images { get; } = [];
        /// <summary>Files that couldn't be read as an image.</summary>
        public List<string> Unreadable { get; } = [];
        /// <summary>The game's cels with pixels (when every costume was read for images without the export's names), and how many different drawings of those images' sizes there are.</summary>
        public int GameCels { get; internal set; }
        public int GameDrawings { get; internal set; }

        public IEnumerable<Image> Placed => Images.Where(i => i.Placement != Placement.Unplaced);
        public IEnumerable<Image> Unplaced => Images.Where(i => i.Placement == Placement.Unplaced);
        /// <summary>The cels the mod will have, and the costumes they're in.</summary>
        public int CelCount => Placed.Sum(i => i.Targets.Count);
        public int CostumeCount => Placed.SelectMany(i => i.Targets).Select(Path.GetDirectoryName).Distinct().Count();

        /// <summary>
        /// Makes <paramref name="outDir"/> a hi-res mod: mod.json's "scale" (keeping what else it says), each placed image
        /// at its cels as PNG (a PNG copied as it is), the offsets named images of another size had in their meta.json
        /// written to the mod's, and the rest copied to _unplaced/ under their paths. Returns a line for each file written.
        /// </summary>
        public List<string> Write(string outDir, IProgress<(int Done, int Total, string Item)> progress = null, CancellationToken cancel = default)
        {
            var lines = new List<string>();
            var placed = Placed.ToList();
            var rest = Unplaced.ToList();
            int total = placed.Count + rest.Count, done = 0;
            BackgroundMatcher.SetScale(outDir, Scale);
            lines.Add($"mod.json: scale {Scale}");
            var offsets = new Dictionary<string, Dictionary<string, (int X, int Y)>>();
            foreach (var image in placed)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report((done++, total, image.Name));
                foreach (var target in image.Targets)
                {
                    string file = Path.Combine(outDir, target);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    WritePng(image.File, file);
                    if (image.Offset is { } at)
                    {
                        string folder = Path.GetDirectoryName(file);
                        if (!offsets.TryGetValue(folder, out var cels)) offsets[folder] = cels = [];
                        cels[Path.GetFileNameWithoutExtension(file)] = at;
                    }
                }
                lines.Add($"wrote {string.Join(", ", image.Targets)} from {image.Name}");
            }
            foreach (var (folder, cels) in offsets) CostumeCelMods.SaveOffsets(folder, cels);
            foreach (var image in rest)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report((done++, total, image.Name));
                string file = Path.Combine(outDir, "_unplaced", image.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                System.IO.File.Copy(image.File, file, true);
            }
            if (rest.Count > 0) lines.Add($"copied {rest.Count} images matching no cel to _unplaced");
            progress?.Report((total, total, null));
            return lines;
        }
    }

    /// <summary>One drawing of the game's: its pixels as the export writes them, and the cels (targets) that are it.</summary>
    private sealed class Drawing(int width, int height, float[] values)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public float[] Values { get; } = values;
        public List<string> Targets { get; } = [];
    }

    /// <summary>A costume's cels by number (null: empty), by costume folder.</summary>
    private sealed class Costumes
    {
        public readonly Dictionary<string, string> FolderByAkos = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, ScummBlock> Blocks = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Drawing[]> Cels = new(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"(?:^|/)(akos_[0-9A-Fa-f]{8})/(cel_(\d+))\.(?:png|jpe?g)$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedCel();

    /// <summary>The image files <see cref="Match"/> reads under <paramref name="dir"/>: PNG and JPEG, with subfolders, by path.</summary>
    public static List<string> Files(string dir) => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
        .Where(f => !Path.GetRelativePath(dir, f).Replace('\\', '/').StartsWith("_unplaced/", StringComparison.Ordinal))
        .OrderBy(f => f, StringComparer.Ordinal).ToList();

    /// <summary>Matches every image under <paramref name="dir"/> (each <paramref name="scale"/> times its cel's size) with the game's cels.</summary>
    public static Result Match(ScummBlock root, string dir, int scale, IProgress<(int Done, int Total, string Item)> progress = null, CancellationToken cancel = default)
    {
        if (scale < 1) throw new ArgumentOutOfRangeException(nameof(scale));
        var files = Files(dir);
        var result = new Result { Folder = dir, Scale = scale };
        var costumes = new Costumes();
        foreach (var akos in root.FindChildrenRecursive(ScummTag.AKOS))
            if (CostumeCelMods.FolderOf(akos) is { } f)
            {
                string folder = f.Replace('\\', '/');
                if (costumes.Blocks.TryAdd(folder, akos)) costumes.FolderByAkos.TryAdd(Path.GetFileName(folder), folder);
            }

        // Each image read and shrunk to the game's size.
        var images = new Image[files.Count];
        int done = 0;
        var options = new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) };
        Parallel.For(0, files.Count, options, i =>
        {
            images[i] = Read(files[i], dir, scale);
            progress?.Report((Interlocked.Increment(ref done), files.Count, Path.GetFileName(files[i])));
        });
        for (int i = 0; i < files.Count; i++)
            if (images[i] == null) result.Unreadable.Add(files[i]);
            else result.Images.Add(images[i]);

        // Named images go to their cel; the rest need every cel.
        var unnamed = new List<Image>();
        var metas = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var image in result.Images)
            if (!PlaceNamed(image, dir, costumes, metas, cancel)) unnamed.Add(image);
        if (unnamed.Count > 0)
        {
            var bySize = new Dictionary<(int, int), List<Drawing>>();
            var seen = new Dictionary<string, Drawing>(StringComparer.Ordinal);
            // Only cels the size of an unnamed image are kept: every cel's pixels would be gigabytes.
            var sizes = unnamed.Select(i => (i.SmallW, i.SmallH)).ToHashSet();
            int read = 0;
            foreach (var folder in costumes.Blocks.Keys.Order(StringComparer.Ordinal))
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report((read++, costumes.Blocks.Count, "the game's costume " + Path.GetFileName(folder)));
                var cels = CelsOf(folder, costumes, cancel, (w, h) => sizes.Contains((w, h)));
                for (int n = 0; n < cels.Length; n++)
                {
                    if (cels[n] is not { } cel) continue;
                    result.GameCels++;
                    if (cel.Values == null) continue;
                    string key = $"{cel.Width}x{cel.Height}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(cel.Values.AsSpan())))}";
                    if (!seen.TryGetValue(key, out var drawing))
                    {
                        seen[key] = drawing = new Drawing(cel.Width, cel.Height, cel.Values);
                        if (!bySize.TryGetValue((cel.Width, cel.Height), out var list)) bySize[(cel.Width, cel.Height)] = list = [];
                        list.Add(drawing);
                    }
                    drawing.Targets.Add(Target(folder, n));
                }
            }
            result.GameDrawings = seen.Count;
            done = 0;
            Parallel.ForEach(unnamed, options, image =>
            {
                PlaceByPicture(image, bySize);
                progress?.Report((Interlocked.Increment(ref done), unnamed.Count, image.Name));
            });
        }

        // A cel two images went to keeps the closer one (a named image before a matched one).
        var owner = new Dictionary<string, Image>(StringComparer.Ordinal);
        foreach (var image in result.Placed.OrderBy(i => i.Placement).ThenByDescending(i => i.Score ?? 0).ToList())
        {
            var lost = image.Targets.Where(owner.ContainsKey).ToList();
            foreach (var t in lost) image.Targets.Remove(t);
            if (image.Targets.Count == 0)
            {
                image.Placement = Placement.Unplaced;
                image.Note = $"{lost[0]} has a closer image, {owner[lost[0]].Name}";
            }
            foreach (var t in image.Targets) owner[t] = image;
        }
        foreach (var image in result.Images) image.Small = null;
        progress?.Report((files.Count, files.Count, null));
        return result;
    }

    private static string Target(string folder, int cel) => $"{folder}/{ScummExporters.CelFile(cel)}";

    /// <summary>An image under the export's names goes to that cel when the game has it: compared with it when they're one size, else placed by its meta.json.</summary>
    private static bool PlaceNamed(Image image, string dir, Costumes costumes, Dictionary<string, JsonObject> metas, CancellationToken cancel)
    {
        var m = NamedCel().Match(image.Name);
        if (!m.Success || !costumes.FolderByAkos.TryGetValue(m.Groups[1].Value, out var folder)) return false;
        int number = int.Parse(m.Groups[3].Value);
        var cels = CelsOf(folder, costumes, cancel);
        if (number >= cels.Length) return false;
        image.Placement = Placement.Named;
        image.Targets.Add(Target(folder, number));
        if (cels[number] is { } cel && cel.Width == image.SmallW && cel.Height == image.SmallH)
        {
            image.Score = Similarity(image.Small, cel.Values);
            if (image.Score < 0.5) image.Note = "doesn't look much like the game's cel";
            return true;
        }
        // Another size (a cel drawn out further, as the widescreen mod's are): the offset its meta.json gives, if any.
        string metaFile = Path.Combine(Path.GetDirectoryName(image.File)!, "meta.json");
        if (!metas.TryGetValue(metaFile, out var meta)) metas[metaFile] = meta = ReadJson(metaFile);
        if (meta["cels"]?[m.Groups[2].Value.ToLowerInvariant()] is JsonObject entry && entry["x"] is { } x && entry["y"] is { } y)
        {
            image.Offset = ((int)x, (int)y);
            image.Note = $"{image.SmallW}×{image.SmallH} where the game's cel is {Size(cels[number])}: placed at {(int)x},{(int)y} by its meta.json";
        }
        else image.Note = $"{image.SmallW}×{image.SmallH} where the game's cel is {Size(cels[number])}, and no offset in a meta.json beside it: mprobe mods --place works one out";
        return true;
    }

    private static JsonObject ReadJson(string file)
    {
        if (!File.Exists(file)) return [];
        try
        {
            return JsonNode.Parse(File.ReadAllText(file), documentOptions: new System.Text.Json.JsonDocumentOptions
                { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? [];
        }
        catch (System.Text.Json.JsonException) { return []; }
    }

    private static string Size(Drawing cel) => cel == null ? "empty" : $"{cel.Width}×{cel.Height}";

    /// <summary>The game cels of the image's size compared with it: the best goes to all the cels that are that drawing.</summary>
    private static void PlaceByPicture(Image image, Dictionary<(int, int), List<Drawing>> bySize)
    {
        if (!bySize.TryGetValue((image.SmallW, image.SmallH), out var candidates))
        {
            image.Placement = Placement.Unplaced;
            image.Note = $"no game cel is {image.SmallW}×{image.SmallH} (its size ÷ the scale)";
            return;
        }
        var scored = candidates.Select(d => (Drawing: d, Score: Similarity(image.Small, d.Values))).OrderByDescending(t => t.Score).Take(2).ToList();
        var (best, score) = scored[0];
        image.Score = score;
        if (scored.Count > 1) (image.Second, image.SecondScore) = (scored[1].Drawing.Targets[0], scored[1].Score);
        if (score < Sure)
        {
            image.Placement = Placement.Unplaced;
            image.Note = $"closest {best.Targets[0]} {score:0.000}, under {Sure}";
            return;
        }
        image.Placement = Placement.Matched;
        image.Targets.AddRange(best.Targets);
    }

    private static Image Read(string file, string dir, int scale)
    {
        using var bitmap = Decode(file);
        if (bitmap == null) return null;
        int w = Math.Max(1, (int)Math.Round(bitmap.Width / (double)scale)), h = Math.Max(1, (int)Math.Round(bitmap.Height / (double)scale));
        return new Image
        {
            File = file, Name = Path.GetRelativePath(dir, file).Replace('\\', '/'), Width = bitmap.Width, Height = bitmap.Height,
            Small = Shrink(bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, scale, w, h), SmallW = w, SmallH = h,
        };
    }

    /// <summary>
    /// A costume's cels as the export writes them (the 40% black shadow, see-through around). With <paramref name="keep"/>,
    /// only the cels of the sizes it takes get their pixels, and nothing is kept for later; without it, read once and kept.
    /// </summary>
    private static Drawing[] CelsOf(string folder, Costumes costumes, CancellationToken cancel, Func<int, int, bool> keep = null)
    {
        lock (costumes.Cels)
            if (costumes.Cels.TryGetValue(folder, out var known)) return known;
        Drawing[] cels;
        try
        {
            var d = AkosParser.Parse(costumes.Blocks[folder]);
            cels = new Drawing[d.CelOffsets.Length];
            for (int i = 0; i < cels.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var cel = AkosCelCache.GetCachedCelAsync(d, i, bakeImages: true, cacheDisabled: true, cancel).GetAwaiter().GetResult();
                if (IndexedRenderer.RenderWithConfig(cel.ShaderDataImage, d.ResolvedColors, new CelExportConfig()) is { } image)
                    cels[i] = new Drawing(image.Width, image.Height, keep == null || keep(image.Width, image.Height)
                        ? Shrink(image.Data, image.Width, image.Height, 1, image.Width, image.Height) : null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { cels = []; }
        if (keep != null) return cels;
        lock (costumes.Cels) costumes.Cels[folder] = cels;
        return cels;
    }

    /// <summary>
    /// The image in <paramref name="by"/>-pixel squares (the last row and column take what's left), each as six values:
    /// its colour over black and over white, from the square's average with see-through pixels weighing nothing.
    /// </summary>
    private static float[] Shrink(ReadOnlySpan<byte> rgba, int w, int h, int by, int ow, int oh)
    {
        var dst = new float[ow * oh * 6];
        for (int y = 0; y < oh; y++)
            for (int x = 0; x < ow; x++)
            {
                int x0 = x * by, y0 = y * by, x1 = Math.Min(w, x0 + by), y1 = Math.Min(h, y0 + by);
                float r = 0, g = 0, b = 0, a = 0;
                int n = 0;
                for (int sy = y0; sy < y1; sy++)
                    for (int sx = x0; sx < x1; sx++)
                    {
                        int p = (sy * w + sx) * 4;
                        float al = rgba[p + 3] / 255f;
                        r += rgba[p] * al; g += rgba[p + 1] * al; b += rgba[p + 2] * al; a += al;
                        n++;
                    }
                if (n == 0) continue;
                r /= n; g /= n; b /= n; a /= n;
                int o = (y * ow + x) * 6;
                dst[o] = r; dst[o + 1] = g; dst[o + 2] = b;
                dst[o + 3] = r + 255 * (1 - a); dst[o + 4] = g + 255 * (1 - a); dst[o + 5] = b + 255 * (1 - a);
            }
        return dst;
    }

    /// <summary>How alike two shrunk images of one size are: their correlation, or for flat ones how near their values are.</summary>
    private static double Similarity(float[] p, float[] q)
    {
        double sp = 0, sq = 0, spp = 0, sqq = 0, spq = 0, diff = 0;
        int n = Math.Min(p.Length, q.Length);
        for (int i = 0; i < n; i++)
        {
            double a = p[i], b = q[i];
            sp += a; sq += b; spp += a * a; sqq += b * b; spq += a * b; diff += Math.Abs(a - b);
        }
        if (n == 0) return 0;
        double vp = spp - sp * sp / n, vq = sqq - sq * sq / n;
        // A cel of one colour has nothing to correlate: how near the colours are stands in.
        if (vp < n || vq < n) return 1 - diff / n / 255;
        return (spq - sp * sq / n) / Math.Sqrt(vp * vq);
    }

    private static SKBitmap Decode(string file)
    {
        using var decoded = SKBitmap.Decode(file);
        if (decoded == null) return null;
        var bitmap = new SKBitmap(new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bitmap);
        canvas.DrawBitmap(decoded, 0, 0);
        return bitmap;
    }

    /// <summary>A PNG copied as it is; a JPEG written as PNG (the cel's file is a PNG).</summary>
    private static void WritePng(string source, string target)
    {
        if (Path.GetExtension(source).Equals(".png", StringComparison.OrdinalIgnoreCase)) { File.Copy(source, target, true); return; }
        using var bitmap = Decode(source);
        using var stream = File.Create(target);
        PngWriter.Write(stream, bitmap.Width, bitmap.Height, bitmap.GetPixelSpan());
    }
}
