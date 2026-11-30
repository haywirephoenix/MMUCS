using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using SkiaSharp;

namespace MMUCS.Player.Mods;

/// <summary>
/// Finds the room each image in a folder (PNG or JPEG, a repainted or upscaled background, named anyhow) shows, for
/// a hi-res mod. Each image, shrunk by the scale to the game's size, is compared in grey with every room's background
/// at every place it fits, by the correlation of their brightness in 8-pixel cells, then lined up to the pixel in the
/// best room. An image smaller than its room (half of a wide one) is placed where it matches. A room's best image
/// covers it and the others that land elsewhere in it fill the rest; the ones under <see cref="Sure"/> or overlapping
/// a better one are matched against the object images, and one that is a whole object frame becomes that object's
/// image. <see cref="Result.Write"/> writes the mod. <c>mprobe backgrounds</c> and the Modding Tools window run this.
/// </summary>
public static class BackgroundMatcher
{
    private const int Cell = 8;

    /// <summary>Below this an image isn't taken as its room's background (or as an object's frame).</summary>
    public const double Sure = 0.95;

    /// <summary>Where an image ended up.</summary>
    public enum Placement { Background, Object, Unplaced }

    /// <summary>
    /// One image: its size shrunk to the game's, the room it best matches (place, score) and the runner-up, and where
    /// it goes. <see cref="Target"/> is its file in the mod ("rooms/014_fortbase/background.png",
    /// "rooms/091_credits/objects/000_credit-page-2_f0.png", "_unplaced/95 - x.jpg"). <see cref="Notes"/> says what a
    /// left-over image shows of the objects.
    /// </summary>
    public sealed class Image
    {
        public string File { get; init; }
        public string Name => Path.GetFileName(File);
        public int Width { get; init; }
        public int Height { get; init; }
        public string Room { get; init; }
        public int RoomWidth { get; init; }
        public int RoomHeight { get; init; }
        public int X { get; init; }
        public int Y { get; init; }
        public double Score { get; init; }
        public string Second { get; init; }
        public double SecondScore { get; init; }
        public Placement Placement { get; internal set; }
        public string Target { get; internal set; }
        /// <summary>Why a left-over image wasn't taken as its room's background: "under 0.95" or "overlaps 91 - x.jpg".</summary>
        public string LeftOver { get; internal set; }
        /// <summary>For an image that is a whole object's frame, how well it matches it.</summary>
        public double ObjectScore { get; internal set; }
        public List<string> Notes { get; } = [];

        internal float[] Grey;
        internal RoomData RoomData;

        /// <summary>Its place in its room, when it doesn't cover the whole room ("at 0,640 (640×480 of 640×1120)").</summary>
        public string PlaceText => Width == RoomWidth && Height == RoomHeight ? "" : $"at {X},{Y} ({Width}×{Height} of {RoomWidth}×{RoomHeight})";

        /// <summary>The line <c>mprobe backgrounds</c> prints for it.</summary>
        public override string ToString()
        {
            string place = PlaceText.Length == 0 ? "" : " " + PlaceText;
            string size = Width > RoomWidth || Height > RoomHeight ? $" — image is {Width}×{Height}, room {RoomWidth}×{RoomHeight}" : "";
            return $"{Name,-22} {Room,-20} {Score:0.000}{place}{size}   next {Second} {SecondScore:0.000}";
        }
    }

    /// <summary>A room's background as the images make it: the parts at their places and how much of the room they cover.</summary>
    public sealed record Background(string Room, int Width, int Height, IReadOnlyList<Image> Parts, double Coverage);

    /// <summary>What a run found. <see cref="Write"/> makes the mod from it.</summary>
    public sealed class Result
    {
        public string Folder { get; init; }
        public int Scale { get; init; }
        public int RoomsWithBackground { get; init; }
        public int RoomsWithoutBackground { get; init; }
        /// <summary>Every image read, in the folder's order (by leading number, then name).</summary>
        public List<Image> Images { get; } = [];
        /// <summary>Files that couldn't be read as an image.</summary>
        public List<string> Unreadable { get; } = [];
        /// <summary>The rooms' backgrounds, by room folder name.</summary>
        public List<Background> Backgrounds { get; } = [];
        /// <summary>Rooms with a background that no image landed in.</summary>
        public List<string> RoomsWithoutImage { get; } = [];

        public IEnumerable<Image> Objects => Images.Where(i => i.Placement == Placement.Object);
        public IEnumerable<Image> Unplaced => Images.Where(i => i.Placement == Placement.Unplaced);

        /// <summary>
        /// Makes <paramref name="outDir"/> a hi-res mod: mod.json's "scale" (keeping what else it says, or
        /// <c>{ "enabled": true }</c>), each room's images joined at their places and the scale in
        /// rooms/&lt;room&gt;/background.png, a whole object's image at rooms/&lt;room&gt;/objects/&lt;frame&gt;.png, and
        /// the rest copied to _unplaced/. Returns a line for each file written.
        /// </summary>
        public List<string> Write(string outDir, IProgress<(int Done, int Total, string Item)> progress = null, CancellationToken cancel = default)
        {
            var lines = new List<string>();
            int total = Backgrounds.Count + Objects.Count() + (Unplaced.Any() ? 1 : 0), done = 0;
            SetScale(outDir, Scale);
            lines.Add($"mod.json: scale {Scale}");
            foreach (var bg in Backgrounds)
            {
                cancel.ThrowIfCancellationRequested();
                string rel = Path.Combine("rooms", bg.Room, "background.png");
                progress?.Report((done, total, rel));
                Directory.CreateDirectory(Path.Combine(outDir, "rooms", bg.Room));
                int w = bg.Width * Scale, h = bg.Height * Scale;
                var rgba = new byte[(long)w * h * 4];
                foreach (var part in bg.Parts)
                {
                    using var bitmap = Decode(part.File);
                    Blit(bitmap, rgba, w, h, part.X * Scale, part.Y * Scale);
                }
                using (var stream = System.IO.File.Create(Path.Combine(outDir, rel)))
                    PngWriter.Write(stream, w, h, rgba);
                lines.Add($"wrote {rel} from {string.Join(", ", bg.Parts.Select(p => p.Name))}");
                done++;
            }
            foreach (var image in Objects)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report((done, total, image.Target));
                string file = Path.Combine(outDir, image.Target);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using var bitmap = Decode(image.File);
                using (var stream = System.IO.File.Create(file))
                    PngWriter.Write(stream, bitmap.Width, bitmap.Height, bitmap.GetPixelSpan());
                lines.Add($"wrote {image.Target} from {image.Name}");
                done++;
            }
            var rest = Unplaced.ToList();
            if (rest.Count > 0)
            {
                progress?.Report((done, total, "_unplaced"));
                string folder = Path.Combine(outDir, "_unplaced");
                Directory.CreateDirectory(folder);
                foreach (var image in rest) System.IO.File.Copy(image.File, Path.Combine(folder, image.Name), true);
                lines.Add($"copied {rest.Count} images matching no room or object to _unplaced");
            }
            progress?.Report((total, total, null));
            return lines;
        }
    }

    internal sealed record RoomData(string Folder, RoomModel Model, int Width, int Height, float[] Grey, float[] Cells);

    /// <summary>An object image's frame in grey, with which pixels are opaque.</summary>
    private sealed record Frame(RoomData Room, RoomObject Object, int Index, int Width, int Height, float[] Grey, bool[] Opaque);

    /// <summary>The image files <see cref="Match"/> reads in <paramref name="dir"/>: PNG and JPEG, by leading number then name.</summary>
    public static List<string> Files(string dir) => Directory.EnumerateFiles(dir)
        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
        .OrderBy(f => LeadingNumber(Path.GetFileName(f))).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Matches every image in <paramref name="dir"/> (each <paramref name="scale"/> times the game's size) with the game's rooms.</summary>
    public static Result Match(ScummBlock root, string dir, int scale, IProgress<(int Done, int Total, string Item)> progress = null, CancellationToken cancel = default)
    {
        if (scale < 1) throw new ArgumentOutOfRangeException(nameof(scale));
        var files = Files(dir);
        progress?.Report((0, files.Count, "reading the rooms"));
        var all = LoadRooms(root, cancel);
        var rooms = all.Where(r => r.Grey != null).ToList();
        var result = new Result { Folder = dir, Scale = scale, RoomsWithBackground = rooms.Count, RoomsWithoutBackground = all.Count - rooms.Count };

        // Each image on its own: decoded, shrunk, compared with every room at every cell it fits, then lined up to the pixel.
        var found = new Image[files.Count];
        int done = 0;
        Parallel.For(0, files.Count, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, i =>
        {
            found[i] = MatchOne(files[i], scale, rooms);
            progress?.Report((Interlocked.Increment(ref done), files.Count, Path.GetFileName(files[i])));
        });
        for (int i = 0; i < files.Count; i++)
            if (found[i] == null) result.Unreadable.Add(files[i]);
            else result.Images.Add(found[i]);

        // A room's images: the best covers it, others that land elsewhere in it fill the rest, the ones overlapping a
        // better one are left over.
        var placed = new Dictionary<RoomData, List<Image>>();
        var leftOver = new List<Image>();
        foreach (var group in result.Images.GroupBy(m => m.RoomData))
        {
            var kept = new List<Image>();
            foreach (var m in group.OrderByDescending(m => m.Score))
                if (m.Score < Sure || kept.Any(k => Overlap(k, m) > 0.25)) leftOver.Add(m);
                else kept.Add(m);
            if (kept.Count > 0) placed[group.Key] = kept;
        }
        foreach (var m in leftOver)
            m.LeftOver = placed.TryGetValue(m.RoomData, out var k) && k.FirstOrDefault(k => Overlap(k, m) > 0.25) is { } better
                ? $"overlaps {better.Name}" : $"under {Sure}";
        foreach (var (room, kept) in placed.OrderBy(p => p.Key.Folder, StringComparer.Ordinal))
        {
            foreach (var k in kept)
            {
                k.Placement = Placement.Background;
                k.Target = Path.Combine("rooms", room.Folder, "background.png").Replace('\\', '/');
            }
            result.Backgrounds.Add(new Background(room.Folder, room.Width, room.Height, kept, Coverage(room, kept)));
        }

        // A left-over image may be a background with an object's state drawn in, or an object's frame on its own.
        var frames = new ConcurrentDictionary<RoomData, Lazy<List<Frame>>>();
        Parallel.ForEach(leftOver, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, m =>
        {
            var o = Objects(m, all, frames);
            // The whole image is the object's: written where the export writes the object's, drawn at the mod's scale.
            if (o.Frame is { } f && o.Score >= Sure && o.X == 0 && o.Y == 0 && Math.Abs(f.Width - m.Width) <= 1 && Math.Abs(f.Height - m.Height) <= 1)
            {
                m.Placement = Placement.Object;
                m.ObjectScore = o.Score;
                m.Target = Path.Combine("rooms", f.Room.Folder, "objects", ScummExporters.ObjectFrameFile(f.Object, f.Index)).Replace('\\', '/');
            }
            else
            {
                m.Placement = Placement.Unplaced;
                m.Target = "_unplaced/" + m.Name;
            }
        });
        result.RoomsWithoutImage.AddRange(rooms.Where(r => !placed.ContainsKey(r)).Select(r => r.Folder));
        // The grey copies were for matching; a result shown in the app stays light.
        foreach (var image in result.Images) image.Grey = null;
        progress?.Report((files.Count, files.Count, null));
        return result;
    }

    private static Image MatchOne(string file, int scale, List<RoomData> rooms)
    {
        float[] grey;
        int w, h;
        using (var bitmap = Decode(file))
        {
            if (bitmap == null) return null;
            w = bitmap.Width / scale;
            h = bitmap.Height / scale;
            grey = Shrink(Grey(bitmap), bitmap.Width, bitmap.Height, scale, w, h);
        }
        var cells = Shrink(grey, w, h, Cell, w / Cell, h / Cell);
        var scored = rooms.Select(r => (Room: r, Best: BestPlace(cells, w / Cell, h / Cell, r.Cells, r.Width / Cell, r.Height / Cell, 0, 0, int.MaxValue, 1)))
            .OrderByDescending(t => t.Best.Score).ToList();
        var (room, coarse) = scored[0];
        // To the pixel, within a cell of the coarse place.
        var fine = BestPlace(grey, w, h, room.Grey, room.Width, room.Height, coarse.X * Cell, coarse.Y * Cell, Cell, 1);
        return new Image
        {
            File = file, Width = w, Height = h, Grey = grey, RoomData = room,
            Room = room.Folder, RoomWidth = room.Width, RoomHeight = room.Height,
            X = fine.X, Y = fine.Y, Score = fine.Score,
            Second = scored.Count > 1 ? scored[1].Room.Folder : null, SecondScore = scored.Count > 1 ? scored[1].Best.Score : 0,
        };
    }

    /// <summary>Gives MOD/mod.json the scale, so the game draws its images as a hi-res mod's, keeping what else it says.</summary>
    internal static void SetScale(string outDir, int scale)
    {
        Directory.CreateDirectory(outDir);
        string file = Path.Combine(outDir, "mod.json");
        System.Text.Json.Nodes.JsonObject json = null;
        if (File.Exists(file))
            try { json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file)) as System.Text.Json.Nodes.JsonObject; }
            catch (System.Text.Json.JsonException) { }
        json ??= new() { ["enabled"] = true };
        json["scale"] = scale;
        File.WriteAllText(file, json.ToJsonString(GameMods.JsonText) + "\n");
    }

    private static List<RoomData> LoadRooms(ScummBlock root, CancellationToken cancel)
    {
        var rooms = new List<RoomData>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            cancel.ThrowIfCancellationRequested();
            if (!RoomModel.TryCreate(lflf, out var room)) continue;
            string folder = ScummExporters.RoomFolderName(room);
            if (!seen.Add(folder)) continue;
            // A room without a background (the icons') is kept for its objects.
            if (room.Width <= 0 || room.Height <= 0)
            {
                rooms.Add(new RoomData(folder, room, 0, 0, null, null));
                continue;
            }
            var bg = ScummBackgroundCache.GetCachedBackgroundAsync(room.RoomNo, room.Rmhd, room.Room, cacheDisabled: true, 0, cancel).GetAwaiter().GetResult();
            if (bg.ExecutedImage is not { } image) continue;
            var grey = new float[image.Width * image.Height];
            for (int i = 0; i < grey.Length; i++)
                grey[i] = 0.299f * image.Data[i * 4] + 0.587f * image.Data[i * 4 + 1] + 0.114f * image.Data[i * 4 + 2];
            rooms.Add(new RoomData(folder, room, image.Width, image.Height, grey, Shrink(grey, image.Width, image.Height, Cell, image.Width / Cell, image.Height / Cell)));
        }
        return rooms;
    }

    /// <summary>
    /// What a left-over image shows of the game's object images: the objects of its room, at their places, it
    /// matches better than the background there (a background with those objects' states drawn in), and the object
    /// frame of any room, at least a quarter of its size, that it best matches anywhere (an object's image on its own).
    /// </summary>
    private static (Frame Frame, int X, int Y, double Score, bool Inside) Objects(Image m, List<RoomData> rooms, ConcurrentDictionary<RoomData, Lazy<List<Frame>>> cache)
    {
        var room0 = m.RoomData;
        foreach (var f in FramesOf(room0, cache))
        {
            int x = f.Object.X - m.X, y = f.Object.Y - m.Y;
            if (x < 0 || y < 0 || x + f.Width > m.Width || y + f.Height > m.Height || f.Width * f.Height < 256) continue;
            double withObject = Masked(m.Grey, m.Width, f.Grey, f.Opaque, f.Width, f.Height, x, y);
            var under = new float[f.Width * f.Height];
            for (int r = 0; r < f.Height; r++)
                Array.Copy(room0.Grey, (f.Object.Y + r) * room0.Width + f.Object.X, under, r * f.Width, f.Width);
            double withBackground = Masked(m.Grey, m.Width, under, f.Opaque, f.Width, f.Height, x, y);
            if (withObject > 0.8 && withObject > withBackground + 0.05)
                m.Notes.Add($"shows {ScummExporters.ObjectFrameFile(f.Object, f.Index)} at {f.Object.X},{f.Object.Y} ({f.Width}×{f.Height}): {withObject:0.000}, the background there {withBackground:0.000}");
        }

        var best = (Frame: (Frame)null, X: 0, Y: 0, Score: double.NegativeInfinity, Inside: false);
        foreach (var room in rooms)
            foreach (var f in FramesOf(room, cache))
            {
                if (f.Width * f.Height * 4 < m.Width * m.Height) continue;
                // The smaller of the two slid over the larger, in cells, then to the pixel.
                bool inside = f.Width <= m.Width && f.Height <= m.Height;
                if (!inside && (f.Width < m.Width || f.Height < m.Height)) continue;
                var (big, bw, bh, small, sw, sh, mask) = inside
                    ? (m.Grey, m.Width, m.Height, f.Grey, f.Width, f.Height, f.Opaque)
                    : (f.Grey, f.Width, f.Height, m.Grey, m.Width, m.Height, null);
                var (cx, cy, _) = SlideMasked(Shrink(big, bw, bh, Cell, bw / Cell, bh / Cell), bw / Cell, bh / Cell,
                    Shrink(small, sw, sh, Cell, sw / Cell, sh / Cell), mask == null ? null : ShrinkMask(mask, sw, sh), sw / Cell, sh / Cell, 0, 0, int.MaxValue);
                var (x, y, score) = SlideMasked(big, bw, bh, small, mask, sw, sh, cx * Cell, cy * Cell, Cell);
                if (score > best.Score) best = (f, x, y, score, inside);
            }
        if (best.Frame is { } b)
            m.Notes.Add($"best object: {b.Room.Folder}/objects/{ScummExporters.ObjectFrameFile(b.Object, b.Index)} ({b.Width}×{b.Height}, placed at {b.Object.X},{b.Object.Y}) {best.Score:0.000}, " +
                        (best.Inside ? $"at {best.X},{best.Y} in the image" : $"the image at {best.X},{best.Y} in it"));
        return best;
    }

    private static List<Frame> FramesOf(RoomData room, ConcurrentDictionary<RoomData, Lazy<List<Frame>>> cache) =>
        cache.GetOrAdd(room, r => new Lazy<List<Frame>>(() => ReadFrames(r))).Value;

    private static List<Frame> ReadFrames(RoomData room)
    {
        var list = new List<Frame>();
        foreach (var obj in room.Model.Objects)
        {
            if (obj.ImageCount <= 0 || !ObimDecoders.TryGetObimInfo(obj.Block, out var info)) continue;
            int count = info.TotalFrames > 0 ? info.TotalFrames : 1;
            for (int i = 0; i < count; i++)
            {
                ObimDecoders.ObimResult result;
                try { result = ObimCache.GetCachedObimAsync(obj.Block, i, info.DefaultPaletteIndex, bakeImage: true, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception) { continue; }
                if (result.ExecutedImage is not { } image || image.Width < Cell || image.Height < Cell) continue;
                var grey = new float[image.Width * image.Height];
                var opaque = new bool[grey.Length];
                for (int p = 0; p < grey.Length; p++)
                {
                    grey[p] = 0.299f * image.Data[p * 4] + 0.587f * image.Data[p * 4 + 1] + 0.114f * image.Data[p * 4 + 2];
                    opaque[p] = image.Data[p * 4 + 3] >= 128;
                }
                list.Add(new Frame(room, obj, i, image.Width, image.Height, grey, opaque));
            }
        }
        return list;
    }

    /// <summary>A cell is opaque when most of its pixels are.</summary>
    private static bool[] ShrinkMask(bool[] mask, int w, int h)
    {
        int ow = w / Cell, oh = h / Cell;
        var dst = new bool[ow * oh];
        for (int y = 0; y < oh; y++)
            for (int x = 0; x < ow; x++)
            {
                int n = 0;
                for (int dy = 0; dy < Cell; dy++)
                    for (int dx = 0; dx < Cell; dx++) if (mask[(y * Cell + dy) * w + x * Cell + dx]) n++;
                dst[y * ow + x] = n * 2 > Cell * Cell;
            }
        return dst;
    }

    /// <summary>The correlation of <paramref name="small"/>'s opaque pixels with <paramref name="big"/>'s at (<paramref name="ox"/>,<paramref name="oy"/>).</summary>
    private static double Masked(float[] big, int bw, float[] small, bool[] mask, int sw, int sh, int ox, int oy)
    {
        double si = 0, sr = 0, sii = 0, srr = 0, sir = 0, n = 0;
        for (int y = 0; y < sh; y++)
        {
            int si0 = y * sw, bi0 = (y + oy) * bw + ox;
            for (int x = 0; x < sw; x++)
            {
                if (mask != null && !mask[si0 + x]) continue;
                double p = small[si0 + x], q = big[bi0 + x];
                si += p; sr += q; sii += p * p; srr += q * q; sir += p * q; n++;
            }
        }
        if (n < 16) return 0;
        double cov = sir - si * sr / n, vi = sii - si * si / n, vr = srr - sr * sr / n;
        return vi <= 1e-6 || vr <= 1e-6 ? 0 : cov / Math.Sqrt(vi * vr);
    }

    /// <summary>Where <paramref name="small"/> best matches inside <paramref name="big"/>, within <paramref name="reach"/> of (<paramref name="cx"/>,<paramref name="cy"/>).</summary>
    private static (int X, int Y, double Score) SlideMasked(float[] big, int bw, int bh, float[] small, bool[] mask, int sw, int sh, int cx, int cy, int reach)
    {
        int maxX = bw - sw, maxY = bh - sh;
        var best = (X: 0, Y: 0, Score: double.NegativeInfinity);
        if (maxX < 0 || maxY < 0 || sw <= 0 || sh <= 0) return best;
        for (int oy = Math.Max(0, cy - reach); oy <= Math.Min(maxY, (long)cy + reach); oy++)
            for (int ox = Math.Max(0, cx - reach); ox <= Math.Min(maxX, (long)cx + reach); ox++)
            {
                double score = Masked(big, bw, small, mask, sw, sh, ox, oy);
                if (score > best.Score) best = (ox, oy, score);
            }
        return best;
    }

    private static SKBitmap Decode(string file)
    {
        using var decoded = SKBitmap.Decode(file);
        if (decoded == null) return null;
        var bitmap = new SKBitmap(new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bitmap);
        canvas.DrawBitmap(decoded, 0, 0);
        return bitmap;
    }

    private static float[] Grey(SKBitmap bitmap)
    {
        var data = bitmap.GetPixelSpan();
        var grey = new float[bitmap.Width * bitmap.Height];
        for (int i = 0; i < grey.Length; i++)
            grey[i] = 0.299f * data[i * 4] + 0.587f * data[i * 4 + 1] + 0.114f * data[i * 4 + 2];
        return grey;
    }

    /// <summary>The <paramref name="w"/>×<paramref name="h"/> image's <paramref name="by"/>-pixel squares averaged, <paramref name="ow"/>×<paramref name="oh"/> of them.</summary>
    private static float[] Shrink(float[] src, int w, int h, int by, int ow, int oh)
    {
        var dst = new float[Math.Max(0, ow * oh)];
        for (int y = 0; y < oh; y++)
            for (int x = 0; x < ow; x++)
            {
                float sum = 0;
                for (int dy = 0; dy < by; dy++)
                {
                    int row = (y * by + dy) * w + x * by;
                    for (int dx = 0; dx < by; dx++) sum += src[row + dx];
                }
                dst[y * ow + x] = sum / (by * by);
            }
        return dst;
    }

    /// <summary>
    /// Where the <paramref name="iw"/>×<paramref name="ih"/> image best matches the room, by correlation, at places
    /// within <paramref name="reach"/> of (<paramref name="cx"/>,<paramref name="cy"/>). An image larger than the room
    /// is compared where they overlap.
    /// </summary>
    private static (int X, int Y, double Score) BestPlace(float[] img, int iw, int ih, float[] room, int rw, int rh, int cx, int cy, int reach, int step)
    {
        int maxX = Math.Max(0, rw - iw), maxY = Math.Max(0, rh - ih);
        int x0 = Math.Max(0, cx - reach), x1 = (int)Math.Min(maxX, (long)cx + reach);
        int y0 = Math.Max(0, cy - reach), y1 = (int)Math.Min(maxY, (long)cy + reach);
        int w = Math.Min(iw, rw), h = Math.Min(ih, rh);
        var best = (X: 0, Y: 0, Score: double.NegativeInfinity);
        if (w <= 0 || h <= 0) return best;
        for (int oy = y0; oy <= y1; oy += step)
            for (int ox = x0; ox <= x1; ox += step)
            {
                double si = 0, sr = 0, sii = 0, srr = 0, sir = 0;
                for (int y = 0; y < h; y++)
                {
                    int ii = y * iw, ri = (y + oy) * rw + ox;
                    for (int x = 0; x < w; x++)
                    {
                        double p = img[ii + x], q = room[ri + x];
                        si += p; sr += q; sii += p * p; srr += q * q; sir += p * q;
                    }
                }
                double n = w * h, cov = sir - si * sr / n, vi = sii - si * si / n, vr = srr - sr * sr / n;
                double score = vi <= 1e-6 || vr <= 1e-6 ? 0 : cov / Math.Sqrt(vi * vr);
                if (score > best.Score) best = (ox, oy, score);
            }
        return best;
    }

    private static double Overlap(Image a, Image b)
    {
        int w = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
        int h = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
        return w <= 0 || h <= 0 ? 0 : (double)w * h / Math.Min(a.Width * a.Height, b.Width * b.Height);
    }

    private static double Coverage(RoomData room, List<Image> kept)
    {
        var covered = new bool[room.Width * room.Height];
        foreach (var k in kept)
            for (int y = k.Y; y < Math.Min(room.Height, k.Y + k.Height); y++)
                for (int x = k.X; x < Math.Min(room.Width, k.X + k.Width); x++) covered[y * room.Width + x] = true;
        return covered.Count(c => c) / (double)covered.Length;
    }

    private static void Blit(SKBitmap bitmap, byte[] dst, int dw, int dh, int ox, int oy)
    {
        var src = bitmap.GetPixelSpan();
        int w = Math.Min(bitmap.Width, dw - ox), h = Math.Min(bitmap.Height, dh - oy);
        for (int y = 0; y < h; y++)
            src.Slice(y * bitmap.Width * 4, w * 4).CopyTo(dst.AsSpan(((oy + y) * dw + ox) * 4, w * 4));
    }

    private static int LeadingNumber(string name)
    {
        int n = 0, i = 0;
        while (i < name.Length && char.IsDigit(name[i])) n = n * 10 + (name[i++] - '0');
        return i == 0 ? int.MaxValue : n;
    }
}
