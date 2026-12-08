using System;
using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging.Vector;
using MMUCS.Core.Scumm;
using SkiaSharp;

namespace MMUCS.Player.Rooms;

/// <summary>
/// A hi-res cel's art as the game view draws it: something drawn through a matrix from its own units onto the actor's
/// frame (in the frame picture's pixels), plain or as a shader the tint wraps. A PNG cel is an image
/// (<see cref="ImageCelArt"/>); other kinds (a vector picture) can be drawn the same way, every frame, at whatever size
/// the frame is shown.
/// </summary>
public abstract class CelArt
{
    /// <summary>Its size in its own units (a PNG's pixels).</summary>
    public abstract SKSize Size { get; }

    /// <summary>Draws it through <paramref name="matrix"/> (its units to the canvas's) with <paramref name="paint"/>.</summary>
    public abstract void Draw(SKCanvas canvas, SKMatrix matrix, SKPaint paint = null);

    /// <summary>
    /// It as a shader in the canvas's units, drawn through <paramref name="matrix"/>: see-through outside it. <paramref name="canvas"/>
    /// is what it's drawn on, for how finely to sample it.
    /// </summary>
    public abstract SKShader Shader(SKCanvas canvas, SKMatrix matrix);
}

/// <summary>A cel's art that's an image (a hi-res PNG), sampled smoothly, from its mipmaps when it's drawn at under half its size.</summary>
public sealed class ImageCelArt(SKImage image) : CelArt
{
    public SKImage Image { get; } = image;

    public override SKSize Size => new(Image.Width, Image.Height);

    public override void Draw(SKCanvas canvas, SKMatrix matrix, SKPaint paint = null)
    {
        canvas.Save();
        canvas.Concat(in matrix);
        canvas.DrawImage(Image, 0, 0, HiResImage.SamplingOn(canvas, 1), paint);
        canvas.Restore();
    }

    public override SKShader Shader(SKCanvas canvas, SKMatrix matrix)
    {
        canvas.Save();
        canvas.Concat(in matrix);
        var sampling = HiResImage.SamplingOn(canvas, 1);
        canvas.Restore();
        return Image.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling, matrix);
    }
}

/// <summary>
/// A cel's art that's vectors (a hi-res mod's <c>cel_NNN.svg</c>, <see cref="SvgCel"/>): its paths, made once, filled every time
/// it's drawn at the size it's shown (nothing is rasterised and kept), clipped to its viewBox. Its units are the cel's game
/// pixels times <paramref name="scale"/>, as a PNG cel's at that scale are, so it's placed by the same matrix. Its fills name
/// costume colours, so the game view fills them in the screen's colours for them (<see cref="DrawFills"/>); drawn plainly
/// (<see cref="Draw"/>, <see cref="Shader"/>) it's the colours the file is viewed in, recorded once as a picture.
/// </summary>
/// <remarks>
/// The paths are made from the segments Core read (<see cref="SvgCel.PathData"/>), not parsed again by Skia, so the brought-down
/// copy Core samples and what's drawn here are one reading of the file. A picture can't be recoloured as it's played, so the
/// palette fills are drawn path by path, which is what playing the picture would do.
/// </remarks>
public sealed class SvgCelArt : CelArt
{
    private readonly (SKPath Path, int Index, SKPath Clip)[] _fills;
    private readonly SKPicture _picture;
    private readonly SKRect _clip;

    public SvgCel Svg { get; }

    public SvgCelArt(SvgCel svg, int scale)
    {
        Svg = svg;
        scale = Math.Max(1, scale);
        _clip = new SKRect(0, 0, svg.PixelWidth * scale, svg.PixelHeight * scale);
        // viewBox units to the art's: its origin at 0,0, scale units a game pixel.
        var toUnits = SKMatrix.CreateScaleTranslation(scale, scale, (float)(-svg.X * scale), (float)(-svg.Y * scale));
        _fills = new (SKPath, int, SKPath)[svg.Fills.Count];
        var clips = new Dictionary<IReadOnlyList<SvgCel.Segment>, SKPath>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < svg.Fills.Count; i++)
        {
            var fill = svg.Fills[i];
            var path = ToPath(fill.Path, fill.EvenOdd);
            path.Transform(toUnits);
            SKPath clip = null;
            if (fill.Clip != null && !clips.TryGetValue(fill.Clip, out clip))
            {
                clips[fill.Clip] = clip = ToPath(fill.Clip, false);
                clip.Transform(toUnits);
            }
            _fills[i] = (path, fill.Index, clip);
        }
        using var recorder = new SKPictureRecorder();
        var colours = svg.Fills.Select(f => new SKColor(0xFF000000u | f.Rgb)).ToArray();
        Fill(recorder.BeginRecording(_clip), i => colours[i], byFill: true);
        _picture = recorder.EndRecording();
    }

    private static SKPath ToPath(IReadOnlyList<SvgCel.Segment> segments, bool evenOdd)
    {
        var path = new SKPath { FillType = evenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding };
        foreach (var s in segments)
            switch (s.Op)
            {
                case SvgCel.Op.Move: path.MoveTo((float)s.X1, (float)s.Y1); break;
                case SvgCel.Op.Line: path.LineTo((float)s.X1, (float)s.Y1); break;
                case SvgCel.Op.Quad: path.QuadTo((float)s.X1, (float)s.Y1, (float)s.X2, (float)s.Y2); break;
                case SvgCel.Op.Cubic: path.CubicTo((float)s.X1, (float)s.Y1, (float)s.X2, (float)s.Y2, (float)s.X3, (float)s.Y3); break;
                case SvgCel.Op.Close: path.Close(); break;
            }
        return path;
    }

    public override SKSize Size => _clip.Size;

    /// <summary>Its fills' costume colours (<see cref="SvgCel.Fill.Index"/>), in drawing order.</summary>
    public IEnumerable<int> Indices => _fills.Select(f => f.Index);

    public override void Draw(SKCanvas canvas, SKMatrix matrix, SKPaint paint = null)
    {
        canvas.Save();
        canvas.Concat(in matrix);
        canvas.ClipRect(_clip, antialias: true);
        canvas.DrawPicture(_picture, paint);
        canvas.Restore();
    }

    public override SKShader Shader(SKCanvas canvas, SKMatrix matrix) =>
        _picture.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, SKFilterMode.Linear, matrix, _clip);

    private static readonly System.Threading.ThreadLocal<SKPaint> FillPaint = new(() => new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });

    /// <summary>
    /// Fills its paths through <paramref name="matrix"/>, each in the colour <paramref name="colour"/> gives its costume colour,
    /// or not at all where that's null.
    /// </summary>
    public void DrawFills(SKCanvas canvas, SKMatrix matrix, Func<int, SKColor?> colour)
    {
        canvas.Save();
        canvas.Concat(in matrix);
        canvas.ClipRect(_clip, antialias: true);
        Fill(canvas, colour, byFill: false);
        canvas.Restore();
    }

    /// <summary>
    /// Fills the paths in the canvas's units, each in <paramref name="colour"/>'s colour for its costume colour (for its place in
    /// the list, <paramref name="byFill"/>), or not where that's null; a run of fills with one clip inside that clip.
    /// </summary>
    private void Fill(SKCanvas canvas, Func<int, SKColor?> colour, bool byFill)
    {
        var paint = FillPaint.Value;
        SKPath open = null;
        for (int i = 0; i < _fills.Length; i++)
        {
            var (path, index, clip) = _fills[i];
            if (!ReferenceEquals(clip, open))
            {
                if (open != null) canvas.Restore();
                if (clip != null)
                {
                    canvas.Save();
                    canvas.ClipPath(clip, SKClipOperation.Intersect, antialias: true);
                }
                open = clip;
            }
            if (colour(byFill ? i : index) is not { } c) continue;
            paint.Color = c;
            canvas.DrawPath(path, paint);
        }
        if (open != null) canvas.Restore();
    }
}

/// <summary>
/// The hi-res mod cels of an actor's frame as the game view draws them (<see cref="AkosFrames.HiResPlan"/>), over the frame's
/// picture (which has holes where they cover), every time it's drawn: <see cref="Steps"/> in order, each a cel's art through
/// its matrix onto the picture's pixels, or the pixels of the cels drawn after one punched out of what's drawn so far, all
/// in a layer of their own (so the punches leave the picture alone) inside the one the z-plane cuts. A step's
/// <see cref="Step.Shadow"/> (none for a PNG, whose shadow is the game's) draws with the frame's shadow layer.
/// <see cref="Indices"/> (the screen colour each covered picture pixel is drawn in, an alpha image) and <see cref="Base"/>
/// (the colour its art was made in, see-through where no art covers) tint the art as the colours on the screen change:
/// each picture pixel's tint is screen ÷ base per channel, blended between pixels, as a hi-res background's is
/// (<see cref="HiResTint"/>), so a fade darkens it as it darkens the room. An actor's own colours (a remap) tint the art's
/// colour rather than replace it, so a colour remapped far from the one painted only comes close.
/// <para>
/// An SVG cel (<see cref="SvgCelArt"/>) isn't tinted: its fills name costume colours, filled in the screen's colour for each
/// (<see cref="Colours"/>), so remaps, fades and lights are exact. Its shadow colours (1–7) are its <see cref="Step.Shadow"/>
/// in shadow mode 3, filled with the shadow table's factors in the frame's shadow layer; in the other modes they're filled
/// in their colour, and without a shadow mode in the game's 40% black.
/// </para>
/// </summary>
public sealed record HiResActor(IReadOnlyList<HiResActor.Step> Steps, SKImage Indices, SKImage Base, HiResActor.CelColours Colours = null)
{
    /// <summary>
    /// What an SVG cel's fills are drawn in: each costume colour's screen index (<paramref name="Screen"/>, the actor's own
    /// colours applied), its colour in the costume's room (<paramref name="Own"/>, 0xAARRGGBB, for a scene without a palette),
    /// and how shadow colours draw: <paramref name="ShadowLayer"/> (mode 3: in the shadow layer, by <paramref name="Factors"/>),
    /// else in their colour, or the game's 40% black without <paramref name="Factors"/> (no shadow mode).
    /// </summary>
    public sealed record CelColours(byte[] Screen, uint[] Own, bool ShadowLayer, byte[] Factors, byte[] Gains);

    /// <summary>The game's shadow pixel without a shadow mode: black, 40% opaque.</summary>
    private static readonly SKColor PlainShadow = new(0, 0, 0, 102);

    /// <summary>
    /// A step: <paramref name="Art"/> through <paramref name="Matrix"/> (its units to the picture's pixels) over
    /// <paramref name="Area"/>, with its own <paramref name="Shadow"/> (or null) through the same matrix; or, without art,
    /// <paramref name="Punch"/> (an alpha image the picture's size) taken out of what's drawn.
    /// </summary>
    public sealed record Step(CelArt Art, SKMatrix Matrix, SKRect Area, SKImage Punch = null, CelArt Shadow = null);

    private const string Sksl = @"
uniform shader art;
uniform shader indices;
uniform shader base;
uniform shader palette;
uniform float2 size;

half3 ratioAt(float2 ip) {
    ip = clamp(ip, float2(0.0), size - 1.0);
    half4 b = base.eval(ip + 0.5);
    if (b.a < 0.5) return half3(1.0);
    float i = floor(indices.eval(ip + 0.5).a * 255.0 + 0.5);
    half3 s = palette.eval(float2(i + 0.5, 0.5)).rgb;
    return (s + 0.02) / (b.rgb + 0.02);
}

half4 main(float2 p) {
    half4 c = art.eval(p);
    float2 sp = p - 0.5;
    float2 i = floor(sp);
    half2 f = half2(fract(sp));
    half3 r = mix(mix(ratioAt(i), ratioAt(i + float2(1.0, 0.0)), f.x),
                  mix(ratioAt(i + float2(0.0, 1.0)), ratioAt(i + float2(1.0, 1.0)), f.x), f.y);
    return half4(min(c.rgb * r, half3(c.a)), c.a);
}";

    private static readonly Lazy<SKRuntimeEffect> Effect = new(() =>
    {
        var effect = SKRuntimeEffect.CreateShader(Sksl, out var errors);
        if (effect == null) Log.Error($"Hi-res actor tint SkSL compile failed: {errors}");
        return effect;
    });

    private static readonly SKSamplingOptions Nearest = new(SKFilterMode.Nearest, SKMipmapMode.None);
    private static readonly SKPaint PunchOut = new() { BlendMode = SKBlendMode.DstOut };

    /// <summary>Whether a step has a shadow of its own (<see cref="DrawShadow"/>).</summary>
    public bool HasShadow => Steps.Any(s => s.Shadow != null);

    /// <summary>The picture's pixels the steps are in.</summary>
    private SKRect Picture => new(0, 0, Indices.Width, Indices.Height);

    /// <summary>
    /// Draws the steps over <paramref name="bounds"/> (where the frame's picture goes), tinted to <paramref name="palette"/>
    /// (the screen's colours as a strip, <see cref="PaletteImages.Strip"/>) when given, with <paramref name="paint"/> on the whole.
    /// </summary>
    public void Draw(SKCanvas canvas, SKRect bounds, SKImage palette, SKPaint paint = null)
    {
        canvas.Save();
        ToPicture(canvas, bounds);
        canvas.SaveLayer(Picture, paint);
        using var strip = palette?.PeekPixels();
        foreach (var step in Steps)
        {
            if (step.Art == null)
            {
                canvas.DrawImage(step.Punch, Picture, Nearest, PunchOut);
                continue;
            }
            if (step.Art is SvgCelArt svg && Colours != null)
            {
                svg.DrawFills(canvas, step.Matrix, i => FillColour(i, strip));
                continue;
            }
            if (palette == null || Tinted(step.Art.Shader(canvas, step.Matrix), palette) is not { } tinted)
            {
                step.Art.Draw(canvas, step.Matrix);
                continue;
            }
            using (tinted)
            using (var fill = new SKPaint { Shader = tinted })
                canvas.DrawRect(step.Area, fill);
        }
        canvas.Restore();
        canvas.Restore();
    }

    /// <summary>Draws the steps' own shadows over <paramref name="bounds"/> with <paramref name="paint"/> (the frame's shadow blend).</summary>
    public void DrawShadow(SKCanvas canvas, SKRect bounds, SKPaint paint)
    {
        if (!HasShadow) return;
        canvas.Save();
        ToPicture(canvas, bounds);
        canvas.SaveLayer(Picture, paint);
        foreach (var step in Steps)
            if (step.Art == null) canvas.DrawImage(step.Punch, Picture, Nearest, PunchOut);
            else if (step.Shadow is SvgCelArt svg && Colours != null) svg.DrawFills(canvas, step.Matrix, ShadowColour);
            else step.Shadow?.Draw(canvas, step.Matrix);
        canvas.Restore();
        canvas.Restore();
    }

    /// <summary>
    /// The colour an SVG fill of costume colour <paramref name="index"/> is drawn in: the screen's colour for it (from
    /// <paramref name="strip"/>, the palette strip's pixels, else its room colour); a shadow colour in mode 3 isn't drawn here.
    /// </summary>
    private SKColor? FillColour(int index, SKPixmap strip)
    {
        int g = Colours.Screen[index & 0xFF];
        if (g is > 0 and < 8)
        {
            if (Colours.ShadowLayer) return null;
            if (Colours.Factors == null) return PlainShadow;
        }
        if (strip != null && g < strip.Width) return strip.GetPixelColor(g, 0).WithAlpha(255);
        return new SKColor(Colours.Own[index & 0xFF]);
    }

    /// <summary>
    /// The colour an SVG fill of costume colour <paramref name="index"/> is in the shadow layer (mode 3): its table's factors
    /// (a brightening table's brightened channels left as they are: the light isn't drawn for SVG cels); null for a colour.
    /// </summary>
    private SKColor? ShadowColour(int index)
    {
        int g = Colours.Screen[index & 0xFF];
        if (g is not (> 0 and < 8) || !Colours.ShadowLayer || Colours.Factors is not { } f) return null;
        byte Channel(int k) => Colours.Gains is { } gains && gains[g * 3 + k] != 0 ? (byte)255 : f[g * 3 + k];
        return new SKColor(Channel(0), Channel(1), Channel(2));
    }

    /// <summary>Makes the canvas's units the picture's pixels over <paramref name="bounds"/>.</summary>
    private void ToPicture(SKCanvas canvas, SKRect bounds)
    {
        canvas.Translate(bounds.Left, bounds.Top);
        canvas.Scale(bounds.Width / Indices.Width, bounds.Height / Indices.Height);
    }

    /// <summary><paramref name="art"/> (in the picture's pixels) tinted from <see cref="Base"/> to <paramref name="palette"/>, or null without the shader.</summary>
    private SKShader Tinted(SKShader art, SKImage palette)
    {
        using (art)
        {
            if (Effect.Value is not { } effect) return null;
            // Not disposed: disposing a builder disposes its effect, which is shared.
            var builder = new SKRuntimeShaderBuilder(effect);
            using var indices = Indices.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
            using var baseShader = Base.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
            using var strip = palette.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
            builder.Children["art"] = art;
            builder.Children["indices"] = indices;
            builder.Children["base"] = baseShader;
            builder.Children["palette"] = strip;
            builder.Uniforms["size"] = new[] { (float)Indices.Width, Indices.Height };
            return builder.Build();
        }
    }

    /// <summary>
    /// The steps for <paramref name="plan"/>, whose picture is <paramref name="width"/>×<paramref name="height"/> with the
    /// origin at <paramref name="originX"/>,<paramref name="originY"/>, each PNG cel's art from <see cref="HiResImages.Cel"/>;
    /// null when the plan doesn't match that picture or a PNG won't decode. An SVG cel's art is <see cref="HiResImages.Svg"/>;
    /// <paramref name="shadow"/> (the frame's shadow mode and tables, or null) says how its shadow colours draw.
    /// </summary>
    public static HiResActor Build(AkosFrames.HiResFrame plan, int width, int height, int originX, int originY, AkosShadow shadow = null)
    {
        bool shadowLayer = shadow?.Mode == 3;
        if (plan == null || plan.Width != width || plan.Height != height || plan.OriginX != originX || plan.OriginY != originY) return null;
        var steps = new List<Step>(plan.Steps.Count);
        foreach (var step in plan.Steps)
        {
            if (step.Cel == null)
            {
                steps.Add(new Step(null, SKMatrix.Identity, SKRect.Empty,
                    SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul), step.Punch, width)));
                continue;
            }
            CelArt art, shadowArt = null;
            if (step.Cel.Vector != null)
            {
                var svg = HiResImages.Svg(step.Cel);
                art = svg;
                // Its shadow colours are drawn in the shadow layer in mode 3.
                if (shadowLayer && plan.Screen != null && svg.Indices.Any(i => plan.Screen[i & 0xFF] is > 0 and < 8)) shadowArt = svg;
            }
            else if (HiResImages.Cel(step.Cel) is { } png) art = new ImageCelArt(png);
            else return null;
            // The art fills its cel's area, Width×Height game pixels at its scale, as far as it reaches (a PNG's size over
            // the scale is rounded up to the area's); mirrored, its left edge is at the area's right.
            var area = new SKRect(step.Left, step.Top, step.Right, step.Bottom);
            float sx = area.Width / (step.Cel.Width * step.Cel.Scale), sy = area.Height / (step.Cel.Height * step.Cel.Scale);
            var matrix = step.Mirror
                ? new SKMatrix(-sx, 0, area.Right, 0, sy, area.Top, 0, 0, 1)
                : new SKMatrix(sx, 0, area.Left, 0, sy, area.Top, 0, 0, 1);
            steps.Add(new Step(art, matrix, area, Shadow: shadowArt));
        }
        var indices = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul), plan.Indices, width);
        var baseImage = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), plan.Base, width * 4);
        var colours = plan.Screen == null ? null : new CelColours(plan.Screen, plan.Own, shadowLayer, shadow?.Factors, shadow?.Gains);
        return new HiResActor(steps, indices, baseImage, colours);
    }
}
