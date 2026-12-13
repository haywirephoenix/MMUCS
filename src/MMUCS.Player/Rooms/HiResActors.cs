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
    /// It as a shader in the canvas's units, drawn through <paramref name="matrix"/>: its edges carried on outside it, so it's
    /// drawn only over its area, whose edges it keeps solid. <paramref name="canvas"/> is what it's drawn on, for how finely to sample it.
    /// </summary>
    public abstract SKShader Shader(SKCanvas canvas, SKMatrix matrix);

    /// <summary>
    /// Whether its shader drawn through <paramref name="matrix"/> on <paramref name="canvas"/> samples its mipmaps: a shader
    /// kept from an earlier frame is made again when this changes (the actor scaled, or the mipmaps came up).
    /// </summary>
    public virtual bool Mipmapped(SKCanvas canvas, SKMatrix matrix) => false;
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
        canvas.DrawImage(Image, 0, 0, HiResImage.SamplingOn(canvas, 1, Image), paint);
        canvas.Restore();
    }

    public override bool Mipmapped(SKCanvas canvas, SKMatrix matrix) => Sampling(canvas, matrix).Mipmap != SKMipmapMode.None;

    private SKSamplingOptions Sampling(SKCanvas canvas, SKMatrix matrix)
    {
        canvas.Save();
        canvas.Concat(in matrix);
        var sampling = HiResImage.SamplingOn(canvas, 1, Image);
        canvas.Restore();
        return sampling;
    }

    public override SKShader Shader(SKCanvas canvas, SKMatrix matrix)
    {
        var sampling = Sampling(canvas, matrix);
        // Clamped, not see-through outside: smooth sampling (and the mipmaps under half size) would fade its edge rows into
        // nothing, and where two cels meet (Guybrush's head on his body, cannon's gunner pieces) the room showed between them.
        return Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling, matrix);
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

    // The tint at a picture pixel (rgb) and how much the game's pixel there says about the art over it (a): -1 where the game
    // drew none, else its base colour's brightness or how far the scripts dimmed it, whichever is more (a black outline left as
    // it is says nothing). Art over no game pixel or one that says nothing (an upscale's soft edge) takes the tint of the game
    // pixels beside it that say something, or failing those of the ones near it; else the drawn pixels' own, or `rest`: it
    // fades with the actor rather than staying lit.
    private const string Sksl = @"
uniform shader art;
uniform shader indices;
uniform shader base;
uniform shader palette;
uniform shader fade;
uniform float2 size;
uniform half3 rest;

float4 ratioAt(float2 ip) {
    if (ip.x < 0.0 || ip.y < 0.0 || ip.x >= size.x || ip.y >= size.y) return float4(0.0, 0.0, 0.0, -1.0);
    float4 b = base.eval(ip + 0.5);
    if (b.a < 0.5) return float4(0.0, 0.0, 0.0, -1.0);
    float i = floor(indices.eval(ip + 0.5).a * 255.0 + 0.5);
    float2 q = float2(i + 0.5, 0.5);
    float3 s = palette.eval(q).rgb;
    float3 f = fade.eval(q).rgb;
    float say = max(max(max(b.r, b.g), b.b), 1.0 - min(min(f.r, f.g), f.b));
    return float4((s + 0.02 * f) / (b.rgb + 0.02), say);
}

half4 main(float2 p) {
    half4 c = art.eval(p);
    float2 sp = p - 0.5;
    float2 i = floor(sp);
    float2 f = fract(sp);
    float4 r00 = ratioAt(i), r10 = ratioAt(i + float2(1.0, 0.0)), r01 = ratioAt(i + float2(0.0, 1.0)), r11 = ratioAt(i + float2(1.0, 1.0));
    float k00 = (1.0 - f.x) * (1.0 - f.y), k10 = f.x * (1.0 - f.y), k01 = (1.0 - f.x) * f.y, k11 = f.x * f.y;
    float a00 = max(r00.a, 0.0), a10 = max(r10.a, 0.0), a01 = max(r01.a, 0.0), a11 = max(r11.a, 0.0);
    float w = k00 * a00 + k10 * a10 + k01 * a01 + k11 * a11;
    float3 r;
    if (w > 0.00001) {
        r = (r00.rgb * k00 * a00 + r10.rgb * k10 * a10 + r01.rgb * k01 * a01 + r11.rgb * k11 * a11) / w;
    } else {
        float4 near = float4(0.0);
        float4 drawn = float4(0.0);
        for (int y = -1; y <= 2; y++)
            for (int x = -1; x <= 2; x++) {
                float4 q = ratioAt(i + float2(float(x), float(y)));
                near += float4(q.rgb * max(q.a, 0.0), max(q.a, 0.0));
                if (q.a >= 0.0) drawn += float4(q.rgb, 1.0);
            }
        r = near.a > 0.00001 ? near.rgb / near.a : drawn.a > 0.5 ? drawn.rgb / drawn.a : float3(rest);
    }
    return half4(min(c.rgb * half3(r), half3(c.a)), c.a);
}";

    private static readonly Lazy<SKRuntimeEffect> Effect = new(() =>
    {
        var effect = SKRuntimeEffect.CreateShader(Sksl, out var errors);
        if (effect == null) Log.Error($"Hi-res actor tint SkSL compile failed: {errors}");
        return effect;
    });

    private static readonly SKSamplingOptions Nearest = new(SKFilterMode.Nearest, SKMipmapMode.None);
    private static readonly SKPaint PunchOut = new() { BlendMode = SKBlendMode.DstOut };

    /// <summary>
    /// The pictures it draws, to send to the GPU before they're drawn (<see cref="GpuUploads"/>): its cels', and its own (the
    /// indices and base the tint reads, the punches), new with each frame. Made once, as the game view looks at them each capture.
    /// </summary>
    public SKImage[] Pictures() => _pictures ??=
        [.. Steps.Select(s => (s.Art as ImageCelArt)?.Image).Concat([Indices, Base]).Concat(Steps.Select(s => s.Punch)).Where(i => i != null).Distinct()];

    private SKImage[] _pictures;

    /// <summary>
    /// The steps' shaders as last drawn, kept while the colours they were tinted to (the strips) are the same ones and each
    /// step's sampling hasn't changed: made each draw, a frame's cels made a shader builder, its children, a paint and their
    /// handles each time, the most of what a room settled allocated. Drawn under its lock (the render thread, and a
    /// thumbnail's on a worker); a shader made again frees the one it replaces (a draw recorded with it holds its own).
    /// </summary>
    private sealed class Drawn
    {
        public SKImage Palette, Fade, Strip; // Strip: the palette with the frame's colours put right or lit evenly (Colours), or Palette; null drawn flat
        public bool Even; // the strip was made for EvenTint
        public SKColorFilter Flat; // tinted evenly, flat: the one tint every pixel takes, in place of the tint shader
        public short[] Light; // the room's light the strip was made for
        public SKShader[] Shaders;
        public bool[] Mipmapped;
        public readonly SKPaint Fill = new();
    }

    private readonly Drawn _drawn = new();

    /// <summary>
    /// Every hi-res actor tinted as a whole (<see cref="Evenly"/>), not each colour as the screen has it: a room's scripts light
    /// a range of colours (room 78's night, <c>palette-intensity</c> on 230–255, meant for Guybrush's), and a costume with only
    /// some colours there (Lafoot's and Wally's skin shading) had those go olive across smooth art, where the game's few pixels
    /// of each showed it less. The game view's setting (on by default); off, each colour as the game draws it.
    /// </summary>
    public static bool EvenTint { get; set; } = true;

    /// <summary>The frame has colours the actor's remap put in place of the costume's (<see cref="AkosFrames.HiResFrame.Remapped"/>): tinted colour by colour.</summary>
    public bool Remaps { get; init; }

    /// <summary>Whether a step has a shadow of its own (<see cref="DrawShadow"/>).</summary>
    public bool HasShadow => _hasShadow ??= Steps.Any(s => s.Shadow != null); // asked each draw

    private bool? _hasShadow;

    /// <summary>The picture's pixels the steps are in.</summary>
    private SKRect Picture => new(0, 0, Indices.Width, Indices.Height);

    /// <summary>
    /// Draws the steps over <paramref name="bounds"/> (where the frame's picture goes), tinted to <paramref name="palette"/>
    /// (the screen's colours as a strip, <see cref="PaletteImages.Strip"/>) when given, with <paramref name="paint"/> on the whole.
    /// Where its colour was black the art follows <paramref name="fade"/> (<see cref="HiResTint.FadeStrip"/>, null: none).
    /// <paramref name="evenTint"/>: tinted evenly or colour by colour, in place of <see cref="EvenTint"/>. <paramref name="light"/>:
    /// the room's light on each colour (<c>ScreenPalette.Light</c>), what even tint spreads over the frame (null: none known).
    /// </summary>
    public void Draw(SKCanvas canvas, SKRect bounds, SKImage palette, SKPaint paint = null, SKImage fade = null, bool? evenTint = null, short[] light = null)
    {
        var drawn = _drawn;
        lock (drawn)
        {
            bool even = evenTint ?? EvenTint;
            bool colours = drawn.Shaders == null || !ReferenceEquals(drawn.Palette, palette) || drawn.Even != even || !ReferenceEquals(drawn.Light, light);
            if (colours || (drawn.Flat == null && !ReferenceEquals(drawn.Fade, fade)))
            {
                bool wasFlat = drawn.Flat != null, flat = false;
                if (colours)
                {
                    // Evenly lit, every colour changed alike: the art drawn through a colour filter, not the tint shader's
                    // look-ups at each pixel, and a new palette (a fade's every step) only a new filter.
                    var (strip, ratio) = palette == null ? (null, null) : Colours(palette, even, light);
                    if (!ReferenceEquals(drawn.Strip, drawn.Palette)) drawn.Strip?.Dispose();
                    drawn.Strip = strip;
                    drawn.Flat?.Dispose();
                    drawn.Flat = ratio is var (r, g, b) ? SKColorFilter.CreateColorMatrix([r, 0, 0, 0, 0, 0, g, 0, 0, 0, 0, 0, b, 0, 0, 0, 0, 0, 1, 0]) : null;
                    flat = drawn.Flat != null;
                }
                // The steps' shaders made again but for a flat frame staying flat (the art's own shaders, whatever the colours).
                if (drawn.Shaders == null || !flat || !wasFlat)
                {
                    if (drawn.Shaders != null) foreach (var old in drawn.Shaders) old?.Dispose();
                    drawn.Shaders = new SKShader[Steps.Count];
                    drawn.Mipmapped = new bool[Steps.Count];
                }
                (drawn.Palette, drawn.Fade, drawn.Even, drawn.Light) = (palette, fade, even, light);
            }
            canvas.Save();
            ToPicture(canvas, bounds);
            canvas.SaveLayer(Picture, paint);
            for (int i = 0; i < Steps.Count; i++)
            {
                var step = Steps[i];
                if (step.Art == null)
                {
                    canvas.DrawImage(step.Punch, Picture, Nearest, PunchOut);
                    continue;
                }
                bool mipmapped = step.Art.Mipmapped(canvas, step.Matrix);
                if (drawn.Shaders[i] == null || drawn.Mipmapped[i] != mipmapped)
                {
                    drawn.Shaders[i]?.Dispose();
                    // Tinted takes the art's shader (and disposes it); without the effect, or tinted flat, the art as it is.
                    drawn.Shaders[i] = (palette == null || drawn.Flat != null ? null : Tinted(step.Art.Shader(canvas, step.Matrix), drawn.Strip, fade)) ?? step.Art.Shader(canvas, step.Matrix);
                    drawn.Mipmapped[i] = mipmapped;
                }
                drawn.Fill.Shader = drawn.Shaders[i];
                drawn.Fill.ColorFilter = drawn.Flat;
                canvas.DrawRect(step.Area, drawn.Fill);
            }
            drawn.Fill.Shader = null;
            drawn.Fill.ColorFilter = null;
            canvas.Restore();
            canvas.Restore();
        }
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
            else if (step.Shadow != null)
            {
                using var shader = step.Shadow.Shader(canvas, step.Matrix);
                using var fill = new SKPaint { Shader = shader };
                canvas.DrawRect(step.Area, fill);
            }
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
    private SKShader Tinted(SKShader art, SKImage palette, SKImage fade)
    {
        using (art)
        {
            if (Effect.Value is not { } effect) return null;
            // Not disposed: disposing a builder disposes its effect, which is shared.
            var builder = new SKRuntimeShaderBuilder(effect);
            using var indices = Indices.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
            using var baseShader = Base.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
            using var strip = palette.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
            fade ??= HiResTint.NoFade.Value;
            using var fades = fade.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
            builder.Children["art"] = art;
            builder.Children["indices"] = indices;
            builder.Children["base"] = baseShader;
            builder.Children["palette"] = strip;
            builder.Children["fade"] = fades;
            builder.Uniforms["size"] = new[] { (float)Indices.Width, Indices.Height };
            builder.Uniforms["rest"] = Rest(fade);
            return builder.Build();
        }
    }

    /// <summary>
    /// The indices the game's frame draws in (where <see cref="Base"/> is opaque): found as <see cref="Build"/> builds it, on a
    /// worker (read from the images a pixel at a time on its first draw, it took 1–5 ms of the render thread's frame); made
    /// otherwise, read from the images on its first draw.
    /// </summary>
    private bool[] Used
    {
        get => _used ??= UsedOf(Indices, Base);
        init => _used = value;
    }

    private bool[] _used;

    private static bool[] UsedOf(SKImage indices, SKImage covered)
    {
        using var index = new SKBitmap(new SKImageInfo(indices.Width, indices.Height, SKColorType.Alpha8, SKAlphaType.Premul));
        using var cover = new SKBitmap(new SKImageInfo(covered.Width, covered.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (index.Width != cover.Width || index.Height != cover.Height
            || !indices.ReadPixels(index.Info, index.GetPixels(), index.RowBytes, 0, 0) || !covered.ReadPixels(cover.Info, cover.GetPixels(), cover.RowBytes, 0, 0))
            return new bool[256];
        return UsedOf(index.GetPixelSpan().ToArray(), cover.GetPixelSpan().ToArray());
    }

    /// <summary>The indices <paramref name="indices"/> (one byte a pixel) has where <paramref name="rgba"/> is opaque.</summary>
    private static bool[] UsedOf(byte[] indices, byte[] rgba)
    {
        var used = new bool[256];
        for (int i = 0, n = Math.Min(indices.Length, rgba.Length / 4); i < n; i++)
            if (rgba[i * 4 + 3] >= 128) used[indices[i]] = true;
        return used;
    }

    /// <summary>
    /// The colour each screen colour the frame draws in was painted in (RGBA, see-through for one it doesn't draw in, or that
    /// the actor's remap put there): found as <see cref="Build"/> builds it.
    /// </summary>
    public byte[] Painted { get; init; }

    /// <summary>How many of the frame's pixels the art covers are in each screen colour of <see cref="Painted"/> (0 for the others).</summary>
    public int[] PaintedPixels { get; init; }

    private static (byte[] Painted, int[] Pixels) PaintedOf(byte[] indices, byte[] rgba, bool[] remapped)
    {
        var painted = new byte[256 * 4];
        var pixels = new int[256];
        for (int i = 0, n = Math.Min(indices.Length, rgba.Length / 4); i < n; i++)
        {
            int c = indices[i] * 4;
            if (rgba[i * 4 + 3] < 128 || remapped?[indices[i]] == true) continue;
            pixels[indices[i]]++;
            if (painted[c + 3] != 0) continue;
            painted[c] = rgba[i * 4];
            painted[c + 1] = rgba[i * 4 + 1];
            painted[c + 2] = rgba[i * 4 + 2];
            painted[c + 3] = 255;
        }
        return (painted, pixels);
    }

    /// <summary>
    /// <paramref name="palette"/> (a strip) for this frame's tint: itself, or a copy with the colours that clash put right
    /// (<see cref="Unclashed"/>).
    /// </summary>
    private (SKImage Strip, (float R, float G, float B)? Flat) Colours(SKImage palette, bool even, short[] light)
    {
        if (Painted == null) return (palette, null);
        using var pixels = palette.PeekPixels();
        if (pixels == null || pixels.ColorType != SKColorType.Rgba8888 || pixels.Width < 256) return (palette, null);
        var strip = pixels.GetPixelSpan().ToArray();
        bool changed;
        if (even && PaintedPixels != null)
        {
            changed = Evenly(strip, Painted, PaintedPixels, light);
            if (!Remaps && FlatRatio(strip, Painted, PaintedPixels) is { } ratio) return (null, ratio);
        }
        else changed = Unclashed(strip, Painted);
        return (changed ? SKImage.FromPixelCopy(pixels.Info, strip, pixels.RowBytes) : palette, null);
    }

    /// <summary>
    /// Lights a frame's colours evenly, in <paramref name="strip"/> (RGBA, its first 256 pixels the screen's colours): the room's
    /// light on each colour it painted in (<paramref name="painted"/>, <see cref="Painted"/>), <paramref name="light"/>
    /// (<c>ScreenPalette.Light</c>, 255 a channel: none), is taken out of the screen's colour and the light on the frame as a
    /// whole put in, each channel's averaged by how many of its pixels are in each colour (<paramref name="pixels"/>): Lafoot,
    /// lit at night only in his skin's shading (room 78's 230–255), takes a twentieth of the light all over, not olive shading
    /// on warm skin. What isn't light stays as the screen has it, colour by colour: an effect on a colour or a few (Bill's glow
    /// on 224 as he chokes, in room 21) and a colour set by the scripts. The actor's remapped colours (not in
    /// <paramref name="painted"/>) stay as they are. False when it changes nothing (no light, or the same on every colour).
    /// </summary>
    public static bool Evenly(byte[] strip, byte[] painted, int[] pixels, short[] light)
    {
        if (light == null) return false;
        double r = 0, g = 0, b = 0, weight = 0;
        for (int i = 0; i < 256; i++)
        {
            if (painted[i * 4 + 3] == 0 || pixels[i] == 0) continue;
            r += pixels[i] * light[i * 3];
            g += pixels[i] * light[i * 3 + 1];
            b += pixels[i] * light[i * 3 + 2];
            weight += pixels[i];
        }
        if (weight == 0) return false;
        (r, g, b) = (r / weight, g / weight, b / weight);
        bool any = false;
        for (int i = 0; i < 256; i++)
        {
            int o = i * 4, l = i * 3;
            if (painted[o + 3] == 0) continue;
            byte er = Relit(strip[o], painted[o], light[l], r), eg = Relit(strip[o + 1], painted[o + 1], light[l + 1], g), eb = Relit(strip[o + 2], painted[o + 2], light[l + 2], b);
            if (strip[o] == er && strip[o + 1] == eg && strip[o + 2] == eb) continue;
            (strip[o], strip[o + 1], strip[o + 2]) = (er, eg, eb);
            any = true;
        }
        return any;

        // Its own light out and the frame's in; one lit to black has nothing left of its colour: its painted one, lit.
        static byte Relit(byte screen, byte paint, short own, double frame) =>
            own == frame ? screen : (byte)Math.Clamp((int)((own > 0 ? screen / (double)own : paint / 255.0) * frame + 0.5), 0, 255);
    }

    /// <summary>The most a channel of a colour may differ from its painted colour changed by <see cref="FlatRatio"/>'s ratio for one ratio to stand for all.</summary>
    public const int FlatTolerance = 8;

    /// <summary>
    /// The one change (screen over painted, each channel) that every colour of a frame takes in <paramref name="strip"/>, so
    /// it can be drawn through a colour filter rather than the tint shader: averaged by pixels over its colours (not dark ones,
    /// whose change says little), and each of its colours within <see cref="FlatTolerance"/> of its painted colour changed
    /// so. Null when a colour isn't (an effect on it, Bill's glow; a colour the art was painted in that the room shows as
    /// another, costume 123's yellow for Bill's skin at 224) or there's none to go by.
    /// </summary>
    public static (float R, float G, float B)? FlatRatio(ReadOnlySpan<byte> strip, byte[] painted, int[] pixels)
    {
        double r = 0, g = 0, b = 0, weight = 0;
        for (int i = 0; i < 256; i++)
        {
            int o = i * 4;
            if (painted[o + 3] == 0 || pixels[i] == 0 || 0.299 * painted[o] + 0.587 * painted[o + 1] + 0.114 * painted[o + 2] < 48) continue;
            r += pixels[i] * (strip[o] + 2.0) / (painted[o] + 2.0);
            g += pixels[i] * (strip[o + 1] + 2.0) / (painted[o + 1] + 2.0);
            b += pixels[i] * (strip[o + 2] + 2.0) / (painted[o + 2] + 2.0);
            weight += pixels[i];
        }
        if (weight == 0) return null;
        (r, g, b) = (r / weight, g / weight, b / weight);
        for (int i = 0; i < 256; i++)
        {
            int o = i * 4;
            if (painted[o + 3] == 0 || pixels[i] == 0) continue;
            if (Math.Abs(strip[o] - painted[o] * r) > FlatTolerance || Math.Abs(strip[o + 1] - painted[o + 1] * g) > FlatTolerance
                || Math.Abs(strip[o + 2] - painted[o + 2] * b) > FlatTolerance) return null;
        }
        return ((float)r, (float)g, (float)b);
    }

    /// <summary>
    /// Puts right, in <paramref name="strip"/> (RGBA, its first 256 pixels the screen's colours), the colours a frame painted
    /// in <paramref name="painted"/> (<see cref="Painted"/>) that a room has taken for colours of its own: room 15 keeps a
    /// near black where Guybrush's shirt has a light beige (232) and a blue for his white (26), and tinted by them his art
    /// went dark in dots along the shirt's folds wherever the game's pixels had that colour. What the screen does to the
    /// frame's colours as a whole (the room's light, a fade, the colour taken out) is the median of how each colour's
    /// channels changed; one whose brightness changed far more or less than that (more than 1.8 times), or that came out far
    /// more colourful than that makes it, clashes, and becomes its painted colour changed that way. Dark colours (which say
    /// little about the change, and tint little) are left as they are. False when none clash.
    /// </summary>
    public static bool Unclashed(byte[] strip, byte[] painted)
    {
        Span<float> r = stackalloc float[256], g = stackalloc float[256], b = stackalloc float[256], light = stackalloc float[256];
        Span<int> judged = stackalloc int[256];
        int n = 0;
        for (int i = 0; i < 256; i++)
        {
            int o = i * 4;
            if (painted[o + 3] == 0 || Luma(painted, o) < 48) continue;
            r[n] = (strip[o] + 2f) / (painted[o] + 2f);
            g[n] = (strip[o + 1] + 2f) / (painted[o + 1] + 2f);
            b[n] = (strip[o + 2] + 2f) / (painted[o + 2] + 2f);
            light[n] = (Luma(strip, o) + 2f) / (Luma(painted, o) + 2f);
            judged[n++] = i;
        }
        if (n < 4) return false; // too few to say what the screen does to them
        float mr = Median(r[..n]), mg = Median(g[..n]), mb = Median(b[..n]), ml = Median(light[..n]);
        bool any = false;
        for (int k = 0; k < n; k++)
        {
            int o = judged[k] * 4;
            // Recomputed: Median sorted the spans.
            float l = (Luma(strip, o) + 2f) / (Luma(painted, o) + 2f);
            byte er = Clamp(painted[o] * mr), eg = Clamp(painted[o + 1] * mg), eb = Clamp(painted[o + 2] * mb);
            bool clashes = l > ml * 1.8f || l * 1.8f < ml || Saturation(strip[o], strip[o + 1], strip[o + 2]) - Saturation(er, eg, eb) > 0.3f;
            if (!clashes) continue;
            (strip[o], strip[o + 1], strip[o + 2]) = (er, eg, eb);
            any = true;
        }
        return any;

        static float Luma(byte[] c, int o) => 0.299f * c[o] + 0.587f * c[o + 1] + 0.114f * c[o + 2];
        static byte Clamp(float v) => (byte)Math.Clamp((int)(v + 0.5f), 0, 255);
        static float Saturation(byte r, byte g, byte b)
        {
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            return max == 0 ? 0 : (max - min) / (float)max;
        }
        static float Median(Span<float> values)
        {
            values.Sort();
            int m = values.Length / 2;
            return values.Length % 2 == 1 ? values[m] : (values[m - 1] + values[m]) / 2;
        }
    }

    /// <summary>
    /// The tint for art far from any game pixel: the mean of <paramref name="fade"/> (a strip) over the indices the frame draws
    /// in, so it fades as they do.
    /// </summary>
    private float[] Rest(SKImage fade)
    {
        var rest = new float[3];
        using var pixels = fade.PeekPixels();
        if (pixels == null) return [1f, 1f, 1f];
        var used = Used;
        int n = 0;
        for (int i = 0; i < 256 && i < pixels.Width; i++)
        {
            if (!used[i]) continue;
            var c = pixels.GetPixelColor(i, 0);
            rest[0] += c.Red / 255f;
            rest[1] += c.Green / 255f;
            rest[2] += c.Blue / 255f;
            n++;
        }
        if (n == 0) return [1f, 1f, 1f];
        for (int k = 0; k < 3; k++) rest[k] /= n;
        return rest;
    }

    /// <summary>
    /// The steps for <paramref name="plan"/>, whose picture is <paramref name="width"/>×<paramref name="height"/> with the
    /// origin at <paramref name="originX"/>,<paramref name="originY"/>, each PNG cel's art from <see cref="HiResImages.Cel"/>;
    /// null when the plan doesn't match that picture or a PNG won't decode. Each cel's picture is at the size the actor's
    /// <paramref name="actorScale"/> shows it (<see cref="HiResImages.LevelFor"/>), scaled up as it's drawn to cover its place.
    /// </summary>
    public static HiResActor Build(AkosFrames.HiResFrame plan, int width, int height, int originX, int originY, int actorScale = 255)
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
            if (HiResImages.Cel(step.Cel, HiResImages.LevelFor(step.Cel, actorScale)) is not { } png) return null;
            var art = new ImageCelArt(png);
            // The art fills its cel's area, Width×Height game pixels at its scale, as far as it reaches (a PNG's size over
            // the scale is rounded up to the area's); mirrored, its left edge is at the area's right.
            var area = new SKRect(step.Left, step.Top, step.Right, step.Bottom);
            var (rx, ry) = HiResImages.Reduction(png);
            float sx = area.Width / (step.Cel.Width * step.Cel.Scale) * rx, sy = area.Height / (step.Cel.Height * step.Cel.Scale) * ry;
            var matrix = step.Mirror
                ? new SKMatrix(-sx, 0, area.Right, 0, sy, area.Top, 0, 0, 1)
                : new SKMatrix(sx, 0, area.Left, 0, sy, area.Top, 0, 0, 1);
            steps.Add(new Step(art, matrix, area));
        }
        var indices = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul), plan.Indices, width);
        var baseImage = SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), plan.Base, width * 4);
        var (painted, paintedPixels) = PaintedOf(plan.Indices, plan.Base, plan.Remapped);
        return new HiResActor(steps, indices, baseImage) { Used = UsedOf(plan.Indices, plan.Base), Painted = painted, PaintedPixels = paintedPixels, Remaps = plan.Remapped != null };
    }
}
