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

/// <summary>
/// The Modding Tools window's Pack: packs a mod's images (<see cref="ModPacker"/>), each costume and objects folder into one
/// file the game reads faster, or unpacks them back into PNGs to edit. The window's progress, Cancel and busy state are the
/// parent's.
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
    [NotifyPropertyChangedFor(nameof(CanPack), nameof(CanUnpack))]
    public partial PackModRow Selected { get; set; }

    [ObservableProperty] public partial string Summary { get; set; }

    public bool CanPack => _parent.IsIdle && Selected is { } row && row.Level != ModCheck.Level.Ok;
    public bool CanUnpack => _parent.IsIdle && Selected is { } row && row.Level != ModCheck.Level.Note;

    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanPack));
        OnPropertyChanged(nameof(CanUnpack));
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
        var rows = await Task.Run(() => GameMods.Load(_gameFile).Where(m => ModPacker.Folders(m.Folder).Count > 0).Select(Row).ToList());
        Mods.Clear();
        foreach (var row in rows) Mods.Add(row);
        Selected = Mods.FirstOrDefault(r => r.Mod.Folder == keep) ?? Mods.FirstOrDefault();
        if (Mods.Count == 0) Summary = "No mod in the _mods folder has images to pack (costume or objects folders under rooms/).";
    }

    private static PackModRow Row(GameMods.Mod mod)
    {
        var (packed, loose, uncleaned) = ModPacker.State(mod.Folder);
        string state = (packed, loose) switch
        {
            (0, _) => $"not packed: {loose} folder{S(loose)} of images",
            (_, 0) => $"packed: {packed} folder{S(packed)}",
            _ => $"{packed} folder{S(packed)} packed, {loose} with PNGs not packed",
        };
        // Packs made before packing cleaned the pixels: packing again makes them about a third of the size.
        if (uncleaned > 0) state += $" ({uncleaned} pack{S(uncleaned)} from before cleaning: Pack shrinks {(uncleaned == 1 ? "it" : "them")})";
        long bytes = 0;
        foreach (string dir in ModPacker.Folders(mod.Folder))
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles()) bytes += f.Length;
        // Ok: all packed (and cleaned); Note: none packed; Warning: some of each, or packs to clean.
        var level = packed == 0 ? ModCheck.Level.Note : loose == 0 && uncleaned == 0 ? ModCheck.Level.Ok : ModCheck.Level.Warning;
        return new PackModRow(mod, mod.Name + (mod.Enabled ? "" : " (off)"), state, Megabytes(bytes), level);
    }

    private static string S(int n) => n == 1 ? "" : "s";

    private static string Megabytes(long bytes) => $"{bytes / (1024.0 * 1024):N0} MB";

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
            var result = await Task.Run(() => pack ? ModPacker.PackMod(mod, progress, cts.Token) : ModPacker.UnpackMod(mod.Folder, progress, cts.Token), cts.Token);
            double seconds = (DateTime.UtcNow - started).TotalSeconds;
            Summary = $"{(pack ? "Packed" : "Unpacked")} {result.Images:N0} images in {result.Folders} folder{S(result.Folders)} of {mod.Name} in {seconds:N0} s: " +
                      $"{Megabytes(result.BytesBefore)} became {Megabytes(result.BytesAfter)}." +
                      (result.Problems.Count > 0 ? $" {result.Problems.Count} folder{S(result.Problems.Count)} left as {(result.Problems.Count == 1 ? "it was" : "they were")}:" : "");
            foreach (string p in result.Problems) Lines.Add(new LevelLine(ModCheck.Level.Warning, p));
        }
        catch (OperationCanceledException) { Summary = "Cancelled: the folders done so far are done, the rest are as they were."; }
        finally { _parent.End(); }
        await RefreshAsync();
    }
}
