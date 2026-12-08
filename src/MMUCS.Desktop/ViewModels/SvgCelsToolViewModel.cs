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

/// <summary>
/// A cel as the SVG cels tool shows it: the game's pixels, the picture traced, and the SVG, at the zoom; and how it traced.
/// While its picture is still being upscaled only <see cref="Game"/> is there.
/// </summary>
public sealed record SvgCelPreview(RgbaImage Game, RgbaImage Picture, RgbaImage Svg, string Stats);

/// <summary>
/// The Modding Tools window's SVG cels: one costume cel traced into an SVG cel (<see cref="CelTracer"/>) live as the
/// settings change, shown beside the game's pixels and the picture it was traced from, with how it traced (paths, bytes,
/// pixels that differ back at the game's size, outline drift, time); then Write traces the chosen cels into a hi-res mod.
/// The picture is the game's pixels or an upscaled one: MMUCS's own upscalers, Real-ESRGAN or Real-CUGAN (<see cref="NeuralUpscaler"/>,
/// installed from here), or a hi-res mod's cel PNGs. The window's progress, Cancel and busy state are the parent's (for
/// Write and the install); the preview runs on its own and starts again when a setting changes.
/// <para>
/// The cel previewed is the one the main window's Costume viewer shows (in the Inspector), followed as it changes; the
/// game's pixels show at once, and a picture Real-ESRGAN has to upscale waits a moment first (stepping through cels doesn't
/// start it for each). Write covers whole costumes, not the one previewed.
/// </para>
/// </summary>
public sealed partial class SvgCelsToolViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly ScummBlock _root;
    private readonly AppSettings _settings;
    private AkosViewModel _viewer;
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
        new(CelSource.Cugan, "Real-CUGAN: a neural upscaler for anime drawings (install below)"),
        new(CelSource.Esrgan, "Real-ESRGAN: a neural upscaler (install below)"),
        new(CelSource.Mod, "A hi-res mod's cel PNGs"),
    ];

    internal SvgCelsToolViewModel(ModdingToolsViewModel parent, ScummBlock root, AppSettings settings, AkosViewModel viewer = null)
    {
        _parent = parent;
        _root = root;
        _settings = settings;
        Source = Sources.FirstOrDefault(s => s.Source.ToString() == settings?.ModdingSvgSource) ?? Sources[2];
        ModFolder = settings?.ModdingSvgModFolder;
        Destination = DefaultDestination;
        Esrgan = new NeuralUpscalerViewModel(parent, NeuralUpscaler.Esrgan, "realesrgan-x4plus-anime",
            (() => settings?.ModdingEsrganProgram, v => Save(s => s.ModdingEsrganProgram = v)),
            (() => settings?.ModdingEsrganModel, v => Save(s => s.ModdingEsrganModel = v)));
        Cugan = new NeuralUpscalerViewModel(parent, NeuralUpscaler.Cugan, "se conservative",
            (() => settings?.ModdingCuganProgram, v => Save(s => s.ModdingCuganProgram = v)),
            (() => settings?.ModdingCuganModel, v => Save(s => s.ModdingCuganModel = v)));
        foreach (var neural in new[] { Esrgan, Cugan })
        {
            neural.Changed += SchedulePreview;
            neural.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(NeuralUpscalerViewModel.IsReady)) OnPropertyChanged(nameof(CanWrite)); };
        }
        _viewer = viewer;
        if (_viewer != null)
        {
            _viewer.PropertyChanged += OnViewerChanged;
            Follow();
        }
        _ready = true;
        _ = RefreshCacheTextAsync();
    }

    private readonly bool _ready;

    // ── What the Costume viewer shows ───────────────────────────────────────

    /// <summary>The main window's Costume viewer, which the window shows beside the preview (null in a test without one).</summary>
    public AkosViewModel Viewer => _viewer;

    public bool HasViewer => _viewer != null;

    /// <summary>The costumes the Costume viewer can be given from here: every costume the game has, by number.</summary>
    public IReadOnlyList<CostumeChoice> CostumeChoices => _costumeChoices ??= _root == null ? [] :
        [.. RoomActors.CostumeNumbers(_root).Select(n => RoomActors.CostumeBlock(_root, n) is { } b
            ? new CostumeChoice(b, RoomActors.ObjectNameOf(b) is { Length: > 0 } name ? $"{n}  {name}" : $"{n}") : null).Where(c => c != null)];

    private IReadOnlyList<CostumeChoice> _costumeChoices;

    /// <summary>The costume the Costume viewer shows, as one of <see cref="CostumeChoices"/>; choosing one loads it there.</summary>
    public CostumeChoice ViewerCostume
    {
        get => _viewer?.Block is { } block ? CostumeChoices.FirstOrDefault(c => ReferenceEquals(c.Block, block)) : null;
        set
        {
            if (value == null || _viewer == null || ReferenceEquals(value.Block, _viewer.Block)) return;
            _ = _viewer.LoadAsync(value.Block);
        }
    }

    /// <summary>Whether the cel or frame previewed is the Costume viewer's (else it's the last one it showed, or the default).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CelText))]
    public partial bool IsFollowing { get; set; }

    /// <summary>The frame previewed (a chore's step or frame in the Costume viewer: its cels, placed), or null for <see cref="Cel"/> alone.</summary>
    public IReadOnlyList<AkosPlacedCel> Frame { get; private set; }

    /// <summary>What's previewed, and where it comes from.</summary>
    public string CelText => (Frame, IsFollowing) switch
    {
        ({ } f, _) => $"Costume {Costume}, the frame the Costume viewer shows: cel{(f.Count == 1 ? "" : "s")} {string.Join(", ", f.Select(c => c.Cel))}. Select a cel or a chore there to preview it.",
        (_, true) => $"Costume {Costume}, cel {Cel}: the one the Costume viewer shows. Select another, or a chore, there to preview it.",
        _ => $"Costume {Costume}, cel {Cel}. Choose a costume and select one of its cels or chores beside the preview.",
    };

    private void OnViewerChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AkosViewModel.Block)) OnPropertyChanged(nameof(ViewerCostume));
        if (e.PropertyName is nameof(AkosViewModel.Block) or nameof(AkosViewModel.SelectedCel) or nameof(AkosViewModel.ShownFrame)) Follow();
    }

    /// <summary>Takes what the Costume viewer's preview shows (a chore's frame, else the selected cel), when it's one of this game's costumes.</summary>
    private void Follow()
    {
        var frame = _viewer?.ShownFrame;
        if (_viewer?.Block is not { } block || RoomActors.CostumeNumber(block) is not int costume || frame == null && _viewer.SelectedCel == null)
        {
            IsFollowing = false;
            return;
        }
        IsFollowing = true;
        // A frame's cels as the viewer places them (a mod cel's offset included, when the viewer shows the mods' cels).
        List<AkosPlacedCel> parts = frame?.Cels.Where(c => c.Cel >= 0).ToList();
        if (parts is { Count: 0 }) parts = null;
        int cel = parts == null ? _viewer.SelectedCel?.Index ?? (int)(Cel ?? 0) : (int)(Cel ?? 0);
        bool same = Costume == costume && (parts == null ? Frame == null && Cel == cel : Frame != null && Frame.SequenceEqual(parts));
        if (same) return;
        _following = true;
        try
        {
            Costume = costume;
            Cel = cel;
            Frame = parts;
        }
        finally { _following = false; }
        OnPropertyChanged(nameof(Frame));
        OnPropertyChanged(nameof(CelText));
        SchedulePreview();
    }

    private bool _following;

    /// <summary>The window closed: stop following the Costume viewer, and stop the preview.</summary>
    internal void Detach()
    {
        if (_viewer != null) _viewer.PropertyChanged -= OnViewerChanged;
        _viewer = null;
        _previewCts?.Cancel();
    }

    // ── The cel and how it's traced ─────────────────────────────────────────

    [ObservableProperty] public partial decimal? Costume { get; set; } = 2;
    [ObservableProperty] public partial decimal? Cel { get; set; } = 687;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEsrgan), nameof(IsNeural), nameof(Neural), nameof(IsGame), nameof(IsMod), nameof(UsesScale), nameof(CanWrite))]
    public partial CelSourceItem Source { get; set; }

    public bool IsEsrgan => Source?.Source == CelSource.Esrgan;

    /// <summary>Real-ESRGAN and Real-CUGAN, each with its program, models and Install.</summary>
    public NeuralUpscalerViewModel Esrgan { get; }
    public NeuralUpscalerViewModel Cugan { get; }

    /// <summary>The neural upscaler the picture comes from, or null for another picture.</summary>
    public NeuralUpscalerViewModel Neural => NeuralFor(Source?.Source);

    public bool IsNeural => Neural != null;

    private NeuralUpscalerViewModel NeuralFor(CelSource? source) => source switch { CelSource.Esrgan => Esrgan, CelSource.Cugan => Cugan, _ => null };
    public bool IsGame => Source?.Source == CelSource.Game;
    public bool IsMod => Source?.Source == CelSource.Mod;
    /// <summary>The scale applies to the upscalers MMUCS runs (a mod has its own, Real-ESRGAN its model's).</summary>
    public bool UsesScale => Source?.Source is CelSource.Nearest or CelSource.Xbrz or CelSource.PixelTracer;

    [ObservableProperty] public partial decimal? Scale { get; set; } = 4;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite))]
    public partial string ModFolder { get; set; }

    [ObservableProperty] public partial decimal? Merge { get; set; } = 0;
    [ObservableProperty] public partial bool Clip { get; set; }
    [ObservableProperty] public partial bool DropThinShadow { get; set; }
    [ObservableProperty] public partial bool Supersample { get; set; }
    [ObservableProperty] public partial double Tolerance { get; set; } = 1;

    /// <summary>Ink lines: the cel's dark lines redrawn as pen strokes (<see cref="InkLines"/>), with how dark ink is, the gap joined and how far a line may be smoothed.</summary>
    [ObservableProperty] public partial bool Ink { get; set; }
    [ObservableProperty] public partial double InkDarkness { get; set; } = new CelTracer.Options().InkDarkness;
    [ObservableProperty] public partial double InkJoin { get; set; } = new CelTracer.Options().InkJoin;
    [ObservableProperty] public partial double InkSmooth { get; set; } = new CelTracer.Options().InkSmooth;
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

    partial void OnCostumeChanged(decimal? value)
    {
        OnPropertyChanged(nameof(CelText));
        if (!_following) SchedulePreview();
    }

    partial void OnCelChanged(decimal? value)
    {
        if (!_following && Frame != null)
        {
            Frame = null;
            OnPropertyChanged(nameof(Frame));
        }
        OnPropertyChanged(nameof(CelText));
        if (!_following) SchedulePreview();
    }
    partial void OnScaleChanged(decimal? value) => SchedulePreview();
    partial void OnMergeChanged(decimal? value) => SchedulePreview();
    partial void OnClipChanged(bool value) => SchedulePreview();
    partial void OnDropThinShadowChanged(bool value) => SchedulePreview();
    partial void OnSupersampleChanged(bool value) => SchedulePreview();
    partial void OnToleranceChanged(double value) => SchedulePreview();
    partial void OnInkChanged(bool value) => SchedulePreview();
    partial void OnInkDarknessChanged(double value) => SchedulePreview();
    partial void OnInkJoinChanged(double value) => SchedulePreview();
    partial void OnInkSmoothChanged(double value) => SchedulePreview();
    partial void OnZoomChanged(double value) => SchedulePreview();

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

    /// <summary>How long a cel's game pixels show before a neural upscaler starts on it, in ms: a newer cel in that time starts again.</summary>
    public int EsrganDelay { get; set; } = 600;

    /// <summary>
    /// Traces the cel with the settings as they are and shows it (after <paramref name="delay"/> ms, in which a newer one may
    /// start). When its picture has to be upscaled first, the game's pixels show at once, then the upscale (after
    /// <see cref="EsrganDelay"/> for a neural upscaler) and the trace.
    /// </summary>
    public async Task RefreshAsync(int delay = 0)
    {
        _previewCts?.Cancel();
        var cts = _previewCts = new CancellationTokenSource();
        try
        {
            if (delay > 0) await Task.Delay(delay, cts.Token);
            var settings = Snapshot();
            IsPreviewing = true;
            if (settings.Source != CelSource.Game && !await Task.Run(() => PicturesReady(settings), cts.Token))
            {
                PreviewStatus = settings.Frame == null ? "Reading the cel…" : "Reading the cels…";
                var game = await Task.Run(() => GameOnly(settings, cts.Token), cts.Token);
                if (cts.IsCancellationRequested) return;
                Preview = game;
                bool esrgan = NeuralFor(settings.Source) is not null;
                PreviewStatus = esrgan ? $"Upscaling with {NeuralFor(settings.Source).Title}…" : "Upscaling…";
                if (esrgan && EsrganDelay > 0) await Task.Delay(EsrganDelay, cts.Token);
            }
            else PreviewStatus = "Tracing…";
            var preview = await Task.Run(() => Trace(settings, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            Preview = preview;
            PreviewStatus = null;
            _ = RefreshCacheTextAsync();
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
                                   CelTracer.Options Options, double Zoom, IReadOnlyList<AkosPlacedCel> Frame = null)
    {
        public string PictureKey => PictureKeyOf(Cel);
        public string PictureKeyOf(int cel) => $"{Costume}/{cel}/{Source}/{Scale}/{ModFolder}/{Model}/{Options.DropThinShadow}";
    }

    /// <summary>The cels previewed and where each goes, in game pixels: the frame's, or the one cel at 0,0.</summary>
    private static IReadOnlyList<(int Cel, int X, int Y)> Parts(Settings s) =>
        s.Frame is { Count: > 0 } f ? [.. f.Select(c => (c.Cel, c.X, c.Y))] : [(s.Cel, 0, 0)];

    private Settings Snapshot()
    {
        int scale = Source?.Source switch
        {
            CelSource.Esrgan or CelSource.Cugan => Neural.Scale,
            CelSource.Mod => Directory.Exists(ModFolder ?? "") ? Upscaler.ModScale(ModFolder) ?? 0 : 0,
            CelSource.Game => 1,
            _ => (int)(Scale ?? 4),
        };
        return new Settings((int)(Costume ?? 0), (int)(Cel ?? 0), Source?.Source ?? CelSource.Game, scale, ModFolder, Neural?.Program,
                            Neural?.Model?.Name, new CelTracer.Options((int)(Merge ?? 0), Clip, Tolerance, DropThinShadow, Supersample, Ink, InkDarkness, InkJoin, InkSmooth), Math.Clamp(Zoom, 1, 16), Frame);
    }


    private bool HasPicture(string key)
    {
        lock (_pictures) return _pictures.ContainsKey(key);
    }

    /// <summary>Whether every picture the preview traces is ready at once: made this session, or a neural upscaler's in the cache.</summary>
    private bool PicturesReady(Settings s)
    {
        var parts = Parts(s).Where(p => !HasPicture(s.PictureKeyOf(p.Cel))).ToList();
        if (parts.Count == 0) return true;
        if (NeuralFor(s.Source) is null || s.Program == null || s.Model == null) return false;
        var upscaler = s.Source == CelSource.Cugan ? NeuralUpscaler.Cugan : NeuralUpscaler.Esrgan;
        var costume = OpenCostume(s.Costume);
        return parts.All(p => costume.Cel(p.Cel, s.Options) is not { } cel || costume.IsUpscaled(upscaler, s.Program, cel, s.Model, s.Scale));
    }

    private CostumeTracing OpenCostume(int number)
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
        var picture = MakePicture(s, costume, cel, cancel);
        lock (_pictures) _pictures[s.PictureKey] = picture;
        return picture;
    }

    /// <summary>The upscaled picture <paramref name="s"/> traces, made afresh (Write's aren't kept).</summary>
    private static uint[] MakePicture(Settings s, CostumeTracing costume, IndexedSurface cel, CancellationToken cancel)
    {
        if (s.Source == CelSource.Game) return null;
        uint[] picture;
        switch (s.Source)
        {
            case CelSource.Esrgan or CelSource.Cugan:
                picture = UpscaleNeural(s, costume, [cel], cancel)[0];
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
        return picture;
    }

    /// <summary>Cels upscaled by the neural upscaler <paramref name="s"/> names, in one run.</summary>
    private static List<uint[]> UpscaleNeural(Settings s, CostumeTracing costume, IReadOnlyList<IndexedSurface> cels, CancellationToken cancel)
    {
        var upscaler = s.Source == CelSource.Cugan ? NeuralUpscaler.Cugan : NeuralUpscaler.Esrgan;
        if (s.Program == null) throw new InvalidOperationException($"{upscaler.Title} isn't installed: Install it below, or choose its program.");
        if (s.Model == null) throw new InvalidOperationException($"{upscaler.Title} has no models beside its program.");
        return costume.UpscaleWith(upscaler, s.Program, cels, s.Model, s.Scale, cancel);
    }

    /// <summary>A cel previewed: where it goes, its game pixels as they are, as traced, its picture and its SVG.</summary>
    private sealed record Part(int Number, int X, int Y, IndexedSurface Original, IndexedSurface Cel, uint[] Picture, SvgCel Svg, bool Cached = false);

    /// <summary>The cels <paramref name="s"/> previews, read (and, unless <paramref name="gameOnly"/>, upscaled and traced); empty ones left out.</summary>
    private List<Part> Read(Settings s, CostumeTracing costume, bool gameOnly, CancellationToken cancel, Stopwatch traceTime = null)
    {
        var parts = new List<Part>();
        foreach (var (n, x, y) in Parts(s))
        {
            cancel.ThrowIfCancellationRequested();
            var original = costume.Cel(n);
            var cel = costume.Cel(n, s.Options);
            if (original == null || cel == null)
            {
                if (s.Frame == null) throw new ArgumentException($"Costume {s.Costume} has no cel {n}, or it's empty (it has {costume.CelCount}).");
                continue;
            }
            if (gameOnly) { parts.Add(new Part(n, x, y, original, cel, null, null)); continue; }
            var picture = Picture(s with { Cel = n }, costume, cel, cancel);
            cancel.ThrowIfCancellationRequested();
            traceTime?.Start();
            var (svg, cached) = costume.TraceCached(cel, picture, s.Scale, s.Options);
            traceTime?.Stop();
            parts.Add(new Part(n, x, y, original, cel, picture, svg, cached));
        }
        if (parts.Count == 0) throw new ArgumentException("The frame draws nothing.");
        return parts;
    }

    /// <summary>The parts' bounds in game pixels, and the preview's size at the zoom.</summary>
    private static (int Left, int Top, int Width, int Height, int W, int H) Layout(List<Part> parts, double zoom)
    {
        int l = parts.Min(p => p.X), t = parts.Min(p => p.Y);
        int r = parts.Max(p => p.X + p.Cel.Width), b = parts.Max(p => p.Y + p.Cel.Height);
        return (l, t, r - l, b - t, Math.Max(1, (int)Math.Round((r - l) * zoom)), Math.Max(1, (int)Math.Round((b - t) * zoom)));
    }

    private static SKRect Place(Part p, int l, int t, double zoom) =>
        SKRect.Create((float)((p.X - l) * zoom), (float)((p.Y - t) * zoom), (float)(p.Cel.Width * zoom), (float)(p.Cel.Height * zoom));

    /// <summary>The game's pixels at the zoom alone, while the pictures are upscaled.</summary>
    private SvgCelPreview GameOnly(Settings s, CancellationToken cancel)
    {
        var costume = OpenCostume(s.Costume);
        var parts = Read(s, costume, gameOnly: true, cancel);
        var (l, t, width, height, w, h) = Layout(parts, s.Zoom);
        var game = Draw(w, h, canvas => { foreach (var p in parts) DrawArgb(canvas, costume.Argb(p.Original), p.Cel.Width, p.Cel.Height, Place(p, l, t, s.Zoom), nearest: true); });
        string what = s.Frame == null ? $"Cel {s.Cel}" : $"Frame of cel{(parts.Count == 1 ? "" : "s")} {string.Join(", ", parts.Select(p => p.Number))}";
        return new SvgCelPreview(game, null, null, $"{what}, {width}×{height}.");
    }

    private SvgCelPreview Trace(Settings s, CancellationToken cancel)
    {
        var costume = OpenCostume(s.Costume);
        // The game's pixels as they are, shown; traced and measured as the options make them ready.
        var traceTime = new Stopwatch();
        var parts = Read(s, costume, gameOnly: false, cancel, traceTime);
        int paths = 0, bytes = 0, differ = 0, opaque = 0;
        double driftSum = 0;
        foreach (var p in parts)
        {
            paths += p.Svg.Fills.Count;
            bytes += System.Text.Encoding.UTF8.GetByteCount(costume.Write(p.Svg, Math.Max(2, s.Scale)));
            var (d, o) = costume.Compare(p.Svg, p.Cel);
            (differ, opaque) = (differ + d, opaque + o);
            driftSum += costume.Drift(p.Svg, p.Cel) * o;
            cancel.ThrowIfCancellationRequested();
        }
        double drift = driftSum / Math.Max(1, opaque);

        var (l, t, width, height, w, h) = Layout(parts, s.Zoom);
        var game = Draw(w, h, canvas => { foreach (var p in parts) DrawArgb(canvas, costume.Argb(p.Original), p.Cel.Width, p.Cel.Height, Place(p, l, t, s.Zoom), nearest: true); });
        var shown = parts.All(p => p.Picture == null) ? null : Draw(w, h, canvas =>
        {
            foreach (var p in parts)
                if (p.Picture != null) DrawArgb(canvas, p.Picture, p.Cel.Width * s.Scale, p.Cel.Height * s.Scale, Place(p, l, t, s.Zoom), nearest: s.Zoom >= s.Scale);
        });
        // Filled as the game view fills it, by costume colour, its shadow the game's 40% black like the game's pixels beside
        // it (drawn plainly, a shadow fill is its raw palette colour).
        float zoom = (float)(s.Zoom / Math.Max(1, s.Scale));
        var drawn = Draw(w, h, canvas =>
        {
            foreach (var p in parts)
            {
                var at = Place(p, l, t, s.Zoom);
                var art = new SvgCelArt(p.Svg, Math.Max(1, s.Scale));
                art.DrawFills(canvas, SKMatrix.CreateScaleTranslation(zoom, zoom, at.Left, at.Top), i =>
                    i < 0 || costume.IsShadow((byte)i) ? new SKColor(0, 0, 0, 0x66) : new SKColor(0xFF000000u | costume.Rgb((byte)i)));
            }
        });
        string what = s.Frame == null ? $"Cel {s.Cel}" : $"Frame of cel{(parts.Count == 1 ? "" : "s")} {string.Join(", ", parts.Select(p => p.Number))}";
        string traced = parts.All(p => p.Cached) ? "from the cache" : $"traced in {traceTime.Elapsed.TotalMilliseconds:0} ms";
        string stats = $"{what}, {width}×{height}: {paths} paths, {bytes:N0} bytes of SVG, {traced}. " +
                       $"Back at the game's size {differ} of {opaque} pixels differ ({100.0 * differ / Math.Max(1, opaque):0.00}%); " +
                       $"outlines sit {drift:0.000} px from the pixels' edges on average.";
        return new SvgCelPreview(game, shown, drawn, stats);
    }

    /// <summary>Draws <paramref name="argb"/> (<paramref name="w"/>×<paramref name="h"/>) into <paramref name="at"/> on the canvas.</summary>
    private static void DrawArgb(SKCanvas canvas, uint[] argb, int w, int h, SKRect at, bool nearest)
    {
        using var image = ToImage(argb, w, h);
        var sampling = nearest ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell);
        canvas.DrawImage(image, at, sampling);
    }

    private static SKImage ToImage(uint[] argb, int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
        }
        return new RgbaImage(w, h, rgba).ToSkImage();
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

    /// <summary>Uses a program the user picked for the neural upscaler the picture comes from (its models beside it).</summary>
    public void ChooseProgram(string file) => Neural?.ChooseProgram(file);

    // ── Write ───────────────────────────────────────────────────────────────

    /// <summary>The costumes Write traces; empty: every costume the game has.</summary>
    [ObservableProperty] public partial string Costumes { get; set; }

    /// <summary>The animations whose cels Write traces in each costume (a walk is 2), and/or cel numbers; both empty: every cel.</summary>
    [ObservableProperty] public partial string Animations { get; set; }
    [ObservableProperty] public partial string Cels { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWrite))]
    public partial string Destination { get; set; }

    [ObservableProperty] public partial string WriteSummary { get; set; }
    [ObservableProperty] public partial bool HasWritten { get; set; }

    public string DefaultDestination => _parent.ModsFolder == null ? null : Path.Combine(_parent.ModsFolder, "SvgCels");

    public bool CanWrite => _parent.IsIdle && _root != null && !string.IsNullOrWhiteSpace(Destination) && Source != null &&
                            (Neural == null || Neural.IsReady) &&
                            (Source.Source != CelSource.Mod || Directory.Exists(ModFolder ?? ""));

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanWrite));
        Esrgan.BusyChanged();
        Cugan.BusyChanged();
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
        string costumesText = Costumes, animations = Animations, celsText = Cels;
        string from = Source.Title.Split(':')[0];
        WriteSummary = null;
        HasWritten = false;
        using var cts = _parent.Begin(indeterminate: true);
        _parent.ProgressText = "Reading the costumes…";
        int written = 0, skipped = 0, costumesWritten = 0;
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
            List<int> numbers = null;
            await Task.Run(() =>
            {
                numbers = [.. Numbers(costumesText, "Costumes").Distinct()];
                if (numbers.Count == 0) numbers = [.. RoomActors.CostumeNumbers(_root)];
                var animList = Numbers(animations, "Animations").ToList();
                var celList = Numbers(celsText, "Cels").ToList();
                int scale = Math.Max(2, s.Scale);
                bool modJson = false;
                for (int k = 0; k < numbers.Count; k++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    int number = numbers[k];
                    // The previewed costume is kept; the others are read for this and let go.
                    var costume = number == s.Costume ? OpenCostume(number) : CostumeTracing.Open(_root, number);
                    if (costume == null) { skipped++; skips.Add($"costume {number}: the game has none"); continue; }
                    if (costume.Folder == null) { skipped++; skips.Add($"costume {number}: in no room, so no folder in a mod"); continue; }
                    var cels = new SortedSet<int>(celList);
                    foreach (int anim in animList) cels.UnionWith(costume.AnimCels(anim));
                    if (animList.Count == 0 && celList.Count == 0) cels.UnionWith(Enumerable.Range(0, costume.CelCount));
                    var list = cels.Select(c => (Cel: c, Surface: costume.Cel(c, s.Options))).Where(c => c.Surface != null).ToList();
                    if (list.Count == 0) continue;
                    string what = numbers.Count == 1 ? "" : $"Costume {number} ({k + 1} of {numbers.Count}): ";
                    // A neural upscaler does a costume's cels in one go (it loads its model each run).
                    Dictionary<int, uint[]> upscaled = null;
                    if (s.Source is CelSource.Esrgan or CelSource.Cugan)
                    {
                        report.Report((0, list.Count, $"{what}upscaling {list.Count} cels with {(s.Source == CelSource.Cugan ? "Real-CUGAN" : "Real-ESRGAN")}"));
                        var pictures = UpscaleNeural(s, costume, [.. list.Select(c => c.Surface)], cts.Token);
                        upscaled = list.Select((c, i) => (c.Cel, pictures[i])).ToDictionary(x => x.Cel, x => x.Item2);
                    }
                    if (!modJson)
                    {
                        Directory.CreateDirectory(dest);
                        if (!File.Exists(Path.Combine(dest, "mod.json")))
                            File.WriteAllText(Path.Combine(dest, "mod.json"),
                                System.Text.Json.JsonSerializer.Serialize(new { enabled = true, name = Path.GetFileName(Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar)), scale }, GameMods.JsonText) + "\n");
                        else GameMods.SetScale(dest, scale);
                        modJson = true;
                    }
                    string dir = Path.Combine(dest, costume.Folder);
                    Directory.CreateDirectory(dir);
                    int before = written;
                    for (int i = 0; i < list.Count; i++)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        var (n, surface) = list[i];
                        uint[] picture;
                        try { picture = upscaled != null ? upscaled[n] : MakePicture(s with { Costume = number, Cel = n }, costume, surface, cts.Token); }
                        catch (Exception ex) when (ex is IOException or InvalidDataException)
                        {
                            skipped++;
                            skips.Add($"costume {number} cel {n}: {ex.Message}");
                            continue;
                        }
                        var (svg, _) = costume.TraceCached(surface, picture, Math.Max(1, s.Scale), s.Options);
                        File.WriteAllText(Path.Combine(dir, $"cel_{n:D3}.svg"), costume.Write(svg, scale));
                        written++;
                        report.Report((i + 1, list.Count, $"{what}traced cel {n}"));
                    }
                    if (written > before) costumesWritten++;
                }
            }, cts.Token);
            await Task.Yield();
            HasWritten = written > 0;
            string of = costumesWritten == 1 && numbers.Count == 1 ? $"costume {numbers[0]}" : $"{costumesWritten} costume{(costumesWritten == 1 ? "" : "s")}";
            WriteSummary = $"Wrote {written} SVG cel{(written == 1 ? "" : "s")} of {of} ({s.Options}, from {from}) in {sw.Elapsed.TotalSeconds:0.0} s to {dest}." +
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

    // ── Cache ───────────────────────────────────────────────────────────────

    /// <summary>What the work cache holds (upscaled pictures and traced cels, kept in the temp folder between runs).</summary>
    [ObservableProperty] public partial string CacheText { get; set; }

    /// <summary>Measures the cache, off the UI thread.</summary>
    public async Task RefreshCacheTextAsync()
    {
        long bytes = await Task.Run(WorkCache.Size);
        CacheText = WorkCache.Root == null ? "Nothing is cached." :
            $"Upscaled pictures and traces are cached in {WorkCache.Root}: {bytes / 1048576.0:0.#} MB (unused ones go after {WorkCache.KeepFor.TotalDays:0} days).";
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        await Task.Run(WorkCache.Clear);
        lock (_pictures) _pictures.Clear();
        TraceCache.Forget();
        await RefreshCacheTextAsync();
    }

    private void Save(Action<AppSettings> change)
    {
        if (_settings == null || !_ready) return;
        change(_settings);
        _settings.Save();
    }
}
