using System;
using System.Collections.Generic;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// Upscales pixel art after Kopf and Lischinski's "Depixelizing Pixel Art" (SIGGRAPH 2011): written for MMUCS from the
/// paper's idea, not from its code. It doesn't blend or invent colours; it decides which pixels belong together and gives
/// each pixel a smooth shape, so a one-pixel line stays one unbroken line and a one-pixel pupil a round dot.
/// <list type="number">
/// <item>A similarity graph: each pixel joined to those of its 8 neighbours whose colour is near (YUV, as the paper).</item>
/// <item>Crossings resolved: in a 2×2 block where both diagonals join, a block all of one colour drops both (they say
/// nothing); otherwise the diagonal that's part of a longer curve, joins the sparser colour (in an 8×8 window), or would
/// otherwise leave a pixel joined to nothing (an island) is kept and the other dropped; a tie drops both.</item>
/// <item>Each pixel's square reshaped so the cells of pixels joined across a corner meet along a short edge there, and the
/// others' corners are cut: a planar mesh of every cell, each edge shared by the two cells beside it.</item>
/// <item>The contours (edges between colours that aren't near) smoothed: each point drawn toward its neighbours' middle
/// and pulled back toward where it started (<see cref="Spring"/>, standing in for the paper's positional energy), never
/// more than <see cref="MaxShift"/> from it; where contours meet, the two that run on straightest are smoothed as one; the
/// mesh inside a colour, and between near colours (a ramp's shades), moves with them. A closed contour with no others
/// meeting it (a pupil, a highlight) is then given back its area, so small shapes round off without shrinking.</item>
/// <item>Each cell filled in its own colour at the scale, sampled at the pixels' centres.</item>
/// </list>
/// The paper's last stages (B-splines, its corner patterns, colour diffusion) are left to <see cref="Vector.CelTracer"/>,
/// which fits the curves from the picture and keeps the cel's own colours.
/// </summary>
public static class Depixelizer
{
    /// <summary>How many smoothing steps the contours get.</summary>
    public const int Smoothing = 40;

    /// <summary>How hard each smoothing step pulls a contour's point back toward where it started (0–1): less is smoother.</summary>
    public const double Spring = 0.1;

    /// <summary>How far (game pixels) smoothing may move a point of an edge from where it started.</summary>
    public const double MaxShift = 0.5;

    // Directions: E, SE, S, SW, W, NW, N, NE.
    private static readonly int[] Dx = [1, 1, 0, -1, -1, -1, 0, 1], Dy = [0, 1, 1, 1, 0, -1, -1, -1];
    private const int E = 0, SE = 1, S = 2, SW = 3;

    /// <summary><paramref name="argb"/> (0xAARRGGBB, <paramref name="width"/>×<paramref name="height"/>) at <paramref name="scale"/>× its size.</summary>
    public static uint[] Scale(uint[] argb, int width, int height, int scale, int smoothing = Smoothing)
    {
        if (scale < 1) throw new ArgumentOutOfRangeException(nameof(scale));
        // Padded a pixel each way with copies of the edge's, so the mesh's own edge (held still) is a pixel outside the
        // picture and nothing at the picture's edge is smoothed against something that isn't there.
        int w = width + 2, h = height + 2;
        var colour = new uint[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint c = argb[Math.Clamp(y - 1, 0, height - 1) * width + Math.Clamp(x - 1, 0, width - 1)];
                colour[y * w + x] = c >> 24 == 0 ? 0 : c;
            }
        var graph = Similarity(colour, w, h);
        ResolveCrossings(graph, w, h);
        var mesh = new Mesh(colour, graph, w, h);
        mesh.Smooth(smoothing);
        return mesh.Render(argb, width, height, scale);
    }

    // ── The similarity graph ────────────────────────────────────────────────

    /// <summary>Whether two colours are near: the same alpha, and within the paper's YUV thresholds (48, 7, 6 of 255).</summary>
    public static bool Similar(uint a, uint b)
    {
        if (a == b) return true;
        if (a >> 24 != b >> 24) return false;
        double r = (int)(a >> 16 & 0xFF) - (int)(b >> 16 & 0xFF), g = (int)(a >> 8 & 0xFF) - (int)(b >> 8 & 0xFF), bl = (int)(a & 0xFF) - (int)(b & 0xFF);
        double y = 0.299 * r + 0.587 * g + 0.114 * bl;
        double u = -0.169 * r - 0.331 * g + 0.5 * bl;
        double v = 0.5 * r - 0.419 * g - 0.081 * bl;
        return Math.Abs(y) <= 48 && Math.Abs(u) <= 7 && Math.Abs(v) <= 6;
    }

    /// <summary>Each pixel's joins to its 8 neighbours (a bit a direction).</summary>
    private static byte[] Similarity(uint[] colour, int w, int h)
    {
        var graph = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int d = 0; d < 4; d++)
                {
                    int nx = x + Dx[d], ny = y + Dy[d];
                    if (nx < 0 || nx >= w || ny < 0 || ny >= h) continue;
                    if (Similar(colour[y * w + x], colour[ny * w + nx])) Join(graph, w, y * w + x, d, true);
                }
        return graph;
    }

    private static void Join(byte[] graph, int w, int p, int d, bool on)
    {
        int q = p + Dy[d] * w + Dx[d];
        if (on) { graph[p] |= (byte)(1 << d); graph[q] |= (byte)(1 << (d + 4 & 7)); }
        else { graph[p] &= (byte)~(1 << d); graph[q] &= (byte)~(1 << (d + 4 & 7)); }
    }

    private static bool Joined(byte[] graph, int p, int d) => (graph[p] >> d & 1) != 0;

    private static int Valence(byte[] graph, int p) => System.Numerics.BitOperations.PopCount(graph[p]);

    // ── Crossings ───────────────────────────────────────────────────────────

    private static void ResolveCrossings(byte[] graph, int w, int h)
    {
        // A block all joined says nothing by its diagonals.
        for (int y = 0; y + 1 < h; y++)
            for (int x = 0; x + 1 < w; x++)
            {
                int p = y * w + x, r = p + 1, b = p + w;
                if (Joined(graph, p, SE) && Joined(graph, r, SW) && Joined(graph, p, E) && Joined(graph, p, S) && Joined(graph, r, S) && Joined(graph, b, E))
                {
                    Join(graph, w, p, SE, false);
                    Join(graph, w, r, SW, false);
                }
            }
        // The rest weighed on the graph as it is, then cut.
        var cuts = new List<(int P, int D)>();
        for (int y = 0; y + 1 < h; y++)
            for (int x = 0; x + 1 < w; x++)
            {
                int p = y * w + x, r = p + 1;
                if (!Joined(graph, p, SE) || !Joined(graph, r, SW)) continue;
                int a1 = p, b1 = p + w + 1, a2 = r, b2 = p + w;
                int weight1 = 0, weight2 = 0;
                // Curves: the longer one is kept.
                int c1 = CurveLength(graph, w, a1, b1), c2 = CurveLength(graph, w, a2, b2);
                if (c1 > c2) weight1 += c1 - c2; else weight2 += c2 - c1;
                // Sparse pixels: the smaller component in the 8×8 window round the block is the foreground, kept.
                int s1 = Component(graph, w, h, a1, x - 3, y - 3), s2 = Component(graph, w, h, a2, x - 3, y - 3);
                if (s1 < s2) weight1 += s2 - s1; else weight2 += s1 - s2;
                // Islands: a pixel this diagonal is its only join to.
                if (Valence(graph, a1) == 1 || Valence(graph, b1) == 1) weight1 += 5;
                if (Valence(graph, a2) == 1 || Valence(graph, b2) == 1) weight2 += 5;
                if (weight1 <= weight2) cuts.Add((p, SE));
                if (weight2 <= weight1) cuts.Add((r, SW));
            }
        foreach (var (p, d) in cuts) Join(graph, w, p, d, false);
    }

    /// <summary>How many joins long the curve through the join a–b is: it runs on through pixels with exactly two joins.</summary>
    private static int CurveLength(byte[] graph, int w, int a, int b)
    {
        int limit = graph.Length;
        return 1 + Walk(graph, w, a, b, limit) + Walk(graph, w, b, a, limit);
    }

    private static int Walk(byte[] graph, int w, int from, int at, int limit)
    {
        int n = 0, prev = from, cur = at;
        while (n < limit && Valence(graph, cur) == 2)
        {
            int next = -1;
            for (int d = 0; d < 8 && next < 0; d++)
                if (Joined(graph, cur, d))
                {
                    int q = cur + Dy[d] * w + Dx[d];
                    if (q != prev) next = q;
                }
            if (next < 0 || next == from) break;
            (prev, cur) = (cur, next);
            n++;
        }
        return n;
    }

    /// <summary>How many pixels the component of <paramref name="start"/> has within the 8×8 window at <paramref name="left"/>, <paramref name="top"/>.</summary>
    private static int Component(byte[] graph, int w, int h, int start, int left, int top)
    {
        var seen = new HashSet<int> { start };
        var stack = new Stack<int>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            int p = stack.Pop();
            for (int d = 0; d < 8; d++)
            {
                if (!Joined(graph, p, d)) continue;
                int qx = p % w + Dx[d], qy = p / w + Dy[d];
                if (qx < left || qx >= left + 8 || qy < top || qy >= top + 8 || qx < 0 || qy < 0 || qx >= w || qy >= h) continue;
                if (seen.Add(qy * w + qx)) stack.Push(qy * w + qx);
            }
        }
        return seen.Count;
    }

    // ── The mesh ────────────────────────────────────────────────────────────

    /// <summary>
    /// The reshaped cells as one planar mesh, each edge shared by the two cells beside it: a point at each corner of the
    /// grid and at the middle of each pixel's side. Where a diagonal join passes a corner, the two pixels not joined there
    /// have that corner cut (from a quarter of a pixel along one side to a quarter along the other), and the two joined meet
    /// along a short edge between the middles of the cuts: six points in all, four on the sides and two where three cells meet.
    /// </summary>
    private sealed class Mesh
    {
        // A corner's block: TL, TR, BL, BR.
        private const int TL = 0, TR = 1, BL = 2, BR = 3;

        private readonly uint[] _colour;
        private readonly int _w, _h;
        private readonly List<double> _x = [], _y = [];
        private readonly double[] _x0, _y0;
        // Per corner ((w+1)×(h+1)): its kind (0 one point, 1 TL–BR joined, 2 TR–BL joined) and its points: the one, or
        // the four on the sides (above, right, below, left of it) then the two where three cells meet (V1, V2).
        private readonly byte[] _kind;
        private readonly int[][] _pts;
        private const int Up = 0, Right = 1, Down = 2, Left = 3, V1 = 4, V2 = 5;
        // The middle points of the horizontal edges ((w)×(h+1), at the top of row y) and vertical ones ((w+1)×(h), left of column x).
        private readonly int[] _hMid, _vMid;
        private readonly List<int>[] _all, _visible;
        private readonly bool[] _fixed;

        public Mesh(uint[] colour, byte[] graph, int w, int h)
        {
            (_colour, _w, _h) = (colour, w, h);
            int corners = (w + 1) * (h + 1);
            (_kind, _pts) = (new byte[corners], new int[corners][]);
            var edges = new List<(int A, int M, int B, int CellA, int CellB)>();
            for (int cy = 0; cy <= h; cy++)
                for (int cx = 0; cx <= w; cx++)
                {
                    int k = cy * (w + 1) + cx;
                    byte kind = 0;
                    if (cx > 0 && cy > 0 && cx < w && cy < h)
                    {
                        int tl = (cy - 1) * w + cx - 1;
                        if (Joined(graph, tl, SE)) kind = 1;
                        else if (Joined(graph, tl + 1, SW)) kind = 2;
                    }
                    _kind[k] = kind;
                    if (kind == 0) { _pts[k] = [Point(cx, cy)]; continue; }
                    const double Q = 0.25, H = 0.125;
                    int up = Point(cx, cy - Q), right = Point(cx + Q, cy), down = Point(cx, cy + Q), left = Point(cx - Q, cy);
                    int t = (cy - 1) * w + cx - 1;
                    int cTL = t, cTR = t + 1, cBL = t + w, cBR = t + w + 1;
                    if (kind == 1)
                    {
                        // TR and BL cut; V1 is TL, TR, BR's, V2 TL, BL, BR's.
                        int v1 = Point(cx + H, cy - H), v2 = Point(cx - H, cy + H);
                        _pts[k] = [up, right, down, left, v1, v2];
                        edges.Add((up, -1, v1, cTL, cTR));
                        edges.Add((right, -1, v1, cTR, cBR));
                        edges.Add((v1, -1, v2, cTL, cBR));
                        edges.Add((v2, -1, left, cTL, cBL));
                        edges.Add((v2, -1, down, cBL, cBR));
                    }
                    else
                    {
                        // TL and BR cut; V1 is TL, TR, BL's, V2 TR, BL, BR's.
                        int v1 = Point(cx - H, cy - H), v2 = Point(cx + H, cy + H);
                        _pts[k] = [up, right, down, left, v1, v2];
                        edges.Add((up, -1, v1, cTL, cTR));
                        edges.Add((left, -1, v1, cTL, cBL));
                        edges.Add((v1, -1, v2, cTR, cBL));
                        edges.Add((v2, -1, right, cTR, cBR));
                        edges.Add((v2, -1, down, cBL, cBR));
                    }
                }
            _hMid = new int[w * (h + 1)];
            _vMid = new int[(w + 1) * h];
            for (int cy = 0; cy <= h; cy++)
                for (int cx = 0; cx < w; cx++)
                {
                    int a = Vertex(cx, cy, TR, BR), b = Vertex(cx + 1, cy, TL, BL);
                    int m = _hMid[cy * w + cx] = Point((_x[a] + _x[b]) / 2, (_y[a] + _y[b]) / 2);
                    edges.Add((a, m, b, cy > 0 ? (cy - 1) * w + cx : -1, cy < h ? cy * w + cx : -1));
                }
            for (int cy = 0; cy < h; cy++)
                for (int cx = 0; cx <= w; cx++)
                {
                    int a = Vertex(cx, cy, BL, BR), b = Vertex(cx, cy + 1, TL, TR);
                    int m = _vMid[cy * (w + 1) + cx] = Point((_x[a] + _x[b]) / 2, (_y[a] + _y[b]) / 2);
                    edges.Add((a, m, b, cx > 0 ? cy * w + cx - 1 : -1, cx < w ? cy * w + cx : -1));
                }
            int n = _x.Count;
            _all = new List<int>[n];
            _visible = new List<int>[n];
            for (int i = 0; i < n; i++) (_all[i], _visible[i]) = ([], []);
            _fixed = new bool[n];
            foreach (var (a, m, b, ca, cb) in edges)
            {
                bool border = ca < 0 || cb < 0;
                // A contour: between colours that aren't near (between near ones, a ramp's shades, the mesh just follows).
                bool visible = !border && !Similar(_colour[ca], _colour[cb]);
                foreach (var (p, q) in m < 0 ? new[] { (a, b) } : new[] { (a, m), (m, b) })
                {
                    _all[p].Add(q);
                    _all[q].Add(p);
                    if (visible) { _visible[p].Add(q); _visible[q].Add(p); }
                }
                if (border) { _fixed[a] = _fixed[b] = true; if (m >= 0) _fixed[m] = true; }
            }
            (_x0, _y0) = (_x.ToArray(), _y.ToArray());
            // What each point is smoothed among: along its contour; where contours meet, along the two that run on most
            // nearly straight through it (as the paper joins a T-junction's two contour edges into one curve); inside a
            // colour, all its neighbours (which it moves with). A contour's end stays put.
            _along = new int[n][];
            for (int i = 0; i < n; i++)
            {
                var v = _visible[i];
                if (v.Count == 1) _fixed[i] = true;
                _along[i] = v.Count switch { 0 => [.. _all[i]], 1 => [], 2 => [.. v], _ => Straightest(i, v) };
            }
        }

        private readonly int[][] _along;

        /// <summary>Of <paramref name="near"/>, the two whose directions from point <paramref name="i"/> are most nearly opposite.</summary>
        private int[] Straightest(int i, List<int> near)
        {
            int[] best = [near[0], near[1]];
            double bestDot = double.MaxValue;
            for (int a = 0; a < near.Count; a++)
                for (int b = a + 1; b < near.Count; b++)
                {
                    double ax = _x[near[a]] - _x[i], ay = _y[near[a]] - _y[i], bx = _x[near[b]] - _x[i], by = _y[near[b]] - _y[i];
                    double dot = (ax * bx + ay * by) / Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by));
                    if (dot < bestDot) (bestDot, best) = (dot, [near[a], near[b]]);
                }
            return best;
        }

        private int Point(double x, double y)
        {
            _x.Add(x);
            _y.Add(y);
            return _x.Count - 1;
        }

        /// <summary>The point of corner (cx, cy) on the side between its block's pixels <paramref name="a"/> and <paramref name="b"/> (side by side).</summary>
        private int Vertex(int cx, int cy, int a, int b)
        {
            var pts = _pts[cy * (_w + 1) + cx];
            if (pts.Length == 1) return pts[0];
            return (Math.Min(a, b), Math.Max(a, b)) switch
            {
                (TL, TR) => pts[Up],
                (TR, BR) => pts[Right],
                (BL, BR) => pts[Down],
                _ => pts[Left],
            };
        }

        /// <summary>
        /// The points round corner (cx, cy) on the cell of its block's pixel <paramref name="role"/>, clockwise round that
        /// cell: from its side with <paramref name="from"/> to its side with <paramref name="to"/>.
        /// </summary>
        private void Around(int cx, int cy, int role, int from, int to, List<int> into)
        {
            int k = cy * (_w + 1) + cx;
            var pts = _pts[k];
            into.Add(Vertex(cx, cy, role, from));
            if (pts.Length == 1) return;
            int[] between = (_kind[k], role) switch
            {
                (1, BR) => [V2, V1],
                (1, TL) => [V1, V2],
                (1, BL) => [V2],
                (1, TR) => [V1],
                (2, BL) => [V1, V2],
                (2, TR) => [V2, V1],
                (2, BR) => [V2],
                _ => [V1],
            };
            foreach (int i in between) into.Add(pts[i]);
            into.Add(Vertex(cx, cy, role, to));
        }

        /// <summary>
        /// The contours smoothed: <paramref name="steps"/> times each point moved half way toward its neighbours' middle
        /// and <see cref="Spring"/> of the way back toward where it started (so a staircase straightens and a shape stays
        /// where it was), then each closed contour no other meets scaled back to its area.
        /// </summary>
        public void Smooth(int steps)
        {
            const double Lambda = 0.5;
            int n = _x.Count;
            var nx = new double[n];
            var ny = new double[n];
            for (int s = 0; s < steps; s++)
            {
                const double f = Lambda;
                for (int i = 0; i < n; i++)
                {
                    (nx[i], ny[i]) = (_x[i], _y[i]);
                    if (_fixed[i]) continue;
                    var near = _along[i];
                    if (near.Length == 0) continue;
                    double mx = 0, my = 0;
                    double px, py;
                    if (_visible[i].Count == 0)
                    {
                        // Inside a colour: moved as its neighbours have moved, on average, so the mesh keeps its shape and
                        // doesn't fold across a contour.
                        foreach (int q in near) { mx += _x[q] - _x0[q]; my += _y[q] - _y0[q]; }
                        (px, py) = (_x0[i] + mx / near.Length, _y0[i] + my / near.Length);
                    }
                    else
                    {
                        foreach (int q in near) { mx += _x[q]; my += _y[q]; }
                        mx /= near.Length;
                        my /= near.Length;
                        (px, py) = (_x[i] + f * (mx - _x[i]) + Spring * (_x0[i] - _x[i]), _y[i] + f * (my - _y[i]) + Spring * (_y0[i] - _y[i]));
                    }
                    double dx = px - _x0[i], dy = py - _y0[i], d = Math.Sqrt(dx * dx + dy * dy);
                    if (d > MaxShift) (px, py) = (_x0[i] + dx * MaxShift / d, _y0[i] + dy * MaxShift / d);
                    (nx[i], ny[i]) = (px, py);
                }
                for (int i = 0; i < n; i++) (_x[i], _y[i]) = (nx[i], ny[i]);
            }
            KeepLoopAreas();
            FollowInside(steps);
        }

        /// <summary>The points inside a colour moved as their neighbours have, <paramref name="passes"/> times, after the contours last moved.</summary>
        private void FollowInside(int passes)
        {
            int n = _x.Count;
            for (int s = 0; s < passes; s++)
                for (int i = 0; i < n; i++)
                {
                    if (_fixed[i] || _visible[i].Count != 0 || _along[i].Length == 0) continue;
                    double mx = 0, my = 0;
                    foreach (int q in _along[i]) { mx += _x[q] - _x0[q]; my += _y[q] - _y0[q]; }
                    (_x[i], _y[i]) = (_x0[i] + mx / _along[i].Length, _y0[i] + my / _along[i].Length);
                }
        }

        /// <summary>Each closed contour of points on no other contour (a pupil's ring) scaled about its middle back to the area it had.</summary>
        private void KeepLoopAreas()
        {
            int n = _x.Count;
            var seen = new bool[n];
            var loop = new List<int>();
            for (int start = 0; start < n; start++)
            {
                if (seen[start] || _visible[start].Count != 2 || _fixed[start]) continue;
                loop.Clear();
                bool closed = false, simple = true;
                int prev = -1, cur = start;
                while (true)
                {
                    seen[cur] = true;
                    loop.Add(cur);
                    if (_visible[cur].Count != 2 || _fixed[cur]) { simple = false; break; }
                    int next = _visible[cur][0] != prev ? _visible[cur][0] : _visible[cur][1];
                    if (next == start) { closed = true; break; }
                    if (seen[next]) { simple = false; break; }
                    (prev, cur) = (cur, next);
                }
                if (!closed || !simple || loop.Count < 3) continue;
                double a0 = 0, a1 = 0, cx = 0, cy = 0;
                for (int k = 0; k < loop.Count; k++)
                {
                    int p = loop[k], q = loop[(k + 1) % loop.Count];
                    a0 += _x0[p] * _y0[q] - _x0[q] * _y0[p];
                    a1 += _x[p] * _y[q] - _x[q] * _y[p];
                    cx += _x[p];
                    cy += _y[p];
                }
                if (Math.Abs(a1) < 1e-9 || Math.Sign(a0) != Math.Sign(a1)) continue;
                (cx, cy) = (cx / loop.Count, cy / loop.Count);
                double k2 = Math.Sqrt(a0 / a1);
                foreach (int p in loop) (_x[p], _y[p]) = (cx + (_x[p] - cx) * k2, cy + (_y[p] - cy) * k2);
            }
        }

        /// <summary>Pixel (x, y)'s cell, clockwise from its top-left corner.</summary>
        private List<int> Cell(int x, int y, List<int> into)
        {
            into.Clear();
            Around(x, y, BR, BL, TR, into);
            into.Add(_hMid[y * _w + x]);
            Around(x + 1, y, BL, TL, BR, into);
            into.Add(_vMid[y * (_w + 1) + x + 1]);
            Around(x + 1, y + 1, TL, TR, BL, into);
            into.Add(_hMid[(y + 1) * _w + x]);
            Around(x, y + 1, TR, BR, TL, into);
            into.Add(_vMid[y * (_w + 1) + x]);
            return into;
        }

        /// <summary>Each cell filled in its colour at <paramref name="scale"/>, over the pixels repeated (for anywhere a cell folded away).</summary>
        public uint[] Render(uint[] argb, int width, int height, int scale)
        {
            int bw = width * scale, bh = height * scale;
            var big = new uint[bw * bh];
            for (int y = 0; y < bh; y++)
                for (int x = 0; x < bw; x++)
                    big[y * bw + x] = argb[y / scale * width + x / scale];
            var cell = new List<int>(16);
            var xs = new List<double>(8);
            for (int py = 0; py < _h; py++)
                for (int px = 0; px < _w; px++)
                {
                    uint c = _colour[py * _w + px];
                    Cell(px, py, cell);
                    double minY = double.MaxValue, maxY = double.MinValue;
                    foreach (int v in cell) { minY = Math.Min(minY, _y[v]); maxY = Math.Max(maxY, _y[v]); }
                    int y0 = Math.Max(0, (int)Math.Floor((minY - 1) * scale)), y1 = Math.Min(bh - 1, (int)Math.Ceiling((maxY - 1) * scale));
                    for (int oy = y0; oy <= y1; oy++)
                    {
                        double sy = (oy + 0.5) / scale + 1;
                        xs.Clear();
                        for (int i = 0; i < cell.Count; i++)
                        {
                            int a = cell[i], b = cell[(i + 1) % cell.Count];
                            double ay = _y[a], by = _y[b];
                            if (ay <= sy == by <= sy) continue;
                            xs.Add(_x[a] + (sy - ay) / (by - ay) * (_x[b] - _x[a]));
                        }
                        xs.Sort();
                        for (int i = 0; i + 1 < xs.Count; i += 2)
                        {
                            int x0 = Math.Max(0, (int)Math.Ceiling((xs[i] - 1) * scale - 0.5));
                            int x1 = Math.Min(bw - 1, (int)Math.Ceiling((xs[i + 1] - 1) * scale - 0.5) - 1);
                            for (int ox = x0; ox <= x1; ox++) big[oy * bw + ox] = c;
                        }
                    }
                }
            return big;
        }
    }
}
