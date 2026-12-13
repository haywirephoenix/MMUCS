using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;

/// <summary>What a batch export should produce.</summary>
public sealed class ExportOptions
{
    public bool Backgrounds { get; set; } = true;
    public bool Objects { get; set; } = true;
    public bool Costumes { get; set; } = true;
    /// <summary>Decompiled SCUMM source for every script, as a tree under scripts/.</summary>
    public bool Scripts { get; set; }
    /// <summary>Keep each line's byte offset in the scripts' left margin.</summary>
    public bool ScriptOffsets { get; set; }
    /// <summary>Room data as JSON under data/ (objects, walkboxes, costumes), for tools/mroom.</summary>
    public bool RoomData { get; set; }
    /// <summary>SMUSH cutscene frames under video/ (see <see cref="Smush.SmushExporter"/>). Needs <see cref="GameFile"/>.</summary>
    public bool Cutscenes { get; set; }
    /// <summary>Music and speech from the .bun bundles under music/ and voice/ (see <see cref="Audio.AudioExporter"/>). Needs <see cref="GameFile"/>.</summary>
    public bool Audio { get; set; }
    /// <summary>The NUT fonts as glyph PNGs plus metrics under font/ (see <see cref="Fonts.FontPack"/>). Needs <see cref="GameFile"/>.</summary>
    public bool Fonts { get; set; }
    /// <summary>The project's first resource file (COMI.LA0); cutscenes and bundles are found beside it or in its resource folder.</summary>
    public string GameFile { get; set; }

    /// <summary>Write one background per room palette instead of only the default palette.</summary>
    public bool AllBackgroundPalettes { get; set; }

    /// <summary>
    /// Each costume's cels and each room's object images as sprite sheets (<see cref="SpriteSheet"/>) in place of a PNG
    /// apiece: costumes/akos_&lt;offset&gt;/sheet.png and objects/sheet.png, each with its .sheet.json, to upscale together
    /// and cut back into a hi-res mod (<see cref="SheetUnpacker"/>).
    /// </summary>
    public bool Sheets { get; set; } = true;

    /// <summary>Shading options applied to costume cels (same as the AKOS viewer's shader).</summary>
    public CelExportConfig CelConfig { get; set; } = new();
}

public readonly record struct ExportProgress(int Done, int Total, string Current);

public sealed record ExportSummary(int FilesWritten, int Failures, TimeSpan Elapsed, bool Cancelled, string OutputFolder);

/// <summary>
/// Batch PNG export of a loaded project. Layout:
/// <code>
/// out/rooms/009_cannon/background.png            (or background_pal1.png … with AllBackgroundPalettes)
/// out/rooms/009_cannon/objects/003_cannon-grate_f0.png
/// out/rooms/009_cannon/costumes/akos_00BE5A10/cel_000.png
///   with Sheets, in place of those: out/rooms/009_cannon/objects/sheet.png and
///   out/rooms/009_cannon/costumes/akos_00BE5A10/sheet.png (each with sheet.sheet.json, more pages sheet_p1.png…)
/// out/scripts/global/script_0006.scumm
/// out/scripts/rooms/009_cannon/entry.scumm, exit.scumm, local_2006.scumm
/// out/scripts/rooms/009_cannon/objects/0123_cannon-grate.scumm
/// </code>
/// Rooms that appear in more than one file (e.g. per-disc copies) get the file name appended.
/// Individual failures are logged and counted; they don't stop the export.
/// </summary>
public class ScummExporters
{
    /// <summary>A room to export; <paramref name="BaseName"/> is its folder name without a per-disc suffix.</summary>
    private sealed record RoomJob(RoomModel Room, string Folder, string BaseName, List<ScummBlock> Costumes);

    public static async Task<ExportSummary> ExportProjectAsync(
        ScummBlock root,
        string outputFolder,
        ExportOptions options,
        IProgress<ExportProgress> progress = null,
        CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        int written = 0, failures = 0, done = 0;

        var jobs = PlanRooms(root, outputFolder);
        var scripts = options.Scripts ? jobs.ToDictionary(j => j, j => RoomScripts.List(j.Room.Lflf)) : null;
        var seenScripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int total = jobs.Sum(j =>
            (options.Backgrounds ? 1 : 0)
            + (options.Objects ? j.Room.Objects.Count : 0)
            + (options.Costumes ? j.Costumes.Count : 0)
            + (options.Scripts ? scripts[j].Count : 0)
            + (options.RoomData ? 1 : 0));
        var cutscenes = options.Cutscenes ? Smush.SmushVideo.FindAll(options.GameFile) : [];
        var bundles = options.Audio ? GameFiles.Find(options.GameFile, ".bun") : [];
        var fonts = options.Fonts ? GameFiles.Find(options.GameFile, ".nut") : [];
        total += fonts.Count;
        foreach (var bun in bundles)
        {
            try { using var b = Audio.Bundle.Open(bun); total += b.Entries.Count; }
            catch (Exception ex) { Log.Warn($"Bundle {Path.GetFileName(bun)}: {ex.Message}"); }
        }
        foreach (var san in cutscenes)
        {
            try { total += Smush.SmushVideo.ReadHeader(san).FrameCount; }
            catch (Exception ex) { Log.Warn($"Cutscene {Path.GetFileName(san)}: {ex.Message}"); }
        }
        string dataDir = Path.Combine(outputFolder, "data");
        Dictionary<int, RoomDataExport.GameObject> objectTable = null;
        var seenData = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Report(string current) => progress?.Report(new ExportProgress(done, total, current));

        try
        {
            foreach (var job in jobs)
            {
                token.ThrowIfCancellationRequested();
                string roomLabel = Path.GetFileName(job.Folder);
                bool sheets = options.Sheets;

                if (options.Backgrounds)
                {
                    Report($"{roomLabel}: background");
                    var (w, f) = await ExportBackgroundsAsync(job, options.AllBackgroundPalettes, token);
                    written += w; failures += f; done++;
                }

                if (options.Objects)
                {
                    var frames = sheets ? new List<SpriteSheet.Frame>() : null;
                    foreach (var obj in job.Room.Objects)
                    {
                        token.ThrowIfCancellationRequested();
                        Report($"{roomLabel}: object {obj}");
                        var (w, f) = await ExportObjectAsync(job.Room, obj, Path.Combine(job.Folder, "objects"), token,
                            frames == null ? null : (frame, image) => frames.Add(new SpriteSheet.Frame(
                                $"rooms/{RoomFolderName(job.Room)}/objects/{ObjectFrameFile(obj, frame)}", image)), files: !sheets);
                        written += w; failures += f; done++;
                    }
                    if (frames is { Count: > 0 })
                    {
                        var (w, f) = WriteSheets(Path.Combine(job.Folder, "objects", SheetName), "objects", frames, anchored: false);
                        written += w; failures += f;
                    }
                }

                if (options.Costumes)
                {
                    foreach (var akosBlock in job.Costumes)
                    {
                        token.ThrowIfCancellationRequested();
                        Report($"{roomLabel}: costume @0x{akosBlock.Offset:X8}");
                        var (w, f) = await ExportCostumeAsync(akosBlock, Path.Combine(job.Folder, "costumes"), options.CelConfig, token,
                            sheets);
                        written += w; failures += f; done++;
                    }
                }

                if (options.Scripts)
                {
                    foreach (var entry in scripts[job])
                    {
                        token.ThrowIfCancellationRequested();
                        Report($"{roomLabel}: {entry.Title}");
                        switch (ExportScript(job, entry, outputFolder, options.ScriptOffsets, seenScripts))
                        {
                            case ScriptResult.Written: written++; break;
                            case ScriptResult.Failed: failures++; break;
                        }
                        done++;
                    }
                }

                if (options.RoomData)
                {
                    Report($"{roomLabel}: room data");
                    // Per-disc copies share the first copy's file, like the scripts.
                    if (seenData.Add(job.BaseName))
                    {
                        try
                        {
                            objectTable ??= RoomDataExport.ReadObjectTable(root).ToDictionary(o => o.Id);
                            RoomDataExport.WriteRoom(job.Room, job.BaseName, dataDir, objectTable);
                            written++;
                        }
                        catch (Exception ex)
                        {
                            failures++;
                            Log.Warn($"Room data export failed for {job.BaseName}: {ex.Message}");
                        }
                    }
                    done++;
                }
            }
            if (options.RoomData)
            {
                RoomDataExport.WriteGame(root, dataDir);
                written++;
                // The room viewer's review marks, for mroom's review command (it also reads them live).
                if (File.Exists(ReviewMarks.CurrentPath))
                {
                    File.Copy(ReviewMarks.CurrentPath, Path.Combine(dataDir, "review.json"), overwrite: true);
                    written++;
                }
            }
            if (options.Scripts)
            {
                // Lets tools reading the export (tools/mscripts) map names back to variable numbers.
                string dir = Path.Combine(outputFolder, "scripts");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "variables.index.json"), VariableNames.IndexJson());
                written++;
            }
            foreach (var san in cutscenes)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileNameWithoutExtension(san).ToLowerInvariant();
                int startDone = done;
                try
                {
                    var s = await Smush.SmushExporter.ExportAsync(san, outputFolder, i =>
                    {
                        done = startDone + i + 1;
                        if (i % 25 == 0) Report($"cutscene {name}: frame {i}");
                    }, token);
                    written += s.ImagesWritten + 1;
                    if (s.Problems > 0) Log.Warn($"Cutscene {name}: {s.Problems} frames had problems (see above)");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures++;
                    Log.Warn($"Cutscene export failed for {name}: {ex.Message}");
                }
            }
            foreach (var nut in fonts)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(nut);
                Report($"font {name}");
                try
                {
                    int number = MMUCS.Core.Fonts.NutFont.NumberOf(nut);
                    if (number < 0) throw new InvalidDataException("the file name has no font number");
                    written += MMUCS.Core.Fonts.FontPack.Export(MMUCS.Core.Fonts.NutFont.Load(nut), number, outputFolder, name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures++;
                    Log.Warn($"Font export failed for {name}: {ex.Message}");
                }
                done++;
            }
            var seenSounds = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
            foreach (var bun in bundles)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(bun);
                int startDone = done;
                try
                {
                    var s = await Audio.AudioExporter.ExportBundleAsync(bun, outputFolder, seenSounds, true, n =>
                    {
                        done = startDone + n;
                        if (n % 50 == 0) Report($"{name}: {n} sounds");
                    }, token);
                    written += s.Written * 2;
                    failures += s.Failures;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures++;
                    Log.Warn($"Audio export failed for {name}: {ex.Message}");
                }
            }
            Report("Done");
            return new ExportSummary(written, failures, sw.Elapsed, false, outputFolder);
        }
        catch (OperationCanceledException)
        {
            return new ExportSummary(written, failures, sw.Elapsed, true, outputFolder);
        }
    }

    /// <summary>Counts what an export would cover, for the wizard's summary.</summary>
    public static (int Rooms, int Objects, int Costumes, int Scripts) Survey(ScummBlock root)
    {
        int rooms = 0, objects = 0, costumes = 0, scripts = 0;
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            if (!RoomModel.TryCreate(lflf, out var room)) continue;
            rooms++;
            objects += room.Objects.Count;
            costumes += lflf.Children.Count(c => c.Tag == ScummTag.AKOS);
            scripts += RoomScripts.List(lflf).Count;
        }
        return (rooms, objects, costumes, scripts);
    }

    /// <summary>
    /// Writes one script as SCUMM source with a header naming where it came from. Global scripts go
    /// to scripts/global (they belong to the game, not the room whose file holds them); the rest to
    /// scripts/rooms/&lt;room&gt;. A per-disc copy is only written when its code differs from the
    /// first one (most are identical). Line endings are LF so the tree diffs cleanly.
    /// </summary>
    private static ScriptResult ExportScript(RoomJob job, ScriptEntry entry, string outputFolder, bool offsets, Dictionary<string, string> seen)
    {
        try
        {
            // key: the script's place regardless of disc; dir/stem: where this copy goes.
            string key, dir, stem;
            string scriptsDir = Path.Combine(outputFolder, "scripts");
            string roomDir = Path.Combine(scriptsDir, "rooms", Path.GetFileName(job.Folder));
            switch (entry.Group)
            {
                case "Global":
                    stem = entry.Title.StartsWith("Global script ") && int.TryParse(entry.Title[14..], out int no)
                        ? $"script_{no:D4}" : $"script_{entry.Block.Offset:X8}";
                    key = "global/" + stem;
                    dir = Path.Combine(scriptsDir, "global");
                    break;
                case "Object":
                    // Detail is "#<id>  verbs …".
                    string id = entry.Detail?.StartsWith('#') == true ? entry.Detail[1..].Split(' ')[0] : "";
                    stem = int.TryParse(id, out int n) ? $"{n:D4}_{Sanitize(entry.Title)}" : Sanitize(entry.Title);
                    key = $"rooms/{job.BaseName}/objects/{stem}";
                    dir = Path.Combine(roomDir, "objects");
                    break;
                default:
                    stem = entry.Title switch
                    {
                        "Room entry" => "entry",
                        "Room exit" => "exit",
                        var t when t.StartsWith("Local script ") => "local_" + t[13..],
                        var t => Sanitize(t),
                    };
                    key = $"rooms/{job.BaseName}/{stem}";
                    dir = roomDir;
                    break;
            }

            string body = ScummDecompiler.Format(RoomScripts.Decompile(entry), offsets).Replace("\r\n", "\n");
            if (seen.TryGetValue(key, out var first))
            {
                if (first == body) return ScriptResult.Duplicate;
                if (entry.Group == "Global")
                {
                    string baseStem = stem;
                    for (int k = 2; seen.ContainsKey(key = $"global/{baseStem}_{k}"); k++) { }
                    stem = key[7..];
                }
                else key += "@" + job.Folder; // a differing copy of a room script: its room folder has the disc suffix
            }
            seen[key] = body;

            var room = job.Room;
            string where = room.RoomNo > 0 ? $"Room {room.RoomNo}{(string.IsNullOrEmpty(room.Name) ? "" : " " + room.Name)}" : job.BaseName;
            var sb = new StringBuilder();
            sb.Append("// ").Append(where).Append(" - ").Append(entry.Heading).Append('\n');
            sb.Append("// ").Append(entry.Block.TagName).Append(" @0x").Append(entry.Block.Offset.ToString("X8"))
              .Append(" in ").Append(FileRootName(entry.Block)).Append(", ").Append(entry.Block.DataLength.ToString("N0")).Append(" bytes");
            if (entry.Group == "Object") sb.Append(", object ").Append(entry.Detail?.Replace("  ", ", "));
            sb.Append("\n\n").Append(body);

            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, stem + ".scumm"), sb.ToString());
            return ScriptResult.Written;
        }
        catch (Exception ex)
        {
            Log.Warn($"Script export failed for {job.BaseName} {entry.Title}: {ex.Message}");
            return ScriptResult.Failed;
        }
    }

    private enum ScriptResult { Written, Duplicate, Failed }

    private static List<RoomJob> PlanRooms(ScummBlock root, string outputFolder)
    {
        var jobs = new List<RoomJob>();
        foreach (var (lflf, room, name, baseName) in RoomFolders(root))
        {
            var costumes = lflf.Children.Where(c => c.Tag == ScummTag.AKOS).ToList();
            jobs.Add(new RoomJob(room, Path.Combine(outputFolder, "rooms", name), baseName, costumes));
        }
        return jobs;
    }

    /// <summary>
    /// Each room's folder under rooms/ as the export names it. A room's first copy gets <see cref="RoomFolderName(RoomModel)"/>
    /// (<paramref name="root"/>'s order); a later one (the same room on the other disc) has its file's name added,
    /// "003_icons_comi.la2". The game, and so the mods, use only the first name, for every copy.
    /// </summary>
    public static List<(ScummBlock Lflf, RoomModel Room, string Folder, string BaseName)> RoomFolders(ScummBlock root)
    {
        var list = new List<(ScummBlock, RoomModel, string, string)>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            if (!RoomModel.TryCreate(lflf, out var room)) continue;
            string baseName = RoomFolderName(room);
            string name = baseName;
            if (!usedNames.Add(name))
            {
                string file = Sanitize(FileRootName(lflf));
                name = $"{baseName}_{file}";
                for (int n = 2; !usedNames.Add(name); n++) name = $"{baseName}_{file}_{n}";
            }
            list.Add((lflf, room, name, baseName));
        }
        return list;
    }

    private static async Task<(int written, int failed)> ExportBackgroundsAsync(RoomJob job, bool allPalettes, CancellationToken token)
    {
        var room = job.Room;
        // Some LFLFs (e.g. inventory/object libraries) have a 0-width RMHD and no background at all.
        if (room.Width <= 0 || room.Height <= 0) return (0, 0);
        int written = 0, failed = 0;
        int count = allPalettes ? room.PaletteCount : 1;

        for (int pal = 0; pal < count; pal++)
        {
            try
            {
                // cacheDisabled: avoid keeping every room's full-colour image in the RAM cache.
                var bg = await ScummBackgroundCache.GetCachedBackgroundAsync(
                    room.RoomNo, room.Rmhd, room.Room, cacheDisabled: true, pal, token);
                if (bg.ExecutedImage == null) { failed++; continue; }

                string file = allPalettes && room.PaletteCount > 1 ? $"background_pal{pal}.png" : "background.png";
                bg.ExecutedImage.SavePng(Path.Combine(job.Folder, file));
                written++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                Log.Warn($"Background export failed for {job.Folder}: {ex.Message}");
            }
        }
        return (written, failed);
    }

    /// <summary>Writes sheets of <paramref name="frames"/> (see <see cref="SpriteSheet.Write"/>), counting a failure rather than throwing.</summary>
    private static (int written, int failed) WriteSheets(string stem, string kind, List<SpriteSheet.Frame> frames, bool anchored)
    {
        try { return (SpriteSheet.Write(stem, kind, frames, anchored).Count, 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn($"Sheet export failed for {stem}: {ex.Message}");
            return (0, 1);
        }
    }

    /// <summary>A sheet's name in the folder it stands for (sheet.png, sheet_p1.png…).</summary>
    public const string SheetName = "sheet";

    /// <summary>
    /// Exports an object's images, in the palette the game shows it in (<see cref="RoomPalettes"/>: stancrpt's office, desk and
    /// paper in palette 1, the credits' pages in theirs), so a mod made from them has the colours the game draws them in;
    /// <paramref name="each"/> is given each one, and without <paramref name="files"/> they aren't written (a sheet holds them).
    /// </summary>
    internal static async Task<(int written, int failed)> ExportObjectAsync(RoomModel room, RoomObject obj, string folder, CancellationToken token, Action<int, RgbaImage> each = null, bool files = true)
    {
        if (obj.ImageCount <= 0 || !ObimDecoders.TryGetObimInfo(obj.Block, out var info)) return (0, 0);
        int palette = Math.Clamp(RoomPalettes.For(room.Lflf).Object(room, obj), 0, Math.Max(0, info.TotalPalettes - 1));

        // BOMP objects have one block per frame; SMAP objects decode a single image.
        int frames = info.TotalFrames > 0 ? info.TotalFrames : 1;
        int written = 0, failed = 0;
        string stem = ObjectFileStem(obj);

        for (int f = 0; f < frames; f++)
        {
            try
            {
                var result = await ObimCache.GetCachedObimAsync(obj.Block, f, palette, bakeImage: true, token);
                if (result.ExecutedImage == null) { failed++; continue; }
                each?.Invoke(f, result.ExecutedImage);
                if (!files) continue;
                result.ExecutedImage.SavePng(Path.Combine(folder, ObjectFrameFile(obj, f)));
                written++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                Log.Warn($"Object export failed for {stem} frame {f}: {ex.Message}");
            }
        }
        return (written, failed);
    }

    /// <summary>Exports a costume's cels, or with <paramref name="sheets"/> them as sprite sheets in the costume's folder, on a grid by their origins.</summary>
    private static async Task<(int written, int failed)> ExportCostumeAsync(ScummBlock akosBlock, string folder, CelExportConfig config, CancellationToken token, bool sheets = false)
    {
        AkosData akos;
        try
        {
            akos = await Task.Run(() => AkosParser.Parse(akosBlock), token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn($"Costume parse failed @0x{akosBlock.Offset:X8}: {ex.Message}");
            return (0, 1);
        }

        string target = Path.Combine(folder, CostumeFolderName(akosBlock));
        // The mod's folder for the costume (no per-disc suffix): where the sheet's cels go.
        string modFolder = sheets ? CostumeCelMods.FolderOf(akosBlock)?.Replace('\\', '/') : null;
        var frames = modFolder != null ? new List<SpriteSheet.Frame>() : null;
        var (written, failed) = await ExportCelsAsync(akos, config, target, token,
            frames == null ? null : (i, image) =>
            {
                var info = i < akos.CelInfos.Length ? akos.CelInfos[i] : default;
                frames.Add(new SpriteSheet.Frame($"{modFolder}/{CelFile(i)}", image, info.RelX, info.RelY));
            }, files: frames == null);
        if (frames is { Count: > 0 })
        {
            var (w, f) = WriteSheets(Path.Combine(target, SheetName), "costume", frames, anchored: true);
            written += w; failed += f;
        }
        return (written, failed);
    }

    /// <summary>Exports every cel of one costume with the given shading options.</summary>
    /// <remarks><paramref name="each"/> is given each cel, by number; without <paramref name="files"/> they aren't written (a sheet holds them).</remarks>
    public static async Task<(int written, int failed)> ExportCelsAsync(AkosData akos, CelExportConfig config, string targetDir, CancellationToken token = default,
        Action<int, RgbaImage> each = null, bool files = true)
    {
        int written = 0, failed = 0;
        for (int i = 0; i < akos.CelOffsets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var cel = await AkosCelCache.GetCachedCelAsync(akos, i, bakeImages: true, cacheDisabled: true, token);
                var image = IndexedRenderer.RenderWithConfig(cel.ShaderDataImage, akos.ResolvedColors, config);
                if (image == null) continue; // empty (0×0) cels are normal
                each?.Invoke(i, image);
                if (!files) continue;
                image.SavePng(Path.Combine(targetDir, CelFile(i)));
                written++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                Log.Warn($"Cel {i} export failed @0x{akos.Offset:X8}: {ex.Message}");
            }
        }
        return (written, failed);
    }

    /// <summary>Single-costume export used by File ▸ Export costume cels.</summary>
    public static async Task ExportAkosCelsAsync(AkosData akos, CelExportConfig userConfig, string targetDir)
    {
        await ExportCelsAsync(akos, userConfig, targetDir);
    }

    /// <summary>Name of the file root (e.g. COMI.LA2) that contains <paramref name="block"/>.</summary>
    internal static string FileRootName(ScummBlock block)
    {
        var b = block;
        while (b.Parent != null && b.Parent.FileData != null) b = b.Parent;
        return b.TagName ?? "file";
    }

    /// <summary>A room's folder under rooms/ ("022_clring-a"), without the suffix a room in more than one file gets.</summary>
    public static string RoomFolderName(RoomModel room) => RoomFolderName(room.RoomNo, room.Name, room.Room.Offset);

    /// <summary>A room's folder under rooms/ by its number and name (RNAM), or its ROOM block's offset when it has no number.</summary>
    public static string RoomFolderName(int roomNo, string name, long roomOffset) => roomNo > 0
        ? $"{roomNo:D3}{(string.IsNullOrEmpty(name) ? "" : "_" + Sanitize(name))}"
        : $"room_{roomOffset:X8}";

    /// <summary>A costume's folder under its room's costumes/ ("akos_02A4A050": the AKOS block's offset in its file).</summary>
    public static string CostumeFolderName(ScummBlock akos) => $"akos_{akos.Offset:X8}";

    /// <summary>A cel's file in its costume's folder ("cel_048.png").</summary>
    public static string CelFile(int cel) => $"cel_{cel:D3}.png";

    /// <summary>An object's image files' name before the frame: its index in the room and its name ("041_clring-a-haggis-caber").</summary>
    public static string ObjectFileStem(RoomObject obj) => $"{obj.Index:D3}_{Sanitize(obj.ToString())}";

    /// <summary>An object image's file under the room's objects/ ("041_clring-a-haggis-caber_f0.png"), by image from 0.</summary>
    public static string ObjectFrameFile(RoomObject obj, int frame) => $"{ObjectFileStem(obj)}_f{frame}.png";

    private static string Sanitize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "unnamed";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.Trim()) sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
        return sb.ToString();
    }
}
