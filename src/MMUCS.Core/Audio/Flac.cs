using System;
using System.Collections.Generic;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MMUCS.Core.Audio;

/// <summary>
/// A FLAC stream (for music mods: soundtrack releases come as FLAC). After "fLaC" come metadata blocks, of
/// which only STREAMINFO matters here (rate, channels, bits, length, block size and the MD5 of the decoded
/// audio), then frames. Each frame holds one block of samples per channel as subframes: a constant, verbatim
/// samples, or a fixed or LPC predictor with Rice-coded residuals. Stereo frames may store side channels
/// (left/side, side/right, mid/side), which are undone after decoding.
/// </summary>
/// <remarks>
/// A file opened by path is read a stretch at a time: decoding from a sample finds the frame holding it by
/// its header (a sync code, then the frame's number or first sample, checked by the header's CRC-8 and the
/// frame's CRC-16), so no seek table is needed and nothing before it is read or decoded. Frames don't depend
/// on each other, so a long stretch is decoded in parts at once.
/// </remarks>
public sealed class Flac
{
    /// <summary>The whole stream, when parsed from memory; else it's read from <see cref="_path"/>.</summary>
    private readonly byte[] _file;
    private readonly string _path;
    private readonly long _length;
    private readonly long _framesAt;
    /// <summary>STREAMINFO's smallest block size: in a fixed-blocksize stream, every frame's but the last.</summary>
    private readonly int _blockSize;
    /// <summary>Whether every frame (but the last) holds <see cref="_blockSize"/> samples: STREAMINFO's smallest and biggest block sizes agree.</summary>
    private readonly bool _fixedBlocks;
    /// <summary>
    /// Frames met while decoding, by first sample: their positions. A later decode starting near one (the next
    /// stretch of a track played a chunk at a time) starts from it instead of halving the file again.
    /// </summary>
    private readonly SortedList<long, long> _known = [];

    /// <summary>How much is read around a guessed position to find a frame there: more than a frame can be (STREAMINFO's biggest here is 21 KB).</summary>
    private const int Window = 1 << 16;
    /// <summary>The fewest sample frames worth a part of their own when decoding at once.</summary>
    private const long PartFrames = 1 << 18;

    public int SampleRate { get; }
    public int Channels { get; }
    public int BitsPerSample { get; }
    /// <summary>Sample frames in the stream (per channel), 0 when STREAMINFO doesn't say.</summary>
    public long TotalFrames { get; }
    /// <summary>The MD5 of the decoded samples as STREAMINFO gives it (all zero when the encoder left it out).</summary>
    public byte[] Md5 { get; }

    public TimeSpan Duration => SampleRate == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)TotalFrames / SampleRate);

    private Flac(byte[] file, string path, long length, long framesAt, ReadOnlySpan<byte> info)
    {
        (_file, _path, _length, _framesAt) = (file, path, length, framesAt);
        _blockSize = BinaryPrimitives.ReadUInt16BigEndian(info);
        _fixedBlocks = _blockSize == BinaryPrimitives.ReadUInt16BigEndian(info[2..]);
        ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info[10..]);
        SampleRate = (int)(packed >> 44);
        Channels = (int)(packed >> 41 & 7) + 1;
        BitsPerSample = (int)(packed >> 36 & 31) + 1;
        TotalFrames = (long)(packed & 0xF_FFFF_FFFF);
        Md5 = info.Slice(18, 16).ToArray();
    }

    /// <summary>The file's metadata; its frames are read when decoded, only the stretch asked for.</summary>
    public static Flac Open(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        long length = RandomAccess.GetLength(handle);
        Span<byte> head = stackalloc byte[4];
        if (RandomAccess.Read(handle, head, 0) < 4 || BinaryPrimitives.ReadUInt32BigEndian(head) != 0x664C6143) throw new InvalidDataException("not a FLAC stream");
        long pos = 4;
        byte[] info = null;
        while (true)
        {
            if (RandomAccess.Read(handle, head, pos) < 4) throw new InvalidDataException("FLAC metadata runs past the file");
            bool last = (head[0] & 0x80) != 0;
            int type = head[0] & 0x7F, size = head[1] << 16 | head[2] << 8 | head[3];
            long body = pos + 4;
            if (body + size > length) throw new InvalidDataException("FLAC metadata runs past the file");
            if (type == 0 && size >= 34)
            {
                info = new byte[34];
                if (RandomAccess.Read(handle, info, body) < 34) throw new InvalidDataException("FLAC metadata runs past the file");
            }
            pos = body + size;
            if (last) break;
        }
        if (info == null) throw new InvalidDataException("FLAC stream has no STREAMINFO");
        return new Flac(null, path, length, pos, info);
    }

    public static Flac Parse(byte[] file)
    {
        if (file.Length < 42 || BinaryPrimitives.ReadUInt32BigEndian(file) != 0x664C6143) throw new InvalidDataException("not a FLAC stream");
        int pos = 4;
        byte[] info = null;
        while (true)
        {
            if (pos + 4 > file.Length) throw new InvalidDataException("FLAC metadata runs past the file");
            bool last = (file[pos] & 0x80) != 0;
            int type = file[pos] & 0x7F;
            int length = file[pos + 1] << 16 | file[pos + 2] << 8 | file[pos + 3];
            int body = pos + 4;
            if (body + length > file.Length) throw new InvalidDataException("FLAC metadata runs past the file");
            if (type == 0 && length >= 34) info = file.AsSpan(body, 34).ToArray();
            pos = body + length;
            if (last) break;
        }
        if (info == null) throw new InvalidDataException("FLAC stream has no STREAMINFO");
        return new Flac(file, null, file.Length, pos, info);
    }

    /// <summary>
    /// Decodes as 16-bit little-endian interleaved PCM (wider samples are shortened, narrower widened):
    /// <paramref name="count"/> sample frames from <paramref name="first"/>, into <paramref name="dest"/>
    /// from <paramref name="destAt"/> (count × channels × 2 bytes). Returns the frames written: fewer when the
    /// stream ends first or a frame is broken.
    /// </summary>
    public long Decode16(long first, long count, byte[] dest, int destAt = 0)
    {
        if (count <= 0) return 0;
        using var handle = _file == null ? File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess) : null;
        long until = first + count;
        // Where the stretch's frames start and end in the file.
        var start = Locate(handle, first);
        long end = until >= TotalFrames ? _length : Math.Min(_length, Locate(handle, until).End);
        // Parts beginning at frames found near even splits of the bytes between.
        int parts = (int)Math.Clamp(count / PartFrames, 1, Math.Min(Environment.ProcessorCount, 8));
        var at = new (long At, long Sample)[parts + 1];
        at[0] = (start.At, start.Sample);
        int n = 1;
        for (int k = 1; k < parts; k++)
            if (FirstFrame(handle, start.At + (end - start.At) * k / parts, end) is { } f && f.Sample > at[n - 1].Sample && f.Sample < until)
                at[n++] = f;
        at[n] = (end, until);
        var reached = new long[n];
        int shift = BitsPerSample - 16, channels = Channels;
        Parallel.For(0, n, k =>
        {
            var block = Blocks();
            using var stretch = Read(handle, at[k].At, at[k + 1].At - at[k].At);
            reached[k] = Decode(stretch, at[k].Sample, at[k + 1].Sample, block, (b, from, size) =>
            {
                long lo = Math.Max(first, from), hi = Math.Min(until, from + size);
                for (long f = lo; f < hi; f++)
                {
                    int o = destAt + (int)((f - first) * channels * 2);
                    for (int c = 0; c < channels; c++)
                    {
                        int s = b[c][f - from];
                        s = shift >= 0 ? s >> shift : s << -shift;
                        BinaryPrimitives.WriteInt16LittleEndian(dest.AsSpan(o + c * 2), (short)Math.Clamp(s, short.MinValue, short.MaxValue));
                    }
                }
            });
            Return(block);
        });
        // Up to the first part that fell short of the next one's start.
        for (int k = 0; k < n; k++)
            if (reached[k] < at[k + 1].Sample) return Math.Clamp(reached[k] - first, 0, count);
        return count;
    }

    /// <summary>Decodes the whole stream and checks it against STREAMINFO's MD5; true when they match (or it has none).</summary>
    public bool Verify()
    {
        if (Array.TrueForAll(Md5, b => b == 0)) return true;
        using var handle = _file == null ? File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan) : null;
        using var stretch = Read(handle, _framesAt, _length - _framesAt);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        int bytes = (BitsPerSample + 7) / 8;
        byte[] buffer = [];
        var block = Blocks();
        Decode(stretch, 0, long.MaxValue, block, (b, _, n) =>
        {
            int size = n * Channels * bytes;
            if (buffer.Length < size) buffer = new byte[size];
            int o = 0;
            for (int i = 0; i < n; i++)
                for (int c = 0; c < Channels; c++)
                {
                    int s = b[c][i];
                    for (int k = 0; k < bytes; k++) buffer[o++] = (byte)(s >> (8 * k));
                }
            md5.AppendData(buffer, 0, size);
        });
        Return(block);
        return md5.GetHashAndReset().AsSpan().SequenceEqual(Md5);
    }

    private delegate void BlockHandler(int[][] block, long at, int count);

    /// <summary>
    /// Decodes the frames in <paramref name="stretch"/>, the first holding sample <paramref name="at"/>, in
    /// order until <paramref name="until"/> or the stretch's end, handing each block on. Returns the sample
    /// reached: short of <paramref name="until"/> at the stream's end or a broken frame.
    /// </summary>
    private long Decode(Stretch stretch, long at, long until, int[][] block, BlockHandler handle)
    {
        var r = new BitReader(stretch.Data, stretch.Start, stretch.Start + stretch.Length);
        long lastAt = -1, lastSample = 0;
        bool whole = true;
        while (at < until && r.BytePos + 2 <= stretch.Start + stretch.Length)
        {
            long frameAt = stretch.At + (r.BytePos - stretch.Start);
            int n = DecodeFrame(ref r, block);
            if (n <= 0 || r.BytePos > stretch.Start + stretch.Length) { whole = false; break; }
            handle(block, at, n);
            (lastAt, lastSample) = (frameAt, at);
            at += n;
        }
        // The last frame and the one after it: where the next stretch of a track played in order starts.
        if (lastAt >= 0)
        {
            Know(lastSample, lastAt);
            if (whole && (TotalFrames == 0 || at < TotalFrames)) Know(at, stretch.At + (r.BytePos - stretch.Start));
        }
        return at;
    }

    private int[][] Blocks()
    {
        var block = new int[Math.Max(Channels, 2)][];
        for (int c = 0; c < block.Length; c++) block[c] = ArrayPool<int>.Shared.Rent(65536);
        return block;
    }

    private static void Return(int[][] block)
    {
        foreach (var b in block) ArrayPool<int>.Shared.Return(b);
    }

    /// <summary>Bytes of the stream from a position in the file: the parsed stream's own, or read into a pooled buffer.</summary>
    private readonly struct Stretch(byte[] data, int start, long at, int length, bool pooled) : IDisposable
    {
        public byte[] Data { get; } = data;
        /// <summary>Where in the file the stretch starts.</summary>
        public long At { get; } = at;
        /// <summary>Where in <see cref="Data"/> the stretch starts.</summary>
        public int Start { get; } = start;
        public int Length { get; } = length;
        public void Dispose() { if (pooled) ArrayPool<byte>.Shared.Return(Data); }
    }

    private Stretch Read(SafeFileHandle handle, long at, long length)
    {
        int size = (int)Math.Clamp(Math.Min(length, _length - at), 0, Array.MaxLength);
        if (_file != null) return new Stretch(_file, (int)at, at, size, false);
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(size, 1));
        int got = 0;
        while (got < size)
        {
            int read = RandomAccess.Read(handle, buffer.AsSpan(got, size - got), at + got);
            if (read <= 0) break;
            got += read;
        }
        return new Stretch(buffer, 0, at, got, true);
    }

    /// <summary>
    /// The frame holding <paramref name="sample"/>, or one shortly before it (within <see cref="Window"/> of
    /// its bytes): from the frames met before when one of them holds it, else by halving the frames' bytes
    /// between the nearest met on either side. <c>End</c> is a position past the frame holding the sample before.
    /// </summary>
    private (long At, long Sample, long End) Locate(SafeFileHandle handle, long sample)
    {
        long lo = _framesAt, loSample = 0, hi = _length;
        lock (_known)
        {
            var keys = _known.Keys;
            int a = 0, b = keys.Count; // the first known past the sample
            while (a < b)
            {
                int m = (a + b) / 2;
                if (keys[m] <= sample) a = m + 1;
                else b = m;
            }
            if (a > 0) (lo, loSample) = (_known.Values[a - 1], keys[a - 1]);
            if (a < keys.Count) hi = _known.Values[a];
        }
        if (_fixedBlocks && sample - loSample < _blockSize && lo > _framesAt || sample == 0) return (lo, loSample, lo + Window);
        while (hi - lo > Window)
        {
            long mid = lo + (hi - lo) / 2;
            if (FirstFrame(handle, mid, hi) is { } f && f.Sample <= sample) (lo, loSample) = f;
            else hi = mid;
        }
        return (lo, loSample, hi + 2 * Window);
    }

    private void Know(long sample, long at)
    {
        lock (_known)
        {
            if (_known.Count >= 4096) _known.Clear();
            _known[sample] = at;
        }
    }

    /// <summary>The first whole, sound frame starting at or after <paramref name="from"/> and before <paramref name="before"/>: its position and first sample.</summary>
    private (long At, long Sample)? FirstFrame(SafeFileHandle handle, long from, long before)
    {
        using var stretch = Read(handle, from, 2 * Window);
        var d = stretch.Data;
        int end = stretch.Start + stretch.Length, last = stretch.Start + (int)Math.Min(stretch.Length, before - from);
        int[][] block = null;
        try
        {
            for (int i = stretch.Start; i < last - 1; i++)
            {
                if (d[i] != 0xFF || (d[i + 1] & 0xFE) != 0xF8 || !Header(d, i, end, out long sample)) continue;
                // The header's CRC-8 can pass by chance; a whole frame that decodes and matches its CRC-16 doesn't.
                block ??= Blocks();
                var r = new BitReader(d, i, end);
                if (DecodeFrame(ref r, block) <= 0 || r.BytePos > end) continue;
                int frameEnd = r.BytePos;
                if (Crc16(d.AsSpan(i, frameEnd - 2 - i)) != (d[frameEnd - 2] << 8 | d[frameEnd - 1])) continue;
                return (from + (i - stretch.Start), sample);
            }
            return null;
        }
        finally { if (block != null) Return(block); }
    }

    /// <summary>Whether a frame header starts at <paramref name="i"/> (by its fields and CRC-8), and the frame's first sample.</summary>
    private bool Header(byte[] d, int i, int end, out long sample)
    {
        sample = 0;
        if (i + 6 > end) return false;
        bool variable = (d[i + 1] & 1) != 0;
        int sizeCode = d[i + 2] >> 4, rateCode = d[i + 2] & 15, assignment = d[i + 3] >> 4, bitsCode = d[i + 3] >> 1 & 7;
        if (sizeCode == 0 || rateCode == 15 || assignment > 10 || bitsCode == 3 || (d[i + 3] & 1) != 0) return false;
        int p = i + 4;
        int lead = d[p++];
        // The frame or sample number, UTF-8 style: a lead byte saying how many continuation bytes follow.
        int extra = lead < 0x80 ? 0 : lead < 0xC0 ? -1 : lead < 0xE0 ? 1 : lead < 0xF0 ? 2 : lead < 0xF8 ? 3 : lead < 0xFC ? 4 : lead < 0xFE ? 5 : lead == 0xFE ? 6 : -1;
        if (extra < 0 || p + extra + 5 > end) return false;
        long number = lead & (0x7F >> (extra + (extra > 0 ? 1 : 0)));
        for (int k = 0; k < extra; k++)
        {
            int b = d[p++];
            if ((b & 0xC0) != 0x80) return false;
            number = number << 6 | (uint)(b & 0x3F);
        }
        if (sizeCode == 6) p += 1;
        else if (sizeCode == 7) p += 2;
        if (rateCode == 12) p += 1;
        else if (rateCode is 13 or 14) p += 2;
        if (p >= end || Crc8(d.AsSpan(i, p - i)) != d[p]) return false;
        sample = variable ? number : number * _blockSize;
        return TotalFrames == 0 || sample < TotalFrames;
    }

    private static byte Crc8(ReadOnlySpan<byte> data)
    {
        int crc = 0;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 0x80) != 0 ? (crc << 1 ^ 0x07) & 0xFF : crc << 1 & 0xFF;
        }
        return (byte)crc;
    }

    private static int Crc16(ReadOnlySpan<byte> data)
    {
        int crc = 0;
        foreach (byte b in data)
        {
            crc ^= b << 8;
            for (int k = 0; k < 8; k++) crc = (crc & 0x8000) != 0 ? (crc << 1 ^ 0x8005) & 0xFFFF : crc << 1 & 0xFFFF;
        }
        return crc;
    }

    /// <summary>One frame into <paramref name="block"/>; returns its block size, or 0 at the end or on a broken frame.</summary>
    private int DecodeFrame(ref BitReader r, int[][] block)
    {
        if (r.Bits(14) != 0x3FFE) return 0;
        r.Bits(2); // reserved, blocking strategy
        int sizeCode = r.Bits(4), rateCode = r.Bits(4), assignment = r.Bits(4), bitsCode = r.Bits(3);
        r.Bits(1);
        // The frame or sample number, UTF-8 style: a lead byte saying how many continuation bytes follow.
        int lead = r.Bits(8);
        for (int extra = BitOperations.LeadingZeroCount((uint)(~lead & 0xFF) << 24); extra > 1; extra--) r.Bits(8);
        int size = sizeCode switch
        {
            1 => 192,
            >= 2 and <= 5 => 576 << (sizeCode - 2),
            6 => r.Bits(8) + 1,
            7 => r.Bits(16) + 1,
            >= 8 => 256 << (sizeCode - 8),
            _ => 0,
        };
        if (rateCode == 12) r.Bits(8);
        else if (rateCode is 13 or 14) r.Bits(16);
        r.Bits(8); // CRC-8
        int bits = bitsCode switch { 1 => 8, 2 => 12, 4 => 16, 5 => 20, 6 => 24, 7 => 32, _ => BitsPerSample };
        if (size <= 0 || size > 65536) return 0;

        int channels = assignment < 8 ? assignment + 1 : 2;
        for (int c = 0; c < channels; c++)
        {
            // The side channel carries one bit more.
            bool side = (assignment == 8 && c == 1) || (assignment == 9 && c == 0) || (assignment == 10 && c == 1);
            if (!DecodeSubframe(ref r, block[c], size, bits + (side ? 1 : 0))) return 0;
        }
        var (a, b) = (block[0], block[1]);
        switch (assignment)
        {
            case 8: for (int i = 0; i < size; i++) b[i] = a[i] - b[i]; break;
            case 9: for (int i = 0; i < size; i++) a[i] += b[i]; break;
            case 10:
                for (int i = 0; i < size; i++)
                {
                    int mid = a[i] << 1 | (b[i] & 1), sideS = b[i];
                    a[i] = (mid + sideS) >> 1;
                    b[i] = (mid - sideS) >> 1;
                }
                break;
        }
        r.AlignToByte();
        r.Bits(16); // CRC-16
        return size;
    }

    private static bool DecodeSubframe(ref BitReader r, int[] s, int size, int bits)
    {
        if (r.Bits(1) != 0) return false;
        int type = r.Bits(6);
        int wasted = 0;
        if (r.Bits(1) == 1) wasted = r.Unary() + 1;
        bits -= wasted;

        if (type == 0)
        {
            int v = r.Signed(bits);
            Array.Fill(s, v, 0, size);
        }
        else if (type == 1)
        {
            for (int i = 0; i < size; i++) s[i] = r.Signed(bits);
        }
        else if (type is >= 8 and <= 12)
        {
            int order = type - 8;
            if (order > size) return false;
            for (int i = 0; i < order; i++) s[i] = r.Signed(bits);
            if (!Residual(ref r, s, size, order)) return false;
            for (int i = order; i < size; i++)
                s[i] += order switch
                {
                    1 => s[i - 1],
                    2 => 2 * s[i - 1] - s[i - 2],
                    3 => 3 * s[i - 1] - 3 * s[i - 2] + s[i - 3],
                    4 => 4 * s[i - 1] - 6 * s[i - 2] + 4 * s[i - 3] - s[i - 4],
                    _ => 0,
                };
        }
        else if (type >= 32)
        {
            int order = type - 31;
            if (order > size) return false;
            for (int i = 0; i < order; i++) s[i] = r.Signed(bits);
            int precision = r.Bits(4) + 1;
            if (precision == 16) return false;
            int shift = r.Signed(5);
            Span<int> coefs = stackalloc int[32];
            for (int i = 0; i < order; i++) coefs[i] = r.Signed(precision);
            if (!Residual(ref r, s, size, order)) return false;
            for (int i = order; i < size; i++)
            {
                long sum = 0;
                for (int k = 0; k < order; k++) sum += (long)coefs[k] * s[i - 1 - k];
                s[i] += (int)(sum >> shift);
            }
        }
        else return false;

        if (wasted > 0)
            for (int i = 0; i < size; i++) s[i] <<= wasted;
        return true;
    }

    /// <summary>The Rice-coded residuals after the warm-up samples, in 2^order partitions.</summary>
    private static bool Residual(ref BitReader r, int[] s, int size, int predictorOrder)
    {
        int method = r.Bits(2);
        if (method > 1) return false;
        int paramBits = method == 0 ? 4 : 5, escape = method == 0 ? 15 : 31;
        int partitionOrder = r.Bits(4);
        int partitions = 1 << partitionOrder;
        int per = size >> partitionOrder;
        int i = predictorOrder;
        for (int p = 0; p < partitions; p++)
        {
            int end = (p + 1) * per;
            if (end < i) return false;
            int k = r.Bits(paramBits);
            if (k == escape)
            {
                int raw = r.Bits(5);
                for (; i < end; i++) s[i] = raw == 0 ? 0 : r.Signed(raw);
            }
            else
                for (; i < end; i++)
                {
                    uint u = (uint)r.Unary() << k | (uint)(k == 0 ? 0 : r.Bits(k));
                    s[i] = (int)(u >> 1) ^ -(int)(u & 1);
                }
        }
        return true;
    }

    /// <summary>Reads big-endian bit fields, most significant bit first, through a 64-bit window; past <c>end</c> it reads zeros.</summary>
    private struct BitReader(byte[] data, int pos, int end)
    {
        private ulong _window;
        private int _have;
        private int _pos = pos;

        public readonly int BytePos => _pos - _have / 8;

        private void Fill()
        {
            while (_have <= 56)
            {
                ulong b = _pos < end ? data[_pos] : 0UL;
                _pos++;
                _window |= b << (56 - _have);
                _have += 8;
            }
        }

        public int Bits(int n)
        {
            if (n == 0) return 0;
            if (_have < n) Fill();
            int v = (int)(_window >> (64 - n));
            _window <<= n;
            _have -= n;
            return v;
        }

        public int Signed(int n)
        {
            if (n == 0) return 0;
            int v = Bits(n);
            return v << (32 - n) >> (32 - n);
        }

        /// <summary>Zero bits up to a one, which is used up too; the count of zeros.</summary>
        public int Unary()
        {
            int count = 0;
            while (true)
            {
                if (_have == 0 || _window == 0)
                {
                    count += _have;
                    _window = 0;
                    _have = 0;
                    Fill();
                    if (_pos > end + 8) return count;
                    continue;
                }
                int z = BitOperations.LeadingZeroCount(_window);
                if (z >= _have)
                {
                    count += _have;
                    _window = 0;
                    _have = 0;
                    continue;
                }
                _window = z == 63 ? 0 : _window << (z + 1);
                _have -= z + 1;
                return count + z;
            }
        }

        public void AlignToByte()
        {
            int drop = _have % 8;
            _window <<= drop;
            _have -= drop;
        }
    }
}
