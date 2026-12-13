using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core.Media;

namespace MMUCS.Core.Audio;

/// <summary>
/// A track's 16-bit samples decoded from a stretch of a FLAC file as they're played, rather than all of it up
/// front (a music mod's track: minutes long, so tens of MB, and a cue only plays part of it before the next).
/// Decoding goes a chunk at a time: reading a chunk starts the next few on workers, and coming up to a jump
/// starts its destination's, so playing in order and looping never waits. A chunk not there yet when it's
/// read (after a seek) is waited for, or decoded there. Chunks of every track share one pool: the ones
/// read longest ago make room.
/// </summary>
public sealed class StreamedSamples
{
    /// <summary>Sample frames in a chunk: 0.74 s at 44.1 kHz, 128 KB of 16-bit stereo.</summary>
    public const int ChunkFrames = 1 << 15;
    /// <summary>Chunks decoded ahead of the one being read: about 2 s.</summary>
    private const int Ahead = 3;
    /// <summary>Chunks kept across all tracks (16 MB of stereo): a few tracks' worth of playing, crossfades and loops.</summary>
    private const int PoolChunks = 128;

    private readonly Flac _flac;
    private readonly long _first;
    private readonly int _bytesPerFrame;
    private readonly (long From, long To)[] _jumps;
    private readonly Dictionary<long, Chunk> _chunks = [];

    /// <summary>The stretch's length in sample frames.</summary>
    public long Frames { get; }
    public int Channels { get; }

    private sealed class Chunk(StreamedSamples owner, long index)
    {
        public readonly StreamedSamples Owner = owner;
        public readonly long Index = index;
        public byte[] Data;
        public Task Decoded;
        public long Used;
    }

    private static readonly List<Chunk> Pool = [];
    private static long _clock;

    /// <param name="jumps">Where the track jumps from and to, in sample frames from the stretch's start.</param>
    public StreamedSamples(Flac flac, long first, long frames, IEnumerable<(long From, long To)> jumps = null)
    {
        (_flac, _first, Frames, Channels) = (flac, first, frames, flac.Channels);
        _bytesPerFrame = Channels * 2;
        _jumps = jumps == null ? [] : [.. jumps];
    }

    /// <summary>Decodes the chunk holding <paramref name="frame"/> here and now, and starts the ones after it.</summary>
    public void Warm(long frame)
    {
        if (frame < 0 || frame >= Frames) return;
        Wait(Want(frame / ChunkFrames, now: true));
        Prefetch(frame);
    }

    /// <summary>Starts decoding the chunks from the one holding <paramref name="frame"/> on, and any a jump coming up goes to.</summary>
    public void Prefetch(long frame)
    {
        if (frame < 0 || frame >= Frames) return;
        long index = frame / ChunkFrames;
        for (long k = index; k <= index + Ahead && k * ChunkFrames < Frames; k++) Want(k, now: false);
        long soon = (index + Ahead + 1) * ChunkFrames;
        foreach (var (from, to) in _jumps)
            if (from >= frame && from < soon && to >= 0 && to < Frames)
                for (long k = to / ChunkFrames; k <= to / ChunkFrames + 1 && k * ChunkFrames < Frames; k++) Want(k, now: false);
    }

    /// <summary>
    /// <paramref name="frames"/> sample frames from <paramref name="frame"/> as floats (interleaved), silence past the end.
    /// </summary>
    public void Read(long frame, Span<float> output, int frames)
    {
        int written = 0;
        long at = frame;
        while (written < frames)
        {
            int n = (int)Math.Min(frames - written, Math.Min(ChunkFrames - at % ChunkFrames, Frames - at));
            if (at < 0 || n <= 0)
            {
                output[(written * Channels)..(frames * Channels)].Clear();
                break;
            }
            var dst = output.Slice(written * Channels, n * Channels);
            while (!Copy(at, dst, n)) Wait(Want(at / ChunkFrames, now: true));
            at += n;
            written += n;
        }
        Prefetch(at);
    }

    /// <summary>The chunk's samples into <paramref name="dst"/> when it's decoded; false when it isn't yet (or was let go).</summary>
    private bool Copy(long at, Span<float> dst, int frames)
    {
        lock (_chunks)
        {
            if (!_chunks.TryGetValue(at / ChunkFrames, out var chunk) || !chunk.Decoded.IsCompleted) return false;
            chunk.Used = Interlocked.Increment(ref _clock);
            Pcm.ToFloat(chunk.Data, 16, at % ChunkFrames * _bytesPerFrame, dst, frames * Channels);
            return true;
        }
    }

    private static void Wait(Chunk chunk) => chunk?.Decoded.Wait();

    /// <summary>The chunk, its decoding started if it wasn't: on a worker, or (<paramref name="now"/>) here.</summary>
    private Chunk Want(long index, bool now)
    {
        Chunk chunk;
        lock (_chunks)
        {
            if (_chunks.TryGetValue(index, out var had))
            {
                had.Used = Interlocked.Increment(ref _clock);
                return had;
            }
            chunk = new Chunk(this, index) { Data = ArrayPool<byte>.Shared.Rent(ChunkFrames * _bytesPerFrame), Used = Interlocked.Increment(ref _clock) };
            chunk.Decoded = new Task(() => Decode(chunk));
            _chunks[index] = chunk;
        }
        if (now) chunk.Decoded.RunSynchronously();
        else chunk.Decoded.Start();
        MakeRoom(chunk);
        return chunk;
    }

    private void Decode(Chunk chunk)
    {
        long from = chunk.Index * ChunkFrames, count = Math.Min(ChunkFrames, Frames - from);
        long got = 0;
        try { got = _flac.Decode16(_first + from, count, chunk.Data); }
        catch (Exception) { } // a file gone or broken plays as silence
        chunk.Data.AsSpan((int)(got * _bytesPerFrame)).Clear();
    }

    /// <summary>Adds the chunk to the pool, letting go of the ones read longest ago (decoded ones only) past its size.</summary>
    private static void MakeRoom(Chunk added)
    {
        var gone = new List<Chunk>();
        lock (Pool)
        {
            Pool.Add(added);
            while (Pool.Count > PoolChunks)
            {
                int oldest = -1;
                for (int i = 0; i < Pool.Count; i++)
                    if (Pool[i] != added && Pool[i].Decoded.IsCompleted && (oldest < 0 || Pool[i].Used < Pool[oldest].Used)) oldest = i;
                if (oldest < 0) break;
                gone.Add(Pool[oldest]);
                Pool.RemoveAt(oldest);
            }
        }
        foreach (var chunk in gone)
            lock (chunk.Owner._chunks)
                if (chunk.Owner._chunks.Remove(chunk.Index)) ArrayPool<byte>.Shared.Return(chunk.Data);
    }
}
