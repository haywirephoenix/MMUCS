using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Desktop.Services;

namespace MMUCS.Desktop.ViewModels;

/// <summary>One picture of an Icons run: its path in the mod, its sizes and time, and the copies it was written to.</summary>
public sealed record IconRow(string Image, string Size, string Time, string Detail, ModCheck.Level Level) : LevelRow(Level);

/// <summary>A way to upscale, for the Icons tool's list.</summary>
public sealed record UpscaleMethodItem(UpscaleMethod Method, string Title)
{
    public override string ToString() => Title;
}

/// <summary>
/// The Modding Tools window's Icons: upscales a hi-res mod's game-size pictures in place with <see cref="Upscaler"/>
/// (the icons in rooms/003_icons/objects, the verb coin's cels, anything laid out as the export), keeping the originals
/// in _source so a run can be repeated with another method. The window's progress, Cancel and busy state are the
/// parent's.
/// </summary>
public sealed partial class IconsToolViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly AppSettings _settings;

    public IReadOnlyList<UpscaleMethodItem> Methods { get; } =
    [
        new(UpscaleMethod.Trace, "Trace: smooth shapes, like a vector drawing"),
        new(UpscaleMethod.Xbrz, "xBRZ: pixel art with rounded edges (scales 2–6)"),
    ];

    internal IconsToolViewModel(ModdingToolsViewModel parent, AppSettings settings)
    {
        _parent = parent;
        _settings = settings;
        Method = Methods.FirstOrDefault(m => m.Method.ToString() == settings?.ModdingIconsMethod) ?? Methods[0];
        ModFolder = !string.IsNullOrWhiteSpace(settings?.ModdingIconsFolder) ? settings.ModdingIconsFolder : DefaultFolder;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpscale), nameof(FolderHint))]
    public partial string ModFolder { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpscale), nameof(ScaleHint))]
    public partial UpscaleMethodItem Method { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpscale), nameof(ScaleHint))]
    public partial decimal? Scale { get; set; } = 4;

    /// <summary>Upscale only some of the pictures: <see cref="Count"/> from <see cref="Start"/>.</summary>
    [ObservableProperty] public partial bool OnlySome { get; set; }
    [ObservableProperty] public partial decimal? Start { get; set; } = 0;
    [ObservableProperty] public partial decimal? Count { get; set; } = 1;

    [ObservableProperty] public partial string Summary { get; set; }
    [ObservableProperty] public partial bool HasRows { get; set; }
    public ObservableCollection<IconRow> Rows { get; } = [];

    public string DefaultFolder => _parent.ModsFolder == null ? null : Path.Combine(_parent.ModsFolder, "UpscaledIcons");

    public string FolderHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ModFolder)) return "A hi-res mod laid out as the export, with the game's pictures at their own size: the icons in rooms/003_icons/objects, the verb coin's cels in rooms/001_logo/costumes.";
            if (!Directory.Exists(ModFolder)) return "There's no folder there.";
            int n = Upscaler.Pictures(ModFolder).Count, done = Upscaler.Upscaled(ModFolder);
            if (n == 0) return "No PNGs under rooms/ in this folder.";
            return $"{n} picture{(n == 1 ? "" : "s")}" + (done == 0 ? ", none upscaled yet." : $", {done} upscaled before (the originals are in _source, and are what's upscaled again).") +
                   (File.Exists(Path.Combine(ModFolder, "mod.json")) ? "" : " There's no mod.json: one is made with the scale.");
        }
    }

    public string ScaleHint => Method?.Method == UpscaleMethod.Xbrz && Scale is < XbrzScaler.MinScale or > XbrzScaler.MaxScale
        ? $"xBRZ scales by {XbrzScaler.MinScale} to {XbrzScaler.MaxScale}."
        : "× the game's size: an 80×56 icon is 320×224 at 4. Written to mod.json.";

    public bool CanUpscale => _parent.IsIdle && Method != null && Directory.Exists(ModFolder ?? "") && Scale is >= 2 &&
                              !(Method.Method == UpscaleMethod.Xbrz && Scale is < XbrzScaler.MinScale or > XbrzScaler.MaxScale);

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged() => OnPropertyChanged(nameof(CanUpscale));

    partial void OnModFolderChanged(string value)
    {
        if (Directory.Exists(value ?? "") && Upscaler.ModScale(value) is int scale and >= 2) Scale = scale;
    }

    [RelayCommand]
    private void UseDefaultFolder() => ModFolder = DefaultFolder;

    [RelayCommand]
    public async Task UpscaleAsync()
    {
        if (!CanUpscale) return;
        string folder = ModFolder;
        var method = Method.Method;
        int scale = (int)Scale.Value;
        int start = OnlySome ? (int)(Start ?? 0) : 0;
        int? limit = OnlySome ? Math.Max(1, (int)(Count ?? 1)) : null;
        if (_settings != null)
        {
            _settings.ModdingIconsFolder = folder;
            _settings.ModdingIconsMethod = method.ToString();
            _settings.Save();
        }
        Rows.Clear();
        HasRows = false;
        Summary = null;
        using var cts = _parent.Begin(indeterminate: true);
        _parent.Report(0, 1, "Reading the pictures");
        int done = 0, failed = 0, total = 0, distinct = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = new Progress<Upscaler.Progress>(p =>
        {
            done++;
            _parent.ProgressIndeterminate = false;
            if (p.Error != null) failed++;
            string copies = p.Copies.Count == 0 ? "" : p.Copies.Count == 1 ? $"Also written to {p.Copies[0]}." : $"Also written to {p.Copies.Count} copies.";
            Rows.Add(new IconRow($"#{p.Index} {p.Name}", p.Error == null ? $"{p.Width}×{p.Height} → {p.OutWidth}×{p.OutHeight}" : "",
                                 $"{p.Time.TotalMilliseconds:0} ms", p.Error ?? copies, p.Error == null ? ModCheck.Level.Ok : ModCheck.Level.Problem));
            HasRows = true;
            _parent.Report(done, total, $"Upscaled {p.Name}");
        });
        try
        {
            await Task.Run(() =>
            {
                distinct = Upscaler.Distinct(folder).Count;
                if (start >= distinct) throw new ArgumentException($"there are {distinct} pictures to upscale (#0–#{distinct - 1}), so #{start} is past the end");
                total = limit is int l ? Math.Min(l, distinct - start) : distinct - start;
                GameMods.SetScale(folder, scale);
                Upscaler.Run(folder, new Upscaler.Options(method, scale, start, limit), ((IProgress<Upscaler.Progress>)progress).Report, cts.Token);
            }, cts.Token);
            // Let the last reports through before the summary.
            await Task.Yield();
            int next = start + total;
            Summary = $"Upscaled {total - failed} of {distinct} distinct pictures" + (start > 0 || next < distinct ? $" (#{start}–#{next - 1})" : "") +
                      $" by {method.ToString().ToLowerInvariant()} at ×{scale} in {sw.Elapsed.TotalSeconds:0.0} s" +
                      (failed > 0 ? $"; {failed} failed." : ".") +
                      (next < distinct && OnlySome ? $" The next start is {next}." : "") +
                      (_parent.IsUnderModsFolder(folder) ? " The game window shows them the next time it draws them." : " Move the mod into the _mods folder beside the game to use it.");
            if (OnlySome && next < distinct) Start = next;
        }
        catch (OperationCanceledException) { Summary = $"Cancelled after {done} picture{(done == 1 ? "" : "s")}: those are upscaled, the rest are as they were."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { Summary = $"Couldn't upscale: {ex.Message}"; }
        finally
        {
            _parent.End();
            OnPropertyChanged(nameof(FolderHint));
        }
    }
}
