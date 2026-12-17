using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using MMUCS.Core;
using MMUCS.Core.Audio;
using MMUCS.Core.Smush;
using Xunit;
using static MMUCS.Desktop.Tests.SmushSoundOnlyTests;

namespace MMUCS.Desktop.Tests;

/// <summary>A language's files packed into one (<see cref="LanguagePack"/>), read as its folder would be.</summary>
public class LanguagePackTests : IDisposable
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-pack-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string Write(string path, byte[] bytes)
    {
        string file = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllBytes(file, bytes);
        return file;
    }

    [Fact]
    public void A_pack_holds_a_folders_text_and_voice_and_its_videos_sound()
    {
        string game = Write("comi.la0", []);
        Write("_languages/Spanish/resource/language.tab", Encoding.Latin1.GetBytes("GDBL303\t¡Fue una batalla!\r\n"));
        Write("_languages/Spanish/resource/voxdisk1.bun", Bundle("HELLO.IMX", [1, 2, 3, 4, 5]));
        Write("_languages/Spanish/resource/musdisk1.bun", Bundle("SONG.IMX", [9]));
        Write("_languages/Spanish/resource/readme.txt", [1]);
        byte[] video = Video();
        Write("_languages/Spanish/resource/OPENING.SAN", video);

        var files = LanguagePack.Gather(Path.Combine(_dir, "_languages/Spanish"));
        Assert.Equal(["language.tab", "OPENING.SAN", "voxdisk1.bun"], files.Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase));
        string pack = Path.Combine(_dir, "_languages/Spanish.mpak");
        var packed = LanguagePack.Write(pack, files);
        Assert.True(packed.Single(p => p.Name == "OPENING.SAN").Length < video.Length);

        // The folder comes first; without it the pack is read in its place.
        Assert.False(GameLanguages.Find(game)[1].TextFile.IsPacked);
        Directory.Delete(Path.Combine(_dir, "_languages/Spanish"), recursive: true);
        var spanish = GameLanguages.Find(game)[1];
        Assert.Equal(("Spanish", 5, pack), (spanish.Name, spanish.Number, spanish.Folder));
        Assert.True(spanish.TextFile.IsPacked);
        Assert.Equal("¡Fue una batalla!", Encoding.Latin1.GetString(GameLanguages.ReadTable(spanish.TextFile)["GDBL303"]));
        using (var bundle = MMUCS.Core.Audio.Bundle.Open(spanish.VoiceFiles.Single()))
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, bundle.Read(bundle.Entries.Single(e => e.Name == "HELLO.IMX")));
        var sound = SmushVideo.Load(spanish.Video("opening.san"));
        Assert.True(SmushSoundOnly.IsSoundOnly(sound));
        Assert.Equal(SmushAudio.Decode(SmushVideo.FromBytes("OPENING.SAN", video)).Pcm, SmushAudio.Decode(sound).Pcm);

        // Packing a pack again keeps it as it is.
        string again = Path.Combine(_dir, "again.mpak");
        LanguagePack.Write(again, LanguagePack.Gather(pack));
        Assert.Equal(File.ReadAllBytes(pack), File.ReadAllBytes(again));
    }

    [Fact]
    public void A_file_that_isnt_a_pack_is_left_out_with_a_warning()
    {
        string game = Write("comi.la0", []);
        Write("_languages/German.mpak", Encoding.ASCII.GetBytes("not a pack"));
        Assert.Single(GameLanguages.Find(game));
    }

    [Fact]
    public void Each_language_folder_beside_the_game_reads_the_same_packed()
    {
        if (Game == null || GameLanguages.Folder(Game) is not { } folder || !Directory.Exists(folder)) return;
        foreach (var language in GameLanguages.Find(Game).Where(l => !l.IsOwn && Directory.Exists(l.Folder)))
        {
            string pack = Path.Combine(_dir, language.Name + LanguagePack.Extension);
            Directory.CreateDirectory(_dir);
            LanguagePack.Write(pack, LanguagePack.Gather(language.Folder));
            var files = LanguagePack.Open(pack);
            if (language.TextFile is { } text)
                Assert.Equal(GameLanguages.ReadTable(text).Count, GameLanguages.ReadTable(files.Single(f => f.Name == text.Name)).Count);
            foreach (var bun in language.VoiceFiles)
            {
                using var loose = MMUCS.Core.Audio.Bundle.Open(bun);
                using var packed = MMUCS.Core.Audio.Bundle.Open(files.Single(f => f.Name == bun.Name));
                Assert.Equal(loose.Entries, packed.Entries);
                foreach (var e in loose.Entries.Where((_, i) => i % 97 == 0)) Assert.Equal(loose.Read(e), packed.Read(e));
            }
            foreach (var san in language.VideoFiles)
                Assert.Equal(SmushAudio.Decode(SmushVideo.Load(san)).Pcm, SmushAudio.Decode(SmushVideo.Load(files.Single(f => f.Name == san.Name))).Pcm);
            File.Delete(pack);
        }
    }

    /// <summary>An LB83 bundle of one entry.</summary>
    private static byte[] Bundle(string name, byte[] data)
    {
        var b = new byte[12 + data.Length + 20];
        BinaryPrimitives.WriteUInt32BigEndian(b, 0x4C423833);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), (uint)(12 + data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), 1);
        data.CopyTo(b, 12);
        var e = b.AsSpan(12 + data.Length);
        Encoding.ASCII.GetBytes(Path.GetFileNameWithoutExtension(name)).CopyTo(e);
        Encoding.ASCII.GetBytes(Path.GetExtension(name)[1..]).CopyTo(e[8..]);
        BinaryPrimitives.WriteUInt32BigEndian(e[12..], 12);
        BinaryPrimitives.WriteUInt32BigEndian(e[16..], (uint)data.Length);
        return b;
    }

    /// <summary>A two-frame video with a picture and a packet of sound.</summary>
    private static byte[] Video()
    {
        var packet = new byte[2 + 1 + 2048];
        BinaryPrimitives.WriteUInt16BigEndian(packet, 1 + 2048);
        for (int i = 3; i < packet.Length; i++) packet[i] = (byte)(i % 0x7F);
        return Chunk("ANIM", Chunk("AHDR", new byte[6 + SmushHeader.PaletteSize]),
            Chunk("FRME", Chunk("FOBJ", new byte[FrameObject.HeaderSize + 100]), Chunk("IACT", Iact(packet))),
            Chunk("FRME", Chunk("FOBJ", new byte[FrameObject.HeaderSize + 100])));
    }
}
