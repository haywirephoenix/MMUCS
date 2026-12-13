using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Player.Rooms;

namespace MMUCS.Desktop.ViewModels;

/// <summary>A mod in the Pack tool's list: its name, how much of it is packed, and its size on disk.</summary>
public sealed record PackModRow(GameMods.Mod Mod, string Name, string State, string Size, ModCheck.Level Level) : LevelRow(Level);

/// <summary>A scale the Pack tool can copy a mod at (<see cref="ModPacker.LowerScales"/>), shown as "×2".</summary>
public sealed record ScaleChoice(int Scale)
{
    public override string ToString() => $"×{Scale}";
}

/// <summary>
/// The Modding Tools window's Pack: packs a mod's images (<see cref="ModPacker"/>), each costume and objects folder into one
/// file the game reads faster, or unpacks them back into PNGs to edit; and copies a hi-res mod at a lower scale for smaller
/// screens (<see cref="ModPacker.RescaleMod"/>), its pictures halved, turning the original off. The window's progress,
/// Cancel and busy state are the parent's.
/// </summary>
public sealed partial class PackToolViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly string _gameFile;
    private bool _listed;

    internal PackToolViewModel(ModdingToolsViewModel parent, string gameFile)
    {
        _parent = parent;
        _gameFile = gameFile;
        // The player's faster PNG decoder and smaller encoder: a mod's sheets are hundreds of megabytes.
        ModSheets.Decoder ??= HiResImages.DecodeSheet;
        ModPacker.Encoder ??= HiResImages.EncodePng;
    }

    public ObservableCollection<PackModRow> Mods { get; } = [];
    public ObservableCollection<LevelLine> Lines { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPack), nameof(CanUnpack), nameof(CanRescale), nameof(Rebuilds), nameof(RescaleAction))]
    public partial PackModRow Selected { get; set; }

    /// <summary>The scales the selected mod can be copied at: none unless it's hi-res at 4 or more.</summary>
    [ObservableProperty] public partial IReadOnlyList<ScaleChoice> RescaleScales { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRescale), nameof(Rebuilds), nameof(RescaleAction))]
    public partial ScaleChoice RescaleScale { get; set; }

    /// <summary>The copy's name in the Mods view.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRescale))]
    public partial string RescaleName { get; set; }

    /// <summary>
    /// The copy's folder in _mods (a name, not a path): one that isn't there yet, is empty, or holds a copy at the scale
    /// already, made again (<see cref="Rebuilds"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRescale), nameof(Rebuilds), nameof(RescaleAction))]
    public partial string RescaleFolder { get; set; }

    /// <summary>Whether the original is turned off once the copy is made (both on, the first by folder name wins).</summary>
    [ObservableProperty] public partial bool TurnOffOriginal { get; set; } = true;

    public bool HasLowerScales => RescaleScales.Count > 0;

    partial void OnRescaleScalesChanged(IReadOnlyList<ScaleChoice> value) => OnPropertyChanged(nameof(HasLowerScales));

    partial void OnSelectedChanged(PackModRow value)
    {
        RescaleScales = value == null ? [] : [.. ModPacker.LowerScales(value.Mod.Scale).Select(s => new ScaleChoice(s))];
        RescaleScale = RescaleScales.FirstOrDefault();
    }

    partial void OnRescaleScaleChanged(ScaleChoice value)
    {
        if (Selected is not { } row || value == null) return;
        // Named for the scale: "Upscaled Actors [BYOF]" ×2 is "Upscaled Actors [BYOF] ×2", in UpscaledActors_2x.
        RescaleFolder = $"{Path.GetFileName(row.Mod.Folder.TrimEnd(Path.DirectorySeparatorChar))}_{value.Scale}x";
        // A copy made already keeps its name when it's made again.
        RescaleName = Rebuilds && Mods.FirstOrDefault(r => SameFolder(r.Mod.Folder, RescaleDestination)) is { } copy
            ? copy.Mod.Name : $"{row.Mod.Name} ×{value.Scale}";
    }

    private static bool SameFolder(string a, string b) =>
        Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar);

    /// <summary>
    /// The folder the copy goes into, or null while the folder name isn't one (empty, a path, or a folder with things in it
    /// that isn't a copy at the scale: <see cref="ModPacker.IsCopyAt"/>).
    /// </summary>
    public string RescaleDestination
    {
        get
        {
            if (Selected is not { } row || string.IsNullOrWhiteSpace(RescaleFolder) || RescaleFolder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                RescaleFolder.Trim() is "." or "..") return null;
            string dest = Path.Combine(Path.GetDirectoryName(row.Mod.Folder.TrimEnd(Path.DirectorySeparatorChar))!, RescaleFolder.Trim());
            return !Taken(dest) || RescaleScale != null && ModPacker.IsCopyAt(row.Mod.Folder, dest, RescaleScale.Scale) ? dest : null;
        }
    }

    private static bool Taken(string dest) => Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any();

    /// <summary>Whether the copy is there already, so it's made again in its place (<see cref="ModPacker.RebuildCopy"/>).</summary>
    public bool Rebuilds => RescaleDestination is { } dest && Taken(dest);

    /// <summary>The button's words: "Make copy", or "Rebuild copy" when it's there already.</summary>
    public string RescaleAction => Rebuilds ? "Rebuild copy" : "Make copy";

    public bool CanRescale => _parent.IsIdle && Selected != null && RescaleScale != null && !string.IsNullOrWhiteSpace(RescaleName) && RescaleDestination != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    public partial string Summary { get; set; }

    /// <summary>Whether the last run's summary is shown (Clear takes it and its lines away).</summary>
    public bool HasResult => !string.IsNullOrEmpty(Summary);

    /// <summary>Takes the last run's summary and lines away.</summary>
    [RelayCommand]
    public void ClearResult()
    {
        Summary = null;
        Lines.Clear();
    }

    public bool CanPack => _parent.IsIdle && Selected is { } row && row.Level != ModCheck.Level.Ok;
    public bool CanUnpack => _parent.IsIdle && Selected is { } row && row.Level != ModCheck.Level.Note;

    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanPack));
        OnPropertyChanged(nameof(CanUnpack));
        OnPropertyChanged(nameof(CanRescale));
        OnPropertyChanged(nameof(Rebuilds));
        OnPropertyChanged(nameof(RescaleAction));
    }

    /// <summary>Another tool packed a mod: the list is made again the next time the tool is shown.</summary>
    internal void Stale() => _listed = false;

    /// <summary>Lists the mods the first time the tool is shown.</summary>
    internal void Shown()
    {
        if (_listed) return;
        _listed = true;
        _ = RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_gameFile == null) { Summary = "No game is open: the mods are the ones in the _mods folder beside it."; return; }
        string keep = Selected?.Mod.Folder;
        var fixes = _parent.Fixes;
        var rows = await Task.Run(() => GameMods.Load(_gameFile).Where(m => ModPacker.Folders(m.Folder).Count > 0).Select(m => Row(m, fixes)).ToList());
        Mods.Clear();
        foreach (var row in rows) Mods.Add(row);
        Selected = Mods.FirstOrDefault(r => r.Mod.Folder == keep) ?? Mods.FirstOrDefault();
        if (Mods.Count == 0) Summary = "No mod in the _mods folder has images to pack (costume or objects folders under rooms/).";
    }

    private static PackModRow Row(GameMods.Mod mod, MMUCS.Core.Scumm.ExportFixes fixes)
    {
        var (packed, loose, uncleaned, unchecked_) = ModPacker.State(mod.Folder, fixes);
        string state = (packed, loose) switch
        {
            (0, _) => $"not packed: {loose} folder{S(loose)} of images",
            (_, 0) => $"packed: {packed} folder{S(packed)}",
            _ => $"{packed} folder{S(packed)} packed, {loose} with PNGs not packed",
        };
        // Packs made before packing cleaned the pixels: packing again makes them about a third of the size.
        if (uncleaned > 0) state += $" ({uncleaned} pack{S(uncleaned)} from before cleaning: Pack shrinks {(uncleaned == 1 ? "it" : "them")})";
        // Costume and objects packs from before an export fix they may need: Pack checks them, taking out what was made wrong.
        if (unchecked_ > 0) state += $" ({unchecked_} pack{S(unchecked_)} from before the export's fixes (black, object palettes): Pack checks {(unchecked_ == 1 ? "it" : "them")}, " +
                                     $"taking out what was made from the old export to be upscaled again)";
        long bytes = 0;
        foreach (string dir in ModPacker.Folders(mod.Folder))
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles()) bytes += f.Length;
        // Ok: all packed (and cleaned); Note: none packed; Warning: some of each, or packs to clean.
        var level = packed == 0 ? ModCheck.Level.Note : loose == 0 && uncleaned == 0 && unchecked_ == 0 ? ModCheck.Level.Ok : ModCheck.Level.Warning;
        return new PackModRow(mod, mod.Name + (mod.Enabled ? "" : " (off)"), state, Megabytes(bytes), level);
    }

    private static string S(int n) => n == 1 ? "" : "s";

    private static string Megabytes(long bytes) => $"{bytes / (1024.0 * 1024):N0} MB";

    /// <summary>
    /// Copies the selected mod at <see cref="RescaleScale"/> into <see cref="RescaleDestination"/>, or makes the copy there
    /// again (<see cref="Rebuilds"/>), then turns the original off when asked. A copy cancelled or failed part way is taken
    /// away again (its folder was empty or not there); a rebuild's is, and the copy there is as it was.
    /// </summary>
    [RelayCommand]
    public async Task RescaleAsync()
    {
        if (!CanRescale) return;
        var mod = Selected.Mod;
        int scale = RescaleScale.Scale;
        string dest = RescaleDestination, name = RescaleName.Trim();
        bool turnOff = TurnOffOriginal, rebuild = Rebuilds;
        using var cts = _parent.Begin();
        var progress = new Progress<(int Done, int Total)>(p => _parent.Report(p.Done, p.Total, $"{(rebuild ? "Rebuilding" : "Copying")} {mod.Name} at ×{scale}"));
        Lines.Clear();
        var started = DateTime.UtcNow;
        try
        {
            var fixes = _parent.Fixes;
            var result = await Task.Run(() => rebuild ? ModPacker.RebuildCopy(mod.Folder, dest, scale, name, progress, cts.Token, fixes)
                : ModPacker.RescaleMod(mod.Folder, dest, scale, name, progress, cts.Token, fixes), cts.Token);
            if (turnOff) ModRepository.SetEnabled(mod.Folder, false);
            Services.ModsChanged.Raise(_gameFile);
            double seconds = (DateTime.UtcNow - started).TotalSeconds;
            Summary = $"{(rebuild ? "Rebuilt the copy of" : "Copied")} {mod.Name} at ×{scale} as {name} ({Path.GetFileName(dest)}) in {seconds:N0} s: its {result.Images:N0} images in {result.Folders} folder{S(result.Folders)}, " +
                      $"{Megabytes(result.BytesBefore)} became {Megabytes(result.BytesAfter)}." + (turnOff ? $" {mod.Name} is off." : "") +
                      (result.Problems.Count > 0 ? $" {result.Problems.Count} folder{S(result.Problems.Count)} had problems:" : "");
            foreach (string p in result.Problems) Lines.Add(new LevelLine(ModCheck.Level.Warning, p));
            Removed(result);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            if (!rebuild) // RebuildCopy takes its own part-made copy away
                try { if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            Summary = (ex is OperationCanceledException, rebuild) switch
            {
                (true, false) => "Cancelled: the copy was taken away again, and the mod is as it was.",
                (true, true) => "Cancelled: the copy and the mod are as they were.",
                (false, false) => $"The copy wasn't made ({ex.Message}); the mod is as it was.",
                (false, true) => $"The copy wasn't made again ({ex.Message}); it and the mod are as they were.",
            };
        }
        finally { _parent.End(); }
        await RefreshAsync();
    }

    /// <summary>
    /// What of older packs was taken out (or left out of a copy), made from an export before one of its fixes: costume
    /// folders with see-through black, object images in the wrong palette; a line apiece, and a sentence on what to do.
    /// </summary>
    private void Removed(ModPacker.Result result)
    {
        if (result.Removed.Count == 0) return;
        Summary += $" {result.Removed.Count} costume folder{S(result.Removed.Count)} or object image{S(result.Removed.Count)} had been upscaled from an export before its fixes " +
                   "(costumes with the palette's black see-through, objects in the wrong palette), listed below: taken out, so the game draws them in game pixels " +
                   "until they're upscaled again (Upscale with a model redoes them).";
        foreach (string r in result.Removed) Lines.Add(new LevelLine(ModCheck.Level.Warning, r));
    }

    [RelayCommand]
    public Task PackAsync() => RunAsync(pack: true);

    [RelayCommand]
    public Task UnpackAsync() => RunAsync(pack: false);

    private async Task RunAsync(bool pack)
    {
        if (!(pack ? CanPack : CanUnpack)) return;
        var mod = Selected.Mod;
        using var cts = _parent.Begin();
        var progress = new Progress<(int Done, int Total)>(p => _parent.Report(p.Done, p.Total, $"{(pack ? "Packing" : "Unpacking")} {mod.Name}"));
        Lines.Clear();
        var started = DateTime.UtcNow;
        try
        {
            var fixes = _parent.Fixes;
            var result = await Task.Run(() => pack ? ModPacker.PackMod(mod, progress, cts.Token, fixes) : ModPacker.UnpackMod(mod.Folder, progress, cts.Token), cts.Token);
            double seconds = (DateTime.UtcNow - started).TotalSeconds;
            Summary = $"{(pack ? "Packed" : "Unpacked")} {result.Images:N0} images in {result.Folders} folder{S(result.Folders)} of {mod.Name} in {seconds:N0} s: " +
                      $"{Megabytes(result.BytesBefore)} became {Megabytes(result.BytesAfter)}." +
                      (result.Problems.Count > 0 ? $" {result.Problems.Count} folder{S(result.Problems.Count)} left as {(result.Problems.Count == 1 ? "it was" : "they were")}:" : "");
            foreach (string p in result.Problems) Lines.Add(new LevelLine(ModCheck.Level.Warning, p));
            Removed(result);
        }
        catch (OperationCanceledException) { Summary = "Cancelled: the folders done so far are done, the rest are as they were."; }
        finally { _parent.End(); }
        await RefreshAsync();
    }
}
