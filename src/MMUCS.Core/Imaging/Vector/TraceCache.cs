using System;
using System.Collections.Generic;
using System.IO;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// Traced cels kept so the same trace isn't done twice (<see cref="CostumeTracing.TraceCached"/>): the last few in memory,
/// and every one in <see cref="WorkCache"/> as an exact copy of the <see cref="SvgCel"/> (not its SVG text, which rounds).
/// A key names everything a trace is made from, MMUCS.Core's build among it, so a trace from older code is never used.
/// </summary>
public static class TraceCache
{
    private const string Kind = "traced";
    private const int Remembered = 64;
    private static readonly Dictionary<string, SvgCel> _recent = [];
    private static readonly Queue<string> _order = new();

    /// <summary>MMUCS.Core's build: a key holds it, so a change to the tracer makes new traces.</summary>
    public static readonly string Build = typeof(TraceCache).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    /// <summary>The trace kept for <paramref name="key"/>, or null.</summary>
    public static SvgCel Find(string key)
    {
        lock (_recent)
            if (_recent.TryGetValue(key, out var svg)) return svg;
        if (WorkCache.Find(Kind, key, ".bin") is not { } file) return null;
        try
        {
            using var stream = File.OpenRead(file);
            var svg = Read(stream);
            Remember(key, svg);
            return svg;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { return null; }
    }

    /// <summary>Keeps <paramref name="svg"/> as the trace for <paramref name="key"/>.</summary>
    public static void Save(string key, SvgCel svg)
    {
        Remember(key, svg);
        WorkCache.Save(Kind, key, ".bin", stream => Write(stream, svg));
    }

    private static readonly Dictionary<string, object> _memo = [];
    private static readonly Queue<string> _memoOrder = new();

    /// <summary>A stage of a trace kept in memory only (the last few): made by <paramref name="make"/> the first time.</summary>
    public static T Memo<T>(string key, Func<T> make) where T : class
    {
        lock (_memo)
            if (_memo.TryGetValue(key, out var kept) && kept is T t) return t;
        var made = make();
        lock (_memo)
        {
            if (_memo.TryAdd(key, made)) _memoOrder.Enqueue(key);
            while (_memoOrder.Count > 4) _memo.Remove(_memoOrder.Dequeue());
        }
        return made;
    }

    /// <summary>Forgets the traces kept in memory (after <see cref="WorkCache.Clear"/>).</summary>
    public static void Forget()
    {
        lock (_recent) { _recent.Clear(); _order.Clear(); }
        lock (_memo) { _memo.Clear(); _memoOrder.Clear(); }
    }

    private static void Remember(string key, SvgCel svg)
    {
        lock (_recent)
        {
            if (_recent.TryAdd(key, svg)) _order.Enqueue(key);
            while (_order.Count > Remembered) _recent.Remove(_order.Dequeue());
        }
    }

    // ── An SvgCel, exactly ──────────────────────────────────────────────────

    private const int Magic = 0x31435653; // "SVC1"

    public static void Write(Stream stream, SvgCel svg)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(svg.X); w.Write(svg.Y); w.Write(svg.Width); w.Write(svg.Height);
        // Clips are shared between fills: each written once, then named by number.
        var clips = new Dictionary<IReadOnlyList<SvgCel.Segment>, int>(ReferenceEqualityComparer.Instance);
        var clipList = new List<IReadOnlyList<SvgCel.Segment>>();
        foreach (var f in svg.Fills)
            if (f.Clip != null && clips.TryAdd(f.Clip, clipList.Count)) clipList.Add(f.Clip);
        w.Write(clipList.Count);
        foreach (var c in clipList) WritePath(w, c);
        w.Write(svg.Fills.Count);
        foreach (var f in svg.Fills)
        {
            w.Write(f.Index); w.Write(f.Shadow); w.Write(f.Rgb); w.Write(f.EvenOdd);
            w.Write(f.Clip == null ? -1 : clips[f.Clip]);
            WritePath(w, f.Path);
        }
    }

    public static SvgCel Read(Stream stream)
    {
        using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() != Magic) throw new InvalidDataException("not a traced cel");
        double x = r.ReadDouble(), y = r.ReadDouble(), width = r.ReadDouble(), height = r.ReadDouble();
        var clips = new List<IReadOnlyList<SvgCel.Segment>>();
        for (int n = r.ReadInt32(), i = 0; i < n; i++) clips.Add(ReadPath(r));
        var fills = new List<SvgCel.Fill>();
        for (int n = r.ReadInt32(), i = 0; i < n; i++)
        {
            int index = r.ReadInt32();
            bool shadow = r.ReadBoolean();
            uint rgb = r.ReadUInt32();
            bool evenOdd = r.ReadBoolean();
            int clip = r.ReadInt32();
            fills.Add(new SvgCel.Fill(ReadPath(r), index, shadow, rgb, evenOdd, clip < 0 ? null : clips[clip]));
        }
        return new SvgCel(x, y, width, height, fills);
    }

    private static void WritePath(BinaryWriter w, IReadOnlyList<SvgCel.Segment> path)
    {
        w.Write(path.Count);
        foreach (var s in path)
        {
            w.Write((byte)s.Op);
            int n = Points(s.Op);
            if (n >= 1) { w.Write(s.X1); w.Write(s.Y1); }
            if (n >= 2) { w.Write(s.X2); w.Write(s.Y2); }
            if (n >= 3) { w.Write(s.X3); w.Write(s.Y3); }
        }
    }

    private static List<SvgCel.Segment> ReadPath(BinaryReader r)
    {
        int count = r.ReadInt32();
        var path = new List<SvgCel.Segment>(count);
        for (int i = 0; i < count; i++)
        {
            var op = (SvgCel.Op)r.ReadByte();
            int n = Points(op);
            double x1 = 0, y1 = 0, x2 = 0, y2 = 0, x3 = 0, y3 = 0;
            if (n >= 1) (x1, y1) = (r.ReadDouble(), r.ReadDouble());
            if (n >= 2) (x2, y2) = (r.ReadDouble(), r.ReadDouble());
            if (n >= 3) (x3, y3) = (r.ReadDouble(), r.ReadDouble());
            path.Add(new SvgCel.Segment(op, x1, y1, x2, y2, x3, y3));
        }
        return path;
    }

    private static int Points(SvgCel.Op op) => op switch
    {
        SvgCel.Op.Close => 0,
        SvgCel.Op.Quad => 2,
        SvgCel.Op.Cubic => 3,
        _ => 1,
    };
}
