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
    /// </summary>
    /// <remarks>
    /// <paramref name="Tolerance"/> is how far a fitted side may pass from the boundary's points, in the traced picture's
    /// pixels (<see cref="CelTracer.Tolerance"/> by default): a looser one gives fewer, longer sides, and smooths over an
    /// upscaled picture's small steps (<see cref="TraceUpscaled"/>, where 0.5 is an eighth of a game pixel at 4×).
    /// </remarks>
    public sealed record Options(int Merge = 0, bool Clip = false, double Tolerance = CelTracer.Tolerance)
    {
        public override string ToString() =>
            (Merge > 0 && Clip ? $"merge {Merge} + clip" : Merge > 0 ? $"merge {Merge}" : Clip ? "clip" : "exact")
            + (Tolerance != CelTracer.Tolerance ? $", tolerance {Tolerance:0.##}" : "");
    }

    /// <summary>
    /// <paramref name="cel"/> (the costume's own indices, <paramref name="transparent"/> see-through) traced: the viewBox is
    /// the cel's pixels, each fill's class its costume colour. <paramref name="isShadow"/> says which colours are shadow
    /// (1–7 once resolved), <paramref name="rgb"/> the colour each is shown in when the file is viewed (0xRRGGBB), and
    /// <paramref name="options"/> how it's traced (exact by default).
    /// </summary>
    public static SvgCel Trace(IndexedSurface cel, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb, Options options = null)
    {
        options ??= new Options();
        int w = cel.Width, h = cel.Height;
        var pixels = new byte[w * h];
        for (int y = 0; y < h; y++) Array.Copy(cel.Pixels, y * cel.Pitch, pixels, y * w, w);
        bool Shadow(int i) => i >= 0 && isShadow((byte)i);
        bool Colour(byte v) => v != transparent && !isShadow(v);
        if (options.Merge > 0) pixels = Merge(pixels, w, h, Colour, rgb, options.Merge);

        var boundaries = Boundaries(pixels, w, h, transparent);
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
        void Add(List<PixelTracer.Boundary> from, int index, Func<int, bool> inside, IReadOnlyList<SvgCel.Segment> clip = null)
        {
            var path = Shape(from, c => inside(Of(c)), options.Tolerance);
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
            var silhouette = Shape(Boundaries(solid, w, h, 0), c => c != 0, options.Tolerance);
            fills.Add(new SvgCel.Fill(silhouette, outline, false, rgb((byte)outline), false));
            // Grown out past the edge, but not the outline colour: the silhouette is filled in it already.
            var grown = Boundaries(Grow(pixels, w, h, transparent, v => Colour(v) && v != outline, 1), w, h, transparent);
            foreach (int i in used)
                if (i != outline && !Shadow(i)) Add(grown, i, c => c == i, silhouette);
        }
        foreach (int i in used)
            if (Shadow(i)) Add(boundaries, i, c => c == i);
        return new SvgCel(0, 0, w, h, fills);
    }

    /// <summary>
    /// An upscaled cel (<paramref name="argb"/>, <paramref name="width"/>×<paramref name="height"/>, <paramref name="scale"/>
    /// pixels to a game pixel; from xBRZ, ESRGAN or a painter) traced in the game cel's colours: each pixel read back as one
    /// of the colours <paramref name="game"/> uses (<see cref="Quantize"/>), traced as <see cref="Trace"/> does at that
    /// resolution (so the upscaler's smooth edges are followed, a quarter of a game pixel close at 4×, and a game pixel's
    /// outline is 4 pixels wide, too wide for a small <see cref="Options.Merge"/> to take), then brought down to a viewBox in
    /// game pixels. <see cref="Options.Merge"/>'s area counts upscaled pixels.
    /// </summary>
    public static SvgCel TraceUpscaled(uint[] argb, int width, int height, int scale, IndexedSurface game, byte transparent,
                                       Func<byte, bool> isShadow, Func<byte, uint> rgb, Options options = null)
    {
        var surface = Quantize(argb, width, height, game, transparent, isShadow, rgb);
        return Trace(surface, transparent, isShadow, rgb, options).Scaled(1.0 / scale);
    }

    /// <summary>
    /// <paramref name="argb"/> read back into <paramref name="game"/>'s own colours: see-through where under half opaque, the
    /// cel's shadow colour where dark and part see-through (a fifth to four fifths opaque, as an export's 40% black is) when
    /// the cel has one, else the nearest (3:4:2 weighted RGB) of the cel's other colours. Only the cel's colours are offered,
    /// so an upscaler's blends between two of them come back as one or the other, not as some third colour of the palette.
    /// </summary>
    public static IndexedSurface Quantize(uint[] argb, int width, int height, IndexedSurface game, byte transparent,
                                          Func<byte, bool> isShadow, Func<byte, uint> rgb)
    {
        var colours = new SortedSet<byte>();
        int shadow = -1;
        for (int y = 0; y < game.Height; y++)
            for (int x = 0; x < game.Width; x++)
            {
                byte v = game.Pixels[y * game.Pitch + x];
                if (v == transparent) continue;
                if (isShadow(v)) { if (shadow < 0) shadow = v; }
                else colours.Add(v);
            }
        var choices = colours.Select(v => (Index: v, Rgb: rgb(v))).ToArray();
        var nearest = new Dictionary<uint, byte>();
        var pixels = new byte[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            uint c = argb[i], a = c >> 24;
            int r = (int)(c >> 16) & 0xFF, g = (int)(c >> 8) & 0xFF, b = (int)c & 0xFF;
            bool dark = r < 48 && g < 48 && b < 48;
            if (shadow >= 0 && dark && a is >= 51 and < 204) pixels[i] = (byte)shadow;
            else if (a < 128 || choices.Length == 0) pixels[i] = transparent;
            else
            {
                uint key = c & 0xFFFFFF;
                if (!nearest.TryGetValue(key, out byte v))
                {
                    long best = long.MaxValue;
                    foreach (var (index, rgbOf) in choices)
                    {
                        int dr = r - (int)(rgbOf >> 16 & 0xFF), dg = g - (int)(rgbOf >> 8 & 0xFF), db = b - (int)(rgbOf & 0xFF);
                        long dist = 3L * dr * dr + 4L * dg * dg + 2L * db * db;
                        if (dist < best) (best, v) = (dist, index);
                    }
                    nearest[key] = v;
                }
                pixels[i] = v;
            }
        }
        return new IndexedSurface { Width = width, Height = height, Pitch = width, Pixels = pixels, TransparentIndex = transparent };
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
    private static List<SvgCel.Segment> Shape(List<PixelTracer.Boundary> boundaries, Func<uint, bool> inside, double tolerance)
    {
        var loops = new List<List<Run>>();
        var open = new List<Run>();
        foreach (var b in boundaries)
        {
            bool l = inside(b.Left), r = inside(b.Right);
            if (l == r) continue;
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
            if (b.Closed) loops.Add([run]);
            else open.Add(run);
        }
        // Join the open ones end to start (any pairing at a meeting point makes the same filled shape).
        static (long, long) Key((double X, double Y) p) => ((long)Math.Round(p.X * 64), (long)Math.Round(p.Y * 64));
        var starting = new Dictionary<(long, long), List<int>>();
        for (int i = 0; i < open.Count; i++)
        {
            var key = Key(open[i].Points[0]);
            if (!starting.TryGetValue(key, out var list)) starting[key] = list = [];
            list.Add(i);
        }
        var taken = new bool[open.Count];
        for (int i = 0; i < open.Count; i++)
        {
            if (taken[i]) continue;
            var loop = new List<Run>();
            var startKey = Key(open[i].Points[0]);
            int at = i;
            while (at >= 0 && !taken[at])
            {
                taken[at] = true;
                loop.Add(open[at]);
                var end = Key(open[at].Points[^1]);
                if (end == startKey) break;
                at = starting.TryGetValue(end, out var next) ? next.FirstOrDefault(n => !taken[n], -1) : -1;
            }
            loops.Add(loop);
        }

        var path = new List<SvgCel.Segment>();
        foreach (var loop in loops)
        {
            var pieces = new List<SvgCel.Segment>();
            (double X, double Y)? first = null;
            foreach (var run in loop)
            {
                var (start, segs) = Curve(run);
                first ??= start;
                pieces.AddRange(segs);
            }
            if (first is not { } s || pieces.Count == 0) continue;
            path.Add(new SvgCel.Segment(SvgCel.Op.Move, s.X, s.Y));
            path.AddRange(Straighten(s, pieces));
            path.Add(new SvgCel.Segment(SvgCel.Op.Close));
        }
        return path;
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
