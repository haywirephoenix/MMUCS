using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using MMUCS.Core.Audio;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using Copies = System.Collections.Generic.Dictionary<string, (string Folder, MMUCS.Core.Scumm.RoomModel Room)>;

namespace MMUCS.Core;

/// <summary>
/// What each mod beside the game does and what's wrong with it, for the Modding Tools window's Check mods: what it
/// replaces (music tracks, object images, costume cels, hi-res backgrounds and object images, the 16:9 view) and the
/// files the game won't use (a name that's no room, object or cel; a picture that won't read or is the wrong size for
/// the mod's scale; a track whose audio isn't there), with the problems the loaders met. It reads the mods through the
/// game's own loaders, so it sees what the game would: a mod that's off isn't loaded and isn't checked, and where two
/// mods replace one thing the first by folder name is drawn. <c>mprobe mods</c> lists the same in more detail.
/// </summary>
public sealed class ModCheck
{
    public enum Level { Ok, Note, Warning, Problem }

    public sealed record Line(Level Level, string Text);

    /// <summary>One mod: its folder name, its title and kinds, whether it's on, and what was found.</summary>
    public sealed class Mod
    {
        public string Id { get; init; }
        public string Folder { get; init; }
        public string Name { get; init; }
        public string Version { get; init; }
        public string Category { get; init; }
        public bool Enabled { get; init; }
        public List<Line> Lines { get; } = [];
        public Level Worst => Lines.Count == 0 ? Level.Ok : Lines.Max(l => l.Level);
        internal void Add(Level level, string text) => Lines.Add(new Line(level, text));
    }

    public string ModsFolder { get; private init; }
    public List<Mod> Mods { get; } = [];
    /// <summary>What belongs to no one mod: a mods folder that isn't there, a mod.json that won't read.</summary>
    public List<Line> General { get; } = [];

    /// <summary>
    /// Checks the mods beside <paramref name="gameFile"/> against the game in <paramref name="root"/>. With
    /// <paramref name="verifyAudio"/>, every FLAC in an enabled mod is decoded and checked against its MD5 (slow).
    /// </summary>
    public static ModCheck Run(ScummBlock root, string gameFile, bool verifyAudio = false, IProgress<string> progress = null, CancellationToken cancel = default)
    {
        var check = new ModCheck { ModsFolder = GameMods.Folder(gameFile) };
        if (check.ModsFolder == null || !Directory.Exists(check.ModsFolder))
        {
            check.General.Add(new Line(Level.Note, $"There's no _mods folder beside the game{(check.ModsFolder == null ? "" : $" ({check.ModsFolder})")}."));
            return check;
        }
        var problems = new List<string>();
        var all = GameMods.Load(gameFile, problems);
        foreach (var m in all)
        {
            var root0 = m.Json.RootElement;
            string Str(string key) => root0.ValueKind == System.Text.Json.JsonValueKind.Object && root0.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            check.Mods.Add(new Mod { Id = m.Name, Folder = m.Folder, Name = Str("name") ?? m.Name, Version = Str("version") ?? "", Category = ModRepository.CategoryOf(m), Enabled = m.Enabled });
        }
        Mod Of(string name) => check.Mods.FirstOrDefault(x => x.Id == name);
        // A loader's problem names its mod first ("Mod: …", "Mod/mod.json: …").
        // Every loader reads the mods' mod.json again, so each problem is said once.
        var said = new HashSet<string>(StringComparer.Ordinal);
        void Problems(IEnumerable<string> list, Level level = Level.Problem)
        {
            foreach (var p in list)
            {
                if (!said.Add(p)) continue;
                var owner = check.Mods.Where(x => p.StartsWith(x.Id + ":", StringComparison.Ordinal) || p.StartsWith(x.Id + "/", StringComparison.Ordinal))
                    .OrderByDescending(x => x.Id.Length).FirstOrDefault();
                if (owner != null) owner.Add(level, p[owner.Id.Length..].TrimStart(':', ' '));
                else check.General.Add(new Line(level, p));
            }
        }
        Problems(problems);

        progress?.Report("reading the game's rooms");
        var rooms = new Dictionary<string, RoomModel>(StringComparer.OrdinalIgnoreCase);
        var costumes = new Dictionary<string, ScummBlock>(StringComparer.OrdinalIgnoreCase);
        // The export's folders for a room's later copies (the same room on the other disc, "003_icons_comi.la2"),
        // with the folder the game reads for every copy: the mods' pictures there are never drawn.
        var copies = new Copies(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, room, folder, baseName) in ScummExporters.RoomFolders(root))
        {
            if (folder == baseName) rooms.TryAdd(folder, room);
            else copies[folder] = (baseName, room);
        }
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            cancel.ThrowIfCancellationRequested();
            foreach (var akos in lflf.Children.Where(c => c.Tag == ScummTag.AKOS))
                if (CostumeCelMods.FolderOf(akos) is { } f) costumes.TryAdd(f.Replace('\\', '/'), akos);
        }

        foreach (var mod in check.Mods.Where(x => !x.Enabled))
            mod.Add(Level.Note, "Off: the game doesn't load it, so it isn't checked.");
        foreach (var (mod, m) in check.Mods.Zip(all).Where(p => p.First.Enabled))
        {
            if (m.Widescreen) mod.Add(Level.Ok, "Turns on the 16:9 view.");
            if (m.PirateSong) mod.Add(Level.Ok, "Plays the pirate song in room 52 whatever the text's language.");
        }

        progress?.Report("music");
        Music(check, gameFile, verifyAudio, Of, Problems, progress, cancel);
        cancel.ThrowIfCancellationRequested();
        progress?.Report("object images");
        ObjectImages(check, gameFile, rooms, copies, Of, Problems);
        cancel.ThrowIfCancellationRequested();
        progress?.Report("costume cels");
        CostumeCels(check, gameFile, costumes, Of, Problems, cancel);
        cancel.ThrowIfCancellationRequested();
        progress?.Report("hi-res images");
        HiRes(check, gameFile, rooms, copies, all, Of, Problems);

        foreach (var (mod, m) in check.Mods.Zip(all).Where(p => p.First.Enabled && p.First.Lines.Count == 0))
            mod.Add(Level.Note, "Nothing the game uses: no tracks, no rooms/ folder and no widescreen switch.");
        return check;
    }

    private static void Music(ModCheck check, string gameFile, bool verify, Func<string, Mod> of, Action<IEnumerable<string>, Level> problems, IProgress<string> progress, CancellationToken cancel)
    {
        var music = MusicMods.Load(gameFile);
        foreach (string name in music.Mods)
        {
            if (of(name) is not { Enabled: true } mod) continue;
            int replaced = music.Tracks.Values.Count(t => t.Mod == name);
            int missing = music.Missing.Count(m => m.StartsWith(name + ":", StringComparison.Ordinal));
            mod.Add(replaced > 0 ? Level.Ok : Level.Note, replaced == 0 && missing > 0
                ? $"Replaces no music tracks yet: none of its {missing} tracks has its audio file under music/, so the game's own play."
                : $"Replaces {replaced} music track{(replaced == 1 ? "" : "s")}" + (missing > 0 ? $"; {missing} more have no audio file under music/ yet, so the game's own play." : "."));
            // A mod shared without its audio misses every track: the first few say which files it wants.
            const int Shown = 8;
            foreach (var m in music.Missing.Where(m => m.StartsWith(name + ":", StringComparison.Ordinal)).Take(Shown))
                mod.Add(Level.Note, $"No audio for {m[(name.Length + 1)..].Trim()}");
            if (missing > Shown) mod.Add(Level.Note, $"…and {missing - Shown} more (the mod's mod.json names each file; mprobe mods lists them all).");
        }
        problems(music.Problems, Level.Problem);
        if (!verify) return;
        foreach (var mod in check.Mods.Where(m => m.Enabled))
        {
            var files = Directory.EnumerateFiles(mod.Folder, "*.flac", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
            int bad = 0;
            foreach (var file in files)
            {
                cancel.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(mod.Folder, file).Replace('\\', '/');
                progress?.Report($"checking {mod.Id}/{rel}");
                try
                {
                    if (Flac.Open(file).Verify()) continue;
                    mod.Add(Level.Problem, $"{rel}: the audio doesn't match the MD5 its FLAC carries (a damaged or altered file).");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    mod.Add(Level.Problem, $"{rel}: won't decode: {ex.Message}");
                }
                bad++;
            }
            if (files.Count > 0 && bad == 0) mod.Add(Level.Ok, $"All {files.Count} FLAC files decode to their MD5.");
        }
    }

    private static void ObjectImages(ModCheck check, string gameFile, Dictionary<string, RoomModel> rooms, Copies copies, Func<string, Mod> of, Action<IEnumerable<string>, Level> problems)
    {
        var images = ObjectImageMods.Load(gameFile);
        foreach (string name in images.Mods)
        {
            if (of(name) is not { } mod) continue;
            string under = Path.Combine(mod.Folder, "rooms");
            int shown = 0;
            var copyFolders = new SortedSet<string>(StringComparer.Ordinal);
            // The PNGs, and the packs (ModPack), which are checked as a sheet is.
            var files = Directory.EnumerateFiles(under, "*.png", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(under, ModPack.FileName, SearchOption.AllDirectories));
            foreach (var png in files.Order(StringComparer.Ordinal))
            {
                var parts = Path.GetRelativePath(under, png).Split(Path.DirectorySeparatorChar);
                // Costume cels are checked with their costumes.
                if (parts is [_, "costumes", ..]) continue;
                string rel = Path.GetRelativePath(mod.Folder, png).Replace('\\', '/');
                if (parts.Length != 3 || parts[1] != "objects") { mod.Add(Level.Warning, $"{rel}: not used: an object image goes at rooms/<room>/objects/<file>.png."); continue; }
                if (copies.ContainsKey(parts[0])) { copyFolders.Add(parts[0]); continue; }
                if (!rooms.TryGetValue(parts[0], out var room)) { mod.Add(Level.Warning, $"{rel}: not used: the game has no room folder called {parts[0]}."); continue; }
                if (ModSheets.IsSheet(png) || Path.GetFileName(png) == ModPack.FileName)
                {
                    // A sheet or a pack (ModSheets): the images it gives that have no PNG of their own.
                    string dir = Path.GetDirectoryName(png);
                    foreach (string frameFile in ModSheets.In(dir).Frames.Where(f => f.Value.Picture == png && !File.Exists(Path.Combine(dir, f.Key))).Select(f => f.Key))
                    {
                        var on = room.Objects.SelectMany(o => Enumerable.Range(0, Math.Max(1, o.ImageCount)).Select(f => (o, f)))
                            .FirstOrDefault(t => ScummExporters.ObjectFrameFile(t.o, t.f) == frameFile);
                        if (on.o == null) mod.Add(Level.Warning, $"{rel}: {frameFile} not used: no object image of room {room.RoomNo} is called that.");
                        else if (images.Find(room, on.o, on.f) is { } drawn && drawn.File == Path.Combine(dir, frameFile)) shown++;
                    }
                    continue;
                }
                var hit = room.Objects.SelectMany(o => Enumerable.Range(0, Math.Max(1, o.ImageCount)).Select(f => (o, f)))
                    .FirstOrDefault(t => ScummExporters.ObjectFrameFile(t.o, t.f) == parts[2]);
                if (hit.o == null) { mod.Add(Level.Warning, $"{rel}: not used: no object image of room {room.RoomNo} is called {parts[2]}."); continue; }
                if (PngSize(png) is null) { mod.Add(Level.Warning, $"{rel}: won't read as a PNG."); continue; }
                if (images.Find(room, hit.o, hit.f) is { } found && found.File != png) mod.Add(Level.Note, $"{rel}: {found.Mod}'s image of this object is drawn instead (it comes first).");
                else shown++;
            }
            foreach (string folder in copyFolders) CopyFolder(copies, mod, mod.Folder, folder);
            mod.Add(shown > 0 ? Level.Ok : Level.Note, $"Replaces {shown} object image{(shown == 1 ? "" : "s")}.");
        }
        problems(images.Problems, Level.Problem);
    }

    private static void CostumeCels(ModCheck check, string gameFile, Dictionary<string, ScummBlock> costumes, Func<string, Mod> of, Action<IEnumerable<string>, Level> problems, CancellationToken cancel)
    {
        var cels = CostumeCelMods.Load(gameFile);
        var scales = GameMods.Load(gameFile).GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First().Scale);
        foreach (string name in cels.Mods)
        {
            if (of(name) is not { } mod) continue;
            int count = 0, folders = 0;
            // The scales its cels are drawn at: the mod's, or a sheet's own.
            var drawnAt = new SortedSet<int>();
            foreach (var dir in Directory.EnumerateDirectories(Path.Combine(mod.Folder, "rooms"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                cancel.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(mod.Folder, dir).Replace('\\', '/');
                var parts = rel.Split('/');
                if (parts.Length != 4 || parts[2] != "costumes") continue;
                if (!costumes.TryGetValue(rel, out var akos)) { mod.Add(Level.Warning, $"{rel}: not used: the game has no costume exported there."); continue; }
                var d = AkosParser.Parse(akos);
                cels.Apply(d, akos);
                var found = cels.Find(akos).Values.Where(c => c.Mod == name).ToList();
                // The cels its sheets give (ModSheets): no PNG of their own.
                foreach (var cel in found.Where(c => Path.GetDirectoryName(c.File) == dir && !File.Exists(c.File)))
                    if (cel.Number >= d.CelOffsets.Length) mod.Add(Level.Warning, $"{rel}/{Path.GetFileName(ModSheets.Find(cel.File)?.Picture)}: {Path.GetFileName(cel.File)} not used: the costume has {d.CelOffsets.Length} cels.");
                    else if (d.ModCels?.ContainsKey(cel.Number) == true) { count++; drawnAt.Add(cel.Scale); }
                foreach (var file in Directory.EnumerateFiles(dir, "*.png").Order(StringComparer.Ordinal))
                {
                    if (ModSheets.IsSheet(file)) continue;
                    var cel = found.FirstOrDefault(c => c.File == file);
                    string fileRel = $"{rel}/{Path.GetFileName(file)}";
                    if (cel == null)
                        mod.Add(Level.Warning, cels.Find(akos).Values.Any(c => Path.GetFileName(c.File) == Path.GetFileName(file))
                            ? $"{fileRel}: another mod's cel is drawn instead (it comes first)."
                            : $"{fileRel}: not used: a cel is called cel_NNN.png.");
                    else if (cel.Number >= d.CelOffsets.Length) mod.Add(Level.Warning, $"{fileRel}: not used: the costume has {d.CelOffsets.Length} cels.");
                    else if (d.ModCels?.ContainsKey(cel.Number) == true) { count++; drawnAt.Add(cel.Scale); }
                }
                folders++;
            }
            // A hi-res mod without costumes is one of backgrounds and object images: its own line says so.
            int scale = scales.GetValueOrDefault(name, 1);
            if (scale > 1 && folders == 0) continue;
            mod.Add(count > 0 ? Level.Ok : Level.Note, scale > 1
                ? $"Replaces {count} costume cel{(count == 1 ? "" : "s")} in {folders} costume{(folders == 1 ? "" : "s")} at ×{(drawnAt.Count > 0 ? string.Join("/×", drawnAt) : scale)} (drawn over any palette mod's)."
                : $"Replaces {count} costume cel{(count == 1 ? "" : "s")} in {folders} costume{(folders == 1 ? "" : "s")}.");
        }
        problems(cels.Problems, Level.Problem);
    }

    private static void HiRes(ModCheck check, string gameFile, Dictionary<string, RoomModel> rooms, Copies copies, List<GameMods.Mod> all, Func<string, Mod> of, Action<IEnumerable<string>, Level> problems)
    {
        var hires = HiResMods.Load(gameFile);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var backgrounds = new Dictionary<string, int>();
        var objects = new Dictionary<string, int>();
        foreach (var room in rooms.Values)
        {
            if (hires.Background(room) is { } bg && used.Add(bg.File))
            {
                backgrounds[bg.Mod] = backgrounds.GetValueOrDefault(bg.Mod) + 1;
                // The background covers the room at the mod's scale; another size is stretched to it.
                if (PngSize(bg.File) is not { } size) of(bg.Mod)?.Add(Level.Warning, $"{Rel(bg)}: won't read as a PNG.");
                else if (size != (room.Width * bg.Scale, room.Height * bg.Scale))
                    of(bg.Mod)?.Add(Level.Warning, $"{Rel(bg)}: {size.W}×{size.H}, but room {room.RoomNo} is {room.Width}×{room.Height}, so at ×{bg.Scale} it should be {room.Width * bg.Scale}×{room.Height * bg.Scale}. It's stretched to fit.");
            }
            foreach (var obj in room.Objects)
                for (int f = 0; f < Math.Max(1, obj.ImageCount); f++)
                    if (hires.Object(room, obj, f) is { } o && used.Add(o.File))
                    {
                        objects[o.Mod] = objects.GetValueOrDefault(o.Mod) + 1;
                        if (File.Exists(o.File) && PngSize(o.File) is null) of(o.Mod)?.Add(Level.Warning, $"{Rel(o)}: won't read as a PNG.");
                    }
        }
        foreach (string name in hires.Mods)
        {
            if (of(name) is not { } mod) continue;
            var m = all.First(x => x.Name == name);
            int b = backgrounds.GetValueOrDefault(name), o = objects.GetValueOrDefault(name);
            mod.Lines.Insert(0, new Line(b + o > 0 ? Level.Ok : Level.Note,
                $"Hi-res ×{m.Scale}: {b} room background{(b == 1 ? "" : "s")} and {o} object image{(o == 1 ? "" : "s")}."));
            var copyFolders = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var png in Directory.EnumerateFiles(Path.Combine(m.Folder, "rooms"), "*.png", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                if (used.Contains(png) || png.Contains(Path.DirectorySeparatorChar + "costumes" + Path.DirectorySeparatorChar) || ModSheets.IsSheet(png)) continue;
                string rel = Path.GetRelativePath(m.Folder, png).Replace('\\', '/');
                string folder = rel.Split('/')[1];
                if (copies.ContainsKey(folder)) { copyFolders.Add(folder); continue; }
                mod.Add(Level.Warning, hires.Background(RoomOf(folder)) is { } bg && bg.File != png || ObjectDrawnFrom(hires, RoomOf(folder), rel) is { } other && other != png
                    ? $"{rel}: not drawn: another mod's picture of it comes first."
                    : $"{rel}: not drawn: it names no room or object.");
            }
            foreach (string folder in copyFolders) CopyFolder(copies, mod, m.Folder, folder);
            string unplaced = Path.Combine(m.Folder, "_unplaced");
            if (Directory.Exists(unplaced) && Directory.EnumerateFiles(unplaced).Count() is var left and > 0)
                mod.Add(Level.Note, $"_unplaced holds {left} image{(left == 1 ? "" : "s")} that matched no room or object: sort {(left == 1 ? "it" : "them")} by hand.");
        }
        problems(hires.Problems, Level.Problem);

        RoomModel RoomOf(string folder) => rooms.GetValueOrDefault(folder);
        string Rel(HiResMods.Image image) => of(image.Mod) is { } mod ? Path.GetRelativePath(mod.Folder, image.File).Replace('\\', '/') : image.File;
    }

    /// <summary>One line for a mod's folder named for a room's later copy: none of its pictures are used.</summary>
    private static void CopyFolder(Copies copies, Mod mod, string modFolder, string folder)
    {
        var (first, room) = copies[folder];
        int count = Directory.EnumerateFiles(Path.Combine(modFolder, "rooms", folder), "*.png", SearchOption.AllDirectories).Count();
        mod.Add(Level.Warning, $"rooms/{folder}: not used ({count} picture{(count == 1 ? "" : "s")}): it's the export's folder for room {room.RoomNo}'s " +
                               $"copy on the other disc, and the game draws rooms/{first} for both. Delete it, or move anything only it has into rooms/{first}.");
    }

    /// <summary>The file the hi-res mods draw for the object image at <paramref name="rel"/> (rooms/&lt;room&gt;/objects/&lt;file&gt;), or null.</summary>
    private static string ObjectDrawnFrom(HiResMods hires, RoomModel room, string rel)
    {
        var parts = rel.Split('/');
        if (room == null || parts.Length != 4 || parts[2] != "objects") return null;
        foreach (var obj in room.Objects)
            for (int f = 0; f < Math.Max(1, obj.ImageCount); f++)
                if (ScummExporters.ObjectFrameFile(obj, f) == parts[3]) return hires.Object(room, obj, f)?.File;
        return null;
    }

    /// <summary>A PNG's width and height from its header, without decoding it; null when it isn't a PNG.</summary>
    public static (int W, int H)? PngSize(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> head = stackalloc byte[24];
            if (stream.ReadAtLeast(head, 24, throwOnEndOfStream: false) < 24) return null;
            if (head[0] != 0x89 || head[1] != (byte)'P' || head[2] != (byte)'N' || head[3] != (byte)'G' || head[12] != (byte)'I' || head[13] != (byte)'H') return null;
            int w = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[16..]);
            int h = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[20..]);
            return w > 0 && h > 0 ? (w, h) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
