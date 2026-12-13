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
    /// see-through pixels doesn't bleed in), its game-pixel cel the one its full-size pixels work out to (so the copy reads
    /// in game pixels as the original does), and packed (version 2); the rest of the mod copied as it is, and its mod.json
    /// given the new scale and name, turned on. The source is only read.
    /// A smaller copy for smaller screens: a 2× copy of a 4× mod is a quarter of its pixels, so it unpacks four times faster.
    /// An overlay's erasing pixels stay erasing where they were at least half of the pixels halved together.
    /// </summary>
    public static Result RescaleMod(string source, string dest, int scale, string name,
        IProgress<(int Done, int Total)> progress = null, CancellationToken token = default, SeeThroughBlack check = null)
    {
        var json = GameMods.ReadForEdit(Path.Combine(source, "mod.json"));
        int from = json["scale"] is { } s && s.GetValueKind() == System.Text.Json.JsonValueKind.Number ? (int)s : 1;
        if (!LowerScales(from).Contains(scale))
            throw new ArgumentException($"a mod at ×{from} can't be copied at ×{scale}: " +
                                        (LowerScales(from) is { Count: > 0 } ok ? $"only at ×{string.Join(", ×", ok)}" : "it has no lower scale to halve to"));
        if (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any())
            throw new IOException($"{dest} isn't empty: the copy goes into a new folder");
        if (SameFolder(dest, source))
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
            dir => RescaleFolder(Path.Combine(source, Path.GetRelativePath(dest, dir)), dir, levels, from, check), progress, token);
    }

    /// <summary>
    /// Whether <paramref name="dest"/> holds a copy at <paramref name="scale"/> that <see cref="RebuildCopy"/> can make again:
    /// a mod (its mod.json read) at that scale, not <paramref name="source"/> itself.
    /// </summary>
    public static bool IsCopyAt(string source, string dest, int scale)
    {
        if (!File.Exists(Path.Combine(dest, "mod.json")) || SameFolder(source, dest)) return false;
        try
        {
            var json = GameMods.ReadForEdit(Path.Combine(dest, "mod.json"));
            return json["scale"] is { } s && s.GetValueKind() == System.Text.Json.JsonValueKind.Number && (int)s == scale;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException or FormatException) { return false; }
    }

    /// <summary>
    /// Makes the copy at <paramref name="dest"/> (<see cref="IsCopyAt"/>) again from <paramref name="source"/>, as
    /// <see cref="RescaleMod"/> makes one (a copy made by an older MMUCS, or before the source changed), called
    /// <paramref name="name"/> and on or off as the copy was. Made beside it in a hidden folder (left out of the mods list)
    /// and put in its place only once it's whole: cancelled or failed, the copy is as it was.
    /// </summary>
    public static Result RebuildCopy(string source, string dest, int scale, string name,
        IProgress<(int Done, int Total)> progress = null, CancellationToken token = default, SeeThroughBlack check = null)
    {
        if (!IsCopyAt(source, dest, scale)) throw new IOException($"{dest} isn't a copy at ×{scale} to make again");
        bool enabled = GameMods.ReadForEdit(Path.Combine(dest, "mod.json"))["enabled"] is not { } e ||
                       e.GetValueKind() != System.Text.Json.JsonValueKind.False;
        string full = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar), parent = Path.GetDirectoryName(full)!, folder = Path.GetFileName(full);
        string fresh = Path.Combine(parent, $".{folder}.rebuild"), old = Path.Combine(parent, $".{folder}.old");
        foreach (string left in new[] { fresh, old }) // a rebuild that was stopped part way (the app closed)
            if (Directory.Exists(left)) Directory.Delete(left, recursive: true);
        Result result;
        try
        {
            result = RescaleMod(source, fresh, scale, name, progress, token, check);
            if (!enabled)
            {
                var json = GameMods.ReadForEdit(Path.Combine(fresh, "mod.json"));
                json["enabled"] = false;
                GameMods.WriteEdited(Path.Combine(fresh, "mod.json"), json);
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(full, old);
        }
        catch
        {
            try { if (Directory.Exists(fresh)) Directory.Delete(fresh, recursive: true); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw;
        }
        try { Directory.Move(fresh, full); }
        catch
        {
            Directory.Move(old, full); // the copy as it was
            throw;
        }
        try { Directory.Delete(old, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // a file still open: hidden, gone next rebuild
        return result;
    }

    private static bool SameFolder(string a, string b) =>
        Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar).Equals(Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);

    /// <summary>A folder's picture: its pack, a PNG, or a sheet's layout (what <see cref="Pack"/> takes in).</summary>
    private static bool IsPicture(string file)
    {
        string fileName = Path.GetFileName(file);
        return fileName.Equals(ModPack.FileName, StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(SpriteSheet.LayoutExtension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The pictures of <paramref name="src"/> (a mod at <paramref name="modScale"/>) halved <paramref name="levels"/> times into
    /// a new pack in <paramref name="dst"/> (whose other files are there already), in <see cref="Pack"/>'s order so the same
    /// image wins: its own PNGs, then its sheets', then what its pack has that those don't replace. A hi-res cel keeps the
    /// game-pixel cel its full-size pixels work out to (game pixels don't change with the scale): worked out again from
    /// halved pixels, an opaque outline softened at a silhouette's edge read as the export's shadow (dark and part
    /// see-through), so outline blocks turned into shadow or see-through and dark pixels left the colours' average
    /// (costume 154's hands came out another colour). A folder whose sheets have problems is left out of the copy. A costume
    /// pack older than version 3 is checked with <paramref name="check"/> as packing checks it (<see cref="Pack"/>): made
    /// from the export that made black see-through, it's left out of the copy (to be upscaled again); without a check the
    /// copy's pack is version 2, unchecked as its source is.
    /// </summary>
    private static Result RescaleFolder(string src, string dst, int levels, int modScale, SeeThroughBlack check)
    {
        int version = ModPack.Version;
        var removed = new List<string>();
        int f = 1 << levels;
        var sheetProblems = ModSheets.In(src).Problems;
        if (sheetProblems.Count > 0) return new Result(0, 0, 0, 0, [.. sheetProblems.Select(p => $"{p} (its pictures weren't copied)")]);
        long before = 0;
        bool costume = string.Equals(Path.GetFileName(Path.GetDirectoryName(dst)), "costumes", StringComparison.OrdinalIgnoreCase);
        var offsets = costume ? CostumeCelMods.ReadOffsets(dst, null) : null;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sheets = new List<ModPack.Sheet>();
        var items = new List<ModPack.Item>();

        // An image at its own scale, halved; one at a scale this doesn't halve to a whole one is packed as it is.
        ModPack.Item Halve(ModPack.Entry entry, uint[] argb, bool tidy, bool first)
        {
            if (entry.Scale % f != 0) return Make(entry, argb, tidy, first, costume, offsets);
            var (halved, w, h) = Halved((uint[])argb.Clone(), entry.Width, entry.Height, levels);
            var copy = new ModPack.Entry
            {
                Name = entry.Name, Sheet = entry.Sheet, X = entry.X, Y = entry.Y, W = entry.W, H = entry.H, Scale = entry.Scale / f,
                Width = w, Height = h,
            };
            return Make(copy, halved, tidy, first, costume, offsets, (argb, entry.Width, entry.Height, entry.Scale));
        }

        var layouts = Directory.EnumerateFiles(src, "*" + SpriteSheet.LayoutExtension).Order(StringComparer.Ordinal).ToList();
        var pictures = layouts.Select(l => l[..^SpriteSheet.LayoutExtension.Length] + ".png").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = Directory.EnumerateFiles(src, "*.png").Where(p => !pictures.Contains(p)).Order(StringComparer.Ordinal).ToList();
        var looseFirst = loose.Select(p => names.Add(Path.GetFileName(p))).ToArray();
        var looseItems = new ModPack.Item[loose.Count];
        Parallel.For(0, loose.Count, parallel, i =>
        {
            var png = PngReader.Load(loose[i]);
            int w = png.Width, h = png.Height;
            looseItems[i] = Halve(new ModPack.Entry
            {
                Name = Path.GetFileName(loose[i]), Scale = modScale, W = (w + modScale - 1) / modScale, H = (h + modScale - 1) / modScale, Width = w, Height = h,
            }, png.ToArgb(), tidy: false, looseFirst[i]);
        });
        items.AddRange(looseItems);
        before += loose.Sum(p => new FileInfo(p).Length);

        foreach (string layoutFile in layouts)
        {
            string picture = layoutFile[..^SpriteSheet.LayoutExtension.Length] + ".png";
            var layout = SpriteSheet.ReadLayout(layoutFile);
            var png = ModSheets.Decoder?.Invoke(picture) ?? PngReader.Load(picture);
            var argb = png.ToArgb();
            int s = png.Width / layout.Width;
            before += new FileInfo(picture).Length + new FileInfo(layoutFile).Length;
            int index = sheets.Count;
            sheets.Add(new ModPack.Sheet(Path.GetFileName(picture), File.ReadAllText(layoutFile), s % f == 0 ? s / f : s));
            var frameNames = layout.Frames.Select(r => r.File.Replace('\\', '/')).Select(n => n[(n.LastIndexOf('/') + 1)..]).ToArray();
            var frameFirst = frameNames.Select(n => names.Add(n)).ToArray();
            var sheetItems = new ModPack.Item[layout.Frames.Count];
            Parallel.For(0, layout.Frames.Count, parallel, i =>
            {
                var r = layout.Frames[i];
                int w = r.W * s, h = r.H * s;
                var cut = new uint[w * h];
                for (int y = 0; y < h; y++) Array.Copy(argb, (r.Y * s + y) * png.Width + r.X * s, cut, y * w, w);
                ModSheets.TidyAlpha(cut);
                sheetItems[i] = Halve(new ModPack.Entry { Name = frameNames[i], Sheet = index, X = r.X, Y = r.Y, W = r.W, H = r.H, Scale = s, Width = w, Height = h }, cut, tidy: true, frameFirst[i]);
            });
            items.AddRange(sheetItems);
        }

        string packFile = Path.Combine(src, ModPack.FileName);
        var source = File.Exists(packFile) ? ModPack.Open(packFile) : null;
        if (source != null && costume && !source.BlackChecked)
        {
            if (check == null) version = 2;
            else if (check.Check(src, source) is { MadeSeeThrough: true } found)
            {
                removed.Add($"made from the export that made black see-through ({found.Gaps:N0} of its {found.Black:N0} black game pixels see-through): not copied, upscale it again");
                before += new FileInfo(packFile).Length;
                source = null;
            }
        }
        if (source != null)
        {
            var old = source;
            before += new FileInfo(packFile).Length;
            var sheetMap = new Dictionary<int, int>();
            for (int i = 0; i < old.Sheets.Count; i++)
                if (!sheets.Any(sh => sh.Picture.Equals(old.Sheets[i].Picture, StringComparison.OrdinalIgnoreCase)))
                {
                    sheetMap[i] = sheets.Count;
                    var sh = old.Sheets[i];
                    sheets.Add(sh.Scale % f == 0 ? sh with { Scale = sh.Scale / f } : sh);
                }
            var kept = new List<(ModPack.Entry Old, int Sheet, bool First)>();
            foreach (var e in old.Entries)
            {
                int sheet = -1;
                if (e.FromSheet && !sheetMap.TryGetValue(e.Sheet, out sheet)) continue;
                if (!e.FromSheet && loose.Any(p => Path.GetFileName(p).Equals(e.Name, StringComparison.OrdinalIgnoreCase))) continue;
                kept.Add((e, sheet, names.Add(e.Name)));
            }
            var keptItems = new ModPack.Item[kept.Count];
            Parallel.For(0, kept.Count, parallel, i =>
            {
                var (e, sheet, first) = kept[i];
                var argb = ModPack.Pixels(e);
                if (e.TidyOnRead) ModSheets.TidyAlpha(argb);
                keptItems[i] = Halve(new ModPack.Entry
                {
                    Name = e.Name, Sheet = sheet, X = e.X, Y = e.Y, W = e.W, H = e.H, Scale = e.Scale, Width = e.Width, Height = e.Height,
                }, argb, tidy: e.FromSheet, first);
            });
            items.AddRange(keptItems);
        }

        if (items.Count == 0) return new Result(1, 0, before, 0, [], removed);
        string dstPack = Path.Combine(dst, ModPack.FileName);
        WritePack(dstPack, sheets, items, version);
        return new Result(1, names.Count, before, new FileInfo(dstPack).Length, [], removed);
    }

    /// <summary>
    /// <paramref name="argb"/> halved <paramref name="levels"/> times (<see cref="Halving.Halve"/>). An overlay's erasing
    /// pixels (alpha 1) are taken out first, so they aren't averaged in as a faint colour, and put back where they were at
    /// least half of the pixels halved together.
    /// </summary>
    public static (uint[] Argb, int Width, int Height) Halved(uint[] argb, int width, int height, int levels)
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
