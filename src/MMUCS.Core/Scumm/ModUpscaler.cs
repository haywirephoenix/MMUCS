using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;

namespace MMUCS.Core.Scumm;

/// <summary>
/// Makes a hi-res mod from the loaded game with a neural upscaler (<see cref="NeuralUpscaler"/>), no export needed: each
/// room's background (<c>rooms/&lt;room&gt;/background.png</c>), each room's object images as sprite sheets
/// (<c>rooms/&lt;room&gt;/objects/sheet.png</c>), the inventory icons and cursors as their own sheet
/// (<c>rooms/003_icons/objects/icons.png</c>) and each costume's cels as sprite sheets
/// (<c>rooms/&lt;room&gt;/costumes/akos_&lt;offset&gt;/sheet.png</c>), each sheet with its <c>.sheet.json</c>, laid out as the
/// export lays them out (<see cref="SpriteSheet"/>) and read by the game as they are (<see cref="ModSheets"/>). The mod's
/// mod.json gets the scale, which is the scale the game draws its backgrounds at.
/// </summary>
/// <remarks>
/// The icons room (<see cref="IconsRoom"/>) has no background, only objects: the icons (<see cref="IsIcon"/>), which are
/// drawn in a style of their own and so are a job of their own (<see cref="Kind.Icons"/>), and the inventory's backdrop,
/// a background in all but name, which goes with the backgrounds. The logo room (<see cref="LogoRoom"/>) is never shown:
/// its background and objects are left out, though its costumes (the verb coin's among them) are drawn everywhere. The
/// low-resolution rooms (<see cref="LowResRooms"/>) are meant to look low-res, so nothing of theirs is upscaled.
/// </remarks>
/// <remarks>
/// A room or costume the game has twice (once per disc) is done once: a mod names it once for both. Something already in
/// the mod is skipped unless <see cref="Options.Force"/>, so a run can stop and carry on, or go in chunks
/// (<see cref="Options.Start"/>, <see cref="Options.Limit"/>). Pictures go to the upscaler in batches, so its model is
/// loaded once a batch rather than once a picture.
/// </remarks>
public static class ModUpscaler
{
    public enum Kind { Background, Objects, Costume, Icons }

    /// <summary>The room that holds the inventory's icons, its cursors and its backdrop as objects (003_icons).</summary>
    public const int IconsRoom = 3;

    /// <summary>The room the game starts in (001_logo): its background and objects never reach the screen; its costumes do.</summary>
    public const int LogoRoom = 1;

    /// <summary>Rooms meant to look low-res: their background, objects and costumes are all left out.</summary>
    public static readonly IReadOnlySet<int> LowResRooms = new HashSet<int> { 73, 76 };

    /// <summary>The largest an icon is either way, in game pixels: the icons and cursors are 80×56 at most, the inventory's backdrop 640×472.</summary>
    public const int IconMaxSize = 160;

    /// <summary>Whether <paramref name="obj"/> is icon-sized rather than a backdrop; what it means only in the <see cref="IconsRoom"/>.</summary>
    public static bool IsIcon(RoomObject obj) => obj.Width <= IconMaxSize && obj.Height <= IconMaxSize;

    /// <summary>The sheet the icons go on, beside the room's own objects sheet in the same folder.</summary>
    public const string IconsSheetName = "icons";

    /// <summary>
    /// Something to upscale: what it is, its name for lists ("001_logo background"), the mod file that says it's done (a
    /// background, or a sheet's first page), and the room or costume it's drawn from.
    /// </summary>
    public sealed record Job(Kind Kind, string Name, string Output, RoomModel Room, ScummBlock Akos);

    /// <summary>How to run: the upscaler, its program, model and scale; whether to redo what's there; a chunk of the jobs.</summary>
    public sealed record Options(NeuralUpscaler Upscaler, string Program, string Model, int Scale, bool Force = false, int Start = 0, int? Limit = null);

    /// <summary>
    /// One job done: its place in the list, the list's length, the job, the pictures written (a background, or a sheet's
    /// pages), their sizes, how long its batch took, and why it failed or was skipped; <paramref name="Redone"/> when it was
    /// in the mod already but made from an export before one of its fixes (<see cref="MadeFromOldExport"/>).
    /// </summary>
    public sealed record Progress(int Index, int Count, Job Job, int Pictures, string Size, TimeSpan Time, string Error = null, bool Skipped = false,
        bool Redone = false);

    /// <summary>The most pictures sent to the upscaler at once.</summary>
    public const int BatchPictures = 24;

    /// <summary>
    /// The jobs for <paramref name="root"/>: per room its background and object sheets (in the icons room, only what isn't
    /// an icon), then its costumes' sheets; with <paramref name="icons"/>, the icons room's icons as a sheet of their own.
    /// </summary>
    public static List<Job> Plan(ScummBlock root, bool backgrounds, bool objects, bool costumes, bool icons = false)
    {
        var jobs = new List<Job>();
        var rooms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var costumeFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (lflf, room, _, baseName) in ScummExporters.RoomFolders(root))
        {
            if (LowResRooms.Contains(room.RoomNo)) continue;
            if (rooms.Add(baseName) && room.RoomNo != LogoRoom)
            {
                if (backgrounds && room.Width > 0 && room.Height > 0)
                    jobs.Add(new Job(Kind.Background, $"{baseName} background", $"rooms/{baseName}/background.png", room, null));
                if (objects && ObjectsOf(room, Kind.Objects).Any())
                    jobs.Add(new Job(Kind.Objects, $"{baseName} objects", $"rooms/{baseName}/objects/{SheetPicture(0)}", room, null));
                if (icons && ObjectsOf(room, Kind.Icons).Any())
                    jobs.Add(new Job(Kind.Icons, $"{baseName} icons", $"rooms/{baseName}/objects/{SpriteSheet.PagePicture(IconsSheetName, 0)}", room, null));
            }
            if (!costumes) continue;
            foreach (var akos in lflf.Children.Where(c => c.Tag == ScummTag.AKOS))
                if (CostumeCelMods.FolderOf(akos)?.Replace('\\', '/') is { } folder && costumeFolders.Add(folder))
                    jobs.Add(new Job(Kind.Costume, folder["rooms/".Length..], $"{folder}/{SheetPicture(0)}", room, akos));
        }
        return jobs;
    }

    private static string SheetPicture(int page) => SpriteSheet.PagePicture(ScummExporters.SheetName, page);

    /// <summary>
    /// A room's objects with images that a job of <paramref name="kind"/> (<see cref="Kind.Objects"/> or
    /// <see cref="Kind.Icons"/>) draws: in the icons room the icons are the Icons job's and the rest the Objects job's;
    /// elsewhere all are the Objects job's.
    /// </summary>
    private static IEnumerable<RoomObject> ObjectsOf(RoomModel room, Kind kind) => room.Objects.Where(o => o.ImageCount > 0 &&
        (room.RoomNo == IconsRoom ? IsIcon(o) == (kind == Kind.Icons) : kind == Kind.Objects));

    /// <summary>The stem of a job's sheet pictures ("sheet", or "icons" for the icons).</summary>
    private static string SheetStem(Job job) => job.Kind == Kind.Icons ? IconsSheetName : ScummExporters.SheetName;

    /// <summary>
    /// Whether <paramref name="job"/> is already in the mod at <paramref name="modFolder"/>: its picture is there, or its
    /// folder is packed (<see cref="ModPack"/>) and the pack has it, a sheet by its picture's name or an image of its own;
    /// but not a pack made from an export before one of its fixes (<see cref="MadeFromOldExport"/>).
    /// </summary>
    public static bool IsDone(string modFolder, Job job)
    {
        string file = Path.Combine(modFolder, job.Output);
        if (File.Exists(file)) return true;
        string pack = Path.Combine(Path.GetDirectoryName(file), ModPack.FileName);
        if (!File.Exists(pack)) return false;
        string name = Path.GetFileName(file);
        try
        {
            var packed = ModPack.Open(pack);
            return (packed.Sheets.Any(s => string.Equals(s.Picture, name, StringComparison.OrdinalIgnoreCase)) ||
                    packed.Entries.Any(e => !e.FromSheet && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))) &&
                   !MadeFromOldExport(packed, job);
        }
        // A pack that won't read doesn't count: the job is done again, beside it.
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Whether a job's pack in the mod at <paramref name="modFolder"/> was made from an export before one of its fixes
    /// (<see cref="ExportFixes"/>): a costume pack older than version 3 made with the palette's black see-through
    /// (<see cref="SeeThroughBlack"/>), or an objects pack older than version 4 with an image in the wrong palette
    /// (<see cref="ObjectPalettes"/>). The job is upscaled again, beside the pack (whose old images packing the folder then
    /// takes out).
    /// </summary>
    public static bool MadeFromOldExport(string modFolder, Job job)
    {
        string pack = Path.Combine(modFolder, Path.GetDirectoryName(job.Output) ?? "", ModPack.FileName);
        if (!File.Exists(pack)) return false;
        try { return MadeFromOldExport(ModPack.Open(pack), job); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static bool MadeFromOldExport(ModPack pack, Job job) => job.Kind switch
    {
        Kind.Costume => !pack.BlackChecked && job.Akos != null &&
                        SeeThroughBlack.Check(AkosParser.Parse(job.Akos), Path.GetDirectoryName(pack.Path), pack) is { MadeSeeThrough: true },
        Kind.Objects => !pack.PalettesChecked && ObjectPalettes.Check(job.Room, pack) is { Count: > 0 },
        _ => false,
    };

    /// <summary>A picture to upscale and write: its file in the mod, its pixels, and its layout (a sheet's; null for a background).</summary>
    private sealed record Picture(string File, RgbaImage Image, SpriteSheet.Layout Layout);

    /// <summary>
    /// Upscales <paramref name="jobs"/> (from <see cref="Options.Start"/>, at most <see cref="Options.Limit"/>) into
    /// <paramref name="modFolder"/>, reporting each as it's done. One that fails is reported and the rest go on.
    /// </summary>
    public static async Task RunAsync(IReadOnlyList<Job> jobs, string modFolder, Options options, Action<Progress> report, CancellationToken token = default)
    {
        GameMods.SetScale(modFolder, options.Scale);
        int end = options.Limit is int limit ? Math.Min(jobs.Count, options.Start + limit) : jobs.Count;
        var batch = new List<(int Index, Job Job, List<Picture> Pictures)>();
        var redone = new HashSet<int>(); // jobs in the mod already, made from the export that made black see-through
        bool batchOpaque = false;

        async Task FlushAsync()
        {
            if (batch.Count == 0) return;
            var items = batch.ToList();
            batch.Clear();
            var all = items.SelectMany(b => b.Pictures).ToList();
            var sw = Stopwatch.StartNew();
            List<uint[]> made;
            try
            {
                var input = all.Select(p => (NeuralUpscaler.ToArgb(p.Image.Data, p.Image.Width * p.Image.Height), p.Image.Width, p.Image.Height)).ToList();
                made = await Task.Run(() => options.Upscaler.Upscale(options.Program, input, options.Model, options.Scale, token, batchOpaque), token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException
                                         or System.ComponentModel.Win32Exception)
            {
                foreach (var (index, job, pictures) in items)
                    report(new Progress(index, jobs.Count, job, 0, "", sw.Elapsed, ex.Message));
                return;
            }
            var each = TimeSpan.FromTicks(sw.Elapsed.Ticks / items.Count);
            int k = 0;
            foreach (var (index, job, pictures) in items)
            {
                string error = null;
                try
                {
                    foreach (var p in pictures)
                    {
                        int s = options.Scale;
                        Save(modFolder, p, new RgbaImage(p.Image.Width * s, p.Image.Height * s, NeuralUpscaler.ToRgba(made[k++])));
                    }
                    if (job.Kind != Kind.Background) RemoveStalePages(modFolder, job, pictures.Count);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = $"Couldn't write: {ex.Message}"; }
                var first = pictures[0].Image;
                string size = $"{first.Width}×{first.Height} → {first.Width * options.Scale}×{first.Height * options.Scale}" +
                              (pictures.Count > 1 ? $" (+{pictures.Count - 1} page{(pictures.Count == 2 ? "" : "s")})" : "");
                report(new Progress(index, jobs.Count, job, error == null ? pictures.Count : 0, size, each, error, Redone: redone.Contains(index)));
            }
        }

        for (int i = options.Start; i < end; i++)
        {
            token.ThrowIfCancellationRequested();
            var job = jobs[i];
            if (!options.Force && IsDone(modFolder, job))
            {
                report(new Progress(i, jobs.Count, job, 0, "", TimeSpan.Zero, Skipped: true));
                continue;
            }
            if (!options.Force && MadeFromOldExport(modFolder, job)) redone.Add(i);
            List<Picture> pictures;
            try { pictures = await DrawAsync(job, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"Upscale: {job.Name}: {ex.Message}");
                report(new Progress(i, jobs.Count, job, 0, "", TimeSpan.Zero, $"Couldn't draw it: {ex.Message}"));
                continue;
            }
            if (pictures.Count == 0)
            {
                report(new Progress(i, jobs.Count, job, 0, "", TimeSpan.Zero, "Nothing to draw.", Skipped: true));
                continue;
            }
            bool opaque = job.Kind == Kind.Background;
            if (batch.Count > 0 && (opaque != batchOpaque || batch.Sum(b => b.Pictures.Count) + pictures.Count > BatchPictures)) await FlushAsync();
            batchOpaque = opaque;
            batch.Add((i, job, pictures));
        }
        await FlushAsync();
    }

    /// <summary>The pictures a job upscales, at the game's size: a background, or the sheets of a room's object images or a costume's cels.</summary>
    private static async Task<List<Picture>> DrawAsync(Job job, CancellationToken token)
    {
        var room = job.Room;
        string roomFolder = ScummExporters.RoomFolderName(room);
        switch (job.Kind)
        {
            case Kind.Background:
            {
                // cacheDisabled: keep every room's full-colour image out of the RAM cache.
                var bg = await ScummBackgroundCache.GetCachedBackgroundAsync(room.RoomNo, room.Rmhd, room.Room, cacheDisabled: true, 0, token);
                return bg.ExecutedImage == null ? [] : [new Picture(job.Output, bg.ExecutedImage, null)];
            }
            case Kind.Objects or Kind.Icons:
            {
                var frames = new List<SpriteSheet.Frame>();
                foreach (var obj in ObjectsOf(room, job.Kind))
                {
                    token.ThrowIfCancellationRequested();
                    await ScummExporters.ExportObjectAsync(room, obj, null, token,
                        (frame, image) => frames.Add(new SpriteSheet.Frame($"rooms/{roomFolder}/objects/{ScummExporters.ObjectFrameFile(obj, frame)}", image)),
                        files: false);
                }
                return Sheets(Path.GetDirectoryName(job.Output), SheetStem(job), "objects", frames, anchored: false);
            }
            default:
            {
                var akos = await Task.Run(() => AkosParser.Parse(job.Akos), token);
                string folder = Path.GetDirectoryName(job.Output).Replace('\\', '/');
                var frames = new List<SpriteSheet.Frame>();
                await ScummExporters.ExportCelsAsync(akos, new CelExportConfig(), null, token, (i, image) =>
                {
                    var info = i < akos.CelInfos.Length ? akos.CelInfos[i] : default;
                    frames.Add(new SpriteSheet.Frame($"{folder}/{ScummExporters.CelFile(i)}", image, info.RelX, info.RelY));
                }, files: false);
                return Sheets(folder, SheetStem(job), "costume", frames, anchored: true);
            }
        }
    }

    private static List<Picture> Sheets(string folder, string stem, string kind, List<SpriteSheet.Frame> frames, bool anchored)
    {
        var byFile = frames.ToDictionary(f => f.File, StringComparer.Ordinal);
        var pages = SpriteSheet.Arrange(frames, kind, anchored);
        return [.. pages.Select((layout, p) => new Picture($"{folder.Replace('\\', '/')}/{SpriteSheet.PagePicture(stem, p)}", SpriteSheet.Draw(layout, byFile), layout))];
    }

    /// <summary>Writes an upscaled picture (and a sheet's layout beside it) into the mod, each whole or not at all.</summary>
    private static void Save(string modFolder, Picture picture, RgbaImage upscaled)
    {
        string file = Path.Combine(modFolder, picture.File);
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        string part = file + ".part";
        upscaled.SavePng(part);
        File.Move(part, file, overwrite: true);
        if (picture.Layout != null) SpriteSheet.WriteLayout(SpriteSheet.LayoutOf(file), picture.Layout);
    }

    /// <summary>Removes a sheet's pages past <paramref name="pages"/> left by an earlier run, which the game would otherwise still read.</summary>
    private static void RemoveStalePages(string modFolder, Job job, int pages)
    {
        string folder = Path.Combine(modFolder, Path.GetDirectoryName(job.Output));
        for (int p = pages; ; p++)
        {
            string file = Path.Combine(folder, SpriteSheet.PagePicture(SheetStem(job), p));
            if (!File.Exists(file)) return;
            File.Delete(file);
            File.Delete(SpriteSheet.LayoutOf(file));
        }
    }
}
