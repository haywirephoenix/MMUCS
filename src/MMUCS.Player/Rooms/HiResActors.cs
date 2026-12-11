using System;
using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Diagnostics;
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
/// </summary>
public sealed record HiResActor(IReadOnlyList<HiResActor.Step> Steps, SKImage Indices, SKImage Base)
{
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

    /// <summary>The cels' pictures (to send to the GPU before they're drawn, <see cref="GpuUploads"/>).</summary>
    public IEnumerable<SKImage> Pictures() => Steps.Select(s => (s.Art as ImageCelArt)?.Image).Where(i => i != null);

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
        foreach (var step in Steps)
        {
            if (step.Art == null)
            {
                canvas.DrawImage(step.Punch, Picture, Nearest, PunchOut);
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
            else step.Shadow?.Draw(canvas, step.Matrix);
        canvas.Restore();
        canvas.Restore();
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
    /// null when the plan doesn't match that picture or a PNG won't decode.
    /// </summary>
    public static HiResActor Build(AkosFrames.HiResFrame plan, int width, int height, int originX, int originY)
    {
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
            if (HiResImages.Cel(step.Cel) is not { } png) return null;
            var art = new ImageCelArt(png);
            // The art fills its cel's area, Width×Height game pixels at its scale, as far as it reaches (a PNG's size over
            // the scale is rounded up to the area's); mirrored, its left edge is at the area's right.
            var area = new SKRect(step.Left, step.Top, step.Right, step.Bottom);
            float sx = area.Width / (step.Cel.Width * step.Cel.Scale), sy = area.Height / (step.Cel.Height * step.Cel.Scale);
            var matrix = step.Mirror
                ? new SKMatrix(-sx, 0, area.Right, 0, sy, area.Top, 0, 0, 1)
                : new SKMatrix(sx, 0, area.Left, 0, sy, area.Top, 0, 0, 1);
            steps.Add(new Step(art, matrix, area));
        }
        var indices = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul), plan.Indices, width);
        var baseImage = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), plan.Base, width * 4);
        return new HiResActor(steps, indices, baseImage);
    }
}
