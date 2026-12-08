using System;
using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// <see cref="CelTracer.Options.LineArt"/>: a cel's dark lines traced from its own game pixels, not from an upscaled
/// picture, as centrelines drawn at one width; the colours are traced to meet under those centrelines, so a line and the
/// fills either side share one edge (its middle) and the stroke covers it.
/// <list type="number">
/// <item>Ink: the colours no brighter than <see cref="CelTracer.Options.InkDarkness"/>, each pixel wholly ink; a pixel of
/// another colour beside ink that is a mix of an ink colour and a colour beside it (a hand-painted ramp, within
/// <see cref="CelTracer.Options.Blend"/> levels) is ink by its share. Areas wider than <see cref="CelTracer.Options.InkWidest"/>
/// stay fills (<see cref="InkLines.Thin"/>).</item>
/// <item>Where the lines run: the ink pixels thinned to a pixel wide (Zhang &amp; Suen) and walked into lines between their
/// ends and junctions; spurs dropped and broken lines joined across <see cref="CelTracer.Options.InkJoin"/> game pixels.</item>
/// <item>Each line point moved to the middle of the ink across the line and its width measured: the ink's share summed
/// across the line (an area over a length, so a line one pixel wide is 1 and a ramp counts by how much ink it holds),
/// averaged over a game pixel along it. Lines meeting at a junction end at one shared point.</item>
/// <item>The fewest lines and cubics within <see cref="CelTracer.Options.InkSmooth"/> game pixels of those middles
/// (<see cref="CurveFit"/>), their corners where the line turns more than <see cref="CelTracer.Options.CornerAngle"/>.</item>
/// <item>One width for every line of the cel: <see cref="CelTracer.Options.LineWidth"/>, or the middle of the measured
/// widths along its straight-ish stretches (within 30° of across or down: a pixel artist's one-pixel pen measures 1 there,
/// but 0.7 along a diagonal), to an eighth of a pixel so a walk's frames come out alike. A lone speck of ink (a pupil) is a
/// disc at least a game pixel across.</item>
/// </list>
/// Each run of curves between sharp corners is stroked as its own shape (both sides offset by half the width, round caps),
/// so where they meet the caps make a round join; every stroke of one ink colour is one fill (non-zero winding).
/// </summary>
public static class LineArt
{
    /// <summary>One centreline in game pixels: its curves (from <c>Start</c>), points along them every half pixel or so (for the fills' walls), whether it's a loop, and its ink colour.</summary>
    public sealed record Line((double X, double Y) Start, IReadOnlyList<SvgCel.Segment> Pieces, IReadOnlyList<(double X, double Y)> Points, bool Closed, byte Index);

    /// <summary>
    /// A cel's line art: its centrelines, the one width they're drawn at (game pixels), which game pixels hold line ink
    /// (wholly or as a ramp beside it), and the widths measured along the lines.
    /// </summary>
    public sealed record Result(IReadOnlyList<Line> Lines, double Width, bool[] Ink, IReadOnlyList<double> Measured);

    /// <summary>The widest a line may come out when measured (game pixels).</summary>
    private const double MaxMeasured = 4;

    /// <summary>
    /// <paramref name="cel"/>'s line art (<paramref name="transparent"/> see-through, <paramref name="isShadow"/> its shadow
    /// colours, <paramref name="rgb"/> each colour's 0xRRGGBB), as <paramref name="options"/> say.
    /// </summary>
    public static Result Find(IndexedSurface cel, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb, CelTracer.Options options)
    {
        options ??= new CelTracer.Options(LineArt: true);
        int w = cel.Width, h = cel.Height;
        var pixels = new byte[w * h];
        for (int y = 0; y < h; y++) Array.Copy(cel.Pixels, y * cel.Pitch, pixels, y * w, w);
        var inkColours = Colours(pixels, w, h, transparent, isShadow, rgb, options.InkDarkness, options.InkWidest);
        var alpha = InkShare(pixels, w, h, transparent, isShadow, rgb, inkColours, options.Blend);
        // With the outline: the silhouette's own edge (its pixels beside the outside or a shadow) is a line too, whatever
        // its colour, so the outline is one line all round, in the colours its pixels have.
        var edge = new bool[w * h];
        if (options.Outline)
        {
            bool Out(int x, int y) => x < 0 || y < 0 || x >= w || y >= h || pixels[y * w + x] == transparent || isShadow(pixels[y * w + x]);
            for (int i = 0; i < pixels.Length; i++)
            {
                int x = i % w, y = i / w;
                if (Out(x, y) || !(Out(x - 1, y) || Out(x + 1, y) || Out(x, y - 1) || Out(x, y + 1))) continue;
                edge[i] = true;
                alpha[i] = 1;
            }
        }
        var mask = new bool[w * h];
        for (int i = 0; i < mask.Length; i++) mask[i] = alpha[i] >= 0.5;
        mask = InkLines.Thin(mask, w, h, options.InkWidest);
        // A dark area's own pixels (and the ramps round it) aren't line ink.
        for (int i = 0; i < alpha.Length; i++)
            if (alpha[i] >= 0.5 && !mask[i]) alpha[i] = 0;
        for (int i = 0; i < alpha.Length; i++)
            if (alpha[i] > 0 && alpha[i] < 0.5 && !NearInk(mask, w, h, i)) alpha[i] = 0;

        var distance = InkLines.Distances(mask, w, h);
        var skeleton = InkLines.Skeleton(mask, w, h);
        var lines = InkLines.Walk(skeleton, w, h);
        lines.RemoveAll(l => !l.Closed && l.StartsAtNode != l.EndsAtNode
                             && InkLines.Length(l.Points, w) < Math.Max(0.75, 2 * distance[l.StartsAtNode ? l.Points[0] : l.Points[^1]]));
        InkLines.Join(lines, w, options.InkJoin, distance);

        double Alpha(double x, double y)
        {
            int px = (int)Math.Floor(x), py = (int)Math.Floor(y);
            return px < 0 || py < 0 || px >= w || py >= h ? 0 : alpha[py * w + px];
        }

        // The ink colour most of the cel's line pixels have, for a line with none of its own.
        byte common = 0;
        {
            var counts = new int[256];
            for (int i = 0; i < pixels.Length; i++) if (mask[i] && inkColours.Contains(pixels[i])) counts[pixels[i]]++;
            common = (byte)Array.IndexOf(counts, counts.Max());
        }

        // Each line's points moved to the ink's middle, with the width there.
        var moved = new List<(InkLines.Line L, (double X, double Y)[] P, double[] Width, bool[] Straightish)>();
        var nodes = new Dictionary<int, (double X, double Y, int N)>();
        // Points on the silhouette's edge: their stroke's outer side goes on the pixels' outer edge, whatever ink lies inside.
        bool Outside(int x, int y) => x < 0 || y < 0 || x >= w || y >= h || pixels[y * w + x] == transparent || isShadow(pixels[y * w + x]);
        var rims = new List<((double X, double Y)[] P, int K, double X, double Y, double Nx, double Ny)>();
        foreach (var line in lines)
        {
            int n = line.Points.Count;
            var p = new (double X, double Y)[n];
            var width = new double[n];
            var straight = new bool[n];
            for (int k = 0; k < n; k++)
            {
                int i = line.Points[k];
                double cx = i % w + 0.5, cy = i / w + 0.5;
                p[k] = (cx, cy);
                width[k] = double.NaN;
                if (n < 3) continue;
                // Along the line here: from two points back to two on.
                int a = line.Closed ? ((k - 2) % n + n) % n : Math.Max(0, k - 2), b = line.Closed ? (k + 2) % n : Math.Min(n - 1, k + 2);
                double tx = line.Points[b] % w - line.Points[a] % w, ty = line.Points[b] / w - line.Points[a] / w, tl = Math.Sqrt(tx * tx + ty * ty);
                if (tl < 1e-9) continue;
                (tx, ty) = (tx / tl, ty / tl);
                var (shift, across) = Section(Alpha, cx, cy, tx, ty, options.InkWidest);
                if (double.IsNaN(shift)) continue;
                // By a junction the ink spreads into the other lines: neither its middle nor its width is this line's.
                bool byNode = !line.Closed && (line.StartsAtNode && k < 2 || line.EndsAtNode && k > n - 3);
                if (!byNode) width[k] = across;
                if (!byNode) p[k] = (cx - ty * Math.Clamp(shift, -0.5, 0.5), cy + tx * Math.Clamp(shift, -0.5, 0.5));
                straight[k] = Math.Min(Math.Abs(tx), Math.Abs(ty)) <= Math.Sin(Math.PI / 6);
                int px = i % w, py = i / w;
                if (!byNode && !Outside(px, py))
                {
                    // Which way the outside is, across the line.
                    double ox = (Outside(px + 1, py) ? 1 : 0) - (Outside(px - 1, py) ? 1 : 0), oy = (Outside(px, py + 1) ? 1 : 0) - (Outside(px, py - 1) ? 1 : 0);
                    double along = ox * -ty + oy * tx;
                    if (Math.Abs(along) > 0.3) rims.Add((p, k, cx, cy, -ty * Math.Sign(along), tx * Math.Sign(along)));
                }
            }
            moved.Add((line, p, width, straight));
        }

        // The cel's one width.
        var measured = new List<double>();
        var straightWidths = new List<double>();
        foreach (var (_, _, width, straight) in moved)
            for (int k = 0; k < width.Length; k++)
            {
                if (double.IsNaN(width[k])) continue;
                measured.Add(width[k]);
                if (straight[k]) straightWidths.Add(width[k]);
            }
        double pen = options.LineWidth > 0 ? options.LineWidth : Median(straightWidths.Count >= 20 ? straightWidths : measured) is double m && m > 0
            ? Math.Clamp(Math.Round(m * 8) / 8, 0.5, MaxMeasured) : 1;

        foreach (var (p, k, x, y, nx, ny) in rims) p[k] = (x + nx * (0.5 - pen / 2), y + ny * (0.5 - pen / 2));
        foreach (var (line, p, _, _) in moved)
        {
            if (line.Closed) continue;
            int n = p.Length;
            void Node(bool atEnd)
            {
                // A junction's place: the average of where its lines put it.
                int i = atEnd ? line.Points[^1] : line.Points[0];
                var (sx, sy, c) = nodes.GetValueOrDefault(i);
                var at = p[atEnd ? n - 1 : 0];
                nodes[i] = (sx + at.X, sy + at.Y, c + 1);
            }
            if (line.StartsAtNode) Node(false);
            if (line.EndsAtNode) Node(true);
        }

        var result = new List<Line>();
        double tolerance = Math.Max(0.05, options.InkSmooth);
        foreach (var (line, p, _, _) in moved)
        {
            int n = p.Length;
            if (!line.Closed)
            {
                if (line.StartsAtNode && nodes.TryGetValue(line.Points[0], out var s)) p[0] = (s.X / s.N, s.Y / s.N);
                if (line.EndsAtNode && nodes.TryGetValue(line.Points[^1], out var e)) p[^1] = (e.X / e.N, e.Y / e.N);
            }
            if (n == 1 || n == 2 && Dist(p[0], p[1]) < 1e-9)
            {
                byte only = line.Points.Where(i => inkColours.Contains(pixels[i]) || edge[i]).GroupBy(i => pixels[i]).MaxBy(g => g.Count())?.Key ?? common;
                result.Add(new Line(p[0], [], [p[0]], false, only));
                continue;
            }
            // Cut where its colour changes (the silhouette's outline runs dark by the trousers, light by the shirt).
            foreach (var (from, count, colour) in Runs(line, n, pixels, inkColours, edge, common))
            {
                var run = new (double X, double Y)[count];
                for (int k = 0; k < count; k++) run[k] = p[(from + k) % n];
                bool closed = line.Closed && count == n;
                var (start, pieces) = CurveFit.Fit(run, closed, tolerance, options.CornerAngle, 2.5);
                result.Add(new Line(start, pieces, Sample(start, pieces), closed, colour));
            }
        }
        var inked = new bool[w * h];
        for (int i = 0; i < inked.Length; i++) inked[i] = mask[i] || alpha[i] > 0;
        return new Result(result, pen, inked, measured);
    }

    /// <summary>
    /// A line cut into stretches of one colour: each point's is its pixel's when that's an ink colour or the silhouette's
    /// edge, else the nearest such along it (else <paramref name="common"/>); then the commonest within two points either
    /// side, and stretches under three points long taken by the one before. Each stretch is its first point, how many
    /// points (sharing its last with the next one's first; a loop's wrap round), and its colour.
    /// </summary>
    private static List<(int From, int Count, byte Colour)> Runs(InkLines.Line line, int n, byte[] pixels, HashSet<byte> inkColours, bool[] edge, byte common)
    {
        var known = new int[n];
        for (int k = 0; k < n; k++)
        {
            int i = line.Points[k];
            known[k] = inkColours.Contains(pixels[i]) || edge[i] ? pixels[i] : -1;
        }
        var colour = new byte[n];
        for (int k = 0; k < n; k++)
        {
            int found = -1;
            for (int d = 0; d < n && found < 0; d++)
            {
                int a = k - d, b = k + d;
                if (line.Closed) { a = ((a % n) + n) % n; b %= n; }
                if (a >= 0 && known[a] >= 0) found = known[a];
                else if (b < n && known[b] >= 0) found = known[b];
            }
            colour[k] = found < 0 ? common : (byte)found;
        }
        var smooth = new byte[n];
        var tally = new Dictionary<byte, int>();
        for (int k = 0; k < n; k++)
        {
            tally.Clear();
            for (int d = -2; d <= 2; d++)
            {
                int j = k + d;
                if (line.Closed) j = ((j % n) + n) % n;
                else if (j < 0 || j >= n) continue;
                tally[colour[j]] = tally.GetValueOrDefault(colour[j]) + (d == 0 ? 2 : 1);
            }
            smooth[k] = tally.MaxBy(kv => (kv.Value, kv.Key == colour[k])).Key;
        }
        // Stretches as (first, length) in point order; a loop starts at a change of colour when it has one.
        int origin = 0;
        if (line.Closed)
            for (int k = 0; k < n; k++)
                if (smooth[k] != smooth[(k - 1 + n) % n]) { origin = k; break; }
        var runs = new List<(int From, int Length, byte Colour)>();
        for (int k = 0; k < n; k++)
        {
            int at = (origin + k) % n;
            if (runs.Count > 0 && runs[^1].Colour == smooth[at]) runs[^1] = (runs[^1].From, runs[^1].Length + 1, runs[^1].Colour);
            else runs.Add((at, 1, smooth[at]));
        }
        for (int r = 0; r < runs.Count && runs.Count > 1; r++)
        {
            if (runs[r].Length >= 3) continue;
            int into = r > 0 ? r - 1 : r + 1;
            var keep = runs[into];
            runs[into] = into < r ? (keep.From, keep.Length + runs[r].Length, keep.Colour) : (runs[r].From, keep.Length + runs[r].Length, keep.Colour);
            runs.RemoveAt(r);
            r = Math.Max(-1, r - 2);
            // Neighbours of one colour run on as one.
            for (int q = runs.Count - 1; q > 0; q--)
                if (runs[q].Colour == runs[q - 1].Colour) { runs[q - 1] = (runs[q - 1].From, runs[q - 1].Length + runs[q].Length, runs[q].Colour); runs.RemoveAt(q); }
        }
        if (runs.Count == 1) return [(runs[0].From, n, runs[0].Colour)];
        // Each shares its last point with the next one's first (a loop's last with its first).
        var result = new List<(int, int, byte)>();
        for (int r = 0; r < runs.Count; r++)
        {
            bool last = r == runs.Count - 1;
            int count = runs[r].Length + (last && !line.Closed ? 0 : 1);
            result.Add((runs[r].From, count, runs[r].Colour));
        }
        return result;
    }

    /// <summary>
    /// The cel's line colours: those no brighter than <paramref name="darkness"/> (<see cref="InkLines.Colours"/>) at least
    /// half of whose own pixels lie in strands no wider than <paramref name="widest"/> (<see cref="InkLines.Thin"/>). A dark
    /// colour that's mostly area (COMI's trousers, a vest, shoes) is a fill, and the line beside it stays a line.
    /// </summary>
    public static HashSet<byte> Colours(byte[] pixels, int w, int h, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb, double darkness, double widest)
    {
        var lines = new HashSet<byte>();
        foreach (byte c in InkLines.Colours(pixels, transparent, isShadow, rgb, darkness))
        {
            var mine = new bool[pixels.Length];
            int count = 0;
            for (int i = 0; i < mine.Length; i++) if (pixels[i] == c) { mine[i] = true; count++; }
            var thin = InkLines.Thin(mine, w, h, widest);
            int kept = 0;
            foreach (bool k in thin) if (k) kept++;
            if (kept * 2 >= count) lines.Add(c);
        }
        return lines;
    }

    private static double Dist((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double? Median(List<double> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(v => v).ToList();
        int n = sorted.Count;
        return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
    }

    private static bool NearInk(bool[] mask, int w, int h, int i)
    {
        int x = i % w, y = i / w;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx >= 0 && ny >= 0 && nx < w && ny < h && mask[ny * w + nx]) return true;
            }
        return false;
    }

    /// <summary>
    /// Each pixel's share of ink (0–1): 1 for an ink colour; for another colour beside ink, its ink share when it's a mix of
    /// an ink colour beside it and another colour beside it (within <paramref name="blend"/> levels a channel); else 0.
    /// </summary>
    public static double[] InkShare(byte[] pixels, int w, int h, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb,
                                    HashSet<byte> inkColours, double blend)
    {
        var alpha = new double[w * h];
        double slack = 9 * blend * blend;
        var inks = new List<byte>(8);
        var fills = new List<byte>(8);
        for (int i = 0; i < alpha.Length; i++)
        {
            byte v = pixels[i];
            if (inkColours.Contains(v)) { alpha[i] = 1; continue; }
            if (v == transparent || isShadow(v)) continue;
            int x = i % w, y = i / w;
            inks.Clear();
            fills.Clear();
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if ((dx | dy) == 0 || nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    byte u = pixels[ny * w + nx];
                    if (inkColours.Contains(u)) { if (!inks.Contains(u)) inks.Add(u); }
                    else if (u != v && u != transparent && !isShadow(u) && !fills.Contains(u)) fills.Add(u);
                }
            if (inks.Count == 0) continue;
            uint p = rgb(v);
            double best = 0;
            foreach (byte k in inks)
                foreach (byte f in fills)
                {
                    double t = Share(p, rgb(k), rgb(f), slack);
                    if (t > best) best = t;
                }
            alpha[i] = best >= 0.15 ? best : 0;
        }
        return alpha;
    }

    /// <summary>How much of <paramref name="ink"/> a mix of it and <paramref name="fill"/> holds to make <paramref name="p"/>, or 0 when <paramref name="p"/> is no such mix (3:4:2 weighted squared distance over <paramref name="slack"/>).</summary>
    private static double Share(uint p, uint ink, uint fill, double slack)
    {
        int fr = (int)(fill >> 16 & 0xFF), fg = (int)(fill >> 8 & 0xFF), fb = (int)(fill & 0xFF);
        double er = (int)(ink >> 16 & 0xFF) - fr, eg = (int)(ink >> 8 & 0xFF) - fg, eb = (int)(ink & 0xFF) - fb;
        double len = 3 * er * er + 4 * eg * eg + 2 * eb * eb;
        if (len < 1e-9) return 0;
        int r = (int)(p >> 16 & 0xFF), g = (int)(p >> 8 & 0xFF), b = (int)(p & 0xFF);
        double t = Math.Clamp((3 * (r - fr) * er + 4 * (g - fg) * eg + 2 * (b - fb) * eb) / len, 0, 1);
        double dr = r - (fr + t * er), dg = g - (fg + t * eg), db = b - (fb + t * eb);
        return 3 * dr * dr + 4 * dg * dg + 2 * db * db <= slack ? t : 0;
    }

    /// <summary>
    /// Across the line at (<paramref name="cx"/>, <paramref name="cy"/>), running along (<paramref name="tx"/>, <paramref name="ty"/>):
    /// where the middle of the ink is (how far along the normal, left of the way it runs) and how wide it is (the ink's share
    /// summed across), each averaged over five crossings a quarter pixel apart along it. NaN when no ink is there.
    /// </summary>
    internal static (double Shift, double Width) Section(Func<double, double, double> alpha, double cx, double cy, double tx, double ty, double widest)
    {
        const double Step = 0.125;
        double nx = -ty, ny = tx;
        int reach = (int)Math.Ceiling((widest / 2 + 1) / Step);
        double sumShift = 0, sumWidth = 0;
        int rays = 0;
        var a = new double[2 * reach + 1];
        for (int u = -2; u <= 2; u++)
        {
            double ox = cx + tx * u * 0.25, oy = cy + ty * u * 0.25;
            for (int k = -reach; k <= reach; k++) a[k + reach] = alpha(ox + nx * (k + 0.5) * Step, oy + ny * (k + 0.5) * Step);
            // The run of ink nearest the middle (within ¾ of a pixel).
            int seed = -1;
            for (int d = 0; d <= (int)(0.75 / Step) && seed < 0; d++)
            {
                if (a[reach + d] > 0) seed = reach + d;
                else if (reach - d - 1 >= 0 && a[reach - d - 1] > 0) seed = reach - d - 1;
            }
            if (seed < 0) continue;
            int lo = seed, hi = seed;
            while (lo > 0 && a[lo - 1] > 0) lo--;
            while (hi < a.Length - 1 && a[hi + 1] > 0) hi++;
            double area = 0, moment = 0;
            for (int k = lo; k <= hi; k++)
            {
                double s = (k - reach + 0.5) * Step;
                area += a[k] * Step;
                moment += a[k] * Step * s;
            }
            if (area <= 0) continue;
            sumShift += moment / area;
            sumWidth += area;
            rays++;
        }
        return rays == 0 ? (double.NaN, double.NaN) : (sumShift / rays, sumWidth / rays);
    }

    /// <summary>Points along curves every half pixel or so (a cubic in eight, a line at its ends).</summary>
    private static List<(double X, double Y)> Sample((double X, double Y) start, IReadOnlyList<SvgCel.Segment> pieces)
    {
        var points = new List<(double X, double Y)> { start };
        var at = start;
        foreach (var s in pieces)
        {
            if (s.Op == SvgCel.Op.Cubic)
            {
                double len = Dist(at, (s.X1, s.Y1)) + Dist((s.X1, s.Y1), (s.X2, s.Y2)) + Dist((s.X2, s.Y2), (s.X3, s.Y3));
                int steps = Math.Max(2, (int)Math.Ceiling(len * 2));
                for (int k = 1; k <= steps; k++) points.Add(Bezier(at, s, k / (double)steps));
                at = (s.X3, s.Y3);
            }
            else
            {
                var end = s.Op == SvgCel.Op.Quad ? (s.X2, s.Y2) : (s.X1, s.Y1);
                int steps = Math.Max(1, (int)Math.Ceiling(Dist(at, end) * 2));
                for (int k = 1; k <= steps; k++) points.Add((at.X + (end.Item1 - at.X) * k / steps, at.Y + (end.Item2 - at.Y) * k / steps));
                at = end;
            }
        }
        return points;
    }

    private static (double X, double Y) Bezier((double X, double Y) p0, SvgCel.Segment s, double t)
    {
        double u = 1 - t;
        return (u * u * u * p0.X + 3 * u * u * t * s.X1 + 3 * u * t * t * s.X2 + t * t * t * s.X3,
                u * u * u * p0.Y + 3 * u * u * t * s.Y1 + 3 * u * t * t * s.Y2 + t * t * t * s.Y3);
    }

    private static ((double X, double Y) D1, (double X, double Y) D2) Derivatives((double X, double Y) p0, SvgCel.Segment s, double t)
    {
        double u = 1 - t;
        var d1 = (3 * u * u * (s.X1 - p0.X) + 6 * u * t * (s.X2 - s.X1) + 3 * t * t * (s.X3 - s.X2),
                  3 * u * u * (s.Y1 - p0.Y) + 6 * u * t * (s.Y2 - s.Y1) + 3 * t * t * (s.Y3 - s.Y2));
        var d2 = (6 * u * (s.X2 - 2 * s.X1 + p0.X) + 6 * t * (s.X3 - 2 * s.X2 + s.X1),
                  6 * u * (s.Y2 - 2 * s.Y1 + p0.Y) + 6 * t * (s.Y3 - 2 * s.Y2 + s.Y1));
        return (d1, d2);
    }

    /// <summary>The lines drawn at <paramref name="width"/> (game pixels, scaled by <paramref name="scale"/>), one fill for each ink colour (shown in <paramref name="rgb"/>'s).</summary>
    public static List<SvgCel.Fill> Fills(IEnumerable<Line> lines, double width, Func<byte, uint> rgb, double scale = 1)
    {
        var byColour = new SortedDictionary<byte, List<SvgCel.Segment>>();
        foreach (var line in lines)
        {
            if (!byColour.TryGetValue(line.Index, out var path)) byColour[line.Index] = path = [];
            Stroke(path, line, width / 2, scale);
        }
        return [.. byColour.Select(kv => new SvgCel.Fill(kv.Value, kv.Key, false, rgb(kv.Key), false))];
    }

    /// <summary>One sub-curve of a centreline: its ends and tangents there, and its left and right offsets as cubics (each run forward).</summary>
    private readonly record struct Bit((double X, double Y) A, (double X, double Y) B, (double X, double Y) TA, (double X, double Y) TB,
                                       (double X, double Y) L0, (double X, double Y) L1, (double X, double Y) L2, (double X, double Y) L3,
                                       (double X, double Y) R0, (double X, double Y) R1, (double X, double Y) R2, (double X, double Y) R3);

    /// <summary>
    /// A centreline stroked <paramref name="r"/> either side into <paramref name="path"/>: each run between sharp corners
    /// its own shape (offset sides, round caps), a loop with no corners as its two sides; a lone point a disc.
    /// </summary>
    private static void Stroke(List<SvgCel.Segment> path, Line line, double r, double scale)
    {
        (double X, double Y) S((double X, double Y) p) => (p.X * scale, p.Y * scale);
        double rs = r * scale;
        if (line.Pieces.Count == 0)
        {
            InkLines.Circle(path, S(line.Start), Math.Max(rs, 0.5 * scale));
            return;
        }
        // The centreline cut into short bits (a cubic where it turns 20° or less), each with its offsets' ends and handles.
        var bits = new List<(Bit Bit, bool Corner)>();
        var at = line.Start;
        (double X, double Y) prevTangent = (double.NaN, double.NaN);
        foreach (var s in line.Pieces)
        {
            var cubic = s.Op == SvgCel.Op.Cubic ? s
                : s.Op == SvgCel.Op.Quad ? new SvgCel.Segment(SvgCel.Op.Cubic, at.X + 2.0 / 3 * (s.X1 - at.X), at.Y + 2.0 / 3 * (s.Y1 - at.Y), s.X2 + 2.0 / 3 * (s.X1 - s.X2), s.Y2 + 2.0 / 3 * (s.Y1 - s.Y2), s.X2, s.Y2)
                : new SvgCel.Segment(SvgCel.Op.Cubic, at.X + (s.X1 - at.X) / 3, at.Y + (s.Y1 - at.Y) / 3, at.X + 2 * (s.X1 - at.X) / 3, at.Y + 2 * (s.Y1 - at.Y) / 3, s.X1, s.Y1);
            var end = (cubic.X3, cubic.Y3);
            if (Dist(at, end) < 1e-9 && Dist(at, (cubic.X1, cubic.Y1)) < 1e-9 && Dist(at, (cubic.X2, cubic.Y2)) < 1e-9) continue;
            int pieces = s.Op == SvgCel.Op.Line ? 1 : Math.Clamp((int)Math.Ceiling(TurnOf(at, cubic) / (20 * Math.PI / 180)), 1, 16);
            for (int k = 0; k < pieces; k++)
            {
                double t0 = k / (double)pieces, t1 = (k + 1) / (double)pieces;
                var bit = Offset(at, cubic, t0, t1, r);
                bool corner = !double.IsNaN(prevTangent.X) && prevTangent.X * bit.TA.X + prevTangent.Y * bit.TA.Y < Math.Cos(10 * Math.PI / 180);
                bits.Add((bit, corner));
                prevTangent = bit.TB;
            }
            at = end;
        }
        if (bits.Count == 0)
        {
            InkLines.Circle(path, S(line.Start), Math.Max(rs, 0.5 * scale));
            return;
        }
        // A loop whose end runs smoothly into its start, with no corner, is a ring.
        bool ring = line.Closed && !bits.Skip(1).Any(b => b.Corner)
                    && bits[^1].Bit.TB.X * bits[0].Bit.TA.X + bits[^1].Bit.TB.Y * bits[0].Bit.TA.Y >= Math.Cos(10 * Math.PI / 180);
        if (ring)
        {
            var o = S(bits[0].Bit.L0);
            path.Add(new SvgCel.Segment(SvgCel.Op.Move, o.X, o.Y));
            Side(path, bits, 0, bits.Count, true, S);
            path.Add(new SvgCel.Segment(SvgCel.Op.Close));
            var i = S(bits[^1].Bit.R3);
            path.Add(new SvgCel.Segment(SvgCel.Op.Move, i.X, i.Y));
            Side(path, bits, 0, bits.Count, false, S);
            path.Add(new SvgCel.Segment(SvgCel.Op.Close));
            return;
        }
        int from = 0;
        for (int k = 1; k <= bits.Count; k++)
        {
            if (k < bits.Count && !bits[k].Corner) continue;
            var first = bits[from].Bit;
            var last = bits[k - 1].Bit;
            var o = S(first.L0);
            path.Add(new SvgCel.Segment(SvgCel.Op.Move, o.X, o.Y));
            Side(path, bits, from, k, true, S);
            InkLines.Cap(path, S(last.B), last.TB, rs);
            Side(path, bits, from, k, false, S);
            InkLines.Cap(path, S(first.A), (-first.TA.X, -first.TA.Y), rs);
            path.Add(new SvgCel.Segment(SvgCel.Op.Close));
            from = k;
        }
    }

    /// <summary>The offset sides of bits <paramref name="from"/>..<paramref name="to"/>: the left one forward, or the right one back.</summary>
    private static void Side(List<SvgCel.Segment> path, List<(Bit Bit, bool Corner)> bits, int from, int to, bool left, Func<(double X, double Y), (double X, double Y)> s)
    {
        void Add((double X, double Y) c1, (double X, double Y) c2, (double X, double Y) e)
        {
            var (p, q, r) = (s(c1), s(c2), s(e));
            path.Add(new SvgCel.Segment(SvgCel.Op.Cubic, p.X, p.Y, q.X, q.Y, r.X, r.Y));
        }
        if (left)
            for (int k = from; k < to; k++)
            {
                var b = bits[k].Bit;
                if (k > from && Dist(bits[k - 1].Bit.L3, b.L0) > 1e-6) { var m = s(b.L0); path.Add(new SvgCel.Segment(SvgCel.Op.Line, m.X, m.Y)); }
                Add(b.L1, b.L2, b.L3);
            }
        else
            for (int k = to - 1; k >= from; k--)
            {
                var b = bits[k].Bit;
                if (k < to - 1 && Dist(bits[k + 1].Bit.R0, b.R3) > 1e-6) { var m = s(b.R3); path.Add(new SvgCel.Segment(SvgCel.Op.Line, m.X, m.Y)); }
                Add(b.R2, b.R1, b.R0);
            }
    }

    private static double TurnOf((double X, double Y) p0, SvgCel.Segment c)
    {
        double total = 0;
        (double X, double Y) last = (double.NaN, double.NaN);
        for (int k = 0; k <= 8; k++)
        {
            var (d1, _) = Derivatives(p0, c, k / 8.0);
            double l = Math.Sqrt(d1.X * d1.X + d1.Y * d1.Y);
            if (l < 1e-9) continue;
            var t = (d1.X / l, d1.Y / l);
            if (!double.IsNaN(last.X)) total += Math.Acos(Math.Clamp(last.X * t.Item1 + last.Y * t.Item2, -1, 1));
            last = t;
        }
        return total;
    }

    /// <summary>
    /// The part of a cubic from <paramref name="t0"/> to <paramref name="t1"/> offset <paramref name="r"/> either side (the left
    /// one along the tangent turned a quarter, as <see cref="InkLines.Cap"/> takes it): each end moved by r along its normal,
    /// its handle along the tangent scaled by how the curve bends there (the offset's speed is the curve's times 1 − rκ).
    /// </summary>
    private static Bit Offset((double X, double Y) p0, SvgCel.Segment c, double t0, double t1, double r)
    {
        var a = Bezier(p0, c, t0);
        var b = Bezier(p0, c, t1);
        (double X, double Y) Tangent(double t)
        {
            var (d1, _) = Derivatives(p0, c, t);
            double l = Math.Sqrt(d1.X * d1.X + d1.Y * d1.Y);
            if (l > 1e-9) return (d1.X / l, d1.Y / l);
            // A handle on its end: the way toward the next point.
            var q = Bezier(p0, c, Math.Clamp(t < 0.5 ? t + 0.01 : t - 0.01, 0, 1));
            var p = Bezier(p0, c, t);
            double dx = t < 0.5 ? q.X - p.X : p.X - q.X, dy = t < 0.5 ? q.Y - p.Y : p.Y - q.Y, dl = Math.Sqrt(dx * dx + dy * dy);
            return dl < 1e-12 ? (1, 0) : (dx / dl, dy / dl);
        }
        double Kappa(double t)
        {
            var (d1, d2) = Derivatives(p0, c, t);
            double l = Math.Sqrt(d1.X * d1.X + d1.Y * d1.Y);
            return l < 1e-9 ? 0 : (d1.X * d2.Y - d1.Y * d2.X) / (l * l * l);
        }
        double Speed(double t)
        {
            var (d1, _) = Derivatives(p0, c, t);
            return Math.Sqrt(d1.X * d1.X + d1.Y * d1.Y);
        }
        var ta = Tangent(t0);
        var tb = Tangent(t1);
        double h = (t1 - t0) / 3;
        double la = Speed(t0) * h, lb = Speed(t1) * h;
        // Handles of the centreline bit, then of each side (scaled by 1 ∓ rκ, never turned back).
        double ka = Kappa(t0), kb = Kappa(t1);
        double sa = Math.Max(0, 1 - r * ka), sb = Math.Max(0, 1 - r * kb), ua = Math.Max(0, 1 + r * ka), ub = Math.Max(0, 1 + r * kb);
        (double X, double Y) N((double X, double Y) t) => (-t.Y, t.X);
        var na = N(ta);
        var nb = N(tb);
        var leftA = (a.X + na.X * r, a.Y + na.Y * r);
        var leftB = (b.X + nb.X * r, b.Y + nb.Y * r);
        var rightA = (a.X - na.X * r, a.Y - na.Y * r);
        var rightB = (b.X - nb.X * r, b.Y - nb.Y * r);
        return new Bit(a, b, ta, tb,
                       leftA, (leftA.Item1 + ta.X * la * sa, leftA.Item2 + ta.Y * la * sa), (leftB.Item1 - tb.X * lb * sb, leftB.Item2 - tb.Y * lb * sb), leftB,
                       rightA, (rightA.Item1 + ta.X * la * ua, rightA.Item2 + ta.Y * la * ua), (rightB.Item1 - tb.X * lb * ub, rightB.Item2 - tb.Y * lb * ub), rightB);
    }

    // ── Measuring ───────────────────────────────────────────────────────────

    /// <summary>
    /// How wide the lines of <paramref name="mask"/> are (<paramref name="w"/>×<paramref name="h"/>, <paramref name="samples"/>
    /// to a game pixel), in game pixels: at each point of its middle (thinned to one sample, ends and junctions left out),
    /// twice the distance to the nearest sample off it, less half a sample (a band n samples wide measures n ± ½, whichever
    /// of its middle samples the thinning keeps). Areas wider than <paramref name="widest"/> aren't lines.
    /// </summary>
    public static List<double> MeasureWidths(bool[] mask, int w, int h, int samples, double widest)
    {
        var d2 = DistanceSquared(mask, w, h);
        // Areas wider than a line, and their rims, out first (an opening, as InkLines.Thin's): thinning them is slow.
        double r = widest / 2 * samples;
        var shallow = new bool[mask.Length];
        bool deep = false;
        for (int i = 0; i < mask.Length; i++) { shallow[i] = d2[i] <= r * r; deep |= !shallow[i]; }
        if (deep)
        {
            var reach = DistanceSquared(shallow, w, h);
            mask = (bool[])mask.Clone();
            for (int i = 0; i < mask.Length; i++) if (mask[i] && reach[i] <= (r + samples) * (r + samples)) mask[i] = false;
        }
        var skeleton = InkLines.Skeleton(mask, w, h);
        var widths = new List<double>();
        double most = (widest + 0.5) * samples;
        for (int i = 0; i < mask.Length; i++)
        {
            if (!skeleton[i] || InkLines.Branches(skeleton, w, h, i) != 2) continue;
            double width = 2 * Math.Sqrt(d2[i]) - 0.5;
            if (width <= most) widths.Add(width / samples);
        }
        return widths;
    }

    /// <summary>
    /// The middle of <paramref name="values"/>, how far apart its quartiles are, and how far apart its tenth and ninetieth
    /// centiles (NaN when there are none): how alike a cel's line widths are, the most of it and nearly all of it.
    /// </summary>
    public static (double Median, double Quartiles, double Deciles) Spread(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return (double.NaN, double.NaN, double.NaN);
        var sorted = values.OrderBy(v => v).ToArray();
        double At(double q) => sorted[Math.Clamp((int)Math.Round(q * (sorted.Length - 1)), 0, sorted.Length - 1)];
        return (At(0.5), At(0.75) - At(0.25), At(0.9) - At(0.1));
    }

    /// <summary>
    /// For each pixel of <paramref name="inside"/>, the squared distance from its centre to the nearest centre of a pixel that
    /// isn't (beyond the picture counts as outside); 0 outside (Felzenszwalb and Huttenlocher).
    /// </summary>
    public static double[] DistanceSquared(bool[] inside, int w, int h)
    {
        int W = w + 2, H = h + 2;
        const double Far = 1e12;
        var d = new double[W * H];
        for (int y = 1; y <= h; y++)
            for (int x = 1; x <= w; x++)
                if (inside[(y - 1) * w + x - 1]) d[y * W + x] = Far;
        var f = new double[Math.Max(W, H)];
        var g = new double[Math.Max(W, H)];
        var v = new int[Math.Max(W, H)];
        var z = new double[Math.Max(W, H) + 1];
        void Pass(int n, int start, int stride)
        {
            for (int i = 0; i < n; i++) f[i] = d[start + i * stride];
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
            for (int i = 0; i < n; i++) d[start + i * stride] = g[i];
        }
        for (int x = 0; x < W; x++) Pass(H, x, W);
        for (int y = 0; y < H; y++) Pass(W, y * W, 1);
        var o = new double[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) o[y * w + x] = d[(y + 1) * W + x + 1];
        return o;
    }
}
