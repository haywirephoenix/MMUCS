using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging;

public static partial class ModPacker
{
    /// <summary>
    /// The scales a hi-res mod at <paramref name="scale"/> can be copied at (<see cref="RescaleMod"/>): halved, then halved
    /// again, down to 2 (a 4× mod: 2; an 8×: 4 and 2). None for a mod at 3 or below.
    /// </summary>
    public static List<int> LowerScales(int scale)
    {
        var scales = new List<int>();
        for (int s = scale; s % 2 == 0 && s / 2 >= 2; s /= 2) scales.Add(s / 2);
        return scales;
    }

    /// <summary>
    /// Copies the hi-res mod at <paramref name="source"/> into <paramref name="dest"/> (made; it mustn't hold anything) at
    /// the lower <paramref name="scale"/> (one of <see cref="LowerScales"/>), called <paramref name="name"/>: every picture
    /// halved as the game view halves a smaller cel (<see cref="Halving.Halve"/>: alpha-weighted, so an upscale's colour under
    /// see-through pixels doesn't bleed in), its game-pixel cel worked out again at the new scale, and packed (version 2);
    /// the rest of the mod copied as it is, and its mod.json given the new scale and name, turned on. The source is only read.
    /// A smaller copy for smaller screens: a 2× copy of a 4× mod is a quarter of its pixels, so it unpacks four times faster.
    /// An overlay's erasing pixels stay erasing where they were at least half of the pixels halved together.
    /// </summary>
    public static Result RescaleMod(string source, string dest, int scale, string name,
        IProgress<(int Done, int Total)> progress = null, CancellationToken token = default)
    {
        var json = GameMods.ReadForEdit(Path.Combine(source, "mod.json"));
        int from = json["scale"] is { } s && s.GetValueKind() == System.Text.Json.JsonValueKind.Number ? (int)s : 1;
        if (!LowerScales(from).Contains(scale))
            throw new ArgumentException($"a mod at ×{from} can't be copied at ×{scale}: " +
                                        (LowerScales(from) is { Count: > 0 } ok ? $"only at ×{string.Join(", ×", ok)}" : "it has no lower scale to halve to"));
        if (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any())
            throw new IOException($"{dest} isn't empty: the copy goes into a new folder");
        if (Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar).Equals(Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
            throw new IOException("the copy can't go into the mod it's copied from");
        int levels = BitOperations.Log2((uint)(from / scale));

        // Everything but the pictures, as it is (empty folders too: a costume mod's layout keeps them).
        var pictureFolders = Folders(source).Select(d => Path.GetRelativePath(source, d)).ToList();
        var inPictures = pictureFolders.ToHashSet(StringComparer.Ordinal);
        Directory.CreateDirectory(dest);
        foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(source, file);
            if (inPictures.Contains(Path.GetDirectoryName(rel) ?? "") && IsPicture(file)) continue;
            File.Copy(file, Path.Combine(dest, rel));
        }
        json["scale"] = scale;
        json["name"] = name;
        json["enabled"] = true;
        GameMods.WriteEdited(Path.Combine(dest, "mod.json"), json);

        return Each(dest, [.. pictureFolders.Select(rel => Path.Combine(dest, rel))],
            dir => RescaleFolder(Path.Combine(source, Path.GetRelativePath(dest, dir)), dir, levels, scale), progress, token);
    }

    /// <summary>A folder's picture: its pack, a PNG, or a sheet's layout (what <see cref="Pack"/> takes in).</summary>
    private static bool IsPicture(string file)
    {
        string fileName = Path.GetFileName(file);
        return fileName.Equals(ModPack.FileName, StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(SpriteSheet.LayoutExtension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The pictures of <paramref name="src"/> halved <paramref name="levels"/> times into <paramref name="dst"/> (whose other
    /// files are there already): its pack's images straight into a new pack, its PNGs and sheets as files that
    /// <see cref="Pack"/> then takes in, so they still come before the pack's, as they did.
    /// </summary>
    private static Result RescaleFolder(string src, string dst, int levels, int scale)
    {
        int f = 1 << levels;
        long before = 0;
        int images = 0;
        bool costume = string.Equals(Path.GetFileName(Path.GetDirectoryName(dst)), "costumes", StringComparison.OrdinalIgnoreCase);
        var offsets = costume ? CostumeCelMods.ReadOffsets(dst, null) : null;

        // The pack's images, halved.
        string packFile = Path.Combine(src, ModPack.FileName);
        if (File.Exists(packFile))
        {
            var old = ModPack.Open(packFile);
            before += new FileInfo(packFile).Length;
            var sheets = old.Sheets.Select(sh => sh.Scale % f == 0 ? sh with { Scale = sh.Scale / f } : sh).ToList();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var first = old.Entries.Select(e => names.Add(e.Name)).ToArray();
            var items = new ModPack.Item[old.Entries.Count];
            Parallel.For(0, items.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, i =>
            {
                var e = old.Entries[i];
                if (e.Scale % f != 0)
                {
                    // Not at a scale this halves to a whole one (a picture of its own scale): kept as it is.
                    items[i] = new ModPack.Item(Copy(e, e.Width, e.Height, e.Scale, e.Opaque, first[i]), ModPack.StoredPixels(e), first[i] ? ModPack.StoredSmall(e) : null);
                    return;
                }
                var argb = ModPack.Pixels(e);
                if (e.TidyOnRead) ModSheets.TidyAlpha(argb);
                var (halved, w, h) = Halved(argb, e.Width, e.Height, levels);
                items[i] = Make(Copy(e, w, h, e.Scale / f, false, first[i]), halved, tidy: e.FromSheet, first[i], costume, offsets);
            });
            WritePack(Path.Combine(dst, ModPack.FileName), sheets, [.. items]);
            images += items.Length;
        }

        // Its own PNGs and sheets, halved as files, then packed with the rest.
        bool loose = false;
        foreach (string file in Directory.EnumerateFiles(src, "*.png").Order(StringComparer.Ordinal))
        {
            string layoutFile = SpriteSheet.LayoutOf(file);
            var png = ModSheets.Decoder?.Invoke(file) ?? PngReader.Load(file);
            before += new FileInfo(file).Length;
            var argb = png.ToArgb();
            bool sheet = File.Exists(layoutFile);
            if (sheet)
            {
                File.Copy(layoutFile, Path.Combine(dst, Path.GetFileName(layoutFile)));
                before += new FileInfo(layoutFile).Length;
                ModSheets.TidyAlpha(argb);
                // A sheet at a scale this doesn't halve to a whole one is kept as it is.
                if (png.Width / SpriteSheet.ReadLayout(layoutFile).Width % f != 0)
                {
                    File.Copy(file, Path.Combine(dst, Path.GetFileName(file)));
                    loose = true;
                    continue;
                }
            }
            var (halved, w, h) = Halved(argb, png.Width, png.Height, levels);
            WritePng(Path.Combine(dst, Path.GetFileName(file)), halved, w, h);
            loose = true;
        }
        if (!loose) return new Result(1, images, before, File.Exists(Path.Combine(dst, ModPack.FileName)) ? new FileInfo(Path.Combine(dst, ModPack.FileName)).Length : 0, []);
        var packed = Pack(dst, scale);
        return new Result(1, packed.Images, before, packed.BytesAfter, packed.Problems);

        static ModPack.Entry Copy(ModPack.Entry e, int width, int height, int entryScale, bool opaque, bool isFirst) => new()
        {
            Name = e.Name, Sheet = e.Sheet, X = e.X, Y = e.Y, W = e.W, H = e.H, Scale = entryScale, Width = width, Height = height,
            Opaque = opaque,
            SmallVersion = isFirst && entryScale == e.Scale ? e.SmallVersion : 0, SmallScale = isFirst && entryScale == e.Scale ? e.SmallScale : 0,
            SmallOverGame = e.SmallOverGame,
        };
    }

    /// <summary>
    /// <paramref name="argb"/> halved <paramref name="levels"/> times (<see cref="Halving.Halve"/>). An overlay's erasing
    /// pixels (alpha 1) are taken out first, so they aren't averaged in as a faint colour, and put back where they were at
    /// least half of the pixels halved together.
    /// </summary>
    internal static (uint[] Argb, int Width, int Height) Halved(uint[] argb, int width, int height, int levels)
    {
        for (int level = 0; level < levels && (width > 1 || height > 1); level++)
        {
            int tw = (width + 1) / 2, th = (height + 1) / 2;
            var erased = ModOverlay.TakeErased(argb);
            var to = new uint[tw * th];
            Halving.Halve(argb, width, height, to);
            if (erased != null)
                for (int y = 0; y < th; y++)
                {
                    int r0 = 2 * y * width, r1 = Math.Min(2 * y + 1, height - 1) * width;
                    for (int x = 0; x < tw; x++)
                    {
                        int x0 = 2 * x, x1 = Math.Min(x0 + 1, width - 1);
                        int n = (erased[r0 + x0] ? 1 : 0) + (erased[r0 + x1] ? 1 : 0) + (erased[r1 + x0] ? 1 : 0) + (erased[r1 + x1] ? 1 : 0);
                        if (n >= 2) to[y * tw + x] = 0x01000000u;
                    }
                }
            (argb, width, height) = (to, tw, th);
        }
        return (argb, width, height);
    }
}
