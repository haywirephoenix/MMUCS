using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MMUCS.Core.Imaging;

/// <summary>
/// Sprite sheets of the export's images (with its Sheets option, in place of a PNG apiece: a costume's folder gets
/// sheet.png, a room's objects/ folder sheet.png), for an upscaler that does better seeing a costume's cels (or a room's object
/// images) together, such as a ComfyUI workflow: they draw alike from cel to cel. A sheet is a PNG and, beside it, a
/// "&lt;same name&gt;.sheet.json" that says where each image is in it, in the sheet's (game) pixels, and which file of
/// a mod it is ("rooms/009_cannon/costumes/akos_00BE5A10/cel_004.png"):
/// <code>
/// { "version": 1, "kind": "costume", "width": 512, "height": 384,
///   "frames": [ { "file": "rooms/…/cel_000.png", "x": 4, "y": 4, "w": 41, "h": 92 }, … ] }
/// </code>
/// A costume's cels are on a grid, each in a cell of one size with the cels' own origins lined up (their AKOS
/// rel x/y), so a walk reads as a strip, unless that leaves the cells mostly empty; a room's object images, which have
/// nothing to line up, are packed in rows.
/// Every image has <see cref="Padding"/> see-through pixels round it, so an upscaler's smoothing doesn't carry one
/// into the next, coloured as its edges (<see cref="Bleed"/>) for one that upscales the alpha apart, and a sheet is at most <see cref="MaxSide"/> pixels a side (more go on further pages, "_p1"…),
/// its sides a multiple of <see cref="Align"/>. A mod can hold a sheet in place of its images' own PNGs
/// (<see cref="ModSheets"/>: upscaled to the mod's scale, with its transparency), or <see cref="SheetUnpacker"/> cuts an
/// upscaled one back into the mod's own files.
/// </summary>
public static class SpriteSheet
{
    /// <summary>See-through game pixels round each image, and at the sheet's edges.</summary>
    public const int Padding = 4;

    /// <summary>A sheet's largest side in game pixels (4096 at 4×); an image bigger than that gets a page of its own.</summary>
    public const int MaxSide = 1024;

    /// <summary>A sheet's sides are a multiple of this (diffusion models work in blocks of 8).</summary>
    public const int Align = 8;

    /// <summary>A sheet's layout file's ending, after the PNG's name without ".png".</summary>
    public const string LayoutExtension = ".sheet.json";

    /// <summary>
    /// A grid whose cells the images fill less than this share of is too empty (a costume whose cels are spread over the
    /// screen, a close-up's layers): the images are packed in rows instead.
    /// </summary>
    private const double MinGridFill = 0.25;

    /// <summary>An image to put on a sheet: the mod file it is, its pixels, and where its origin is (lined up on a grid).</summary>
    public sealed record Frame(string File, RgbaImage Image, int AnchorX = 0, int AnchorY = 0);

    /// <summary>An image's place on a sheet, in the sheet's pixels.</summary>
    public sealed record Rect(string File, int X, int Y, int W, int H);

    /// <summary>A sheet's layout: what it holds (costume, objects), its size, and its images' places.</summary>
    public sealed record Layout(string Kind, int Width, int Height, IReadOnlyList<Rect> Frames);

    /// <summary>
    /// The pages <paramref name="frames"/> go on: on a grid with their origins lined up when <paramref name="anchored"/>
    /// (and the cell isn't too big or empty), else packed in rows, tallest first.
    /// </summary>
    public static List<Layout> Arrange(IReadOnlyList<Frame> frames, string kind, bool anchored)
    {
        if (frames.Count == 0) return [];
        if (anchored && Grid(frames, kind) is { } grid) return grid;
        return Shelves(frames, kind);
    }

    private static List<Layout> Grid(IReadOnlyList<Frame> frames, string kind)
    {
        int left = frames.Min(f => f.AnchorX), top = frames.Min(f => f.AnchorY);
        int cellW = frames.Max(f => f.AnchorX + f.Image.Width) - left, cellH = frames.Max(f => f.AnchorY + f.Image.Height) - top;
        long drawn = frames.Sum(f => (long)f.Image.Width * f.Image.Height);
        if (cellW + 2 * Padding > MaxSide || cellH + 2 * Padding > MaxSide || drawn < MinGridFill * cellW * cellH * frames.Count) return null;
        int pitchW = cellW + Padding, pitchH = cellH + Padding;
        int maxCols = (MaxSide - Padding) / pitchW, maxRows = (MaxSide - Padding) / pitchH, perPage = maxCols * maxRows;
        var pages = new List<Layout>();
        for (int start = 0; start < frames.Count; start += perPage)
        {
            int n = Math.Min(perPage, frames.Count - start);
            // As near square as the page allows.
            int cols = Math.Clamp((int)Math.Ceiling(Math.Sqrt(n * (double)pitchH / pitchW)), 1, maxCols);
            cols = Math.Min(maxCols, Math.Max(cols, (n + maxRows - 1) / maxRows));
            int rows = (n + cols - 1) / cols;
            var rects = new List<Rect>(n);
            for (int i = 0; i < n; i++)
            {
                var f = frames[start + i];
                int x = Padding + i % cols * pitchW + f.AnchorX - left, y = Padding + i / cols * pitchH + f.AnchorY - top;
                rects.Add(new Rect(f.File, x, y, f.Image.Width, f.Image.Height));
            }
            pages.Add(new Layout(kind, AlignUp(Padding + cols * pitchW), AlignUp(Padding + rows * pitchH), rects));
        }
        return pages;
    }

    private static List<Layout> Shelves(IReadOnlyList<Frame> frames, string kind)
    {
        var pages = new List<Layout>();
        var rects = new List<Rect>();
        int x = Padding, y = Padding, rowH = 0, right = 0, bottom = 0;
        void Finish()
        {
            if (rects.Count == 0) return;
            pages.Add(new Layout(kind, AlignUp(right + Padding), AlignUp(bottom + Padding), [.. rects.OrderBy(r => r.File, StringComparer.Ordinal)]));
            rects.Clear();
            x = y = Padding;
            rowH = right = bottom = 0;
        }
        foreach (var f in frames.OrderByDescending(f => f.Image.Height).ThenBy(f => f.File, StringComparer.Ordinal))
        {
            int w = f.Image.Width, h = f.Image.Height;
            if (w + 2 * Padding > MaxSide || h + 2 * Padding > MaxSide)
            {
                // Too big to share a page: one of its own, its size.
                pages.Add(new Layout(kind, AlignUp(w + 2 * Padding), AlignUp(h + 2 * Padding), [new Rect(f.File, Padding, Padding, w, h)]));
                continue;
            }
            if (x + w + Padding > MaxSide) { x = Padding; y += rowH + Padding; rowH = 0; }
            if (y + h + Padding > MaxSide) Finish();
            rects.Add(new Rect(f.File, x, y, w, h));
            right = Math.Max(right, x + w);
            bottom = Math.Max(bottom, y + h);
            rowH = Math.Max(rowH, h);
            x += w + Padding;
        }
        Finish();
        return pages;
    }

    private static int AlignUp(int n) => (n + Align - 1) / Align * Align;

    /// <summary>The PNG of page <paramref name="page"/> of the sheets named <paramref name="stem"/> (a path without ".png").</summary>
    public static string PagePicture(string stem, int page) => page == 0 ? stem + ".png" : $"{stem}_p{page}.png";

    /// <summary>The layout file beside a sheet's PNG.</summary>
    public static string LayoutOf(string picture) => Path.ChangeExtension(picture, null) + LayoutExtension;

    /// <summary>
    /// Writes <paramref name="frames"/> as sheets named <paramref name="stem"/> (a path without ".png": "stem.png",
    /// "stem_p1.png"…), each with its layout file. Returns the PNGs written.
    /// </summary>
    public static List<string> Write(string stem, string kind, IReadOnlyList<Frame> frames, bool anchored)
    {
        var written = new List<string>();
        var byFile = frames.ToDictionary(f => f.File, StringComparer.Ordinal);
        var pages = Arrange(frames, kind, anchored);
        string dir = Path.GetDirectoryName(stem);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        for (int p = 0; p < pages.Count; p++)
        {
            string picture = PagePicture(stem, p);
            Draw(pages[p], byFile).SavePng(picture);
            WriteLayout(LayoutOf(picture), pages[p]);
            written.Add(picture);
        }
        return written;
    }

    /// <summary>
    /// A page drawn: each image at its place, see-through round them, with the see-through pixels near an image's
    /// opaque ones given the nearest one's colour (see <see cref="Bleed"/>).
    /// </summary>
    public static RgbaImage Draw(Layout layout, IReadOnlyDictionary<string, Frame> frames)
    {
        var sheet = RgbaImage.CreateEmpty(layout.Width, layout.Height);
        foreach (var r in layout.Frames)
        {
            var src = frames[r.File].Image;
            for (int y = 0; y < r.H; y++)
                Buffer.BlockCopy(src.Data, y * src.Stride, sheet.Data, ((r.Y + y) * layout.Width + r.X) * 4, r.W * 4);
        }
        Bleed(sheet);
        return sheet;
    }

    /// <summary>How far (game pixels) <see cref="Bleed"/> carries the opaque pixels' colours into the see-through ones.</summary>
    public const int BleedReach = 8;

    /// <summary>
    /// Gives each wholly see-through pixel within <see cref="BleedReach"/> of an opaque one that pixel's colour, still
    /// see-through: an upscaler that works on the colour and the alpha apart (a ComfyUI workflow running the mask through
    /// the model too, Real-ESRGAN's alpha upsampler) then smooths an image's edges into its own colours, not the black
    /// (or a matte) round it, which would leave a dark (or coloured) fringe where the upscaled alpha is part see-through.
    /// A shadow's pixels (part see-through) keep their colour and don't spread it. Nothing reads a see-through pixel's
    /// colour otherwise.
    /// </summary>
    public static void Bleed(RgbaImage image)
    {
        int w = image.Width, h = image.Height;
        var data = image.Data;
        var reach = new byte[w * h];
        var queue = new Queue<int>();
        for (int i = 0; i < w * h; i++)
            if (data[i * 4 + 3] == 255) queue.Enqueue(i);
            else reach[i] = data[i * 4 + 3] == 0 ? byte.MaxValue : (byte)0;
        while (queue.Count > 0)
        {
            int i = queue.Dequeue(), x = i % w, y = i / w, next = data[i * 4 + 3] == 255 ? 1 : reach[i] + 1;
            if (next > BleedReach) continue;
            for (int d = 0; d < 4; d++)
            {
                int nx = x + (d == 0 ? -1 : d == 1 ? 1 : 0), ny = y + (d == 2 ? -1 : d == 3 ? 1 : 0);
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                int j = ny * w + nx;
                if (reach[j] != byte.MaxValue) continue;
                reach[j] = (byte)next;
                Buffer.BlockCopy(data, i * 4, data, j * 4, 3);
                queue.Enqueue(j);
            }
        }
    }

    public static void WriteLayout(string file, Layout layout)
    {
        var frames = new JsonArray();
        foreach (var r in layout.Frames)
            frames.Add(new JsonObject { ["file"] = r.File.Replace('\\', '/'), ["x"] = r.X, ["y"] = r.Y, ["w"] = r.W, ["h"] = r.H });
        var root = new JsonObject
        {
            ["version"] = 1, ["kind"] = layout.Kind, ["width"] = layout.Width, ["height"] = layout.Height, ["frames"] = frames,
        };
        File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// A layout file's text without the frames whose file name (the last part of its path) is in <paramref name="names"/>:
    /// a pack's sheet whose images were taken out (<see cref="ModPacker"/>). Text that isn't a layout is given back as it is.
    /// </summary>
    public static string WithoutFrames(string layoutText, ISet<string> names)
    {
        if (JsonNode.Parse(layoutText) is not JsonObject root || root["frames"] is not JsonArray frames) return layoutText;
        foreach (var f in frames.ToList())
            if (f?["file"]?.GetValue<string>() is { } file && names.Contains(file.Replace('\\', '/')[(file.Replace('\\', '/').LastIndexOf('/') + 1)..]))
                frames.Remove(f);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>A layout file read; it throws <see cref="InvalidDataException"/> when it isn't one.</summary>
    public static Layout ReadLayout(string file)
    {
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new InvalidDataException("not a JSON object");
            int width = (int)root["width"], height = (int)root["height"];
            var rects = new List<Rect>();
            foreach (var f in root["frames"] as JsonArray ?? throw new InvalidDataException("no frames"))
            {
                var r = new Rect((string)f["file"], (int)f["x"], (int)f["y"], (int)f["w"], (int)f["h"]);
                if (string.IsNullOrEmpty(r.File) || Path.IsPathRooted(r.File) || r.File.Split('/', '\\').Contains(".."))
                    throw new InvalidDataException($"frame file \"{r.File}\" isn't a path inside a mod");
                if (r.X < 0 || r.Y < 0 || r.W <= 0 || r.H <= 0 || r.X + r.W > width || r.Y + r.H > height)
                    throw new InvalidDataException($"{r.File} is outside the {width}×{height} sheet");
                rects.Add(r);
            }
            return new Layout((string)root["kind"], width, height, rects);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NullReferenceException or ArgumentException)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }
}
