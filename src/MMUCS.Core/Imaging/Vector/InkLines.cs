using System;
using System.Collections.Generic;
using System.Linq;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// A cel's ink lines (its dark outline colours) redrawn as pen strokes: the ink pixels of a picture read back into the cel's
/// colours are thinned to their centre lines (Zhang &amp; Suen), each line given the ink's width along it (twice the
/// distance to the nearest pixel that isn't ink), broken lines whose ends face each other across a small gap joined
/// (<c>join</c>), each line smoothed and cut down to the fewest points that stay within <c>smooth</c> of it
/// (Douglas–Peucker), and those points drawn through by cubic Béziers. Each stroke is then a filled shape: both sides of the
/// line offset by half its width, round caps at its ends, so the SVG subset (fills only) can draw it.
/// <para>
/// The cel's other colours are traced as usual, with each ink pixel taken by the colour nearest it (<see cref="Bleed"/>):
/// colours either side of a line meet at its middle, under the stroke, so no gap shows beside it.
/// </para>
/// </summary>
public static class InkLines
{
    /// <summary>One line: its points (in the picture's pixels), the ink's width at each, whether it's a loop, and its colour.</summary>
    public sealed record Stroke(IReadOnlyList<(double X, double Y)> Points, IReadOnlyList<double> Widths, bool Closed, byte Index);

    /// <summary>The cel's ink colours: those (not shadow) whose brightness is at most <paramref name="darkness"/> (0–1).</summary>
    public static HashSet<byte> Colours(byte[] pixels, byte transparent, Func<byte, bool> isShadow, Func<byte, uint> rgb, double darkness)
    {
        var ink = new HashSet<byte>();
        var seen = new bool[256];
        foreach (byte v in pixels)
        {
            if (seen[v]) continue;
            seen[v] = true;
            if (v == transparent || isShadow(v)) continue;
            uint c = rgb(v);
            double luma = (0.299 * (c >> 16 & 0xFF) + 0.587 * (c >> 8 & 0xFF) + 0.114 * (c & 0xFF)) / 255;
            if (luma <= darkness) ink.Add(v);
        }
        return ink;
    }

    /// <summary>
    /// <paramref name="ink"/> without its areas: what's wider than <paramref name="widest"/> pixels (and the ink within
    /// half that of it) is a dark fill, not a line, and stays a fill. The lines running out of it are kept.
    /// </summary>
    public static bool[] Thin(bool[] ink, int w, int h, double widest)
    {
        double r = widest / 2;
        var d = Distances(ink, w, h);
        var deep = new bool[ink.Length];
        bool any = false;
        for (int i = 0; i < ink.Length; i++) if (d[i] > r) any = deep[i] = true;
        if (!any) return ink;
        // Back out from the deep middles by as far as they are in: the area itself (a morphological opening).
        var outside = new bool[ink.Length];
        for (int i = 0; i < ink.Length; i++) outside[i] = !deep[i];
        var reach = Distances(outside, w, h);
        var lines = (bool[])ink.Clone();
        for (int i = 0; i < ink.Length; i++) if (ink[i] && reach[i] <= r + 1) lines[i] = false;
        return lines;
    }

    /// <summary><paramref name="pixels"/> with each ink pixel taking the value of the nearest pixel that isn't ink (4-joined steps; see-through included).</summary>
    public static byte[] Bleed(byte[] pixels, int w, int h, bool[] ink)
    {
        var o = (byte[])pixels.Clone();
        var done = new bool[pixels.Length];
        var ring = new List<int>();
        for (int i = 0; i < pixels.Length; i++)
            if (!ink[i]) { done[i] = true; ring.Add(i); }
        while (ring.Count > 0)
        {
            var next = new List<int>();
            foreach (int i in ring)
            {
                int x = i % w, y = i / w;
                void Spread(int j)
                {
                    if (done[j]) return;
                    done[j] = true;
                    o[j] = o[i];
                    next.Add(j);
                }
                if (x > 0) Spread(i - 1);
                if (y > 0) Spread(i - w);
                if (x + 1 < w) Spread(i + 1);
                if (y + 1 < h) Spread(i + w);
            }
            ring = next;
        }
        return o;
    }

    /// <summary>
    /// <paramref name="pixels"/> with each ink pixel taking the value of the nearest pixel that isn't ink on its side of
    /// <paramref name="strokes"/>' middle lines (as joined and smoothed), so the colours either side of a line meet under its
    /// middle as drawn, not the ink's; the pixels the lines cross take a neighbour's.
    /// </summary>
    public static byte[] BleedTo(byte[] pixels, int w, int h, bool[] ink, IReadOnlyList<Stroke> strokes)
    {
        // The middle lines, walls a pixel wide (4-joined, so a spread can't slip through diagonally) over the ink.
        var wall = new bool[pixels.Length];
        void Mark(double x, double y)
        {
            int px = (int)Math.Floor(x), py = (int)Math.Floor(y);
            if (px >= 0 && py >= 0 && px < w && py < h && ink[py * w + px]) wall[py * w + px] = true;
        }
        foreach (var s in strokes)
        {
            var p = s.Points;
            int segments = s.Closed ? p.Count : p.Count - 1;
            for (int k = 0; k < segments; k++)
            {
                var (a, b) = (p[k], p[(k + 1) % p.Count]);
                int steps = Math.Max(1, (int)Math.Ceiling(4 * Math.Max(Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y))));
                (int X, int Y) last = ((int)Math.Floor(a.X), (int)Math.Floor(a.Y));
                for (int t = 0; t <= steps; t++)
                {
                    double x = a.X + (b.X - a.X) * t / steps, y = a.Y + (b.Y - a.Y) * t / steps;
                    (int X, int Y) at = ((int)Math.Floor(x), (int)Math.Floor(y));
                    // A diagonal step gets the corner between too.
                    if (at.X != last.X && at.Y != last.Y) Mark(at.X + 0.5, last.Y + 0.5);
                    Mark(x, y);
                    last = at;
                }
            }
        }
        // Spread over the ink but not the walls, then over the walls.
        var (o, reached) = Spread((byte[])pixels.Clone(), w, h, ink, wall);
        var rest = new bool[pixels.Length];
        for (int i = 0; i < rest.Length; i++) rest[i] = ink[i] && !reached[i];
        return Spread(o, w, h, rest, null).Pixels;
    }

    /// <summary>Each <paramref name="todo"/> pixel (but <paramref name="stop"/>'s) takes the value of the nearest one that isn't to do (4-joined steps); returns which have a value.</summary>
    private static (byte[] Pixels, bool[] Done) Spread(byte[] o, int w, int h, bool[] todo, bool[] stop)
    {
        var done = new bool[o.Length];
        var ring = new List<int>();
        for (int i = 0; i < o.Length; i++)
            if (!todo[i]) { done[i] = true; ring.Add(i); }
        while (ring.Count > 0)
        {
            var next = new List<int>();
            foreach (int i in ring)
            {
                int x = i % w, y = i / w;
                void To(int j)
                {
                    if (done[j] || stop != null && stop[j]) return;
                    done[j] = true;
                    o[j] = o[i];
                    next.Add(j);
                }
                if (x > 0) To(i - 1);
                if (y > 0) To(i - w);
                if (x + 1 < w) To(i + 1);
                if (y + 1 < h) To(i + w);
            }
            ring = next;
        }
        return (o, done);
    }

    /// <summary>
    /// The ink's lines: <paramref name="ink"/> marks the ink pixels of <paramref name="pixels"/> (<paramref name="w"/>×<paramref name="h"/>,
    /// <paramref name="scale"/> to a game pixel). Ends facing each other within <paramref name="join"/> game pixels are joined;
    /// each line keeps the fewest points within <paramref name="smooth"/> game pixels of it.
    /// </summary>
    public static List<Stroke> Find(byte[] pixels, int w, int h, bool[] ink, double scale, double join, double smooth)
    {
        var distance = Distances(ink, w, h);
        var skeleton = Skeleton(ink, w, h);
        var lines = Walk(skeleton, w, h);

        // Spurs: short branches off a junction that end within the ink's width of it (thinning leaves them at corners).
        lines.RemoveAll(l => !l.Closed && l.StartsAtNode != l.EndsAtNode
                             && Length(l.Points, w) < Math.Max(scale * 0.75, 2 * distance[l.StartsAtNode ? l.Points[0] : l.Points[^1]]));

        Join(lines, w, join * scale, distance);

        var strokes = new List<Stroke>();
        foreach (var line in lines)
        {
            var pts = line.Points.Select(i => (X: i % w + 0.5, Y: i / w + 0.5)).ToList();
            var widths = line.Points.Select(i => Math.Max(1.0, 2 * distance[i])).ToList();
            Smooth(pts, line.Closed, Math.Max(1, (int)Math.Round(scale / 4)));
            SmoothValues(widths, line.Closed, Math.Max(1, (int)Math.Round(scale / 4)));
            // The ink colour most of its pixels have.
            byte index = line.Points.GroupBy(i => pixels[i]).MaxBy(g => g.Count()).Key;
            // Cut at its corners: a smooth curve through a sharp corner would bow out of the ink. The pieces' round caps
            // overlap there as a round join.
            foreach (var (from, to, closed) in Pieces(pts, line.Closed, Corners(pts, line.Closed, Math.Max(2, (int)Math.Round(scale / 2)))))
            {
                var piecePts = new List<(double X, double Y)>();
                var pieceWidths = new List<double>();
                for (int k = from; k <= to; k++) { piecePts.Add(pts[k % pts.Count]); pieceWidths.Add(widths[k % pts.Count]); }
                var keep = Simplify(piecePts, closed, Math.Max(0.25, smooth * scale));
                strokes.Add(new Stroke([.. keep.Select(k => piecePts[k])], [.. keep.Select(k => pieceWidths[k])], closed, index));
            }
        }
        return strokes;
    }

    /// <summary>Each stroke as a filled shape in its ink colour (shown in <paramref name="rgb"/>'s).</summary>
    public static List<SvgCel.Fill> Fills(IEnumerable<Stroke> strokes, Func<byte, uint> rgb) =>
        [.. strokes.Select(s => new SvgCel.Fill(Outline(s), s.Index, false, rgb(s.Index), false))];

    // ── Distances and thinning ──────────────────────────────────────────────

    /// <summary>Each ink pixel's distance to the nearest pixel that isn't ink, in pixels (3-4 chamfer); 0 off the ink.</summary>
    internal static double[] Distances(bool[] ink, int w, int h)
    {
        const int Big = int.MaxValue / 4;
        var d = new int[w * h];
        for (int i = 0; i < d.Length; i++) d[i] = ink[i] ? Big : 0;
        int At(int x, int y) => x < 0 || y < 0 || x >= w || y >= h ? 0 : d[y * w + x];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (d[i] == 0) continue;
                d[i] = Math.Min(d[i], Math.Min(Math.Min(At(x - 1, y) + 3, At(x, y - 1) + 3), Math.Min(At(x - 1, y - 1) + 4, At(x + 1, y - 1) + 4)));
            }
        for (int y = h - 1; y >= 0; y--)
            for (int x = w - 1; x >= 0; x--)
            {
                int i = y * w + x;
                if (d[i] == 0) continue;
                d[i] = Math.Min(d[i], Math.Min(Math.Min(At(x + 1, y) + 3, At(x, y + 1) + 3), Math.Min(At(x + 1, y + 1) + 4, At(x - 1, y + 1) + 4)));
            }
        // To the nearest centre off the ink: the edge is half a pixel nearer, but a line's middle falls between pixels
        // when it's an even number wide, so a stroke twice this wide covers it either way.
        var o = new double[d.Length];
        for (int i = 0; i < d.Length; i++) o[i] = d[i] / 3.0;
        return o;
    }

    private static readonly int[] Dx = [0, 1, 1, 1, 0, -1, -1, -1], Dy = [-1, -1, 0, 1, 1, 1, 0, -1];

    /// <summary>The ink thinned to lines a pixel wide (Zhang &amp; Suen's two passes, until nothing changes).</summary>
    internal static bool[] Skeleton(bool[] ink, int w, int h)
    {
        var s = (bool[])ink.Clone();
        var live = new List<int>();
        for (int i = 0; i < s.Length; i++) if (s[i]) live.Add(i);
        var gone = new List<int>();
        var n = new bool[8];
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int pass = 0; pass < 2; pass++)
            {
                gone.Clear();
                foreach (int i in live)
                {
                    if (!s[i]) continue;
                    int x = i % w, y = i / w, b = 0;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = x + Dx[k], ny = y + Dy[k];
                        n[k] = nx >= 0 && ny >= 0 && nx < w && ny < h && s[ny * w + nx];
                        if (n[k]) b++;
                    }
                    if (b < 2 || b > 6) continue;
                    int a = 0;
                    for (int k = 0; k < 8; k++) if (!n[k] && n[(k + 1) % 8]) a++;
                    if (a != 1) continue;
                    // n: 0 N, 2 E, 4 S, 6 W.
                    if (pass == 0 ? (n[0] && n[2] && n[4]) || (n[2] && n[4] && n[6]) : (n[0] && n[2] && n[6]) || (n[0] && n[4] && n[6])) continue;
                    gone.Add(i);
                }
                foreach (int i in gone) s[i] = false;
                if (gone.Count > 0) changed = true;
            }
            live.RemoveAll(i => !s[i]);
        }
        return s;
    }

    // ── Lines from the skeleton ─────────────────────────────────────────────

    internal sealed class Line
    {
        public List<int> Points = [];
        public bool Closed, StartsAtNode, EndsAtNode;
    }

    /// <summary>How many separate runs of skeleton pixels there are around <paramref name="i"/>: 1 an end, 2 along a line, 3 or more a junction.</summary>
    internal static int Branches(bool[] s, int w, int h, int i)
    {
        int x = i % w, y = i / w, runs = 0;
        bool On(int k) { int nx = x + Dx[k], ny = y + Dy[k]; return nx >= 0 && ny >= 0 && nx < w && ny < h && s[ny * w + nx]; }
        for (int k = 0; k < 8; k++) if (!On(k) && On((k + 1) % 8)) runs++;
        return runs;
    }

    /// <summary>The runs of skeleton pixels around <paramref name="i"/> (each a list of ring positions 0–7, N first, clockwise).</summary>
    private static List<List<int>> Runs(bool[] s, int w, int h, int i)
    {
        int x = i % w, y = i / w;
        bool On(int k) { int nx = x + Dx[k], ny = y + Dy[k]; return nx >= 0 && ny >= 0 && nx < w && ny < h && s[ny * w + nx]; }
        var runs = new List<List<int>>();
        int first = Enumerable.Range(0, 8).FirstOrDefault(k => !On(k), -1);
        if (first < 0) return [[.. Enumerable.Range(0, 8)]];
        List<int> run = null;
        for (int step = 1; step <= 8; step++)
        {
            int k = (first + step) % 8;
            if (On(k)) { if (run == null) runs.Add(run = []); run.Add(k); }
            else run = null;
        }
        return runs;
    }

    private static int At(int i, int k, int w) => i + Dy[k] * w + Dx[k];

    /// <summary>The pixel a run leads to: its 4-joined one, else its first.</summary>
    private static int Lead(List<int> run, int i, int w) => At(i, run.FirstOrDefault(k => k % 2 == 0, run[0]), w);

    /// <summary>The skeleton walked into lines between its ends and junctions, and its loops.</summary>
    internal static List<Line> Walk(bool[] s, int w, int h)
    {
        var lines = new List<Line>();
        var used = new bool[s.Length];
        var branches = new int[s.Length];
        for (int i = 0; i < s.Length; i++) if (s[i]) branches[i] = Branches(s, w, h, i);
        bool Node(int i) => branches[i] != 2;

        Line From(int start, int first)
        {
            var line = new Line { StartsAtNode = branches[start] > 2 };
            line.Points.Add(start);
            int prev = start, at = first;
            while (true)
            {
                line.Points.Add(at);
                if (Node(at)) { line.EndsAtNode = branches[at] > 2; break; }
                used[at] = true;
                // On along the run that doesn't hold where it came from.
                int next = -1;
                foreach (var run in Runs(s, w, h, at))
                {
                    if (run.Any(k => At(at, k, w) == prev)) continue;
                    next = Lead(run, at, w);
                    break;
                }
                if (next < 0) break;
                if (next == start) { line.Points.Add(start); line.Closed = !Node(start); line.EndsAtNode = branches[start] > 2; break; }
                if (used[next]) break;
                (prev, at) = (at, next);
            }
            return line;
        }

        // From each end and junction along each way out.
        for (int i = 0; i < s.Length; i++)
        {
            if (!s[i] || !Node(i)) continue;
            if (branches[i] == 0) { lines.Add(new Line { Points = [i] }); continue; }
            foreach (var run in Runs(s, w, h, i))
            {
                int j = Lead(run, i, w);
                if (used[j]) continue;
                if (Node(j))
                {
                    // Two nodes side by side: one short line, walked once.
                    if (j > i) lines.Add(new Line { Points = [i, j], StartsAtNode = branches[i] > 2, EndsAtNode = branches[j] > 2 });
                    continue;
                }
                lines.Add(From(i, j));
            }
        }
        // What's left is loops.
        for (int i = 0; i < s.Length; i++)
        {
            if (!s[i] || used[i] || Node(i)) continue;
            var line = From(i, Lead(Runs(s, w, h, i)[0], i, w));
            if (line.Closed && line.Points[^1] == i) line.Points.RemoveAt(line.Points.Count - 1);
            lines.Add(line);
        }
        return lines;
    }

    private static bool IsNeighbour(int a, int b, int w) => a != b && Math.Abs(a % w - b % w) <= 1 && Math.Abs(a / w - b / w) <= 1;

    internal static double Length(List<int> points, int w)
    {
        double length = 0;
        for (int k = 1; k < points.Count; k++)
        {
            int dx = points[k] % w - points[k - 1] % w, dy = points[k] / w - points[k - 1] / w;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
        return length;
    }

    private static double Length(IReadOnlyList<(double X, double Y)> p)
    {
        double length = 0;
        for (int k = 1; k < p.Count; k++) length += Math.Sqrt((p[k].X - p[k - 1].X) * (p[k].X - p[k - 1].X) + (p[k].Y - p[k - 1].Y) * (p[k].Y - p[k - 1].Y));
        return length;
    }

    // ── Joining broken lines ────────────────────────────────────────────────

    /// <summary>
    /// Lines whose free ends face each other within <paramref name="gap"/> pixels joined end to end (closest first); a
    /// line whose own ends meet so becomes a loop. Ends of much different widths aren't joined (a pupil beside an eye's edge).
    /// </summary>
    internal static void Join(List<Line> lines, int w, double gap, double[] distance)
    {
        if (gap <= 0) return;
        (double X, double Y) P(int i) => (i % w, i / w);
        // An end's outward direction: from a few points in to the end.
        (double X, double Y) Out(Line l, bool atEnd)
        {
            int n = l.Points.Count, back = Math.Min(n - 1, 6);
            var a = P(atEnd ? l.Points[n - 1] : l.Points[0]);
            var b = P(atEnd ? l.Points[n - 1 - back] : l.Points[back]);
            double dx = a.X - b.X, dy = a.Y - b.Y, d = Math.Sqrt(dx * dx + dy * dy);
            return d < 1e-9 ? (0, 0) : (dx / d, dy / d);
        }
        // An end's width: the ink's, a few points in.
        double Width(Line l, bool atEnd)
        {
            int n = l.Points.Count, m = Math.Min(n, 6);
            double most = 0;
            for (int k = 0; k < m; k++) most = Math.Max(most, distance[atEnd ? l.Points[n - 1 - k] : l.Points[k]]);
            return Math.Max(0.5, most);
        }
        while (true)
        {
            double best = double.MaxValue;
            (Line A, bool AEnd, Line B, bool BEnd) pick = default;
            var ends = new List<(Line L, bool End)>();
            foreach (var l in lines)
            {
                if (l.Closed) continue;
                if (!l.StartsAtNode) ends.Add((l, false));
                if (!l.EndsAtNode && l.Points.Count > 1) ends.Add((l, true));
            }
            for (int i = 0; i < ends.Count; i++)
                for (int j = i + 1; j < ends.Count; j++)
                {
                    var (a, ae) = ends[i];
                    var (b, be) = ends[j];
                    var pa = P(ae ? a.Points[^1] : a.Points[0]);
                    var pb = P(be ? b.Points[^1] : b.Points[0]);
                    double dx = pb.X - pa.X, dy = pb.Y - pa.Y, d = Math.Sqrt(dx * dx + dy * dy);
                    // Thinning takes about half the ink's width off each end, so that's added to the gap allowed.
                    double wa = Width(a, ae), wb = Width(b, be);
                    if (d > gap + wa + wb) continue;
                    if (Math.Min(wa, wb) < 0.6 * Math.Max(wa, wb)) continue;
                    // A line joined to itself only when it's long enough to make a loop round the gap.
                    if (a == b && a.Points.Count < 4 * Math.Max(d, 2)) continue;
                    double face = 1;
                    if (d > 1.5)
                    {
                        var oa = Out(a, ae);
                        var ob = Out(b, be);
                        double fa = (oa.X * dx + oa.Y * dy) / d, fb = -(ob.X * dx + ob.Y * dy) / d;
                        if (fa < 0.5 || fb < 0.5) continue;
                        face = (fa + fb) / 2;
                    }
                    double score = d * (2 - face);
                    if (score < best) (best, pick) = (score, (a, ae, b, be));
                }
            if (pick.A == null) return;
            var (A, AEnd, B, BEnd) = pick;
            if (A == B) { A.Closed = true; continue; }
            // A's free end last, then B from its free end on.
            if (!AEnd) { A.Points.Reverse(); (A.StartsAtNode, A.EndsAtNode) = (A.EndsAtNode, A.StartsAtNode); }
            var bPoints = BEnd ? Enumerable.Reverse(B.Points) : B.Points;
            bool bFar = BEnd ? B.StartsAtNode : B.EndsAtNode;
            A.Points.AddRange(bPoints);
            A.EndsAtNode = bFar;
            lines.Remove(B);
        }
    }

    // ── Smoothing and simplifying ───────────────────────────────────────────

    /// <summary>How sharp a turn is a corner: the angle between the line's way in and way out, a few points either side.</summary>
    private const double CornerTurn = 55 * Math.PI / 180;

    /// <summary>
    /// The line's corners (by index): where it turns more than <see cref="CornerTurn"/> between the <paramref name="m"/>
    /// points before and after, sharpest first within that reach. A small circle turns gently over that reach and has none.
    /// </summary>
    private static List<int> Corners(List<(double X, double Y)> p, bool closed, int m)
    {
        int n = p.Count;
        var turn = new double[n];
        if (n < 2 * m + 1) return [];
        for (int k = 0; k < n; k++)
        {
            int a = k - m, b = k + m;
            if (!closed && (a < 0 || b >= n)) continue;
            var pa = p[(a + n) % n];
            var pb = p[b % n];
            double ix = p[k].X - pa.X, iy = p[k].Y - pa.Y, ox = pb.X - p[k].X, oy = pb.Y - p[k].Y;
            double li = Math.Sqrt(ix * ix + iy * iy), lo = Math.Sqrt(ox * ox + oy * oy);
            if (li < 1e-9 || lo < 1e-9) continue;
            turn[k] = Math.Acos(Math.Clamp((ix * ox + iy * oy) / (li * lo), -1, 1));
        }
        var corners = new List<int>();
        for (int k = 0; k < n; k++)
        {
            if (turn[k] <= CornerTurn) continue;
            // The sharpest within m either side.
            bool most = true;
            for (int d = -m; d <= m && most; d++)
            {
                if (d == 0) continue;
                int j = k + d;
                if (closed) j = (j % n + n) % n;
                else if (j < 0 || j >= n) continue;
                most = turn[j] < turn[k] || turn[j] == turn[k] && j > k;
            }
            if (most) corners.Add(k);
        }
        return corners;
    }

    /// <summary>The line cut at its corners into pieces (first and last index; a loop's may run past its end and wrap), and whether a piece is a loop.</summary>
    private static List<(int From, int To, bool Closed)> Pieces(List<(double X, double Y)> p, bool closed, List<int> corners)
    {
        int n = p.Count;
        if (corners.Count == 0) return [(0, n - 1, closed)];
        var pieces = new List<(int, int, bool)>();
        if (closed)
        {
            // From corner to corner, round the loop.
            for (int c = 0; c < corners.Count; c++)
            {
                int from = corners[c], to = c + 1 < corners.Count ? corners[c + 1] : corners[0] + n;
                pieces.Add((from, to, false));
            }
            return pieces;
        }
        int start = 0;
        foreach (int c in corners)
        {
            pieces.Add((start, c, false));
            start = c;
        }
        pieces.Add((start, n - 1, false));
        return pieces;
    }

    /// <summary>Each point moved toward the average of its neighbours, <paramref name="passes"/> times (a line's ends stay).</summary>
    private static void Smooth(List<(double X, double Y)> p, bool closed, int passes)
    {
        int n = p.Count;
        if (n < 3) return;
        for (int pass = 0; pass < passes; pass++)
        {
            var q = p.ToArray();
            for (int k = 0; k < n; k++)
            {
                if (!closed && (k == 0 || k == n - 1)) continue;
                var a = q[(k - 1 + n) % n];
                var b = q[(k + 1) % n];
                p[k] = ((a.X + 2 * q[k].X + b.X) / 4, (a.Y + 2 * q[k].Y + b.Y) / 4);
            }
        }
    }

    private static void SmoothValues(List<double> v, bool closed, int radius)
    {
        int n = v.Count;
        if (n < 3) return;
        var q = v.ToArray();
        for (int k = 0; k < n; k++)
        {
            double sum = 0;
            int count = 0;
            for (int d = -radius; d <= radius; d++)
            {
                int j = k + d;
                if (closed) j = ((j % n) + n) % n;
                else if (j < 0 || j >= n) continue;
                sum += q[j];
                count++;
            }
            v[k] = sum / count;
        }
    }

    /// <summary>The points kept (by index) so that the line through them stays within <paramref name="tolerance"/> of every point (Douglas–Peucker).</summary>
    private static List<int> Simplify(List<(double X, double Y)> p, bool closed, double tolerance)
    {
        int n = p.Count;
        if (n <= 2) return [.. Enumerable.Range(0, n)];
        var keep = new bool[n];
        void Split(int i, int j)
        {
            if (j <= i + 1) return;
            double dx = p[j].X - p[i].X, dy = p[j].Y - p[i].Y, len = Math.Sqrt(dx * dx + dy * dy);
            int far = -1;
            double most = -1;
            for (int k = i + 1; k < j; k++)
            {
                double ex = p[k].X - p[i].X, ey = p[k].Y - p[i].Y;
                double d = len < 1e-9 ? Math.Sqrt(ex * ex + ey * ey) : Math.Abs(ex * dy - ey * dx) / len;
                if (d > most) (most, far) = (d, k);
            }
            if (most <= tolerance) return;
            keep[far] = true;
            Split(i, far);
            Split(far, j);
        }
        if (closed)
        {
            // A loop from its first point to the point farthest from it, and back round.
            int far = 0;
            double most = -1;
            for (int k = 1; k < n; k++)
            {
                double d = (p[k].X - p[0].X) * (p[k].X - p[0].X) + (p[k].Y - p[0].Y) * (p[k].Y - p[0].Y);
                if (d > most) (most, far) = (d, k);
            }
            keep[0] = keep[far] = true;
            Split(0, far);
            var tail = p.Skip(far).Append(p[0]).ToList();
            var tailKeep = Simplify(tail, false, tolerance);
            foreach (int k in tailKeep) if (k < tail.Count - 1) keep[far + k] = true;
        }
        else
        {
            keep[0] = keep[n - 1] = true;
            Split(0, n - 1);
        }
        var kept = new List<int>();
        for (int k = 0; k < n; k++) if (keep[k]) kept.Add(k);
        // A loop needs three points to have an inside.
        if (closed && kept.Count < 3) return [0, n / 3, 2 * n / 3];
        return kept;
    }

    // ── The stroke's shape ──────────────────────────────────────────────────

    private const double Kappa = 0.5522847498;

    /// <summary>
    /// The stroke's outline: through its points by cubics whose tangents run from the point before to the point after,
    /// offset to each side by half the width there, with round caps (a loop: its two sides, one each way round).
    /// </summary>
    private static List<SvgCel.Segment> Outline(Stroke s)
    {
        var p = s.Points;
        int n = p.Count;
        var path = new List<SvgCel.Segment>();
        if (n == 1 || Length(p) < 1e-6)
        {
            Circle(path, p[0], Math.Max(0.5, s.Widths.Max() / 2));
            return path;
        }
        // Tangents (unit) at each point.
        var t = new (double X, double Y)[n];
        for (int k = 0; k < n; k++)
        {
            var a = s.Closed ? p[(k - 1 + n) % n] : p[Math.Max(0, k - 1)];
            var b = s.Closed ? p[(k + 1) % n] : p[Math.Min(n - 1, k + 1)];
            double dx = b.X - a.X, dy = b.Y - a.Y, d = Math.Sqrt(dx * dx + dy * dy);
            t[k] = d < 1e-9 ? (1, 0) : (dx / d, dy / d);
        }
        (double X, double Y) Side(int k, double sign)
        {
            double r = s.Widths[k] / 2 * sign;
            return (p[k].X - t[k].Y * r, p[k].Y + t[k].X * r);
        }
        int segments = s.Closed ? n : n - 1;
        double Span(int k) { var a = p[k]; var b = p[(k + 1) % n]; return Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)) / 3; }
        void Forward(double sign)
        {
            for (int k = 0; k < segments; k++)
            {
                int j = (k + 1) % n;
                double l = Span(k);
                var a = Side(k, sign);
                var b = Side(j, sign);
                path.Add(new SvgCel.Segment(SvgCel.Op.Cubic, a.X + t[k].X * l, a.Y + t[k].Y * l, b.X - t[j].X * l, b.Y - t[j].Y * l, b.X, b.Y));
            }
        }
        void Backward(double sign)
        {
            for (int k = segments - 1; k >= 0; k--)
            {
                int j = (k + 1) % n;
                double l = Span(k);
                var a = Side(k, sign);
                var b = Side(j, sign);
                path.Add(new SvgCel.Segment(SvgCel.Op.Cubic, b.X - t[j].X * l, b.Y - t[j].Y * l, a.X + t[k].X * l, a.Y + t[k].Y * l, a.X, a.Y));
            }
        }
        if (s.Closed)
        {
            var start = Side(0, 1);
            path.Add(new SvgCel.Segment(SvgCel.Op.Move, start.X, start.Y));
            Forward(1);
            path.Add(new SvgCel.Segment(SvgCel.Op.Close));
            var other = Side(0, -1);
            path.Add(new SvgCel.Segment(SvgCel.Op.Move, other.X, other.Y));
            Backward(-1);
            path.Add(new SvgCel.Segment(SvgCel.Op.Close));
            return path;
        }
        var l0 = Side(0, 1);
        path.Add(new SvgCel.Segment(SvgCel.Op.Move, l0.X, l0.Y));
        Forward(1);
        Cap(path, p[n - 1], t[n - 1], s.Widths[n - 1] / 2);
        Backward(-1);
        Cap(path, p[0], (-t[0].X, -t[0].Y), s.Widths[0] / 2);
        path.Add(new SvgCel.Segment(SvgCel.Op.Close));
        return path;
    }

    /// <summary>A round cap at <paramref name="c"/> facing <paramref name="d"/>: from the left side (+normal) round to the right.</summary>
    internal static void Cap(List<SvgCel.Segment> path, (double X, double Y) c, (double X, double Y) d, double r)
    {
        // The side the cap starts from: d turned a quarter (the same side Outline's +1 is for a forward tangent).
        var nx = -d.Y; var ny = d.X;
        double k = r * Kappa;
        (double X, double Y) from = (c.X + nx * r, c.Y + ny * r), tip = (c.X + d.X * r, c.Y + d.Y * r), to = (c.X - nx * r, c.Y - ny * r);
        path.Add(new SvgCel.Segment(SvgCel.Op.Cubic, from.X + d.X * k, from.Y + d.Y * k, tip.X + nx * k, tip.Y + ny * k, tip.X, tip.Y));
        path.Add(new SvgCel.Segment(SvgCel.Op.Cubic, tip.X - nx * k, tip.Y - ny * k, to.X + d.X * k, to.Y + d.Y * k, to.X, to.Y));
    }

    internal static void Circle(List<SvgCel.Segment> path, (double X, double Y) c, double r)
    {
        path.Add(new SvgCel.Segment(SvgCel.Op.Move, c.X + r, c.Y));
        Cap(path, c, (0, -1), r);
        Cap(path, c, (0, 1), r);
        path.Add(new SvgCel.Segment(SvgCel.Op.Close));
    }
}
