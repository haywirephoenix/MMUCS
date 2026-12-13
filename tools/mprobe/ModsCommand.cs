using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core;
using MMUCS.Core.Audio;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;

/// <summary>
/// <c>mprobe mods [--check] [--report]</c>: the mods beside the game (_mods/&lt;mod&gt;/mod.json). Music: the game tracks each
/// mod replaces and with what, the problems reading its map, and the game's tracks no mod replaces. Object
/// images: each PNG under a mod's rooms/ with the object image it replaces and where it goes, or why it
/// replaces none. Costume cels: each costume folder under a mod's rooms/ with its cels, their sizes against the game's
/// and their offsets from its meta.json; --place works out the offsets of the cels meta.json has none for that don't
/// line up (where the game's cel sits in the mod's) and writes them there, leaving the offsets it has (set by hand or
/// in the Inspector) alone; --place FOLDER,… does that in those folders, and --place CEL,… works out just those cels,
/// offset or not. --check decodes every audio file in the mods and checks it against the MD5 its FLAC stream carries.
/// --layout DIR writes the empty costume folders of a cel mod into DIR (see <see cref="Layout"/>).
/// --strip [MOD,…] [--out DIR] writes a copy of each palette mod to share (DIR, else _mods_shared beside the game), with
/// none of the game's own pictures or music in it: see <see cref="Strip"/>. --report prints <see cref="ModCheck"/>, what the
/// Modding Tools window's Check mods shows (with --check, the FLACs' MD5 too). --unpack DIR writes every images.mmpack
/// under the mod folder DIR back as PNGs (<see cref="ModPacker.UnpackMod"/>, as the Pack tool's Unpack does), and
/// --pack-images DIR packs them (<see cref="ModPacker.PackMod(string, int, IProgress{ValueTuple{int, int}}, System.Threading.CancellationToken)"/>,
/// as its Pack does, at the scale DIR's mod.json gives), older packs cleaned. --rescale DIR --scale N [--out DEST]
/// [--name NAME] [--rebuild] copies the hi-res mod DIR at the lower scale N, its pictures halved (<see cref="ModPacker.RescaleMod"/>),
/// into DEST (else DIR_Nx beside it), leaving DIR as it is; with --rebuild, DEST a copy made already, made again in its
/// place (<see cref="ModPacker.RebuildCopy"/>), its name and whether it's on kept.
/// </summary>
internal static class ModsCommand
{
    /// <summary>
    /// <c>mods --black DIR</c>: each costume pack of the mod DIR whose costume draws black, its version and what the check
    /// for the export's see-through black finds (<see cref="SeeThroughBlack"/>), changing nothing. A version 3 pack is
    /// checked too, as a look at its art.
    /// </summary>
    private static int Black(ScummBlock root, string modFolder)
    {
        var check = new SeeThroughBlack(root);
        int found = 0, packs = 0;
        foreach (string dir in ModPacker.Folders(modFolder))
        {
            string pack = Path.Combine(dir, ModPack.FileName);
            if (!File.Exists(pack) || !check.DrawsBlack(dir)) continue;
            var opened = ModPack.Open(pack);
            if (check.Check(dir, opened) is not { } f) continue;
            packs++;
            if (f.MadeSeeThrough) found++;
            Console.WriteLine($"{Path.GetRelativePath(modFolder, dir).Replace('\\', '/')}: version {opened.FileVersion}, {f.Gaps:N0} of {f.Black:N0} black game pixels see-through" +
                              (f.MadeSeeThrough ? ": made from the export that made black see-through" + (opened.BlackChecked ? "" : " (packing takes it out)") : ""));
        }
        Console.WriteLine($"{found} of {packs} costume packs that draw black were made with see-through black");
        return 0;
    }

    public static int Run(ScummBlock root, List<string> a, string gameFile)
    {
        int packAt = a.IndexOf("--pack");
        if (packAt >= 0)
        {
            if (packAt + 1 >= a.Count || a[packAt + 1].StartsWith("--")) { Console.Error.WriteLine("mods --pack DIR [--to REPO]: DIR holds the mods to pack"); return 2; }
            int toAt = a.IndexOf("--to");
            return Pack(a[packAt + 1], toAt >= 0 && toAt + 1 < a.Count ? a[toAt + 1] : a[packAt + 1]);
        }
        int compareAt = a.IndexOf("--compare");
        if (compareAt >= 0)
        {
            if (compareAt + 2 >= a.Count || a[compareAt + 1].StartsWith("--") || a[compareAt + 2].StartsWith("--"))
            {
                Console.Error.WriteLine("mods --compare A B [--only TEXT]: B is A copied at a lower scale");
                return 2;
            }
            int onlyAt = a.IndexOf("--only");
            return ModsCompare.Run(root, a[compareAt + 1], a[compareAt + 2], onlyAt >= 0 && onlyAt + 1 < a.Count ? a[onlyAt + 1] : null);
        }
        int rescaleAt = a.IndexOf("--rescale");
        if (rescaleAt >= 0)
        {
            int scaleAt = a.IndexOf("--scale");
            if (rescaleAt + 1 >= a.Count || a[rescaleAt + 1].StartsWith("--") || scaleAt < 0 || scaleAt + 1 >= a.Count || !int.TryParse(a[scaleAt + 1], out int scale))
            {
                Console.Error.WriteLine("mods --rescale DIR --scale N [--out DEST] [--name NAME] [--rebuild]: DIR is the hi-res mod to copy at scale N");
                return 2;
            }
            string source = Path.GetFullPath(a[rescaleAt + 1]).TrimEnd(Path.DirectorySeparatorChar);
            int outAt = a.IndexOf("--out"), nameAt = a.IndexOf("--name");
            string dest = outAt >= 0 && outAt + 1 < a.Count ? a[outAt + 1] : $"{source}_{scale}x";
            bool rebuild = a.Contains("--rebuild");
            static string NameIn(string mod) => System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "mod.json")))?["name"]?.GetValue<string>();
            string modName = nameAt >= 0 && nameAt + 1 < a.Count ? a[nameAt + 1]
                : rebuild && ModPacker.IsCopyAt(source, dest, scale) && NameIn(dest) is { } kept ? kept
                : $"{NameIn(source) ?? Path.GetFileName(source)} ×{scale}";
            var started = DateTime.UtcNow;
            try
            {
                var fixes = new ExportFixes(root);
                var r = rebuild ? ModPacker.RebuildCopy(source, dest, scale, modName, fixes: fixes) : ModPacker.RescaleMod(source, dest, scale, modName, fixes: fixes);
                foreach (string problem in r.Problems) Console.WriteLine(problem);
                foreach (string removed in r.Removed) Console.WriteLine($"left out, made from an export before its fixes: {removed}");
                Console.WriteLine($"{dest} ({modName}): {r.Folders} folders, {r.Images} images at ×{scale} in {(DateTime.UtcNow - started).TotalSeconds:0.0} s: {r.BytesBefore / 1e6:0.0} MB became {r.BytesAfter / 1e6:0.0} MB");
                return r.Problems.Count == 0 ? 0 : 1;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException)
            {
                Console.Error.WriteLine($"mods --rescale: {ex.Message}");
                return 1;
            }
        }
        int palettesAt = a.IndexOf("--palettes");
        if (palettesAt >= 0)
        {
            if (palettesAt + 1 >= a.Count || a[palettesAt + 1].StartsWith("--")) { Console.Error.WriteLine("mods --palettes ROOM: ROOM is a number or part of a name"); return 2; }
            return ModsPalettes.Run(root, gameFile, a[palettesAt + 1]);
        }
        int blackAt = a.IndexOf("--black");
        if (blackAt >= 0)
        {
            if (blackAt + 1 >= a.Count || a[blackAt + 1].StartsWith("--")) { Console.Error.WriteLine("mods --black DIR: DIR is the mod folder to check"); return 2; }
            return Black(root, a[blackAt + 1]);
        }
        int packImagesAt = a.IndexOf("--pack-images");
        if (packImagesAt >= 0)
        {
            if (packImagesAt + 1 >= a.Count || a[packImagesAt + 1].StartsWith("--")) { Console.Error.WriteLine("mods --pack-images DIR: DIR is the mod folder to pack"); return 2; }
            string modFolder = a[packImagesAt + 1], json = Path.Combine(modFolder, "mod.json");
            int scale = File.Exists(json) && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(json))?["scale"] is { } s ? (int)s : 1;
            var started = DateTime.UtcNow;
            var r = ModPacker.PackMod(modFolder, scale, fixes: new ExportFixes(root));
            foreach (string problem in r.Problems) Console.WriteLine(problem);
            foreach (string removed in r.Removed) Console.WriteLine($"taken out, made from an export before its fixes: {removed}");
            Console.WriteLine($"{r.Folders} folders, {r.Images} images at ×{scale} in {(DateTime.UtcNow - started).TotalSeconds:0.0} s: {r.BytesBefore / 1e6:0.0} MB became {r.BytesAfter / 1e6:0.0} MB");
            return r.Problems.Count == 0 ? 0 : 1;
        }
        int unpackAt = a.IndexOf("--unpack");
        if (unpackAt >= 0)
        {
            if (unpackAt + 1 >= a.Count || a[unpackAt + 1].StartsWith("--")) { Console.Error.WriteLine("mods --unpack DIR: DIR is the mod folder to unpack"); return 2; }
            var r = ModPacker.UnpackMod(a[unpackAt + 1]);
            foreach (string problem in r.Problems) Console.WriteLine(problem);
            Console.WriteLine($"{r.Folders} folders, {r.Images} images: {r.BytesBefore / 1e6:0.0} MB packed, {r.BytesAfter / 1e6:0.0} MB as PNGs");
            return r.Problems.Count == 0 ? 0 : 1;
        }
        int layoutAt = a.IndexOf("--layout");
        if (layoutAt >= 0)
        {
            if (layoutAt + 1 >= a.Count || a[layoutAt + 1].StartsWith("--")) { Console.Error.WriteLine("mods --layout DIR: DIR is the mod folder to write the costume folders into"); return 2; }
            return Layout(root, a[layoutAt + 1]);
        }
        int stripAt = a.IndexOf("--strip");
        if (stripAt >= 0)
        {
            List<string> named = stripAt + 1 < a.Count && !a[stripAt + 1].StartsWith("--")
                ? [.. a[stripAt + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] : null;
            int outAt = a.IndexOf("--out");
            string outDir = outAt >= 0 && outAt + 1 < a.Count ? a[outAt + 1]
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(gameFile)) ?? ".", "_mods_shared");
            return Strip(root, gameFile, named, outDir);
        }
        if (a.Contains("--report"))
        {
            // What the Modding Tools window's Check mods shows.
            var report = ModCheck.Run(root, gameFile, a.Contains("--check"));
            Console.WriteLine($"mods in {report.ModsFolder}");
            foreach (var line in report.General) Console.WriteLine($"  [{line.Level}] {line.Text}");
            foreach (var mod in report.Mods)
            {
                Console.WriteLine($"{mod.Name} ({mod.Id}{(mod.Version.Length > 0 ? " " + mod.Version : "")}, {mod.Category}{(mod.Enabled ? "" : ", off")}): {mod.Worst}");
                foreach (var line in mod.Lines) Console.WriteLine($"  [{line.Level}] {line.Text}");
            }
            return report.Mods.Any(m => m.Worst == ModCheck.Level.Problem) || report.General.Any(l => l.Level == ModCheck.Level.Problem) ? 1 : 0;
        }
        string folder = GameMods.Folder(gameFile);
        var all = GameMods.Load(gameFile);
        Console.WriteLine($"mods in {folder}: {(all.Count == 0 ? "none with a mod.json" : string.Join(", ", all.Select(m => m.Enabled ? m.Name : m.Name + " (off)")))}");
        var mods = MusicMods.Load(gameFile);
        Console.WriteLine($"music: {(mods.Mods.Count == 0 ? "no mod has tracks" : string.Join(", ", mods.Mods))}");
        foreach (var p in mods.Problems) Console.WriteLine($"  problem: {p}");
        foreach (var m in mods.Missing) Console.WriteLine($"  missing: {m} isn't under music/: the game's plays");

        var table = MusicTable.Load(gameFile);
        var names = table == null ? [] :
            table.States.Concat(table.Sequences).Where(c => c.FileNumber != 0).GroupBy(c => c.FileNumber).ToDictionary(g => g.Key, g => g.First().File);
        foreach (var (number, t) in mods.Tracks.OrderBy(kv => kv.Key))
        {
            string span = $"{t.Start:0.##}–{(t.End is { } e ? $"{e:0.##}" : "end")}";
            string range = $"{(t.LoopStart ?? t.Start):0.##}–{(t.LoopEnd is { } le ? $"{le:0.##}" : "end")}";
            string loop = t.Loop switch { true => $", loops {range}", false => ", once", null => $", loops {range} if the game's does" };
            Console.WriteLine($"  {(names.TryGetValue(number, out var n) ? n : $"{number} (no such game track)"),-22} {t.Mod}/{Path.GetFileName(t.File)} {span}{loop}");
        }
        var unmapped = names.Keys.Where(k => !mods.Tracks.ContainsKey(k)).Order().Select(k => names[k]).ToList();
        if (table != null) Console.WriteLine($"game tracks no mod replaces ({unmapped.Count} of {names.Count}): {string.Join(", ", unmapped)}");
        ObjectImages(root, gameFile);
        HiRes(root, gameFile);
        // --place, or --place NAME,NAME…: folders, or cels worked out again even when they have an offset.
        int placeAt = a.IndexOf("--place");
        List<string> only = placeAt >= 0 && placeAt + 1 < a.Count && !a[placeAt + 1].StartsWith("--")
            ? [.. a[placeAt + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] : null;
        CostumeCels(root, gameFile, placeAt >= 0, only);

        if (!a.Contains("--check") || folder == null || !Directory.Exists(folder)) return 0;
        int bad = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.flac", SearchOption.AllDirectories).Order())
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string verdict;
            try
            {
                var flac = Flac.Open(file);
                bool ok = flac.Verify();
                if (!ok) bad++;
                verdict = $"{(ok ? "ok" : "MD5 MISMATCH")}  {flac.SampleRate} Hz {flac.BitsPerSample}-bit {flac.Channels} ch {flac.Duration:m\\:ss\\.f}";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                bad++;
                verdict = $"BROKEN: {ex.Message}";
            }
            Console.WriteLine($"  {Path.GetRelativePath(folder, file)}: {verdict} ({sw.Elapsed.TotalSeconds:0.0} s)");
        }
        Console.WriteLine(bad == 0 ? "every file decodes to its MD5" : $"{bad} files failed");
        return bad == 0 ? 0 : 1;
    }

    /// <summary>
    /// <c>--pack DIR [--to REPO]</c>: zips each mod folder in <paramref name="dir"/> (a folder with a mod.json, as
    /// <c>--strip</c> writes them) into REPO/zips/&lt;id&gt;-&lt;version&gt;.zip and lists it in REPO/mods.json with its
    /// SHA-256 and size (<see cref="ModRepository"/>), in place of an entry with its id; the other entries stay. A mod's
    /// name, version, category and description come from its mod.json ("version" else 1.0.0).
    /// </summary>
    private static int Pack(string dir, string repo)
    {
        if (!Directory.Exists(dir)) { Console.Error.WriteLine($"mods --pack: no folder {dir}"); return 2; }
        Directory.CreateDirectory(repo);
        string indexFile = Path.Combine(repo, "mods.json");
        var index = File.Exists(indexFile)
            ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(indexFile)) as System.Text.Json.Nodes.JsonObject ?? []
            : new System.Text.Json.Nodes.JsonObject { ["name"] = "MMUCS mods" };
        if (index["mods"] is not System.Text.Json.Nodes.JsonArray list) index["mods"] = list = [];
        int packed = 0;
        foreach (var folder in Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(folder, "mod.json"))) continue;
            string id = Path.GetFileName(folder);
            if (!ModRepository.IsFolderName(id)) { Console.WriteLine($"  {id}: not a name a mod folder can have: left out"); continue; }
            string version = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "mod.json")))?["version"]?.ToString() is { Length: > 0 } v ? v : "1.0.0";
            var entry = ModRepository.Pack(folder, Path.Combine(repo, "zips", $"{id}-{version}.zip"), repo);
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i]?["id"]?.ToString() == id) list.RemoveAt(i);
            list.Add(entry);
            Console.WriteLine($"  {id} {version}: {entry["zip"]} ({(long)entry["size"] / 1024} KB, {entry["category"]})");
            packed++;
        }
        var sorted = list.OrderBy(m => m?["id"]?.ToString(), StringComparer.OrdinalIgnoreCase).Select(m => m?.DeepClone()).ToList();
        list.Clear();
        foreach (var m in sorted) list.Add(m);
        File.WriteAllText(indexFile, index.ToJsonString(GameMods.JsonText) + "\n");
        Console.WriteLine($"packed {packed} mod{(packed == 1 ? "" : "s")}; {indexFile} lists {list.Count}");
        return 0;
    }

    /// <summary>Audio a music mod plays: left out of a shared mod, as its players bring their own copies.</summary>
    private static readonly HashSet<string> AudioFiles = new(StringComparer.OrdinalIgnoreCase) { ".flac", ".wav", ".ogg", ".mp3", ".opus" };
    private static readonly HashSet<string> PictureFiles = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".svg" };

    /// <summary>
    /// <c>--strip</c>: a copy of each enabled mod (or those <paramref name="named"/>) under <paramref name="outDir"/> to share,
    /// with only its author's work in it. Its object images and costume cels become overlays (<c>"base": "game"</c>): the
    /// pixels that draw as the game's under them are made see-through, so the player's own game fills them in, and the
    /// game's pixels it hides are marked to be erased. Each is drawn again from what's written and checked to draw as the
    /// mod did. Its music's audio
    /// is left out (its mod.json stays, and <c>mods --check</c> checks a player's files against their MD5s). A hi-res mod is
    /// the game's art all through, so none is written. Files there already are written over, and others left.
    /// </summary>
    /// <summary>
    /// <c>--layout DIR</c>: the folders a costume cel mod fills, rooms/&lt;room&gt;/costumes/akos_&lt;offset&gt;/ for every
    /// costume in a room (<see cref="CostumeCelMods.FolderOf"/>), each with a .gitkeep so git and the mods repo keep
    /// it while it's empty. Folders already there are left as they are.
    /// </summary>
    private static int Layout(ScummBlock root, string dir)
    {
        var folders = root.FindChildrenRecursive(ScummTag.AKOS)
            .Select(CostumeCelMods.FolderOf).Where(f => f != null).Distinct().Order(StringComparer.Ordinal).ToList();
        int made = 0;
        foreach (var relative in folders)
        {
            string folder = Path.Combine(dir, relative);
            if (Directory.Exists(folder)) continue;
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, ".gitkeep"), []);
            made++;
        }
        int rooms = folders.Select(f => f.Split(Path.DirectorySeparatorChar)[1]).Distinct().Count();
        Console.WriteLine($"{folders.Count} costume folders in {rooms} rooms under {Path.Combine(dir, "rooms")}: {made} made, {folders.Count - made} already there");
        return 0;
    }

    private static int Strip(ScummBlock root, string gameFile, List<string> named, string outDir)
    {
        var images = ObjectImageMods.Load(gameFile);
        var cels = CostumeCelMods.Load(gameFile);
        var rooms = new Dictionary<string, RoomModel>(StringComparer.OrdinalIgnoreCase);
        var costumes = new Dictionary<string, ScummBlock>(StringComparer.OrdinalIgnoreCase);
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            if (RoomModel.TryCreate(lflf, out var room)) rooms.TryAdd(ScummExporters.RoomFolderName(room), room);
            foreach (var akos in lflf.Children.Where(c => c.Tag == ScummTag.AKOS))
                if (CostumeCelMods.FolderOf(akos) is { } f) costumes.TryAdd(f.Replace('\\', '/'), akos);
        }
        var mods = GameMods.Load(gameFile).Where(m => m.Enabled && (named == null || named.Contains(m.Name, StringComparer.OrdinalIgnoreCase))).ToList();
        foreach (string name in named ?? [])
            if (!mods.Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) Console.WriteLine($"--strip {name}: no enabled mod is called that");
        int whole = 0, bad = 0;
        foreach (var mod in mods)
        {
            string dest = Path.Combine(outDir, mod.Name);
            bool hiRes = mod.Scale > 1;
            Console.WriteLine($"{mod.Name} -> {dest}");
            // Every folder, even one left empty, so the copy shows where players put their own files.
            Directory.CreateDirectory(dest);
            foreach (var dir in Directory.EnumerateDirectories(mod.Folder, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(mod.Folder, dir)));
            int audio = 0, pictures = 0, packs = 0;
            foreach (var file in Directory.EnumerateFiles(mod.Folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string rel = Path.GetRelativePath(mod.Folder, file);
                if (AudioFiles.Contains(Path.GetExtension(file))) { audio++; continue; }
                // A pack holds the images as they are, the game's art included: never shared. A hi-res mod's count as its pictures.
                if (Path.GetFileName(file).Equals(ModPack.FileName, StringComparison.OrdinalIgnoreCase)) { if (hiRes) pictures++; else packs++; continue; }
                if (hiRes && PictureFiles.Contains(Path.GetExtension(file))) { pictures++; continue; }
                if (!Path.GetExtension(file).Equals(".json", StringComparison.OrdinalIgnoreCase) || !Readable(file, Path.Combine(dest, rel)))
                    File.Copy(file, Path.Combine(dest, rel), overwrite: true);
            }
            if (audio > 0) Console.WriteLine($"  left out {audio} audio file{(audio == 1 ? "" : "s")}: players add their own (mods --check checks them)");
            if (packs > 0) Console.WriteLine($"  left out {packs} image pack{(packs == 1 ? "" : "s")}, which hold the game's art: unpack the mod first (mods --unpack, or the Pack tool's Unpack) to share its images as overlays");
            if (hiRes)
            {
                Console.WriteLine($"  a hi-res mod, its pictures the game's art upscaled: left out {pictures} picture{(pictures == 1 ? "" : "s")}, kept its folders (share how they were made instead)");
                continue;
            }

            string under = Path.Combine(mod.Folder, "rooms");
            if (!Directory.Exists(under)) continue;
            foreach (var png in Directory.EnumerateFiles(under, "*.png", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var parts = Path.GetRelativePath(under, png).Split(Path.DirectorySeparatorChar);
                if (parts is not [var roomName, "objects", var fileName] || !rooms.TryGetValue(roomName, out var room)) continue;
                var hit = room.Objects.SelectMany(o => Enumerable.Range(0, Math.Max(1, o.ImageCount)).Select(f => (o, f)))
                    .FirstOrDefault(t => ScummExporters.ObjectFrameFile(t.o, t.f) == fileName);
                string rel = Path.GetRelativePath(mod.Folder, png).Replace('\\', '/');
                if (hit.o == null || images.Find(room, hit.o, hit.f, mod.Name) is not { } image) { Console.WriteLine($"  {rel}: no object image of the game: copied as it is"); whole++; continue; }
                if (image.OverGame) { Console.WriteLine($"  {rel}: already over the game's"); continue; }
                int palette = MMUCS.Player.Rooms.RoomSceneBuilder.PaletteOf(room, hit.o);
                var game = ObimCache.GetCachedObimAsync(hit.o.Block, hit.f, palette, bakeImage: false, default).GetAwaiter().GetResult().Surface;
                var background = room.Width > 0
                    ? ScummBackgroundCache.GetCachedBackgroundAsync(MMUCS.Player.Rooms.RoomSceneBuilder.BackgroundCacheId(room), room.Rmhd, room.Room, false, 0, default).GetAwaiter().GetResult().Surface
                    : null;
                var stripped = images.Strip(image, game, hit.o.X, hit.o.Y, ObimCache.ExtractPaletteContext(room.Room, palette).rawBytes,
                    ObimCache.GetTransparentIndex(room.Room, hit.o.Block, hit.f), background);
                string to = Path.Combine(dest, Path.GetRelativePath(mod.Folder, png));
                if (Write(rel, to, stripped))
                {
                    ObjectImageMods.SaveOverGame(to);
                    // Widened to take in the game's image: its top-left moves with it.
                    var overlay = image with { File = to, OverGame = true, X = (image.X ?? hit.o.X) + stripped.ShiftX, Y = (image.Y ?? hit.o.Y) + stripped.ShiftY };
                    ObjectImageMods.SavePlace(overlay, overlay.X.Value, overlay.Y.Value);
                    var colours = ObimCache.ExtractPaletteContext(room.Room, palette).rawBytes;
                    int see = ObimCache.GetTransparentIndex(room.Room, hit.o.Block, hit.f);
                    var before = images.Drawn(image, game, hit.o.X, hit.o.Y, colours, see, background);
                    var after = images.Drawn(overlay, game, hit.o.X, hit.o.Y, colours, see, background);
                    if (!Same(before, after, (byte)see)) bad++;
                }
                else whole++;
            }
            foreach (var dir in Directory.EnumerateDirectories(under, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string rel = Path.GetRelativePath(mod.Folder, dir).Replace('\\', '/');
                if (rel.Split('/') is not [_, _, "costumes", _] || !costumes.TryGetValue(rel, out var akos)) continue;
                var d = AkosParser.Parse(akos);
                var placed = new Dictionary<string, (int X, int Y)>();
                foreach (var (number, cel) in cels.Find(akos).Where(kv => kv.Value.Mod == mod.Name).OrderBy(kv => kv.Key))
                {
                    string celRel = $"{rel}/{Path.GetFileName(cel.File)}";
                    if (cel.OverGame) { Console.WriteLine($"  {celRel}: already over the game's"); continue; }
                    var stripped = CostumeCelMods.Strip(d, number, cel.File, cel.X ?? 0, cel.Y ?? 0);
                    string to = Path.Combine(dest, rel, Path.GetFileName(cel.File));
                    if (Write(celRel, to, stripped))
                    {
                        placed[Path.GetFileName(cel.File)] = ((cel.X ?? 0) + stripped.ShiftX, (cel.Y ?? 0) + stripped.ShiftY);
                        var before = CostumeCelMods.Read(d, cel);
                        var after = CostumeCelMods.Read(d, cel with { File = to, OverGame = true, X = placed[Path.GetFileName(cel.File)].X, Y = placed[Path.GetFileName(cel.File)].Y });
                        if (!Same((before.Surface, before.OffsetX, before.OffsetY), (after.Surface, after.OffsetX, after.OffsetY), d.TransparentIndex)) bad++;
                    }
                    else whole++;
                }
                if (placed.Count > 0) CostumeCelMods.SaveOffsets(Path.Combine(dest, rel), placed, overGame: true);
            }
        }
        if (whole > 0) Console.WriteLine($"{whole} picture{(whole == 1 ? "" : "s")} copied as they are, maybe with the game's pixels in them");
        Console.WriteLine(bad == 0 ? "every overlay draws over the game's as the mod drew it" : $"{bad} overlays don't draw as the mod did");
        return bad == 0 ? 0 : 1;
    }

    /// <summary>
    /// Writes the json <paramref name="file"/> to <paramref name="to"/> with "×" and apostrophes as themselves where an
    /// older build wrote "\u00D7" (<see cref="GameMods.JsonText"/>); false, nothing written, when it has comments or
    /// doesn't parse, so it's copied as it is.
    /// </summary>
    private static bool Readable(string file, string to)
    {
        System.Text.Json.Nodes.JsonNode json;
        try { json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file)); }
        catch (System.Text.Json.JsonException) { return false; }
        if (json == null) return false;
        File.WriteAllText(to, json.ToJsonString(GameMods.JsonText) + "\n");
        return true;
    }

    /// <summary>Whether a mod picture drawn two ways comes out the same; says how it differs when it doesn't.</summary>
    private static bool Same((IndexedSurface Surface, int X, int Y)? before, (IndexedSurface Surface, int X, int Y)? after, byte transparent)
    {
        if (before is not var (a, ax, ay) || after is not var (b, bx, by)) { Console.WriteLine("    DIFFERS: won't draw"); return false; }
        int n = ModOverlay.Differences(a, ax, ay, b, bx, by, transparent);
        if (n > 0) Console.WriteLine($"    DIFFERS: {n} pixels draw otherwise over the game's");
        return n == 0;
    }

    /// <summary>Writes a stripped mod picture to <paramref name="to"/> and says what's in it, or why it's left whole (false).</summary>
    private static bool Write(string rel, string to, ModOverlay.Stripped stripped)
    {
        if (stripped == null) { Console.WriteLine($"  {rel}: won't read: copied as it is"); return false; }
        using (var f = File.Create(to)) MMUCS.Core.Imaging.PngWriter.Write(f, stripped.Width, stripped.Height, ModOverlay.ToRgba(stripped.Argb));
        int all = stripped.Kept + stripped.Cleared;
        string erases = stripped.Erased > 0 ? $", erases {stripped.Erased} of the game's" : "";
        string widened = stripped.ShiftX != 0 || stripped.ShiftY != 0 ? $", widened by {-stripped.ShiftX},{-stripped.ShiftY} to reach the game's" : "";
        // Little of it the game's where it's placed: a repaint, or the game's art moved, which this can't tell.
        string repaint = all > 0 && stripped.Cleared < all / 10 ? " (a repaint, or the game's art moved: check it's yours)" : "";
        Console.WriteLine($"  {rel}: keeps {stripped.Kept} of its {all} pixels ({(all == 0 ? 0 : stripped.Kept / (double)all):P0}){erases}{widened}{repaint}");
        return true;
    }

    /// <summary>The hi-res mods: per room the background and object images they draw, then PNGs that match no room or object.</summary>
    private static void HiRes(ScummBlock root, string gameFile)
    {
        var mods = HiResMods.Load(gameFile);
        Console.WriteLine($"hi-res: {(mods.Mods.Count == 0 ? "no enabled mod has a scale and rooms/" : string.Join(", ", mods.Mods))}");
        if (mods.Mods.Count == 0) return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        int backgrounds = 0, objects = 0;
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            if (!RoomModel.TryCreate(lflf, out var room)) continue;
            var parts = new List<string>();
            if (mods.Background(room) is { } bg && used.Add(bg.File))
            {
                parts.Add($"background ×{bg.Scale}");
                backgrounds++;
            }
            foreach (var obj in room.Objects)
                for (int f = 0; f < Math.Max(1, obj.ImageCount); f++)
                    if (mods.Object(room, obj, f) is { } o && used.Add(o.File))
                    {
                        parts.Add(ScummExporters.ObjectFrameFile(obj, f) + (o.X is int x ? $" at {x},{o.Y}" : ""));
                        objects++;
                    }
            if (parts.Count > 0) Console.WriteLine($"  {ScummExporters.RoomFolderName(room),-20} {string.Join(", ", parts)}");
        }
        Console.WriteLine($"  {backgrounds} backgrounds, {objects} object images");
        foreach (var mod in GameMods.Load(gameFile).Where(m => mods.Mods.Contains(m.Name)))
            foreach (var png in Directory.EnumerateFiles(Path.Combine(mod.Folder, "rooms"), "*.png", SearchOption.AllDirectories).Order())
                if (!used.Contains(png) && !png.Contains(Path.DirectorySeparatorChar + "costumes" + Path.DirectorySeparatorChar) && !MMUCS.Core.Imaging.ModSheets.IsSheet(png))
                    Console.WriteLine($"  not drawn: {mod.Name}/{Path.GetRelativePath(mod.Folder, png)} (no such room or object, or another mod's comes first)");
        foreach (var p in mods.Problems) Console.WriteLine($"  problem: {p}");
    }

    /// <summary>Each PNG under an enabled mod's rooms/: the object image it stands in for, or why it doesn't.</summary>
    private static void ObjectImages(ScummBlock root, string gameFile)
    {
        var images = ObjectImageMods.Load(gameFile);
        Console.WriteLine($"object images: {(images.Mods.Count == 0 ? "no enabled mod has rooms/" : string.Join(", ", images.Mods))}");
        if (images.Mods.Count == 0) return;
        var rooms = new Dictionary<string, RoomModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
            if (RoomModel.TryCreate(lflf, out var room)) rooms.TryAdd(ScummExporters.RoomFolderName(room), room);
        foreach (var mod in GameMods.Load(gameFile).Where(m => images.Mods.Contains(m.Name)))
        {
            string under = Path.Combine(mod.Folder, "rooms");
            foreach (var png in Directory.EnumerateFiles(under, "*.png", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                // Costume cels are listed with their costumes.
                if (Path.GetRelativePath(under, png).Split(Path.DirectorySeparatorChar) is [_, "costumes", ..]) continue;
                string rel = Path.GetRelativePath(mod.Folder, png).Replace('\\', '/');
                var parts = Path.GetRelativePath(under, png).Split(Path.DirectorySeparatorChar);
                string verdict;
                if (parts.Length != 3 || parts[1] != "objects") verdict = "not at rooms/<room>/objects/<file>.png";
                else if (!rooms.TryGetValue(parts[0], out var room)) verdict = $"no room folder {parts[0]} in the export's names";
                else
                {
                    var hit = room.Objects.SelectMany(o => Enumerable.Range(0, Math.Max(1, o.ImageCount)).Select(f => (o, f)))
                        .FirstOrDefault(t => ScummExporters.ObjectFrameFile(t.o, t.f) == parts[2]);
                    if (hit.o == null) verdict = $"no object image of room {room.RoomNo} is named {parts[2]}";
                    else if (images.Find(room, hit.o, hit.f) is not { } found) verdict = "not found by the lookup";
                    else
                    {
                        string size = "";
                        try { var p = MMUCS.Core.Imaging.PngReader.Load(png); size = $" {p.Width}x{p.Height}"; }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException) { size = $" (won't read: {ex.Message})"; }
                        string wins = found.File == png ? "" : $", but {found.Mod}'s is shown";
                        verdict = $"object {hit.o.Name} image {hit.f} ({hit.o.Width}x{hit.o.Height} at {hit.o.X},{hit.o.Y}): " +
                                  $"shown{size} at {found.X ?? hit.o.X},{found.Y ?? hit.o.Y}{(found.X == null && found.Y == null ? " (its place)" : "")}{wins}";
                    }
                }
                Console.WriteLine($"  {mod.Name}/{rel}: {verdict}");
            }
        }
        foreach (var p in images.Problems) Console.WriteLine($"  problem: {p}");
    }

    /// <summary>
    /// Each costume folder under an enabled mod's rooms/: its costume, and each cel with its size and offset. With
    /// <paramref name="place"/>, the cels meta.json gives no offset that don't fit are worked out and saved, and the
    /// offsets it has are kept; with <paramref name="only"/>, just in the folders it names, and the cels it names are
    /// worked out whatever their offset.
    /// </summary>
    private static void CostumeCels(ScummBlock root, string gameFile, bool place, List<string> only = null)
    {
        var cels = CostumeCelMods.Load(gameFile);
        if (cels.Mods.Count == 0) return;
        var matched = new HashSet<string>();
        var costumes = new Dictionary<string, ScummBlock>(StringComparer.OrdinalIgnoreCase);
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
            foreach (var akos in lflf.Children.Where(c => c.Tag == ScummTag.AKOS))
                if (CostumeCelMods.FolderOf(akos) is { } f) costumes.TryAdd(f.Replace('\\', '/'), akos);
        Console.WriteLine("costume cels:");
        foreach (var mod in GameMods.Load(gameFile).Where(m => cels.Mods.Contains(m.Name)))
        {
            string rooms = Path.Combine(mod.Folder, "rooms");
            foreach (var dir in Directory.EnumerateDirectories(rooms, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string rel = Path.GetRelativePath(mod.Folder, dir).Replace('\\', '/');
                var parts = rel.Split('/');
                if (parts.Length != 4 || parts[2] != "costumes") continue;
                if (!costumes.TryGetValue(rel, out var akos))
                {
                    Console.WriteLine($"  {mod.Name}/{rel}: no costume of the game is exported there");
                    continue;
                }
                bool inFolder = only == null || Within(only, $"{mod.Name}/{rel}", dir, matched);
                var d = AkosParser.Parse(akos);
                cels.Apply(d, akos);
                var found = cels.Find(akos).Where(kv => kv.Value.Mod == mod.Name).OrderBy(kv => kv.Key).ToList();
                Console.WriteLine($"  {mod.Name}/{rel}: {found.Count} cels");
                var placed = new Dictionary<string, (int X, int Y)>();
                foreach (var (number, cel) in found)
                {
                    string game = number < d.CelInfos.Length ? $"{d.CelInfos[number].Width}x{d.CelInfos[number].Height}" : "no such cel";
                    var m = d.ModCels?.GetValueOrDefault(number);
                    if (cel.OverGame)
                    {
                        // Drawn over the game's cel: its offset is where its author's pixels go, not where the game's sit in it.
                        Console.WriteLine($"    {Path.GetFileName(cel.File)}: {(m?.Overlay is { } o ? $"{o.Png.Width}x{o.Png.Height}" : "won't read")} over the game's {game} at offset {cel.X ?? 0},{cel.Y ?? 0}");
                        continue;
                    }
                    // A hi-res cel is placed by its PNG brought down to game pixels (CostumeCelMods.DownScale).
                    string size = m == null ? "won't read" : m.HiRes is { } hi ? $"{m.Surface.Width}x{m.Surface.Height} (its ×{hi.Scale} PNG in game pixels)" : $"{m.Surface.Width}x{m.Surface.Height}";
                    bool given = cel.X != null || cel.Y != null;
                    string offset = given ? $"offset {cel.X ?? 0},{cel.Y ?? 0}" : "no offset";
                    var gameCel = m != null && number < d.CelOffsets.Length ? AkosDecoders.DecodeCel(d, number, default) : null;
                    // How well the game's cel fits where the offset puts it: under 90% it's the wrong offset (or a repaint).
                    double share = gameCel != null ? CostumeCelMods.Match(gameCel, m.Surface, d.TransparentIndex, cel.X ?? 0, cel.Y ?? 0) : 0;
                    if (gameCel != null) offset += $" ({share:P0} of the game's pixels match there)";
                    bool named = only != null && Named(only, $"{mod.Name}/{rel}/{Path.GetFileNameWithoutExtension(cel.File)}", number, matched);
                    if (place && gameCel != null && !named && inFolder && given && share < 0.9)
                    {
                        // Its offset was set (by hand, the Inspector or an earlier --place): kept unless it's named.
                        offset += CostumeCelMods.Place(gameCel, m.Surface, d.TransparentIndex) is { } fit
                            ? $"; kept, as meta.json gives it (the best fit, {fit.X},{fit.Y}, matches {fit.Share:P0}; name the cel to take it)"
                            : "; kept, as meta.json gives it";
                    }
                    else if (place && gameCel != null && (named || (inFolder && !given && share < 0.9)))
                    {
                        var at = CostumeCelMods.Place(gameCel, m.Surface, d.TransparentIndex);
                        if (at is { Share: >= 0.9 } good)
                        {
                            if (!given || (good.X, good.Y) != (cel.X ?? 0, cel.Y ?? 0)) placed[Path.GetFileNameWithoutExtension(cel.File)] = (good.X, good.Y);
                            offset = $"{Moved(given, cel.X ?? 0, cel.Y ?? 0, good.X, good.Y)} ({good.Share:P0} of the game's pixels match)";
                        }
                        else if (at is { } near && named && near.Share >= 0.5)
                        {
                            // Named: its best fit is taken unless it's hardly the game's cel at all.
                            if (!given || (near.X, near.Y) != (cel.X ?? 0, cel.Y ?? 0)) placed[Path.GetFileNameWithoutExtension(cel.File)] = (near.X, near.Y);
                            offset = $"{Moved(given, cel.X ?? 0, cel.Y ?? 0, near.X, near.Y)}, its best fit ({near.Share:P0} of the game's pixels match: a repaint?)";
                        }
                        else if (at is { } near2) offset += $"; the best fit, {near2.X},{near2.Y}, matches {near2.Share:P0}, so it's left";
                        else offset += "; the game's cel is bigger, so it's left";
                    }
                    Console.WriteLine($"    {Path.GetFileName(cel.File)}: {size} (game's {game}), {offset}");
                }
                if (placed.Count > 0) WriteOffsets(Path.Combine(dir, "meta.json"), placed);
            }
        }
        foreach (var p in cels.Problems) Console.WriteLine($"  problem: {p}");
        if (only != null)
            foreach (string name in only.Where(n => !matched.Contains(n)))
                Console.WriteLine($"  --place {name}: no costume folder or cel of an enabled mod is called that");
    }

    /// <summary>
    /// Whether a costume folder is in one of <paramref name="names"/>: a folder on disk it's in, or a run of the
    /// folders on its path from the mods folder ("WideScreenMod", "022_clring-a", "akos_02A4A050",
    /// "022_clring-a/costumes/akos_02A4A050"). The names that do go in <paramref name="matched"/>.
    /// </summary>
    private static bool Within(List<string> names, string path, string dir, HashSet<string> matched)
    {
        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool any = false;
        foreach (string raw in names)
        {
            string name = raw.Replace('\\', '/').Trim('/');
            bool on = name.Length > 0 && (("/" + path + "/").Contains("/" + name + "/", StringComparison.OrdinalIgnoreCase) ||
                      Directory.Exists(raw) && full.StartsWith(Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            if (on) { matched.Add(raw); any = true; }
        }
        return any;
    }

    /// <summary>Adds <paramref name="placed"/> to a costume folder's meta.json "cels", keeping what it has.</summary>
    private static void WriteOffsets(string meta, Dictionary<string, (int X, int Y)> placed)
    {
        CostumeCelMods.SaveOffsets(Path.GetDirectoryName(meta), placed);
        Console.WriteLine($"    wrote {placed.Count} offset{(placed.Count == 1 ? "" : "s")} to {meta}");
    }

    /// <summary>What placing did to a cel's offset: placed (none before), moved, or kept where it was.</summary>
    private static string Moved(bool given, int fromX, int fromY, int x, int y) =>
        !given ? $"placed at {x},{y}" : (fromX, fromY) == (x, y) ? $"stays at {x},{y}" : $"moved from {fromX},{fromY} to {x},{y}";

    /// <summary>
    /// Whether a cel is among <paramref name="names"/>: by its number ("44"), its file ("cel_044", "cel_044.png"), or the
    /// end of its path from the mods folder ("akos_02A4A050/cel_044", "WideScreenMod/rooms/022_clring-a/costumes/akos_02A4A050/cel_044").
    /// </summary>
    private static bool Named(List<string> names, string path, int number, HashSet<string> matched)
    {
        bool any = false;
        foreach (string raw in names)
        {
            string name = raw.Replace('\\', '/');
            if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (int.TryParse(name, out int n) && n == number ||
                path.Equals(name, StringComparison.OrdinalIgnoreCase) || path.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase))
            { matched.Add(raw); any = true; }
        }
        return any;
    }
}
