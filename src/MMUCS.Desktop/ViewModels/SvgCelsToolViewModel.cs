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
public sealed record SvgCelPreview(RgbaImage Game, RgbaImage Picture, RgbaImage Svg, string Stats, double Density = 1);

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
        new(CelSource.Coverage, "Coverage: no model, anti-aliasing read as where edges fall"),
        new(CelSource.Depixelize, "Depixelize: pixels reshaped by what they join (Kopf–Lischinski)"),
        new(CelSource.Cugan, "Real-CUGAN: a neural upscaler for anime drawings (install below)"),
        new(CelSource.Esrgan, "Real-ESRGAN: a neural upscaler, more models to fetch (install below)"),
        new(CelSource.Waifu2x, "waifu2x: cleans up drawings, flat colours and clean edges (install below)"),
        new(CelSource.Mod, "A hi-res mod's cel PNGs"),
    ];

    /// <summary>What can enlarge a cel before a neural upscaler sees it (<see cref="Core.Imaging.Vector.Prepass"/>); Game is none.</summary>
    public IReadOnlyList<CelSourceItem> Prepasses { get; } =
    [
        new(CelSource.Game, "None: the game's pixels as they are"),
        new(CelSource.Nearest, "Nearest: pixels repeated"),
        new(CelSource.Xbrz, "xBRZ: rounded edges"),
        new(CelSource.PixelTracer, "PixelTracer: each colour traced smooth"),
        new(CelSource.Coverage, "Coverage: anti-aliasing read as edges"),
        new(CelSource.Depixelize, "Depixelize: pixels reshaped by what they join"),
    ];

    internal SvgCelsToolViewModel(ModdingToolsViewModel parent, ScummBlock root, AppSettings settings, AkosViewModel viewer = null)
    {
        _parent = parent;
        _root = root;
        _settings = settings;
        Source = Sources.FirstOrDefault(s => s.Source.ToString() == settings?.ModdingSvgSource) ?? Sources[2];
        ModFolder = settings?.ModdingSvgModFolder;
        Destination = DefaultDestination;
        if (settings?.ModdingSvg is { } m)
        {
            (Costume, Cel, Scale, Merge, Clip, DropThinShadow, Supersample) = (m.Costume, m.Cel, m.Scale, m.Merge, m.Clip, m.DropThinShadow, m.Supersample);
            (Tolerance, Smooth, Contour, Blend, RampWidth) = (m.Tolerance, m.Smooth, m.Contour, m.Blend, m.RampWidth);
            (Ink, InkDarkness, InkJoin, InkSmooth, Zoom) = (m.Ink, m.InkDarkness, m.InkJoin, m.InkSmooth, m.Zoom);
            (InkByWidth, InkWidest, ShowPoints, CleanUp, CornerAngle) = (m.InkByWidth, m.InkWidest, m.ShowPoints, m.CleanUp, m.CornerAngle);
            (Absorb, AbsorbArea, AbsorbMix, DetailSize, DetailKeep) = (m.Absorb, m.AbsorbArea, m.AbsorbMix, m.DetailSize, m.DetailKeep);
            (Outline, OutlineWidth, LineArt, LineWidth) = (m.Outline, m.OutlineWidth, m.LineArt, m.LineWidth);
            (Prepass, PrepassScale, Pin, PinSize) = (Prepasses.FirstOrDefault(p => p.Source.ToString() == m.PrepassSource) ?? Prepasses[0],
                                                     Math.Clamp(m.PrepassScale, 2, 4), m.Pin, Math.Clamp(m.PinSize, 1, 6));
        }
        Prepass ??= Prepasses[0];
        Esrgan = new NeuralUpscalerViewModel(parent, NeuralUpscaler.Esrgan, "realesrgan-x4plus-anime",
            (() => settings?.ModdingEsrganProgram, v => Save(s => s.ModdingEsrganProgram = v)),
            (() => settings?.ModdingEsrganModel, v => Save(s => s.ModdingEsrganModel = v)));
        Cugan = new NeuralUpscalerViewModel(parent, NeuralUpscaler.Cugan, "se conservative",
            (() => settings?.ModdingCuganProgram, v => Save(s => s.ModdingCuganProgram = v)),
            (() => settings?.ModdingCuganModel, v => Save(s => s.ModdingCuganModel = v)));
        Waifu2x = new NeuralUpscalerViewModel(parent, NeuralUpscaler.Waifu2x, "cunet denoise1x",
            (() => settings?.ModdingWaifu2xProgram, v => Save(s => s.ModdingWaifu2xProgram = v)),
            (() => settings?.ModdingWaifu2xModel, v => Save(s => s.ModdingWaifu2xModel = v)));
        foreach (var neural in new[] { Esrgan, Cugan, Waifu2x })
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
        _renderCts?.Cancel();
        if (_settings != null)
        {
            Remember();
            _settings.Save();
        }
    }

    /// <summary>Keeps the settings as they are in the app's settings (written when the window closes, or MMUCS quits).</summary>
    private void Remember()
    {
        if (_settings == null || !_ready) return;
        _settings.ModdingSvg = new SvgCelsSettings
        {
            Costume = (int)(Costume ?? 0), Cel = (int)(Cel ?? 0), Scale = (int)(Scale ?? 4), Merge = (int)(Merge ?? 0), Clip = Clip,
            DropThinShadow = DropThinShadow, Supersample = Supersample, Tolerance = Tolerance, Smooth = Smooth, Contour = Contour,
            Blend = Blend, RampWidth = (int)(RampWidth ?? 5), Ink = Ink, InkDarkness = InkDarkness, InkJoin = InkJoin,
            InkSmooth = InkSmooth, Zoom = Zoom, InkByWidth = InkByWidth, InkWidest = InkWidest, ShowPoints = ShowPoints,
            CleanUp = CleanUp, CornerAngle = CornerAngle, Absorb = Absorb, AbsorbArea = AbsorbArea, AbsorbMix = AbsorbMix,
            DetailSize = DetailSize, DetailKeep = DetailKeep, Outline = Outline, OutlineWidth = OutlineWidth, LineArt = LineArt, LineWidth = LineWidth,
            PrepassSource = Prepass?.Source.ToString() ?? "Game", PrepassScale = (int)(PrepassScale ?? 2), Pin = Pin, PinSize = (int)PinSize,
        };
    }

    // ── The cel and how it's traced ─────────────────────────────────────────

    [ObservableProperty] public partial decimal? Costume { get; set; } = 2;
    [ObservableProperty] public partial decimal? Cel { get; set; } = 687;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEsrgan), nameof(IsNeural), nameof(Neural), nameof(IsGame), nameof(IsMod), nameof(UsesScale), nameof(UsesCoverage), nameof(CanWrite))]
    public partial CelSourceItem Source { get; set; }

    public bool IsEsrgan => Source?.Source == CelSource.Esrgan;

    /// <summary>Real-ESRGAN and Real-CUGAN, each with its program, models and Install.</summary>
    public NeuralUpscalerViewModel Esrgan { get; }
    public NeuralUpscalerViewModel Cugan { get; }
    public NeuralUpscalerViewModel Waifu2x { get; }

    /// <summary>The neural upscaler the picture comes from, or null for another picture.</summary>
    public NeuralUpscalerViewModel Neural => NeuralFor(Source?.Source);

    public bool IsNeural => Neural != null;

    private NeuralUpscalerViewModel NeuralFor(CelSource? source) => source switch { CelSource.Esrgan => Esrgan, CelSource.Cugan => Cugan, CelSource.Waifu2x => Waifu2x, _ => null };
    public bool IsGame => Source?.Source == CelSource.Game;
    public bool IsMod => Source?.Source == CelSource.Mod;
    /// <summary>The scale applies to the upscalers MMUCS runs (a mod has its own, Real-ESRGAN its model's).</summary>
    public bool UsesScale => Source?.Source is CelSource.Nearest or CelSource.Xbrz or CelSource.PixelTracer or CelSource.Coverage or CelSource.Depixelize;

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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesInkSettings))]
    public partial bool Ink { get; set; }

    /// <summary>Whether the ink's darkness, join, smooth and widest count: for ink lines and line art.</summary>
    public bool UsesInkSettings => Ink || LineArt;

    /// <summary>Sub-pixel edges: each boundary moved to where the colours either side cover equally (<see cref="CelTracer.Options.Contour"/>).</summary>
    [ObservableProperty] public partial bool Contour { get; set; }

    /// <summary>How far (game pixels) every fill's edges are smoothed before they're fitted, turning staircases into curves.</summary>
    [ObservableProperty] public partial double Smooth { get; set; }

    /// <summary>Coverage, from the game's pixels: how near a mix a ramp colour must be (RGB levels), and how many of its own colour a ramp pixel may have around it.</summary>
    [ObservableProperty] public partial double Blend { get; set; } = 10;
    [ObservableProperty] public partial decimal? RampWidth { get; set; } = 5;

    /// <summary>The coverage settings apply: the Coverage picture, or coverage edges.</summary>
    public bool UsesCoverage => Contour || Source?.Source == CelSource.Coverage;
    [ObservableProperty] public partial double InkDarkness { get; set; } = new CelTracer.Options().InkDarkness;
    [ObservableProperty] public partial double InkJoin { get; set; } = new CelTracer.Options().InkJoin;
    [ObservableProperty] public partial double InkSmooth { get; set; } = new CelTracer.Options().InkSmooth;
    [ObservableProperty] public partial double Zoom { get; set; } = 4;

    /// <summary>Ink lines by thickness (<see cref="CelTracer.Options.InkByWidth"/>), and the widest a line may be (game pixels).</summary>
    [ObservableProperty] public partial bool InkByWidth { get; set; }
    [ObservableProperty] public partial double InkWidest { get; set; } = CelTracer.InkWidest;

    /// <summary>Clean up (<see cref="CelTracer.Options.CleanUp"/>): how far (game pixels) a curve may stray from an edge, 0 off; and how sharp a turn stays a corner (degrees).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesCleanUp))]
    public partial double CleanUp { get; set; }

    public bool UsesCleanUp => CleanUp > 0;
    [ObservableProperty] public partial double CornerAngle { get; set; } = new CelTracer.Options().CornerAngle;

    /// <summary>Details (<see cref="CelTracer.Options.DetailSize"/>): edges by shapes shorter than this (game pixels) get less of Smooth and Clean up, down to <see cref="DetailKeep"/>; 0 off.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesDetail))]
    public partial double DetailSize { get; set; }

    public bool UsesDetail => DetailSize > 0;

    /// <summary>Outline (<see cref="CelTracer.Options.Outline"/>): one ring of one width round the silhouette, <see cref="OutlineWidth"/> game pixels (0 as measured).</summary>
    [ObservableProperty] public partial bool Outline { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutlineWidthText))]
    public partial double OutlineWidth { get; set; }

    public string OutlineWidthText => OutlineWidth > 0 ? OutlineWidth.ToString("0.00") : "auto";

    /// <summary>
    /// Line art (<see cref="CelTracer.Options.LineArt"/>): the dark lines traced from the game's pixels as centrelines drawn
    /// at one width, <see cref="LineWidth"/> game pixels (0 as measured), the colours meeting under them; with
    /// <see cref="Outline"/>, the silhouette's edge is one of the lines.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesInkSettings))]
    public partial bool LineArt { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineWidthText))]
    public partial double LineWidth { get; set; }

    public string LineWidthText => LineWidth > 0 ? LineWidth.ToString("0.00") : "auto";
    [ObservableProperty] public partial double DetailKeep { get; set; } = new CelTracer.Options().DetailKeep;

    /// <summary>What enlarges the cel before a neural upscaler sees it (one of <see cref="Prepasses"/>), and by how much.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesPrepass))]
    public partial CelSourceItem Prepass { get; set; }
    [ObservableProperty] public partial decimal? PrepassScale { get; set; } = 2;

    public bool UsesPrepass => Prepass != null && Prepass.Source != CelSource.Game;

    /// <summary>Pin details (<see cref="CelTracer.Options.Pin"/>): patches of one colour up to <see cref="PinSize"/> game pixels drawn back into an upscaled picture's reading.</summary>
    [ObservableProperty] public partial bool Pin { get; set; }
    [ObservableProperty] public partial double PinSize { get; set; } = 1;

    /// <summary>Absorb blends (<see cref="CelTracer.Options.Absorb"/>): an edge's in-between colours given to the colours either side; clusters up to <see cref="AbsorbArea"/> square game pixels (or thin ones), within <see cref="AbsorbMix"/> RGB levels of a mix.</summary>
    [ObservableProperty] public partial bool Absorb { get; set; }
    [ObservableProperty] public partial double AbsorbArea { get; set; } = new CelTracer.Options().AbsorbArea;
    [ObservableProperty] public partial double AbsorbMix { get; set; } = new CelTracer.Options().AbsorbMix;

    /// <summary>The SVG preview shows its paths' points, as an editor would.</summary>
    [ObservableProperty] public partial bool ShowPoints { get; set; }

    // ── Preview ─────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GameBitmap), nameof(PictureBitmap), nameof(SvgBitmap), nameof(HasPreview), nameof(PreviewWidth), nameof(PreviewHeight))]
    public partial SvgCelPreview Preview { get; set; }

    [ObservableProperty] public partial string PreviewStatus { get; set; }
    [ObservableProperty] public partial bool IsPreviewing { get; set; }

    public bool HasPreview => Preview != null;
    private Bitmap _gameBitmap, _pictureBitmap, _svgBitmap;
    public Bitmap GameBitmap => _gameBitmap ??= Preview?.Game?.ToBitmap();
    public Bitmap PictureBitmap => _pictureBitmap ??= Preview?.Picture?.ToBitmap();
    public Bitmap SvgBitmap => _svgBitmap ??= Preview?.Svg?.ToBitmap();

    /// <summary>
    /// The preview's size in window units: its bitmaps are drawn in the screen's pixels (<see cref="PixelDensity"/> a unit),
    /// so the window shows them at this size, one bitmap pixel to a screen pixel. (A bitmap that says so by its DPI is
    /// shown cropped by Avalonia's Image, which reads its source in units as pixels.)
    /// </summary>
    public double PreviewWidth => Preview?.Game is { } g ? g.Width / Preview.Density : 0;
    public double PreviewHeight => Preview?.Game is { } g ? g.Height / Preview.Density : 0;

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
    partial void OnContourChanged(bool value)
    {
        OnPropertyChanged(nameof(UsesCoverage));
        SchedulePreview();
    }
    partial void OnSmoothChanged(double value) => SchedulePreview();
    partial void OnBlendChanged(double value) => SchedulePreview();
    partial void OnRampWidthChanged(decimal? value) => SchedulePreview();
    partial void OnInkDarknessChanged(double value) => SchedulePreview();
    partial void OnInkJoinChanged(double value) => SchedulePreview();
    partial void OnInkSmoothChanged(double value) => SchedulePreview();
    partial void OnInkByWidthChanged(bool value) => SchedulePreview();
    partial void OnInkWidestChanged(double value) => SchedulePreview();
    partial void OnCleanUpChanged(double value) => SchedulePreview();
    partial void OnCornerAngleChanged(double value) => SchedulePreview();
    partial void OnAbsorbChanged(bool value) => SchedulePreview();
    partial void OnDetailSizeChanged(double value) => SchedulePreview();
    partial void OnDetailKeepChanged(double value) => SchedulePreview();
    partial void OnOutlineChanged(bool value) => SchedulePreview();
    partial void OnOutlineWidthChanged(double value) => SchedulePreview();
    partial void OnLineArtChanged(bool value) => SchedulePreview();
    partial void OnLineWidthChanged(double value) => SchedulePreview();
    partial void OnPrepassChanged(CelSourceItem value) => SchedulePreview();
    partial void OnPrepassScaleChanged(decimal? value) => SchedulePreview();
    partial void OnPinChanged(bool value) => SchedulePreview();
    partial void OnPinSizeChanged(double value) => SchedulePreview();
    partial void OnAbsorbAreaChanged(double value) => SchedulePreview();
    partial void OnAbsorbMixChanged(double value) => SchedulePreview();
    partial void OnShowPointsChanged(bool value)
    {
        Remember();
        ScheduleRender();
    }
    partial void OnZoomChanged(double value)
    {
        Remember();
        ScheduleRender();
    }

    /// <summary>
    /// The screen's pixels per unit of the window (its scaling, set by the window): the preview is drawn at the zoom in the
    /// screen's own pixels, so it isn't stretched again, and blurred or stepped, on a scaled display.
    /// </summary>
    public double PixelDensity
    {
        get => _pixelDensity;
        set
        {
            value = Math.Clamp(value, 0.5, 4);
            if (Math.Abs(value - _pixelDensity) < 1e-6) return;
            _pixelDensity = value;
            ScheduleRender();
        }
    }

    private double _pixelDensity = 1;

    /// <summary>The cels last read and traced, which a zoom draws again without tracing them.</summary>
    private Traced _shown;
    private CancellationTokenSource _renderCts;

    /// <summary>Draws what's shown again at the zoom as it is (a trace in progress draws at it when it ends).</summary>
    private void ScheduleRender()
    {
        if (!_ready || _shown is not { } shown || IsPreviewing) return;
        _renderCts?.Cancel();
        var cts = _renderCts = new CancellationTokenSource();
        double zoom = Math.Clamp(Zoom, 1, 16), density = _pixelDensity;
        bool points = ShowPoints;
        _ = Task.Run(() => Render(shown, zoom, density, points), cts.Token).ContinueWith(t =>
        {
            if (!cts.IsCancellationRequested && t.IsCompletedSuccessfully) Preview = t.Result;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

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
        Remember();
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
                _shown = game;
                Preview = await RenderAsync(game, cts.Token);
                if (cts.IsCancellationRequested) return;
                bool esrgan = NeuralFor(settings.Source) is not null;
                PreviewStatus = esrgan ? $"Upscaling with {NeuralFor(settings.Source).Title}…" : "Upscaling…";
                if (esrgan && EsrganDelay > 0) await Task.Delay(EsrganDelay, cts.Token);
            }
            else PreviewStatus = "Tracing…";
            var traced = await Task.Run(() => Trace(settings, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            _shown = traced;
            var preview = await RenderAsync(traced, cts.Token);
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

    /// <summary>What's shown drawn at the zoom as it is now.</summary>
    private Task<SvgCelPreview> RenderAsync(Traced traced, CancellationToken cancel)
    {
        _renderCts?.Cancel();
        double zoom = Math.Clamp(Zoom, 1, 16), density = _pixelDensity;
        bool points = ShowPoints;
        return Task.Run(() => Render(traced, zoom, density, points), cancel);
    }

    /// <summary>The settings a trace reads, taken on the UI thread.</summary>
    private sealed record Settings(int Costume, int Cel, CelSource Source, int Scale, string ModFolder, string Program, string Model,
                                   CelTracer.Options Options, IReadOnlyList<AkosPlacedCel> Frame = null, Prepass Prepass = null)
    {
        public string PictureKey => PictureKeyOf(Cel);
        public string PictureKeyOf(int cel) => $"{Costume}/{cel}/{Source}/{Scale}/{ModFolder}/{Model}/{Options.DropThinShadow}" +
                                               (Source == CelSource.Coverage ? $"/{Options.Blend}/{Options.RampWidth}" : "") +
                                               (Prepass != null ? $"/{Prepass}" : "");
    }

    /// <summary>The cels previewed and where each goes, in game pixels: the frame's, or the one cel at 0,0.</summary>
    private static IReadOnlyList<(int Cel, int X, int Y)> Parts(Settings s) =>
        s.Frame is { Count: > 0 } f ? [.. f.Select(c => (c.Cel, c.X, c.Y))] : [(s.Cel, 0, 0)];

    private Settings Snapshot()
    {
        int scale = Source?.Source switch
        {
            CelSource.Esrgan or CelSource.Cugan or CelSource.Waifu2x => Neural.Scale,
            CelSource.Mod => Directory.Exists(ModFolder ?? "") ? Upscaler.ModScale(ModFolder) ?? 0 : 0,
            CelSource.Game => 1,
            _ => (int)(Scale ?? 4),
        };
        return new Settings((int)(Costume ?? 0), (int)(Cel ?? 0), Source?.Source ?? CelSource.Game, scale, ModFolder, Neural?.Program,
                            Neural?.Model?.Name, new CelTracer.Options((int)(Merge ?? 0), Clip, Tolerance, DropThinShadow, Supersample, Ink, InkDarkness, InkJoin, InkSmooth, Contour, Smooth, Blend, (int)(RampWidth ?? 5), InkByWidth, InkWidest, CleanUp, CornerAngle, Absorb, AbsorbArea, AbsorbMix, DetailSize, DetailKeep, Outline, OutlineWidth, Pin, (int)PinSize, LineArt, LineWidth), Frame,
                            IsNeural && UsesPrepass ? new Prepass(Prepass.Source, (int)(PrepassScale ?? 2)) : null);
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
        var upscaler = CostumeTracing.NeuralOf(s.Source);
        var costume = OpenCostume(s.Costume);
        return parts.All(p => costume.Cel(p.Cel, s.Options) is not { } cel || costume.IsUpscaled(upscaler, s.Program, cel, s.Model, s.Scale, s.Prepass));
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
            case CelSource.Esrgan or CelSource.Cugan or CelSource.Waifu2x:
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
                picture = CostumeTracing.Upscale(costume.Argb(cel), cel.Width, cel.Height, s.Source, s.Scale, s.Options);
                break;
        }
        return picture;
    }

    /// <summary>How many cels an export gives a neural upscaler in one run.</summary>
    private const int NeuralBatch = 12;

    /// <summary>Cels upscaled by the neural upscaler <paramref name="s"/> names, in one run.</summary>
    private static List<uint[]> UpscaleNeural(Settings s, CostumeTracing costume, IReadOnlyList<IndexedSurface> cels, CancellationToken cancel)
    {
        var upscaler = CostumeTracing.NeuralOf(s.Source);
        if (s.Program == null) throw new InvalidOperationException($"{upscaler.Title} isn't installed: Install it below, or choose its program.");
        if (s.Model == null) throw new InvalidOperationException($"{upscaler.Title} has no models beside its program.");
        return costume.UpscaleWith(upscaler, s.Program, cels, s.Model, s.Scale, cancel, s.Prepass);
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

    /// <summary>Cels read (and traced, unless only the game's pixels are ready), with what's said of them; drawn at a zoom by <see cref="Render"/>.</summary>
    private sealed record Traced(Settings S, CostumeTracing Costume, List<Part> Parts, string Stats);

    /// <summary>The game's pixels alone, while the pictures are upscaled.</summary>
    private Traced GameOnly(Settings s, CancellationToken cancel)
    {
        var costume = OpenCostume(s.Costume);
        var parts = Read(s, costume, gameOnly: true, cancel);
        var (_, _, width, height, _, _) = Layout(parts, 1);
        return new Traced(s, costume, parts, $"{What(s, parts)}, {width}×{height}.");
    }

    private static string What(Settings s, List<Part> parts) =>
        s.Frame == null ? $"Cel {s.Cel}" : $"Frame of cel{(parts.Count == 1 ? "" : "s")} {string.Join(", ", parts.Select(p => p.Number))}";

    private Traced Trace(Settings s, CancellationToken cancel)
    {
        var costume = OpenCostume(s.Costume);
        var traceTime = new Stopwatch();
        var parts = Read(s, costume, gameOnly: false, cancel, traceTime);
        int paths = 0, bytes = 0, differ = 0, opaque = 0, anchors = 0, curves = 0;
        double driftSum = 0;
        foreach (var p in parts)
        {
            paths += p.Svg.Fills.Count;
            foreach (var f in p.Svg.Fills)
                foreach (var seg in f.Path)
                {
                    if (seg.Op != SvgCel.Op.Close) anchors++;
                    if (seg.Op is SvgCel.Op.Quad or SvgCel.Op.Cubic) curves++;
                }
            bytes += System.Text.Encoding.UTF8.GetByteCount(costume.Write(p.Svg, Math.Max(2, s.Scale)));
            var (d, o) = costume.Compare(p.Svg, p.Cel);
            (differ, opaque) = (differ + d, opaque + o);
            driftSum += costume.Drift(p.Svg, p.Cel) * o;
            cancel.ThrowIfCancellationRequested();
        }
        double drift = driftSum / Math.Max(1, opaque);
        var (_, _, width, height, _, _) = Layout(parts, 1);
        string traced = parts.All(p => p.Cached) ? "from the cache" : $"traced in {traceTime.Elapsed.TotalMilliseconds:0} ms";
        string stats = $"{What(s, parts)}, {width}×{height}: {paths} paths, {anchors:N0} points ({curves:N0} curves), {bytes:N0} bytes of SVG, {traced}. " +
                       $"Back at the game's size {differ} of {opaque} pixels differ ({100.0 * differ / Math.Max(1, opaque):0.00}%); " +
                       $"outlines sit {drift:0.000} px from the pixels' edges on average.";
        return new Traced(s, costume, parts, stats);
    }

    /// <summary>
    /// Draws <paramref name="t"/> at <paramref name="zoom"/> screen pixels a game pixel times <paramref name="density"/> (the
    /// screen's pixels per window unit, which the bitmaps say, so they show at the zoom pixel for pixel).
    /// </summary>
    private static SvgCelPreview Render(Traced t, double zoom, double density, bool points = false)
    {
        var (s, costume, parts) = (t.S, t.Costume, t.Parts);
        double px = zoom * density;
        var (l, tp, _, _, w, h) = Layout(parts, px);
        var game = Draw(w, h, canvas => { foreach (var p in parts) DrawArgb(canvas, costume.Argb(p.Original), p.Cel.Width, p.Cel.Height, Place(p, l, tp, px), nearest: true); });
        var shown = parts.All(p => p.Picture == null) ? null : Draw(w, h, canvas =>
        {
            foreach (var p in parts)
                if (p.Picture != null) DrawArgb(canvas, p.Picture, p.Cel.Width * s.Scale, p.Cel.Height * s.Scale, Place(p, l, tp, px), nearest: px >= s.Scale);
        });
        // Filled as the game view fills it, by costume colour, its shadow the game's 40% black like the game's pixels beside
        // it (drawn plainly, a shadow fill is its raw palette colour).
        float zoomed = (float)(px / Math.Max(1, s.Scale));
        var drawn = parts.All(p => p.Svg == null) ? null : Draw(w, h, canvas =>
        {
            foreach (var p in parts)
            {
                if (p.Svg == null) continue;
                var at = Place(p, l, tp, px);
                var art = new SvgCelArt(p.Svg, Math.Max(1, s.Scale));
                art.DrawFills(canvas, SKMatrix.CreateScaleTranslation(zoomed, zoomed, at.Left, at.Top), i =>
                    i < 0 || costume.IsShadow((byte)i) ? new SKColor(0, 0, 0, 0x66) : new SKColor(0xFF000000u | costume.Rgb((byte)i)));
            }
            if (points)
                foreach (var p in parts)
                    if (p.Svg != null)
                    {
                        var at = Place(p, l, tp, px);
                        DrawPoints(canvas, p.Svg, (float)px, at.Left - (float)(p.Svg.X * px), at.Top - (float)(p.Svg.Y * px), (float)density);
                    }
        });
        return new SvgCelPreview(game, shown, drawn, t.Stats, density);
    }

    private static readonly SKColor PathColour = new(0x00, 0xA8, 0xFF), HandleColour = new(0xFF, 0x40, 0xC0);

    /// <summary>
    /// <paramref name="svg"/>'s paths as an editor shows them: each outline a thin line, each anchor (where a segment ends) a
    /// small square, each curve's control points dots joined to their anchors. <paramref name="k"/> screen pixels a viewBox
    /// unit, offset by <paramref name="dx"/>, <paramref name="dy"/>; <paramref name="density"/> sizes the marks.
    /// </summary>
    private static void DrawPoints(SKCanvas canvas, SvgCel svg, float k, float dx, float dy, float density)
    {
        SKPoint P(double x, double y) => new((float)(x * k + dx), (float)(y * k + dy));
        using var line = new SKPaint { Color = PathColour, Style = SKPaintStyle.Stroke, StrokeWidth = density, IsAntialias = true };
        using var handle = new SKPaint { Color = HandleColour.WithAlpha(0xB0), Style = SKPaintStyle.Stroke, StrokeWidth = density * 0.75f, IsAntialias = true };
        using var dot = new SKPaint { Color = HandleColour, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var anchorFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var anchorEdge = new SKPaint { Color = PathColour, Style = SKPaintStyle.Stroke, StrokeWidth = density };
        float half = 1.75f * density, r = 1.4f * density;
        foreach (var fill in svg.Fills)
        {
            using var path = new SKPath();
            var anchors = new List<SKPoint>();
            var handles = new List<(SKPoint From, SKPoint To)>();
            SKPoint last = default;
            foreach (var s in fill.Path)
                switch (s.Op)
                {
                    case SvgCel.Op.Move: last = P(s.X1, s.Y1); path.MoveTo(last); anchors.Add(last); break;
                    case SvgCel.Op.Line: last = P(s.X1, s.Y1); path.LineTo(last); anchors.Add(last); break;
                    case SvgCel.Op.Quad:
                    {
                        var (c, e) = (P(s.X1, s.Y1), P(s.X2, s.Y2));
                        path.QuadTo(c, e);
                        handles.Add((last, c));
                        handles.Add((e, c));
                        anchors.Add(last = e);
                        break;
                    }
                    case SvgCel.Op.Cubic:
                    {
                        var (c1, c2, e) = (P(s.X1, s.Y1), P(s.X2, s.Y2), P(s.X3, s.Y3));
                        path.CubicTo(c1, c2, e);
                        handles.Add((last, c1));
                        handles.Add((e, c2));
                        anchors.Add(last = e);
                        break;
                    }
                    case SvgCel.Op.Close: path.Close(); break;
                }
            canvas.DrawPath(path, line);
            foreach (var (from, to) in handles)
            {
                canvas.DrawLine(from, to, handle);
                canvas.DrawCircle(to, r, dot);
            }
            foreach (var a in anchors)
            {
                var box = new SKRect(a.X - half, a.Y - half, a.X + half, a.Y + half);
                canvas.DrawRect(box, anchorFill);
                canvas.DrawRect(box, anchorEdge);
            }
        }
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

    /// <summary>
    /// Draws on a premultiplied canvas (Skia blends antialiased edges only in one) and reads it back straight, as
    /// <see cref="RgbaImage"/> holds it.
    /// </summary>
    private static RgbaImage Draw(int w, int h, Action<SKCanvas> draw)
    {
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul))
                            ?? throw new InvalidOperationException($"Can't draw a {w}×{h} preview.");
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas);
        var bytes = new byte[w * h * 4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { surface.ReadPixels(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul), handle.AddrOfPinnedObject(), w * 4, 0, 0); }
        finally { handle.Free(); }
        return new RgbaImage(w, h, bytes);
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
        Waifu2x.BusyChanged();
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
                    // A neural upscaler does a costume's cels a batch at a time (it loads its model each run, so not one by one;
                    // not all at once either, which kept the GPU busy for minutes before the first cel showed).
                    var upscaling = CostumeTracing.NeuralOf(s.Source);
                    var upscaled = new Dictionary<int, uint[]>();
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
                        if (upscaling != null && !upscaled.ContainsKey(n))
                        {
                            var batch = list.Skip(i).Take(NeuralBatch).ToList();
                            report.Report((i, list.Count, $"{what}upscaling cels {batch[0].Cel}–{batch[^1].Cel} with {upscaling.Title}"));
                            var pictures = UpscaleNeural(s, costume, [.. batch.Select(c => c.Surface)], cts.Token);
                            for (int b = 0; b < batch.Count; b++) upscaled[batch[b].Cel] = pictures[b];
                        }
                        uint[] picture;
                        try { picture = upscaling != null && upscaled.Remove(n, out var up) ? up : MakePicture(s with { Costume = number, Cel = n }, costume, surface, cts.Token); }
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
