using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>Where a traced cel's picture comes from (<see cref="CostumeTracing"/>).</summary>
public enum CelSource
{
    /// <summary>The game's pixels, traced as they are.</summary>
    Game,
    /// <summary>Each pixel repeated, no smoothing: the control (it comes back to the game's pixels exactly).</summary>
    Nearest,
    /// <summary><see cref="XbrzScaler"/>: pixel art with its edges rounded.</summary>
    Xbrz,
    /// <summary><see cref="PixelTracer"/>: each colour traced to smooth shapes and drawn at the scale.</summary>
    PixelTracer,
    /// <summary>Real-ESRGAN (<see cref="NeuralUpscaler.Esrgan"/>), installed beside MMUCS or on the PATH.</summary>
    Esrgan,
    /// <summary>A hi-res mod's cel_NNN.png, laid out as the costume export.</summary>
    Mod,
    /// <summary>Real-CUGAN (<see cref="NeuralUpscaler.Cugan"/>), installed beside MMUCS or on the PATH: trained on anime drawings.</summary>
    Cugan,
    /// <summary>waifu2x (<see cref="NeuralUpscaler.Waifu2x"/>): cleans up and doubles drawings.</summary>
    Waifu2x,
    /// <summary><see cref="CoverageUpscaler"/>: no model; the cel's anti-aliasing read as where its edges fall between pixels.</summary>
    Coverage,
    /// <summary><see cref="Depixelizer"/>: Kopf and Lischinski's depixelizing, each pixel reshaped by which neighbours it belongs with, then smoothed.</summary>
    Depixelize,
    /// <summary><see cref="SoftScaler"/>: bicubic, no hard steps; a prepass only, so a neural upscaler sees a soft picture to sharpen.</summary>
    Soft,
    /// <summary>An ONNX model run by MMUCS itself (<see cref="NeuralUpscaler.Onnx"/>): RealPLKSR and others with no ncnn build.</summary>
    Onnx,
}

/// <summary>
/// What a cel is enlarged with before a neural upscaler sees it (<see cref="CostumeTracing.UpscaleWith"/>): one of MMUCS's
/// own upscalers (<see cref="CelSource.Nearest"/>, <see cref="CelSource.Xbrz"/>, <see cref="CelSource.PixelTracer"/> or
/// <see cref="CelSource.Coverage"/> or <see cref="CelSource.Depixelize"/>) at <paramref name="Scale"/>. A model trained on photos takes a lone game pixel (a
/// pupil, a highlight) for noise and smooths it away; a few pixels wide, it's a feature, kept. The model's picture,
/// <paramref name="Scale"/> times bigger again, is averaged back down by <paramref name="Scale"/>, so it comes out at the
/// model's own scale, supersampled.
/// </summary>
public sealed record Prepass(CelSource Source, int Scale)
{
    /// <summary>The sources a prepass can be.</summary>
    public static readonly IReadOnlyList<CelSource> Sources = [CelSource.Nearest, CelSource.Soft, CelSource.Xbrz, CelSource.PixelTracer, CelSource.Coverage, CelSource.Depixelize];

    /// <summary>Whether it enlarges at all (a scale of 1 is none).</summary>
    public bool Enlarges => Scale > 1;

    public override string ToString() => $"{Source} ×{Scale}";

    /// <summary>"xbrz:2", "nearest:3", "soft:4", "trace", "coverage", "depixel" (case ignored; a missing scale is 2), as <c>mprobe trace --prepass</c> takes it; null for "none" or empty.</summary>
    public static Prepass Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = text.Split(':', 2);
        string name = parts[0].Trim();
        if (name.Equals("trace", StringComparison.OrdinalIgnoreCase)) name = nameof(CelSource.PixelTracer);
        if (name.Equals("depixel", StringComparison.OrdinalIgnoreCase)) name = nameof(CelSource.Depixelize);
        var source = Sources.FirstOrDefault(s => s.ToString().Equals(name, StringComparison.OrdinalIgnoreCase), CelSource.Game);
        if (source == CelSource.Game) throw new ArgumentException($"\"{parts[0]}\" isn't a prepass: nearest, soft, xbrz, trace, coverage or depixel.");
        int scale = 2;
        if (parts.Length > 1 && (!int.TryParse(parts[1], out scale) || scale is < 1 or > 6))
            throw new ArgumentException($"\"{parts[1]}\" isn't a prepass scale (1–6).");
        return new Prepass(source, scale);
    }
}

/// <summary>
/// One costume made ready for tracing its cels into SVG cels (<see cref="CelTracer"/>), for <c>mprobe trace</c> and the
/// Modding Tools' SVG cels: its colours as the export shows them, its cels in ARGB, an upscaled picture of a cel from
/// MMUCS's own upscalers, and how a traced cel compares with the game's (pixels that differ, outline drift).
/// </summary>
public sealed class CostumeTracing
{
    /// <summary>The neural upscaler a picture source runs, or null for one that isn't.</summary>
    public static NeuralUpscaler NeuralOf(CelSource source) => source switch
    {
        CelSource.Esrgan => NeuralUpscaler.Esrgan,
        CelSource.Cugan => NeuralUpscaler.Cugan,
        CelSource.Waifu2x => NeuralUpscaler.Waifu2x,
        CelSource.Onnx => NeuralUpscaler.Onnx,
        _ => null,
    };

    /// <summary>The costume, its palette the default one.</summary>
    public AkosData Costume { get; }

    /// <summary>The costume's folder in a mod (rooms/&lt;room&gt;/costumes/akos_&lt;offset&gt;), or null when it's in no room.</summary>
    public string Folder { get; }

    private readonly byte[] _akpl;
    private readonly bool _passthrough;

    private CostumeTracing(AkosData costume, string folder)
    {
        Costume = costume;
        Folder = folder;
        _akpl = costume.Palette.Span.ToArray();
        _passthrough = costume.IsPassthroughPalette;
    }

    /// <summary>Costume <paramref name="number"/>, or null when the game has none.</summary>
    public static CostumeTracing Open(ScummBlock root, int number)
    {
        if (RoomActors.CostumeBlock(root, number) is not { } akos) return null;
        var d = AkosParser.Parse(akos);
        AkosParser.UpdatePaletteOnly(d, akos, d.DefaultPaletteIndex);
        return new CostumeTracing(d, CostumeCelMods.FolderOf(akos));
    }

    /// <summary>How many cels the costume has.</summary>
    public int CelCount => Costume.CelOffsets.Length;

    /// <summary>The cel's see-through value.</summary>
    public byte Transparent => Costume.TransparentIndex;

    /// <summary>Whether a cel value is a shadow colour (1–7 once resolved through the AKPL).</summary>
    public bool IsShadow(byte local) => AkosFrames.Global(local, _akpl, _passthrough) is > 0 and < 8;

    /// <summary>The room colour a cel value is shown in (0xRRGGBB), magenta past the palette.</summary>
    public uint Rgb(byte local)
    {
        int g = AkosFrames.Global(local, _akpl, _passthrough);
        var c = g < Costume.ResolvedColors.Length ? Costume.ResolvedColors[g] : new ScummColor(1, 0, 1, 1);
        return (uint)Math.Round(c.R * 255) << 16 | (uint)Math.Round(c.G * 255) << 8 | (uint)Math.Round(c.B * 255);
    }

    /// <summary>
    /// Whether two cel values look alike: equal, the same RGB, or both shadow. A picture can't tell those apart, so a cel
    /// traced from one is measured with this.
    /// </summary>
    public bool Same(byte p, byte q) =>
        p == q || p != Transparent && q != Transparent && (IsShadow(p) ? IsShadow(q) : !IsShadow(q) && Rgb(p) == Rgb(q));

    /// <summary>
    /// Cel <paramref name="cel"/>'s pixels, or null when it's empty; made ready for <paramref name="options"/> when given
    /// (<see cref="CelTracer.Options.DropThinShadow"/>), as it's upscaled, traced and measured.
    /// </summary>
    public IndexedSurface Cel(int cel, CelTracer.Options options = null)
    {
        if (cel < 0 || cel >= CelCount) return null;
        var surface = AkosDecoders.DecodeCel(Costume, cel, default);
        if (surface == null || surface.Width == 0 || surface.Height == 0) return null;
        return options?.DropThinShadow == true ? CelTracer.DropThinShadow(surface, Transparent, IsShadow) : surface;
    }

    /// <summary>A cel in its room colours, its shadow the export's 40% black.</summary>
    public uint[] Argb(IndexedSurface cel)
    {
        var argb = new uint[cel.Width * cel.Height];
        for (int y = 0; y < cel.Height; y++)
            for (int x = 0; x < cel.Width; x++)
            {
                byte v = cel.Pixels[y * cel.Pitch + x];
                if (v == Transparent) continue;
                argb[y * cel.Width + x] = IsShadow(v) ? 0x66000000u : 0xFF000000u | Rgb(v);
            }
        return argb;
    }

    /// <summary>
    /// <paramref name="cels"/> upscaled by Real-ESRGAN (<paramref name="program"/>, <paramref name="model"/>, at
    /// <paramref name="scale"/>), in one go, ready to trace and show. A neural upscaler makes texture of what's flat and
    /// part see-through, so a shadow given to it as the export's 40% black comes back grainy: each cel goes in with its
    /// shadow a flat opaque colour far from its own (<see cref="ShadowKey"/>) and its see-through all or nothing, and
    /// comes out with what's nearest that colour back as 40% black and everything else opaque or see-through (<see cref="RestoreShadow"/>).
    /// </summary>
    public List<uint[]> UpscaleWithEsrgan(string program, IReadOnlyList<IndexedSurface> cels, string model, int scale, CancellationToken cancel = default) =>
        UpscaleWith(NeuralUpscaler.Esrgan, program, cels, model, scale, cancel);

    /// <summary>
    /// <paramref name="cels"/> upscaled by a neural upscaler (<paramref name="upscaler"/>), as <see cref="UpscaleWithEsrgan"/>
    /// does with Real-ESRGAN: their shadow given as a flat opaque colour and put back after.
    /// </summary>
    /// <remarks>
    /// With <paramref name="prepass"/>, each cel is enlarged by it first and the model's picture averaged back down by its
    /// scale (<see cref="Prepass"/>): the pictures still come out <paramref name="scale"/> times the cels' size.
    /// <paramref name="flat"/> gives the model the see-through as flat grey rather than bled from the edges
    /// (<see cref="NeuralUpscaler.Flatten"/>); unless said, it is with an enlarging prepass, whose bled blocks the model keeps.
    /// </remarks>
    public List<uint[]> UpscaleWith(NeuralUpscaler upscaler, string program, IReadOnlyList<IndexedSurface> cels, string model, int scale,
                                    CancellationToken cancel = default, Prepass prepass = null, bool? flat = null)
    {
        var keys = cels.Select(ShadowKey).ToArray();
        var inputs = cels.Select((c, i) => ModelInput(c, keys[i], prepass)).ToArray();
        var pictures = upscaler.Upscale(program, inputs, model, scale, cancel, Flat(prepass, flat));
        for (int i = 0; i < pictures.Count; i++)
        {
            if (prepass is { Enlarges: true })
                pictures[i] = Average(pictures[i], inputs[i].Width * scale, inputs[i].Height * scale, prepass.Scale);
            RestoreShadow(pictures[i], cels[i], keys[i]);
        }
        return pictures;
    }

    /// <summary>Whether <see cref="UpscaleWith"/> would take <paramref name="cel"/>'s picture from the cache rather than run the upscaler.</summary>
    public bool IsUpscaled(NeuralUpscaler upscaler, string program, IndexedSurface cel, string model, int scale, Prepass prepass = null,
                           bool? flat = null) =>
        upscaler.IsCached(program, ModelInput(cel, ShadowKey(cel), prepass), model, scale, Flat(prepass, flat));

    private static bool Flat(Prepass prepass, bool? flat) => flat ?? prepass is { Enlarges: true };

    /// <summary>What a neural upscaler is given for <paramref name="cel"/>: its shadow <paramref name="shadowRgb"/>, enlarged by <paramref name="prepass"/> when given.</summary>
    public (uint[] Argb, int Width, int Height) ModelInput(IndexedSurface cel, uint shadowRgb, Prepass prepass = null)
    {
        var argb = Argb(cel, shadowRgb);
        if (prepass is not { Enlarges: true }) return (argb, cel.Width, cel.Height);
        // Its see-through kept all or nothing, as the cel's: a soft edge from xBRZ would be read as part shadow.
        var big = Upscale(argb, cel.Width, cel.Height, prepass.Source, prepass.Scale);
        for (int i = 0; i < big.Length; i++) big[i] = big[i] >> 24 < 128 ? 0 : big[i] | 0xFF000000u;
        return (big, cel.Width * prepass.Scale, cel.Height * prepass.Scale);
    }

    /// <summary>
    /// <paramref name="argb"/> (<paramref name="width"/>×<paramref name="height"/>) brought down by <paramref name="factor"/>:
    /// each block of factor×factor pixels averaged, its colours weighted by their alpha (so see-through doesn't darken an edge).
    /// </summary>
    public static uint[] Average(uint[] argb, int width, int height, int factor)
    {
        int w = width / factor, h = height / factor, n = factor * factor;
        var small = new uint[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                long a = 0, r = 0, g = 0, b = 0;
                for (int dy = 0; dy < factor; dy++)
                    for (int dx = 0; dx < factor; dx++)
                    {
                        uint c = argb[(y * factor + dy) * width + x * factor + dx];
                        long ca = c >> 24;
                        a += ca;
                        r += ca * (c >> 16 & 0xFF);
                        g += ca * (c >> 8 & 0xFF);
                        b += ca * (c & 0xFF);
                    }
                if (a == 0) continue;
                small[y * w + x] = (uint)((a + n / 2) / n) << 24 | (uint)((r + a / 2) / a) << 16 | (uint)((g + a / 2) / a) << 8 | (uint)((b + a / 2) / a);
            }
        return small;
    }

    /// <summary>A cel in its room colours, opaque, its shadow <paramref name="shadowRgb"/> (0xRRGGBB): what an upscaler is given.</summary>
    public uint[] Argb(IndexedSurface cel, uint shadowRgb)
    {
        var argb = Argb(cel);
        for (int i = 0; i < argb.Length; i++)
            if (argb[i] == 0x66000000u) argb[i] = 0xFF000000u | shadowRgb;
        return argb;
    }

    private static readonly uint[] KeyCandidates = [0xFF00FF, 0x00FF00, 0x00FFFF, 0xFFFF00, 0x0000FF, 0xFF0000, 0xFFFFFF, 0xFF8000, 0x8000FF];

    /// <summary>The colour a cel's shadow is given to an upscaler in: of a few bright ones, the farthest (3:4:2 weighted RGB) from all the cel's colours.</summary>
    public uint ShadowKey(IndexedSurface cel)
    {
        var used = CelColours(cel);
        return KeyCandidates.MaxBy(k => used.Count == 0 ? 0 : used.Min(c => Distance(k, c)));
    }

    /// <summary>
    /// An upscaled picture of <paramref name="cel"/> (its size a whole number of times the cel's) whose shadow was
    /// <paramref name="shadowRgb"/>, its shadow put back: each pixel at least half opaque, within a game pixel of the cel's
    /// shadow, whose colour is nearer that than any of the cel's own colours becomes 40% black; the others opaque, and those
    /// under half see-through. Only the shadow is part see-through then: an outline's soft edge, dark and half opaque, would
    /// otherwise be read as shadow (<see cref="CelTracer.Quantize"/>). Away from the shadow an upscaler's colour fringes
    /// (often near the shadow's bright colour) are left to come back as the cel's own colours.
    /// </summary>
    public void RestoreShadow(uint[] picture, IndexedSurface cel, uint shadowRgb)
    {
        int w = cel.Width, h = cel.Height;
        int scale = w == 0 || h == 0 ? 1 : Math.Max(1, (int)Math.Round(Math.Sqrt(picture.Length / (double)(w * h))));
        int bw = w * scale;
        // The cel's shadow, grown a game pixel each way.
        var near = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = cel.Pixels[y * cel.Pitch + x];
                if (v == Transparent || !IsShadow(v)) continue;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        if (x + dx >= 0 && x + dx < w && y + dy >= 0 && y + dy < h) near[(y + dy) * w + x + dx] = true;
            }
        var used = CelColours(cel);
        var isShadow = new Dictionary<uint, bool>();
        for (int i = 0; i < picture.Length; i++)
        {
            uint c = picture[i];
            if (c >> 24 < 128) { picture[i] = 0; continue; }
            uint key = c & 0xFFFFFF;
            bool shadow = false;
            int gx = i % bw / scale, gy = i / bw / scale;
            if (gx < w && gy < h && near[gy * w + gx] && !isShadow.TryGetValue(key, out shadow))
                isShadow[key] = shadow = used.All(u => Distance(key, shadowRgb) < Distance(key, u));
            picture[i] = shadow ? 0x66000000u : 0xFF000000u | key;
        }
    }

    /// <summary>Whether any of the cel's pixels is a shadow colour.</summary>
    public bool HasShadow(IndexedSurface cel)
    {
        for (int y = 0; y < cel.Height; y++)
            for (int x = 0; x < cel.Width; x++)
            {
                byte v = cel.Pixels[y * cel.Pitch + x];
                if (v != Transparent && IsShadow(v)) return true;
            }
        return false;
    }

    /// <summary>The room colours of the cel's pixels that aren't see-through or shadow.</summary>
    private HashSet<uint> CelColours(IndexedSurface cel)
    {
        var used = new HashSet<uint>();
        for (int y = 0; y < cel.Height; y++)
            for (int x = 0; x < cel.Width; x++)
            {
                byte v = cel.Pixels[y * cel.Pitch + x];
                if (v != Transparent && !IsShadow(v)) used.Add(Rgb(v));
            }
        return used;
    }

    private static long Distance(uint a, uint b)
    {
        int dr = (int)(a >> 16 & 0xFF) - (int)(b >> 16 & 0xFF), dg = (int)(a >> 8 & 0xFF) - (int)(b >> 8 & 0xFF), db = (int)(a & 0xFF) - (int)(b & 0xFF);
        return 3L * dr * dr + 4L * dg * dg + 2L * db * db;
    }

    /// <summary>
    /// <paramref name="argb"/> (<paramref name="width"/>×<paramref name="height"/>) upscaled by <paramref name="scale"/> with
    /// one of MMUCS's own upscalers: <see cref="CelSource.Nearest"/>, <see cref="CelSource.Xbrz"/>,
    /// <see cref="CelSource.PixelTracer"/>, <see cref="CelSource.Coverage"/> or <see cref="CelSource.Depixelize"/>.
    /// </summary>
    public static uint[] Upscale(uint[] argb, int width, int height, CelSource source, int scale, CelTracer.Options options = null) => source switch
    {
        CelSource.Nearest => Repeat(argb, width, height, scale),
        CelSource.Xbrz => XbrzScaler.Scale(argb, width, height, scale),
        CelSource.PixelTracer => PixelTracer.Scale(argb, width, height, scale),
        CelSource.Coverage => CoverageUpscaler.Upscale(argb, width, height, scale, options?.Blend ?? 10, options?.RampWidth ?? 5),
        CelSource.Depixelize => Depixelizer.Scale(argb, width, height, scale),
        CelSource.Soft => SoftScaler.Scale(argb, width, height, scale),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "not one of MMUCS's own upscalers"),
    };

    /// <summary>Each pixel repeated <paramref name="scale"/>×<paramref name="scale"/> times.</summary>
    public static uint[] Repeat(uint[] argb, int width, int height, int scale)
    {
        var big = new uint[width * height * scale * scale];
        for (int y = 0; y < height * scale; y++)
            for (int x = 0; x < width * scale; x++)
                big[y * width * scale + x] = argb[y / scale * width + x / scale];
        return big;
    }

    /// <summary>
    /// <paramref name="cel"/> traced: from its own pixels when <paramref name="picture"/> is null, else from that upscaled
    /// picture of it (<paramref name="scale"/> pixels to a game pixel, <see cref="CelTracer.TraceUpscaled"/>).
    /// </summary>
    public SvgCel Trace(IndexedSurface cel, uint[] picture, int scale, CelTracer.Options options)
    {
        if (options?.Tracer == TracerEngine.VTracer)
        {
            if (picture == null) (picture, scale) = (Repeat(Argb(cel), cel.Width, cel.Height, 4), 4);
            var read = CelTracer.Read(picture, cel.Width * scale, cel.Height * scale, scale, cel, Transparent, IsShadow, Rgb, options);
            return VTracer.Trace(options.VtProgram, read, cel, Transparent, IsShadow, Rgb, options);
        }
        if (picture == null && options?.LineArt == true)
            // Line art's colours meet under its centrelines, a quarter of a game pixel close: the game's pixels repeated 4×.
            (picture, scale) = (Repeat(Argb(cel), cel.Width, cel.Height, 4), 4);
        else if (picture == null && options?.Ink == true)
            // Ink lines need a picture to find the ink's middle in: the game's pixels blended up 4×.
            (picture, scale) = (CelTracer.Upsample(Argb(cel), cel.Width, cel.Height, 4), 4);
        return picture == null
            ? CelTracer.Trace(cel, Transparent, IsShadow, Rgb, options)
            : CelTracer.TraceUpscaled(picture, cel.Width * scale, cel.Height * scale, scale, cel, Transparent, IsShadow, Rgb, options);
    }

    /// <summary>
    /// <see cref="Trace"/>, or the same trace done before (<see cref="TraceCache"/>): the key is the cel's pixels and the
    /// colours they show, the picture, the scale, every option and MMUCS.Core's build. <c>Cached</c> says which.
    /// A picture's reading is kept in memory too, so a change of tracing options doesn't read the picture again.
    /// </summary>
    public (SvgCel Svg, bool Cached) TraceCached(IndexedSurface cel, uint[] picture, int scale, CelTracer.Options options)
    {
        options ??= new CelTracer.Options();
        string Key(params string[] parts)
        {
            using var h = new WorkCache.Hasher();
            h.Add(TraceCache.Build).Add(scale).Add(Transparent).Add(cel.Width).Add(cel.Height);
            var pixels = new byte[cel.Width * cel.Height];
            for (int y = 0; y < cel.Height; y++) Array.Copy(cel.Pixels, y * cel.Pitch, pixels, y * cel.Width, cel.Width);
            h.Add(pixels);
            foreach (byte v in pixels.Distinct().Order())
                if (v != Transparent) h.Add(v).Add(IsShadow(v) ? -1 : Rgb(v));
            h.Add(picture ?? []);
            foreach (string part in parts) h.Add(part);
            return h.Finish();
        }
        string key = Key("svg", options.Key);
        if (TraceCache.Find(key) is { } found) return (found, true);
        if (picture == null && options.Tracer == TracerEngine.VTracer)
            // VTracer follows a picture's edges: the game's pixels repeated 4×, as they are.
            (picture, scale) = (Repeat(Argb(cel), cel.Width, cel.Height, 4), 4);
        else if (picture == null && options.LineArt)
            // Line art's colours meet under its centrelines, a quarter of a game pixel close: the game's pixels repeated 4×.
            (picture, scale) = (Repeat(Argb(cel), cel.Width, cel.Height, 4), 4);
        else if (picture == null && options.Ink)
            // Ink lines need a picture to find the ink's middle in: the game's pixels blended up 4×.
            (picture, scale) = (CelTracer.Upsample(Argb(cel), cel.Width, cel.Height, 4), 4);
        SvgCel svg;
        if (picture == null) svg = CelTracer.Trace(cel, Transparent, IsShadow, Rgb, options);
        else
        {
            int w = cel.Width * scale, h = cel.Height * scale;
            // The reading depends on nothing but whether it's supersampled, its coverage (coverage edges read the game's) and
            // its pinned details; the rest of the options are this trace's.
            var reading = TraceCache.Memo(Key("reading", options.Supersample.ToString(), options.Contour ? $"{options.Blend:R}|{options.RampWidth}" : "",
                                              options.Pin ? $"pin {options.PinSize}" : ""),
                () => CelTracer.Read(picture, w, h, scale, cel, Transparent, IsShadow, Rgb, options));
            reading = reading with { Options = CelTracer.AtReading(options) };
            svg = options.Tracer == TracerEngine.VTracer
                ? VTracer.Trace(options.VtProgram, reading, cel, Transparent, IsShadow, Rgb, options)
                : CelTracer.TraceReading(reading, cel, Transparent, IsShadow, Rgb);
        }
        TraceCache.Save(key, svg);
        return (svg, false);
    }

    /// <summary>The traced cel as SVG text, shown at <paramref name="scale"/>× by a viewer, its shadow as 40% black.</summary>
    public string Write(SvgCel svg, int scale) => svg.Write(scale, f => f.Index >= 0 && IsShadow((byte)f.Index));

    /// <summary>The cel's pixels that come back a different colour when <paramref name="svg"/> is brought down to game pixels, and its opaque pixels.</summary>
    public (int Differ, int Opaque) Compare(SvgCel svg, IndexedSurface cel)
    {
        var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, Transparent);
        int differ = 0, opaque = 0;
        for (int y = 0; y < cel.Height; y++)
            for (int x = 0; x < cel.Width; x++)
            {
                byte g = cel.Pixels[y * cel.Pitch + x];
                if (g != Transparent) opaque++;
                if (!Same(back[y * cel.Width + x], g)) differ++;
            }
        return (differ, opaque);
    }

    /// <summary>The cel's pixels that come back see-through where the game's are opaque, or opaque where they're see-through, when <paramref name="svg"/> is brought down to game pixels: its silhouette's errors, whatever the colours.</summary>
    public int CompareSilhouette(SvgCel svg, IndexedSurface cel)
    {
        var back = svg.Rasterize(i => (byte)svg.Fills[i].Index, Transparent);
        int differ = 0;
        for (int y = 0; y < cel.Height; y++)
            for (int x = 0; x < cel.Width; x++)
                if ((cel.Pixels[y * cel.Pitch + x] == Transparent) != (back[y * cel.Width + x] == Transparent)) differ++;
        return differ;
    }

    /// <summary>
    /// How far the SVG's shapes sit from the cel's pixel edges on average, in game pixels: the samples (8 a pixel each way)
    /// whose colour differs from the pixel's, as area, over the length of the edges between colours.
    /// </summary>
    public double Drift(SvgCel svg, IndexedSurface cel)
    {
        const int N = 8;
        var samples = svg.Rasterize(i => (byte)svg.Fills[i].Index, Transparent, N);
        int w = cel.Width, h = cel.Height, sw = w * N;
        long wrong = 0;
        for (int sy = 0; sy < h * N; sy++)
            for (int sx = 0; sx < sw; sx++)
                if (!Same(samples[sy * sw + sx], cel.Pixels[sy / N * cel.Pitch + sx / N])) wrong++;
        int edges = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = cel.Pixels[y * cel.Pitch + x];
                if (x + 1 < w && !Same(cel.Pixels[y * cel.Pitch + x + 1], v)) edges++;
                if (y + 1 < h && !Same(cel.Pixels[(y + 1) * cel.Pitch + x], v)) edges++;
            }
        return edges == 0 ? 0 : wrong / (double)(N * N) / edges;
    }

    /// <summary>How many samples a game pixel each way line widths are measured at (<see cref="LineWidths(SvgCel, IndexedSurface, CelTracer.Options)"/>).</summary>
    public const int WidthSamples = 8;

    /// <summary>
    /// The widths of the ink lines <paramref name="svg"/> draws, in game pixels (<see cref="LineArt.MeasureWidths"/>): where it
    /// comes out in the cel's ink colours (no brighter than <see cref="CelTracer.Options.InkDarkness"/>) at
    /// <see cref="WidthSamples"/> samples a pixel, areas wider than <see cref="CelTracer.Options.InkWidest"/> left out.
    /// </summary>
    public List<double> LineWidths(SvgCel svg, IndexedSurface cel, CelTracer.Options options)
    {
        options ??= new CelTracer.Options();
        var ink = InkColours(cel, options);
        var samples = svg.Rasterize(i => (byte)svg.Fills[i].Index, Transparent, WidthSamples);
        int w = cel.Width * WidthSamples, h = cel.Height * WidthSamples;
        var mask = new bool[w * h];
        for (int i = 0; i < mask.Length; i++) mask[i] = samples[i] != Transparent && ink.Contains(samples[i]);
        return LineArt.MeasureWidths(mask, w, h, WidthSamples, options.InkWidest);
    }

    /// <summary>The widths of the cel's own ink lines (its pixels, measured as <see cref="LineWidths(SvgCel, IndexedSurface, CelTracer.Options)"/>).</summary>
    public List<double> LineWidths(IndexedSurface cel, CelTracer.Options options)
    {
        options ??= new CelTracer.Options();
        var ink = InkColours(cel, options);
        int w = cel.Width * WidthSamples, h = cel.Height * WidthSamples;
        var mask = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = cel.Pixels[y / WidthSamples * cel.Pitch + x / WidthSamples];
                mask[y * w + x] = v != Transparent && ink.Contains(v);
            }
        return LineArt.MeasureWidths(mask, w, h, WidthSamples, options.InkWidest);
    }

    private HashSet<byte> InkColours(IndexedSurface cel, CelTracer.Options options)
    {
        var pixels = new byte[cel.Width * cel.Height];
        for (int y = 0; y < cel.Height; y++) Array.Copy(cel.Pixels, y * cel.Pitch, pixels, y * cel.Width, cel.Width);
        return InkLines.Colours(pixels, Transparent, IsShadow, Rgb, options.InkDarkness);
    }

    /// <summary>The cels animation <paramref name="anim"/>'s chores draw, every direction.</summary>
    public SortedSet<int> AnimCels(int anim)
    {
        var d = Costume;
        var seq = d.Sequence.Span.ToArray();
        var cels = new SortedSet<int>();
        for (int dir = 0; dir < d.DirectionCount; dir++)
        {
            int chore = AkosFrames.ChoreIndex(d, anim, dir);
            if (!AkosFrames.HasChore(d, chore)) continue;
            foreach (var limb in AkosFrames.GetLimbs(d, chore))
            {
                int pos = limb.Start, end = limb.Length == 0 ? seq.Length : Math.Min(limb.End, seq.Length);
                while (pos < end)
                {
                    int code = (seq[pos] & 0x80) != 0 && pos + 1 < seq.Length ? (seq[pos] << 8) | seq[pos + 1] : seq[pos];
                    int len = AkosFrames.StepLength(seq, pos);
                    var frame = new AkosFrame();
                    int xm = 0, ym = 0;
                    AkosFrames.AddStep(d, pos, frame, ref xm, ref ym);
                    foreach (var c in frame.Cels) cels.Add(c.Cel);
                    if (len <= 0 || code == 0xC0FF) break;
                    pos += len;
                }
            }
        }
        return cels;
    }
}
