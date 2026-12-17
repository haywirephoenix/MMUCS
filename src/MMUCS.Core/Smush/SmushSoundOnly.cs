using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

namespace MMUCS.Core.Smush;

/// <summary>
/// A video's sound alone, as a SMUSH file: the AHDR and every FRME as they were, each frame keeping only its IACT
/// chunks. Another language's copy of a cutscene differs from the game's only in IACT, and the game takes only the
/// sound from it (<see cref="GameLanguages"/>), so a language needs no more than this: a quarter of the size, the
/// same frames, so it keeps in step with the game's pictures, and nothing re-encoded.
/// </summary>
public static class SmushSoundOnly
{
    /// <summary>The sound-only copy of <paramref name="video"/>.</summary>
    public static byte[] Write(SmushVideo video)
    {
        var data = video.Data;
        SmushChunk.TryRead(data, 0, data.Length, out var anim);
        using var output = new MemoryStream(data.Length / 3);
        output.Write(new byte[SmushChunk.HeaderSize]); // ANIM's header, filled in at the end
        foreach (var chunk in anim.Children(data))
        {
            if (chunk.Tag != SmushTag.FRME)
            {
                WriteChunk(output, chunk.Tag, chunk.Data(data));
                continue;
            }
            long frameStart = output.Position;
            output.Write(new byte[SmushChunk.HeaderSize]);
            foreach (var part in chunk.Children(data).Where(c => c.Tag == SmushTag.IACT))
                WriteChunk(output, part.Tag, part.Data(data));
            Header(output, frameStart, SmushTag.FRME);
        }
        Header(output, 0, SmushTag.ANIM);
        return output.ToArray();
    }

    /// <summary>Whether <paramref name="video"/> has sound and no pictures, as <see cref="Write"/> leaves it.</summary>
    public static bool IsSoundOnly(SmushVideo video)
    {
        bool sound = false;
        foreach (var frame in video.Frames)
            foreach (var chunk in frame.Children(video.Data))
            {
                if (chunk.Tag == SmushTag.FOBJ || chunk.Tag == SmushTag.ZFOB) return false;
                sound |= chunk.Tag == SmushTag.IACT;
            }
        return sound;
    }

    private static void WriteChunk(Stream output, uint tag, ReadOnlySpan<byte> body)
    {
        Span<byte> header = stackalloc byte[SmushChunk.HeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(header, tag);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)body.Length);
        output.Write(header);
        output.Write(body);
        if ((body.Length & 1) != 0) output.WriteByte(0);
    }

    /// <summary>Writes the header of the chunk started at <paramref name="start"/>, now that its length is known.</summary>
    private static void Header(MemoryStream output, long start, uint tag)
    {
        var buffer = output.GetBuffer().AsSpan((int)start, SmushChunk.HeaderSize);
        BinaryPrimitives.WriteUInt32BigEndian(buffer, tag);
        BinaryPrimitives.WriteUInt32BigEndian(buffer[4..], (uint)(output.Length - start - SmushChunk.HeaderSize));
    }
}
