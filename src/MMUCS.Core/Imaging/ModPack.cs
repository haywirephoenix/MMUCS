using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using K4os.Compression.LZ4;
using MMUCS.Core.Scumm;

namespace MMUCS.Core.Imaging;

/// <summary>
/// A mod folder's images packed into one file, <see cref="FileName"/> (made and undone by <see cref="ModPacker"/>): each
/// image's pixels as they were drawn (but cleaned, <see cref="ModPacker.Clean"/>), 0xAARRGGBB, compressed apiece with LZ4 (some four times faster to decode than the PNG
/// they came from, at about its size), so one cel is read without its sheet. A sheet packed keeps its layout file's text,
/// and its images their place on it, so unpacking gives the sheet back. A hi-res costume cel also keeps what reading its
/// costume works out from its pixels (<see cref="CostumeCelMods.DownScale"/>: the cel in game pixels, what it covers and
/// its shadow), so a costume's mods are read without decoding a hi-res pixel. <see cref="ModSheets"/> reads a pack beside
/// a folder's sheets: its images are found at their own paths, as a sheet's are, and a file in the folder comes first.
/// </summary>
public sealed class ModPack
{
    /// <summary>A packed folder's pack.</summary>
    public const string FileName = "images.mmpack";

    private const string Magic = "MMUCS-PACK";
    /// <summary>
    /// The version written: 2 is 1 with its pixels cleaned as they're packed (<see cref="ModPacker.Clean"/>) and an opaque
    /// image's kept without its alpha (<see cref="Entry.Opaque"/>); 3 is 2 made since the export stopped making the
    /// palette's black see-through (<see cref="SeeThroughBlack"/>), or an older costume pack checked as it's packed again;
    /// 4 is 3 made since the export draws each object in the palette the game shows it in (<see cref="ObjectPalettes"/>),
    /// or an older objects pack checked (3 and 4 have the same layout as 2). Older versions still read; packing a folder
    /// again cleans a version 1 pack, and checks an older costume or objects pack (<see cref="ExportFixes"/>).
    /// </summary>
    public const int Version = 4;

    /// <summary>A sheet packed: its picture's file name, its layout file's text, and its scale.</summary>
    public sealed record Sheet(string Picture, string Layout, int Scale);

    /// <summary>
    /// An image packed: its file name; the sheet it was on (-1: a PNG of its own) and its place there in game pixels; its
    /// scale and size in pixels; where its pixels are; and where its game-pixel cel is (<see cref="SmallLength"/> 0: none),
    /// worked out for <see cref="SmallScale"/> and <see cref="SmallOverGame"/> by <see cref="CostumeCelMods.DownScaleVersion"/>.
    /// </summary>
    public sealed class Entry
    {
        public ModPack Pack { get; internal set; }
        public string Name { get; init; }
        public int Sheet { get; init; } = -1;
        public int X { get; init; }
        public int Y { get; init; }
        public int W { get; init; }
        public int H { get; init; }
        public int Scale { get; init; } = 1;
        public int Width { get; init; }
        public int Height { get; init; }
        public long PixelsAt { get; internal set; }
        public int PixelsLength { get; internal set; }
        public long SmallAt { get; internal set; }
        public int SmallLength { get; internal set; }
        public int SmallVersion { get; init; }
        public int SmallScale { get; init; }
        public bool SmallOverGame { get; init; }

        /// <summary>
        /// Whether every pixel is opaque: its pixels are kept as 3 bytes apiece (B, G, R, as they are in memory), with no
        /// alpha (a background is, and its pack about a sixth smaller for it). Version 2.
        /// </summary>
        public bool Opaque { get; init; }

        /// <summary>Whether it was on a sheet: its alpha is tidied, as a sheet's picture's is (<see cref="ModSheets.TidyAlpha(uint[])"/>).</summary>
        public bool FromSheet => Sheet >= 0;

        /// <summary>
        /// Whether its alpha is still to be tidied as it's read: a sheet's image in a version 1 pack. A version 2 pack's
        /// were tidied as they were packed (<see cref="ModPacker.Clean"/>), so reading one is the unpacking alone.
        /// </summary>
        public bool TidyOnRead => FromSheet && !Pack.Cleaned;
    }

    /// <summary>The pack's file.</summary>
    public string Path { get; private init; }

    /// <summary>The version it was written as (1 to <see cref="Version"/>).</summary>
    public int FileVersion { get; private init; }

    /// <summary>Whether its pixels were cleaned as they were packed (<see cref="ModPacker.Clean"/>): version 2 or later.</summary>
    public bool Cleaned => FileVersion >= 2;

    /// <summary>
    /// Whether it was made since the export stopped making the palette's black see-through, or was checked for that as it
    /// was packed again (<see cref="SeeThroughBlack"/>): version 3 or later. An older costume pack may have gaps for outlines.
    /// </summary>
    public bool BlackChecked => FileVersion >= 3;

    /// <summary>
    /// Whether it was made since the export draws each object in the palette the game shows it in, or was checked for
    /// that as it was packed again (<see cref="ObjectPalettes"/>): version 4 or later. An older objects pack may have
    /// images in the wrong colours.
    /// </summary>
    public bool PalettesChecked => FileVersion >= 4;

    public IReadOnlyList<Sheet> Sheets { get; private init; }

    public IReadOnlyList<Entry> Entries { get; private init; }

    /// <summary>The pack at <paramref name="path"/>, its index read (not its pixels); <see cref="InvalidDataException"/> when it isn't one.</summary>
    public static ModPack Open(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16);
        using var r = new BinaryReader(stream, Encoding.UTF8);
        try
        {
            if (r.ReadString() != Magic) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} isn't an MMUCS pack");
            int version = r.ReadInt32();
            if (version is < 1 or > Version) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is a version {version} pack: this MMUCS reads versions 1 to {Version}");
            var sheets = new Sheet[r.ReadInt32()];
            for (int i = 0; i < sheets.Length; i++) sheets[i] = new Sheet(r.ReadString(), r.ReadString(), r.ReadInt32());
            var entries = new Entry[r.ReadInt32()];
            var pack = new ModPack { Path = path, Sheets = sheets, Entries = entries, FileVersion = version };
            for (int i = 0; i < entries.Length; i++)
            {
                entries[i] = new Entry
                {
                    Pack = pack, Name = r.ReadString(), Sheet = r.ReadInt32(),
                    X = r.ReadInt32(), Y = r.ReadInt32(), W = r.ReadInt32(), H = r.ReadInt32(), Scale = r.ReadInt32(),
                    Width = r.ReadInt32(), Height = r.ReadInt32(),
                    PixelsAt = r.ReadInt64(), PixelsLength = r.ReadInt32(),
                    SmallAt = r.ReadInt64(), SmallLength = r.ReadInt32(),
                    SmallVersion = r.ReadInt32(), SmallScale = r.ReadInt32(), SmallOverGame = r.ReadBoolean(),
                    Opaque = version >= 2 && r.ReadBoolean(),
                };
                if (entries[i].Sheet >= sheets.Length || entries[i].Width <= 0 || entries[i].Height <= 0 || entries[i].PixelsAt + entries[i].PixelsLength > stream.Length)
                    throw new InvalidDataException($"{System.IO.Path.GetFileName(path)}: {entries[i].Name} is damaged");
            }
            return pack;
        }
        catch (EndOfStreamException) { throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is cut short"); }
    }

    /// <summary><paramref name="entry"/>'s pixels as they were packed (0xAARRGGBB; a sheet's not tidied yet).</summary>
    public static uint[] Pixels(Entry entry)
    {
        var argb = new uint[entry.Width * entry.Height];
        PixelsInto(entry, argb);
        return argb;
    }

    /// <summary><see cref="Pixels"/> into <paramref name="argb"/> (<see cref="Entry.Width"/>×<see cref="Entry.Height"/>).</summary>
    public static void PixelsInto(Entry entry, Span<uint> argb)
    {
        var packed = ArrayPool<byte>.Shared.Rent(entry.PixelsLength);
        try
        {
            var bytes = packed.AsSpan(0, entry.PixelsLength);
            ReadInto(entry.Pack.Path, entry.PixelsAt, bytes);
            if (argb.Length != entry.Width * entry.Height || !Decode(bytes, argb, entry.Opaque))
                throw new InvalidDataException($"{System.IO.Path.GetFileName(entry.Pack.Path)}: {entry.Name}'s pixels are damaged");
        }
        finally { ArrayPool<byte>.Shared.Return(packed); }
    }

    /// <summary>
    /// Unpacks <paramref name="packed"/> into <paramref name="argb"/>; an <paramref name="opaque"/> image's 3-byte pixels into
    /// its last three quarters, then spread out front to back with alpha 255 in place (a pixel is read before its four
    /// bytes are written, and those never reach a pixel not read yet). False when it doesn't come out the right length.
    /// </summary>
    private static bool Decode(ReadOnlySpan<byte> packed, Span<uint> argb, bool opaque)
    {
        var all = MemoryMarshal.AsBytes(argb);
        if (!opaque) return LZ4Codec.Decode(packed, all) == all.Length;
        int n = argb.Length;
        if (LZ4Codec.Decode(packed, all[n..]) != n * 3) return false;
        // Each pixel read as 4 bytes, the 4th the next pixel's (not written over yet), but for the last.
        int i = 0, at = n;
        for (; i < n - 1; i++, at += 3) argb[i] = 0xFF000000u | MemoryMarshal.Read<uint>(all[at..]) & 0x00FFFFFFu;
        if (n > 0) argb[i] = 0xFF000000u | all[at] | (uint)all[at + 1] << 8 | (uint)all[at + 2] << 16;
        return true;
    }

    /// <summary>
    /// <paramref name="entry"/>'s cel in game pixels, when it was worked out for <paramref name="scale"/> and
    /// <paramref name="overGame"/> by this MMUCS's <see cref="CostumeCelMods.DownScale"/>; else null (it's worked out again).
    /// </summary>
    public static CostumeCelMods.Small Small(Entry entry, int scale, bool overGame)
    {
        if (entry.SmallLength == 0 || entry.SmallVersion != CostumeCelMods.DownScaleVersion || entry.SmallScale != scale || entry.SmallOverGame != overGame)
            return null;
        // Read and unpacked in pooled buffers (a costume's cels are read by the hundred as a room is entered, and each
        // buffer of its own was garbage straight away), the parts copied out as BinaryWriter wrote them.
        var packed = ArrayPool<byte>.Shared.Rent(entry.SmallLength);
        byte[] unpacked = null;
        try
        {
            var stored = packed.AsSpan(0, entry.SmallLength);
            ReadInto(entry.Pack.Path, entry.SmallAt, stored);
            int raw = BitConverter.ToInt32(stored);
            unpacked = ArrayPool<byte>.Shared.Rent(raw);
            var bytes = unpacked.AsSpan(0, raw);
            if (LZ4Codec.Decode(stored[4..], bytes) != raw) return null;
            int w = BitConverter.ToInt32(bytes), h = BitConverter.ToInt32(bytes[4..]), n = w * h, at = 8;
            var argb = new uint[n];
            bytes.Slice(at, n * 4).CopyTo(MemoryMarshal.AsBytes(argb.AsSpan()));
            at += n * 4;
            bool[] Bits(Span<byte> from)
            {
                var bits = new bool[n];
                from.Slice(at, n).CopyTo(MemoryMarshal.AsBytes(bits.AsSpan()));
                at += n;
                return bits;
            }
            var covers = Bits(bytes);
            var shadow = Bits(bytes);
            bool hasErased = bytes[at++] != 0;
            var erased = hasErased ? Bits(bytes) : null;
            return new CostumeCelMods.Small(argb, w, h, covers, shadow, erased);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packed);
            if (unpacked != null) ArrayPool<byte>.Shared.Return(unpacked);
        }
    }

    /// <summary>Reads <paramref name="into"/>'s length from <paramref name="path"/> at <paramref name="at"/>.</summary>
    private static void ReadInto(string path, long at, Span<byte> into)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (RandomAccess.Read(handle, into, at) != into.Length) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is cut short");
    }

    private static byte[] Read(string path, long at, int length)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var bytes = new byte[length];
        if (RandomAccess.Read(handle, bytes, at) != length) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is cut short");
        return bytes;
    }

    /// <summary>
    /// Pixels packed: LZ4 HC (slower to pack, as quick to read and smaller than plain LZ4); <paramref name="opaque"/> (every
    /// pixel's alpha 255, <see cref="IsOpaque"/>) as 3 bytes apiece.
    /// </summary>
    internal static byte[] PackPixels(ReadOnlySpan<uint> argb, bool opaque = false)
    {
        if (!opaque) return Compress(MemoryMarshal.AsBytes(argb));
        var bgr = new byte[argb.Length * 3];
        for (int i = 0, at = 0; i < argb.Length; i++, at += 3)
        {
            uint c = argb[i];
            (bgr[at], bgr[at + 1], bgr[at + 2]) = ((byte)c, (byte)(c >> 8), (byte)(c >> 16));
        }
        return Compress(bgr);
    }

    /// <summary>Whether every pixel of <paramref name="argb"/> is opaque (alpha 255).</summary>
    internal static bool IsOpaque(ReadOnlySpan<uint> argb)
    {
        foreach (uint c in argb)
            if (c < 0xFF000000u) return false;
        return true;
    }

    /// <summary>Whether <paramref name="packed"/> (from <see cref="PackPixels"/>) decompresses to <paramref name="argb"/>.</summary>
    internal static bool UnpacksTo(byte[] packed, uint[] argb, bool opaque = false)
    {
        var back = new uint[argb.Length];
        return Decode(packed, back, opaque) && back.AsSpan().SequenceEqual(argb);
    }

    /// <summary>A game-pixel cel packed, as <see cref="Small"/> reads it.</summary>
    internal static byte[] PackSmall(CostumeCelMods.Small small)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(small.Width);
            w.Write(small.Height);
            w.Write(MemoryMarshal.AsBytes(small.Argb.AsSpan()));
            w.Write(MemoryMarshal.AsBytes(small.Covers.AsSpan()));
            w.Write(MemoryMarshal.AsBytes(small.Shadow.AsSpan()));
            w.Write(small.Erased != null);
            if (small.Erased != null) w.Write(MemoryMarshal.AsBytes(small.Erased.AsSpan()));
        }
        var raw = ms.ToArray();
        var packed = Compress(raw);
        var result = new byte[packed.Length + 4];
        BitConverter.TryWriteBytes(result, raw.Length);
        packed.CopyTo(result, 4);
        return result;
    }

    private static byte[] Compress(ReadOnlySpan<byte> source)
    {
        var target = new byte[LZ4Codec.MaximumOutputSize(source.Length)];
        int n = LZ4Codec.Encode(source, target, LZ4Level.L09_HC);
        return target[..n];
    }

    /// <summary>An entry to write: what it is, and its packed pixels and game-pixel cel (null: none).</summary>
    internal sealed record Item(Entry Entry, byte[] Pixels, byte[] Small);

    /// <summary>
    /// Writes a pack of <paramref name="sheets"/> and <paramref name="items"/> (their pixels cleaned) to <paramref name="path"/>;
    /// <paramref name="version"/> 1 only for the tests' older packs, which are the same but for it.
    /// </summary>
    internal static void Write(string path, IReadOnlyList<Sheet> sheets, IReadOnlyList<Item> items, int version = Version)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using var w = new BinaryWriter(stream, Encoding.UTF8);
        w.Write(Magic);
        w.Write(version);
        w.Write(sheets.Count);
        foreach (var s in sheets)
        {
            w.Write(s.Picture);
            w.Write(s.Layout);
            w.Write(s.Scale);
        }
        // The index first, with room for the blobs' places, which are known once it's written.
        w.Write(items.Count);
        var places = new long[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var e = items[i].Entry;
            w.Write(e.Name);
            w.Write(e.Sheet);
            w.Write(e.X);
            w.Write(e.Y);
            w.Write(e.W);
            w.Write(e.H);
            w.Write(e.Scale);
            w.Write(e.Width);
            w.Write(e.Height);
            places[i] = stream.Position;
            w.Write(0L);
            w.Write(0);
            w.Write(0L);
            w.Write(0);
            w.Write(e.SmallVersion);
            w.Write(e.SmallScale);
            w.Write(e.SmallOverGame);
            if (version >= 2) w.Write(e.Opaque);
        }
        var at = new (long Pixels, long Small)[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            at[i].Pixels = stream.Position;
            w.Write(items[i].Pixels);
            at[i].Small = stream.Position;
            if (items[i].Small != null) w.Write(items[i].Small);
        }
        for (int i = 0; i < items.Count; i++)
        {
            stream.Position = places[i];
            w.Write(at[i].Pixels);
            w.Write(items[i].Pixels.Length);
            w.Write(items[i].Small == null ? 0L : at[i].Small);
            w.Write(items[i].Small?.Length ?? 0);
        }
    }

    /// <summary>An entry's packed pixels as they're stored (to carry one over into a new pack without unpacking it).</summary>
    internal static byte[] StoredPixels(Entry entry) => Read(entry.Pack.Path, entry.PixelsAt, entry.PixelsLength);

    /// <summary>An entry's packed game-pixel cel as it's stored, or null.</summary>
    internal static byte[] StoredSmall(Entry entry) => entry.SmallLength == 0 ? null : Read(entry.Pack.Path, entry.SmallAt, entry.SmallLength);
}
