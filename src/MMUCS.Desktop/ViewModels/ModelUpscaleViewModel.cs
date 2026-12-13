using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Scumm;

namespace MMUCS.Desktop.ViewModels;

/// <summary>One job of an upscale run: what it is, its sizes and time, and how it went.</summary>
public sealed record UpscaleRow(string Image, string Size, string Time, string Detail, ModCheck.Level Level) : LevelRow(Level);

/// <summary>
/// A Modding Tools section's "Upscale with a model": the upscaler (shared, <see cref="NeuralUpscalerViewModel"/>), the
/// model and scale this section runs it at, and the mod it writes, made with <see cref="ModUpscaler"/> straight from the
/// loaded game as sprite sheets (and, for Backgrounds, the backgrounds themselves). The window's progress, Cancel and
/// busy state are the parent's. The choice and mod are kept through <paramref name="choice"/> and <paramref name="mod"/>.
/// </summary>
public sealed partial class ModelUpscaleViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly ScummBlock _root;
    private readonly (bool Backgrounds, bool Objects, bool Costumes, bool Icons) _kinds;
    private readonly string _modName;
    private readonly Action<string> _saveChoice, _saveMod;
    private readonly Action<bool> _savePack;
    private bool _restoring;

    internal ModelUpscaleViewModel(ModdingToolsViewModel parent, ScummBlock root, (bool Backgrounds, bool Objects, bool Costumes, bool Icons) kinds, string modName,
                                   (Func<string> Get, Action<string> Set) choice, (Func<string> Get, Action<string> Set) mod,
                                   (Func<bool> Get, Action<bool> Set) pack)
    {
        _parent = parent;
        _root = root;
        _kinds = kinds;
        _modName = modName;
        _saveChoice = choice.Set;
        _saveMod = mod.Set;
        foreach (var u in parent.Upscalers)
        {
            u.PropertyChanged += OnUpscalerPropertyChanged;
            u.ModelFetched += name => { if (u == Upscaler) Model = Models.FirstOrDefault(m => m.Name == name) ?? Model; };
        }
        DestinationFolder = !string.IsNullOrWhiteSpace(mod.Get()) ? mod.Get() : DefaultDestination;
        PackWhenDone = pack.Get();
        _savePack = pack.Set;
        Restore(choice.Get());
    }

    /// <summary>The upscalers to pick from: the parent's, shared by every section.</summary>
    public IReadOnlyList<NeuralUpscalerViewModel> Upscalers => _parent.Upscalers;

    // The lists come before what's picked from them: a list box given a new list drops its selection (and writes null
    // back through SelectedModel or SelectedScale, which ignore it), then picks it again from the next notification.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Models), nameof(SelectedModel), nameof(Scales), nameof(SelectedScale), nameof(CanRun))]
    public partial NeuralUpscalerViewModel Upscaler { get; set; }

    public IReadOnlyList<UpscaleModel> Models => Upscaler?.Models ?? [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedModel), nameof(Scales), nameof(SelectedScale), nameof(CanRun))]
    public partial UpscaleModel Model { get; set; }

    /// <summary>
    /// <see cref="Model"/> for the list box: a null it writes while its list changes is ignored. (Same value, a model of
    /// the old list, can't be selected in the new one, so it's null while that's so.)
    /// </summary>
    public UpscaleModel SelectedModel
    {
        get => Model != null && Models.Contains(Model) ? Model : null;
        set { if (value != null) Model = value; }
    }

    public IReadOnlyList<int> Scales => Model?.Scales ?? [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedScale), nameof(CanRun), nameof(DestinationHint))]
    public partial int Scale { get; set; }

    /// <summary>
    /// <see cref="Scale"/> for the list box, which writes null while its list changes (an int can't take it): ignored, and
    /// the scale is picked again once the new list is in. Null while the scale isn't on the list.
    /// </summary>
    public int? SelectedScale
    {
        get => Scales.Contains(Scale) ? Scale : null;
        set { if (value is int s) Scale = s; }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun), nameof(DestinationHint))]
    public partial string DestinationFolder { get; set; }

    /// <summary>
    /// Pack the mod when it's written (<see cref="ModdingToolsViewModel.PackWrittenAsync"/>): this section's, whether it's
    /// upscaled with a model or written from images of one's own.
    /// </summary>
    [ObservableProperty] public partial bool PackWhenDone { get; set; }

    partial void OnPackWhenDoneChanged(bool value) => _savePack?.Invoke(value);

    /// <summary>Upscale again what's already in the mod.</summary>
    [ObservableProperty] public partial bool Force { get; set; }

    /// <summary>Upscale only some of the jobs: <see cref="Count"/> from <see cref="Start"/>.</summary>
    [ObservableProperty] public partial bool OnlySome { get; set; }
    [ObservableProperty] public partial decimal? Start { get; set; } = 0;
    [ObservableProperty] public partial decimal? Count { get; set; } = 1;

    [ObservableProperty] public partial string Summary { get; set; }
    [ObservableProperty] public partial bool HasRows { get; set; }
    [ObservableProperty] public partial bool HasWritten { get; set; }
    public ObservableCollection<UpscaleRow> Rows { get; } = [];

    /// <summary>The mods folder beside the game.</summary>
    public string ModsFolder => _parent.ModsFolder;

    public string DefaultDestination => _parent.ModsFolder == null ? null : Path.Combine(_parent.ModsFolder, _modName);

    /// <summary>What's upscaled, for the section's note.</summary>
    public string What => string.Join(", ", new[]
    {
        _kinds.Backgrounds ? "each room's background (background.png)" : null,
        _kinds.Objects ? "its object images as sprite sheets (objects/sheet.png; in 003_icons only the inventory's backdrop)" : null,
        _kinds.Costumes ? "each costume's cels as sprite sheets (costumes/akos_…/sheet.png), the verb coin's among them" : null,
        _kinds.Icons ? "the inventory icons and cursors as a sprite sheet (rooms/003_icons/objects/icons.png); the inventory's backdrop is Backgrounds', the verb coin Actors'" : null,
    }.Where(s => s != null));

    /// <summary>The section's note on what "Upscale" does.</summary>
    public string Intro => $"Upscales {What}, straight from the game: no export. A neural upscaler is a separate program MMUCS fetches and runs on the GPU; Built-in is MMUCS's own pixel-art scalers. The scale picked is the mod's.";

    public string DestinationHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(DestinationFolder)) return "The mod folder to write.";
            if (!File.Exists(Path.Combine(DestinationFolder, "mod.json"))) return $"A new mod: mod.json is made with the scale (×{Scale}), turned on.";
            int? scale = MMUCS.Core.Imaging.Upscaling.Upscaler.ModScale(DestinationFolder);
            return scale is int s && s != Scale && _kinds.Backgrounds
                ? $"This mod is at ×{s}: its mod.json becomes ×{Scale}, and backgrounds already in it at ×{s} would be drawn wrong. Upscale them again (Redo) or use another mod."
                : "This mod exists: its mod.json keeps what it says and gets the scale; what's already in it is skipped unless Redo is on.";
        }
    }

    public bool CanRun => _parent.IsIdle && _root != null && Upscaler?.HasProgram == true && Model != null && Scales.Contains(Scale) &&
                          !string.IsNullOrWhiteSpace(DestinationFolder);

    /// <summary>Whether the window is free to start something.</summary>
    public bool IsIdle => _parent.IsIdle;

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanRun));
    }

    private void OnUpscalerPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (sender != Upscaler || e.PropertyName is not (nameof(NeuralUpscalerViewModel.Models) or nameof(NeuralUpscalerViewModel.Program))) return;
        // Installed, a program chosen, or a model fetched: its models again, keeping the one picked where it's still there.
        string name = Model?.Name;
        OnPropertyChanged(nameof(Models));
        Model = Models.FirstOrDefault(m => m.Name == name) ?? Models.FirstOrDefault(m => m.Name == Upscaler.Upscaler.DefaultModel) ?? Models.FirstOrDefault();
        // The model may be equal to the one before (a record) and so not notify: pick it again in the new list either way.
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(Scales));
        OnPropertyChanged(nameof(SelectedScale));
        OnPropertyChanged(nameof(CanRun));
    }

    partial void OnUpscalerChanged(NeuralUpscalerViewModel value)
    {
        if (_restoring) return;
        Model = Models.FirstOrDefault(m => m.Name == value?.Upscaler.DefaultModel) ?? Models.FirstOrDefault();
        SaveChoice();
    }

    partial void OnModelChanged(UpscaleModel value)
    {
        if (_restoring) return;
        if (value != null && !value.Scales.Contains(Scale)) Scale = value.PreferredScale;
        SaveChoice();
    }

    partial void OnScaleChanged(int value)
    {
        if (!_restoring) SaveChoice();
    }

    private void SaveChoice() => _saveChoice($"{Upscaler?.Title}|{Model?.Name}|{Scale}");

    /// <summary>The upscaler, model and scale as last saved ("Title|model|scale"), else the first installed upscaler's default.</summary>
    private void Restore(string saved)
    {
        _restoring = true;
        string[] parts = (saved ?? "").Split('|');
        Upscaler = Upscalers.FirstOrDefault(u => u.Title == parts[0]) ?? Upscalers.FirstOrDefault(u => u.HasProgram) ?? Upscalers.FirstOrDefault();
        Model = Models.FirstOrDefault(m => parts.Length > 1 && m.Name == parts[1])
                ?? Models.FirstOrDefault(m => m.Name == Upscaler?.Upscaler.DefaultModel) ?? Models.FirstOrDefault();
        Scale = parts.Length > 2 && int.TryParse(parts[2], out int s) && Model?.Scales.Contains(s) == true ? s : Model?.PreferredScale ?? 4;
        _restoring = false;
    }

    [RelayCommand]
    private void UseDefaultDestination() => DestinationFolder = DefaultDestination;

    [RelayCommand]
    public async Task RunAsync()
    {
        if (!CanRun) return;
        string dest = DestinationFolder;
        var options = new ModUpscaler.Options(Upscaler.Upscaler, Upscaler.Program, Model.Name, Scale, Force);
        _saveMod(dest);
        Rows.Clear();
        HasRows = false;
        Summary = null;
        using var cts = _parent.Begin(indeterminate: true);
        _parent.ProgressText = "Finding what to upscale…";
        int done = 0, written = 0, skipped = 0, failed = 0, redone = 0, total = 0, start = 0, count = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = new Progress<ModUpscaler.Progress>(p =>
        {
            done++;
            if (p.Error != null && !p.Skipped) failed++;
            else if (p.Skipped) skipped++;
            else written++;
            if (p.Redone && p.Error == null) redone++;
            var level = p.Error != null && !p.Skipped ? ModCheck.Level.Problem : p.Skipped ? ModCheck.Level.Note : ModCheck.Level.Ok;
            string detail = p.Error ?? (p.Skipped ? "Already in the mod: skipped (Redo upscales it again)."
                : p.Redone ? $"{p.Job.Output}: upscaled again, its pack in the mod made from the export that made black see-through" : p.Job.Output);
            Rows.Add(new UpscaleRow($"#{p.Index} {p.Job.Name}", p.Size, p.Skipped ? "" : $"{p.Time.TotalSeconds:0.0} s", detail, level));
            HasRows = true;
            _parent.ProgressIndeterminate = false;
            _parent.Report(done, count, $"{(p.Skipped ? "Skipped" : "Upscaled")} {p.Job.Name}");
        });
        try
        {
            await Task.Run(async () =>
            {
                var jobs = ModUpscaler.Plan(_root, _kinds.Backgrounds, _kinds.Objects, _kinds.Costumes, _kinds.Icons);
                total = jobs.Count;
                if (total == 0) throw new ArgumentException("the game has nothing of this kind to upscale");
                start = OnlySome ? (int)(Start ?? 0) : 0;
                if (start >= total) throw new ArgumentException($"there are {total} to upscale (#0–#{total - 1}), so #{start} is past the end");
                count = OnlySome ? Math.Min(Math.Max(1, (int)(Count ?? 1)), total - start) : total - start;
                await ModUpscaler.RunAsync(jobs, dest, options with { Start = start, Limit = count }, ((IProgress<ModUpscaler.Progress>)progress).Report, cts.Token);
            }, cts.Token);
            // Let the last reports through before the summary.
            await Task.Yield();
            int next = start + count;
            Summary = $"Upscaled {written} of {total} with {options.Upscaler.Title} {options.Model} at ×{options.Scale} in {sw.Elapsed.TotalSeconds:0} s" +
                      (start > 0 || next < total ? $" (#{start}–#{next - 1})" : "") +
                      (skipped > 0 ? $"; {skipped} already in the mod" : "") + (failed > 0 ? $"; {failed} failed" : "") +
                      (redone > 0 ? $"; {redone} upscaled again, made before from the export that made black see-through (packing takes their old images out)" : "") + "." +
                      (OnlySome && next < total ? $" The next start is {next}." : "") +
                      (_parent.IsUnderModsFolder(dest) ? " The game window shows them the next time it draws them." : " Move the mod into the _mods folder beside the game to use it.");
            if (OnlySome && next < total) Start = next;
            HasWritten = written > 0 || skipped > 0;
            if (PackWhenDone && written > 0) Summary += await _parent.PackWrittenAsync(dest, cts.Token);
        }
        catch (OperationCanceledException) { Summary = $"Cancelled after {written} upscaled: those are in the mod, the rest aren't."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { Summary = $"Couldn't upscale: {ex.Message}"; }
        finally
        {
            _parent.End();
            OnPropertyChanged(nameof(DestinationHint));
        }
    }
}
