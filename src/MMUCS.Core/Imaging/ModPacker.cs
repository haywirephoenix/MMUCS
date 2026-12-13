using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging;

/// <summary>
/// Packs a mod's images (<see cref="ModPack"/>), and unpacks them again: each costume folder and each room's objects folder
/// of the mod becomes one <see cref="ModPack.FileName"/> in place of its PNGs, sheets and their layouts (meta.json files
/// stay). Unpacking writes them back: the same pixels, but not the same bytes (a sheet's PNG is encoded again, and what
/// lay between its images, the bleed round each, comes back see-through). A file put in a packed folder comes before the
/// pack's own; packing the folder again takes it in.
/// </summary>
public static partial class ModPacker
{
    /// <summary>A PNG encoder faster or smaller than <see cref="PngWriter"/> (the desktop gives Skia's): 0xAARRGGBB pixels to a file; null when it can't.</summary>
    public static Func<uint[], int, int, byte[]> Encoder { get; set; }

    /// <summary>
    /// What packing or unpacking a mod did: folders done, images, bytes before and after, and what was left as it was; and
    /// what of an older pack was taken out or left out of a copy, made from an export before one of its fixes
    /// (<see cref="ExportFixes"/>): a costume folder with what was found ("29,837 of 31,242 black game pixels see-through"),
    /// an object image with its palettes ("062_stans-crypt-desk-anim-object_f0.png: made in palette 0, shown in 1").
    /// </summary>
    public sealed record Result(int Folders, int Images, long BytesBefore, long BytesAfter, IReadOnlyList<string> Problems, IReadOnlyList<string> Removed = null)
    {
        public IReadOnlyList<string> Removed { get; init; } = Removed ?? [];
    }

    /// <summary>
    /// The folders of <paramref name="modFolder"/> that hold images to pack: its rooms' own folders that have a background
    /// (a hi-res one unpacks some four times faster than its PNG decodes: a wide room's, 8384×1920, took 360 ms), and their
    /// objects folders and costume folders.
    /// </summary>
    public static List<string> Folders(string modFolder)
    {
        var dirs = new List<string>();
        string rooms = Path.Combine(modFolder, "rooms");
        if (!Directory.Exists(rooms)) return dirs;
        foreach (string room in Directory.EnumerateDirectories(rooms).Order(StringComparer.Ordinal))
        {
            if (File.Exists(Path.Combine(room, BackgroundFile)) || File.Exists(Path.Combine(room, ModPack.FileName))) dirs.Add(room);
            string objects = Path.Combine(room, "objects"), costumes = Path.Combine(room, "costumes");
            if (Directory.Exists(objects)) dirs.Add(objects);
            if (Directory.Exists(costumes)) dirs.AddRange(Directory.EnumerateDirectories(costumes).Order(StringComparer.Ordinal));
        }
        return dirs;
    }

    /// <summary>A room's background in a mod, in the room's own folder.</summary>
    public const string BackgroundFile = "background.png";

    /// <summary>
    /// Whether <paramref name="modFolder"/> has packed folders, how many have images not packed (PNGs), how many packs
    /// were made before packing cleaned the pixels (<see cref="Clean"/>), which packing again makes smaller, and, with
    /// <paramref name="fixes"/>, how many costume or objects packs are older than an export fix they may need
    /// (<see cref="NeedsCheck"/>), which packing again checks.
    /// </summary>
    public static (int Packed, int Loose, int Uncleaned, int Unchecked) State(string modFolder, ExportFixes fixes = null)
    {
        int packed = 0, loose = 0, uncleaned = 0, unchecked_ = 0;
        foreach (string dir in Folders(modFolder))
        {
            if (File.Exists(Path.Combine(dir, ModPack.FileName)))
            {
                packed++;
                if (!IsCleaned(dir)) uncleaned++;
                if (NeedsCheck(dir, fixes)) unchecked_++;
            }
            if (Directory.EnumerateFiles(dir, "*.png").Any()) loose++;
        }
        return (packed, loose, uncleaned, unchecked_);
    }

    /// <summary>Whether <paramref name="dir"/> is a costume folder (rooms/&lt;room&gt;/costumes/akos_…).</summary>
    private static bool IsCostumeFolder(string dir) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar))), "costumes", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="dir"/> is a room's objects folder (rooms/&lt;room&gt;/objects).</summary>
    private static bool IsObjectsFolder(string dir) =>
        string.Equals(Path.GetFileName(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar)), "objects", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="dir"/>'s pack may have been made from an export before one of its fixes
    /// (<see cref="ExportFixes"/>): a costume pack older than version 3 whose costume draws black (<see cref="SeeThroughBlack"/>),
    /// or an objects pack older than version 4 whose room has an object the old export drew in another palette
    /// (<see cref="ObjectPalettes"/>). Without <paramref name="fixes"/> (no game to tell by) never: packing can't check it.
    /// </summary>
    public static bool NeedsCheck(string dir, ExportFixes fixes)
    {
        if (fixes == null || !File.Exists(Path.Combine(dir, ModPack.FileName))) return false;
        bool costume = IsCostumeFolder(dir), objects = IsObjectsFolder(dir);
        if (!costume && !objects) return false;
        try
        {
            var pack = ModPack.Open(Path.Combine(dir, ModPack.FileName));
            return costume ? !pack.BlackChecked && fixes.Black.DrawsBlack(dir) : !pack.PalettesChecked && fixes.Palettes.Affects(dir);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// What the check of a folder's older pack found (<see cref="Reviewed"/>): whether a check applied (so the pack is
    /// written again at <see cref="Version"/> even with nothing new), whether all of it goes, the images that go, a line
    /// for each, and the version to write.
    /// </summary>
    private sealed record Review(bool Applies, bool DropAll, HashSet<string> Drop, List<string> Removed, int Version)
    {
        public bool Drops(string name) => DropAll || Drop.Contains(name);
    }

    /// <summary>
    /// Checks <paramref name="old"/>, <paramref name="dir"/>'s pack, with <paramref name="fixes"/>: a costume pack older
    /// than version 3 made with see-through black goes whole; an objects pack older than version 4 loses the images made
    /// in the wrong palette. Without fixes an older pack stays at the version it can claim (2 for a costume pack, 3 for an
    /// objects pack), so it's still checked later.
    /// </summary>
    private static Review Reviewed(string dir, ModPack old, ExportFixes fixes)
    {
        var none = new Review(false, false, [], [], ModPack.Version);
        if (old == null) return none;
        if (IsCostumeFolder(dir) && !old.BlackChecked)
        {
            if (fixes == null) return none with { Version = 2 };
            if (fixes.Black.Check(dir, old) is not { } found) return none;
            return found.MadeSeeThrough
                ? new Review(true, true, [], [$"{found.Gaps:N0} of {found.Black:N0} black game pixels see-through"], ModPack.Version)
                : none with { Applies = true };
        }
        if (IsObjectsFolder(dir) && !old.PalettesChecked)
        {
            if (fixes == null) return none with { Version = 3 };
            if (fixes.Palettes.Check(dir, old) is not { } wrong) return none;
            return new Review(true, false, [.. wrong.Select(w => w.Name)],
                [.. wrong.Select(w => $"{w.Name}: made in palette {w.MadeIn}, shown in {w.Shown}")], ModPack.Version);
        }
        return none;
    }

    /// <summary>Whether <paramref name="dir"/>'s pack was cleaned as it was packed (one that won't read counts as cleaned: there's nothing to do to it).</summary>
    private static bool IsCleaned(string dir)
    {
        try { return ModPack.Open(Path.Combine(dir, ModPack.FileName)).Cleaned; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Cleans pixels to pack, changing nothing the game shows, so they compress better (an upscaled actors mod's packs came
    /// out 45% smaller): with <paramref name="tidy"/> (a sheet's image, whose alpha is tidied as it's read anyway) their alpha tidied
    /// (<see cref="ModSheets.TidyAlpha(Span{uint})"/>: an upscaler leaves most "opaque" pixels at 254), then every see-through
    /// pixel made 0, so the colour an upscaler leaves under alpha 0 (three quarters of a cel sheet) isn't kept. Nothing
    /// reads a see-through pixel's colour: the images are drawn unpremultiplied (premultiplied as they're drawn), and the
    /// game-pixel cel, the quantizers and the shadow all go by alpha 0 alone. An overlay's erasing pixels (alpha 1) are
    /// kept as they are. Returns whether any pixel changed.
    /// </summary>
    public static bool Clean(Span<uint> argb, bool tidy)
    {
        bool changed = false;
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i], a = c >> 24;
            if (tidy)
            {
                if (a is > 0 and <= ModSheets.AlphaFloor) a = 0;
                else if (a is >= ModSheets.AlphaCeiling and < 255) { argb[i] = c | 0xFF000000; changed = true; continue; }
            }
            if (a == 0 && c != 0) { argb[i] = 0; changed = true; }
        }
        return changed;
    }

    /// <summary>Packs every folder of <paramref name="mod"/> (<see cref="Folders"/>) with images not packed or an uncleaned pack, several at once.</summary>
    public static Result PackMod(GameMods.Mod mod, IProgress<(int Done, int Total)> progress = null, CancellationToken token = default, ExportFixes fixes = null) =>
        PackMod(mod.Folder, mod.Scale, progress, token, fixes);

    /// <summary>
    /// Packs every folder of the mod at <paramref name="modFolder"/> (its scale <paramref name="scale"/>) with images not
    /// packed, a pack made before packing cleaned the pixels, or, with <paramref name="fixes"/>, a costume or objects pack to
    /// check for an export fix (<see cref="NeedsCheck"/>), several at once.
    /// </summary>
    public static Result PackMod(string modFolder, int scale, IProgress<(int Done, int Total)> progress = null, CancellationToken token = default,
        ExportFixes fixes = null) =>
        Each(modFolder, Folders(modFolder).Where(d => Directory.EnumerateFiles(d, "*.png").Any() ||
            File.Exists(Path.Combine(d, ModPack.FileName)) && (!IsCleaned(d) || NeedsCheck(d, fixes))).ToList(), dir => Pack(dir, scale, fixes), progress, token);

    /// <summary>Unpacks every packed folder of <paramref name="modFolder"/>, several at once.</summary>
    public static Result UnpackMod(string modFolder, IProgress<(int Done, int Total)> progress = null, CancellationToken token = default) =>
        Each(modFolder, Folders(modFolder).Where(d => File.Exists(Path.Combine(d, ModPack.FileName))).ToList(), Unpack, progress, token);

    private static Result Each(string modFolder, List<string> dirs, Func<string, Result> one, IProgress<(int, int)> progress, CancellationToken token)
    {
        int folders = 0, images = 0, done = 0;
        long before = 0, after = 0;
        var problems = new List<string>();
        var removed = new List<string>();
        progress?.Report((0, dirs.Count));
        Parallel.ForEach(dirs, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) }, dir =>
        {
            Result r;
            try { r = one(dir); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                r = new Result(0, 0, 0, 0, [ex.Message]);
            }
            lock (problems)
            {
                folders += r.Folders;
                images += r.Images;
                before += r.BytesBefore;
                after += r.BytesAfter;
                string where = Path.GetRelativePath(modFolder, dir).Replace('\\', '/');
                problems.AddRange(r.Problems.Select(p => $"{where}: {p}"));
                removed.AddRange(r.Removed.Select(p => $"{where}: {p}"));
            }
            progress?.Report((Interlocked.Increment(ref done), dirs.Count));
        });
        problems.Sort(StringComparer.Ordinal);
        removed.Sort(StringComparer.Ordinal);
        return new Result(folders, images, before, after, problems, removed);
    }

    /// <summary>
    /// Packs the images of the folder <paramref name="dir"/> (with what its pack already has) into its pack, and takes the
    /// files packed away once the pack reads back the same. <paramref name="modScale"/> is the mod's scale, a lone PNG's.
    /// A folder whose sheets have problems is left as it is. The pixels are cleaned as they're packed (<see cref="Clean"/>),
    /// and so are an older pack's, so packing a folder with only a version 1 pack in it makes the pack smaller.
    /// An older costume or objects pack is checked with <paramref name="fixes"/> (<see cref="ExportFixes"/>): what was made
    /// from an export before one of its fixes is taken out (a costume's whole pack, an object's images; the folder's new
    /// files are packed), to be upscaled again; the rest is kept. Without fixes the pack keeps a version that says so.
    /// </summary>
    public static Result Pack(string dir, int modScale, ExportFixes fixes = null)
    {
        modScale = Math.Max(1, modScale);
        var problems = new List<string>();
        string packFile = Path.Combine(dir, ModPack.FileName);
        var old = File.Exists(packFile) ? ModPack.Open(packFile) : null;
        bool costume = IsCostumeFolder(dir);
        var review = Reviewed(dir, old, fixes);
        // Everything of the old pack's taken out: nothing of it to keep.
        bool takeOut = old != null && old.Entries.All(e => review.Drops(e.Name));

        // The sheets, as the game reads them: a folder with a broken one is left for its author to see to.
        var layouts = Directory.EnumerateFiles(dir, "*" + SpriteSheet.LayoutExtension).Order(StringComparer.Ordinal).ToList();
        var sheetFrames = ModSheets.In(dir);
        if (sheetFrames.Problems.Count > 0) return new Result(0, 0, 0, 0, [.. sheetFrames.Problems.Select(p => $"{p} (not packed)")]);
        var pictures = layouts.Select(l => l[..^SpriteSheet.LayoutExtension.Length] + ".png").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = Directory.EnumerateFiles(dir, "*.png").Where(f => !pictures.Contains(f)).Order(StringComparer.Ordinal).ToList();
        if (loose.Count == 0 && layouts.Count == 0)
        {
            if (takeOut && review.Removed.Count > 0)
            {
                long size = new FileInfo(packFile).Length;
                File.Delete(packFile);
                return new Result(1, 0, size, 0, [], review.Removed);
            }
            // Nothing new, and the pack as it should be (cleaned; checked, or nothing to check it by).
            if (old is not { Cleaned: false } && !review.Applies) return new Result(0, 0, 0, 0, []);
        }

        var offsets = costume ? CostumeCelMods.ReadOffsets(dir, null) : null;
        var sheets = new List<ModPack.Sheet>();
        var items = new List<ModPack.Item>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // the names that come first (a game-pixel cel is worked out for those)
        long before = 0;

        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

        // Lone PNGs first: they come before a sheet's image of the same name, as in the folder.
        var looseFirst = loose.Select(f => names.Add(Path.GetFileName(f))).ToArray();
        var looseItems = new ModPack.Item[loose.Count];
        Parallel.For(0, loose.Count, parallel, i =>
        {
            var png = PngReader.Load(loose[i]);
            int w = png.Width, h = png.Height;
            looseItems[i] = Make(new ModPack.Entry
            {
                Name = Path.GetFileName(loose[i]), Scale = modScale, W = (w + modScale - 1) / modScale, H = (h + modScale - 1) / modScale, Width = w, Height = h,
            }, png.ToArgb(), tidy: false, looseFirst[i], costume, offsets);
        });
        items.AddRange(looseItems);
        before += loose.Sum(f => new FileInfo(f).Length);

        // Then the sheets, each image cut from its picture as it was (its alpha tidied as it's read).
        foreach (string layoutFile in layouts)
        {
            string picture = layoutFile[..^SpriteSheet.LayoutExtension.Length] + ".png";
            var layout = SpriteSheet.ReadLayout(layoutFile);
            var png = ModSheets.Decoder?.Invoke(picture) ?? PngReader.Load(picture);
            var argb = png.ToArgb();
            int s = png.Width / layout.Width;
            before += new FileInfo(picture).Length + new FileInfo(layoutFile).Length;
            int index = sheets.Count;
            sheets.Add(new ModPack.Sheet(Path.GetFileName(picture), File.ReadAllText(layoutFile), s));
            var frameNames = layout.Frames.Select(r => r.File.Replace('\\', '/')).Select(n => n[(n.LastIndexOf('/') + 1)..]).ToArray();
            var frameFirst = frameNames.Select(n => names.Add(n)).ToArray();
            var sheetItems = new ModPack.Item[layout.Frames.Count];
            Parallel.For(0, layout.Frames.Count, parallel, i =>
            {
                var r = layout.Frames[i];
                int w = r.W * s, h = r.H * s;
                var cut = new uint[w * h];
                for (int y = 0; y < h; y++) Array.Copy(argb, (r.Y * s + y) * png.Width + r.X * s, cut, y * w, w);
                sheetItems[i] = Make(new ModPack.Entry { Name = frameNames[i], Sheet = index, X = r.X, Y = r.Y, W = r.W, H = r.H, Scale = s, Width = w, Height = h }, cut, tidy: true, frameFirst[i], costume, offsets);
            });
            items.AddRange(sheetItems);
        }

        // Then what the pack had that the folder hasn't now: a lone image not there again, a sheet not unpacked. An older
        // pack's pixels are cleaned on the way (its game-pixel cels stay: they come out the same from cleaned pixels).
        if (old != null && takeOut) before += new FileInfo(packFile).Length;
        if (old != null && !takeOut)
        {
            before += new FileInfo(packFile).Length;
            var sheetMap = KeptSheets(old, review, sheets);
            var kept = new List<(ModPack.Entry Old, int Sheet, bool First)>();
            foreach (var e in old.Entries)
            {
                int sheet = -1;
                if (review.Drops(e.Name)) continue;
                if (e.FromSheet && !sheetMap.TryGetValue(e.Sheet, out sheet)) continue;
                if (!e.FromSheet && loose.Any(f => Path.GetFileName(f).Equals(e.Name, StringComparison.OrdinalIgnoreCase))) continue;
                kept.Add((e, sheet, names.Add(e.Name)));
            }
            // Many at once: packing cleaned pixels again (LZ4 HC) is the slow part.
            var keptItems = new ModPack.Item[kept.Count];
            Parallel.For(0, kept.Count, parallel, i =>
            {
                var (e, sheet, first) = kept[i];
                var stored = ModPack.StoredPixels(e);
                bool opaque = e.Opaque;
                if (!old.Cleaned)
                {
                    var argb = ModPack.Pixels(e);
                    bool changed = Clean(argb, e.FromSheet);
                    opaque = ModPack.IsOpaque(argb);
                    if (changed || opaque)
                    {
                        stored = ModPack.PackPixels(argb, opaque);
                        if (!ModPack.UnpacksTo(stored, argb, opaque)) throw new InvalidDataException($"{e.Name} didn't come back the same from LZ4");
                    }
                }
                var copy = new ModPack.Entry
                {
                    Name = e.Name, Sheet = sheet, X = e.X, Y = e.Y, W = e.W, H = e.H, Scale = e.Scale, Width = e.Width, Height = e.Height,
                    SmallVersion = first ? e.SmallVersion : 0, SmallScale = first ? e.SmallScale : 0, SmallOverGame = e.SmallOverGame,
                    Opaque = opaque,
                };
                keptItems[i] = new ModPack.Item(copy, stored, first ? ModPack.StoredSmall(e) : null);
            });
            items.AddRange(keptItems);
        }

        // Written beside, read back, then put in place: the files go only once the pack is known good.
        WritePack(packFile, sheets, items, review.Version);
        foreach (string file in loose) File.Delete(file);
        foreach (string layoutFile in layouts)
        {
            File.Delete(layoutFile[..^SpriteSheet.LayoutExtension.Length] + ".png");
            File.Delete(layoutFile);
        }
        return new Result(1, names.Count, before, new FileInfo(packFile).Length, problems, review.Removed);
    }

    /// <summary>
    /// The sheets of <paramref name="old"/> kept, added to <paramref name="sheets"/> (those the folder has again by name
    /// aren't): by old index, their index there. A sheet whose images the review takes out loses their frames from its
    /// layout (so unpacking doesn't draw them see-through over the game's), and one left with none isn't kept.
    /// </summary>
    private static Dictionary<int, int> KeptSheets(ModPack old, Review review, List<ModPack.Sheet> sheets, Func<ModPack.Sheet, ModPack.Sheet> change = null)
    {
        var sheetMap = new Dictionary<int, int>();
        for (int i = 0; i < old.Sheets.Count; i++)
        {
            if (sheets.Any(sh => sh.Picture.Equals(old.Sheets[i].Picture, StringComparison.OrdinalIgnoreCase))) continue;
            var ofSheet = old.Entries.Where(e => e.Sheet == i).ToList();
            if (ofSheet.Count > 0 && ofSheet.All(e => review.Drops(e.Name))) continue;
            var sheet = old.Sheets[i];
            var dropped = ofSheet.Where(e => review.Drops(e.Name)).Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (dropped.Count > 0) sheet = sheet with { Layout = SpriteSheet.WithoutFrames(sheet.Layout, dropped) };
            sheetMap[i] = sheets.Count;
            sheets.Add(change == null ? sheet : change(sheet));
        }
        return sheetMap;
    }

    /// <summary>
    /// An image packed: its pixels cleaned (<see cref="Clean"/>), compressed and checked to come back the same, and, for a
    /// hi-res cel of a <paramref name="costume"/> folder that comes <paramref name="first"/> by its name, what
    /// CostumeCelMods.Read works out from its pixels (its game-pixel cel), worked out once here, drawn over the game's where
    /// <paramref name="offsets"/> say so; from <paramref name="smallFrom"/> instead when it's given (the same image at a higher
    /// scale, for a copy at a lower one: <see cref="RescaleMod"/>). Many at once: it's the slow part.
    /// </summary>
    private static ModPack.Item Make(ModPack.Entry entry, uint[] raw, bool tidy, bool first, bool costume,
        Dictionary<string, (int? X, int? Y, bool OverGame)> offsets, (uint[] Argb, int Width, int Height, int Scale) smallFrom = default)
    {
        Clean(raw, tidy);
        byte[] small = null;
        int smallScale = 0;
        bool over = false;
        if (first && costume && entry.Scale > 1 && entry.Name.StartsWith("cel_", StringComparison.OrdinalIgnoreCase))
        {
            var (argb, w, h, s) = smallFrom.Argb == null ? ((uint[])raw.Clone(), entry.Width, entry.Height, entry.Scale)
                : ((uint[])smallFrom.Argb.Clone(), smallFrom.Width, smallFrom.Height, smallFrom.Scale);
            if (smallFrom.Argb != null) Clean(argb, tidy);
            over = offsets.GetValueOrDefault(Path.GetFileNameWithoutExtension(entry.Name)).OverGame;
            var erased = over ? ModOverlay.TakeErased(argb) : null;
            small = ModPack.PackSmall(CostumeCelMods.DownScale(argb, w, h, s, erased));
            smallScale = entry.Scale;
        }
        bool opaque = ModPack.IsOpaque(raw);
        var pixels = ModPack.PackPixels(raw, opaque);
        if (!ModPack.UnpacksTo(pixels, raw, opaque)) throw new InvalidDataException($"{entry.Name} didn't come back the same from LZ4");
        var e = new ModPack.Entry
        {
            Name = entry.Name, Sheet = entry.Sheet, X = entry.X, Y = entry.Y, W = entry.W, H = entry.H, Scale = entry.Scale,
            Width = entry.Width, Height = entry.Height,
            SmallVersion = small == null ? 0 : CostumeCelMods.DownScaleVersion, SmallScale = smallScale, SmallOverGame = over,
            Opaque = opaque,
        };
        return new ModPack.Item(e, pixels, small);
    }

    /// <summary>
    /// Writes a pack to <paramref name="packFile"/>: beside it first, read back, then put in place, so what it replaces goes
    /// only once it's known good.
    /// </summary>
    private static void WritePack(string packFile, List<ModPack.Sheet> sheets, List<ModPack.Item> items, int version = ModPack.Version)
    {
        string temp = packFile + ".tmp";
        ModPack.Write(temp, sheets, items, version);
        try
        {
            var check = ModPack.Open(temp);
            if (check.Entries.Count != items.Count) throw new InvalidDataException("the pack didn't read back whole");
            for (int i = 0; i < items.Count; i++)
                if (!ModPack.StoredPixels(check.Entries[i]).AsSpan().SequenceEqual(items[i].Pixels) ||
                    !(ModPack.StoredSmall(check.Entries[i]) ?? []).AsSpan().SequenceEqual(items[i].Small ?? []))
                    throw new InvalidDataException($"{items[i].Entry.Name} didn't read back the same");
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        File.Move(temp, packFile, overwrite: true);
        // Stamped now, so a reader that knew the pack it replaced reads this one (ModSheets.In goes by its time and size).
        File.SetLastWriteTimeUtc(packFile, DateTime.UtcNow);
    }

    /// <summary>
    /// Writes the images of <paramref name="dir"/>'s pack back as files (a sheet as its picture and layout, the rest as a
    /// PNG apiece) and takes the pack away. A file already there is kept (it came before the pack's).
    /// </summary>
    public static Result Unpack(string dir)
    {
        string packFile = Path.Combine(dir, ModPack.FileName);
        var pack = ModPack.Open(packFile);
        long before = new FileInfo(packFile).Length, after = 0;
        var problems = new List<string>();
        int kept = 0;
        var written = new List<string>();

        for (int i = 0; i < pack.Sheets.Count; i++)
        {
            var sheet = pack.Sheets[i];
            string picture = Path.Combine(dir, sheet.Picture), layoutFile = SpriteSheet.LayoutOf(picture);
            if (File.Exists(picture) || File.Exists(layoutFile)) { kept++; continue; }
            var root = JsonNode.Parse(sheet.Layout) ?? throw new InvalidDataException($"{sheet.Picture}'s layout is damaged");
            int w = (int)root["width"] * sheet.Scale, h = (int)root["height"] * sheet.Scale;
            var argb = new uint[w * h];
            foreach (var e in pack.Entries.Where(e => e.Sheet == i))
            {
                var px = ModPack.Pixels(e);
                for (int y = 0; y < e.Height; y++) Array.Copy(px, y * e.Width, argb, (e.Y * sheet.Scale + y) * w + e.X * sheet.Scale, e.Width);
            }
            WritePng(picture, argb, w, h);
            File.WriteAllText(layoutFile, sheet.Layout);
            written.Add(picture);
            written.Add(layoutFile);
        }
        foreach (var e in pack.Entries.Where(e => !e.FromSheet))
        {
            string file = Path.Combine(dir, e.Name);
            if (File.Exists(file)) { kept++; continue; }
            WritePng(file, ModPack.Pixels(e), e.Width, e.Height);
            written.Add(file);
        }
        if (kept > 0) problems.Add($"{kept} of its images were in the folder already: those were kept, not the pack's.");
        after = written.Sum(f => new FileInfo(f).Length);
        File.Delete(packFile);
        return new Result(1, pack.Entries.Count, before, after, problems);
    }

    private static void WritePng(string file, uint[] argb, int width, int height)
    {
        if (Encoder?.Invoke(argb, width, height) is { } bytes)
        {
            File.WriteAllBytes(file, bytes);
            return;
        }
        var rgba = new byte[argb.Length * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
        }
        using var stream = File.Create(file);
        PngWriter.Write(stream, width, height, rgba);
    }
}
