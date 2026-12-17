using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using MMUCS.Core.Smush;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>A video's sound alone (<see cref="SmushSoundOnly"/>), as another language's cutscenes ship.</summary>
public class SmushSoundOnlyTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    [Fact]
    public void A_sound_only_copy_keeps_every_frame_and_the_same_sound_without_pictures()
    {
        // One packet of sound cut across two frames' IACT chunks; the first frame has an odd-sized picture before it.
        var packet = new byte[2 + 1 + 2048];
        BinaryPrimitives.WriteUInt16BigEndian(packet, 1 + 2048);
        packet[2] = 0x21;
        for (int i = 3; i < packet.Length; i++) packet[i] = (byte)(i * 7 == 0x80 ? 1 : i * 7);
        byte[] first = Iact(packet.AsSpan(0, 1000)), second = Iact(packet.AsSpan(1000));
        byte[] file = Chunk("ANIM", Chunk("AHDR", new byte[6 + SmushHeader.PaletteSize]),
            Chunk("FRME", Chunk("FOBJ", new byte[FrameObject.HeaderSize + 1]), Chunk("IACT", first)),
            Chunk("FRME", Chunk("IACT", second)), Chunk("FRME", Chunk("FOBJ", new byte[FrameObject.HeaderSize])));
        var video = Load(file);
        Assert.False(SmushSoundOnly.IsSoundOnly(video));

        var copy = Load(SmushSoundOnly.Write(video));
        Assert.True(SmushSoundOnly.IsSoundOnly(copy));
        Assert.Equal(3, copy.Frames.Count);
        Assert.DoesNotContain(copy.Frames.SelectMany(f => f.Children(copy.Data)), c => c.Tag == SmushTag.FOBJ);
        var sound = SmushAudio.Decode(copy);
        Assert.Equal(1, sound.Packets);
        Assert.Equal(SmushAudio.Decode(video).Pcm, sound.Pcm);
    }

    [Fact]
    public void Every_cutscene_sound_only_has_its_frames_and_sound()
    {
        if (Game == null) return;
        foreach (var file in SmushVideo.FindAll(Game))
        {
            var video = SmushVideo.Load(file);
            var copy = Load(SmushSoundOnly.Write(video));
            Assert.Equal(video.Frames.Count, copy.Frames.Count);
            Assert.True(SmushSoundOnly.IsSoundOnly(copy));
            Assert.Equal(SmushAudio.Decode(video).Pcm, SmushAudio.Decode(copy).Pcm);
        }
    }

    private static SmushVideo Load(byte[] bytes)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mmucs-{Guid.NewGuid():N}.san");
        try
        {
            File.WriteAllBytes(path, bytes);
            return SmushVideo.Load(path);
        }
        finally { File.Delete(path); }
    }

    /// <summary>An audio IACT: code 8, flags 46, then 14 more header bytes, then the payload.</summary>
    internal static byte[] Iact(ReadOnlySpan<byte> payload)
    {
        var c = new byte[18 + payload.Length];
        c[0] = 8;
        c[2] = 46;
        payload.CopyTo(c.AsSpan(18));
        return c;
    }

    internal static byte[] Chunk(string tag, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var c = new byte[8 + body.Length + (body.Length & 1)];
        for (int i = 0; i < 4; i++) c[i] = (byte)tag[i];
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(4), (uint)body.Length);
        body.CopyTo(c, 8);
        return c;
    }
}
