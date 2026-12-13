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
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.Services;
using MMUCS.Player.Mods;

namespace MMUCS.Desktop.ViewModels;

public enum ModdingTool { Backgrounds = 0, Actors = 1, Icons = 2, CheckMods = 3, Pack = 4 }

public sealed partial class ModdingToolItem(ModdingTool tool, string title, string summary) : ObservableObject
{
    public ModdingTool Tool { get; } = tool;
    public string Title { get; } = title;
    public string Summary { get; } = summary;
}

/// <summary>A row with a level, for the view's colours and glyph.</summary>
public abstract record LevelRow(ModCheck.Level Level)
{
    public string Glyph => Level switch { ModCheck.Level.Ok => "✓", ModCheck.Level.Note => "•", ModCheck.Level.Warning => "!", _ => "✕" };
    public bool IsOk => Level == ModCheck.Level.Ok;
    public bool IsNote => Level == ModCheck.Level.Note;
    public bool IsWarning => Level == ModCheck.Level.Warning;
    public bool IsProblem => Level == ModCheck.Level.Problem;
}

/// <summary>One line of what Check mods found.</summary>
public sealed record LevelLine(ModCheck.Level Level, string Text) : LevelRow(Level);

/// <summary>One image of a Backgrounds run: where it goes and how sure the match is.</summary>
public sealed record BackgroundRow(string Image, string Target, string Score, string Detail, ModCheck.Level Level) : LevelRow(Level);

/// <summary>One mod of a Check mods run: its title line and what was found.</summary>
public sealed record ModCheckRow(string Title, string Subtitle, ModCheck.Level Level, IReadOnlyList<LevelLine> Lines) : LevelRow(Level);

/// <summary>
/// The Modding Tools window (Window ▸ Modding tools): a tool list on the left, the tool on the right. Backgrounds sorts
/// a folder of upscaled backgrounds into a hi-res mod with <see cref="BackgroundMatcher"/> (a dry run to review, then
/// Write); Actors does the same for upscaled costume cels (<see cref="ActorsToolViewModel"/>); Backgrounds, Actors and Icons
/// each upscale straight from the game with a model of their own (<see cref="ModelUpscaleViewModel"/>); Check mods shows <see cref="ModCheck"/> for the mods beside the game.
/// </summary>
public sealed partial class ModdingToolsViewModel : ObservableObject
{
    /// <summary>The wiki's guide to sorting your own upscaled pictures into a mod.</summary>
    public const string GuideUrl = "https://github.com/haywirephoenix/MMUCS/wiki/Modding-Tools#using-your-own-upscaled-art";

    private readonly ScummBlock _root;
    private readonly string _gameFile;
    private readonly AppSettings _settings;
    private CancellationTokenSource _cts;
    private BackgroundMatcher.Result _match;
    private string _matchedSource;
    private int _matchedScale;

    public IReadOnlyList<ModdingToolItem> Tools { get; } =
    [
        new(ModdingTool.Backgrounds, "Backgrounds", "Upscaled backgrounds into a hi-res mod"),
        new(ModdingTool.Actors, "Actors", "Upscaled costume cels into a hi-res mod"),
        new(ModdingTool.Icons, "Icons", "Inventory icons and cursors into a hi-res mod"),
        new(ModdingTool.Pack, "Pack", "Pack a mod's images to load faster, or unpack them"),
        new(ModdingTool.CheckMods, "Check mods", "What each mod replaces, and what's wrong"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackgrounds), nameof(IsActors), nameof(IsIcons), nameof(IsPack), nameof(IsCheckMods))]
    public partial ModdingToolItem SelectedTool { get; set; }

    public bool IsBackgrounds => SelectedTool?.Tool == ModdingTool.Backgrounds;
    public bool IsActors => SelectedTool?.Tool == ModdingTool.Actors;
    public bool IsIcons => SelectedTool?.Tool == ModdingTool.Icons;
    public bool IsCheckMods => SelectedTool?.Tool == ModdingTool.CheckMods;
    public bool IsPack => SelectedTool?.Tool == ModdingTool.Pack;

    /// <summary>The Actors tool.</summary>
    public ActorsToolViewModel Actors { get; }

    /// <summary>The Sheets tool.</summary>
    // public SheetsToolViewModel Sheets { get; }

    public PackToolViewModel Pack { get; }

    /// <summary>The upscalers, shared by every section that upscales (their programs and models): the neural ones and the built-in.</summary>
    public IReadOnlyList<NeuralUpscalerViewModel> Upscalers { get; }

    /// <summary>Backgrounds' "Upscale with a model": each room's background and object images.</summary>
    public ModelUpscaleViewModel BackgroundsUpscale { get; }

    /// <summary>Actors' "Upscale with a model": each costume's cels.</summary>
    public ModelUpscaleViewModel ActorsUpscale { get; }

    /// <summary>Icons: the inventory icons and cursors (003_icons' icon-sized objects), with a model of their own.</summary>
    public ModelUpscaleViewModel IconsUpscale { get; }

    // ── Shared progress ─────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanMatch), nameof(CanWrite), nameof(CanCheck))]
    public partial bool IsBusy { get; set; }

    public bool IsIdle => !IsBusy;
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial double ProgressMaximum { get; set; } = 1;
    [ObservableProperty] public partial bool ProgressIndeterminate { get; set; }
    [ObservableProperty] public partial string ProgressText { get; set; }

    // ── Backgrounds ─────────────────────────────────────────────────────────

    /// <summary>Upscaled pictures of one's own to match (else the section upscales with a model).</summary>
    [ObservableProperty] public partial bool HaveUpscaled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMatch), nameof(CanWrite), nameof(SourceHint))]
    public partial string SourceFolder { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite), nameof(DestinationHint))]
    public partial string DestinationFolder { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite))]
    public partial decimal? Scale { get; set; } = 4;

    [ObservableProperty] public partial string MatchSummary { get; set; }
    [ObservableProperty] public partial string WriteSummary { get; set; }
    [ObservableProperty] public partial bool HasMatch { get; set; }
    [ObservableProperty] public partial bool HasWritten { get; set; }
    public ObservableCollection<BackgroundRow> BackgroundRows { get; } = [];

    /// <summary>The mods folder beside the game, where the destination goes by default.</summary>
    public string ModsFolder { get; }
    public string DefaultDestination => ModsFolder == null ? null : Path.Combine(ModsFolder, "UpscaledBackgrounds");

    public string SourceHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SourceFolder)) return "The folder of upscaled images: PNG or JPEG, all at one scale, named anyhow.";
            if (!Directory.Exists(SourceFolder)) return "There's no folder there.";
            int n = BackgroundMatcher.Files(SourceFolder).Count;
            return n == 0 ? "No PNG or JPEG images in this folder (subfolders aren't read)." : $"{n} image{(n == 1 ? "" : "s")} to match.";
        }
    }

    public string DestinationHint =>
        string.IsNullOrWhiteSpace(DestinationFolder) ? "The mod folder to write." :
        File.Exists(Path.Combine(DestinationFolder, "mod.json"))
            ? "This mod exists: its mod.json keeps what it says and gets the scale; backgrounds and object images with the same names are replaced."
            : "A new mod: mod.json is made with the scale, turned on.";

    public bool CanMatch => IsIdle && Directory.Exists(SourceFolder ?? "") && Scale is >= 1;
    /// <summary>Write needs a match of the folder and scale as they are now.</summary>
    public bool CanWrite => IsIdle && _match != null && _matchedSource == SourceFolder && _matchedScale == (int)(Scale ?? 0) &&
                            !string.IsNullOrWhiteSpace(DestinationFolder);

    // ── Check mods ──────────────────────────────────────────────────────────

    [ObservableProperty] public partial bool VerifyAudio { get; set; }
    [ObservableProperty] public partial string CheckSummary { get; set; }
    public ObservableCollection<ModCheckRow> CheckRows { get; } = [];
    public ObservableCollection<LevelLine> CheckGeneral { get; } = [];
    public bool CanCheck => IsIdle && _root != null;
    private bool _checkedOnce;

    public ModdingToolsViewModel(ScummBlock root, string gameFile, AppSettings settings, ModdingTool start = ModdingTool.Backgrounds)
    {
        _root = root;
        _gameFile = gameFile;
        // Without the app's settings (a test) nothing is saved: a new AppSettings would overwrite the user's file.
        _settings = settings;
        ModsFolder = gameFile == null ? null : GameMods.Folder(gameFile);
        SourceFolder = _settings?.ModdingBackgroundsSource;
        DestinationFolder = DefaultDestination;
        Upscalers =
        [
            new(this, NeuralUpscaler.Esrgan, (() => settings?.ModdingEsrganProgram, v => Save(s => s.ModdingEsrganProgram = v))),
            new(this, NeuralUpscaler.Cugan, (() => settings?.ModdingCuganProgram, v => Save(s => s.ModdingCuganProgram = v))),
            new(this, NeuralUpscaler.Waifu2x, (() => settings?.ModdingWaifu2xProgram, v => Save(s => s.ModdingWaifu2xProgram = v))),
            new(this, NeuralUpscaler.BuiltIn, (() => null, _ => { })),
        ];
        BackgroundsUpscale = new ModelUpscaleViewModel(this, root, (true, true, false, false), "UpscaledBackgrounds",
            (() => settings?.ModdingBackgroundsModel, v => Save(s => s.ModdingBackgroundsModel = v)),
            (() => settings?.ModdingBackgroundsMod, v => Save(s => s.ModdingBackgroundsMod = v)),
            (() => settings?.ModdingBackgroundsPack ?? true, v => Save(s => s.ModdingBackgroundsPack = v)));
        ActorsUpscale = new ModelUpscaleViewModel(this, root, (false, false, true, false), "UpscaledActors",
            (() => settings?.ModdingActorsModel, v => Save(s => s.ModdingActorsModel = v)),
            (() => settings?.ModdingActorsMod, v => Save(s => s.ModdingActorsMod = v)),
            (() => settings?.ModdingActorsPack ?? true, v => Save(s => s.ModdingActorsPack = v)));
        IconsUpscale = new ModelUpscaleViewModel(this, root, (false, false, false, true), "UpscaledIcons",
            (() => settings?.ModdingIconsModel, v => Save(s => s.ModdingIconsModel = v)),
            (() => settings?.ModdingIconsMod, v => Save(s => s.ModdingIconsMod = v)),
            (() => settings?.ModdingIconsPack ?? true, v => Save(s => s.ModdingIconsPack = v)));
        Actors = new ActorsToolViewModel(this, root, settings);
        Pack = new PackToolViewModel(this, gameFile);
        SelectedTool = Tools.First(t => t.Tool == start);
    }

    partial void OnSelectedToolChanged(ModdingToolItem value)
    {
        // Check mods runs the first time it's shown; Check runs it again.
        if (value?.Tool == ModdingTool.CheckMods && !_checkedOnce && CanCheck) _ = CheckAsync();
        if (value?.Tool == ModdingTool.Pack) Pack?.Shown();
    }

    partial void OnIsBusyChanged(bool value)
    {
        Actors?.BusyChanged();
        Pack?.BusyChanged();
        BackgroundsUpscale?.BusyChanged();
        ActorsUpscale?.BusyChanged();
        IconsUpscale?.BusyChanged();
        if (Upscalers != null) foreach (var u in Upscalers) u.BusyChanged();
    }

    /// <summary>Changes the app's settings and saves them; nothing without them (a test).</summary>
    private void Save(Action<AppSettings> change)
    {
        if (_settings == null) return;
        change(_settings);
        _settings.Save();
    }

    partial void OnSourceFolderChanged(string value) => ForgetStaleMatch();
    partial void OnScaleChanged(decimal? value) => ForgetStaleMatch();

    private void ForgetStaleMatch()
    {
        if (_match == null || (_matchedSource == SourceFolder && _matchedScale == (int)(Scale ?? 0))) return;
        MatchSummary = "The folder or scale changed since the match: match again before writing.";
    }

    [RelayCommand]
    private void UseDefaultDestination() => DestinationFolder = DefaultDestination;

    [RelayCommand]
    public async Task MatchAsync()
    {
        if (!CanMatch || _root == null) return;
        string source = SourceFolder;
        int scale = (int)Scale.Value;
        if (_settings != null)
        {
            _settings.ModdingBackgroundsSource = source;
            _settings.Save();
        }
        BackgroundRows.Clear();
        HasMatch = HasWritten = false;
        WriteSummary = null;
        _match = null;
        OnPropertyChanged(nameof(CanWrite));
        MatchSummary = null;
        using var cts = Begin();
        var progress = new Progress<(int Done, int Total, string Item)>(p => Report(p.Done, p.Total, p.Item == null ? null : $"Matching {p.Item}"));
        try
        {
            var result = await Task.Run(() => BackgroundMatcher.Match(_root, source, scale, progress, cts.Token), cts.Token);
            _match = result;
            _matchedSource = source;
            _matchedScale = scale;
            ShowMatch(result);
        }
        catch (OperationCanceledException) { MatchSummary = "Cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MatchSummary = $"Couldn't read the folder: {ex.Message}"; }
        finally { End(); }
    }

    private void ShowMatch(BackgroundMatcher.Result r)
    {
        foreach (var image in r.Images)
        {
            string score = image.Placement == BackgroundMatcher.Placement.Object ? $"{image.ObjectScore:0.000}" : $"{image.Score:0.000}";
            string detail = image.Placement switch
            {
                BackgroundMatcher.Placement.Background =>
                    (image.PlaceText.Length > 0 ? $"part of the room, {image.PlaceText}. " : "") + $"Runner-up {image.Second} {image.SecondScore:0.000}",
                BackgroundMatcher.Placement.Object => $"A whole object's image (as the room's background it scored {image.Score:0.000}: {image.LeftOver})",
                _ => $"Matches no room or object: closest {image.Room} {image.Score:0.000} ({image.LeftOver}). Copied to _unplaced to sort by hand.",
            };
            // A sure match far ahead of the runner-up is fine; a close runner-up is worth a look.
            var level = image.Placement switch
            {
                BackgroundMatcher.Placement.Unplaced => ModCheck.Level.Warning,
                BackgroundMatcher.Placement.Background when image.SecondScore > image.Score - 0.05 => ModCheck.Level.Note,
                _ => ModCheck.Level.Ok,
            };
            BackgroundRows.Add(new BackgroundRow(image.Name, image.Target, score, detail, level));
        }
        foreach (var file in r.Unreadable)
            BackgroundRows.Add(new BackgroundRow(Path.GetFileName(file), "—", "", "Won't read as an image.", ModCheck.Level.Problem));
        int joined = r.Backgrounds.Count(b => b.Parts.Count > 1);
        int objects = r.Objects.Count(), unplaced = r.Unplaced.Count();
        MatchSummary = $"{r.Images.Count} images: {r.Backgrounds.Count} room backgrounds" + (joined > 0 ? $" ({joined} joined from several images)" : "") +
                       $", {objects} object image{(objects == 1 ? "" : "s")}, {unplaced} unplaced" + (r.Unreadable.Count > 0 ? $", {r.Unreadable.Count} unreadable" : "") +
                       $". {r.RoomsWithoutImage.Count} of the game's {r.RoomsWithBackground} rooms got no image" +
                       (r.RoomsWithoutImage.Count is > 0 and <= 12 ? $" ({string.Join(", ", r.RoomsWithoutImage)})." : ".");
        HasMatch = true;
        OnPropertyChanged(nameof(CanWrite));
    }

    [RelayCommand]
    public async Task WriteAsync()
    {
        if (!CanWrite) return;
        var match = _match;
        string dest = DestinationFolder;
        using var cts = Begin();
        var progress = new Progress<(int Done, int Total, string Item)>(p => Report(p.Done, p.Total, p.Item == null ? null : $"Writing {p.Item}"));
        try
        {
            var lines = await Task.Run(() => match.Write(dest, progress, cts.Token), cts.Token);
            int unplaced = match.Unplaced.Count();
            WriteSummary = $"Wrote {match.Backgrounds.Count} backgrounds and {match.Objects.Count()} object images to {dest}" +
                           (unplaced > 0 ? $", and copied {unplaced} images to _unplaced." : ".") +
                           (IsUnderModsFolder(dest) ? " Turn it on in the game window's Mods view." : " Move it into the _mods folder beside the game to use it.");
            HasWritten = true;
            OnPropertyChanged(nameof(DestinationHint));
            if (BackgroundsUpscale.PackWhenDone) WriteSummary += await PackWrittenAsync(dest, cts.Token);
        }
        catch (OperationCanceledException) { WriteSummary = "Cancelled: the mod is part written."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { WriteSummary = $"Couldn't write: {ex.Message}"; }
        finally { End(); }
    }

    /// <summary>
    /// Packs the mod a tool has just written at <paramref name="dest"/> (<see cref="ModPacker"/>), on the window's progress,
    /// while the tool is still busy: what it did, as a sentence to add to the tool's summary ("" when there was nothing to pack).
    /// </summary>
    /// <summary>
    /// The loaded game's checks for hi-res images made from an export before one of its fixes (costume cels with the
    /// palette's black see-through, object images in the wrong palette: <see cref="MMUCS.Core.Scumm.ExportFixes"/>), made
    /// the first time they're wanted; null with no game loaded.
    /// </summary>
    internal MMUCS.Core.Scumm.ExportFixes Fixes =>
        _root == null ? null : LazyInitializer.EnsureInitialized(ref _fixes, () => new MMUCS.Core.Scumm.ExportFixes(_root));

    private MMUCS.Core.Scumm.ExportFixes _fixes;

    public async Task<string> PackWrittenAsync(string dest, CancellationToken token)
    {
        if (!Directory.Exists(dest)) return "";
        int scale = MMUCS.Core.Imaging.Upscaling.Upscaler.ModScale(dest) ?? 1;
        ProgressIndeterminate = false;
        var progress = new Progress<(int Done, int Total)>(p => Report(p.Done, p.Total, "Packing the mod"));
        Pack?.Stale();
        try
        {
            var r = await Task.Run(() => MMUCS.Core.Imaging.ModPacker.PackMod(dest, scale, progress, token, Fixes), token);
            if (r.Folders == 0 && r.Problems.Count == 0) return "";
            // Something upscaled again beside its pack made from an older export: packing took the old images out.
            string removed = r.Removed.Count == 0 ? "" : $" {r.Removed.Count} old image{(r.Removed.Count == 1 ? "" : "s")} or costume folder{(r.Removed.Count == 1 ? "" : "s")} made from an export before its fixes were taken out (Pack lists them).";
            return $" Packed {r.Images:N0} image{(r.Images == 1 ? "" : "s")} in {r.Folders} folder{(r.Folders == 1 ? "" : "s")}." +
                   (r.Problems.Count == 0 ? "" : $" {r.Problems.Count} folder{(r.Problems.Count == 1 ? " wasn't" : "s weren't")} packed ({r.Problems[0]}{(r.Problems.Count > 1 ? "; Pack shows the rest" : "")}).") + removed;
        }
        catch (OperationCanceledException) { return " Packing was cancelled: the folders packed so far are packed, the rest are as they were."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return $" Couldn't pack it: {ex.Message}"; }
    }

    internal bool IsUnderModsFolder(string dest) => ModsFolder != null &&
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar)), Path.GetFullPath(ModsFolder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);

    [RelayCommand]
    public async Task CheckAsync()
    {
        if (!CanCheck) return;
        _checkedOnce = true;
        bool verify = VerifyAudio;
        using var cts = Begin(indeterminate: true);
        var progress = new Progress<string>(s => ProgressText = $"Checking {s}…");
        try
        {
            var report = await Task.Run(() => ModCheck.Run(_root, _gameFile, verify, progress, cts.Token), cts.Token);
            CheckRows.Clear();
            CheckGeneral.Clear();
            foreach (var line in report.General) CheckGeneral.Add(new LevelLine(line.Level, line.Text));
            foreach (var mod in report.Mods)
                CheckRows.Add(new ModCheckRow(mod.Name,
                    $"{mod.Id}{(mod.Version.Length > 0 ? " " + mod.Version : "")} · {mod.Category}{(mod.Enabled ? "" : " · off")}",
                    mod.Worst, [.. mod.Lines.Select(l => new LevelLine(l.Level, l.Text))]));
            int warn = report.Mods.Count(m => m.Worst == ModCheck.Level.Warning), bad = report.Mods.Count(m => m.Worst == ModCheck.Level.Problem);
            CheckSummary = report.Mods.Count == 0 ? "No mods." :
                $"{report.Mods.Count} mod{(report.Mods.Count == 1 ? "" : "s")}: " +
                (warn + bad == 0 ? "nothing wrong found." : string.Join(", ", new[] { bad > 0 ? $"{bad} with problems" : null, warn > 0 ? $"{warn} with warnings" : null }.Where(s => s != null)) + ".");
        }
        catch (OperationCanceledException) { CheckSummary = "Cancelled."; }
        finally { End(); }
    }

    [RelayCommand]
    public void Cancel() => _cts?.Cancel();

    internal CancellationTokenSource Begin(bool indeterminate = false)
    {
        _cts = new CancellationTokenSource();
        ProgressIndeterminate = indeterminate;
        ProgressValue = 0;
        ProgressMaximum = 1;
        ProgressText = null;
        IsBusy = true;
        return _cts;
    }

    internal void End()
    {
        _cts = null;
        IsBusy = false;
        ProgressText = null;
    }

    internal void Report(int done, int total, string text)
    {
        ProgressMaximum = Math.Max(1, total);
        ProgressValue = done;
        if (text != null) ProgressText = $"{text} ({done}/{total})";
    }
}
