using System;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Scumm;
using SkiaSharp;

namespace MMUCS.Player.Rooms;

/// <summary>
/// The hi-res mod cels of an actor's frame as the game view draws them (<see cref="AkosFrames.HiResPlan"/>): a full-colour
/// layer <see cref="Scale"/> times the frame's picture, drawn over the picture (which has holes where the PNGs cover), and
/// what tints it as the colours on the screen change: <see cref="Indices"/> (the screen colour each covered pixel is drawn
/// in, an alpha image) and <see cref="Base"/> (the colour its PNG was made in, see-through where no PNG covers), both the
/// picture's size. Each picture pixel's tint is screen ÷ base per channel, blended between pixels, as a hi-res
/// background's is (<see cref="HiResTint"/>): a fade darkens the PNGs as it darkens the room. An actor's own colours
/// (a remap) tint the PNG's colour rather than replace it, so a colour remapped far from the one painted only comes close.
/// </summary>
public sealed record HiResActor(SKImage Image, int Scale, SKImage Indices, SKImage Base)
{
    private const string Sksl = @"
uniform shader image;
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
    half4 c = image.eval(p);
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
    private static readonly SKPaint Punch = new() { BlendMode = SKBlendMode.DstOut };

    /// <summary>The bytes the layer's pixels take.</summary>
    public long Bytes => (long)Image.Width * Image.Height * 4;

    /// <summary>
    /// Draws the layer over <paramref name="bounds"/> (where the frame's picture goes), tinted to <paramref name="palette"/>
    /// (the screen's colours as a strip, <see cref="PaletteImages.Strip"/>) when given, else as it is.
    /// </summary>
    public void Draw(SKCanvas canvas, SKRect bounds, SKImage palette, SKPaint paint = null)
    {
        if (palette == null || Effect.Value is not { } effect)
        {
            canvas.DrawImage(Image, bounds, HiResImage.Sampling, paint);
            return;
        }
        float w = Indices.Width, h = Indices.Height;
        // Not disposed: disposing a builder disposes its effect, which is shared.
        var builder = new SKRuntimeShaderBuilder(effect);
        using var image = Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, HiResImage.Sampling, SKMatrix.CreateScale(w / Image.Width, h / Image.Height));
        using var indices = Indices.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
        using var baseShader = Base.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
        using var strip = palette.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
        builder.Children["image"] = image;
        builder.Children["indices"] = indices;
        builder.Children["base"] = baseShader;
        builder.Children["palette"] = strip;
        builder.Uniforms["size"] = new[] { w, h };
        using var shader = builder.Build();
        // The shader works in the picture's pixels; the canvas puts them over bounds.
        canvas.Save();
        canvas.Translate(bounds.Left, bounds.Top);
        canvas.Scale(bounds.Width / w, bounds.Height / h);
        using var draw = paint?.Clone() ?? new SKPaint();
        draw.Shader = shader;
        canvas.DrawRect(new SKRect(0, 0, w, h), draw);
        canvas.Restore();
    }

    /// <summary>
    /// The layer for <paramref name="plan"/>, whose picture is <paramref name="width"/>×<paramref name="height"/> with the
    /// origin at <paramref name="originX"/>,<paramref name="originY"/>; null when the plan doesn't match that picture or a
    /// PNG won't decode.
    /// </summary>
    public static HiResActor Build(AkosFrames.HiResFrame plan, int width, int height, int originX, int originY)
    {
        if (plan == null || plan.Width != width || plan.Height != height || plan.OriginX != originX || plan.OriginY != originY) return null;
        int s = plan.Scale;
        using var surface = SKSurface.Create(new SKImageInfo(width * s, height * s, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface == null) return null;
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        foreach (var step in plan.Steps)
        {
            if (step.Cel == null)
            {
                using var mask = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul), step.Punch, width);
                canvas.DrawImage(mask, SKRect.Create(0, 0, width * s, height * s), Nearest, Punch);
                continue;
            }
            if (HiResImages.Cel(step.Cel) is not { } png) return null;
            // The PNG fills its cel's area as far as it reaches (its size over the scale, rounded up, is the area's).
            float areaW = (step.Right - step.Left) * s, areaH = (step.Bottom - step.Top) * s;
            float fx = png.Width / (float)(step.Cel.Width * step.Cel.Scale), fy = png.Height / (float)(step.Cel.Height * step.Cel.Scale);
            float left = step.Left * s, right = step.Right * s, top = step.Top * s;
            var dest = step.Mirror
                ? new SKRect(right - areaW * fx, top, right, top + areaH * fy)
                : new SKRect(left, top, left + areaW * fx, top + areaH * fy);
            canvas.Save();
            if (step.Mirror) canvas.Scale(-1, 1, dest.MidX, 0);
            canvas.DrawImage(png, dest, HiResImage.Sampling);
            canvas.Restore();
        }
        var image = surface.Snapshot().ToRasterImage(ensurePixelData: true);
        var indices = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul), plan.Indices, width);
        var baseImage = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), plan.Base, width * 4);
        return new HiResActor(image, s, indices, baseImage);
    }
}
