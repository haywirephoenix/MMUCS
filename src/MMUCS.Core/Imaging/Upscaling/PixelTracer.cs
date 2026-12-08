using System;
using System.Collections.Generic;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// Upscales pixel art by tracing it: every colour becomes shapes with smooth outlines, drawn at the scale with
/// anti-aliased edges, so the picture looks like a vector drawing (an SVG) rather than enlarged pixels. Written for
/// MMUCS after the idea of Kopf &amp; Lischinski's "Depixelizing Pixel Art" (2011), simplified for the game's flat-colour
/// art:
/// <list type="number">
/// <item><b>Which pixels touch.</b> Pixels of exactly one colour join their neighbours of the same colour. Across a
/// corner, two pixels of a colour that meet only diagonally join too (a diagonal line stays one line) unless the other
/// diagonal also joins; where both do (a checkerboard), the one that is a thin line or a lone pixel wins: the
/// "islands" and "sparse pixels" tests of the paper.</item>
/// <item><b>Cell shapes.</b> Where a diagonal joins, the two pixels beside it lose their corner to it: the corner is
/// cut by the 45° line between the midpoints of the pixel's sides. A staircase of single pixels becomes a straight
/// diagonal; a lone pixel an octagon.</item>
/// <item><b>Outlines.</b> The boundaries between colours are chained into curves, from one meeting of three colours
/// to the next (or round in a loop), and smoothed by corner cutting (Chaikin), the meeting points kept where they are
/// so the shapes on both sides of a curve share it exactly and never leave a gap. A corner with straight sides at
/// least <see cref="StraightRun"/> long both ways stays sharp, so boxes stay boxes; so does the picture's own edge,
/// where shapes are cut off square.</item>
/// <item><b>Drawing.</b> Each colour's shapes are filled (non-zero winding) at <see cref="Samples"/>² samples an
/// output pixel, and each output pixel is the average of its samples, premultiplied, so edges come out
/// anti-aliased, transparency included.</item>
/// </list>
/// What the paper does and this leaves out: similar (not equal) colours joining, its "curves" test, optimizing the
/// curves' positions, and diffusing colour across shapes. The game's icons are flat colours, where these matter least.
/// </summary>
public static class PixelTracer
{
    /// <summary>Samples per output pixel, each way, for anti-aliasing.</summary>
    private const int Samples = 4;
    /// <summary>Times the outlines are corner-cut: each doubles their points and rounds them more.</summary>
    private const int SmoothingPasses = 3;
    /// <summary>A corner whose straight sides both run at least this far (in game pixels) stays sharp.</summary>
    private const double StraightRun = 2.5;
    /// <summary>The "islands" test's weight: a diagonal whose loss would leave a pixel joined to nothing.</summary>
    private const int IslandWeight = 5;
    /// <summary>The "sparse pixels" test counts colours in a window this wide round the crossing.</summary>
    private const int SparseWindow = 8;

    private readonly record struct Point(double X, double Y);

    /// <summary><paramref name="argb"/> (0xAARRGGBB, <paramref name="width"/> × <paramref name="height"/>) traced and
    /// drawn <paramref name="scale"/> times as large.</summary>
    public static uint[] Scale(uint[] argb, int width, int height, int scale)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan<int>(scale, 1);
        if (argb.Length != width * height) throw new ArgumentException("the pixels don't fill the size");
        var picture = new Picture(argb, width, height);
        var chains = picture.Chains();
        foreach (var chain in chains) chain.Smooth();
        return picture.Draw(chains, scale);
    }

    /// <summary>
    /// One boundary between two colours, as the tracer finds it before smoothing: its control points (in the picture's
    /// pixels, 0,0 its top-left corner), which of them stay put (<see cref="Fixed"/>: the junctions at an open boundary's
    /// ends, the sharp corners), whether it closes on itself, and the colours on either side (<see cref="Left"/> on the
    /// left-hand normal (−dy, dx) of its direction; 0 for transparent). Smoothing it endlessly (Chaikin's limit) gives
    /// the quadratic B-spline of its points with each fixed point doubled, which is what <see cref="Scale"/> draws
    /// three passes of.
    /// </summary>
    public sealed record Boundary(IReadOnlyList<(double X, double Y)> Points, IReadOnlyList<bool> Fixed, bool Closed, uint Left, uint Right);

    /// <summary>
    /// The boundaries between the colours of <paramref name="argb"/> (<paramref name="width"/> × <paramref name="height"/>),
    /// unsmoothed (<see cref="Boundary"/>), for drawing them as curves elsewhere (an SVG). As in <see cref="Scale"/>, a
    /// shape that runs off the picture is cut off square a pixel beyond its edge.
    /// </summary>
    public static List<Boundary> Boundaries(uint[] argb, int width, int height)
    {
        if (argb.Length != width * height) throw new ArgumentException("the pixels don't fill the size");
        var picture = new Picture(argb, width, height);
        var list = new List<Boundary>();
        foreach (var chain in picture.Chains())
        {
            var points = new List<(double, double)>(chain.Points.Count);
            foreach (var p in chain.Points) points.Add((p.X - Picture.Pad, p.Y - Picture.Pad));
            list.Add(new Boundary(points, chain.Fixed, chain.Closed, picture.Colours[chain.Left], picture.Colours[chain.Right]));
        }
        return list;
    }

    /// <summary>The picture padded by <see cref="Pad"/>: a ring of its own edge pixels repeated (so a shape that runs
    /// off the picture is cut off square there, not rounded), then a transparent ring (so every shape is closed). Its
    /// colours are regions (0 is transparent, whatever its colour channels), and the corners where diagonals join.</summary>
    private sealed class Picture
    {
        public const int Pad = 2;
        public readonly int W, H, Width, Height;
        /// <summary>Each padded pixel's region.</summary>
        public readonly int[] Region;
        /// <summary>Each region's colour, 0 for transparent.</summary>
        public readonly List<uint> Colours = [0];
        /// <summary>Per corner of the pixel grid ((W + 1) × (H + 1)): 0, or 1 when its top-left and bottom-right
        /// pixels join, 2 when its top-right and bottom-left do.</summary>
        private readonly byte[] diagonal;

        public Picture(uint[] argb, int width, int height)
        {
            Width = width;
            Height = height;
            W = width + 2 * Pad;
            H = height + 2 * Pad;
            Region = new int[W * H];
            var ids = new Dictionary<uint, int>();
            for (int y = -1; y <= height; y++)
            for (int x = -1; x <= width; x++)
            {
                uint c = argb[Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)];
                if (c >> 24 == 0) continue;
                if (!ids.TryGetValue(c, out int id))
                {
                    ids[c] = id = Colours.Count;
                    Colours.Add(c);
                }
                Region[(y + Pad) * W + x + Pad] = id;
            }
            diagonal = new byte[(W + 1) * (H + 1)];
            for (int cy = 1; cy < H; cy++)
            for (int cx = 1; cx < W; cx++)
                diagonal[cy * (W + 1) + cx] = JoinAcross(cx, cy);
        }

        private int At(int x, int y) => x < 0 || y < 0 || x >= W || y >= H ? 0 : Region[y * W + x];

        /// <summary>Which diagonal joins at the grid corner (cx, cy), between pixels  A B / C D.</summary>
        private byte JoinAcross(int cx, int cy)
        {
            int a = At(cx - 1, cy - 1), b = At(cx, cy - 1), c = At(cx - 1, cy), d = At(cx, cy);
            bool ad = a == d, bc = b == c;
            if (ad && bc) return a == b ? (byte)0 : Crossing(cx, cy, a, b);
            return ad ? (byte)1 : bc ? (byte)2 : (byte)0;
        }

        /// <summary>Both diagonals join (a checkerboard of colours <paramref name="ad"/> and <paramref name="bc"/>): keep
        /// the one that is a lone pixel's only join, else the one whose colour is rarer nearby; neither when tied.</summary>
        private byte Crossing(int cx, int cy, int ad, int bc)
        {
            int Joins(int x, int y)
            {
                int n = 0, r = At(x, y);
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if ((dx != 0 || dy != 0) && At(x + dx, y + dy) == r) n++;
                return n;
            }
            int first = 0, second = 0;
            if (Joins(cx - 1, cy - 1) == 1 || Joins(cx, cy) == 1) first += IslandWeight;
            if (Joins(cx, cy - 1) == 1 || Joins(cx - 1, cy) == 1) second += IslandWeight;
            int countAd = 0, countBc = 0;
            for (int y = cy - SparseWindow / 2; y < cy + SparseWindow / 2; y++)
            for (int x = cx - SparseWindow / 2; x < cx + SparseWindow / 2; x++)
            {
                int r = At(x, y);
                if (r == ad) countAd++;
                else if (r == bc) countBc++;
            }
            if (countAd < countBc) first += countBc - countAd;
            else second += countAd - countBc;
            return first > second ? (byte)1 : second > first ? (byte)2 : (byte)0;
        }

        // --- Outlines ---------------------------------------------------------------------------------------------

        /// <summary>A point of the outline graph: a pixel side's middle, a grid corner, or a cut corner's point (a
        /// quarter pixel in from the corner, toward the pixel that lost it).</summary>
        private readonly record struct Vertex(Point At, bool Cut, Point Corner);

        private sealed class Edge(int a, int b, int p1, int p2)
        {
            public readonly int A = a, B = b, P1 = p1, P2 = p2;
            public bool Used;
        }

        private readonly List<Vertex> vertices = [];
        private readonly Dictionary<(int, int), int> vertexAt = [];

        private int VertexAt(Point p, bool cut = false, Point corner = default)
        {
            var key = ((int)Math.Round(p.X * 4), (int)Math.Round(p.Y * 4));
            if (vertexAt.TryGetValue(key, out int v)) return v;
            vertices.Add(new Vertex(p, cut, corner));
            return vertexAt[key] = vertices.Count - 1;
        }

        /// <summary>The vertex where the side of the grid corner (cx, cy) toward <paramref name="side"/> (0 up, 1 right,
        /// 2 down, 3 left) ends at the corner: the corner itself, or the cut point of the pixel that lost it.</summary>
        private int CornerVertex(int cx, int cy, int side)
        {
            var corner = new Point(cx, cy);
            byte d = cx <= 0 || cy <= 0 || cx >= W || cy >= H ? (byte)0 : diagonal[cy * (W + 1) + cx];
            if (d == 0) return VertexAt(corner);
            // A–D join: B (up, right sides) and C (left, down) are cut. B–C: A (up, left) and D (right, down).
            (double dx, double dy) = d == 1
                ? side is 0 or 1 ? (0.25, -0.25) : (-0.25, 0.25)
                : side is 0 or 3 ? (-0.25, -0.25) : (0.25, 0.25);
            return VertexAt(new Point(cx + dx, cy + dy), true, corner);
        }

        /// <summary>The boundaries between regions, chained from junction to junction (or round in a loop).</summary>
        public List<Chain> Chains()
        {
            var edges = new List<Edge>();
            void Side(int p1, int p2, Point middle, int endA, int endB)
            {
                if (Region[p1] == Region[p2]) return;
                int m = VertexAt(middle);
                edges.Add(new Edge(endA, m, p1, p2));
                edges.Add(new Edge(m, endB, p1, p2));
            }
            for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                // The side to the right: down from corner (x+1, y), whose "down" side it is, to (x+1, y+1), whose "up".
                if (x + 1 < W) Side(y * W + x, y * W + x + 1, new Point(x + 1, y + 0.5), CornerVertex(x + 1, y, 2), CornerVertex(x + 1, y + 1, 0));
                // The side below: from corner (x, y+1) ("right") to (x+1, y+1) ("left").
                if (y + 1 < H) Side(y * W + x, (y + 1) * W + x, new Point(x + 0.5, y + 1), CornerVertex(x, y + 1, 1), CornerVertex(x + 1, y + 1, 3));
            }

            var at = new List<int>[vertices.Count];
            for (int i = 0; i < at.Length; i++) at[i] = [];
            for (int e = 0; e < edges.Count; e++)
            {
                at[edges[e].A].Add(e);
                at[edges[e].B].Add(e);
            }

            var chains = new List<Chain>();
            Chain Walk(int start, int e)
            {
                var path = new List<int> { start };
                int v = start, first = e;
                while (true)
                {
                    edges[e].Used = true;
                    v = edges[e].A == v ? edges[e].B : edges[e].A;
                    path.Add(v);
                    if (at[v].Count != 2 || v == start) break;
                    int next = at[v][0] == e ? at[v][1] : at[v][0];
                    if (edges[next].Used) break;
                    e = next;
                }
                // Round in a loop only from a point on it; a chain from a junction back to itself keeps it fixed.
                return MakeChain(path, edges[first], at[start].Count == 2 && path[0] == path[^1]);
            }
            for (int v = 0; v < vertices.Count; v++)
                if (at[v].Count != 2)
                    foreach (int e in at[v])
                        if (!edges[e].Used) chains.Add(Walk(v, e));
            for (int e = 0; e < edges.Count; e++)
                if (!edges[e].Used) chains.Add(Walk(edges[e].A, e));
            return chains;
        }

        private Chain MakeChain(List<int> path, Edge first, bool closed)
        {
            var points = new List<Point>(path.Count);
            var fixedAt = new List<bool>(path.Count);
            for (int i = 0; i < path.Count; i++)
            {
                points.Add(vertices[path[i]].At);
                fixedAt.Add(!closed && (i == 0 || i == path.Count - 1)); // junctions stay put
            }
            if (closed)
            {
                points.RemoveAt(points.Count - 1);
                fixedAt.RemoveAt(fixedAt.Count - 1);
                path.RemoveAt(path.Count - 1);
            }
            SharpenCorners(points, fixedAt, path, closed);

            // The region on the left-hand normal (−dy, dx) of the first edge's direction along the chain.
            var p = points[0];
            var q = points[1];
            double nx = -(q.Y - p.Y), ny = q.X - p.X;
            var mid = new Point((p.X + q.X) / 2, (p.Y + q.Y) / 2);
            int x1 = first.P1 % W, y1 = first.P1 / W;
            bool p1OnNormal = nx * (x1 + 0.5 - mid.X) + ny * (y1 + 0.5 - mid.Y) > 0;
            int r1 = Region[first.P1], r2 = Region[first.P2];
            return new Chain(points, fixedAt, closed, p1OnNormal ? r1 : r2, p1OnNormal ? r2 : r1);
        }

        /// <summary>A cut corner whose straight sides both run <see cref="StraightRun"/> or more, at right angles, gets
        /// its corner back and is kept sharp.</summary>
        private void SharpenCorners(List<Point> points, List<bool> fixedAt, List<int> path, bool closed)
        {
            int n = points.Count;
            for (int i = 0; i < n; i++)
            {
                var v = vertices[path[i]];
                if (!v.Cut) continue;
                if (!closed && (i < 2 || i > n - 3)) continue;
                // The cut point sits between two side middles (i−1, i+1); the straight sides run on from them.
                int Index(int k) => ((k % n) + n) % n;
                var (inLength, inDir) = Run(points, Index(i - 1), -1, closed);
                var (outLength, outDir) = Run(points, Index(i + 1), +1, closed);
                // The runs start at the side middles, half a pixel from the corner.
                if (inLength + 0.5 < StraightRun || outLength + 0.5 < StraightRun) continue;
                if (Math.Abs(inDir.X * outDir.X + inDir.Y * outDir.Y) > 1e-6) continue; // not at right angles
                points[i] = v.Corner;
                fixedAt[i] = true;
            }
        }

        /// <summary>How far the straight, axis-aligned run goes from point <paramref name="from"/>, stepping by
        /// <paramref name="step"/>, and its direction (unit, pointing away from the corner).</summary>
        private static (double Length, Point Direction) Run(List<Point> points, int from, int step, bool closed)
        {
            int n = points.Count;
            int Next(int k) => closed ? ((k + step) % n + n) % n : k + step;
            bool Inside(int k) => closed || (k >= 0 && k < n);
            int j = Next(from);
            if (!Inside(j)) return (0, default);
            double dx = points[j].X - points[from].X, dy = points[j].Y - points[from].Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len == 0 || (Math.Abs(dx) > 1e-9 && Math.Abs(dy) > 1e-9)) return (0, default);
            var dir = new Point(dx / len, dy / len);
            double total = len;
            int k = j;
            for (int guard = 0; guard < n; guard++)
            {
                int m = Next(k);
                if (!Inside(m) || m == from) break;
                double ex = points[m].X - points[k].X, ey = points[m].Y - points[k].Y;
                double el = Math.Sqrt(ex * ex + ey * ey);
                if (el == 0 || Math.Abs(ex / el - dir.X) > 1e-6 || Math.Abs(ey / el - dir.Y) > 1e-6) break;
                total += el;
                k = m;
            }
            return (total, dir);
        }

        // --- Drawing ----------------------------------------------------------------------------------------------

        /// <summary>Fills each region's shapes at the samples and averages them into the output.</summary>
        public uint[] Draw(List<Chain> chains, int scale)
        {
            int ow = Width * scale, oh = Height * scale;
            int sw = ow * Samples, sh = oh * Samples;
            var label = new int[sw * sh];
            Array.Fill(label, -1);
            // Each region's outline segments, all turned so the region is on their left-hand normal.
            var segments = new List<(Point A, Point B)>[Colours.Count];
            for (int r = 0; r < segments.Length; r++) segments[r] = [];
            foreach (var chain in chains)
            {
                var pts = chain.Points;
                int count = chain.Closed ? pts.Count : pts.Count - 1;
                for (int i = 0; i < count; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % pts.Count];
                    segments[chain.Left].Add((a, b));
                    segments[chain.Right].Add((b, a));
                }
            }
            // Sample (sx, sy) is at padded-picture point (Pad + (sx + ½) / (scale · Samples), the same down).
            double toSource = 1.0 / (scale * Samples);
            var crossings = new List<(double X, int Wind)>();
            for (int r = 0; r < segments.Length; r++)
            {
                if (r == 0 || segments[r].Count == 0) continue; // transparent is what's left
                for (int sy = 0; sy < sh; sy++)
                {
                    double y = Pad + (sy + 0.5) * toSource;
                    crossings.Clear();
                    foreach (var (a, b) in segments[r])
                    {
                        if ((a.Y <= y) == (b.Y <= y)) continue;
                        double x = a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X);
                        crossings.Add((x, a.Y < b.Y ? 1 : -1));
                    }
                    if (crossings.Count == 0) continue;
                    crossings.Sort((p, q) => p.X.CompareTo(q.X));
                    int wind = 0;
                    for (int c = 0; c < crossings.Count - 1; c++)
                    {
                        wind += crossings[c].Wind;
                        if (wind == 0) continue;
                        // Samples whose x lies between this crossing and the next.
                        int from = Math.Max(0, (int)Math.Ceiling((crossings[c].X - Pad) / toSource - 0.5));
                        int to = Math.Min(sw - 1, (int)Math.Floor((crossings[c + 1].X - Pad) / toSource - 0.5));
                        for (int sx = from; sx <= to; sx++)
                            if (label[sy * sw + sx] < 0) label[sy * sw + sx] = r;
                    }
                }
            }

            var output = new uint[ow * oh];
            for (int oy = 0; oy < oh; oy++)
            for (int ox = 0; ox < ow; ox++)
            {
                double r = 0, g = 0, b = 0, a = 0;
                for (int qy = 0; qy < Samples; qy++)
                for (int qx = 0; qx < Samples; qx++)
                {
                    int sx = ox * Samples + qx, sy = oy * Samples + qy;
                    int region = label[sy * sw + sx];
                    if (region < 0) region = 0;
                    uint c = Colours[region];
                    double ca = (c >> 24) / 255.0;
                    r += ((c >> 16) & 0xFF) * ca;
                    g += ((c >> 8) & 0xFF) * ca;
                    b += (c & 0xFF) * ca;
                    a += ca;
                }
                const double N = Samples * Samples;
                if (a <= 0) continue;
                static uint Channel(double v) => (uint)Math.Clamp((int)Math.Round(v), 0, 255);
                output[oy * ow + ox] = (Channel(a / N * 255) << 24) | (Channel(r / a) << 16) | (Channel(g / a) << 8) | Channel(b / a);
            }
            return output;
        }
    }

    /// <summary>One boundary between two regions: <see cref="Left"/> on the left-hand normal (−dy, dx) of its
    /// direction, <see cref="Right"/> on the other side. Its fixed points (the junctions at its ends, sharp corners)
    /// stay where they are when it is smoothed.</summary>
    private sealed class Chain(List<Point> points, List<bool> fixedAt, bool closed, int left, int right)
    {
        public List<Point> Points { get; private set; } = points;
        public readonly bool Closed = closed;
        public readonly int Left = left, Right = right;
        private List<bool> fixedAt = fixedAt;

        /// <summary>Which of <see cref="Points"/> stay put when it's smoothed.</summary>
        public IReadOnlyList<bool> Fixed => fixedAt;

        /// <summary>Chaikin's corner cutting, <see cref="SmoothingPasses"/> times: each segment's points at ¼ and ¾
        /// replace its ends, except at fixed points.</summary>
        public void Smooth()
        {
            for (int pass = 0; pass < SmoothingPasses; pass++)
            {
                int n = Points.Count;
                if (n < 3) return;
                var next = new List<Point>(n * 2);
                var nextFixed = new List<bool>(n * 2);
                int segments = Closed ? n : n - 1;
                for (int i = 0; i < segments; i++)
                {
                    var a = Points[i];
                    var b = Points[(i + 1) % n];
                    bool fa = fixedAt[i];
                    if (fa) { next.Add(a); nextFixed.Add(true); }
                    next.Add(new Point(0.75 * a.X + 0.25 * b.X, 0.75 * a.Y + 0.25 * b.Y));
                    nextFixed.Add(false);
                    next.Add(new Point(0.25 * a.X + 0.75 * b.X, 0.25 * a.Y + 0.75 * b.Y));
                    nextFixed.Add(false);
                }
                if (!Closed && fixedAt[n - 1]) { next.Add(Points[n - 1]); nextFixed.Add(true); }
                Points = next;
                fixedAt = nextFixed;
            }
        }
    }
}
