using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace MMUCS.Core.Imaging.Vector;

/// <summary>
/// A costume cel drawn as vectors: the small subset of SVG a hi-res mod's <c>cel_NNN.svg</c> is read in (written for
/// MMUCS; no SVG library). The parts it reads:
/// <list type="bullet">
/// <item><c>&lt;svg viewBox="x y w h"&gt;</c>: the area in game pixels. <c>viewBox="0 0 W H"</c> with the game cel's size
/// puts the drawing on the cel with no offset; a larger one is placed by meta.json's offset, as a PNG is. Without a
/// viewBox, <c>width</c> and <c>height</c> (plain numbers) are taken as it. Its <c>width</c>/<c>height</c> are otherwise
/// only for viewing the file.</item>
/// <item><c>&lt;path d="…" class="p23" fill="#c08040"/&gt;</c>, drawn in the file's order: <c>d</c> is SVG path data
/// (M L H V C S Q T Z, absolute and relative; arcs aren't read). The colour is the costume palette's: a class
/// <c>pN</c> names costume colour N (the cel's own pixel value), resolved through the actor's colours as it's drawn,
/// so remaps, fades and lights apply. Without one, a class <c>shadow</c> is the costume's shadow colour, and a plain
/// <c>fill</c> (an attribute or in <c>style</c>) the costume colour nearest it. <c>fill</c> is otherwise only for
/// viewing the file. <c>fill="none"</c> isn't drawn. <c>fill-rule="evenodd"</c> is read; the default is non-zero.</item>
/// <item>A path is the cel's shadow when its costume colour is one of the shadow colours (1–7), as a game pixel is:
/// in shadow mode 3 it goes into the actor's shadow layer.</item>
/// <item><c>&lt;g&gt;</c> groups are walked through; <c>transform</c> isn't read and is refused, as are the other
/// shapes (rect, circle, polygon…): convert them to paths. Anything else (title, metadata) is skipped.</item>
/// <item>Clipping: a <c>&lt;clipPath id="…"&gt;</c> of paths (in <c>&lt;defs&gt;</c> or anywhere) and
/// <c>clip-path="url(#…)"</c> on a <c>&lt;g&gt;</c> or a <c>&lt;path&gt;</c> (an attribute or in <c>style</c>): the paths
/// it covers are drawn only inside it (<see cref="Fill.Clip"/>). One clip a path; a clip inside a clipped group is refused.</item>
/// </list>
/// </summary>
public sealed record SvgCel(double X, double Y, double Width, double Height, IReadOnlyList<SvgCel.Fill> Fills)
{
    /// <summary>A path segment, in absolute viewBox units: a move, line, quadratic, cubic or close.</summary>
    public enum Op : byte { Move, Line, Quad, Cubic, Close }

    /// <summary>One segment: <see cref="Op"/> and its points (the controls, then where it ends).</summary>
    public readonly record struct Segment(Op Op, double X1 = 0, double Y1 = 0, double X2 = 0, double Y2 = 0, double X3 = 0, double Y3 = 0);

    /// <summary>
    /// A filled path: its segments, the costume colour it names (-1: none, see <see cref="Shadow"/> and <see cref="Rgb"/>),
    /// whether its class says shadow, the colour it's filled with for viewing (0xRRGGBB), its fill rule, and the shape it's
    /// clipped to (null: none; non-zero), the same list for every fill a clip covers.
    /// </summary>
    public sealed record Fill(IReadOnlyList<Segment> Path, int Index, bool Shadow, uint Rgb, bool EvenOdd, IReadOnlyList<Segment> Clip = null);

    /// <summary>The game pixels the drawing covers, from its viewBox: whole ones, rounded up.</summary>
    public int PixelWidth => Math.Max(1, (int)Math.Ceiling(Width - 1e-9));

    /// <inheritdoc cref="PixelWidth"/>
    public int PixelHeight => Math.Max(1, (int)Math.Ceiling(Height - 1e-9));

    /// <summary>Reads <paramref name="file"/>; throws <see cref="InvalidDataException"/> when it isn't in the subset.</summary>
    public static SvgCel Load(string file) => Parse(File.ReadAllText(file));

    /// <summary>Reads SVG text; throws <see cref="InvalidDataException"/> when it isn't in the subset.</summary>
    public static SvgCel Parse(string text)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true };
        double[] box = null;
        var fills = new List<(Fill Fill, string Clip)>();
        var clips = new Dictionary<string, List<Segment>>(StringComparer.Ordinal);
        // The clipped groups open (their depth and clip), and the clipPath being read (its depth and id).
        var groups = new Stack<(int Depth, string Clip)>();
        (int Depth, string Id)? inClip = null;
        bool sawSvg = false;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), settings);
            int skipDepth = -1;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (skipDepth >= 0)
                {
                    if (reader.Depth > skipDepth) continue;
                    skipDepth = -1;
                }
                string name = reader.LocalName;
                while (groups.Count > 0 && groups.Peek().Depth >= reader.Depth) groups.Pop();
                if (inClip is { } open && open.Depth >= reader.Depth) inClip = null;
                if (!sawSvg)
                {
                    if (name != "svg") throw new InvalidDataException("not an SVG");
                    sawSvg = true;
                    box = Numbers(reader.GetAttribute("viewBox"));
                    if (box == null && Number(reader.GetAttribute("width")) is double w && Number(reader.GetAttribute("height")) is double h) box = [0, 0, w, h];
                    if (box is not { Length: 4 } || box[2] <= 0 || box[3] <= 0) throw new InvalidDataException("no viewBox (x y width height)");
                    NoTransform(reader);
                    continue;
                }
                if (inClip is { } clip)
                {
                    // A clip's paths make its shape (filled non-zero), nothing else.
                    if (name == "path")
                    {
                        NoTransform(reader);
                        if (reader.GetAttribute("d") is { } cd && !string.IsNullOrWhiteSpace(cd)) clips[clip.Id].AddRange(PathData(cd));
                    }
                    else if (name != "g") throw new InvalidDataException($"<{name}> in a clipPath isn't read: only <path> is");
                    continue;
                }
                string clipOf = ClipRef(reader);
                string current = groups.Count > 0 ? groups.Peek().Clip : null;
                if (clipOf != null && current != null) throw new InvalidDataException("a clip inside a clipped group isn't read");
                switch (name)
                {
                    case "defs":
                        break;
                    case "clipPath":
                        string id = reader.GetAttribute("id") ?? throw new InvalidDataException("a clipPath without an id");
                        clips[id] = [];
                        if (!reader.IsEmptyElement) inClip = (reader.Depth, id);
                        break;
                    case "g":
                        NoTransform(reader);
                        if ((clipOf ?? current) is { } g && !reader.IsEmptyElement) groups.Push((reader.Depth, g));
                        break;
                    case "path":
                        NoTransform(reader);
                        if (ReadFill(reader) is { } fill) fills.Add((fill, clipOf ?? current));
                        break;
                    case "rect" or "circle" or "ellipse" or "line" or "polyline" or "polygon" or "text" or "image" or "use":
                        throw new InvalidDataException($"<{name}> isn't read: only <path> is (convert shapes to paths)");
                    default:
                        // title, desc, metadata, defs, an editor's own elements: not drawn.
                        if (!reader.IsEmptyElement) skipDepth = reader.Depth;
                        break;
                }
            }
        }
        catch (XmlException ex) { throw new InvalidDataException(ex.Message, ex); }
        if (!sawSvg) throw new InvalidDataException("not an SVG");
        var resolved = new List<Fill>(fills.Count);
        foreach (var (fill, clip) in fills)
            resolved.Add(clip == null ? fill
                : clips.TryGetValue(clip, out var shape) ? fill with { Clip = shape }
                : throw new InvalidDataException($"clip-path #{clip}: no clipPath has that id"));
        return new SvgCel(box[0], box[1], box[2], box[3], resolved);
    }

    /// <summary>The clipPath id an element's <c>clip-path</c> (an attribute or in <c>style</c>) names, or null.</summary>
    private static string ClipRef(XmlReader reader)
    {
        string value = reader.GetAttribute("clip-path");
        if (reader.GetAttribute("style") is { } style)
            foreach (var part in style.Split(';'))
            {
                int colon = part.IndexOf(':');
                if (colon >= 0 && part[..colon].Trim() == "clip-path") value = part[(colon + 1)..];
            }
        if (value == null || value.Trim() == "none") return null;
        value = value.Trim();
        if (!value.StartsWith("url(") || !value.EndsWith(')')) throw new InvalidDataException($"clip-path {value}: url(#id) expected");
        string inner = value[4..^1].Trim().Trim('"', '\'');
        return inner.StartsWith('#') ? inner[1..] : throw new InvalidDataException($"clip-path {value}: url(#id) expected");
    }

    private static void NoTransform(XmlReader reader)
    {
        if (!string.IsNullOrWhiteSpace(reader.GetAttribute("transform")))
            throw new InvalidDataException($"<{reader.LocalName}> has a transform, which isn't read: apply it to the paths");
    }

    private static Fill ReadFill(XmlReader reader)
    {
        string d = reader.GetAttribute("d");
        if (string.IsNullOrWhiteSpace(d)) return null;
        string fill = reader.GetAttribute("fill"), rule = reader.GetAttribute("fill-rule");
        if (reader.GetAttribute("style") is { } style)
            foreach (var part in style.Split(';'))
            {
                int colon = part.IndexOf(':');
                if (colon < 0) continue;
                string key = part[..colon].Trim(), value = part[(colon + 1)..].Trim();
                if (key == "fill") fill = value;
                else if (key == "fill-rule") rule = value;
            }
        if (fill?.Trim() == "none") return null;
        int index = -1;
        bool shadow = false;
        foreach (var cls in (reader.GetAttribute("class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (cls.Length > 1 && cls[0] == 'p' && int.TryParse(cls.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                index = n <= 255 ? n : throw new InvalidDataException($"class {cls}: a costume colour is 0–255");
            else if (cls == "shadow") shadow = true;
        uint rgb = Colour(fill) ?? 0;
        return new Fill(PathData(d), index, shadow, rgb, rule?.Trim() == "evenodd");
    }

    /// <summary>A #rgb or #rrggbb colour, or null.</summary>
    private static uint? Colour(string fill)
    {
        if (fill == null) return null;
        fill = fill.Trim();
        if (fill.Length == 4 && fill[0] == '#' && uint.TryParse(fill.AsSpan(1), NumberStyles.HexNumber, null, out uint s))
            return ((s >> 8) & 0xF) * 0x110000 + ((s >> 4) & 0xF) * 0x1100 + (s & 0xF) * 0x11;
        if (fill.Length == 7 && fill[0] == '#' && uint.TryParse(fill.AsSpan(1), NumberStyles.HexNumber, null, out uint l)) return l;
        return null;
    }

    private static double? Number(string s) =>
        s != null && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;

    private static double[] Numbers(string s)
    {
        if (s == null) return null;
        var parts = s.Split([' ', ',', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        var values = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i])) return null;
        return values;
    }

    /// <summary>SVG path data as absolute segments (H/V as lines, S/T with their reflected controls).</summary>
    public static List<Segment> PathData(string d)
    {
        var segments = new List<Segment>();
        int i = 0;
        char command = '\0';
        double x = 0, y = 0, startX = 0, startY = 0, lastCx = 0, lastCy = 0;
        char lastOp = '\0';
        void SkipSeparators() { while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ',')) i++; }
        bool AtNumber()
        {
            SkipSeparators();
            return i < d.Length && (char.IsAsciiDigit(d[i]) || d[i] is '-' or '+' or '.');
        }
        double Read()
        {
            if (!AtNumber()) throw new InvalidDataException($"path data: a number expected at {i}");
            int start = i;
            if (d[i] is '-' or '+') i++;
            bool dot = false, exp = false;
            while (i < d.Length)
            {
                char c = d[i];
                if (char.IsAsciiDigit(c)) i++;
                else if (c == '.' && !dot && !exp) { dot = true; i++; }
                else if ((c == 'e' || c == 'E') && !exp) { exp = true; i++; if (i < d.Length && d[i] is '-' or '+') i++; }
                else break;
            }
            return double.Parse(d.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        while (true)
        {
            SkipSeparators();
            if (i >= d.Length) break;
            if (char.IsLetter(d[i])) command = d[i++];
            else if (command == '\0') throw new InvalidDataException("path data doesn't start with a command");
            else if (command is 'Z' or 'z') throw new InvalidDataException($"path data: a number after Z at {i}");
            bool rel = char.IsLower(command);
            double ox = rel ? x : 0, oy = rel ? y : 0;
            char op = char.ToUpperInvariant(command);
            switch (op)
            {
                case 'M':
                    x = ox + Read(); y = oy + Read();
                    segments.Add(new Segment(Op.Move, x, y));
                    (startX, startY) = (x, y);
                    // Further pairs are lines.
                    command = rel ? 'l' : 'L';
                    break;
                case 'L':
                    x = ox + Read(); y = oy + Read();
                    segments.Add(new Segment(Op.Line, x, y));
                    break;
                case 'H':
                    x = ox + Read();
                    segments.Add(new Segment(Op.Line, x, y));
                    break;
                case 'V':
                    y = (rel ? y : 0) + Read();
                    segments.Add(new Segment(Op.Line, x, y));
                    break;
                case 'Q' or 'T':
                {
                    double cx, cy;
                    if (op == 'Q') { cx = ox + Read(); cy = oy + Read(); }
                    else (cx, cy) = lastOp is 'Q' or 'T' ? (2 * x - lastCx, 2 * y - lastCy) : (x, y);
                    x = ox + Read(); y = oy + Read();
                    segments.Add(new Segment(Op.Quad, cx, cy, x, y));
                    (lastCx, lastCy) = (cx, cy);
                    break;
                }
                case 'C' or 'S':
                {
                    double c1x, c1y;
                    if (op == 'C') { c1x = ox + Read(); c1y = oy + Read(); }
                    else (c1x, c1y) = lastOp is 'C' or 'S' ? (2 * x - lastCx, 2 * y - lastCy) : (x, y);
                    double c2x = ox + Read(), c2y = oy + Read();
                    x = ox + Read(); y = oy + Read();
                    segments.Add(new Segment(Op.Cubic, c1x, c1y, c2x, c2y, x, y));
                    (lastCx, lastCy) = (c2x, c2y);
                    break;
                }
                case 'Z':
                    segments.Add(new Segment(Op.Close));
                    (x, y) = (startX, startY);
                    break;
                case 'A':
                    throw new InvalidDataException("path data: arcs (A) aren't read; convert them to curves");
                default:
                    throw new InvalidDataException($"path data: unknown command {command}");
            }
            lastOp = op;
        }
        return segments;
    }

    /// <summary>A path's outlines as closed polygons, its curves cut into short lines.</summary>
    public static List<List<(double X, double Y)>> Polygons(IReadOnlyList<Segment> path)
    {
        var polygons = new List<List<(double, double)>>();
        List<(double X, double Y)> current = null;
        (double X, double Y) at = (0, 0), start = (0, 0);
        const int Steps = 12;
        foreach (var s in path)
        {
            switch (s.Op)
            {
                case Op.Move:
                    current = [(s.X1, s.Y1)];
                    polygons.Add(current);
                    at = start = (s.X1, s.Y1);
                    continue;
                case Op.Close:
                    at = start;
                    current = null;
                    continue;
            }
            if (current == null)
            {
                // Drawing on after a close starts again where the last outline started.
                current = [start];
                polygons.Add(current);
            }
            switch (s.Op)
            {
                case Op.Line:
                    at = (s.X1, s.Y1);
                    current.Add(at);
                    break;
                case Op.Quad:
                    for (int k = 1; k <= Steps; k++)
                    {
                        double t = k / (double)Steps, u = 1 - t;
                        current.Add((u * u * at.X + 2 * u * t * s.X1 + t * t * s.X2, u * u * at.Y + 2 * u * t * s.Y1 + t * t * s.Y2));
                    }
                    at = (s.X2, s.Y2);
                    break;
                case Op.Cubic:
                    for (int k = 1; k <= Steps; k++)
                    {
                        double t = k / (double)Steps, u = 1 - t;
                        current.Add((u * u * u * at.X + 3 * u * u * t * s.X1 + 3 * u * t * t * s.X2 + t * t * t * s.X3,
                                     u * u * u * at.Y + 3 * u * u * t * s.Y1 + 3 * u * t * t * s.Y2 + t * t * t * s.Y3));
                    }
                    at = (s.X3, s.Y3);
                    break;
            }
        }
        polygons.RemoveAll(p => p.Count < 3);
        return polygons;
    }

    /// <summary>
    /// The drawing at one sample a game pixel (<see cref="PixelWidth"/> × <see cref="PixelHeight"/>, pixel x,y sampled at
    /// its centre), or <paramref name="samples"/> each way (the result that many times wider and taller): each sample the
    /// value <paramref name="valueOf"/> gives the last fill over it (by its place in <see cref="Fills"/>), or <paramref name="empty"/>.
    /// </summary>
    public byte[] Rasterize(Func<int, byte> valueOf, byte empty, int samples = 1)
    {
        int w = PixelWidth * samples, h = PixelHeight * samples;
        var pixels = new byte[w * h];
        if (empty != 0) Array.Fill(pixels, empty);
        var clipMasks = new Dictionary<IReadOnlyList<Segment>, bool[]>(ReferenceEqualityComparer.Instance);
        for (int f = 0; f < Fills.Count; f++)
        {
            var fill = Fills[f];
            byte value = valueOf(f);
            var mask = Mask(fill.Path, fill.EvenOdd, samples);
            bool[] clip = null;
            if (fill.Clip != null && !clipMasks.TryGetValue(fill.Clip, out clip)) clipMasks[fill.Clip] = clip = Mask(fill.Clip, false, samples);
            for (int i = 0; i < mask.Length; i++)
                if (mask[i] && (clip == null || clip[i])) pixels[i] = value;
        }
        return pixels;
    }

    /// <summary>Which samples (<paramref name="samples"/> a game pixel each way, at their centres) a path covers.</summary>
    private bool[] Mask(IReadOnlyList<Segment> path, bool evenOdd, int samples)
    {
        int w = PixelWidth * samples, h = PixelHeight * samples;
        double step = 1.0 / samples;
        var mask = new bool[w * h];
        var polygons = Polygons(path);
        var crossings = new List<(double X, int Wind)>();
        for (int py = 0; py < h; py++)
        {
            double y = Y + (py + 0.5) * step;
            crossings.Clear();
            foreach (var poly in polygons)
                for (int k = 0; k < poly.Count; k++)
                {
                    var a = poly[k];
                    var b = poly[(k + 1) % poly.Count];
                    if ((a.Y <= y) == (b.Y <= y)) continue;
                    crossings.Add((a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X), a.Y < b.Y ? 1 : -1));
                }
            if (crossings.Count == 0) continue;
            crossings.Sort((p, q) => p.X.CompareTo(q.X));
            int wind = 0;
            for (int c = 0; c < crossings.Count - 1; c++)
            {
                wind += evenOdd ? 1 : crossings[c].Wind;
                if (evenOdd ? wind % 2 == 0 : wind == 0) continue;
                // Samples whose centre lies between this crossing and the next.
                int from = Math.Max(0, (int)Math.Ceiling((crossings[c].X - X) * samples - 0.5));
                int to = Math.Min(w - 1, (int)Math.Floor((crossings[c + 1].X - X) * samples - 0.5));
                for (int px = from; px <= to; px++) mask[py * w + px] = true;
            }
        }
        return mask;
    }

    /// <summary>
    /// The cel with its viewBox and every point times <paramref name="factor"/> (a clip shared between fills stays shared):
    /// a cel traced at 4× brought to game pixels with 0.25.
    /// </summary>
    public SvgCel Scaled(double factor)
    {
        var clips = new Dictionary<IReadOnlyList<Segment>, IReadOnlyList<Segment>>(ReferenceEqualityComparer.Instance);
        IReadOnlyList<Segment> Path(IReadOnlyList<Segment> path) => path.Select(s => s with
        {
            X1 = s.X1 * factor, Y1 = s.Y1 * factor, X2 = s.X2 * factor, Y2 = s.Y2 * factor, X3 = s.X3 * factor, Y3 = s.Y3 * factor,
        }).ToList();
        var fills = Fills.Select(f => f with
        {
            Path = Path(f.Path),
            Clip = f.Clip == null ? null : clips.TryGetValue(f.Clip, out var c) ? c : clips[f.Clip] = Path(f.Clip),
        }).ToList();
        return new SvgCel(X * factor, Y * factor, Width * factor, Height * factor, fills);
    }

    // --- Writing ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The cel as SVG text: its viewBox in game pixels, shown at <paramref name="viewScale"/> times that by a viewer, and
    /// each fill as a path with its costume colour's class (<c>pN</c>) and its viewing colour (a shadow's 40% black).
    /// </summary>
    public string Write(int viewScale, Func<Fill, bool> isShadow = null)
    {
        var sb = new StringBuilder();
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"").Append(Num(X)).Append(' ').Append(Num(Y)).Append(' ')
          .Append(Num(Width)).Append(' ').Append(Num(Height)).Append("\" width=\"").Append(Num(Width * viewScale))
          .Append("\" height=\"").Append(Num(Height * viewScale)).Append("\">\n");
        // Each clip once, as a clipPath; the fills it covers in a group (one a run of fills with the same clip).
        var clipIds = new Dictionary<IReadOnlyList<Segment>, string>(ReferenceEqualityComparer.Instance);
        foreach (var fill in Fills)
            if (fill.Clip != null && !clipIds.ContainsKey(fill.Clip)) clipIds[fill.Clip] = $"c{clipIds.Count}";
        if (clipIds.Count > 0)
        {
            sb.Append("<defs>\n");
            foreach (var (clip, id) in clipIds) sb.Append("<clipPath id=\"").Append(id).Append("\"><path d=\"").Append(PathText(clip)).Append("\"/></clipPath>\n");
            sb.Append("</defs>\n");
        }
        IReadOnlyList<Segment> open = null;
        foreach (var fill in Fills)
        {
            if (!ReferenceEquals(fill.Clip, open))
            {
                if (open != null) sb.Append("</g>\n");
                if (fill.Clip != null) sb.Append("<g clip-path=\"url(#").Append(clipIds[fill.Clip]).Append(")\">\n");
                open = fill.Clip;
            }
            sb.Append("<path");
            if (fill.Index >= 0 || fill.Shadow) sb.Append(" class=\"").Append(fill.Index >= 0 ? $"p{fill.Index}" : "shadow").Append('"');
            if (isShadow?.Invoke(fill) == true) sb.Append(" fill=\"#000\" fill-opacity=\".4\"");
            else sb.Append(" fill=\"#").Append(fill.Rgb.ToString("x6")).Append('"');
            if (fill.EvenOdd) sb.Append(" fill-rule=\"evenodd\"");
            sb.Append(" d=\"").Append(PathText(fill.Path)).Append("\"/>\n");
        }
        if (open != null) sb.Append("</g>\n");
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    /// <summary>Path data for segments: relative commands, a command letter only where it changes.</summary>
    public static string PathText(IReadOnlyList<Segment> path)
    {
        var sb = new StringBuilder();
        double x = 0, y = 0, sx = 0, sy = 0;
        char last = '\0';
        void Command(char c)
        {
            if (c != last || c == 'm') sb.Append(c);
            else sb.Append(' ');
            last = c == 'm' ? 'l' : c;
        }
        void Pair(double px, double py, bool first)
        {
            if (!first) sb.Append(' ');
            string a = Num(px - x), b = Num(py - y);
            sb.Append(a);
            if (!b.StartsWith('-')) sb.Append(' ');
            sb.Append(b);
        }
        foreach (var s in path)
            switch (s.Op)
            {
                case Op.Move:
                    Command('m'); Pair(s.X1, s.Y1, true);
                    (x, y) = (sx, sy) = (s.X1, s.Y1);
                    break;
                case Op.Line:
                    Command('l'); Pair(s.X1, s.Y1, true);
                    (x, y) = (s.X1, s.Y1);
                    break;
                case Op.Quad:
                    Command('q'); Pair(s.X1, s.Y1, true); Pair(s.X2, s.Y2, false);
                    (x, y) = (s.X2, s.Y2);
                    break;
                case Op.Cubic:
                    Command('c'); Pair(s.X1, s.Y1, true); Pair(s.X2, s.Y2, false); Pair(s.X3, s.Y3, false);
                    (x, y) = (s.X3, s.Y3);
                    break;
                case Op.Close:
                    sb.Append('z');
                    last = 'z';
                    (x, y) = (sx, sy);
                    break;
            }
        return sb.ToString();
    }

    /// <summary>A number in the fewest characters: up to 3 decimals, no leading zero.</summary>
    private static string Num(double v)
    {
        string s = Math.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);
        if (s == "-0") return "0";
        if (s.StartsWith("0.")) return s[1..];
        if (s.StartsWith("-0.")) return "-" + s[2..];
        return s;
    }
}
