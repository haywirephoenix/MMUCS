using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary><see cref="RealEsrgan"/>, installed beside MMUCS or on the PATH.</summary>
    Esrgan,
    /// <summary>A hi-res mod's cel_NNN.png, laid out as the costume export.</summary>
    Mod,
}

/// <summary>
/// One costume made ready for tracing its cels into SVG cels (<see cref="CelTracer"/>), for <c>mprobe trace</c> and the
/// Modding Tools' SVG cels: its colours as the export shows them, its cels in ARGB, an upscaled picture of a cel from
/// MMUCS's own upscalers, and how a traced cel compares with the game's (pixels that differ, outline drift).
/// </summary>
public sealed class CostumeTracing
{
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

    /// <summary>Cel <paramref name="cel"/>'s pixels, or null when it's empty.</summary>
    public IndexedSurface Cel(int cel)
    {
        if (cel < 0 || cel >= CelCount) return null;
        var surface = AkosDecoders.DecodeCel(Costume, cel, default);
        return surface == null || surface.Width == 0 || surface.Height == 0 ? null : surface;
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
    /// <paramref name="argb"/> (<paramref name="width"/>×<paramref name="height"/>) upscaled by <paramref name="scale"/> with
    /// one of MMUCS's own upscalers: <see cref="CelSource.Nearest"/>, <see cref="CelSource.Xbrz"/> or
    /// <see cref="CelSource.PixelTracer"/>.
    /// </summary>
    public static uint[] Upscale(uint[] argb, int width, int height, CelSource source, int scale) => source switch
    {
        CelSource.Nearest => Repeat(argb, width, height, scale),
        CelSource.Xbrz => XbrzScaler.Scale(argb, width, height, scale),
        CelSource.PixelTracer => PixelTracer.Scale(argb, width, height, scale),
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
    public SvgCel Trace(IndexedSurface cel, uint[] picture, int scale, CelTracer.Options options) => picture == null
        ? CelTracer.Trace(cel, Transparent, IsShadow, Rgb, options)
        : CelTracer.TraceUpscaled(picture, cel.Width * scale, cel.Height * scale, scale, cel, Transparent, IsShadow, Rgb, options);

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
