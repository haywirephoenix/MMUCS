using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Imaging.Vector;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.Rendering;
using MMUCS.Desktop.Services;
using MMUCS.Player.Rooms;
using SkiaSharp;

namespace MMUCS.Desktop.ViewModels;

/// <summary>Where the SVG cels tool's pictures come from, for its list.</summary>
public sealed record CelSourceItem(CelSource Source, string Title)
{
    public override string ToString() => Title;
}

/// <summary>A cel as the SVG cels tool shows it: the game's pixels, the picture traced, and the SVG, at the zoom; and how it traced.</summary>
public sealed record SvgCelPreview(RgbaImage Game, RgbaImage Picture, RgbaImage Svg, string Stats);

/// <summary>
/// The Modding Tools window's SVG cels: one costume cel traced into an SVG cel (<see cref="CelTracer"/>) live as the
/// settings change, shown beside the game's pixels and the picture it was traced from, with how it traced (paths, bytes,
/// pixels that differ back at the game's size, outline drift, time); then Write traces the chosen cels into a hi-res mod.
/// The picture is the game's pixels or an upscaled one: MMUCS's own upscalers, Real-ESRGAN (<see cref="RealEsrgan"/>,
/// installed from here), or a hi-res mod's cel PNGs. The window's progress, Cancel and busy state are the parent's (for
/// Write and the install); the preview runs on its own and starts again when a setting changes.
/// </summary>
public sealed partial class SvgCelsToolViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly ScummBlock _root;
    private readonly AppSettings _settings;
    private CancellationTokenSource _previewCts;
    private readonly Dictionary<int, CostumeTracing> _costumes = [];
    // Upscaled pictures by cel and how they were made: Real-ESRGAN's take seconds.
    private readonly Dictionary<string, uint[]> _pictures = [];

    public IReadOnlyList<CelSourceItem> Sources { get; } =
    [
        new(CelSource.Game, "Game pixels: traced as they are"),
        new(CelSource.Nearest, "Nearest: pixels repeated (the control)"),
        new(CelSource.Xbrz, "xBRZ: pixel art with rounded edges"),
        new(CelSource.PixelTracer, "PixelTracer: each colour traced smooth"),
        new(CelSource.Esrgan, "Real-ESRGAN: a neural upscaler (install below)"),
        new(CelSource.Mod, "A hi-res mod's cel PNGs"),
    ];

    internal SvgCelsToolViewModel(ModdingToolsViewModel parent, ScummBlock root, AppSettings settings)
    {
        _parent = parent;
        _root = root;
        _settings = settings;
        Source = Sources.FirstOrDefault(s => s.Source.ToString() == settings?.ModdingSvgSource) ?? Sources[2];
        ModFolder = settings?.ModdingSvgModFolder;
        Destination = DefaultDestination;
        RefreshEsrgan();
        EsrganModel = EsrganModels.FirstOrDefault(m => m.Name == settings?.ModdingEsrganModel)
                      ?? EsrganModels.FirstOrDefault(m => m.Name == "realesrgan-x4plus-anime") ?? EsrganModels.FirstOrDefault();
        _ready = true;
    }

    private readonly bool _ready;

    // ── The cel and how it's traced ─────────────────────────────────────────

    [ObservableProperty] public partial decimal? Costume { get; set; } = 2;
    [ObservableProperty] public partial decimal? Cel { get; set; } = 687;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEsrgan), nameof(IsMod), nameof(UsesScale), nameof(CanWrite))]
    public partial CelSourceItem Source { get; set; }

    public bool IsEsrgan => Source?.Source == CelSource.Esrgan;
    public bool IsMod => Source?.Source == CelSource.Mod;
    /// <summary>The scale applies to the upscalers MMUCS runs (a mod has its own, Real-ESRGAN its model's).</summary>
    public bool UsesScale => Source?.Source is CelSource.Nearest or CelSource.Xbrz or CelSource.PixelTracer;

    [ObservableProperty] public partial decimal? Scale { get; set; } = 4;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite))]
    public partial string ModFolder { get; set; }

    [ObservableProperty] public partial decimal? Merge { get; set; } = 0;
    [ObservableProperty] public partial bool Clip { get; set; }
    [ObservableProperty] public partial double Tolerance { get; set; } = 1;
    [ObservableProperty] public partial double Zoom { get; set; } = 4;

    // ── Preview ─────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GameBitmap), nameof(PictureBitmap), nameof(SvgBitmap), nameof(HasPreview))]
    public partial SvgCelPreview Preview { get; set; }

    [ObservableProperty] public partial string PreviewStatus { get; set; }
    [ObservableProperty] public partial bool IsPreviewing { get; set; }

    public bool HasPreview => Preview != null;
    private Bitmap _gameBitmap, _pictureBitmap, _svgBitmap;
    public Bitmap GameBitmap => _gameBitmap ??= Preview?.Game?.ToBitmap();
    public Bitmap PictureBitmap => _pictureBitmap ??= Preview?.Picture?.ToBitmap();
    public Bitmap SvgBitmap => _svgBitmap ??= Preview?.Svg?.ToBitmap();

    partial void OnPreviewChanged(SvgCelPreview value) => (_gameBitmap, _pictureBitmap, _svgBitmap) = (null, null, null);

    partial void OnCostumeChanged(decimal? value) => SchedulePreview();
    partial void OnCelChanged(decimal? value) => SchedulePreview();
    partial void OnScaleChanged(decimal? value) => SchedulePreview();
    partial void OnMergeChanged(decimal? value) => SchedulePreview();
    partial void OnClipChanged(bool value) => SchedulePreview();
    partial void OnToleranceChanged(double value) => SchedulePreview();
    partial void OnZoomChanged(double value) => SchedulePreview();
    partial void OnEsrganModelChanged(RealEsrgan.Model value) => SchedulePreview();

    partial void OnSourceChanged(CelSourceItem value)
    {
        Save(s => s.ModdingSvgSource = value?.Source.ToString());
        SchedulePreview();
    }

    partial void OnModFolderChanged(string value)
    {
        if (Directory.Exists(value ?? "") && Upscaler.ModScale(value) is int scale and >= 2) Scale = scale;
        Save(s => s.ModdingSvgModFolder = value);
        SchedulePreview();
    }

    /// <summary>Starts the preview again after a moment, so dragging a slider doesn't start one per step.</summary>
    private void SchedulePreview()
    {
        if (!_ready || _root == null) return;
        _ = RefreshAsync(delay: 150);
    }

    /// <summary>Traces the cel with the settings as they are and shows it (after <paramref name="delay"/> ms, in which a newer one may start).</summary>
    public async Task RefreshAsync(int delay = 0)
    {
        _previewCts?.Cancel();
        var cts = _previewCts = new CancellationTokenSource();
        try
        {
            if (delay > 0) await Task.Delay(delay, cts.Token);
            var settings = Snapshot();
            IsPreviewing = true;
            PreviewStatus = settings.Source == CelSource.Esrgan && !_pictures.ContainsKey(settings.PictureKey) ? "Upscaling with Real-ESRGAN…" : "Tracing…";
            var preview = await Task.Run(() => Trace(settings, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            Preview = preview;
            PreviewStatus = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            if (!cts.IsCancellationRequested) PreviewStatus = ex.Message;
        }
        finally
        {
            if (_previewCts == cts) IsPreviewing = false;
        }
    }

    /// <summary>The settings a trace reads, taken on the UI thread.</summary>
    private sealed record Settings(int Costume, int Cel, CelSource Source, int Scale, string ModFolder, string Program, string Model,
                                   CelTracer.Options Options, double Zoom)
    {
        public string PictureKey => $"{Costume}/{Cel}/{Source}/{Scale}/{ModFolder}/{Model}";
    }

    private Settings Snapshot()
    {
        int scale = Source?.Source switch
        {
            CelSource.Esrgan => EsrganScale,
            CelSource.Mod => Directory.Exists(ModFolder ?? "") ? Upscaler.ModScale(ModFolder) ?? 0 : 0,
            CelSource.Game => 1,
            _ => (int)(Scale ?? 4),
        };
        return new Settings((int)(Costume ?? 0), (int)(Cel ?? 0), Source?.Source ?? CelSource.Game, scale, ModFolder, EsrganProgram,
                            EsrganModel?.Name, new CelTracer.Options((int)(Merge ?? 0), Clip, Tolerance), Math.Clamp(Zoom, 1, 16));
    }

    /// <summary>Real-ESRGAN's scale: its model's, 4 where it has that.</summary>
    private int EsrganScale => EsrganModel?.Scales is { Count: > 0 } s ? (s.Contains(4) ? 4 : s.Max()) : 4;

    private CostumeTracing Costumes(int number)
    {
        lock (_costumes)
        {
            if (!_costumes.TryGetValue(number, out var costume))
                _costumes[number] = costume = CostumeTracing.Open(_root, number) ?? throw new ArgumentException($"The game has no costume {number}.");
            return costume;
        }
    }

    /// <summary>The upscaled picture <paramref name="s"/> traces (null for the game's pixels): MMUCS's, Real-ESRGAN's or the mod's.</summary>
    private uint[] Picture(Settings s, CostumeTracing costume, IndexedSurface cel, CancellationToken cancel)
    {
        if (s.Source == CelSource.Game) return null;
        lock (_pictures)
            if (_pictures.TryGetValue(s.PictureKey, out var cached)) return cached;
        uint[] picture;
        switch (s.Source)
        {
            case CelSource.Esrgan:
                if (s.Program == null) throw new InvalidOperationException("Real-ESRGAN isn't installed: Install it below, or choose its program.");
                if (s.Model == null) throw new InvalidOperationException("Real-ESRGAN has no models beside its program.");
                picture = RealEsrgan.Upscale(s.Program, [(costume.Argb(cel), cel.Width, cel.Height)], s.Model, s.Scale, cancel)[0];
                break;
            case CelSource.Mod:
                if (costume.Folder == null) throw new ArgumentException("This costume is in no room, so has no folder in a mod.");
                if (s.Scale < 2) throw new ArgumentException("Choose a hi-res mod (one with a \"scale\" over 1 in its mod.json).");
                string file = Path.Combine(s.ModFolder, costume.Folder, $"cel_{s.Cel:D3}.png");
                if (!File.Exists(file)) throw new IOException($"The mod has no {Path.Combine(costume.Folder, $"cel_{s.Cel:D3}.png")}.");
                var png = PngReader.Load(file);
                if (png.Width != cel.Width * s.Scale || png.Height != cel.Height * s.Scale)
                    throw new InvalidDataException($"Its cel_{s.Cel:D3}.png is {png.Width}×{png.Height}, not the cel's {cel.Width}×{cel.Height} at ×{s.Scale}.");
                picture = png.ToArgb();
                break;
            default:
                picture = CostumeTracing.Upscale(costume.Argb(cel), cel.Width, cel.Height, s.Source, s.Scale);
                break;
        }
        lock (_pictures) _pictures[s.PictureKey] = picture;
        return picture;
    }

    private SvgCelPreview Trace(Settings s, CancellationToken cancel)
    {
        var costume = Costumes(s.Costume);
        var cel = costume.Cel(s.Cel) ?? throw new ArgumentException($"Costume {s.Costume} has no cel {s.Cel}, or it's empty (it has {costume.CelCount}).");
        var picture = Picture(s, costume, cel, cancel);
        cancel.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();
        var svg = costume.Trace(cel, picture, s.Scale, s.Options);
        double ms = sw.Elapsed.TotalMilliseconds;
        int bytes = System.Text.Encoding.UTF8.GetByteCount(costume.Write(svg, Math.Max(2, s.Scale)));
        var (differ, opaque) = costume.Compare(svg, cel);
        double drift = costume.Drift(svg, cel);
        cancel.ThrowIfCancellationRequested();

        int w = Math.Max(1, (int)Math.Round(cel.Width * s.Zoom)), h = Math.Max(1, (int)Math.Round(cel.Height * s.Zoom));
        var game = Render(costume.Argb(cel), cel.Width, cel.Height, w, h, nearest: true);
        var shown = picture == null ? null : Render(picture, cel.Width * s.Scale, cel.Height * s.Scale, w, h, nearest: s.Zoom >= s.Scale);
        var art = new SvgCelArt(svg, Math.Max(1, s.Scale));
        var drawn = Draw(w, h, canvas => art.Draw(canvas, SKMatrix.CreateScale((float)(s.Zoom / Math.Max(1, s.Scale)), (float)(s.Zoom / Math.Max(1, s.Scale)))));
        string stats = $"Cel {s.Cel}, {cel.Width}×{cel.Height}: {svg.Fills.Count} paths, {bytes:N0} bytes of SVG, traced in {ms:0} ms. " +
                       $"Back at the game's size {differ} of {opaque} pixels differ ({100.0 * differ / Math.Max(1, opaque):0.00}%); " +
                       $"outlines sit {drift:0.000} px from the pixels' edges on average.";
        return new SvgCelPreview(game, shown, drawn, stats);
    }

    private static RgbaImage Render(uint[] argb, int w, int h, int toW, int toH, bool nearest)
    {
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
        }
        using var image = new RgbaImage(w, h, rgba).ToSkImage();
        var sampling = nearest ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell);
        return Draw(toW, toH, canvas => canvas.DrawImage(image, new SKRect(0, 0, toW, toH), sampling));
    }

    private static RgbaImage Draw(int w, int h, Action<SKCanvas> draw)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            draw(canvas);
        }
        return new RgbaImage(w, h, bitmap.Bytes);
    }

    // ── Real-ESRGAN ─────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEsrgan), nameof(EsrganStatus), nameof(CanWrite))]
    public partial string EsrganProgram { get; set; }

    [ObservableProperty] public partial IReadOnlyList<RealEsrgan.Model> EsrganModels { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite))]
    public partial RealEsrgan.Model EsrganModel { get; set; }

    public bool HasEsrgan => EsrganProgram != null;

    public string EsrganStatus => EsrganProgram == null
        ? RealEsrgan.DownloadUrl() == null
            ? "Real-ESRGAN has builds for Windows, Linux and macOS only."
            : $"Not installed. Install fetches its portable build ({RealEsrgan.Release}, about 45 MB, from its GitHub release) into {RealEsrgan.InstallFolder}. It runs on the GPU through Vulkan."
        : $"Installed: {EsrganProgram}";

    public bool CanInstall => _parent.IsIdle && RealEsrgan.DownloadUrl() != null;

    /// <summary>Looks for the program again (the one chosen, the installed copy, one on the PATH) and its models.</summary>
    public void RefreshEsrgan()
    {
        EsrganProgram = RealEsrgan.Find(_settings?.ModdingEsrganProgram);
        var previous = EsrganModel?.Name;
        EsrganModels = EsrganProgram == null ? [] : RealEsrgan.Models(EsrganProgram);
        EsrganModel = EsrganModels.FirstOrDefault(m => m.Name == previous) ?? EsrganModels.FirstOrDefault(m => m.Name == "realesrgan-x4plus-anime") ?? EsrganModels.FirstOrDefault();
    }

    /// <summary>Uses a Real-ESRGAN program the user picked (its models folder beside it).</summary>
    public void ChooseProgram(string file)
    {
        Save(s => s.ModdingEsrganProgram = file);
        RefreshEsrgan();
        SchedulePreview();
    }

    partial void OnEsrganModelChanging(RealEsrgan.Model value) => Save(s => s.ModdingEsrganModel = value?.Name);

    [RelayCommand]
    public async Task InstallAsync()
    {
        if (!CanInstall) return;
        using var cts = _parent.Begin(indeterminate: true);
        _parent.ProgressText = "Fetching Real-ESRGAN…";
        var progress = new Progress<(long Done, long? Total)>(p =>
        {
            if (p.Total is long total)
            {
                _parent.ProgressIndeterminate = false;
                _parent.ProgressMaximum = total;
                _parent.ProgressValue = p.Done;
            }
            _parent.ProgressText = $"Fetching Real-ESRGAN… {p.Done / 1048576.0:0.0} MB" + (p.Total is long t ? $" of {t / 1048576.0:0.0} MB" : "");
        });
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MMUCS");
            await RealEsrgan.InstallAsync(http, progress, cts.Token);
            Save(s => s.ModdingEsrganProgram = null);
            RefreshEsrgan();
            InstallSummary = EsrganProgram == null ? "Installed, but its program wasn't found." : $"Installed, with {EsrganModels.Count} model{(EsrganModels.Count == 1 ? "" : "s")}.";
            SchedulePreview();
        }
        catch (OperationCanceledException) { InstallSummary = "Cancelled."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            InstallSummary = $"Couldn't install: {ex.Message}";
        }
        finally { _parent.End(); }
    }

    [ObservableProperty] public partial string InstallSummary { get; set; }

    // ── Write ───────────────────────────────────────────────────────────────

    /// <summary>The animations whose cels Write traces (Guybrush's walk is 2), and/or cel numbers; both empty: every cel.</summary>
    [ObservableProperty] public partial string Animations { get; set; } = "2";
    [ObservableProperty] public partial string Cels { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite))]
    public partial string Destination { get; set; }

    [ObservableProperty] public partial string WriteSummary { get; set; }
    [ObservableProperty] public partial bool HasWritten { get; set; }

    public string DefaultDestination => _parent.ModsFolder == null ? null : Path.Combine(_parent.ModsFolder, "SvgCels");

    public bool CanWrite => _parent.IsIdle && _root != null && !string.IsNullOrWhiteSpace(Destination) && Source != null &&
                            (Source.Source != CelSource.Esrgan || (EsrganProgram != null && EsrganModel != null)) &&
                            (Source.Source != CelSource.Mod || Directory.Exists(ModFolder ?? ""));

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanWrite));
        OnPropertyChanged(nameof(CanInstall));
    }

    [RelayCommand]
    private void UseDefaultDestination() => Destination = DefaultDestination;

    private static IEnumerable<int> Numbers(string text, string what) =>
        (text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => int.TryParse(t, out int n) && n >= 0 ? n : throw new ArgumentException($"{what}: \"{t}\" isn't a number."));

    [RelayCommand]
    public async Task WriteAsync()
    {
        if (!CanWrite) return;
        var s = Snapshot();
        string dest = Destination;
        string animations = Animations, celsText = Cels;
        WriteSummary = null;
        HasWritten = false;
        using var cts = _parent.Begin(indeterminate: true);
        _parent.ProgressText = "Reading the costume…";
        int written = 0, skipped = 0, total = 0;
        var skips = new List<string>();
        var sw = Stopwatch.StartNew();
        var progress = new Progress<(int Done, int Total, string Text)>(p =>
        {
            _parent.ProgressIndeterminate = false;
            _parent.Report(p.Done, p.Total, p.Text);
        });
        IProgress<(int, int, string)> report = progress;
        try
        {
            string folder = null;
            await Task.Run(() =>
            {
                var costume = Costumes(s.Costume);
                folder = costume.Folder ?? throw new ArgumentException("This costume is in no room, so has no folder in a mod.");
                var cels = new SortedSet<int>(Numbers(celsText, "Cels"));
                foreach (int anim in Numbers(animations, "Animations")) cels.UnionWith(costume.AnimCels(anim));
                if (cels.Count == 0) cels.UnionWith(Enumerable.Range(0, costume.CelCount));
                var list = cels.Select(c => (Cel: c, Surface: costume.Cel(c))).Where(c => c.Surface != null).ToList();
                total = list.Count;
                // Real-ESRGAN upscales them all in one go (it loads its model each run).
                Dictionary<int, uint[]> upscaled = null;
                if (s.Source == CelSource.Esrgan)
                {
                    report.Report((0, total, $"Upscaling {total} cels with Real-ESRGAN"));
                    var pictures = RealEsrgan.Upscale(s.Program, [.. list.Select(c => (costume.Argb(c.Surface), c.Surface.Width, c.Surface.Height))], s.Model, s.Scale, cts.Token);
                    upscaled = list.Select((c, i) => (c.Cel, pictures[i])).ToDictionary(x => x.Cel, x => x.Item2);
                }
                int scale = Math.Max(2, s.Scale);
                string dir = Path.Combine(dest, folder);
                Directory.CreateDirectory(dir);
                if (!File.Exists(Path.Combine(dest, "mod.json")))
                    File.WriteAllText(Path.Combine(dest, "mod.json"),
                        System.Text.Json.JsonSerializer.Serialize(new { enabled = true, name = Path.GetFileName(Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar)), scale }, GameMods.JsonText) + "\n");
                else GameMods.SetScale(dest, scale);
                for (int i = 0; i < list.Count; i++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var (n, surface) = list[i];
                    uint[] picture;
                    try { picture = upscaled != null ? upscaled[n] : Picture(s with { Cel = n }, costume, surface, cts.Token); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException)
                    {
                        skipped++;
                        skips.Add($"cel {n}: {ex.Message}");
                        continue;
                    }
                    var svg = costume.Trace(surface, picture, Math.Max(1, s.Scale), s.Options);
                    File.WriteAllText(Path.Combine(dir, $"cel_{n:D3}.svg"), costume.Write(svg, scale));
                    written++;
                    report.Report((i + 1, total, $"Traced cel {n}"));
                }
            }, cts.Token);
            await Task.Yield();
            HasWritten = written > 0;
            WriteSummary = $"Wrote {written} SVG cel{(written == 1 ? "" : "s")} of costume {s.Costume} ({s.Options}, from {Source.Title.Split(':')[0]}) in {sw.Elapsed.TotalSeconds:0.0} s to {Path.Combine(dest, folder ?? "")}." +
                           (skipped > 0 ? $" Skipped {skipped}: {string.Join("; ", skips.Take(3))}{(skips.Count > 3 ? "…" : "")}" : "") +
                           (_parent.IsUnderModsFolder(dest) ? " A PNG cel in another mod is drawn instead of an SVG: turn those off to see these." : " Move the mod into the _mods folder beside the game to use it.");
        }
        catch (OperationCanceledException) { WriteSummary = $"Cancelled after {written} cel{(written == 1 ? "" : "s")}."; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            WriteSummary = $"Couldn't write: {ex.Message}";
        }
        finally { _parent.End(); }
    }

    private void Save(Action<AppSettings> change)
    {
        if (_settings == null || !_ready) return;
        change(_settings);
        _settings.Save();
    }
}
