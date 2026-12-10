using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MMUCS.Core.Imaging;

/// <summary>
/// Cuts upscaled sprite sheets (<see cref="SpriteSheet"/>) back into a hi-res mod's files. The sheets an export wrote
/// (anywhere under its folder, each PNG with its .sheet.json) say what's where; the upscaled pictures can be anywhere and
/// named anything (ComfyUI's "ComfyUI_00012_.png"): each is matched to the exported sheet whose size it is a whole
/// number of times (within 2%, as a workflow may round a side to its model's block) and whose picture it is, by
/// comparing it brought down to the sheet's size with the sheet over the picture's own background (black, white or
/// a workflow's matte colour, its average where the sheet is see-through). A picture a little off its sheet's size
/// times the scale is stretched to it. A picture with no see-through pixels (ComfyUI's image tensors drop the alpha unless the workflow upscales
/// the mask too) takes the exported sheet's, enlarged smoothly; one that has them has its alpha tidied
/// (<see cref="ModSheets.TidyAlpha(RgbaImage)"/>). <see cref="Write"/> writes each image of a matched
/// sheet to its file in the mod at the scale (a costume cel's PNG is its area times the scale, so it needs no
/// offset) and the scale to mod.json. <c>mprobe sheets</c> and the Modding Tools window's Actors run it. A sheet
/// upscaled to exactly the scale, named as the export named it and with its transparency, needs no cutting: the mod
/// reads it as it is (<see cref="ModSheets"/>).
/// </summary>
public static class SheetUnpacker
{
    /// <summary>Below this a picture isn't taken as a sheet's.</summary>
    public const double Sure = 0.9;

    /// <summary>How far a picture's sides may be from its sheet's times the scale, as a share.</summary>
    private const double SizeTolerance = 0.02;

    /// <summary>Or this many pixels (a workflow rounding a side to its model's 64), up to a tenth of the side.</summary>
    private const int SizeSlack = 64;

    /// <summary>An exported sheet: its PNG, its layout, and its picture brought down for comparing (when needed).</summary>
    public sealed class Sheet
    {
        public string Picture { get; init; }
        /// <summary>Its path under the export's folder, with '/'.</summary>
        public string Name { get; init; }
        public SpriteSheet.Layout Layout { get; init; }
        internal float[] Values, Coverage;
    }

    /// <summary>An upscaled picture: what it matched (null: nothing), at what scale, how alike, and what's worth knowing.</summary>
    public sealed class Match
    {
        public string Picture { get; init; }
        public string Name { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public Sheet Sheet { get; internal set; }
        public int Scale { get; internal set; }
        public double Score { get; internal set; }
        public string Note { get; internal set; }

        public override string ToString() =>
            $"{Name,-36} {(Sheet == null ? "-" : $"{Sheet.Name} ×{Scale}"),-64} {(Sheet != null ? Score.ToString("0.000") : "     ")}{(Note != null ? "   " + Note : "")}";
    }

    public sealed class Result
    {
        public List<Sheet> Sheets { get; } = [];
        public List<Match> Pictures { get; } = [];
        /// <summary>Sheets folder problems: a layout that won't read, a sheet without its PNG.</summary>
        public List<string> Problems { get; } = [];
        public IEnumerable<Match> Matched => Pictures.Where(p => p.Sheet != null);
        /// <summary>The scale most matched pictures are at: the mod's.</summary>
        public int Scale => Matched.GroupBy(p => p.Scale).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).Select(g => g.Key).FirstOrDefault();
        /// <summary>The images the matched sheets hold, which <see cref="Write"/> writes.</summary>
        public int FrameCount => Matched.Where(p => p.Scale == Scale).SelectMany(p => p.Sheet.Layout.Frames).Select(f => f.File).Distinct().Count();
    }

    /// <summary>The exported sheets under <paramref name="sheetsDir"/>: each .sheet.json with its PNG.</summary>
    public static List<Sheet> Sheets(string sheetsDir, List<string> problems = null)
    {
        var sheets = new List<Sheet>();
        foreach (var file in Directory.EnumerateFiles(sheetsDir, "*" + SpriteSheet.LayoutExtension, SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string picture = file[..^SpriteSheet.LayoutExtension.Length] + ".png";
            string name = Path.GetRelativePath(sheetsDir, picture).Replace('\\', '/');
            if (!File.Exists(picture)) { problems?.Add($"{name}: missing (its layout is there)"); continue; }
            try { sheets.Add(new Sheet { Picture = picture, Name = name, Layout = SpriteSheet.ReadLayout(file) }); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { problems?.Add($"{Path.GetFileName(file)}: {ex.Message}"); }
        }
        return sheets;
    }

    /// <summary>The PNGs under <paramref name="dir"/> to match, by path; none of the exported sheets themselves.</summary>
    public static List<string> Pictures(string dir, string sheetsDir) => [.. Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories)
        .Where(f => !File.Exists(SpriteSheet.LayoutOf(f)) || !Path.GetFullPath(f).StartsWith(Path.GetFullPath(sheetsDir), StringComparison.OrdinalIgnoreCase))
        .Order(StringComparer.Ordinal)];

    /// <summary>
    /// Matches each upscaled PNG under <paramref name="upscaledDir"/> with the sheets an export wrote under
    /// <paramref name="sheetsDir"/>; with <paramref name="scale"/>, only at that scale.
    /// </summary>
    public static Result Find(string sheetsDir, string upscaledDir, int? scale = null, IProgress<(int Done, int Total, string Item)> progress = null, CancellationToken cancel = default)
    {
        var result = new Result();
        result.Sheets.AddRange(Sheets(sheetsDir, result.Problems));
        var files = Pictures(upscaledDir, sheetsDir);
        for (int i = 0; i < files.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(upscaledDir, files[i]).Replace('\\', '/');
            progress?.Report((i, files.Count, name));
            if (!TryReadSize(files[i], out int w, out int h))
            {
                result.Pictures.Add(new Match { Picture = files[i], Name = name, Note = "not a PNG" });
                continue;
            }
            var match = new Match { Picture = files[i], Name = name, Width = w, Height = h };
            result.Pictures.Add(match);
            var candidates = result.Sheets.Select(s => (Sheet: s, Scale: ScaleOf(w, h, s.Layout)))
                .Where(c => c.Scale >= 2 && (scale == null || c.Scale == scale)).ToList();
            if (candidates.Count == 0)
            {
                match.Note = $"{w}×{h} is no exported sheet's size times {(scale is int s ? s : "a whole number")}";
                continue;
            }
            try
            {
                var image = Load(files[i]);
                var bySize = new Dictionary<(int, int), float[]>();
                match.Score = double.NegativeInfinity;
                foreach (var (sheet, s) in candidates)
                {
                    var size = (sheet.Layout.Width, sheet.Layout.Height);
                    if (sheet.Values == null)
                    {
                        var picture = Load(sheet.Picture);
                        sheet.Coverage = new float[size.Width * size.Height];
                        sheet.Values = Values(picture, size.Width, size.Height, sheet.Coverage);
                    }
                    if (!bySize.TryGetValue(size, out var values)) bySize[size] = values = Values(image, size.Width, size.Height);
                    double score = Similarity(values, OverBackground(sheet, values));
                    // Equal scores (both discs' copies of a room) keep the first: they write the same files.
                    if (score > match.Score) (match.Sheet, match.Scale, match.Score) = (sheet, s, score);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                (match.Sheet, match.Scale, match.Score, match.Note) = (null, 0, 0, ex.Message);
                continue;
            }
            if (match.Score < Sure)
            {
                match.Note = $"closest {match.Sheet.Name} {match.Score:0.000}, under {Sure}";
                match.Sheet = null;
            }
        }
        // Two pictures of one sheet: the closer one.
        foreach (var group in result.Matched.GroupBy(m => m.Sheet).Where(g => g.Count() > 1).ToList())
            foreach (var lost in group.OrderByDescending(m => m.Score).Skip(1))
            {
                lost.Note = $"{group.Key.Name} has a closer picture, {group.OrderByDescending(m => m.Score).First().Name}";
                lost.Sheet = null;
            }
        foreach (var m in result.Matched.Where(m => m.Scale != result.Scale).ToList())
            m.Note = $"×{m.Scale} where most are ×{result.Scale}: left out";
        foreach (var s in result.Sheets) s.Values = s.Coverage = null;
        progress?.Report((files.Count, files.Count, null));
        return result;
    }

    /// <summary>
    /// Makes <paramref name="modDir"/> a hi-res mod at the result's scale: mod.json's "scale" and each image of every
    /// sheet matched at that scale cut out to its file. Returns a line for each sheet.
    /// </summary>
    public static List<string> Write(Result result, string modDir, IProgress<(int Done, int Total, string Item)> progress = null, CancellationToken cancel = default)
    {
        var lines = new List<string>();
        int scale = result.Scale;
        if (scale < 2) return lines;
        GameMods.SetScale(modDir, scale);
        lines.Add($"mod.json: scale {scale}");
        var matched = result.Matched.Where(m => m.Scale == scale).ToList();
        for (int i = 0; i < matched.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var m = matched[i];
            progress?.Report((i, matched.Count, m.Name));
            var layout = m.Sheet.Layout;
            var image = Fit(Load(m.Picture), layout.Width * scale, layout.Height * scale);
            if (!HasSeeThrough(image)) image = WithAlpha(image, Load(m.Sheet.Picture), scale);
            else ModSheets.TidyAlpha(image);
            foreach (var r in layout.Frames)
                Crop(image, r.X * scale, r.Y * scale, r.W * scale, r.H * scale).SavePng(Path.Combine(modDir, r.File));
            lines.Add($"wrote {layout.Frames.Count} image{(layout.Frames.Count == 1 ? "" : "s")} from {m.Name} ({m.Sheet.Name})");
        }
        progress?.Report((matched.Count, matched.Count, null));
        return lines;
    }

    /// <summary>The whole number a picture's sides are of the sheet's (within the tolerance), or 0.</summary>
    public static int ScaleOf(int width, int height, SpriteSheet.Layout layout)
    {
        int s = (int)Math.Round(width / (double)layout.Width);
        if (s < 1) return 0;
        bool Near(int side, int sheetSide)
        {
            double want = sheetSide * (double)s;
            return Math.Abs(side - want) <= Math.Max(SizeTolerance * want, Math.Min(SizeSlack, want / 10));
        }
        return Near(width, layout.Width) && Near(height, layout.Height) ? s : 0;
    }

    /// <summary>A PNG's size from its header, without decoding it.</summary>
    private static bool TryReadSize(string file, out int width, out int height)
    {
        width = height = 0;
        Span<byte> head = stackalloc byte[24];
        using (var fs = File.OpenRead(file))
            if (fs.Read(head) < 24) return false;
        if (head[0] != 137 || head[1] != 'P' || head[2] != 'N' || head[3] != 'G') return false;
        width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[16..]);
        height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[20..]);
        return width > 0 && height > 0;
    }

    private static RgbaImage Load(string file)
    {
        var png = PngReader.Load(file);
        var argb = png.ToArgb();
        var rgba = new byte[argb.Length * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            rgba[i * 4] = (byte)(c >> 16); rgba[i * 4 + 1] = (byte)(c >> 8); rgba[i * 4 + 2] = (byte)c; rgba[i * 4 + 3] = (byte)(c >> 24);
        }
        return new RgbaImage(png.Width, png.Height, rgba);
    }

    /// <summary>
    /// The picture in <paramref name="w"/>×<paramref name="h"/> squares averaged, each square's colour over black, and
    /// into <paramref name="coverage"/> how much of each square isn't see-through.
    /// </summary>
    private static float[] Values(RgbaImage image, int w, int h, float[] coverage = null)
    {
        var dst = new float[w * h * 3];
        double sx = image.Width / (double)w, sy = image.Height / (double)h;
        for (int y = 0; y < h; y++)
        {
            int y0 = (int)(y * sy), y1 = Math.Max(y0 + 1, (int)((y + 1) * sy));
            for (int x = 0; x < w; x++)
            {
                int x0 = (int)(x * sx), x1 = Math.Max(x0 + 1, (int)((x + 1) * sx));
                float r = 0, g = 0, b = 0, cover = 0;
                int n = 0;
                for (int py = y0; py < y1 && py < image.Height; py++)
                    for (int px = x0; px < x1 && px < image.Width; px++)
                    {
                        int p = (py * image.Width + px) * 4;
                        float a = image.Data[p + 3] / 255f;
                        r += image.Data[p] * a; g += image.Data[p + 1] * a; b += image.Data[p + 2] * a;
                        cover += a;
                        n++;
                    }
                if (n == 0) continue;
                int o = (y * w + x) * 3;
                dst[o] = r / n; dst[o + 1] = g / n; dst[o + 2] = b / n;
                if (coverage != null) coverage[y * w + x] = cover / n;
            }
        }
        return dst;
    }

    /// <summary>
    /// The sheet's values over the picture's background: the picture's average colour where the sheet is wholly
    /// see-through (black for a picture that lost its see-through parts to black, white or a matte colour for one whose
    /// workflow put the sheet on it).
    /// </summary>
    private static float[] OverBackground(Sheet sheet, float[] picture)
    {
        double r = 0, g = 0, b = 0;
        int n = 0;
        for (int i = 0; i < sheet.Coverage.Length; i++)
        {
            if (sheet.Coverage[i] > 0) continue;
            r += picture[i * 3]; g += picture[i * 3 + 1]; b += picture[i * 3 + 2];
            n++;
        }
        if (n == 0) return sheet.Values;
        float[] back = [(float)(r / n), (float)(g / n), (float)(b / n)];
        var dst = new float[sheet.Values.Length];
        for (int i = 0; i < sheet.Coverage.Length; i++)
            for (int c = 0; c < 3; c++)
                dst[i * 3 + c] = sheet.Values[i * 3 + c] + (1 - sheet.Coverage[i]) * back[c];
        return dst;
    }

    /// <summary>How alike two pictures' values are: their correlation, or for flat ones how near.</summary>
    private static double Similarity(float[] p, float[] q)
    {
        double sp = 0, sq = 0, spp = 0, sqq = 0, spq = 0, diff = 0;
        int n = Math.Min(p.Length, q.Length);
        for (int i = 0; i < n; i++)
        {
            double a = p[i], b = q[i];
            sp += a; sq += b; spp += a * a; sqq += b * b; spq += a * b; diff += Math.Abs(a - b);
        }
        if (n == 0) return 0;
        double vp = spp - sp * sp / n, vq = sqq - sq * sq / n;
        if (vp < n || vq < n) return 1 - diff / n / 255;
        return (spq - sp * sq / n) / Math.Sqrt(vp * vq);
    }

    /// <summary>The picture at exactly <paramref name="w"/>×<paramref name="h"/>: as it is, or stretched smoothly to it.</summary>
    private static RgbaImage Fit(RgbaImage image, int w, int h) =>
        image.Width == w && image.Height == h ? image : Resize(image, w, h);

    /// <summary><paramref name="image"/> stretched to <paramref name="w"/>×<paramref name="h"/>, bilinearly, in premultiplied colour.</summary>
    internal static RgbaImage Resize(RgbaImage image, int w, int h)
    {
        var dst = new byte[w * h * 4];
        double sx = image.Width / (double)w, sy = image.Height / (double)h;
        Span<float> acc = stackalloc float[4];
        for (int y = 0; y < h; y++)
        {
            double fy = Math.Clamp((y + 0.5) * sy - 0.5, 0, image.Height - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, image.Height - 1);
            float ty = (float)(fy - y0);
            for (int x = 0; x < w; x++)
            {
                double fx = Math.Clamp((x + 0.5) * sx - 0.5, 0, image.Width - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, image.Width - 1);
                float tx = (float)(fx - x0);
                acc.Clear();
                Add(acc, image, x0, y0, (1 - tx) * (1 - ty));
                Add(acc, image, x1, y0, tx * (1 - ty));
                Add(acc, image, x0, y1, (1 - tx) * ty);
                Add(acc, image, x1, y1, tx * ty);
                int o = (y * w + x) * 4;
                float a = acc[3];
                if (a > 0)
                {
                    dst[o] = (byte)Math.Clamp(Math.Round(acc[0] / a), 0, 255);
                    dst[o + 1] = (byte)Math.Clamp(Math.Round(acc[1] / a), 0, 255);
                    dst[o + 2] = (byte)Math.Clamp(Math.Round(acc[2] / a), 0, 255);
                }
                dst[o + 3] = (byte)Math.Clamp(Math.Round(a), 0, 255);
            }
        }
        return new RgbaImage(w, h, dst);
    }

    private static void Add(Span<float> acc, RgbaImage image, int x, int y, float weight)
    {
        int p = (y * image.Width + x) * 4;
        float a = image.Data[p + 3] * weight;
        acc[0] += image.Data[p] * a / 255f; acc[1] += image.Data[p + 1] * a / 255f; acc[2] += image.Data[p + 2] * a / 255f; acc[3] += a;
    }

    private static bool HasSeeThrough(RgbaImage image)
    {
        for (int i = 3; i < image.Data.Length; i += 4)
            if (image.Data[i] < 255) return true;
        return false;
    }

    /// <summary>
    /// The upscaled picture with the exported sheet's alpha, enlarged smoothly by <paramref name="scale"/>. Where the sheet
    /// has a shadow pixel (dark and part see-through: the export's 40% black) the picture is turned black, as the upscale
    /// drew the shadow over its background (grey over white), which the mod would take for a pale see-through pixel.
    /// </summary>
    private static RgbaImage WithAlpha(RgbaImage image, RgbaImage sheet, int scale)
    {
        // Only the alpha is wanted: the sheet as white with its alpha, so the colour doesn't matter.
        var mask = new RgbaImage(sheet.Width, sheet.Height, (byte[])sheet.Data.Clone());
        for (int i = 0; i < mask.Data.Length; i += 4) mask.Data[i] = mask.Data[i + 1] = mask.Data[i + 2] = 255;
        var alpha = Resize(mask, sheet.Width * scale, sheet.Height * scale);
        // The sheet's shadow pixels as an opaque mask, enlarged the same way: how much of each pixel is shadow.
        var shadow = new RgbaImage(sheet.Width, sheet.Height, new byte[sheet.Data.Length]);
        bool anyShadow = false;
        for (int i = 0; i < sheet.Data.Length; i += 4)
        {
            byte a = sheet.Data[i + 3];
            if (a == 0 || a == 255 || sheet.Data[i] >= 48 || sheet.Data[i + 1] >= 48 || sheet.Data[i + 2] >= 48) continue;
            shadow.Data[i] = shadow.Data[i + 1] = shadow.Data[i + 2] = shadow.Data[i + 3] = 255;
            anyShadow = true;
        }
        var shade = anyShadow ? Resize(shadow, sheet.Width * scale, sheet.Height * scale) : null;
        var data = (byte[])image.Data.Clone();
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i + 3] = alpha.Data[i + 3];
            if (shade == null || shade.Data[i + 3] == 0) continue;
            float keep = 1 - shade.Data[i + 3] / 255f;
            data[i] = (byte)(data[i] * keep); data[i + 1] = (byte)(data[i + 1] * keep); data[i + 2] = (byte)(data[i + 2] * keep);
        }
        return new RgbaImage(image.Width, image.Height, data);
    }

    private static RgbaImage Crop(RgbaImage image, int x, int y, int w, int h)
    {
        var dst = new byte[w * h * 4];
        for (int row = 0; row < h; row++)
            Buffer.BlockCopy(image.Data, ((y + row) * image.Width + x) * 4, dst, row * w * 4, w * 4);
        return new RgbaImage(w, h, dst);
    }
}
