using System;
using System.Threading;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using SkiaSharp;

namespace MMUCS.Player.Rooms;

/// <summary>
/// A hi-res mod image (<see cref="HiResMods"/>) as it's drawn: its picture over <see cref="Width"/>×<see cref="Height"/>
/// game pixels from (<see cref="X"/>,<see cref="Y"/>) in the room, and, when the screen's colours aren't the ones the
/// game's image under it was made in, <see cref="Tinted"/>: the picture through <see cref="HiResTint"/> (and
/// <see cref="TintedMipmapped"/>, the same from its mipmaps, for when it's drawn at under half its size).
/// </summary>
public sealed record HiResImage(SKImage Image, float X, float Y, float Width, float Height, SKShader Tinted = null, SKShader TintedMipmapped = null)
{
    /// <summary>How a hi-res picture is sampled at half its size or more: smoothly, without mipmaps.</summary>
    public static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    /// <summary>How a hi-res picture is sampled when it's drawn at under half its size: smoothly, from its mipmaps.</summary>
    public static readonly SKSamplingOptions Mipmapped = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>
    /// Whether a picture drawn on <paramref name="canvas"/> at <paramref name="scale"/> (its pixels to the canvas's units)
    /// lands at under half its size on the device. Only then are its mipmaps worth having: Skia makes them on the CPU
    /// when it first draws the picture, on the render thread (about 80 ms of a wide hi-res room's first frame), and
    /// above half size plain smooth sampling looks the same.
    /// </summary>
    public static bool NeedsMipmaps(SKCanvas canvas, float scale)
    {
        var m = canvas.TotalMatrix;
        return MathF.Sqrt(m.ScaleX * m.ScaleX + m.SkewY * m.SkewY) * scale < 0.5f;
    }

    /// <summary>
    /// How to sample a picture drawn on <paramref name="canvas"/> at <paramref name="scale"/> (its pixels to the canvas's units).
    /// With <paramref name="image"/>, from its mipmaps only once they're on the GPU (<see cref="GpuUploads.MipmapsUp"/>): till
    /// then smoothly without, as Skia would otherwise make them in the frame.
    /// </summary>
    public static SKSamplingOptions SamplingOn(SKCanvas canvas, float scale, SKImage image = null) =>
        NeedsMipmaps(canvas, scale) && (image == null || GpuUploads.MipmapsUp(image)) ? Mipmapped : Sampling;

    public void Draw(SKCanvas canvas)
    {
        var bounds = SKRect.Create(X, Y, Width, Height);
        bool mipmaps = NeedsMipmaps(canvas, Width / Image.Width) && GpuUploads.MipmapsUp(Image);
        var tinted = mipmaps ? TintedMipmapped ?? Tinted : Tinted;
        if (tinted == null)
        {
            canvas.DrawImage(Image, bounds, mipmaps ? Mipmapped : Sampling);
            return;
        }
        // This thread's paint (drawn every frame: one each time made a paint and its handle).
        var paint = _paint ??= new SKPaint { IsAntialias = false };
        paint.Shader = tinted;
        canvas.DrawRect(bounds, paint);
        paint.Shader = null;
    }

    [ThreadStatic] private static SKPaint _paint;
}

/// <summary>
/// The hi-res mods' pictures, decoded once and kept while they're used: a room's background can be 8384×1920 and a hi-res
/// costume's cels come to hundreds of MB, so only the most recently used are kept (<see cref="MaxBytes"/>). A file is read
/// again when it changes (looked at no more than every <see cref="Recheck"/>, as a cache hit must be cheap: the game view
/// asks for its actors' cels every frame, and looking at a file and its sheet's folder took more than all the rest). The game view never waits for a costume cel on its thread: it asks
/// with <see cref="TryCel"/>, which loads one it doesn't have on a worker (<see cref="Loaded"/> says when). Thread-safe.
/// </summary>
public static class HiResImages
{
    /// <summary>
    /// The most the kept pictures take (their pixels): an eighth of the memory the process may use, from 512 MB to 2 GB (a 4×
    /// wide room is some 64 MB, a 4× costume's every cel up to a GB, so the cels of the costumes on show stay in).
    /// </summary>
    public static readonly long MaxBytes = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8, 512L << 20, 2048L << 20);

    /// <summary>How long a kept picture is taken as current without looking at its file again.</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(2);

    /// <summary>The most a cel is halved (<see cref="LevelFor"/>): 32 times smaller across.</summary>
    public const int MaxLevel = 5;

    private static float _displayScale = 4;

    /// <summary>
    /// Device pixels to a game pixel at the largest the game's been shown (4 until it's shown larger: a 4K screen is 6): what
    /// <see cref="LevelFor"/> fits cels to. It only grows, so a cel loaded smaller is never too small for a window shown before.
    /// </summary>
    public static float DisplayScale => Volatile.Read(ref _displayScale);

    /// <summary>The game was drawn at <paramref name="scale"/> device pixels to a game pixel: <see cref="DisplayScale"/> grows to it (in whole steps).</summary>
    public static void Displayed(float scale)
    {
        float whole = MathF.Ceiling(scale);
        if (whole > Volatile.Read(ref _displayScale)) Volatile.Write(ref _displayScale, whole);
    }

    /// <summary>
    /// How many times <paramref name="cel"/> can be halved for an actor drawn at <paramref name="actorScale"/> (255 is full
    /// size) and stay sharper than the screen shows it (<see cref="DisplayScale"/>): 0 for one drawn at its size or near it.
    /// The map's Guybrush, at scale 12, is drawn under a twentieth of his size: his cels at 4× were 8 MB each, a costume a GB.
    /// </summary>
    public static int LevelFor(AkosHiResCel cel, int actorScale) => cel == null ? 0 : LevelFor(cel.Scale, actorScale);

    /// <summary><see cref="LevelFor(AkosHiResCel, int)"/> for a cel at <paramref name="celScale"/> times the game's pixels.</summary>
    public static int LevelFor(int celScale, int actorScale)
    {
        if (actorScale <= 0 || actorScale >= 255) return 0;
        // Device pixels to a pixel of the cel's PNG as drawn: halved while a halved pixel still covers no more than one.
        double device = actorScale / 255.0 * DisplayScale / Math.Max(1, celScale);
        int level = 0;
        while (level < MaxLevel && device * (2 << level) <= 1) level++;
        return level;
    }

    private sealed class Entry
    {
        public string Key, Folder;
        public string Stat; // the file its time is looked at in (ModSheets.WrittenFile), found once
        public DateTime Written;
        public SKImage Image;
        public long Bytes, Checked;
    }

    private static readonly Dictionary<string, LinkedListNode<Entry>> ByKey = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Kept = [];
    private static long _bytes;

    /// <summary>The picture in <paramref name="file"/>, or null when it won't decode.</summary>
    public static SKImage Get(string file) => Get(file, file, () =>
    {
        if (!File.Exists(file)) return FromSheet(file);
        using var encoded = SKImage.FromEncodedData(file);
        return encoded?.ToRasterImage(ensurePixelData: true);
    });

    /// <summary>
    /// A sheet's picture decoded by Skia (<see cref="ModSheets.Decoder"/>): 0xAARRGGBB pixels, unpremultiplied and in the
    /// file's own colours, as <see cref="PngReader"/> gives them; null when Skia won't decode it.
    /// </summary>
    public static PngImage DecodeSheet(string file)
    {
        using var codec = SKCodec.Create(file);
        if (codec == null) return null;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul); // no colour space: no conversion
        var argb = new uint[info.Width * info.Height];
        if (!BitConverter.IsLittleEndian) return null; // B, G, R, A in memory is 0xAARRGGBB only little-endian
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(argb, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            if (codec.GetPixels(info, pinned.AddrOfPinnedObject()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
        }
        finally { pinned.Free(); }
        return new PngImage { Width = info.Width, Height = info.Height, Argb = argb };
    }

    /// <summary>
    /// 0xAARRGGBB pixels as a PNG by Skia (<see cref="ModPacker.Encoder"/>: smaller than <see cref="PngWriter"/>'s, which
    /// doesn't filter), unpremultiplied as they are; null when Skia won't.
    /// </summary>
    public static byte[] EncodePng(uint[] argb, int width, int height)
    {
        if (!BitConverter.IsLittleEndian) return null;
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(argb, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            using var pixmap = new SKPixmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul), pinned.AddrOfPinnedObject(), width * 4);
            using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6));
            return data?.ToArray();
        }
        finally { pinned.Free(); }
    }

    /// <summary>
    /// A mod image with no PNG of its own: unpacked from its folder's pack (<see cref="ModPack"/>) straight into its picture's
    /// pixels, as a cel is (<see cref="DecodeCel"/>), or cut from the sprite sheet that has it (<see cref="ModSheets"/>).
    /// </summary>
    private static SKImage FromSheet(string file)
    {
        if (ModSheets.Find(file) is { Packed: { } entry } && BitConverter.IsLittleEndian)
        {
            var pixels = GC.AllocateUninitializedArray<uint>(entry.Width * entry.Height, pinned: true);
            ModPack.PixelsInto(entry, pixels);
            if (entry.FromSheet) ModSheets.TidyAlpha(pixels);
            return Over(pixels, entry.Width, entry.Height);
        }
        var png = ModSheets.Load(file);
        var argb = png.ToArgb();
        var bytes = new byte[argb.Length * 4];
        // 0xAARRGGBB little-endian is B, G, R, A.
        Buffer.BlockCopy(argb, 0, bytes, 0, bytes.Length);
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("big-endian");
        return SKImage.FromPixelCopy(new SKImageInfo(png.Width, png.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul), bytes, png.Width * 4);
    }

    /// <summary>
    /// A hi-res costume cel's PNG as the game view draws it (<see cref="CostumeCelMods.HiResPixels"/>: its shadow left to the
    /// game's), or null when it won't decode. It decodes it here when it isn't kept: the game view asks with <see cref="TryCel"/>.
    /// </summary>
    public static SKImage Cel(AkosHiResCel cel, int level = 0)
    {
        if (cel == null) return null;
        string key = CelKey(cel, level);
        lock (Failed) if (Failed.Contains(key)) return null; // a worker found it won't decode: not tried again on the view's thread
        return Get(key, cel.File, () => DecodeCel(cel, level));
    }

    /// <summary>
    /// A cel's key in the cache at a <see cref="LevelFor">level</see>, made once for each (the same cel object is asked for
    /// every frame, a few hundred times a frame: made each time, the keys were some 60 MB of garbage in a room's first seconds).
    /// </summary>
    private static string CelKey(AkosHiResCel cel, int level)
    {
        var keys = CelKeys.GetValue(cel, static _ => new string[MaxLevel + 1]);
        level = Math.Clamp(level, 0, MaxLevel);
        return keys[level] ??= level == 0 ? cel.File + "#cel" : cel.File + "#cel/" + (1 << level);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AkosHiResCel, string[]> CelKeys = new();

    /// <summary>
    /// How much larger the PNG is than <paramref name="image"/>, a cel's picture made smaller (<see cref="LevelFor"/>), across
    /// and down: what its drawing scales it by to cover the PNG's place. 1, 1 for a picture at its size.
    /// </summary>
    public static (float X, float Y) Reduction(SKImage image) =>
        image != null && Reduced.TryGetValue(image, out var r) ? r.Value : (1f, 1f);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SKImage, System.Runtime.CompilerServices.StrongBox<(float, float)>> Reduced = new();

    /// <summary>
    /// A cel's picture over its own pixels: unpacked into an array on the pinned heap, uninitialised (every pixel is written),
    /// that the picture draws from as it is, BGRA (0xAARRGGBB little-endian), so a cel isn't copied after it's unpacked. The
    /// array lives while the picture does (its release holds it).
    /// </summary>
    private static SKImage DecodeCel(AkosHiResCel cel, int level)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("big-endian");
        if (level > 0) return DecodeSmaller(cel, level);
        uint[] pixels = null;
        int width = 0, height = 0;
        CostumeCelMods.HiResPixels(cel, (w, h) =>
        {
            (width, height) = (w, h);
            pixels = GC.AllocateUninitializedArray<uint>(w * h, pinned: true);
            return pixels;
        });
        return Over(pixels, width, height);
    }

    /// <summary>
    /// A cel's picture halved <paramref name="level"/> times, each halving averaging its pixels (smoothly, as mipmaps are made):
    /// unpacked at its size into a pooled buffer, halved through pooled buffers, kept only at the size it's drawn at.
    /// </summary>
    private static SKImage DecodeSmaller(AkosHiResCel cel, int level)
    {
        uint[] full = null;
        int width = 0, height = 0;
        try
        {
            CostumeCelMods.HiResPixels(cel, (w, h) =>
            {
                (width, height) = (w, h);
                full = System.Buffers.ArrayPool<uint>.Shared.Rent(w * h);
                return full.AsSpan(0, w * h);
            });
            uint[] from = full;
            int fw = width, fh = height;
            for (int i = 0; i < level && (fw > 1 || fh > 1); i++)
            {
                int hw = (fw + 1) / 2, hh = (fh + 1) / 2;
                bool last = i == level - 1 || hw == 1 && hh == 1;
                var to = last ? GC.AllocateUninitializedArray<uint>(hw * hh, pinned: true) : System.Buffers.ArrayPool<uint>.Shared.Rent(hw * hh);
                Halve(from.AsSpan(0, fw * fh), fw, fh, to.AsSpan(0, hw * hh));
                if (!ReferenceEquals(from, full)) System.Buffers.ArrayPool<uint>.Shared.Return(from);
                (from, fw, fh) = (to, hw, hh);
                if (last) break;
            }
            if (ReferenceEquals(from, full)) from = full.AsSpan(0, fw * fh).ToArray(); // a 1×1 cel: not halved, kept off the pool
            var image = Over(from, fw, fh);
            Reduced.AddOrUpdate(image, new System.Runtime.CompilerServices.StrongBox<(float, float)>(((float)width / fw, (float)height / fh)));
            return image;
        }
        finally
        {
            if (full != null) System.Buffers.ArrayPool<uint>.Shared.Return(full);
        }
    }

    /// <summary>
    /// <paramref name="from"/> (<paramref name="width"/>×<paramref name="height"/>, BGRA unpremultiplied) halved into
    /// <paramref name="to"/> (half as wide and high, rounded up): each pixel the average of the 2×2 under it, their colours
    /// weighted by their alpha, as mipmaps are made. Skia's ScalePixels, which this took the place of, averages unpremultiplied
    /// colours as they are, so the colour kept in a see-through pixel (an upscale's leftovers) bled into the edge beside it.
    /// </summary>
    public static void Halve(ReadOnlySpan<uint> from, int width, int height, Span<uint> to)
    {
        int tw = (width + 1) / 2, th = (height + 1) / 2;
        for (int y = 0; y < th; y++)
        {
            int r0 = 2 * y * width, r1 = Math.Min(2 * y + 1, height - 1) * width;
            for (int x = 0; x < tw; x++)
            {
                int x0 = 2 * x, x1 = Math.Min(x0 + 1, width - 1);
                uint p0 = from[r0 + x0], p1 = from[r0 + x1], p2 = from[r1 + x0], p3 = from[r1 + x1];
                uint a0 = p0 >> 24, a1 = p1 >> 24, a2 = p2 >> 24, a3 = p3 >> 24, alpha = a0 + a1 + a2 + a3;
                to[y * tw + x] = alpha == 0 ? 0 : (alpha + 2) / 4 << 24 | Channel(16) << 16 | Channel(8) << 8 | Channel(0);

                uint Channel(int shift) =>
                    (((p0 >> shift) & 0xFF) * a0 + ((p1 >> shift) & 0xFF) * a1 + ((p2 >> shift) & 0xFF) * a2 + ((p3 >> shift) & 0xFF) * a3 + alpha / 2) / alpha;
            }
        }
    }

    /// <summary>A picture drawn from <paramref name="pixels"/> as they are (BGRA, unpremultiplied; an array on the pinned heap), which it holds while it lives.</summary>
    private static SKImage Over(uint[] pixels, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var pixmap = new SKPixmap(info, System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), width * 4);
        return SKImage.FromPixels(pixmap, (_, _) => GC.KeepAlive(pixels));
    }

    /// <summary>
    /// A hi-res costume cel's picture when it's kept (true; null in <paramref name="image"/> when it won't decode); else false,
    /// and it's loaded on a worker, before cels only <paramref name="warm"/>ed (wanted soon rather than now). Never decodes here.
    /// </summary>
    public static bool TryCel(AkosHiResCel cel, out SKImage image, bool warm = false) => TryCel(cel, 0, out image, warm);

    /// <summary><see cref="TryCel(AkosHiResCel, out SKImage, bool)"/> for the cel's picture at <paramref name="level"/> (<see cref="LevelFor"/>).</summary>
    public static bool TryCel(AkosHiResCel cel, int level, out SKImage image, bool warm = false)
    {
        image = null;
        if (cel == null) return true;
        string key = CelKey(cel, level);
        if (TryKept(key, cel.File, out image)) return true;
        lock (Failed) if (Failed.Contains(key)) return true;
        Want(cel, level, warm);
        return false;
    }

    /// <summary>A cel picture went into the cache from a worker (the game view may now show what it held back for it).</summary>
    public static event Action Loaded;

    /// <summary>Whether cels are waiting to load or loading.</summary>
    public static bool Loading
    {
        get
        {
            lock (Wanted) return Wanted.Count > 0 || _workers > 0;
        }
    }

    // Cels to load: the ones a frame waits for (Urgent) before the ones warmed for later; each once (Wanted).
    private sealed class Request(AkosHiResCel cel, int level)
    {
        public AkosHiResCel Cel { get; } = cel;
        public int Level { get; } = level;
        private string _sheet;
        private bool _found;

        /// <summary>The sheet's picture the cel is cut from, or null for a PNG of its own (looked up once, on a worker: it can read the folder's layouts).</summary>
        public string Sheet
        {
            get
            {
                if (!Volatile.Read(ref _found))
                {
                    _sheet = ModSheets.Find(Cel.File)?.Picture;
                    Volatile.Write(ref _found, true);
                }
                return _sheet;
            }
        }

        /// <summary>The sheet, if it's been looked up (null else): what's asked under the list's lock, which mustn't read a file.</summary>
        public string KnownSheet => Volatile.Read(ref _found) ? _sheet : null;
    }

    private static readonly LinkedList<Request> Urgent = [], Later = [];
    private static readonly Dictionary<string, (LinkedListNode<Request> Node, bool Warm)> Wanted = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Failed = new(StringComparer.Ordinal);
    private static int _workers;

    /// <summary>How many workers load cels: half the cores, up to 6 (a room's cels load behind its black frame, the rest as it plays).</summary>
    private static int MaxWorkers => Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

    /// <summary>Asks for <paramref name="cel"/> to be loaded on a worker; a cel wanted now that was only warmed moves to the front.</summary>
    public static void Want(AkosHiResCel cel, bool warm = false) => Want(cel, 0, warm);

    /// <summary><see cref="Want(AkosHiResCel, bool)"/> for the cel's picture at <paramref name="level"/> (<see cref="LevelFor"/>).</summary>
    public static void Want(AkosHiResCel cel, int level, bool warm = false)
    {
        if (cel == null) return;
        string key = CelKey(cel, level);
        lock (Wanted)
        {
            if (Wanted.TryGetValue(key, out var wanted))
            {
                // Already wanted now, or being loaded (a worker has taken it off the list): nothing to move.
                if (warm || !wanted.Warm || wanted.Node.List != Later) return;
                Later.Remove(wanted.Node);
                Urgent.AddLast(wanted.Node);
                Wanted[key] = (wanted.Node, false);
                return;
            }
            Wanted[key] = ((warm ? Later : Urgent).AddLast(new Request(cel, level)), warm);
            if (_workers >= MaxWorkers) return;
            _workers++;
        }
        _ = System.Threading.Tasks.Task.Run(LoadWanted);
    }

    /// <summary>Forgets the cels waiting to load (the mods were read again).</summary>
    public static void ForgetWanted()
    {
        lock (Wanted)
        {
            Urgent.Clear();
            Later.Clear();
            Wanted.Clear();
        }
        lock (Failed) Failed.Clear();
    }

    private static void LoadWanted()
    {
        string sheet = null;
        while (true)
        {
            Request request;
            lock (Wanted)
            {
                request = Next(sheet);
                if (request == null)
                {
                    _workers--;
                    return;
                }
            }
            var cel = request.Cel;
            sheet = request.Sheet;
            string key = CelKey(cel, request.Level);
            SKImage image = null;
            try { image = Cel(cel, request.Level); }
            catch (Exception ex) { Log.Warn($"Hi-res mod cel {cel.File}: {ex.Message}"); }
            // Not sent to the GPU here: a room's preload is more than its texture cache holds. The view sends those near the cels on show.
            if (image == null) lock (Failed) Failed.Add(key);
            lock (Wanted) Wanted.Remove(key);
            Loaded?.Invoke();
        }
    }

    /// <summary>
    /// How far down the list a worker looks for a cel on the sheet it just decoded: cels are asked for a costume at a time,
    /// in order, so a sheet's are together. Looking further held the list's lock for tens of ms with a room's two thousand
    /// queued (each cel's sheet looked up), and the capture, asking for cels, waited on it.
    /// </summary>
    private const int SameSheetLook = 32;

    /// <summary>The next cel to load: the first urgent one (one on the same sheet as the last, while its picture is decoded), else a warmed one.</summary>
    private static Request Next(string sheet)
    {
        var list = Urgent.First != null ? Urgent : Later;
        var node = list.First;
        if (node == null) return null;
        int looked = 0;
        if (sheet != null)
            for (var n = node; n != null && looked++ < SameSheetLook; n = n.Next)
                if (string.Equals(n.Value.KnownSheet, sheet, StringComparison.OrdinalIgnoreCase))
                {
                    node = n;
                    break;
                }
        list.Remove(node);
        return node.Value;
    }

    private static HashSet<string> _protected = new(StringComparer.Ordinal);

    /// <summary>
    /// Keeps the pictures in <paramref name="folders"/> (costume folders of a mod: the costumes on show and those the game
    /// holds, Guybrush's, the verb coin's) when others are let go to make room, while they take no more than half the cache:
    /// another room's costumes loading pushed out Guybrush's animations that weren't on show, to be decoded again.
    /// </summary>
    public static void Protect(IEnumerable<string> folders)
    {
        var set = new HashSet<string>(folders, StringComparer.Ordinal);
        lock (Kept) _protected = set;
    }

    /// <summary>Lets go of the least recently used pictures past <see cref="MaxBytes"/>, those <see cref="Protect"/>ed last while they fit in half. Under the lock.</summary>
    private static void Trim()
    {
        if (_bytes <= MaxBytes) return;
        long kept = 0;
        if (_protected.Count > 0)
            foreach (var e in Kept)
                if (e.Folder != null && _protected.Contains(e.Folder)) kept += e.Bytes;
        bool keep = kept <= MaxBytes / 2;
        // Images let go aren't disposed: a frame drawn on another thread may still hold one.
        for (var node = Kept.Last; node != null && Kept.Count > 1 && _bytes > MaxBytes;)
        {
            var previous = node.Previous;
            if (!(keep && node.Value.Folder != null && _protected.Contains(node.Value.Folder)))
            {
                Kept.Remove(node);
                ByKey.Remove(node.Value.Key);
                _bytes -= node.Value.Bytes;
            }
            node = previous;
        }
    }

    /// <summary>The picture kept as <paramref name="key"/> when it's for <paramref name="file"/> as it's written now.</summary>
    private static bool TryKept(string key, string file, out SKImage image)
    {
        image = null;
        LinkedListNode<Entry> node;
        string stat;
        lock (Kept)
        {
            if (!ByKey.TryGetValue(key, out node)) return false;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(node.Value.Checked) < Recheck)
            {
                Touch(node);
                image = node.Value.Image;
                return true;
            }
            stat = node.Value.Stat;
        }
        DateTime written;
        try { written = WrittenNow(stat); }
        catch (IOException) { return false; }
        lock (Kept)
        {
            if (!ByKey.TryGetValue(key, out node) || node.Value.Written != written) return false;
            node.Value.Checked = System.Diagnostics.Stopwatch.GetTimestamp();
            Touch(node);
            image = node.Value.Image;
            return true;
        }
    }

    /// <summary>
    /// <paramref name="path"/>'s time, looked at no more than every <see cref="Recheck"/> (a pack holds a costume's hundreds of
    /// cels: each cel looked again at its file made garbage, and the same file's time hundreds of times every 2 s).
    /// </summary>
    private static DateTime WrittenNow(string path)
    {
        lock (Stamps)
            if (Stamps.TryGetValue(path, out var stamp) && System.Diagnostics.Stopwatch.GetElapsedTime(stamp.Checked) < Recheck)
                return stamp.Written;
        var written = File.GetLastWriteTimeUtc(path);
        lock (Stamps)
        {
            if (Stamps.Count > 4096) Stamps.Clear();
            Stamps[path] = (System.Diagnostics.Stopwatch.GetTimestamp(), written);
        }
        return written;
    }

    private static readonly Dictionary<string, (long Checked, DateTime Written)> Stamps = new(StringComparer.Ordinal);

    private static void Touch(LinkedListNode<Entry> node)
    {
        if (node == Kept.First) return;
        Kept.Remove(node);
        Kept.AddFirst(node);
    }

    /// <summary>The picture kept as <paramref name="key"/> for <paramref name="file"/> as it's written now, else <paramref name="load"/>'s.</summary>
    private static SKImage Get(string key, string file, Func<SKImage> load)
    {
        if (TryKept(key, file, out var kept)) return kept;
        DateTime written;
        string stat;
        try { written = WrittenNow(stat = ModSheets.WrittenFile(file)); }
        catch (IOException) { return null; }
        SKImage image = null;
        try { image = load(); }
        catch (Exception ex) { Log.Warn($"Hi-res mod image {file}: {ex.Message}"); }
        if (image == null)
        {
            Log.Warn($"Hi-res mod image {file} won't decode");
            return null;
        }
        lock (Kept)
        {
            if (ByKey.Remove(key, out var old))
            {
                Kept.Remove(old);
                _bytes -= old.Value.Bytes;
            }
            var entry = new Entry
            {
                Key = key, Folder = Path.GetDirectoryName(file), Stat = stat, Written = written, Image = image, Bytes = (long)image.Width * image.Height * 4,
                Checked = System.Diagnostics.Stopwatch.GetTimestamp(),
            };
            ByKey[key] = Kept.AddFirst(entry);
            _bytes += entry.Bytes;
            Trim();
        }
        return image;
    }
}

/// <summary>
/// Tints a hi-res picture as the game's colours change: each of its pixels is scaled, per channel, by how the
/// screen's colour of the game's index under it differs from the colour that index had when the picture was made
/// (screen ÷ base), interpolated between the game's pixels so the tint has no blocks. A fade darkens it as it
/// darkens the room; a light that brightens some indices brightens the parts of the picture they cover. Where an
/// index's colours say little (a black colour, whose ratio is 0 ÷ 0) the picture follows how bright the scripts made
/// that index (<see cref="FadeStrip"/>), so a fade to black leaves nothing showing over black pixels, while the game's
/// fixed colours a fade leaves alone stay lit. A picture made in two palettes side by side (the banjo duel's background,
/// <see cref="RoomDecoders.SecondHalf"/>) has two rows in its base and fade strips: the second for the game's pixels from
/// <c>split</c> on.
/// </summary>
public static class HiResTint
{
    // A game pixel's tint (rgb) and how much it says about the picture over it (a): its base colour's brightness, or how far
    // the scripts dimmed it, whichever is more. A black colour left as it is (the game's fixed black) says nothing, and nor
    // does an object's see-through pixel (index `transparent`): an upscale's soft edge over one is its neighbour's colour, so
    // the tint there is the neighbours' that say something (or, past them, the nearest such pixels'), weighted by how much
    // they say; only where none near says anything is it the pixel's own.
    private const string Sksl = @"
uniform shader image;
uniform shader indices;
uniform shader basePalette;
uniform shader screenPalette;
uniform shader fade;
uniform float2 size;
uniform float transparent;
uniform float split;

float4 ratioAt(float2 ip) {
    ip = clamp(ip, float2(0.0), size - 1.0);
    float i = floor(indices.eval(ip + 0.5).a * 255.0 + 0.5);
    float2 q = float2(i + 0.5, 0.5);
    float2 made = float2(i + 0.5, ip.x >= split ? 1.5 : 0.5);
    float3 b = basePalette.eval(made).rgb;
    float3 s = screenPalette.eval(q).rgb;
    float3 f = fade.eval(made).rgb;
    float say = i == transparent ? 0.0 : max(max(max(b.r, b.g), b.b), 1.0 - min(min(f.r, f.g), f.b));
    return float4((s + 0.02 * f) / (b + 0.02), say);
}

half4 main(float2 p) {
    half4 c = image.eval(p);
    float2 sp = p - 0.5;
    float2 i = floor(sp);
    float2 f = fract(sp);
    float4 r00 = ratioAt(i), r10 = ratioAt(i + float2(1.0, 0.0)), r01 = ratioAt(i + float2(0.0, 1.0)), r11 = ratioAt(i + float2(1.0, 1.0));
    float k00 = (1.0 - f.x) * (1.0 - f.y), k10 = f.x * (1.0 - f.y), k01 = (1.0 - f.x) * f.y, k11 = f.x * f.y;
    float w = k00 * r00.a + k10 * r10.a + k01 * r01.a + k11 * r11.a;
    float3 r;
    if (w > 0.00001) {
        r = (r00.rgb * k00 * r00.a + r10.rgb * k10 * r10.a + r01.rgb * k01 * r01.a + r11.rgb * k11 * r11.a) / w;
    } else {
        float4 near = float4(0.0);
        for (int y = -1; y <= 2; y++)
            for (int x = -1; x <= 2; x++) {
                float4 q = ratioAt(i + float2(float(x), float(y)));
                near += float4(q.rgb * q.a, q.a);
            }
        r = near.a > 0.00001 ? near.rgb / near.a : r00.rgb * k00 + r10.rgb * k10 + r01.rgb * k01 + r11.rgb * k11;
    }
    return half4(min(c.rgb * half3(r), half3(c.a)), c.a);
}";

    private static readonly Lazy<SKRuntimeEffect> Effect = new(() =>
    {
        var effect = SKRuntimeEffect.CreateShader(Sksl, out var errors);
        if (effect == null) Log.Error($"Hi-res tint SkSL compile failed: {errors}");
        return effect;
    });

    private static readonly SKSamplingOptions Nearest = new(SKFilterMode.Nearest, SKMipmapMode.None);

    /// <summary>
    /// <paramref name="image"/> over <paramref name="width"/>×<paramref name="height"/> game pixels at
    /// (<paramref name="x"/>,<paramref name="y"/>), tinted by the game's <paramref name="indices"/> under it (an
    /// alpha image of that size) from <paramref name="basePalette"/> to <paramref name="screenPalette"/> (256×1
    /// strips), sampled from its mipmaps when <paramref name="mipmapped"/>; null when the shader isn't available.
    /// <paramref name="fade"/> (<see cref="FadeStrip"/>; null: none) is each index's tint where its colours give none (a black one);
    /// <paramref name="transparent"/> is the index an object's image leaves see-through (-1: none), whose tint is its neighbours'.
    /// From game pixel x <paramref name="split"/> on, the base and fade strips' second rows are used (a strip of one row has
    /// only the one).
    /// </summary>
    public static SKShader Create(SKImage image, float x, float y, float width, float height, SKImage indices, SKImage basePalette, SKImage screenPalette,
        SKImage fade = null, bool mipmapped = false, int transparent = -1, int split = int.MaxValue)
    {
        if (Effect.Value is not { } effect || image == null || indices == null) return null;
        var builder = new SKRuntimeShaderBuilder(effect);
        builder.Children["image"] = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, mipmapped ? HiResImage.Mipmapped : HiResImage.Sampling,
            SKMatrix.CreateScale(width / image.Width, height / image.Height));
        builder.Children["indices"] = indices.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest,
            SKMatrix.CreateScale(width / indices.Width, height / indices.Height));
        builder.Children["basePalette"] = basePalette.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
        builder.Children["screenPalette"] = screenPalette.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
        builder.Uniforms["size"] = new[] { width, height };
        builder.Uniforms["transparent"] = (float)transparent;
        builder.Uniforms["split"] = split == int.MaxValue ? 1e9f : split;
        builder.Children["fade"] = (fade ?? NoFade.Value).ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Nearest);
        return builder.Build(SKMatrix.CreateTranslation(x, y));
    }

    /// <summary>A fade strip of no change: every index at full brightness.</summary>
    public static readonly Lazy<SKImage> NoFade = new(() => Strip(Full));

    private static readonly byte[] Full = [.. Enumerable.Repeat((byte)255, 768)];

    /// <summary>
    /// How bright each index is shown against the colour it was made in, as a strip (<see cref="Strip"/>, 255: as made, 0:
    /// faded out): <paramref name="intensity"/> when the scripts' scale is known (<c>ScreenPalette.Intensity</c>, 256 RGB
    /// triples), else <paramref name="screenPalette"/> ÷ <paramref name="basePalette"/> where the base colour isn't black.
    /// A black colour has no ratio; it takes the scripts' scale, or full brightness when that isn't known.
    /// </summary>
    /// With <paramref name="secondBase"/> (a picture's second palette, <see cref="Create"/>'s split) it has a second row, from that.
    public static SKImage FadeStrip(byte[] basePalette, byte[] screenPalette, byte[] intensity = null, byte[] secondBase = null)
    {
        if (intensity != null) return Strip(intensity);
        if (basePalette == null || screenPalette == null) return NoFade.Value;
        return secondBase == null ? Strip(Fade(basePalette)) : Strip(Fade(basePalette), Fade(secondBase));

        byte[] Fade(byte[] made)
        {
            var fade = (byte[])Full.Clone();
            for (int i = 0; i < 768 && i < made.Length && i < screenPalette.Length; i++)
                if (made[i] > 0) fade[i] = (byte)Math.Min(255, screenPalette[i] * 255 / made[i]);
            return fade;
        }
    }

    /// <summary>Whether <paramref name="intensity"/> (<see cref="FadeStrip"/>'s; null: not known) dims any index a picture covers.</summary>
    public static bool Dimmed(bool[] used, byte[] intensity)
    {
        if (intensity == null) return false;
        for (int i = 0; i < 256 && i * 3 + 2 < intensity.Length; i++)
            if (used[i] && (intensity[i * 3] != 255 || intensity[i * 3 + 1] != 255 || intensity[i * 3 + 2] != 255)) return true;
        return false;
    }

    /// <summary>A palette (256 RGB triples) as a 256×1 strip; with <paramref name="second"/>, 256×2, that palette the second row.</summary>
    public static SKImage Strip(byte[] palette, byte[] second = null)
    {
        int rows = second == null ? 1 : 2;
        var rgba = new byte[256 * 4 * rows];
        for (int row = 0; row < rows; row++)
        {
            var p = row == 0 ? palette : second;
            for (int i = 0, o = row * 1024; i < 256; i++)
            {
                if (i * 3 + 2 < p.Length)
                {
                    rgba[o + i * 4] = p[i * 3];
                    rgba[o + i * 4 + 1] = p[i * 3 + 1];
                    rgba[o + i * 4 + 2] = p[i * 3 + 2];
                }
                rgba[o + i * 4 + 3] = (byte)(i * 3 + 2 < p.Length ? 255 : 0);
            }
        }
        return SKImage.FromPixelCopy(new SKImageInfo(256, rows, SKColorType.Rgba8888, SKAlphaType.Unpremul), rgba, 256 * 4);
    }

    /// <summary>A surface's indices as an alpha image (index ÷ 255).</summary>
    public static SKImage Indices(IndexedSurface surface)
    {
        var alpha = new byte[surface.Width * surface.Height];
        for (int y = 0; y < surface.Height; y++)
            Array.Copy(surface.Pixels, y * surface.Pitch, alpha, y * surface.Width, surface.Width);
        return SKImage.FromPixelCopy(new SKImageInfo(surface.Width, surface.Height, SKColorType.Alpha8, SKAlphaType.Premul), alpha, surface.Width);
    }

    /// <summary>Which indices a surface uses.</summary>
    public static bool[] Used(IndexedSurface surface)
    {
        var used = new bool[256];
        for (int y = 0; y < surface.Height; y++)
            for (int x = 0, o = y * surface.Pitch; x < surface.Width; x++) used[surface.Pixels[o + x]] = true;
        return used;
    }

    /// <summary>Whether the screen shows any index a picture covers in a colour other than its base one.</summary>
    public static bool Differs(bool[] used, byte[] basePalette, byte[] screenPalette)
    {
        for (int i = 0; i < 256; i++)
            if (used[i] && i * 3 + 2 < basePalette.Length && i * 3 + 2 < screenPalette.Length &&
                (basePalette[i * 3] != screenPalette[i * 3] || basePalette[i * 3 + 1] != screenPalette[i * 3 + 1] || basePalette[i * 3 + 2] != screenPalette[i * 3 + 2]))
                return true;
        return false;
    }
}
