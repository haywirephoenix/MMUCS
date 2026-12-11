using System.Diagnostics;
using System.Runtime.InteropServices;
using K4os.Compression.LZ4;
using SkiaSharp;
using ZstdSharp;

namespace MMUCS.Benchmarks;

/// <summary>
/// Would a packed mod load faster? The hi-res sheets a room needs (default: room 9's costumes and Guybrush's, as entering
/// the cannon room loads them), decoded from PNG by Skia as the game does, against the same pixels stored losslessly as
/// zstd- or LZ4-compressed raw ARGB, and as QOI. Prints each format's size on disk and its decode time, on one core and on
/// six (the cel loader's workers), and checks every format gives back PNG's pixels exactly. Options after the game:
/// <c>--sheets DIR;DIR…</c> (folders under the mods folder, searched for sheet PNGs), <c>--mods FOLDER</c>.
/// </summary>
public static class ModCodecs
{
    private const int Workers = 6;

    private sealed record Sheet(string File, int Width, int Height, byte[] Png, uint[] Argb);

    private sealed record Codec(string Name, Func<Sheet, byte[]> Encode, Func<byte[], Sheet, uint[]> Decode);

    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        string Opt(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        string mods = Opt("--mods") ?? Path.Combine(Path.GetDirectoryName(Host.GameFile)!, "_mods", "UpscaledActors");
        string[] dirs = (Opt("--sheets") ?? "rooms/009_cannon/costumes;rooms/001_logo/costumes/akos_005F5BFB").Split(';');
        var files = dirs.SelectMany(d => Directory.EnumerateFiles(Path.Combine(mods, d), "*.png", SearchOption.AllDirectories))
            .Where(f => File.Exists(Path.ChangeExtension(f, ".sheet.json"))).ToList();
        Console.WriteLine($"  {files.Count} sheets from {string.Join(", ", dirs)}");

        var sheets = new Sheet[files.Count];
        Parallel.For(0, files.Count, i =>
        {
            byte[] png = File.ReadAllBytes(files[i]);
            var (w, h, argb) = DecodePng(png);
            sheets[i] = new Sheet(files[i], w, h, png, argb);
        });
        long raw = sheets.Sum(s => (long)s.Argb.Length * 4);
        Console.WriteLine($"  {raw / 1048576.0:F0} MiB decoded, {sheets.Sum(s => (long)s.Png.Length) / 1048576.0:F0} MiB of PNG");
        Console.WriteLine();
        Console.WriteLine($"  {"format",-22} {"on disk",9} {"vs PNG",7} {"encode",9} {"decode 1 core",14} {"MiB/s",7} {"decode ×" + Workers,10} {"vs PNG",7}  pixels");

        var codecs = new List<Codec>
        {
            new("PNG (Skia, as now)", s => s.Png, (b, _) => DecodePng(b).Argb),
            new("zstd 3", s => Zstd(s, 3), Unzstd),
            new("zstd 9", s => Zstd(s, 9), Unzstd),
            new("zstd 19", s => Zstd(s, 19), Unzstd),
            new("LZ4", s => Lz4(s, LZ4Level.L00_FAST), Unlz4),
            new("LZ4 HC 9", s => Lz4(s, LZ4Level.L09_HC), Unlz4),
            new("QOI", s => Qoi.Encode(s.Argb, s.Width, s.Height), (b, _) => Qoi.Decode(b)),
            new("QOI + LZ4", s => Lz4Bytes(Qoi.Encode(s.Argb, s.Width, s.Height), LZ4Level.L00_FAST), (b, _) => Qoi.Decode(Unlz4Bytes(b))),
        };
        double pngSingle = 0, pngWall = 0;
        long pngBytes = 0;
        foreach (var codec in codecs)
        {
            var blobs = new byte[sheets.Length][];
            var encode = Stopwatch.StartNew();
            Parallel.For(0, sheets.Length, i => blobs[i] = codec.Encode(sheets[i]));
            encode.Stop();
            long bytes = blobs.Sum(b => (long)b.Length);

            // Every format gives the PNG's pixels back exactly.
            bool same = true;
            Parallel.For(0, sheets.Length, i =>
            {
                if (!codec.Decode(blobs[i], sheets[i]).AsSpan().SequenceEqual(sheets[i].Argb)) same = false;
            });

            // One core: each sheet decoded in turn, best of three.
            double single = double.MaxValue;
            for (int run = 0; run < 3; run++)
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < sheets.Length; i++) codec.Decode(blobs[i], sheets[i]);
                single = Math.Min(single, sw.Elapsed.TotalMilliseconds);
            }
            // The loader's six workers, best of three.
            double wall = double.MaxValue;
            for (int run = 0; run < 3; run++)
            {
                var sw = Stopwatch.StartNew();
                Parallel.For(0, sheets.Length, new ParallelOptions { MaxDegreeOfParallelism = Workers }, i => codec.Decode(blobs[i], sheets[i]));
                wall = Math.Min(wall, sw.Elapsed.TotalMilliseconds);
            }
            if (pngSingle == 0) (pngSingle, pngWall, pngBytes) = (single, wall, bytes);
            Console.WriteLine($"  {codec.Name,-22} {bytes / 1048576.0,6:F0} MiB {bytes * 100.0 / pngBytes,6:F0}% {(codec.Name.StartsWith("PNG") ? "-" : $"{encode.Elapsed.TotalSeconds:F1} s"),9} " +
                              $"{single,11:F0} ms {raw / 1048576.0 / (single / 1000),7:F0} {wall,7:F0} ms {pngWall / wall,6:F1}×  {(same ? "same" : "DIFFER")}");
        }
        Console.WriteLine();
        Console.WriteLine("  encode: all cores, as a pack step would. decode ×6: wall time with the cel loader's six workers, from memory (add the disk read for");
        Console.WriteLine("  a cold start: on disk ÷ ~500 MB/s for a SATA SSD, ~3 GB/s for NVMe).");
    }

    private static (int Width, int Height, uint[] Argb) DecodePng(byte[] png)
    {
        using var data = SKData.CreateCopy(png);
        using var codec = SKCodec.Create(data);
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var argb = new uint[info.Width * info.Height];
        var pinned = GCHandle.Alloc(argb, GCHandleType.Pinned);
        try { codec.GetPixels(info, pinned.AddrOfPinnedObject()); }
        finally { pinned.Free(); }
        return (info.Width, info.Height, argb);
    }

    private static byte[] Zstd(Sheet s, int level)
    {
        using var c = new Compressor(level);
        return c.Wrap(MemoryMarshal.AsBytes(s.Argb.AsSpan())).ToArray();
    }

    private static uint[] Unzstd(byte[] blob, Sheet s)
    {
        using var d = new Decompressor();
        var argb = new uint[s.Width * s.Height];
        d.Unwrap(blob, MemoryMarshal.AsBytes(argb.AsSpan()));
        return argb;
    }

    private static byte[] Lz4(Sheet s, LZ4Level level) => Lz4Bytes(MemoryMarshal.AsBytes(s.Argb.AsSpan()).ToArray(), level);

    private static byte[] Lz4Bytes(byte[] source, LZ4Level level)
    {
        var target = new byte[LZ4Codec.MaximumOutputSize(source.Length) + 4];
        BitConverter.TryWriteBytes(target, source.Length);
        int n = LZ4Codec.Encode(source, target.AsSpan(4), level);
        return target[..(n + 4)];
    }

    private static uint[] Unlz4(byte[] blob, Sheet s)
    {
        var argb = new uint[s.Width * s.Height];
        LZ4Codec.Decode(blob.AsSpan(4), MemoryMarshal.AsBytes(argb.AsSpan()));
        return argb;
    }

    private static byte[] Unlz4Bytes(byte[] blob)
    {
        var target = new byte[BitConverter.ToInt32(blob)];
        LZ4Codec.Decode(blob.AsSpan(4), target);
        return target;
    }

    /// <summary>The Quite OK Image format (qoiformat.org), lossless, on 0xAARRGGBB pixels.</summary>
    private static class Qoi
    {
        private const byte OpIndex = 0x00, OpDiff = 0x40, OpLuma = 0x80, OpRun = 0xc0, OpRgb = 0xfe, OpRgba = 0xff;

        private static int Hash(uint p) => ((int)(p >> 16 & 0xff) * 3 + (int)(p >> 8 & 0xff) * 5 + (int)(p & 0xff) * 7 + (int)(p >> 24) * 11) & 63;

        public static byte[] Encode(uint[] px, int width, int height)
        {
            var o = new byte[14 + px.Length * 5 + 8];
            int n = 0;
            "qoif"u8.CopyTo(o);
            n = 4;
            Be(o, ref n, width);
            Be(o, ref n, height);
            o[n++] = 4;
            o[n++] = 0;
            Span<uint> index = stackalloc uint[64];
            uint prev = 0xff000000;
            int run = 0;
            for (int i = 0; i < px.Length; i++)
            {
                uint p = px[i];
                if (p == prev)
                {
                    if (++run == 62 || i == px.Length - 1) { o[n++] = (byte)(OpRun | (run - 1)); run = 0; }
                    continue;
                }
                if (run > 0) { o[n++] = (byte)(OpRun | (run - 1)); run = 0; }
                int h = Hash(p);
                if (index[h] == p) o[n++] = (byte)(OpIndex | h);
                else
                {
                    index[h] = p;
                    if ((p >> 24) == (prev >> 24))
                    {
                        int dr = (sbyte)(byte)((p >> 16) - (prev >> 16)), dg = (sbyte)(byte)((p >> 8) - (prev >> 8)), db = (sbyte)(byte)(p - prev);
                        int drg = dr - dg, dbg = db - dg;
                        if (dr is >= -2 and <= 1 && dg is >= -2 and <= 1 && db is >= -2 and <= 1)
                            o[n++] = (byte)(OpDiff | (dr + 2) << 4 | (dg + 2) << 2 | (db + 2));
                        else if (dg is >= -32 and <= 31 && drg is >= -8 and <= 7 && dbg is >= -8 and <= 7)
                        {
                            o[n++] = (byte)(OpLuma | (dg + 32));
                            o[n++] = (byte)((drg + 8) << 4 | (dbg + 8));
                        }
                        else
                        {
                            o[n++] = OpRgb;
                            o[n++] = (byte)(p >> 16);
                            o[n++] = (byte)(p >> 8);
                            o[n++] = (byte)p;
                        }
                    }
                    else
                    {
                        o[n++] = OpRgba;
                        o[n++] = (byte)(p >> 16);
                        o[n++] = (byte)(p >> 8);
                        o[n++] = (byte)p;
                        o[n++] = (byte)(p >> 24);
                    }
                }
                prev = p;
            }
            n += 7;
            o[n++] = 1;
            return o[..n];
        }

        public static uint[] Decode(byte[] d)
        {
            int width = d[4] << 24 | d[5] << 16 | d[6] << 8 | d[7], height = d[8] << 24 | d[9] << 16 | d[10] << 8 | d[11];
            var px = new uint[width * height];
            Span<uint> index = stackalloc uint[64];
            uint p = 0xff000000;
            int n = 14, run = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (run > 0) run--;
                else
                {
                    byte b = d[n++];
                    if (b == OpRgb) p = (p & 0xff000000) | (uint)d[n++] << 16 | (uint)d[n++] << 8 | d[n++];
                    else if (b == OpRgba) { p = (uint)d[n] << 16 | (uint)d[n + 1] << 8 | d[n + 2] | (uint)d[n + 3] << 24; n += 4; }
                    else if ((b & 0xc0) == OpIndex) p = index[b];
                    else if ((b & 0xc0) == OpDiff)
                        p = (p & 0xff000000) | (uint)(byte)((p >> 16) + (uint)((b >> 4 & 3) - 2)) << 16 | (uint)(byte)((p >> 8) + (uint)((b >> 2 & 3) - 2)) << 8 | (byte)(p + (uint)((b & 3) - 2));
                    else if ((b & 0xc0) == OpLuma)
                    {
                        int dg = (b & 0x3f) - 32;
                        byte b2 = d[n++];
                        int dr = dg + (b2 >> 4) - 8, db = dg + (b2 & 0x0f) - 8;
                        p = (p & 0xff000000) | (uint)(byte)((p >> 16) + (uint)dr) << 16 | (uint)(byte)((p >> 8) + (uint)dg) << 8 | (byte)(p + (uint)db);
                    }
                    else run = b & 0x3f;
                    index[Hash(p)] = p;
                }
                px[i] = p;
            }
            return px;
        }

        private static void Be(byte[] o, ref int n, int v)
        {
            o[n++] = (byte)(v >> 24);
            o[n++] = (byte)(v >> 16);
            o[n++] = (byte)(v >> 8);
            o[n++] = (byte)v;
        }
    }
}
