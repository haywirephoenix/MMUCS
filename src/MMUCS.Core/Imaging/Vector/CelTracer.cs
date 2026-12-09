using System;
using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// Traces a costume cel's pixels into an <see cref="SvgCel"/> whose fills name the costume's colours (so the actor's
/// colours still apply as it's drawn). The outlines are <see cref="PixelTracer"/>'s (after Kopf &amp; Lischinski's
/// "Depixelizing Pixel Art": exact-colour regions, diagonals joined, corners cut at 45°; its sharp-corner rule, meant for
/// icons, is left out). Each boundary is then fitted, after potrace's "optimal polygon": the fewest straight sides that stay within
/// <see cref="Tolerance"/> of its points (so a staircase of pixels becomes one slope), its fixed points (where three colours
/// meet) kept as corners; and its corners rounded by cubics from side middle to side middle that pass
/// within half a pixel of each corner, or kept sharp where that can't be done (<see cref="Curve"/>). A boundary between two
/// colours is one curve both shapes share, so they meet exactly.
/// <para>
/// <see cref="Options"/> picks how the cel's hand-antialiased colours are dealt with: exactly (the default), merged into
/// their neighbours, or with the silhouette traced alone and the colours clipped to it.
/// </para>
/// <para>
/// To keep shapes that share an edge from showing a hairline between them where each is anti-aliased, the cel's outline
/// colour (the one that borders the outside most) is drawn first as the whole silhouette, with the other colours on
/// top; its own regions need no path then. Shadow colours are kept out of the silhouette and drawn as shapes of their own.
/// </para>
/// </summary>
public static class CelTracer
{
    /// <summary>How far (in the traced picture's pixels) a fitted side may pass from the boundary's points, unless <see cref="Options.Tolerance"/> says otherwise.</summary>
    public const double Tolerance = 0.5;

    /// <summary>The longest a fitted side may run over, in boundary points (keeps fitting quick).</summary>
    private const int MaxSpan = 160;

    /// <summary>The widest ink line, in game pixels, unless <see cref="Options.InkWidest"/> says otherwise: areas wider are fills (<see cref="InkLines.Thin"/>).</summary>
    public const double InkWidest = 2.5;

    /// <summary>How near (in game pixels) a rounded corner's curve passes to the corner.</summary>
    private const double Reach = 0.5;

    /// <summary>The least a rounded corner's controls are drawn toward it (potrace's 0.55: gentle corners stay round).</summary>
    private const double MinPull = 0.55;

    /// <summary>
    /// How a cel is traced. The default traces every costume colour exactly as the cel has it. COMI's cels are antialiased by
    /// hand in ramps of palette colours, so exact shapes along an outline are a pixel or two long and can't be smoothed;
    /// two ways round that, which can be combined:
    /// <list type="bullet">
    /// <item><paramref name="Merge"/> (over 0): before tracing, each patch of one colour of at most that many pixels (4-joined)
    /// takes the colour nearest its own among the bigger patches beside it (the outside and shadow colours neither give nor
    /// take), until none is left; the painted antialiasing goes, and the shapes left are bigger and smoother.</item>
    /// <item><paramref name="Clip"/>: the silhouette (every colour but shadow) is traced as one shape, smooth all round, and
    /// filled in the outline colour; the other colours (not the outline colour) are traced grown a pixel out past the cel's edge (the smooth silhouette strays under a pixel past it) and drawn clipped
    /// to it (a <c>clipPath</c>), so its smooth edge cuts them. Every colour is kept; drawing costs an antialiased clip.</item>
    /// </list>
    /// <paramref name="DropThinShadow"/> leaves out the shadow no wider than a game pixel (<see cref="DropThinShadow"/>):
    /// COMI's cels soften their edges with a ring of shadow pixels, which vector art's own antialiasing does instead, and
    /// which traces as a broken grey edge. A cel is made ready this way before it's upscaled or traced.
    /// <paramref name="Supersample"/> reads an upscaled picture (<see cref="TraceUpscaled"/>) at twice its size, blended
    /// smoothly, so a line a couple of its pixels wide keeps its width when it's read back into the cel's colours and isn't
    /// broken into pieces; four times the work.
    /// <paramref name="Ink"/> redraws the cel's ink (its colours no brighter than <paramref name="InkDarkness"/>, 0–1) as pen
    /// strokes over the other colours (<see cref="InkLines"/>): ends facing each other within <paramref name="InkJoin"/> game
    /// pixels joined, each line kept within <paramref name="InkSmooth"/> game pixels of the ink's middle. It traces an
    /// upscaled picture; the game's own pixels are blended up 4× first.
    /// <paramref name="Contour"/> (sub-pixel edges) moves each traced boundary to where the colours either side cover
    /// equally (<see cref="CoverageMap"/>): from the game's pixels, a ramp colour is read as a blend of the two either side
    /// and its edge put part-way across it; from an upscaled picture, each pixel's two-colour reading is kept as its blend.
    /// So edges run between the pixels rather than along their staircase. Each boundary is still traced once for both shapes.
    /// <paramref name="Blend"/> (RGB levels a channel) is how near a ramp colour must be to a mix of the two colours either
    /// side to be read as a blend of them, and <paramref name="RampWidth"/> how many pixels of its own colour (of the 9
    /// around it) a ramp pixel may have: more, and it's an area of its own. Both are for the game's pixels (here and the
    /// Coverage picture source).
    /// <paramref name="Pin"/> keeps the cel's smallest details through an upscaled picture (<see cref="PinDetails"/>): each
    /// patch of one colour no bigger than <paramref name="PinSize"/> game pixels (a pupil, a highlight), which a neural
    /// upscaler tends to smooth away, is drawn back into the reading as a disc the width of a game pixel on each of its pixels.
    /// <paramref name="LineArt"/> traces the cel's dark lines from its own game pixels as centrelines drawn at one width
    /// (<paramref name="LineWidth"/> game pixels, or as measured), the colours meeting under their middles (<see cref="Vector.LineArt"/>);
    /// it takes the place of <paramref name="Ink"/> and <paramref name="Outline"/>, and uses the ink's darkness, widest, join and smooth.
    /// <paramref name="Smooth"/> (game pixels) smooths every boundary before it's fitted, as far as that, so a staircase
    /// becomes a curve; where three colours meet stays put, and each boundary is still one curve for both shapes.
    /// <paramref name="Tracer"/> picks what makes the shapes: MMUCS's own tracer, or <see cref="Vector.VTracer"/> (the program
    /// <paramref name="VtProgram"/>, not part of the key), which traces the same reading in the cel's colours with its own curve
    /// fitting (<paramref name="VtMode"/>: spline, polygon or pixel), patches under <paramref name="VtSpeckle"/> pixels square
    /// dropped and, over 0, its curves simplified within <paramref name="VtSimplify"/> pixels (the reading's). With VTracer only
    /// the reading's options count (drop thin shadow, supersample, pin details); the game's pixels are traced repeated 4×.
    /// </summary>
    /// <remarks>
    /// <paramref name="Tolerance"/> is how far a fitted side may pass from the boundary's points, in the traced picture's
    /// pixels (<see cref="CelTracer.Tolerance"/> by default): a looser one gives fewer, longer sides, and smooths over an
    /// upscaled picture's small steps (<see cref="TraceUpscaled"/>, where 0.5 is an eighth of a game pixel at 4×).
    /// </remarks>
    public sealed record Options(int Merge = 0, bool Clip = false, double Tolerance = CelTracer.Tolerance, bool DropThinShadow = false,
                                 bool Supersample = false, bool Ink = false, double InkDarkness = 0.5, double InkJoin = 2, double InkSmooth = 0.3,
                                 bool Contour = false, double Smooth = 0, double Blend = 10, int RampWidth = 5,
                                 bool InkByWidth = false, double InkWidest = CelTracer.InkWidest,
                                 double CleanUp = 0, double CornerAngle = 60,
                                 bool Absorb = false, double AbsorbArea = 2, double AbsorbMix = 24,
                                 double DetailSize = 0, double DetailKeep = 0.25,
                                 bool Outline = false, double OutlineWidth = 0,
                                 bool Pin = false, int PinSize = 1,
                                 bool LineArt = false, double LineWidth = 0,
                                 TracerEngine Tracer = TracerEngine.Mmucs, string VtMode = "spline", int VtSpeckle = 2, double VtSimplify = 0,
                                 string VtProgram = null)
    {
        public override string ToString() =>
            (Tracer == TracerEngine.VTracer ? $"VTracer {VtMode}, speckle {VtSpeckle}{(VtSimplify > 0 ? $", simplify {VtSimplify:0.##}" : "")}; " : "")
            + (Merge > 0 && Clip ? $"merge {Merge} + clip" : Merge > 0 ? $"merge {Merge}" : Clip ? "clip" : "exact")
            + (Tolerance != CelTracer.Tolerance ? $", tolerance {Tolerance:0.##}" : "")
            + (DropThinShadow ? ", no thin shadow" : "")
            + (Supersample ? ", supersampled" : "")
            + (Ink ? $", ink lines ({(InkByWidth ? "any colour" : $"darkness {InkDarkness:0.##}")}, up to {InkWidest:0.##} wide, join {InkJoin:0.##}, smooth {InkSmooth:0.##})" : "")
            + (Contour ? ", coverage edges" : "")
            + (Smooth > 0 ? $", smooth {Smooth:0.##}" : "")
            + (Blend != 10 || RampWidth != 5 ? $", blend {Blend:0.#} ramp {RampWidth}" : "")
            + (CleanUp > 0 ? $", clean up {CleanUp:0.##} (corners over {CornerAngle:0}°)" : "")
            + (Absorb ? $", blend patches absorbed (up to {AbsorbArea:0.##} px², mix {AbsorbMix:0})" : "")
            + (DetailSize > 0 ? $", details under {DetailSize:0.#} px smoothed down to {DetailKeep:0.##}" : "")
            + (Outline ? $", outline {(OutlineWidth > 0 ? $"{OutlineWidth:0.##} px" : "as measured")}" : "")
            + (Pin ? $", details up to {PinSize} px pinned" : "")
            + (LineArt ? $", line art from the game's pixels ({(LineWidth > 0 ? $"{LineWidth:0.##} px" : "width measured")}, darkness {InkDarkness:0.##}, up to {InkWidest:0.##} wide, join {InkJoin:0.##}, smooth {InkSmooth:0.##})" : "");

        /// <summary>Every setting, as text that's the same from run to run (for a cache's key).</summary>
        public string Key => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{Merge}|{Clip}|{Tolerance:R}|{DropThinShadow}|{Supersample}|{Ink}|{InkDarkness:R}|{InkJoin:R}|{InkSmooth:R}|{Contour}|{Smooth:R}|{Blend:R}|{RampWidth}|{InkByWidth}|{InkWidest:R}|{CleanUp:R}|{CornerAngle:R}|{Absorb}|{AbsorbArea:R}|{AbsorbMix:R}|{DetailSize:R}|{DetailKeep:R}|{Outline}|{OutlineWidth:R}|{Pin}|{PinSize}|{LineArt}|{LineWidth:R}")
            + (Tracer == TracerEngine.VTracer
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"|vtracer {VTracer.Release}|{VtMode}|{VtSpeckle}|{VtSimplify:R}") : "");
    }

    /// <summary>
    /// <paramref name="cel"/> without its thin shadow: each shadow pixel (<paramref name="isShadow"/>) that no 3×3 square of
    /// shadow pixels covers becomes see-through, so a ring or line of shadow a pixel or two wide goes and a shadow area (an
    /// actor's on the floor) stays, but for its corners' odd pixels. The cel itself when it has none (else a copy).
    /// </summary>
    public static IndexedSurface DropThinShadow(IndexedSurface cel, byte transparent, Func<byte, bool> isShadow)
    {
        int w = cel.Width, h = cel.Height;
        var shadow = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                shadow[y * w + x] = cel.Pixels[y * cel.Pitch + x] is var v && v != transparent && isShadow(v);
        // The shadow pixels some full 3×3 square of shadow covers.
        var kept = new bool[w * h];
        for (int y = 1; y + 1 < h; y++)
            for (int x = 1; x + 1 < w; x++)
            {
                bool full = true;
                for (int dy = -1; dy <= 1 && full; dy++)
                    for (int dx = -1; dx <= 1 && full; dx++)
                        full = shadow[(y + dy) * w + x + dx];
                if (!full) continue;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        kept[(y + dy) * w + x + dx] = true;
            }
        IndexedSurface copy = null;
        for (int i = 0; i < shadow.Length; i++)
        {
            if (!shadow[i] || kept[i]) continue;
            copy ??= new IndexedSurface { Width = w, Height = h, Pitch = cel.Pitch, Pixels = (byte[])cel.Pixels.Clone(), TransparentIndex = cel.TransparentIndex };
            copy.Pixels[i / w * cel.Pitch + i % w] = transparent;
        }
        return copy ?? cel;
    }

    /// <summary>
    /// <paramref name="cel"/> (the costume's own indices, <paramref name="transparent"/> see-through) traced: the viewBox is
    /// the cel's pixels, each fill's class its costume colour. <paramref name="isShadow"/> says which colours are shadow
    /// (1–7 once resolved), <paramref name="rgb"/> the colour each is shown in when the file is viewed (0xRRGGBB), and
    /// <paramref name="options"/> how it's traced (exact by default).
    /// </summary>
    public static SvgCel Trace(IndexedSurface cel, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb, Options options = null,
                               CoverageMap coverage = null, double scale = 1)
    {
        options ??= new Options();
        int w = cel.Width, h = cel.Height;
        var pixels = new byte[w * h];
        for (int y = 0; y < h; y++) Array.Copy(cel.Pixels, y * cel.Pitch, pixels, y * w, w);
        // Sub-pixel edges from the cel's own pixels: its ramps read as blends (its pixels then their main colours).
        if (options.Contour && coverage == null) (pixels, coverage) = CoverageMap.FromCel(cel, transparent, isShadow, rgb, options.Blend, options.RampWidth);
        if (!options.Contour) coverage = null;
        bool Shadow(int i) => i >= 0 && isShadow((byte)i);
        bool Colour(byte v) => v != transparent && !isShadow(v);
        if (options.Merge > 0) pixels = Merge(pixels, w, h, Colour, rgb, options.Merge);
        // Little blocks of an edge's in-between colours given to the colours either side (BlendPatches).
        if (options.Absorb)
            pixels = BlendPatches.Absorb(pixels, w, h, Colour, rgb, Math.Max(1, (int)Math.Round(options.AbsorbArea * scale * scale)), options.AbsorbMix, scale);

        var boundaries = Boundaries(pixels, w, h, transparent);
        // How much of the smoothing each boundary gets: less by a small shape (an eye, a mouth), whichever side it's on.
        var detail = options.DetailSize > 0 && (options.Smooth > 0 || options.CleanUp > 0)
            ? DetailFactors(boundaries, pixels, w, h, transparent, options.DetailSize * scale, options.DetailKeep) : null;
        if (coverage != null) boundaries = Displace(boundaries, coverage, transparent);
        if (options.Smooth > 0) boundaries = SmoothBoundaries(boundaries, k => options.Smooth * scale * (detail?[k] ?? 1));
        var factor = new Dictionary<PixelTracer.Boundary, double>(ReferenceEqualityComparer.Instance);
        if (detail != null && detail.Length == boundaries.Count)
            for (int k = 0; k < boundaries.Count; k++) factor[boundaries[k]] = detail[k];
        // Each side's colour: the index, or -1 for the outside.
        static int Of(uint c) => c >> 24 == 0 ? -1 : (int)(c & 0xFF);
        var used = new SortedSet<int>();
        foreach (byte v in pixels) if (v != transparent) used.Add(v);

        // The outline colour: the one with the longest boundary against the outside or a shadow.
        var border = new Dictionary<int, double>();
        foreach (var b in boundaries)
        {
            int l = Of(b.Left), r = Of(b.Right);
            double length = Length(b.Points, b.Closed);
            if (l >= 0 && !Shadow(l) && (r < 0 || Shadow(r))) border[l] = border.GetValueOrDefault(l) + length;
            if (r >= 0 && !Shadow(r) && (l < 0 || Shadow(l))) border[r] = border.GetValueOrDefault(r) + length;
        }
        int outline = border.Count == 0 ? -1 : border.MaxBy(kv => kv.Value).Key;

        var fills = new List<SvgCel.Fill>();
        // Clean up: each boundary read for its lines and curves (CurveFit), once, whichever colours it bounds.
        var clean = options.CleanUp > 0 ? new Cleaner(options.CleanUp * scale, options.CornerAngle, Math.Max(3, 1.5 * scale), b => factor.GetValueOrDefault(b, 1)) : null;
        void Add(List<PixelTracer.Boundary> from, int index, Func<int, bool> inside, IReadOnlyList<SvgCel.Segment> clip = null)
        {
            var path = Shape(from, c => inside(Of(c)), options.Tolerance, clean);
            if (path.Count > 0) fills.Add(new SvgCel.Fill(path, index, false, rgb((byte)index), false, clip));
        }
        if (!options.Clip)
        {
            if (outline >= 0) Add(boundaries, outline, i => i >= 0 && !Shadow(i));
            foreach (int i in used)
                if (i != outline && !Shadow(i)) Add(boundaries, i, c => c == i);
        }
        else if (outline >= 0)
        {
            // The silhouette alone: one shape, so nothing pins its outline but its own corners.
            var solid = new byte[w * h];
            for (int i = 0; i < solid.Length; i++) solid[i] = Colour(pixels[i]) ? (byte)1 : (byte)0;
            var silhouette = Shape(Boundaries(solid, w, h, 0), c => c != 0, options.Tolerance, clean);
            fills.Add(new SvgCel.Fill(silhouette, outline, false, rgb((byte)outline), false));
            // Grown out past the edge, but not the outline colour: the silhouette is filled in it already.
            var grown = Boundaries(Grow(pixels, w, h, transparent, v => Colour(v) && v != outline, 1), w, h, transparent);
            foreach (int i in used)
                if (i != outline && !Shadow(i)) Add(grown, i, c => c == i, silhouette);
        }
        // Outline: one ring of one width round the silhouette, over the colours, so the edge has no gaps and no thick and thin.
        if (options.Outline && !options.LineArt && outline >= 0)
        {
            double width = options.OutlineWidth > 0 ? options.OutlineWidth * scale
                : MeasureOutline(pixels, w, h, Colour, rgb, (byte)outline, scale) is double measured ? measured * scale : 0;
            if (width > 0)
            {
                var outer = Shape(boundaries, c => Of(c) >= 0 && !Shadow(Of(c)), options.Tolerance, clean);
                var core = Inset(pixels, w, h, Colour, width);
                var inner = Boundaries(core, w, h, 0);
                if (options.Smooth > 0) inner = SmoothBoundaries(inner, _ => options.Smooth * scale);
                var ring = new List<SvgCel.Segment>(outer);
                ring.AddRange(Shape(inner, c => c != 0, options.Tolerance, clean));
                if (outer.Count > 0) fills.Add(new SvgCel.Fill(ring, outline, false, rgb((byte)outline), true));
            }
        }
        foreach (int i in used)
            if (Shadow(i)) Add(boundaries, i, c => c == i);
        return new SvgCel(0, 0, w, h, fills);
    }

    /// <summary>
    /// How wide (game pixels) the silhouette's outline is drawn: from each pixel on the edge (beside the outside) inward,
    /// the run of the <paramref name="outline"/> colour and colours near it (within 60 RGB levels), the middle of those runs;
    /// null when the edge has hardly any (under 20 runs). Runs wider than 6 game pixels are dark areas, not the line, and left out.
    /// </summary>
    public static double? MeasureOutline(byte[] pixels, int w, int h, Func<byte, bool> isColour, Func<byte, uint> rgb, byte outline, double scale = 1)
    {
        uint o = rgb(outline);
        var line = new bool[256];
        for (int v = 0; v < 256; v++)
        {
            uint c = rgb((byte)v);
            int dr = (int)((c >> 16) & 0xFF) - (int)((o >> 16) & 0xFF), dg = (int)((c >> 8) & 0xFF) - (int)((o >> 8) & 0xFF), db = (int)(c & 0xFF) - (int)(o & 0xFF);
            line[v] = isColour((byte)v) && dr * dr + dg * dg + db * db <= 60 * 60;
        }
        bool Inside(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && isColour(pixels[y * w + x]);
        var runs = new List<int>();
        int longest = (int)Math.Ceiling(6 * scale);
        (int X, int Y)[] steps = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (!line[pixels[y * w + x]]) continue;
                foreach (var (dx, dy) in steps)
                {
                    // Outside one way: walk the other way, inward.
                    if (Inside(x - dx, y - dy)) continue;
                    int n = 0;
                    while (n <= longest && Inside(x + n * dx, y + n * dy) && line[pixels[(y + n * dy) * w + x + n * dx]]) n++;
                    if (n <= longest && Inside(x + n * dx, y + n * dy)) runs.Add(n);
                }
            }
        if (runs.Count < 20) return null;
        runs.Sort();
        return runs[runs.Count / 2] / scale;
    }

    /// <summary>The silhouette's pixels (1) further than <paramref name="width"/> pixels from the outside (by their centres; beyond the picture counts as outside), the rest 0.</summary>
    private static byte[] Inset(byte[] pixels, int w, int h, Func<byte, bool> isColour, double width)
    {
        // Squared distance to the nearest outside pixel (Felzenszwalb and Huttenlocher), on the picture with a border of outside round it.
        int W = w + 2, H = h + 2;
        const double Far = 1e12;
        var d = new double[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                d[y * W + x] = x > 0 && y > 0 && x <= w && y <= h && isColour(pixels[(y - 1) * w + x - 1]) ? Far : 0;
        var f = new double[Math.Max(W, H)];
        var g = new double[Math.Max(W, H)];
        void Pass(int n, Func<int, int> at)
        {
            for (int i = 0; i < n; i++) f[i] = d[at(i)];
            var v = new int[n];
            var z = new double[n + 1];
            int k = 0;
            v[0] = 0; z[0] = double.NegativeInfinity; z[1] = double.PositiveInfinity;
            for (int q = 1; q < n; q++)
            {
                double sq = (f[q] + q * q - (f[v[k]] + v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                while (sq <= z[k])
                {
                    k--;
                    sq = (f[q] + q * q - (f[v[k]] + v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                }
                k++;
                v[k] = q; z[k] = sq; z[k + 1] = double.PositiveInfinity;
            }
            k = 0;
            for (int q = 0; q < n; q++)
            {
                while (z[k + 1] < q) k++;
                g[q] = (q - v[k]) * (q - v[k]) + f[v[k]];
            }
            for (int i = 0; i < n; i++) d[at(i)] = g[i];
        }
        for (int x = 0; x < W; x++) Pass(H, i => i * W + x);
        for (int y = 0; y < H; y++) Pass(W, i => y * W + i);
        var core = new byte[w * h];
        double w2 = width * width;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (d[(y + 1) * W + x + 1] > w2) core[y * w + x] = 1;
        return core;
    }

    /// <summary>
    /// An upscaled cel (<paramref name="argb"/>, <paramref name="width"/>×<paramref name="height"/>, <paramref name="scale"/>
    /// pixels to a game pixel; from xBRZ, ESRGAN or a painter) traced in the game cel's colours: each pixel read back as one
    /// of the colours <paramref name="game"/> uses (<see cref="Quantize"/>), traced as <see cref="Trace"/> does at that
    /// resolution (so the upscaler's smooth edges are followed, a quarter of a game pixel close at 4×, and a game pixel's
    /// outline is 4 pixels wide, too wide for a small <see cref="Options.Merge"/> to take), then brought down to a viewBox in
    /// game pixels. <see cref="Options.Merge"/>'s area counts upscaled pixels. Specks an upscaler leaves (a neural one's grain)
    /// go first: see <see cref="Despeckle"/>, patches of under half a game pixel.
    /// </summary>
    public static SvgCel TraceUpscaled(uint[] argb, int width, int height, int scale, IndexedSurface game, byte transparent,
                                       Func<byte, bool> isShadow, Func<byte, uint> rgb, Options options = null)
    {
        var reading = Read(argb, width, height, scale, game, transparent, isShadow, rgb, options);
        return TraceReading(reading, game, transparent, isShadow, rgb);
    }

    /// <summary>A reading (<see cref="Read"/>) of <paramref name="game"/>'s picture traced: its fills, and its ink lines or line art over them.</summary>
    public static SvgCel TraceReading(Reading reading, IndexedSurface game, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb)
    {
        if (reading.Options.LineArt) return TraceLineArt(reading, game, transparent, isShadow, rgb);
        var ink = InkMask(reading, transparent, isShadow, rgb);
        var strokes = ink == null ? null : FindStrokes(reading, ink);
        var fills = TraceFills(reading, ink, transparent, isShadow, rgb, strokes);
        return ink == null ? fills : fills with { Fills = [.. fills.Fills, .. Strokes(reading, strokes, rgb).Fills] };
    }

    /// <summary>
    /// <paramref name="cel"/> traced as line art (<see cref="Options.LineArt"/>) from its own pixels alone: its colours from
    /// the pixels repeated <paramref name="scale"/> times (no upscaler), its lines from the pixels themselves. Shadow is
    /// drawn as the export's 40% black.
    /// </summary>
    public static SvgCel TraceLineArt(IndexedSurface cel, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb, Options options = null, int scale = 4)
    {
        options = (options ?? new Options()) with { LineArt = true };
        int w = cel.Width, h = cel.Height, W = w * scale;
        var big = new uint[W * h * scale];
        for (int y = 0; y < h * scale; y++)
            for (int x = 0; x < W; x++)
            {
                byte v = cel.Pixels[y / scale * cel.Pitch + x / scale];
                big[y * W + x] = v == transparent ? 0 : isShadow(v) ? 0x66000000u : 0xFF000000u | rgb(v);
            }
        return TraceUpscaled(big, W, h * scale, scale, cel, transparent, isShadow, rgb, options);
    }

    /// <summary>
    /// <see cref="Options.LineArt"/>: the game cel's line art (<see cref="Vector.LineArt.Find"/>, from its own pixels) drawn
    /// over the reading's colours, which take the line ink's place either side of the centrelines, so they meet under them.
    /// The reading's own ink-coloured pixels within a game pixel of the line ink go the same way (an upscaler's ink is
    /// rounder than the game's pixels).
    /// </summary>
    public static SvgCel TraceLineArt(Reading r, IndexedSurface game, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb) =>
        TraceLineArt(r, Vector.LineArt.Find(game, transparent, isShadow, rgb, r.Options), game, transparent, isShadow, rgb);

    /// <summary><see cref="TraceLineArt(Reading, IndexedSurface, byte, Func{byte, bool}, Func{byte, uint})"/> with the line art found already.</summary>
    public static SvgCel TraceLineArt(Reading r, Vector.LineArt.Result art, IndexedSurface game, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb)
    {
        int gw = game.Width, gh = game.Height, s = r.Scale;
        var near = new bool[gw * gh];
        for (int y = 0; y < gh; y++)
            for (int x = 0; x < gw; x++)
                if (art.Ink[y * gw + x])
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                            if (x + dx >= 0 && y + dy >= 0 && x + dx < gw && y + dy < gh) near[(y + dy) * gw + x + dx] = true;
        var pixels = r.Surface.Pixels;
        // The line colours the game cel has (a dark colour that's mostly area is a fill there and here).
        var gamePixels = new byte[gw * gh];
        for (int y = 0; y < gh; y++) Array.Copy(game.Pixels, y * game.Pitch, gamePixels, y * gw, gw);
        var inkColours = Vector.LineArt.Colours(gamePixels, gw, gh, transparent, isShadow, rgb, r.Options.InkDarkness, r.Options.InkWidest);
        // An ink pixel no stroke covers (where thinning left no line: a spur's end, a crowded junction) keeps its colour
        // rather than going to the colours beside it.
        var strokes = Vector.LineArt.Fills(art.Lines, art.Width, rgb);
        var covered = new SvgCel(0, 0, gw, gh, strokes).Rasterize(_ => 1, 0);
        var ink = new bool[r.Width * r.Height];
        bool any = false;
        for (int i = 0; i < ink.Length; i++)
        {
            int gx = i % r.Width / s, gy = i / r.Width / s;
            if (gx >= gw || gy >= gh) continue;
            int g = gy * gw + gx;
            if (covered[g] == 0 && inkColours.Contains(gamePixels[g])) continue;
            any |= ink[i] = art.Ink[g] || near[g] && inkColours.Contains(pixels[i]);
        }
        // The centrelines as walls, in the reading's pixels.
        var walls = art.Lines.Select(l => new InkLines.Stroke([.. l.Points.Select(p => (p.X * s, p.Y * s))], [.. l.Points.Select(_ => 1.0)], l.Closed, l.Index)).ToList();
        var fills = TraceFills(r, any ? ink : null, transparent, isShadow, rgb, walls);
        return fills with { Fills = [.. fills.Fills, .. strokes] };
    }

    /// <summary>
    /// An upscaled picture read back into the game cel's colours, ready to trace (<see cref="TraceUpscaled"/>'s first
    /// stage): its pixels, size and scale (twice the picture's when supersampled), and the options as they count there.
    /// </summary>
    public sealed record Reading(IndexedSurface Surface, int Width, int Height, int Scale, Options Options, CoverageMap Coverage = null);

    /// <summary>The picture supersampled when the options say, read back into the cel's colours (<see cref="Quantize"/>) and despeckled.</summary>
    public static Reading Read(uint[] argb, int width, int height, int scale, IndexedSurface game, byte transparent,
                               Func<byte, bool> isShadow, Func<byte, uint> rgb, Options options = null)
    {
        options ??= new Options();
        if (options.Supersample)
        {
            // Read and traced at twice the size.
            argb = Upsample(argb, width, height, 2);
            (width, height, scale) = (width * 2, height * 2, scale * 2);
        }
        var surface = Quantize(argb, width, height, game, transparent, isShadow, rgb, out var coverage);
        var before = surface.Pixels;
        surface.Pixels = Despeckle(surface.Pixels, width, height, scale * scale / 2 - 1);
        // A speck taken by its neighbours is wholly theirs.
        for (int i = 0; i < before.Length; i++)
            if (before[i] != surface.Pixels[i]) coverage.Set(i, surface.Pixels[i], surface.Pixels[i], 1);
        if (options.Pin)
            foreach (int i in PinDetails(surface.Pixels, width, height, scale, game, transparent, isShadow, options.PinSize))
                coverage.Set(i, surface.Pixels[i], surface.Pixels[i], 1);
        if (options.Contour)
        {
            // Coverage edges after a model: the picture's own blends say little (they're within one of its pixels, where its
            // edges already are), so the game's anti-aliasing places them instead, up to ¾ of a game pixel, where it has any.
            coverage = CoverageMap.FromCel(game, transparent, isShadow, rgb, options.Blend, options.RampWidth).Map;
            coverage.Scale = scale;
            coverage.BlendsOnly = true;
        }
        return new Reading(surface, width, height, scale, AtReading(options), coverage);
    }

    /// <summary>
    /// The game cel's details drawn back into a reading (<paramref name="pixels"/>, <paramref name="width"/>×<paramref name="height"/>,
    /// <paramref name="scale"/> pixels to a game pixel): each patch of one colour (8-joined, not see-through or shadow) of at
    /// most <paramref name="size"/> game pixels gets, on each of its pixels, a disc of its colour a game pixel across, centred
    /// on it. Returns the reading's pixels drawn.
    /// </summary>
    public static List<int> PinDetails(byte[] pixels, int width, int height, int scale, IndexedSurface game, byte transparent,
                                       Func<byte, bool> isShadow, int size)
    {
        var drawn = new List<int>();
        if (size < 1) return drawn;
        int w = game.Width, h = game.Height;
        var seen = new bool[w * h];
        var patch = new List<int>();
        var stack = new Stack<int>();
        // The disc on one game pixel, as offsets within its block of scale×scale reading pixels.
        var disc = new List<(int X, int Y)>();
        double r2 = scale * scale / 4.0 + 1e-9;
        for (int dy = 0; dy < scale; dy++)
            for (int dx = 0; dx < scale; dx++)
            {
                double cx = dx + 0.5 - scale / 2.0, cy = dy + 0.5 - scale / 2.0;
                if (cx * cx + cy * cy <= r2) disc.Add((dx, dy));
            }
        for (int start = 0; start < w * h; start++)
        {
            if (seen[start]) continue;
            byte v = game.Pixels[start / w * game.Pitch + start % w];
            seen[start] = true;
            if (v == transparent || isShadow(v)) continue;
            patch.Clear();
            stack.Push(start);
            while (stack.Count > 0)
            {
                int i = stack.Pop();
                patch.Add(i);
                int x = i % w, y = i / w;
                for (int ny = Math.Max(0, y - 1); ny <= Math.Min(h - 1, y + 1); ny++)
                    for (int nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1); nx++)
                    {
                        int j = ny * w + nx;
                        if (seen[j] || game.Pixels[ny * game.Pitch + nx] != v) continue;
                        seen[j] = true;
                        stack.Push(j);
                    }
            }
            if (patch.Count > size) continue;
            foreach (int i in patch)
            {
                int bx = i % w * scale, by = i / w * scale;
                foreach (var (dx, dy) in disc)
                {
                    int x = bx + dx, y = by + dy;
                    if (x >= width || y >= height) continue;
                    int k = y * width + x;
                    if (pixels[k] == v) continue;
                    pixels[k] = v;
                    drawn.Add(k);
                }
            }
        }
        return drawn;
    }

    /// <summary>The options as a reading traces with them: supersampled, merge and tolerance still count the picture's own pixels.</summary>
    public static Options AtReading(Options options) =>
        options.Supersample ? options with { Merge = options.Merge * 4, Tolerance = options.Tolerance * 2, Supersample = false } : options;

    /// <summary>
    /// The ink pixels, when the options draw ink lines (else null): the colours dark enough, less areas wider than a line,
    /// which stay fills; by width (<see cref="Options.InkByWidth"/>), every colour's own strands no wider than a line.
    /// </summary>
    public static bool[] InkMask(Reading r, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb)
    {
        if (!r.Options.Ink || r.Options.LineArt) return null;
        var pixels = r.Surface.Pixels;
        double widest = r.Options.InkWidest * r.Scale;
        var ink = new bool[pixels.Length];
        if (!r.Options.InkByWidth)
        {
            var inkColours = InkLines.Colours(pixels, transparent, isShadow, rgb, r.Options.InkDarkness);
            for (int i = 0; i < ink.Length; i++) ink[i] = inkColours.Contains(pixels[i]);
            return InkLines.Thin(ink, r.Width, r.Height, widest);
        }
        foreach (byte c in InkLines.Colours(pixels, transparent, isShadow, rgb, 1))
        {
            var mine = new bool[pixels.Length];
            for (int i = 0; i < mine.Length; i++) mine[i] = pixels[i] == c;
            var lines = InkLines.Thin(mine, r.Width, r.Height, widest);
            for (int i = 0; i < ink.Length; i++) ink[i] |= lines[i];
        }
        return ink;
    }

    /// <summary>
    /// The ink's lines (<see cref="InkLines.Find"/>, in the reading's pixels): by width each colour's on its own, so strands
    /// of two colours side by side stay two lines.
    /// </summary>
    public static List<InkLines.Stroke> FindStrokes(Reading r, bool[] ink)
    {
        var pixels = r.Surface.Pixels;
        if (!r.Options.InkByWidth) return InkLines.Find(pixels, r.Width, r.Height, ink, r.Scale, r.Options.InkJoin, r.Options.InkSmooth);
        var strokes = new List<InkLines.Stroke>();
        foreach (byte c in Enumerable.Range(0, pixels.Length).Where(i => ink[i]).Select(i => pixels[i]).Distinct().Order())
        {
            var mine = new bool[pixels.Length];
            for (int i = 0; i < mine.Length; i++) mine[i] = ink[i] && pixels[i] == c;
            strokes.AddRange(InkLines.Find(pixels, r.Width, r.Height, mine, r.Scale, r.Options.InkJoin, r.Options.InkSmooth));
        }
        return strokes;
    }

    /// <summary>
    /// The reading's colours traced (in game pixels); with <paramref name="ink"/>, each ink pixel first takes the colour
    /// nearest it on its side of the strokes' middle lines (<paramref name="strokes"/>, as joined and smoothed; without them,
    /// the colour nearest it), so the colours meet under the strokes' middles. The slow stage.
    /// </summary>
    public static SvgCel TraceFills(Reading r, bool[] ink, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb,
                                    IReadOnlyList<InkLines.Stroke> strokes = null)
    {
        var surface = ink == null ? r.Surface : new IndexedSurface
        {
            Width = r.Width, Height = r.Height, Pitch = r.Width, TransparentIndex = r.Surface.TransparentIndex,
            Pixels = strokes == null ? InkLines.Bleed(r.Surface.Pixels, r.Width, r.Height, ink)
                                     : InkLines.BleedTo(r.Surface.Pixels, r.Width, r.Height, ink, strokes),
        };
        var coverage = r.Coverage;
        if (coverage != null && ink != null && coverage.Scale == 1)
        {
            // Under the strokes each pixel is wholly the colour it took.
            coverage = coverage.Clone();
            for (int i = 0; i < ink.Length; i++) if (ink[i]) coverage.Set(i, surface.Pixels[i], surface.Pixels[i], 1);
        }
        return Trace(surface, transparent, isShadow, rgb, r.Options, coverage ?? CoverageMap.Pure(surface.Pixels, r.Width, r.Height, transparent), r.Scale)
            .Scaled(1.0 / r.Scale);
    }

    /// <summary>The ink's strokes (<see cref="InkLines"/>), as fills in game pixels to draw over <see cref="TraceFills"/>'.</summary>
    public static SvgCel Strokes(Reading r, bool[] ink, Func<byte, uint> rgb) => Strokes(r, FindStrokes(r, ink), rgb);

    /// <summary><paramref name="strokes"/> (in the reading's pixels) as fills in game pixels.</summary>
    public static SvgCel Strokes(Reading r, IReadOnlyList<InkLines.Stroke> strokes, Func<byte, uint> rgb) =>
        new SvgCel(0, 0, r.Width, r.Height, InkLines.Fills(strokes, rgb)).Scaled(1.0 / r.Scale);

    /// <summary>
    /// <paramref name="argb"/> (<paramref name="w"/>×<paramref name="h"/>) at <paramref name="k"/> times the size, each pixel
    /// blended from the four nearest (bilinear, colours weighted by how opaque they are), so a soft edge stays soft.
    /// </summary>
    public static uint[] Upsample(uint[] argb, int w, int h, int k)
    {
        int W = w * k, H = h * k;
        var o = new uint[W * H];
        for (int y = 0; y < H; y++)
        {
            double fy = (y + 0.5) / k - 0.5; int y0 = Math.Clamp((int)Math.Floor(fy), 0, h - 1), y1 = Math.Min(y0 + 1, h - 1); double ty = Math.Clamp(fy - y0, 0, 1);
            for (int x = 0; x < W; x++)
            {
                double fx = (x + 0.5) / k - 0.5; int x0 = Math.Clamp((int)Math.Floor(fx), 0, w - 1), x1 = Math.Min(x0 + 1, w - 1); double tx = Math.Clamp(fx - x0, 0, 1);
                double A = 0, R = 0, G = 0, B = 0;
                void Add(uint c, double wt) { double a = (c >> 24) / 255.0 * wt; A += a; R += (c >> 16 & 0xFF) * a; G += (c >> 8 & 0xFF) * a; B += (c & 0xFF) * a; }
                Add(argb[y0 * w + x0], (1 - tx) * (1 - ty)); Add(argb[y0 * w + x1], tx * (1 - ty)); Add(argb[y1 * w + x0], (1 - tx) * ty); Add(argb[y1 * w + x1], tx * ty);
                if (A <= 0) continue;
                o[y * W + x] = (uint)Math.Round(A * 255) << 24 | (uint)Math.Round(R / A) << 16 | (uint)Math.Round(G / A) << 8 | (uint)Math.Round(B / A);
            }
        }
        return o;
    }

    /// <summary>
    /// Each patch (4-joined) of one value of at most <paramref name="area"/> pixels, whatever its value (the outside and
    /// shadow too, unlike <see cref="Merge"/>), takes the value most of the pixels around it have, until none is left (four
    /// passes at most). A picture read back from an upscaler (<see cref="Quantize"/>) has these where it blended or added
    /// grain: a spot of shadow in a flat colour, a hole in a shadow. <paramref name="area"/> under 1 leaves it as it is.
    /// </summary>
    public static byte[] Despeckle(byte[] source, int w, int h, int area)
    {
        if (area < 1) return source;
        var pixels = (byte[])source.Clone();
        var seen = new bool[w * h];
        var members = new List<int>();
        var stack = new Stack<int>();
        var around = new Dictionary<byte, int>();
        for (int pass = 0; pass < 4; pass++)
        {
            Array.Clear(seen);
            bool changed = false;
            for (int start = 0; start < pixels.Length; start++)
            {
                if (seen[start]) continue;
                byte v = pixels[start];
                members.Clear();
                seen[start] = true;
                stack.Push(start);
                while (stack.Count > 0)
                {
                    int i = stack.Pop();
                    members.Add(i);
                    int x = i % w, y = i / w;
                    void Visit(int j)
                    {
                        if (seen[j] || pixels[j] != v) return;
                        seen[j] = true;
                        stack.Push(j);
                    }
                    if (x > 0) Visit(i - 1);
                    if (x + 1 < w) Visit(i + 1);
                    if (y > 0) Visit(i - w);
                    if (y + 1 < h) Visit(i + w);
                }
                if (members.Count > area) continue;
                around.Clear();
                foreach (int i in members)
                {
                    int x = i % w, y = i / w;
                    void Count(int j)
                    {
                        if (pixels[j] != v) around[pixels[j]] = around.GetValueOrDefault(pixels[j]) + 1;
                    }
                    if (x > 0) Count(i - 1);
                    if (x + 1 < w) Count(i + 1);
                    if (y > 0) Count(i - w);
                    if (y + 1 < h) Count(i + w);
                }
                if (around.Count == 0) continue;
                byte best = around.MaxBy(kv => (kv.Value, -kv.Key)).Key;
                foreach (int i in members) pixels[i] = best;
                changed = true;
            }
            if (!changed) break;
        }
        return pixels;
    }

    /// <summary>
    /// <paramref name="argb"/> read back into <paramref name="game"/>'s own colours: see-through where under half opaque, the
    /// cel's shadow colour where dark and part see-through (a fifth to four fifths opaque, as an export's 40% black is) when
    /// the cel has one; else one of the colours the game cel has within a pixel of that spot (its 3×3 game pixels), and of
    /// those the one the pixel is mostly made of: each pixel is read as a mix of two of them (or one alone), the pair it lies
    /// nearest (3:4:2 weighted RGB), and takes whichever of the two is over half. An upscaler's soft edge between a dark line
    /// and skin is part line and part skin, so it comes back as one or the other with the edge where the picture has it half
    /// way, rather than as an in-between colour of the cel's (the hand-painted ramps), which would break a thin line into
    /// pieces. Where the game cel has no colour near (an upscaler's overshoot), the nearest of all the cel's colours.
    /// </summary>
    public static IndexedSurface Quantize(uint[] argb, int width, int height, IndexedSurface game, byte transparent,
                                          Func<byte, bool> isShadow, Func<byte, uint> rgb) =>
        Quantize(argb, width, height, game, transparent, isShadow, rgb, out _);

    /// <summary><see cref="Quantize(uint[], int, int, IndexedSurface, byte, Func{byte, bool}, Func{byte, uint})"/>, and each pixel's reading as a blend (<paramref name="coverage"/>).</summary>
    public static IndexedSurface Quantize(uint[] argb, int width, int height, IndexedSurface game, byte transparent,
                                          Func<byte, bool> isShadow, Func<byte, uint> rgb, out CoverageMap coverage)
    {
        int gw = game.Width, gh = game.Height;
        var colours = new SortedSet<byte>();
        int shadow = -1;
        for (int y = 0; y < gh; y++)
            for (int x = 0; x < gw; x++)
            {
                byte v = game.Pixels[y * game.Pitch + x];
                if (v == transparent) continue;
                if (isShadow(v)) { if (shadow < 0) shadow = v; }
                else colours.Add(v);
            }
        var all = colours.ToArray();
        // Each game pixel's colours within a pixel, as an index into the sets seen (shared, so mixes are remembered by set).
        var sets = new List<byte[]>();
        var setIds = new Dictionary<string, int>();
        var setOf = new int[gw * gh];
        var near = new SortedSet<byte>();
        for (int y = 0; y < gh; y++)
            for (int x = 0; x < gw; x++)
            {
                near.Clear();
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= gw || ny >= gh) continue;
                        byte v = game.Pixels[ny * game.Pitch + nx];
                        if (v != transparent && !isShadow(v)) near.Add(v);
                    }
                string key = string.Join(",", near);
                if (!setIds.TryGetValue(key, out int id))
                {
                    setIds[key] = id = sets.Count;
                    sets.Add([.. near]);
                }
                setOf[y * gw + x] = id;
            }
        int allId = sets.Count;
        sets.Add(all);
        var rgbOf = new uint[256];
        foreach (byte v in all) rgbOf[v] = rgb(v);
        var read = new Dictionary<long, (byte V, byte Other, double Share)>();
        int sx = Math.Max(1, width / Math.Max(1, gw)), sy = Math.Max(1, height / Math.Max(1, gh));
        var pixels = new byte[width * height];
        var map = coverage = CoverageMap.Pure(pixels, width, height, transparent);
        for (int i = 0; i < pixels.Length; i++)
        {
            uint c = argb[i], a = c >> 24;
            int r = (int)(c >> 16) & 0xFF, g = (int)(c >> 8) & 0xFF, b = (int)c & 0xFF;
            bool dark = r < 48 && g < 48 && b < 48;
            if (shadow >= 0 && dark && a is >= 51 and < 204) { pixels[i] = (byte)shadow; map.Set(i, (byte)shadow, (byte)shadow, 1); continue; }
            if (a < 128 || all.Length == 0) { pixels[i] = transparent; map.Set(i, transparent, transparent, 1); continue; }
            int gx = i % width / sx, gy = i / width / sy;
            int set = gx < gw && gy < gh ? setOf[gy * gw + gx] : allId;
            if (sets[set].Length == 0) set = allId;
            long memo = (long)set << 24 | (c & 0xFFFFFF);
            if (!read.TryGetValue(memo, out var v)) read[memo] = v = Unmix(r, g, b, sets[set], rgbOf);
            pixels[i] = v.V;
            map.Set(i, v.V, v.Other, v.Share);
        }
        return new IndexedSurface { Width = width, Height = height, Pitch = width, Pixels = pixels, TransparentIndex = transparent };
    }

    /// <summary>
    /// The colour of <paramref name="candidates"/> an RGB pixel is mostly made of: of each colour alone and each pair mixed in
    /// any amount, the one it lies nearest (3:4:2 weighted), and of a pair the one over half. A cel's hand-painted ramps lie
    /// nearly on the line from its outline colour to its fill, so a blend of those two is about as near a mix of the outline
    /// and a ramp colour: of the readings about as near as the nearest (<see cref="MixSlack"/>), the widest pair is taken,
    /// unless the pixel is near its middle. A pixel that is one of the colours, give or take <see cref="MixSlack"/>, stays it.
    /// </summary>
    private static (byte V, byte Other, double Share) Unmix(int r, int g, int b, byte[] candidates, uint[] rgbOf)
    {
        if (candidates.Length == 1) return (candidates[0], candidates[0], 1);
        Span<(double D, double Len, double T, byte V, byte O)> readings = stackalloc (double, double, double, byte, byte)[candidates.Length * (candidates.Length + 1) / 2];
        int n = 0;
        double best = double.MaxValue;
        foreach (byte v in candidates)
        {
            uint p = rgbOf[v];
            double dr = r - (int)(p >> 16 & 0xFF), dg = g - (int)(p >> 8 & 0xFF), db = b - (int)(p & 0xFF);
            double d = 3 * dr * dr + 4 * dg * dg + 2 * db * db;
            readings[n++] = (d, 0, 0, v, v);
            best = Math.Min(best, d);
        }
        for (int i = 0; i < candidates.Length; i++)
        {
            uint pa = rgbOf[candidates[i]];
            int ar = (int)(pa >> 16 & 0xFF), ag = (int)(pa >> 8 & 0xFF), ab = (int)(pa & 0xFF);
            for (int j = i + 1; j < candidates.Length; j++)
            {
                uint pb = rgbOf[candidates[j]];
                double er = (int)(pb >> 16 & 0xFF) - ar, eg = (int)(pb >> 8 & 0xFF) - ag, eb = (int)(pb & 0xFF) - ab;
                double len = 3 * er * er + 4 * eg * eg + 2 * eb * eb;
                if (len == 0) continue;
                double t = Math.Clamp((3 * (r - ar) * er + 4 * (g - ag) * eg + 2 * (b - ab) * eb) / len, 0, 1);
                double dr = r - (ar + t * er), dg = g - (ag + t * eg), db = b - (ab + t * eb);
                double d = 3 * dr * dr + 4 * dg * dg + 2 * db * db;
                readings[n++] = (d, len, t, t < 0.5 ? candidates[i] : candidates[j], t < 0.5 ? candidates[j] : candidates[i]);
                best = Math.Min(best, d);
            }
        }
        // A pixel that is one of the colours (about) is that colour. Else the nearest reading; then, among those about as
        // near, the widest pair whose pixel isn't near its middle.
        (double D, double Len, double T, byte V, byte O) chosen = (double.MaxValue, 0, 0, candidates[0], candidates[0]);
        for (int k = 0; k < candidates.Length; k++)
            if (readings[k].D < chosen.D) chosen = readings[k];
        if (chosen.D <= MixSlack) return (chosen.V, chosen.V, 1);
        for (int k = candidates.Length; k < n; k++)
            if (readings[k].D < chosen.D) chosen = readings[k];
        for (int k = 0; k < n; k++)
        {
            var x = readings[k];
            if (x.D <= best + MixSlack && x.Len > chosen.Len && Math.Abs(x.T - 0.5) >= 0.15) chosen = x;
        }
        // A pair's share of the colour it's mostly (t runs from the first colour to the second).
        return chosen.Len == 0 ? (chosen.V, chosen.V, 1) : (chosen.V, chosen.O, chosen.T < 0.5 ? 1 - chosen.T : chosen.T);
    }

    /// <summary>How much farther (3:4:2 weighted squared RGB, about 4 levels a channel) a wider mix may be than the nearest reading and still be taken.</summary>
    private const double MixSlack = 150;

    /// <summary>How far (in the traced pixels) a boundary point may move to where its two sides cover equally.</summary>
    private const double ContourReach = 0.75;

    /// <summary>
    /// <see cref="Options.Contour"/>: each boundary point but its ends and fixed points (where three colours meet, shared
    /// with other boundaries) moved across the boundary to where its two sides' coverage is equal, the nearest such place
    /// within <see cref="ContourReach"/>; left where there's none.
    /// </summary>
    private static List<PixelTracer.Boundary> Displace(List<PixelTracer.Boundary> boundaries, CoverageMap map, byte transparent)
    {
        byte Value(uint c) => c >> 24 == 0 ? transparent : (byte)(c & 0xFF);
        static (long, long) Key((double X, double Y) p) => ((long)Math.Round(p.X * 64), (long)Math.Round(p.Y * 64));
        const int Steps = 6;
        var work = new List<(PixelTracer.Boundary B, List<(double X, double Y)> P, List<bool> Fixed, (double X, double Y)[] Q)>();
        // A fixed point (where three colours meet, shared by the boundaries there) moves by the average its neighbours do.
        var shifts = new Dictionary<(long, long), (double X, double Y, int N)>();
        foreach (var b in boundaries)
        {
            byte left = Value(b.Left), right = Value(b.Right);
            // Points every half pixel at least, so a long straight run has points to move.
            var (p, fixedAt) = Subdivided(b, 0.5);
            int n = p.Count;
            var q = p.ToArray();
            work.Add((b, p, fixedAt, q));
            if (left == right) continue;
            bool Pinned(int k) => fixedAt[k] || !b.Closed && (k == 0 || k == n - 1);
            for (int k = 0; k < n; k++)
            {
                if (Pinned(k)) continue;
                var a = p[b.Closed ? (k - 1 + n) % n : k - 1];
                var c = p[b.Closed ? (k + 1) % n : k + 1];
                double tx = c.X - a.X, ty = c.Y - a.Y, len = Math.Sqrt(tx * tx + ty * ty);
                if (len < 1e-9) continue;
                double nx = -ty / len, ny = tx / len;
                var at = p[k];
                if (map.BlendsOnly && !map.IsBlendNear(at.X, at.Y)) continue;
                double G(double s) => map.At(left, at.X + s * nx, at.Y + s * ny) - map.At(right, at.X + s * nx, at.Y + s * ny);
                // The crossing nearest the point, outward both ways.
                double g0 = G(0), found = double.NaN;
                if (Math.Abs(g0) < 1e-9) continue;
                // Neither side's colour is here (the picture put this edge where the map has others): nothing to go by.
                if (map.At(left, at.X, at.Y) + map.At(right, at.X, at.Y) < 0.25) continue;
                double reach = ContourReach * map.Scale;
                for (int step = 1; step <= Steps && double.IsNaN(found); step++)
                    foreach (int sign in (int[])[1, -1])
                    {
                        double s0 = sign * (step - 1) * reach / Steps, s1 = sign * step * reach / Steps;
                        double g1 = G(s1), ga = step == 1 ? g0 : G(s0);
                        if (ga == 0 || Math.Sign(ga) == Math.Sign(g1)) continue;
                        double s = s0 + (s1 - s0) * ga / (ga - g1);
                        if (double.IsNaN(found) || Math.Abs(s) < Math.Abs(found)) found = s;
                    }
                if (!double.IsNaN(found)) q[k] = (at.X + found * nx, at.Y + found * ny);
            }
            // Under a picture only blends move points, so the shifts taper along the edge (a Gaussian over a game pixel)
            // rather than stepping between a moved point and the next one left alone.
            if (map.BlendsOnly) Taper(p, q, b.Closed, Pinned, map.Scale);
            for (int k = 0; k < n; k++)
            {
                if (!Pinned(k)) continue;
                foreach (int j in (int[])[k - 1, k + 1])
                {
                    int jj = b.Closed ? (j + n) % n : j;
                    if (jj < 0 || jj >= n || Pinned(jj) || q[jj] == p[jj]) continue;
                    var key = Key(p[k]);
                    var (sx, sy, cnt) = shifts.GetValueOrDefault(key);
                    shifts[key] = (sx + q[jj].X - p[jj].X, sy + q[jj].Y - p[jj].Y, cnt + 1);
                }
            }
        }
        var moved = new List<PixelTracer.Boundary>(boundaries.Count);
        foreach (var (b, p, fixedAt, q) in work)
        {
            for (int k = 0; k < p.Count; k++)
                if (shifts.TryGetValue(Key(p[k]), out var sh) && sh.N > 0 && (fixedAt[k] || !b.Closed && (k == 0 || k == p.Count - 1)))
                    q[k] = (p[k].X + sh.X / sh.N, p[k].Y + sh.Y / sh.N);
            moved.Add(b with { Points = q, Fixed = fixedAt });
        }
        return moved;
    }

    /// <summary>The shifts from <paramref name="p"/> to <paramref name="q"/> blurred along the boundary (σ <paramref name="scale"/>/2 pixels, points half a pixel apart), its pinned points unmoved.</summary>
    private static void Taper(List<(double X, double Y)> p, (double X, double Y)[] q, bool closed, Func<int, bool> pinned, double scale)
    {
        int n = p.Count;
        double sigma = Math.Max(1, scale);
        int r = (int)Math.Ceiling(2.5 * sigma);
        var weights = new double[r + 1];
        for (int j = 0; j <= r; j++) weights[j] = Math.Exp(-j * j / (2 * sigma * sigma));
        var dx = new double[n];
        var dy = new double[n];
        for (int k = 0; k < n; k++) (dx[k], dy[k]) = (q[k].X - p[k].X, q[k].Y - p[k].Y);
        for (int k = 0; k < n; k++)
        {
            if (pinned(k)) continue;
            double sx = 0, sy = 0, sw = 0;
            for (int j = -r; j <= r; j++)
            {
                int i = k + j;
                if (closed) i = ((i % n) + n) % n;
                else if (i < 0 || i >= n) continue;
                double wgt = weights[Math.Abs(j)];
                (sx, sy, sw) = (sx + wgt * dx[i], sy + wgt * dy[i], sw + wgt);
            }
            q[k] = (p[k].X + sx / sw, p[k].Y + sy / sw);
        }
    }

    /// <summary>
    /// <see cref="Options.DetailSize"/>: for each boundary, the share of the smoothing it gets: 1 where the shapes either
    /// side are each at least <paramref name="size"/> pixels long (the longer side of what they cover, 8-joined pixels of
    /// one value), less in proportion where one is shorter, down to <paramref name="keep"/>.
    /// </summary>
    private static double[] DetailFactors(List<PixelTracer.Boundary> boundaries, byte[] pixels, int w, int h, byte empty, double size, double keep)
    {
        // Each shape's length: its pixels' bounding box's longer side.
        var label = new int[pixels.Length];
        Array.Fill(label, -1);
        var extent = new List<int>();
        var queue = new Queue<int>();
        for (int start = 0; start < pixels.Length; start++)
        {
            if (label[start] >= 0 || pixels[start] == empty) continue;
            int id = extent.Count, x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
            label[start] = id;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int i = queue.Dequeue(), x = i % w, y = i / w;
                (x0, y0, x1, y1) = (Math.Min(x0, x), Math.Min(y0, y), Math.Max(x1, x), Math.Max(y1, y));
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        int j = ny * w + nx;
                        if (label[j] < 0 && pixels[j] == pixels[start]) { label[j] = id; queue.Enqueue(j); }
                    }
            }
            extent.Add(Math.Max(x1 - x0, y1 - y0) + 1);
        }
        var factors = new double[boundaries.Count];
        for (int k = 0; k < boundaries.Count; k++)
        {
            var b = boundaries[k];
            // The shapes either side, from the pixels beside its steps.
            int shortest = int.MaxValue;
            var p = b.Points;
            int steps = b.Closed ? p.Count : p.Count - 1;
            for (int i = 0; i < steps; i++)
            {
                var (ax, ay) = p[i];
                var (bx, by) = p[(i + 1) % p.Count];
                double dx = bx - ax, dy = by - ay, len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-9) continue;
                double mx = (ax + bx) / 2, my = (ay + by) / 2, nx = -dy / len * 0.25, ny = dx / len * 0.25;
                foreach (int side in (int[])[1, -1])
                {
                    int x = (int)Math.Floor(mx + side * nx), y = (int)Math.Floor(my + side * ny);
                    if (x < 0 || y < 0 || x >= w || y >= h || label[y * w + x] < 0) continue;
                    shortest = Math.Min(shortest, extent[label[y * w + x]]);
                }
            }
            factors[k] = shortest == int.MaxValue ? 1 : Math.Clamp(shortest / size, keep, 1);
        }
        return factors;
    }

    /// <summary>
    /// <see cref="Options.Smooth"/>: each boundary's points (every half pixel) blurred along it (a Gaussian as wide as
    /// <paramref name="reach"/> pixels), so a staircase becomes the line through it; its ends and where three colours meet stay
    /// put (the line is mirrored about them, so it runs on smoothly into them). Tight curves shrink a little (under
    /// reach²/2r for a curve of radius r).
    /// </summary>
    private static List<PixelTracer.Boundary> SmoothBoundaries(List<PixelTracer.Boundary> boundaries, Func<int, double> reachOf)
    {
        const double Spacing = 0.5;
        var smoothed = new List<PixelTracer.Boundary>(boundaries.Count);
        for (int index = 0; index < boundaries.Count; index++)
        {
            var b = boundaries[index];
            double sigma = Math.Max(1e-3, reachOf(index) / Spacing);
            int radius = (int)Math.Ceiling(3 * sigma);
            var weights = new double[radius + 1];
            for (int j = 0; j <= radius; j++) weights[j] = Math.Exp(-j * j / (2 * sigma * sigma));
            var (p, fixedAt) = Subdivided(b, Spacing);
            int n = p.Count;
            if (n < 3) { smoothed.Add(b); continue; }
            var pins = new List<int>();
            for (int k = 0; k < n; k++) if (fixedAt[k] || !b.Closed && (k == 0 || k == n - 1)) pins.Add(k);
            var result = p.ToArray();
            if (pins.Count == 0)
            {
                // A loop with nothing pinned: round and round.
                for (int k = 0; k < n; k++)
                {
                    double sx = 0, sy = 0, sw = 0;
                    for (int j = -Math.Min(radius, n / 2); j <= Math.Min(radius, n / 2); j++)
                    {
                        var q = p[((k + j) % n + n) % n];
                        double wt = weights[Math.Abs(j)];
                        (sx, sy, sw) = (sx + wt * q.X, sy + wt * q.Y, sw + wt);
                    }
                    result[k] = (sx / sw, sy / sw);
                }
            }
            else
            {
                // Each run from one pinned point to the next (round the end of a loop), mirrored about its ends.
                for (int r = 0; r < pins.Count; r++)
                {
                    int from = pins[r], to = r + 1 < pins.Count ? pins[r + 1] : b.Closed ? pins[0] + n : -1;
                    if (to < 0) break;
                    int m = to - from;
                    (double X, double Y) At(int i) => p[(from + i) % n];
                    (double X, double Y) Mirrored(int i)
                    {
                        if (i < 0) { var e = At(0); var q = At(Math.Min(-i, m)); return (2 * e.X - q.X, 2 * e.Y - q.Y); }
                        if (i > m) { var e = At(m); var q = At(Math.Max(2 * m - i, 0)); return (2 * e.X - q.X, 2 * e.Y - q.Y); }
                        return At(i);
                    }
                    for (int i = 1; i < m; i++)
                    {
                        double sx = 0, sy = 0, sw = 0;
                        for (int j = -radius; j <= radius; j++)
                        {
                            var q = Mirrored(i + j);
                            double wt = weights[Math.Abs(j)];
                            (sx, sy, sw) = (sx + wt * q.X, sy + wt * q.Y, sw + wt);
                        }
                        result[(from + i) % n] = (sx / sw, sy / sw);
                    }
                }
            }
            smoothed.Add(b with { Points = result, Fixed = fixedAt });
        }
        return smoothed;
    }

    /// <summary>A boundary's points with more put in along each side so none is longer than <paramref name="most"/>; the new ones aren't fixed.</summary>
    private static (List<(double X, double Y)> Points, List<bool> Fixed) Subdivided(PixelTracer.Boundary b, double most)
    {
        var p = b.Points;
        int n = p.Count, sides = b.Closed ? n : n - 1;
        var points = new List<(double X, double Y)>(n * 2);
        var fixedAt = new List<bool>(n * 2);
        for (int k = 0; k < n; k++)
        {
            points.Add(p[k]);
            fixedAt.Add(b.Fixed[k]);
            if (k >= sides) continue;
            var c = p[(k + 1) % n];
            double len = Math.Sqrt((c.X - p[k].X) * (c.X - p[k].X) + (c.Y - p[k].Y) * (c.Y - p[k].Y));
            int pieces = (int)Math.Ceiling(len / most - 1e-9);
            for (int j = 1; j < pieces; j++)
            {
                double t = (double)j / pieces;
                points.Add((p[k].X + t * (c.X - p[k].X), p[k].Y + t * (c.Y - p[k].Y)));
                fixedAt.Add(false);
            }
        }
        return (points, fixedAt);
    }

    /// <summary>The boundaries between the values of <paramref name="pixels"/> (<paramref name="empty"/> as the outside).</summary>
    private static List<PixelTracer.Boundary> Boundaries(byte[] pixels, int w, int h, byte empty)
    {
        var argb = new uint[w * h];
        for (int i = 0; i < argb.Length; i++)
            if (pixels[i] != empty) argb[i] = 0xFF000000u | pixels[i];
        return PixelTracer.Boundaries(argb, w, h);
    }

    /// <summary>
    /// <see cref="Options.Merge"/>: each patch (4-joined) of a colour <paramref name="colour"/> takes, of at most
    /// <paramref name="area"/> pixels, recoloured to the colour nearest its own (by <paramref name="rgb"/>) among the bigger
    /// patches beside it, until nothing changes. A dark antialiasing pixel joins the outline's piece beside it rather than the
    /// big flat colour, and the pieces grow into whole outlines over the passes.
    /// </summary>
    public static byte[] Merge(byte[] source, int w, int h, Func<byte, bool> colour, Func<byte, uint> rgb, int area)
    {
        var pixels = (byte[])source.Clone();
        var label = new int[w * h];
        var size = new List<int>();
        var queue = new Queue<int>();
        static int Distance(uint a, uint b)
        {
            int dr = (int)((a >> 16) & 0xFF) - (int)((b >> 16) & 0xFF), dg = (int)((a >> 8) & 0xFF) - (int)((b >> 8) & 0xFF), db = (int)(a & 0xFF) - (int)(b & 0xFF);
            return 3 * dr * dr + 4 * dg * dg + 2 * db * db;
        }
        for (int pass = 0; pass < 16; pass++)
        {
            // Label the patches.
            Array.Fill(label, -1);
            size.Clear();
            var members = new List<List<int>>();
            for (int start = 0; start < pixels.Length; start++)
            {
                if (label[start] >= 0 || !colour(pixels[start])) continue;
                int id = size.Count;
                var list = new List<int>();
                label[start] = id;
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    int p = queue.Dequeue();
                    list.Add(p);
                    int x = p % w, y = p / w;
                    foreach (int q in new[] { x > 0 ? p - 1 : -1, x < w - 1 ? p + 1 : -1, y > 0 ? p - w : -1, y < h - 1 ? p + w : -1 })
                        if (q >= 0 && label[q] < 0 && pixels[q] == pixels[p]) { label[q] = id; queue.Enqueue(q); }
                }
                size.Add(list.Count);
                members.Add(list);
            }
            bool changed = false;
            var recolour = new Dictionary<int, byte>();
            for (int id = 0; id < members.Count; id++)
            {
                if (size[id] > area) continue;
                byte own = pixels[members[id][0]];
                int best = -1, bestDistance = int.MaxValue;
                foreach (int p in members[id])
                {
                    int x = p % w, y = p / w;
                    foreach (int q in new[] { x > 0 ? p - 1 : -1, x < w - 1 ? p + 1 : -1, y > 0 ? p - w : -1, y < h - 1 ? p + w : -1 })
                    {
                        if (q < 0 || label[q] < 0 || label[q] == id) continue;
                        // Only into a bigger patch (one the same size with a lower number), so two never swap; the nearest colour.
                        int other = label[q];
                        if (size[other] < size[id] || (size[other] == size[id] && other > id)) continue;
                        int d = Distance(rgb(own), rgb(pixels[q]));
                        if (d < bestDistance) (best, bestDistance) = (q, d);
                    }
                }
                if (best < 0) continue;
                recolour[id] = pixels[best];
            }
            foreach (var (id, to) in recolour)
                foreach (int p in members[id])
                    if (pixels[p] != to) { pixels[p] = to; changed = true; }
            if (!changed) break;
        }
        return pixels;
    }

    /// <summary>
    /// <see cref="Options.Clip"/>'s colours: <paramref name="pixels"/> with each see-through pixel beside a colour
    /// <paramref name="colour"/> takes (left, above, right, below: the first) given that colour, a ring at a time, so the
    /// edge's colours run straight on out (taking the most common colour round a pixel made specks of lone pixels).
    /// </summary>
    private static byte[] Grow(byte[] source, int w, int h, byte transparent, Func<byte, bool> colour, int rings)
    {
        var pixels = (byte[])source.Clone();
        for (int ring = 0; ring < rings; ring++)
        {
            var next = (byte[])pixels.Clone();
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int p = y * w + x;
                    if (pixels[p] != transparent) continue;
                    foreach (int q in new[] { x > 0 ? p - 1 : -1, y > 0 ? p - w : -1, x < w - 1 ? p + 1 : -1, y < h - 1 ? p + w : -1 })
                        if (q >= 0 && colour(pixels[q])) { next[p] = pixels[q]; break; }
                }
            pixels = next;
        }
        return pixels;
    }

    private static double Length(IReadOnlyList<(double X, double Y)> p, bool closed)
    {
        double total = 0;
        int n = closed ? p.Count : p.Count - 1;
        for (int i = 0; i < n; i++)
        {
            var (X, Y) = p[i];
            var b = p[(i + 1) % p.Count];
            total += Math.Sqrt((b.X - X) * (b.X - X) + (b.Y - Y) * (b.Y - Y));
        }
        return total;
    }

    private readonly record struct Run((double X, double Y)[] Points, bool[] Fixed, bool Closed);

    /// <summary>
    /// The shape of the colours <paramref name="inside"/> takes, as closed outlines: the boundaries with it on one side
    /// only, each turned so it's on their left, joined end to start.
    /// </summary>
    private static List<SvgCel.Segment> Shape(List<PixelTracer.Boundary> boundaries, Func<uint, bool> inside, double tolerance, Cleaner clean = null)
    {
        // Each boundary as curves, turned so the shape is on its left: where it starts and ends, and its pieces.
        var loops = new List<List<Curved>>();
        var open = new List<Curved>();
        foreach (var b in boundaries)
        {
            bool l = inside(b.Left), r = inside(b.Right);
            if (l == r) continue;
            Curved curved;
            if (clean != null)
            {
                curved = clean.Of(b);
                if (!l) curved = curved.Reversed();
            }
            else
            {
                var points = b.Points.ToArray();
                // Only where three colours meet stays put: the tracer's sharp corners (for icons' boxes) would pin a character's
                // pixel steps, and the fitted corners decide for themselves whether they're sharp (Curve).
                var fixedAt = new bool[points.Length];
                if (!b.Closed) fixedAt[0] = fixedAt[^1] = true;
                if (!l)
                {
                    Array.Reverse(points);
                    Array.Reverse(fixedAt);
                }
                var run = Fit(new Run(points, fixedAt, b.Closed), tolerance);
                var (start, pieces) = Curve(run);
                curved = new Curved(start, run.Points[^1], pieces);
            }
            if (b.Closed) loops.Add([curved]);
            else open.Add(curved);
        }
        // Join the open ones end to start (any pairing at a meeting point makes the same filled shape).
        static (long, long) Key((double X, double Y) p) => ((long)Math.Round(p.X * 64), (long)Math.Round(p.Y * 64));
        var starting = new Dictionary<(long, long), List<int>>();
        for (int i = 0; i < open.Count; i++)
        {
            var key = Key(open[i].Start);
            if (!starting.TryGetValue(key, out var list)) starting[key] = list = [];
            list.Add(i);
        }
        var taken = new bool[open.Count];
        for (int i = 0; i < open.Count; i++)
        {
            if (taken[i]) continue;
            var loop = new List<Curved>();
            var startKey = Key(open[i].Start);
            int at = i;
            while (at >= 0 && !taken[at])
            {
                taken[at] = true;
                loop.Add(open[at]);
                var end = Key(open[at].End);
                if (end == startKey) break;
                at = starting.TryGetValue(end, out var next) ? next.FirstOrDefault(n => !taken[n], -1) : -1;
            }
            loops.Add(loop);
        }

        var path = new List<SvgCel.Segment>();
        foreach (var loop in loops)
        {
            var pieces = new List<SvgCel.Segment>();
            foreach (var c in loop) pieces.AddRange(c.Pieces);
            if (pieces.Count == 0) continue;
            var s = loop[0].Start;
            path.Add(new SvgCel.Segment(SvgCel.Op.Move, s.X, s.Y));
            path.AddRange(Straighten(s, pieces));
            path.Add(new SvgCel.Segment(SvgCel.Op.Close));
        }
        return path;
    }

    /// <summary>A boundary as curves: where it starts and ends, and its pieces (lines and cubics, each from where the last ends).</summary>
    private sealed record Curved((double X, double Y) Start, (double X, double Y) End, List<SvgCel.Segment> Pieces)
    {
        /// <summary>The same curves run the other way.</summary>
        public Curved Reversed()
        {
            var ends = new List<(double X, double Y)> { Start };
            foreach (var p in Pieces) ends.Add(EndOf(p));
            var back = new List<SvgCel.Segment>(Pieces.Count);
            for (int i = Pieces.Count - 1; i >= 0; i--)
            {
                var p = Pieces[i];
                var to = ends[i];
                back.Add(p.Op switch
                {
                    SvgCel.Op.Cubic => new SvgCel.Segment(SvgCel.Op.Cubic, p.X2, p.Y2, p.X1, p.Y1, to.X, to.Y),
                    SvgCel.Op.Quad => new SvgCel.Segment(SvgCel.Op.Quad, p.X1, p.Y1, to.X, to.Y),
                    _ => new SvgCel.Segment(SvgCel.Op.Line, to.X, to.Y),
                });
            }
            return new Curved(End, Start, back);
        }

        private static (double X, double Y) EndOf(SvgCel.Segment s) => s.Op switch
        {
            SvgCel.Op.Cubic => (s.X3, s.Y3),
            SvgCel.Op.Quad => (s.X2, s.Y2),
            _ => (s.X1, s.Y1),
        };
    }

    /// <summary>
    /// <see cref="Options.CleanUp"/>: boundaries read for their lines and curves (<see cref="CurveFit"/>) within
    /// <c>tolerance</c> traced pixels, corners turning over <c>cornerAngle</c> degrees across <c>window</c> pixels; each
    /// fitted once, in the direction it runs, however many shapes share it.
    /// </summary>
    private sealed class Cleaner(double tolerance, double cornerAngle, double window, Func<PixelTracer.Boundary, double> share)
    {
        private readonly Dictionary<PixelTracer.Boundary, Curved> _done = new(ReferenceEqualityComparer.Instance);

        public Curved Of(PixelTracer.Boundary b)
        {
            if (_done.TryGetValue(b, out var c)) return c;
            // A small shape's edge: a tighter fit, and its corners read over a shorter stretch.
            double f = share(b);
            var (start, pieces) = CurveFit.Fit(b.Points, b.Closed, tolerance * f, cornerAngle, Math.Max(2, window * Math.Sqrt(f)));
            var end = b.Closed ? start : b.Points[^1];
            return _done[b] = new Curved(start, end, pieces);
        }
    }

    /// <summary>
    /// A boundary fitted with the fewest sides within <see cref="Tolerance"/> of its points, from fixed point to fixed point (a
    /// closed one with none from its sharpest turn), the least squared distance among equals.
    /// </summary>
    private static Run Fit(Run run, double tolerance)
    {
        var p = run.Points;
        int n = p.Length;
        if (n < 3) return run;
        // The order to fit in: an open boundary as it is; a closed one round from a fixed point, else its sharpest turn, to itself.
        int start = 0;
        if (run.Closed)
        {
            start = Array.IndexOf(run.Fixed, true);
            if (start < 0)
            {
                double best = -1;
                for (int i = 0; i < n; i++)
                {
                    var (X, Y) = p[(i - 1 + n) % n];
                    var b = p[i];
                    var c = p[(i + 1) % n];
                    double turn = Math.Abs((b.X - X) * (c.Y - b.Y) - (b.Y - Y) * (c.X - b.X));
                    if (turn > best) { best = turn; start = i; }
                }
            }
        }
        int m = run.Closed ? n + 1 : n;
        var at = new (double X, double Y)[m];
        var fixedAt = new bool[m];
        for (int k = 0; k < m; k++)
        {
            at[k] = p[(start + k) % n];
            fixedAt[k] = run.Fixed[(start + k) % n];
        }

        // The furthest each point's side can reach: no fixed point skipped, every point between within the tolerance.
        var reach = new int[m];
        for (int i = 0; i < m - 1; i++)
        {
            int j = i + 1;
            while (j + 1 < m && j + 1 - i <= MaxSpan && !fixedAt[j] && Fits(at, i, j + 1, tolerance)) j++;
            reach[i] = j;
        }
        // Fewest sides to each point, then the least squared distance.
        var count = new int[m];
        var cost = new double[m];
        var from = new int[m];
        Array.Fill(count, int.MaxValue);
        count[0] = 0;
        for (int i = 0; i < m - 1; i++)
        {
            if (count[i] == int.MaxValue) continue;
            for (int j = i + 1; j <= reach[i]; j++)
            {
                double c = cost[i] + Error(at, i, j);
                if (count[i] + 1 < count[j] || (count[i] + 1 == count[j] && c < cost[j]))
                {
                    count[j] = count[i] + 1;
                    cost[j] = c;
                    from[j] = i;
                }
            }
        }
        var chosen = new List<int>();
        for (int k = m - 1; k > 0; k = from[k]) chosen.Add(k);
        chosen.Add(0);
        chosen.Reverse();
        if (run.Closed) chosen.RemoveAt(chosen.Count - 1);
        if (chosen.Count < (run.Closed ? 3 : 2)) return run;

        var points = chosen.Select(k => at[k]).ToArray();
        var keep = chosen.Select(k => fixedAt[k]).ToArray();
        return new Run(points, keep, run.Closed);
    }

    /// <summary>Whether the side from point <paramref name="i"/> to <paramref name="j"/> passes within the tolerance of every point between, going forward.</summary>
    private static bool Fits((double X, double Y)[] p, int i, int j, double tolerance)
    {
        double dx = p[j].X - p[i].X, dy = p[j].Y - p[i].Y, len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9) return false;
        double ux = dx / len, uy = dy / len, last = 0;
        for (int k = i + 1; k < j; k++)
        {
            double rx = p[k].X - p[i].X, ry = p[k].Y - p[i].Y;
            if (Math.Abs(rx * uy - ry * ux) > tolerance) return false;
            // Along the side, the points mustn't turn back (a spike folded flat isn't a straight side).
            double along = rx * ux + ry * uy;
            if (along < last - tolerance || along > len + tolerance) return false;
            last = Math.Max(last, along);
        }
        return true;
    }

    /// <summary>The squared distances of the points between <paramref name="i"/> and <paramref name="j"/> from the side between them.</summary>
    private static double Error((double X, double Y)[] p, int i, int j)
    {
        double dx = p[j].X - p[i].X, dy = p[j].Y - p[i].Y, len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9) return 0;
        double e = 0;
        for (int k = i + 1; k < j; k++)
        {
            double d = ((p[k].X - p[i].X) * dy - (p[k].Y - p[i].Y) * dx) / len;
            e += d * d;
        }
        return e;
    }

    /// <summary>
    /// A fitted boundary as curves, after potrace: each corner of its polygon is rounded by a cubic from the middle of the side
    /// before it to the middle of the side after, its controls drawn toward the corner just enough for the curve to pass
    /// within <see cref="Reach"/> of it (at least <see cref="MinPull"/> of the way); a fixed corner, or one that would need
    /// more than the whole way, stays sharp (lines in and out). An open boundary runs from its first point to its last.
    /// Returns where it starts and its pieces.
    /// </summary>
    private static ((double X, double Y) Start, List<SvgCel.Segment> Pieces) Curve(Run run)
    {
        var p = run.Points;
        int n = p.Length;
        static (double X, double Y) Mid((double X, double Y) a, (double X, double Y) b) => ((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        var pieces = new List<SvgCel.Segment>();
        void Corner((double X, double Y) m1, (double X, double Y) v, (double X, double Y) m2, bool sharp)
        {
            // How far the corner stands off the line between the sides' middles.
            double cx = m2.X - m1.X, cy = m2.Y - m1.Y, chord = Math.Sqrt(cx * cx + cy * cy);
            double d = chord < 1e-9 ? 0 : Math.Abs((v.X - m1.X) * cy - (v.Y - m1.Y) * cx) / chord;
            // The cubic's middle is the chord's middle moved ¾·pull of the way to the corner.
            double pull = d <= Reach ? MinPull : (1 - Reach / d) / 0.75;
            if (sharp || pull > 1)
            {
                pieces.Add(new SvgCel.Segment(SvgCel.Op.Line, v.X, v.Y));
                pieces.Add(new SvgCel.Segment(SvgCel.Op.Line, m2.X, m2.Y));
                return;
            }
            pull = Math.Max(pull, MinPull);
            pieces.Add(new SvgCel.Segment(SvgCel.Op.Cubic,
                m1.X + pull * (v.X - m1.X), m1.Y + pull * (v.Y - m1.Y), m2.X + pull * (v.X - m2.X), m2.Y + pull * (v.Y - m2.Y), m2.X, m2.Y));
        }
        if (run.Closed)
        {
            for (int k = 0; k < n; k++)
                Corner(Mid(p[(k - 1 + n) % n], p[k]), p[k], Mid(p[k], p[(k + 1) % n]), run.Fixed[k]);
            return (Mid(p[n - 1], p[0]), pieces);
        }
        if (n == 2)
        {
            pieces.Add(new SvgCel.Segment(SvgCel.Op.Line, p[1].X, p[1].Y));
            return (p[0], pieces);
        }
        var (X, Y) = Mid(p[0], p[1]);
        pieces.Add(new SvgCel.Segment(SvgCel.Op.Line, X, Y));
        for (int k = 1; k < n - 1; k++) Corner(Mid(p[k - 1], p[k]), p[k], Mid(p[k], p[k + 1]), run.Fixed[k]);
        pieces.Add(new SvgCel.Segment(SvgCel.Op.Line, p[n - 1].X, p[n - 1].Y));
        return (p[0], pieces);
    }

    /// <summary>Where a segment ends.</summary>
    private static (double X, double Y) End(SvgCel.Segment s) => s.Op switch
    {
        SvgCel.Op.Quad => (s.X2, s.Y2),
        SvgCel.Op.Cubic => (s.X3, s.Y3),
        _ => (s.X1, s.Y1),
    };

    /// <summary>Lines running on in one direction joined into one, and pieces of no length dropped.</summary>
    private static List<SvgCel.Segment> Straighten((double X, double Y) start, List<SvgCel.Segment> pieces)
    {
        var result = new List<SvgCel.Segment>(pieces.Count);
        (double X, double Y) at = start, lineFrom = start;
        foreach (var p in pieces)
        {
            var end = End(p);
            if (Math.Abs(end.X - at.X) < 1e-9 && Math.Abs(end.Y - at.Y) < 1e-9) continue;
            if (p.Op == SvgCel.Op.Line && result.Count > 0 && result[^1].Op == SvgCel.Op.Line)
            {
                var last = result[^1];
                double c = (last.X1 - lineFrom.X) * (end.Y - lineFrom.Y) - (last.Y1 - lineFrom.Y) * (end.X - lineFrom.X);
                double d = (last.X1 - lineFrom.X) * (end.X - last.X1) + (last.Y1 - lineFrom.Y) * (end.Y - last.Y1);
                if (Math.Abs(c) < 1e-9 && d >= -1e-9)
                {
                    result[^1] = p;
                    at = end;
                    continue;
                }
            }
            if (p.Op == SvgCel.Op.Line) lineFrom = at;
            result.Add(p);
            at = end;
        }
        return result;
    }
}
