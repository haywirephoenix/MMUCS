using System;
using System.Collections.Generic;
using System.Linq;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// <see cref="CelTracer.Options.Absorb"/>: an edge's in-between colours (the pixels a hand-drawn edge is anti-aliased with,
/// which a model keeps and the reading turns into little blocks and stripes of their own colours) given to the colours
/// either side, split along where they'd meet.
/// <list type="number">
/// <item>The cel's colours are main or blend: a blend is a colour that's a mix of two colours each more common than it;
/// the rest (the areas, and extremes such as black) are main.</item>
/// <item>Each cluster of blend pixels (any blend colours, side by side) that's small, or thin (about two game pixels
/// across at most), is shared among the main colours round it: each pixel to the one of them its own colour leans toward
/// (of the two it's the best mix of), so the ramp's own gradient puts the edge; one that's no mix of them goes to the
/// nearest.</item>
/// <item>A cluster beside one main colour only is that colour's anti-aliasing toward the outside when it's at the
/// silhouette, and is absorbed; inside, it's a detail drawn in its own colour (an eyebrow on skin), and stays.</item>
/// </list>
/// A real line or detail in a colour that's no mix (black between yellow and skin, a pupil) is never touched.
/// </summary>
internal static class BlendPatches
{
    /// <summary>
    /// <paramref name="pixels"/> (<paramref name="w"/>×<paramref name="h"/>, <paramref name="scale"/> pixels to a game pixel)
    /// with its blend clusters absorbed: clusters of up to <paramref name="maxArea"/> pixels, or thin ones up to 24 square
    /// game pixels; a blend within <paramref name="blend"/> RGB levels a channel (root mean square) of a mix.
    /// <paramref name="isColour"/> says which values take part (not see-through, not shadow).
    /// </summary>
    public static byte[] Absorb(byte[] pixels, int w, int h, Func<byte, bool> isColour, Func<byte, uint> rgb, int maxArea, double blend,
                                double scale = 1)
    {
        var o = (byte[])pixels.Clone();
        var count = new int[256];
        int opaque = 0;
        foreach (byte v in o) if (isColour(v)) { count[v]++; opaque++; }
        var colours = Enumerable.Range(0, 256).Where(v => count[v] > 0).Select(v => (byte)v).ToList();
        // Blends: a mix of two more common colours, and not itself a big part of the cel.
        var isBlend = new bool[256];
        foreach (byte v in colours)
        {
            if (count[v] * 4 >= opaque) continue;
            foreach (byte a in colours)
            {
                if (a == v || count[a] <= count[v]) continue;
                foreach (byte b in colours)
                    if (b != v && b != a && count[b] > count[v] && Mix(rgb(v), rgb(a), rgb(b), blend) is not null) { isBlend[v] = true; break; }
                if (isBlend[v]) break;
            }
        }
        bool Blend(int i) => isColour(o[i]) && isBlend[o[i]];

        int stripArea = Math.Max(maxArea, (int)(24 * scale * scale));
        double thinnest = Math.Max(1, scale);
        var seen = new bool[o.Length];
        var inCluster = new bool[o.Length];
        var queue = new Queue<int>();
        var result = (byte[])o.Clone();
        for (int start = 0; start < o.Length; start++)
        {
            if (seen[start] || !Blend(start)) continue;
            // The cluster: blend pixels joined to it (4-joined), of any blend colour.
            var cluster = new List<int>();
            seen[start] = true;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int i = queue.Dequeue();
                cluster.Add(i);
                foreach (int j in Neighbours(i, w, h))
                    if (!seen[j] && Blend(j)) { seen[j] = true; queue.Enqueue(j); }
            }
            if (cluster.Count > stripArea) continue;
            foreach (int i in cluster) inCluster[i] = true;
            try
            {
                if (cluster.Count > maxArea && Thickness(cluster, inCluster, w, h) > thinnest) continue;
                // The main colours round it, by how much of its edge each has; and how much is outside (see-through or shadow).
                var contact = new Dictionary<byte, int>();
                int edge = 0, outside = 0;
                foreach (int i in cluster)
                    foreach (int j in Neighbours(i, w, h))
                    {
                        if (inCluster[j]) continue;
                        if (!isColour(o[j])) { outside++; continue; }
                        edge++;
                        contact[o[j]] = contact.GetValueOrDefault(o[j]) + 1;
                    }
                var mains = contact.Where(kv => kv.Value >= 0.1 * edge).OrderByDescending(kv => kv.Value).Take(4).Select(kv => kv.Key).ToList();
                if (mains.Count == 0) continue;
                if (mains.Count == 1)
                {
                    // Beside one colour: absorbed only at the silhouette (its anti-aliasing toward the outside).
                    if (outside < 0.25 * (edge + outside)) continue;
                    foreach (int i in cluster) result[i] = mains[0];
                    continue;
                }
                var distance = mains.Select(m => Distances(cluster, inCluster, o, m, w, h)).ToList();
                for (int k = 0; k < cluster.Count; k++)
                {
                    uint c = rgb(o[cluster[k]]);
                    // The pair of main colours it's the best mix of, and which it leans toward.
                    int best = -1;
                    double bestError = double.MaxValue, bestShare = 0;
                    int bestA = 0, bestB = 0;
                    for (int x = 0; x < mains.Count; x++)
                        for (int y = x + 1; y < mains.Count; y++)
                        {
                            if (MixError(c, rgb(mains[x]), rgb(mains[y])) is not (double error, double share) || error > blend || error >= bestError) continue;
                            (best, bestError, bestShare, bestA, bestB) = (1, error, share, x, y);
                        }
                    int to;
                    if (best >= 0 && Math.Abs(bestShare - 0.5) > 1e-9) to = bestShare > 0.5 ? bestA : bestB;
                    else if (best >= 0) to = distance[bestA][k] <= distance[bestB][k] ? bestA : bestB;
                    else to = Enumerable.Range(0, mains.Count).MinBy(m => distance[m][k]);
                    result[cluster[k]] = mains[to];
                }
            }
            finally
            {
                foreach (int i in cluster) inCluster[i] = false;
            }
        }
        return result;
    }

    /// <summary>How far the cluster's middle is from its edge (4-joined steps): half its thickness, give or take.</summary>
    private static int Thickness(List<int> patch, bool[] inPatch, int w, int h)
    {
        var d = new Dictionary<int, int>(patch.Count);
        var queue = new Queue<int>();
        foreach (int i in patch)
            if (Neighbours(i, w, h).Count() < 4 || Neighbours(i, w, h).Any(j => !inPatch[j])) { d[i] = 1; queue.Enqueue(i); }
        int most = 1;
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            foreach (int j in Neighbours(i, w, h))
                if (inPatch[j] && !d.ContainsKey(j))
                {
                    d[j] = d[i] + 1;
                    most = Math.Max(most, d[j]);
                    queue.Enqueue(j);
                }
        }
        return most;
    }

    private static IEnumerable<int> Neighbours(int i, int w, int h)
    {
        int x = i % w, y = i / w;
        if (x > 0) yield return i - 1;
        if (y > 0) yield return i - w;
        if (x + 1 < w) yield return i + 1;
        if (y + 1 < h) yield return i + w;
    }

    /// <summary>Each of <paramref name="patch"/>'s pixels' steps (4-joined, within it) from the nearest pixel of <paramref name="side"/> beside it; far where none reach.</summary>
    private static int[] Distances(List<int> patch, bool[] inPatch, byte[] o, byte side, int w, int h)
    {
        var index = new Dictionary<int, int>(patch.Count);
        for (int k = 0; k < patch.Count; k++) index[patch[k]] = k;
        var d = new int[patch.Count];
        Array.Fill(d, int.MaxValue / 2);
        var queue = new Queue<int>();
        for (int k = 0; k < patch.Count; k++)
            if (Neighbours(patch[k], w, h).Any(j => !inPatch[j] && o[j] == side)) { d[k] = 1; queue.Enqueue(k); }
        while (queue.Count > 0)
        {
            int k = queue.Dequeue();
            foreach (int j in Neighbours(patch[k], w, h))
                if (inPatch[j] && index.TryGetValue(j, out int m) && d[m] > d[k] + 1)
                {
                    d[m] = d[k] + 1;
                    queue.Enqueue(m);
                }
        }
        return d;
    }

    /// <summary>
    /// How much of <paramref name="a"/> colour <paramref name="c"/> is, as a mix of <paramref name="a"/> and
    /// <paramref name="b"/> (0xRRGGBB), when it's within <paramref name="blend"/> levels a channel (root mean square) of the
    /// mix nearest it; null when it isn't one, or the two are too alike to tell.
    /// </summary>
    internal static double? Mix(uint c, uint a, uint b, double blend) =>
        MixError(c, a, b) is (double error, double share) && error <= blend ? share : null;

    /// <summary>How far (root mean square a channel) <paramref name="c"/> is from the nearest mix of <paramref name="a"/> and <paramref name="b"/>, and how much of <paramref name="a"/> that mix is; null when the two are too alike (under 20 levels apart).</summary>
    private static (double Error, double ShareOfA)? MixError(uint c, uint a, uint b)
    {
        static (double R, double G, double B) V(uint x) => ((x >> 16) & 0xFF, (x >> 8) & 0xFF, x & 0xFF);
        var (cr, cg, cb) = V(c);
        var (ar, ag, ab) = V(a);
        var (br, bg, bb) = V(b);
        double dr = br - ar, dg = bg - ag, db = bb - ab, len2 = dr * dr + dg * dg + db * db;
        if (len2 < 3 * 20 * 20) return null;
        double t = Math.Clamp(((cr - ar) * dr + (cg - ag) * dg + (cb - ab) * db) / len2, 0, 1);
        double er = cr - (ar + t * dr), eg = cg - (ag + t * dg), eb = cb - (ab + t * db);
        return (Math.Sqrt((er * er + eg * eg + eb * eb) / 3), 1 - t);
    }
}
