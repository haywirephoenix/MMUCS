using Avalonia;
using MMUCS.Desktop.Rendering;
using MMUCS.Player.Rooms;
using SkiaSharp;

namespace MMUCS.Desktop.Controls;

public enum CelViewMode { Shader, Index, Raw }

/// <summary>
/// A cel's or frame's hi-res mod cels, drawn at their resolution as the game window draws them: <paramref name="Image"/>
/// (in colour; null when they cover it whole) is its picture with holes where they cover, <paramref name="Layer"/> the cels
/// over it, both over <paramref name="Place"/> in the shown image's pixels.
/// </summary>
public sealed record CelHiRes(SKImage Image, HiResActor Layer, SKRect Place);

/// <summary>
/// AKOS cel viewer. In Shader mode the indexed "data" image is resolved through the palette by an
/// SkSL runtime effect (port of akos.gdshader), so palette/shadow/alpha changes are instant and need
/// no re-decode. Index mode shows the raw data encoding; Raw mode shows the CPU-resolved image.
/// </summary>
public sealed class CelCanvas : SkiaViewport
{
    public static readonly StyledProperty<SKImage> DataImageProperty =
        AvaloniaProperty.Register<CelCanvas, SKImage>(nameof(DataImage));
    public static readonly StyledProperty<SKImage> RawImageProperty =
        AvaloniaProperty.Register<CelCanvas, SKImage>(nameof(RawImage));
    public static readonly StyledProperty<SKImage> PaletteImageProperty =
        AvaloniaProperty.Register<CelCanvas, SKImage>(nameof(PaletteImage));
    public static readonly StyledProperty<CelViewMode> ModeProperty =
        AvaloniaProperty.Register<CelCanvas, CelViewMode>(nameof(Mode));
    public static readonly StyledProperty<bool> AlphaEnabledProperty =
        AvaloniaProperty.Register<CelCanvas, bool>(nameof(AlphaEnabled), true);
    public static readonly StyledProperty<bool> ShadowColorEnabledProperty =
        AvaloniaProperty.Register<CelCanvas, bool>(nameof(ShadowColorEnabled), true);
    public static readonly StyledProperty<double> ShadowAmountProperty =
        AvaloniaProperty.Register<CelCanvas, double>(nameof(ShadowAmount), 0.4);
    public static readonly StyledProperty<bool> LinearFilterProperty =
        AvaloniaProperty.Register<CelCanvas, bool>(nameof(LinearFilter));
    public static readonly StyledProperty<CelHiRes> HiResProperty =
        AvaloniaProperty.Register<CelCanvas, CelHiRes>(nameof(HiRes));

    public SKImage DataImage { get => GetValue(DataImageProperty); set => SetValue(DataImageProperty, value); }
    public SKImage RawImage { get => GetValue(RawImageProperty); set => SetValue(RawImageProperty, value); }
    public SKImage PaletteImage { get => GetValue(PaletteImageProperty); set => SetValue(PaletteImageProperty, value); }
    public CelViewMode Mode { get => GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    public bool AlphaEnabled { get => GetValue(AlphaEnabledProperty); set => SetValue(AlphaEnabledProperty, value); }
    public bool ShadowColorEnabled { get => GetValue(ShadowColorEnabledProperty); set => SetValue(ShadowColorEnabledProperty, value); }
    public double ShadowAmount { get => GetValue(ShadowAmountProperty); set => SetValue(ShadowAmountProperty, value); }
    public bool LinearFilter { get => GetValue(LinearFilterProperty); set => SetValue(LinearFilterProperty, value); }

    /// <summary>The shown image's hi-res mod cels, drawn in place of it in Shader and Raw mode (Index shows the data); null without.</summary>
    public CelHiRes HiRes { get => GetValue(HiResProperty); set => SetValue(HiResProperty, value); }

    static CelCanvas()
    {
        AffectsRender<CelCanvas>(DataImageProperty, RawImageProperty, PaletteImageProperty, ModeProperty,
            AlphaEnabledProperty, ShadowColorEnabledProperty, ShadowAmountProperty, LinearFilterProperty, HiResProperty);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataImageProperty || change.Property == RawImageProperty)
        {
            ContentChanged();
        }
    }

    private SKImage Current => Mode == CelViewMode.Raw ? RawImage : DataImage;

    protected override Size ContentSize
    {
        get
        {
            var img = Current ?? DataImage;
            return img != null ? new Size(img.Width, img.Height) : default;
        }
    }

    protected override IViewportScene CreateScene()
    {
        var mode = Mode;
        if (mode == CelViewMode.Shader && !AkosPaletteShader.IsAvailable)
        {
            mode = CelViewMode.Raw;
        }

        return new Scene(mode, DataImage, RawImage, PaletteImage,
            new AkosPaletteShader.Options(AlphaEnabled, ShadowColorEnabled, (float)ShadowAmount, LinearFilter), HiRes);
    }

    private sealed class Scene(CelViewMode mode, SKImage data, SKImage raw, SKImage palette, AkosPaletteShader.Options options, CelHiRes hiRes) : IViewportScene
    {
        private readonly CelViewMode _mode = mode;
        private readonly SKImage _data = data, _raw = raw, _palette = palette;
        private readonly AkosPaletteShader.Options _options = options;

        public void Render(SKCanvas canvas, in ViewTransform view, SKRect viewBounds)
        {
            canvas.Save();
            canvas.Concat(view.Matrix);

            float scale = canvas.TotalMatrix.ScaleX;
            var sampling = (_options.LinearFilter || scale < 0.999f)
                ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)
                : new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);

            if (hiRes != null && _mode != CelViewMode.Index)
            {
                if (hiRes.Image != null) canvas.DrawImage(hiRes.Image, hiRes.Place, sampling);
                hiRes.Layer.Draw(canvas, hiRes.Place, null);
                canvas.Restore();
                return;
            }

            switch (_mode)
            {
                case CelViewMode.Shader when _data != null && _palette != null:
                    using (var shader = AkosPaletteShader.Create(_data, _palette, _options))
                    using (var paint = new SKPaint { Shader = shader })
                    {
                        canvas.DrawRect(0, 0, _data.Width, _data.Height, paint);
                    }

                    break;
                case CelViewMode.Index when _data != null:
                    canvas.DrawImage(_data, 0, 0, sampling);
                    break;
                default:
                    if (_raw != null)
                    {
                        canvas.DrawImage(_raw, 0, 0, sampling);
                    }

                    break;
            }

            canvas.Restore();
        }
    }
}
