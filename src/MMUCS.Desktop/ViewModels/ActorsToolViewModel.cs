using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.Services;
using MMUCS.Player.Mods;

namespace MMUCS.Desktop.ViewModels;

/// <summary>One image of an Actors run: the cels it goes to and how sure the match is.</summary>
public sealed record ActorRow(string Image, string Target, string Score, string Detail, ModCheck.Level Level) : LevelRow(Level);

/// <summary>
/// The Modding Tools window's Actors: sorts a folder of upscaled costume cels into a hi-res cel mod with
/// <see cref="CelMatcher"/>, as Backgrounds does for backgrounds (a dry run to review, then Write). The window's
/// progress, Cancel and busy state are the parent's.
/// </summary>
public sealed partial class ActorsToolViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly ScummBlock _root;
    private readonly AppSettings _settings;
    private CelMatcher.Result _match;
    private string _matchedSource;
    private int _matchedScale;

    internal ActorsToolViewModel(ModdingToolsViewModel parent, ScummBlock root, AppSettings settings)
    {
        _parent = parent;
        _root = root;
        _settings = settings;
        SourceFolder = settings?.ModdingActorsSource;
        DestinationFolder = DefaultDestination;
    }

    /// <summary>Upscaled cels of one's own to match (else the section upscales with a model).</summary>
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
    public ObservableCollection<ActorRow> Rows { get; } = [];

    public string DefaultDestination => _parent.ModsFolder == null ? null : Path.Combine(_parent.ModsFolder, "UpscaledActors");

    public string SourceHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SourceFolder)) return "The folder of upscaled cels: PNG, all at one scale, in the export's folders or named anyhow (subfolders are read).";
            if (!Directory.Exists(SourceFolder)) return "There's no folder there.";
            int n = CelMatcher.Files(SourceFolder).Count;
            return n == 0 ? "No PNG or JPEG images in this folder or under it." : $"{n} image{(n == 1 ? "" : "s")} to match.";
        }
    }

    public string DestinationHint =>
        string.IsNullOrWhiteSpace(DestinationFolder) ? "The mod folder to write." :
        File.Exists(Path.Combine(DestinationFolder, "mod.json"))
            ? "This mod exists: its mod.json keeps what it says and gets the scale; cels with the same names are replaced."
            : "A new mod: mod.json is made with the scale, turned on.";

    public bool CanMatch => _parent.IsIdle && _root != null && Directory.Exists(SourceFolder ?? "") && Scale is >= 1;
    /// <summary>Write needs a match of the folder and scale as they are now.</summary>
    public bool CanWrite => _parent.IsIdle && _match != null && _matchedSource == SourceFolder && _matchedScale == (int)(Scale ?? 0) &&
                            !string.IsNullOrWhiteSpace(DestinationFolder);

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanMatch));
        OnPropertyChanged(nameof(CanWrite));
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
        if (!CanMatch) return;
        string source = SourceFolder;
        int scale = (int)Scale.Value;
        if (_settings != null)
        {
            _settings.ModdingActorsSource = source;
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
            var result = await Task.Run(() => CelMatcher.Match(_root, source, scale, progress, cts.Token), cts.Token);
            _match = result;
            _matchedSource = source;
            _matchedScale = scale;
            Show(result);
        }
        catch (OperationCanceledException) { MatchSummary = "Cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MatchSummary = $"Couldn't read the folder: {ex.Message}"; }
        finally { _parent.End(); }
    }

    private void Show(CelMatcher.Result r)
    {
        foreach (var image in r.Images)
        {
            string target = image.Targets.Count switch
            {
                0 => image.Placement == CelMatcher.Placement.Unplaced ? "_unplaced/" + image.Name : "—",
                1 => image.Targets[0],
                _ => $"{image.Targets[0]} and {image.Targets.Count - 1} more",
            };
            string detail = image.Placement switch
            {
                CelMatcher.Placement.Named => image.Note ?? "By its name in the export's folders.",
                CelMatcher.Placement.Matched =>
                    (image.Targets.Count > 1 ? $"The same drawing in {image.Targets.Count} cels, all written. " : "") +
                    (image.Second != null ? $"Runner-up {image.Second} {image.SecondScore:0.000}" : "The only cel of its size."),
                _ => $"Matches no cel: {image.Note}. Copied to _unplaced to sort by hand.",
            };
            // A named image that's another size without an offset, or looks unlike its cel, is worth a look; so is a close runner-up.
            var level = image.Placement switch
            {
                CelMatcher.Placement.Unplaced => ModCheck.Level.Warning,
                CelMatcher.Placement.Named when image.Note != null && image.Offset == null => ModCheck.Level.Warning,
                CelMatcher.Placement.Named when image.Note != null => ModCheck.Level.Note,
                CelMatcher.Placement.Matched when image.Second != null && image.SecondScore > (image.Score ?? 0) - 0.02 => ModCheck.Level.Note,
                _ => ModCheck.Level.Ok,
            };
            Rows.Add(new ActorRow(image.Name, target, image.Score is { } s ? $"{s:0.000}" : "", detail, level));
        }
        foreach (var file in r.Unreadable)
            Rows.Add(new ActorRow(Path.GetRelativePath(r.Folder, file).Replace('\\', '/'), "—", "", "Won't read as an image.", ModCheck.Level.Problem));
        int named = r.Images.Count(i => i.Placement == CelMatcher.Placement.Named), matched = r.Images.Count(i => i.Placement == CelMatcher.Placement.Matched);
        MatchSummary = $"{r.Images.Count} images: {named} by name, {matched} by picture, {r.Unplaced.Count()} unplaced" +
                       (r.Unreadable.Count > 0 ? $", {r.Unreadable.Count} unreadable" : "") +
                       $". They make {r.CelCount} cel{(r.CelCount == 1 ? "" : "s")} in {r.CostumeCount} costume{(r.CostumeCount == 1 ? "" : "s")}" +
                       (r.GameCels > 0 ? $". The unnamed images were compared with {r.GameDrawings} different drawings of their sizes, of the game's {r.GameCels} cels." : ".");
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
        var progress = new Progress<(int Done, int Total, string Item)>(p => _parent.Report(p.Done, p.Total, p.Item == null ? null : $"Writing {p.Item}"));
        try
        {
            await Task.Run(() => match.Write(dest, progress, cts.Token), cts.Token);
            int unplaced = match.Unplaced.Count();
            WriteSummary = $"Wrote {match.CelCount} cels in {match.CostumeCount} costumes to {dest}" +
                           (unplaced > 0 ? $", and copied {unplaced} images to _unplaced." : ".") +
                           (_parent.IsUnderModsFolder(dest) ? " Turn it on in the game window's Mods view." : " Move it into the _mods folder beside the game to use it.");
            HasWritten = true;
            OnPropertyChanged(nameof(DestinationHint));
            if (_parent.ActorsUpscale.PackWhenDone) WriteSummary += await _parent.PackWrittenAsync(dest, cts.Token);
        }
        catch (OperationCanceledException) { WriteSummary = "Cancelled: the mod is part written."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { WriteSummary = $"Couldn't write: {ex.Message}"; }
        finally { _parent.End(); }
    }
}
