using System;
using System.Collections.Generic;
using System.Linq;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// <see cref="CelTracer.Options.CleanUp"/>: a traced boundary read for the lines and curves it's meant to be, not its steps.
/// <list type="number">
/// <item>Its corners are found by how far it turns over a stretch (<c>window</c>), not from one point to the next, so a
/// staircase or a model's wobble, which turns back and forth, cancels out; a corner must also turn about as much over half
/// the stretch (a round bend turns half as much), and be the sharpest turn near it. Its ends (where three colours meet)
/// are corners.</item>
/// <item>Between corners, the fewest cubic Béziers within <c>tolerance</c> of its points are fitted (Schneider's
/// least-squares fit, split where it strays most, the pieces meeting smoothly); a stretch whose points all lie within the
/// tolerance of a straight line is one.</item>
/// <item>Neighbouring curves one curve fits as well are merged (as potrace's curve optimisation does).</item>
/// </list>
/// </summary>
internal static class CurveFit
{
    private readonly record struct P(double X, double Y)
    {
        public static P operator +(P a, P b) => new(a.X + b.X, a.Y + b.Y);
        public static P operator -(P a, P b) => new(a.X - b.X, a.Y - b.Y);
        public static P operator *(P a, double k) => new(a.X * k, a.Y * k);
        public double Dot(P b) => X * b.X + Y * b.Y;
        public double Length => Math.Sqrt(X * X + Y * Y);
        public P Unit => Length < 1e-12 ? new P(0, 0) : this * (1 / Length);
    }

    /// <summary>A fitted piece: a cubic (or a line, <c>Straight</c>) over points <c>First</c>..<c>Last</c> of its stretch.</summary>
    private readonly record struct Piece(int First, int Last, P C1, P C2, P End, bool Straight);

    /// <summary>
    /// <paramref name="points"/> (an open boundary from end to end, or a closed loop) as lines and cubics: where it starts,
    /// and its pieces (each ending where the next starts; a closed one ends where it started).
    /// </summary>
    public static ((double X, double Y) Start, List<SvgCel.Segment> Pieces) Fit(IReadOnlyList<(double X, double Y)> points, bool closed,
                                                                              double tolerance, double cornerDegrees, double window)
    {
        // Repeated points say nothing.
        var p = new List<P>(points.Count);
        foreach (var (x, y) in points)
            if (p.Count == 0 || Math.Abs(p[^1].X - x) > 1e-9 || Math.Abs(p[^1].Y - y) > 1e-9) p.Add(new P(x, y));
        if (closed && p.Count > 1 && (p[0] - p[^1]).Length < 1e-9) p.RemoveAt(p.Count - 1);
        var segments = new List<SvgCel.Segment>();
        if (p.Count < (closed ? 3 : 2))
        {
            var only = p.Count > 0 ? p[0] : new P(points[0].X, points[0].Y);
            if (!closed && points.Count > 1) segments.Add(new SvgCel.Segment(SvgCel.Op.Line, points[^1].X, points[^1].Y));
            return ((only.X, only.Y), segments);
        }
        int n = p.Count;
        // Arc length along it.
        var s = new double[n + 1];
        for (int k = 1; k <= n; k++) s[k] = s[k - 1] + (p[k % n] - p[k - 1]).Length;
        double total = closed ? s[n] : s[n - 1];
        window = Math.Min(window, total / (closed ? 4 : 2));

        // The point at arc length t (wrapping on a loop, held at the ends otherwise).
        P At(double t)
        {
            if (closed) t = ((t % total) + total) % total;
            else t = Math.Clamp(t, 0, total);
            int lo = 0, hi = closed ? n : n - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (s[mid] <= t) lo = mid; else hi = mid;
            }
            double len = s[lo + 1 > (closed ? n : n - 1) ? lo : lo + 1] - s[lo];
            if (len < 1e-12) return p[lo % n];
            var a = p[lo % n];
            var b = p[(lo + 1) % n];
            return a + (b - a) * ((t - s[lo]) / len);
        }
        // How far it turns at point k over w either side (radians).
        double Turn(int k, double w)
        {
            if (!closed && (s[k] < w * 0.5 || s[k] > total - w * 0.5)) return 0;
            var a = (p[k] - At(s[k] - w)).Unit;
            var b = (At(s[k] + w) - p[k]).Unit;
            return Math.Acos(Math.Clamp(a.Dot(b), -1, 1));
        }

        double threshold = cornerDegrees * Math.PI / 180;
        var turn = new double[n];
        for (int k = 0; k < n; k++) turn[k] = Turn(k, window);
        var corners = new SortedSet<int>();
        if (!closed) { corners.Add(0); corners.Add(n - 1); }
        for (int k = 0; k < n; k++)
        {
            if (turn[k] < threshold || Turn(k, window / 2) < 0.7 * turn[k]) continue;
            // The sharpest turn within the stretch either side.
            bool best = true;
            for (int j = k - 1; best && Distance(j, k) <= window; j--)
                if (Index(j) is int jj && jj != k && (turn[jj] > turn[k] || turn[jj] == turn[k] && jj < k)) best = false;
            for (int j = k + 1; best && Distance(k, j) <= window; j++)
                if (Index(j) is int jj && jj != k && turn[jj] > turn[k]) best = false;
            if (best) corners.Add(k);
        }
        int? Index(int j) => closed ? ((j % n) + n) % n : j >= 0 && j < n ? j : null;
        double Distance(int a, int b)
        {
            if (!closed && (a < 0 || b >= n)) return double.MaxValue;
            double d = s[((b % n) + n) % n] - s[((a % n) + n) % n];
            if (closed && d < 0) d += total;
            return b - a >= n ? double.MaxValue : d;
        }

        // The stretches between corners, as point lists; a loop with none is one stretch from its sharpest turn round to it,
        // smooth there.
        var stretches = new List<(List<P> Points, bool SmoothEnds)>();
        if (corners.Count == 0)
        {
            int start = Array.IndexOf(turn, turn.Max());
            var loop = new List<P>(n + 1);
            for (int k = 0; k <= n; k++) loop.Add(p[(start + k) % n]);
            stretches.Add((loop, true));
        }
        else
        {
            var list = corners.ToList();
            int count = closed ? list.Count : list.Count - 1;
            for (int c = 0; c < count; c++)
            {
                int from = list[c], to = c + 1 < list.Count ? list[c + 1] : list[0] + n;
                var part = new List<P>(to - from + 1);
                for (int k = from; k <= to; k++) part.Add(p[k % n]);
                stretches.Add((part, false));
            }
        }

        P? startPoint = null;
        foreach (var (pts, smoothEnds) in stretches)
        {
            if (pts.Count < 2) continue;
            // Evenly spaced and its steps averaged out (a Gaussian a third of the window wide, its ends held), so the fit
            // follows the edge the steps run along, not the steps.
            double step = Math.Max(0.25, window / 8);
            var d = Average(Resample(pts, step), window / 3 / step, smoothEnds);
            // A loop smooth all round starts where its averaging put its first point; corners stay put.
            startPoint ??= d[0];
            P t1, t2;
            if (smoothEnds)
            {
                // Through its start smoothly: the same direction leaving as arriving.
                var through = (Ahead(d, 0, window) - Ahead(d, d.Length - 1, -window)).Unit;
                t1 = through;
                t2 = through * -1;
            }
            else
            {
                // Each end's direction over twice the window (a third of the side at most), so one step of a staircase doesn't set it.
                double length = 0;
                for (int k = 1; k < d.Length; k++) length += (d[k] - d[k - 1]).Length;
                double reach = Math.Min(2 * window, length / 3);
                t1 = (Ahead(d, 0, reach) - d[0]).Unit;
                t2 = (Ahead(d, d.Length - 1, -reach) - d[^1]).Unit;
            }
            var pieces = new List<Piece>();
            // A side from corner to corner that's straight is a line, whatever its ends' noise says.
            if (!smoothEnds && Straight(d, 0, d.Length - 1, tolerance)) pieces.Add(new Piece(0, d.Length - 1, default, default, d[^1], true));
            else FitCubic(d, 0, d.Length - 1, t1, t2, tolerance, 0, pieces);
            Merge(d, pieces, tolerance);
            foreach (var piece in pieces)
                segments.Add(piece.Straight ? new SvgCel.Segment(SvgCel.Op.Line, piece.End.X, piece.End.Y)
                                            : new SvgCel.Segment(SvgCel.Op.Cubic, piece.C1.X, piece.C1.Y, piece.C2.X, piece.C2.Y, piece.End.X, piece.End.Y));
        }
        var first = startPoint ?? p[0];
        return ((first.X, first.Y), segments);
    }

    /// <summary><paramref name="pts"/> as points every <paramref name="step"/> along it (its ends kept), at least two.</summary>
    private static P[] Resample(List<P> pts, double step)
    {
        double length = 0;
        for (int k = 1; k < pts.Count; k++) length += (pts[k] - pts[k - 1]).Length;
        int count = Math.Max(1, (int)Math.Round(length / step));
        var o = new P[count + 1];
        o[0] = pts[0];
        int seg = 0;
        double segStart = 0, segLen = pts.Count > 1 ? (pts[1] - pts[0]).Length : 0;
        for (int i = 1; i < count; i++)
        {
            double t = length * i / count;
            while (seg < pts.Count - 2 && segStart + segLen < t) { segStart += segLen; seg++; segLen = (pts[seg + 1] - pts[seg]).Length; }
            o[i] = segLen < 1e-12 ? pts[seg] : pts[seg] + (pts[seg + 1] - pts[seg]) * ((t - segStart) / segLen);
        }
        o[count] = pts[^1];
        return o;
    }

    /// <summary>
    /// <paramref name="d"/> blurred along itself (a Gaussian of <paramref name="sigma"/> points): round a loop that's smooth
    /// through its ends, else mirrored about each end, which stays put (and so runs straight on into it).
    /// </summary>
    private static P[] Average(P[] d, double sigma, bool loop)
    {
        int n = d.Length;
        if (sigma < 0.5 || n < 3) return d;
        int r = (int)Math.Ceiling(2.5 * sigma);
        var w = new double[r + 1];
        for (int j = 0; j <= r; j++) w[j] = Math.Exp(-j * j / (2 * sigma * sigma));
        // A loop's last point is its first.
        int m = loop ? n - 1 : n;
        P At(int i)
        {
            if (loop) return d[((i % m) + m) % m];
            if (i < 0) return d[0] * 2 - d[Math.Min(-i, n - 1)];
            if (i >= n) return d[n - 1] * 2 - d[Math.Max(2 * (n - 1) - i, 0)];
            return d[i];
        }
        var o = new P[n];
        for (int i = 0; i < n; i++)
        {
            if (!loop && (i == 0 || i == n - 1)) { o[i] = d[i]; continue; }
            P sum = default;
            double total = 0;
            for (int j = -r; j <= r; j++)
            {
                sum += At(i + j) * w[Math.Abs(j)];
                total += w[Math.Abs(j)];
            }
            o[i] = sum * (1 / total);
        }
        if (loop) o[n - 1] = o[0];
        return o;
    }

    /// <summary>The point <paramref name="w"/> along <paramref name="d"/> from point <paramref name="k"/> (back when negative), held within it.</summary>
    private static P Ahead(P[] d, int k, double w)
    {
        int step = w >= 0 ? 1 : -1;
        double left = Math.Abs(w);
        int i = k;
        while (i + step >= 0 && i + step < d.Length)
        {
            double len = (d[i + step] - d[i]).Length;
            if (len >= left) return d[i] + (d[i + step] - d[i]) * (left / len);
            left -= len;
            i += step;
        }
        return d[i];
    }

    /// <summary>
    /// Schneider's fit of <paramref name="d"/>[first..last], leaving along <paramref name="t1"/> and arriving against
    /// <paramref name="t2"/> (it points back into the curve from its end): one cubic if it's within the tolerance (after
    /// reparameterising a few times), else split where it strays most, the halves meeting along one direction.
    /// </summary>
    private static void FitCubic(P[] d, int first, int last, P t1, P t2, double tolerance, int depth, List<Piece> pieces)
    {
        if (Straight(d, first, last, tolerance) && Along(d, first, last, t1, t2))
        {
            pieces.Add(new Piece(first, last, default, default, d[last], true));
            return;
        }
        if (last - first == 1)
        {
            double dist = (d[last] - d[first]).Length / 3;
            pieces.Add(new Piece(first, last, d[first] + t1 * dist, d[last] + t2 * dist, d[last], false));
            return;
        }
        var u = ChordLength(d, first, last);
        var (c1, c2) = Generate(d, first, last, u, t1, t2);
        var (error, split) = MaxError(d, first, last, c1, c2, u);
        if (error <= tolerance)
        {
            pieces.Add(new Piece(first, last, c1, c2, d[last], false));
            return;
        }
        if (error <= tolerance * 4)
            for (int i = 0; i < 6; i++)
            {
                u = Reparameterize(d, first, last, u, c1, c2);
                (c1, c2) = Generate(d, first, last, u, t1, t2);
                (error, split) = MaxError(d, first, last, c1, c2, u);
                if (error <= tolerance)
                {
                    pieces.Add(new Piece(first, last, c1, c2, d[last], false));
                    return;
                }
            }
        if (depth > 16 || last - first < 3)
        {
            pieces.Add(new Piece(first, last, c1, c2, d[last], false));
            return;
        }
        split = Math.Clamp(split, first + 1, last - 1);
        // The direction through the split, from the points around it.
        int reach = Math.Max(1, Math.Min(split - first, last - split) / 3);
        var center = (d[split + reach] - d[split - reach]).Unit;
        if (center.Length < 1e-9) center = (d[split + 1] - d[split - 1]).Unit;
        FitCubic(d, first, split, t1, center * -1, tolerance, depth + 1, pieces);
        FitCubic(d, split, last, center, t2, tolerance, depth + 1, pieces);
    }

    /// <summary>
    /// Whether the ends' directions run along the chord (within <see cref="StraightSlack"/>): a straight piece between
    /// curves meets them without a kink. (At a corner its own direction is the chord's, so a side between corners is.)
    /// </summary>
    private static bool Along(P[] d, int first, int last, P t1, P t2)
    {
        var chord = (d[last] - d[first]).Unit;
        return t1.Dot(chord) >= StraightSlack && (t2 * -1).Dot(chord) >= StraightSlack;
    }

    /// <summary>cos 12°: how near a straight piece's ends must point along it.</summary>
    private const double StraightSlack = 0.978;

    /// <summary>Whether every point of <paramref name="d"/>[first..last] lies within the tolerance of the line between its ends, in order along it.</summary>
    private static bool Straight(P[] d, int first, int last, double tolerance)
    {
        var a = d[first];
        var v = d[last] - a;
        double len = v.Length;
        if (len < 1e-9) return last - first <= 1;
        var u = v * (1 / len);
        for (int k = first + 1; k < last; k++)
        {
            var r = d[k] - a;
            if (Math.Abs(r.X * u.Y - r.Y * u.X) > tolerance) return false;
            double along = r.Dot(u);
            if (along < -tolerance || along > len + tolerance) return false;
        }
        return true;
    }

    private static double[] ChordLength(P[] d, int first, int last)
    {
        var u = new double[last - first + 1];
        for (int i = first + 1; i <= last; i++) u[i - first] = u[i - first - 1] + (d[i] - d[i - 1]).Length;
        double total = u[^1];
        if (total > 0) for (int i = 1; i < u.Length; i++) u[i] /= total;
        return u;
    }

    private static P Bezier(P p0, P c1, P c2, P p3, double t)
    {
        double mt = 1 - t;
        return p0 * (mt * mt * mt) + c1 * (3 * mt * mt * t) + c2 * (3 * mt * t * t) + p3 * (t * t * t);
    }

    /// <summary>The least-squares cubic's controls along the end directions (a third of the chord along each where that fails).</summary>
    private static (P C1, P C2) Generate(P[] d, int first, int last, double[] u, P t1, P t2)
    {
        P p0 = d[first], p3 = d[last];
        double c00 = 0, c01 = 0, c11 = 0, x0 = 0, x1 = 0;
        for (int i = 0; i < u.Length; i++)
        {
            double t = u[i], mt = 1 - t;
            double b0 = mt * mt * mt, b1 = 3 * mt * mt * t, b2 = 3 * mt * t * t, b3 = t * t * t;
            var a1 = t1 * b1;
            var a2 = t2 * b2;
            c00 += a1.Dot(a1);
            c01 += a1.Dot(a2);
            c11 += a2.Dot(a2);
            var tmp = d[first + i] - (p0 * (b0 + b1) + p3 * (b2 + b3));
            x0 += a1.Dot(tmp);
            x1 += a2.Dot(tmp);
        }
        double det = c00 * c11 - c01 * c01;
        double alpha1 = 0, alpha2 = 0;
        if (Math.Abs(det) > 1e-12)
        {
            alpha1 = (x0 * c11 - c01 * x1) / det;
            alpha2 = (c00 * x1 - c01 * x0) / det;
        }
        double chord = (p3 - p0).Length;
        // Negative, tiny or overlong pulls are what a fit gives noise; a third of the chord is the safe curve.
        if (alpha1 < chord * 1e-3 || alpha2 < chord * 1e-3 || alpha1 > chord * 1.5 || alpha2 > chord * 1.5) alpha1 = alpha2 = chord / 3;
        return (p0 + t1 * alpha1, p3 + t2 * alpha2);
    }

    /// <summary>How far the points stray from the cubic at their parameters, at most, and where.</summary>
    private static (double Error, int At) MaxError(P[] d, int first, int last, P c1, P c2, double[] u)
    {
        double max = 0;
        int at = (first + last) / 2;
        for (int i = first + 1; i < last; i++)
        {
            double e = (Bezier(d[first], c1, c2, d[last], u[i - first]) - d[i]).Length;
            if (e > max) { max = e; at = i; }
        }
        return (max, at);
    }

    /// <summary>Each point's parameter moved one Newton step toward the nearest place on the cubic.</summary>
    private static double[] Reparameterize(P[] d, int first, int last, double[] u, P c1, P c2)
    {
        P p0 = d[first], p3 = d[last];
        var r = new double[u.Length];
        for (int i = 0; i < u.Length; i++)
        {
            double t = u[i], mt = 1 - t;
            var q = Bezier(p0, c1, c2, p3, t);
            var q1 = (c1 - p0) * (3 * mt * mt) + (c2 - c1) * (6 * mt * t) + (p3 - c2) * (3 * t * t);
            var q2 = (c2 - c1 * 2 + p0) * (6 * mt) + (p3 - c2 * 2 + c1) * (6 * t);
            var diff = q - d[first + i];
            double num = diff.Dot(q1), den = q1.Dot(q1) + diff.Dot(q2);
            r[i] = Math.Abs(den) < 1e-12 ? t : Math.Clamp(t - num / den, 0, 1);
        }
        r[0] = 0;
        r[^1] = 1;
        return r;
    }

    /// <summary>Neighbouring pieces that one cubic fits within the tolerance (along the outer pieces' end directions), merged.</summary>
    private static void Merge(P[] d, List<Piece> pieces, double tolerance)
    {
        bool merged = true;
        while (merged && pieces.Count > 1)
        {
            merged = false;
            for (int i = 0; i + 1 < pieces.Count; i++)
            {
                var (a, b) = (pieces[i], pieces[i + 1]);
                var t1 = a.Straight ? (d[a.Last] - d[a.First]).Unit : (a.C1 - d[a.First]).Unit;
                var t2 = b.Straight ? (d[b.First] - d[b.Last]).Unit : (b.C2 - d[b.Last]).Unit;
                if (t1.Length < 1e-9 || t2.Length < 1e-9) continue;
                int first = a.First, last = b.Last;
                Piece? one = null;
                if (Straight(d, first, last, tolerance) && Along(d, first, last, t1, t2)) one = new Piece(first, last, default, default, d[last], true);
                else if (last - first >= 2)
                {
                    var u = ChordLength(d, first, last);
                    var (c1, c2) = Generate(d, first, last, u, t1, t2);
                    var (error, _) = MaxError(d, first, last, c1, c2, u);
                    for (int k = 0; k < 4 && error > tolerance; k++)
                    {
                        u = Reparameterize(d, first, last, u, c1, c2);
                        (c1, c2) = Generate(d, first, last, u, t1, t2);
                        (error, _) = MaxError(d, first, last, c1, c2, u);
                    }
                    if (error <= tolerance) one = new Piece(first, last, c1, c2, d[last], false);
                }
                if (one is { } m)
                {
                    pieces[i] = m;
                    pieces.RemoveAt(i + 1);
                    merged = true;
                }
            }
        }
    }
}
