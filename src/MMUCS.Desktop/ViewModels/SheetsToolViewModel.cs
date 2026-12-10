using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Desktop.Services;

namespace MMUCS.Desktop.ViewModels;

/// <summary>One upscaled picture of a Sheets run: the exported sheet it is, at what scale, and how sure.</summary>
public sealed record SheetRow(string Image, string Target, string Score, string Detail, ModCheck.Level Level) : LevelRow(Level);

/// <summary>
/// The Modding Tools window's Sheets: matches a folder of upscaled sprite sheets (a ComfyUI output folder, named
/// anything) with the sheets an export wrote, and cuts them into a hi-res mod's cels and object images
/// (<see cref="SheetUnpacker"/>): a dry run to review, then Write. The window's progress, Cancel and busy state are the parent's.
/// </summary>
public sealed partial class SheetsToolViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly AppSettings _settings;
    private SheetUnpacker.Result _match;
    private (string Sheets, string Source) _matched;

    internal SheetsToolViewModel(ModdingToolsViewModel parent, AppSettings settings)
    {
        _parent = parent;
        _settings = settings;
        SheetsFolder = settings?.ModdingSheetsFolder;
        SourceFolder = settings?.ModdingSheetsSource;
        DestinationFolder = DefaultDestination;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMatch), nameof(CanWrite), nameof(SheetsHint))]
    public partial string SheetsFolder { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMatch), nameof(CanWrite), nameof(SourceHint))]
    public partial string SourceFolder { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite), nameof(DestinationHint))]
    public partial string DestinationFolder { get; set; }

    [ObservableProperty] public partial string MatchSummary { get; set; }
    [ObservableProperty] public partial string WriteSummary { get; set; }
    [ObservableProperty] public partial bool HasMatch { get; set; }
    [ObservableProperty] public partial bool HasWritten { get; set; }
    public ObservableCollection<SheetRow> Rows { get; } = [];

    public string DefaultDestination => _parent.ModsFolder == null ? null : Path.Combine(_parent.ModsFolder, "UpscaledActors");

    public string SheetsHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SheetsFolder)) return "The folder File ▸ Export… wrote, with costumes or objects as sprite sheets: each sheet's .sheet.json says what it holds.";
            if (!Directory.Exists(SheetsFolder)) return "There's no folder there.";
            int n = Directory.EnumerateFiles(SheetsFolder, "*" + SpriteSheet.LayoutExtension, SearchOption.AllDirectories).Count();
            return n == 0 ? "No sheets in this folder or under it (each has a .sheet.json beside it): export with sprite sheets on." : $"{n} sheet{(n == 1 ? "" : "s")}.";
        }
    }

    public string SourceHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SourceFolder)) return "The folder of upscaled sheets: PNG, named anything (subfolders are read).";
            if (!Directory.Exists(SourceFolder)) return "There's no folder there.";
            int n = Directory.Exists(SheetsFolder ?? "") ? SheetUnpacker.Pictures(SourceFolder, SheetsFolder).Count
                : Directory.EnumerateFiles(SourceFolder, "*.png", SearchOption.AllDirectories).Count();
            return n == 0 ? "No PNG pictures in this folder or under it." : $"{n} picture{(n == 1 ? "" : "s")} to match.";
        }
    }

    public string DestinationHint =>
        string.IsNullOrWhiteSpace(DestinationFolder) ? "The mod folder to write." :
        File.Exists(Path.Combine(DestinationFolder, "mod.json"))
            ? "This mod exists: its mod.json keeps what it says and gets the scale; images with the same names are replaced."
            : "A new mod: mod.json is made with the scale, turned on.";

    public bool CanMatch => _parent.IsIdle && Directory.Exists(SheetsFolder ?? "") && Directory.Exists(SourceFolder ?? "");
    /// <summary>Write needs a match of the folders as they are now.</summary>
    public bool CanWrite => _parent.IsIdle && _match != null && _matched == (SheetsFolder, SourceFolder) && _match.Scale >= 2 &&
                            !string.IsNullOrWhiteSpace(DestinationFolder);

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanMatch));
        OnPropertyChanged(nameof(CanWrite));
    }

    partial void OnSheetsFolderChanged(string value) => ForgetStaleMatch();
    partial void OnSourceFolderChanged(string value) => ForgetStaleMatch();

    private void ForgetStaleMatch()
    {
        if (_match == null || _matched == (SheetsFolder, SourceFolder)) return;
        MatchSummary = "A folder changed since the match: match again before writing.";
    }

    [RelayCommand]
    private void UseDefaultDestination() => DestinationFolder = DefaultDestination;

    [RelayCommand]
    public async Task MatchAsync()
    {
        if (!CanMatch) return;
        var folders = (SheetsFolder, SourceFolder);
        if (_settings != null)
        {
            _settings.ModdingSheetsFolder = folders.SheetsFolder;
            _settings.ModdingSheetsSource = folders.SourceFolder;
            _settings.Save();
        }
        Rows.Clear();
        HasMatch = HasWritten = false;
        WriteSummary = MatchSummary = null;
        _match = null;
        OnPropertyChanged(nameof(CanWrite));
        using var cts = _parent.Begin();
        var progress = new Progress<(int Done, int Total, string Item)>(p => _parent.Report(p.Done, p.Total, p.Item == null ? null : $"Matching {p.Item}"));
        try
        {
            var result = await Task.Run(() => SheetUnpacker.Find(folders.SheetsFolder, folders.SourceFolder, null, progress, cts.Token), cts.Token);
            _match = result;
            _matched = folders;
            Show(result);
        }
        catch (OperationCanceledException) { MatchSummary = "Cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MatchSummary = $"Couldn't read the folder: {ex.Message}"; }
        finally { _parent.End(); }
    }

    private void Show(SheetUnpacker.Result r)
    {
        foreach (var p in r.Problems)
            Rows.Add(new SheetRow("", "—", "", p, ModCheck.Level.Problem));
        foreach (var p in r.Pictures)
        {
            bool inMod = p.Sheet != null && p.Scale == r.Scale;
            string target = p.Sheet == null ? "—" : $"{p.Sheet.Name} ×{p.Scale}";
            string detail = p.Note ?? (inMod ? $"{p.Sheet.Layout.Frames.Count} {(p.Sheet.Layout.Kind == "costume" ? "cel" : "image")}{(p.Sheet.Layout.Frames.Count == 1 ? "" : "s")}." : "");
            var level = !inMod ? ModCheck.Level.Warning : p.Score < 0.97 ? ModCheck.Level.Note : ModCheck.Level.Ok;
            Rows.Add(new SheetRow(p.Name, target, p.Sheet != null ? $"{p.Score:0.000}" : "", detail, level));
        }
        int used = r.Matched.Count(m => m.Scale == r.Scale);
        var missing = r.Sheets.Count - r.Matched.Select(m => m.Sheet).Distinct().Count();
        MatchSummary = $"{r.Pictures.Count} pictures: {used} matched" + (used > 0 ? $" at ×{r.Scale}, making {r.FrameCount} images" : "") +
                       $", {r.Pictures.Count - used} not used. {missing} of the {r.Sheets.Count} sheets have no picture yet.";
        HasMatch = true;
        OnPropertyChanged(nameof(CanWrite));
    }

    [RelayCommand]
    public async Task WriteAsync()
    {
        if (!CanWrite) return;
        var match = _match;
        string dest = DestinationFolder;
        using var cts = _parent.Begin();
        var progress = new Progress<(int Done, int Total, string Item)>(p => _parent.Report(p.Done, p.Total, p.Item == null ? null : $"Cutting {p.Item}"));
        try
        {
            await Task.Run(() => SheetUnpacker.Write(match, dest, progress, cts.Token), cts.Token);
            WriteSummary = $"Wrote {match.FrameCount} images at ×{match.Scale} to {dest}." +
                           (_parent.IsUnderModsFolder(dest) ? " Turn it on in the game window's Mods view." : " Move it into the _mods folder beside the game to use it.");
            HasWritten = true;
            OnPropertyChanged(nameof(DestinationHint));
        }
        catch (OperationCanceledException) { WriteSummary = "Cancelled: the mod is part written."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { WriteSummary = $"Couldn't write: {ex.Message}"; }
        finally { _parent.End(); }
    }
}
