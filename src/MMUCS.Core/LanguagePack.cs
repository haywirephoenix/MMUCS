using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32.SafeHandles;
using MMUCS.Core.Smush;

namespace MMUCS.Core;

/// <summary>
/// One of a language's files: a file of its own (<see cref="IsPacked"/> false: all of <see cref="Path"/>), or a stretch of a
/// <see cref="LanguagePack"/>. <see cref="Name"/> is its file name either way (OPENING.SAN, voxdisk1.bun, language.tab).
/// </summary>
public sealed record LanguageFile(string Path, string Name, long Offset, long Length, bool IsPacked)
{
    /// <summary>A file of its own.</summary>
    public static LanguageFile Loose(string path) =>
        new(path, System.IO.Path.GetFileName(path), 0, new FileInfo(path).Length, false);

    /// <summary>Opens the file on disk that holds it, to read it at <see cref="Offset"/> on.</summary>
    public SafeFileHandle OpenHandle() =>
        File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);

    /// <summary>All its bytes.</summary>
    public byte[] ReadAllBytes()
    {
        if (!IsPacked) return File.ReadAllBytes(Path);
        using var handle = OpenHandle();
        var data = new byte[Length];
        int read = 0;
        while (read < data.Length)
        {
            int n = RandomAccess.Read(handle, data.AsSpan(read), Offset + read);
            if (n <= 0) throw new EndOfStreamException($"{this}: the pack ends {data.Length - read:N0} bytes early");
            read += n;
        }
        return data;
    }

    /// <summary>Its bytes as a stream, for copying them on.</summary>
    public Stream OpenRead()
    {
        var file = File.OpenRead(Path);
        return IsPacked ? new Window(file, Offset, Length) : file;
    }

    public override string ToString() => IsPacked ? $"{Path} ▸ {Name}" : Path;

    /// <summary>A read-only stretch of a stream.</summary>
    private sealed class Window(Stream inner, long start, long length) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, length); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = (int)Math.Min(buffer.Length, length - _pos);
            if (n <= 0) return 0;
            inner.Position = start + _pos;
            n = inner.Read(buffer[..n]);
            _pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => length + offset };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// A language's files in one file, "_languages/&lt;Language&gt;.mpak" (<see cref="GameLanguages"/> reads it as it reads a
/// folder of them): its language.tab, voice bundles and videos, each stored as it is (the bundles and the videos' sound are
/// compressed already), so each is read in place. The videos are packed as their sound alone (<see cref="SmushSoundOnly"/>):
/// the game takes only the sound from them.
/// <code>
/// "MMUCS-LANG"  magic, 10 bytes
/// u16           version (1)
/// i32           file count
/// per file:     u16 name length, the name (UTF-8), i64 offset, i64 length (little-endian)
/// then          the files, one after another
/// </code>
/// </summary>
public static class LanguagePack
{
    /// <summary>A pack's extension.</summary>
    public const string Extension = ".mpak";

    private const string Magic = "MMUCS-LANG";
    private const int Version = 1;

    /// <summary>The files in a pack, in the order they were packed.</summary>
    public static List<LanguageFile> Open(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file, Encoding.UTF8);
        if (Encoding.ASCII.GetString(reader.ReadBytes(Magic.Length)) != Magic)
            throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is not a language pack");
        int version = reader.ReadUInt16();
        if (version > Version) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is a version {version} pack; this reads up to {Version}");
        int count = reader.ReadInt32();
        if (count < 0 || count > 10_000) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)}: {count} files");
        var files = new List<LanguageFile>(count);
        for (int i = 0; i < count; i++)
        {
            string name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16()));
            long offset = reader.ReadInt64(), length = reader.ReadInt64();
            if (offset < 0 || length < 0 || offset + length > file.Length)
                throw new InvalidDataException($"{System.IO.Path.GetFileName(path)}: {name} runs past the end of the pack");
            files.Add(new LanguageFile(path, name, offset, length, true));
        }
        return files;
    }

    /// <summary>What a language is made of, from <paramref name="source"/>: a release of the game (its folder, or its resource
    /// folder), a language's folder, or a pack: its language.tab, voice bundles (not the music's) and videos.</summary>
    public static List<LanguageFile> Gather(string source)
    {
        var files = File.Exists(source) ? Open(source)
            : [.. GameLanguages.Files(source).Select(LanguageFile.Loose)];
        return [.. files.Where(f => Kind(f.Name) != null)];
    }

    /// <summary>What a file is to a language: "text", "voice", "video", or null for anything else.</summary>
    public static string Kind(string name)
    {
        string ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
        if (string.Equals(name, "language.tab", StringComparison.OrdinalIgnoreCase)) return "text";
        if (ext == ".bun" && !name.StartsWith("mus", StringComparison.OrdinalIgnoreCase)) return "voice";
        return ext == ".san" ? "video" : null;
    }

    /// <summary>One file packed: its name, its size in the pack and before (a video's before it went to its sound alone).</summary>
    public sealed record Packed(string Name, long Length, long Before);

    /// <summary>
    /// Packs <paramref name="files"/> into <paramref name="path"/>, each video as its sound alone (one that is already goes as it
    /// is). It's written beside it first, so a pack being read isn't cut short, nor a failed one left.
    /// </summary>
    public static List<Packed> Write(string path, IReadOnlyList<LanguageFile> files, Action<Packed> progress = null)
    {
        var names = files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (names.Count > 0) throw new ArgumentException($"more than one file named {string.Join(", ", names)}");
        string temp = path + ".partial";
        var packed = new List<Packed>();
        try
        {
            using (var output = File.Create(temp))
            using (var writer = new BinaryWriter(output, Encoding.UTF8))
            {
                writer.Write(Encoding.ASCII.GetBytes(Magic));
                writer.Write((ushort)Version);
                writer.Write(files.Count);
                long index = output.Position;
                foreach (var f in files) writer.Write(new byte[2 + Encoding.UTF8.GetByteCount(f.Name) + 16]); // filled in below
                var places = new List<(long Offset, long Length)>();
                foreach (var f in files)
                {
                    long start = output.Position;
                    if (Kind(f.Name) == "video")
                    {
                        var video = SmushVideo.FromBytes(f.ToString(), f.ReadAllBytes());
                        output.Write(SmushSoundOnly.IsSoundOnly(video) ? video.Data : SmushSoundOnly.Write(video));
                    }
                    else
                    {
                        using var input = f.OpenRead();
                        input.CopyTo(output, 1 << 20);
                    }
                    places.Add((start, output.Position - start));
                    var done = new Packed(f.Name, output.Position - start, f.Length);
                    packed.Add(done);
                    progress?.Invoke(done);
                }
                output.Position = index;
                for (int i = 0; i < files.Count; i++)
                {
                    byte[] name = Encoding.UTF8.GetBytes(files[i].Name);
                    writer.Write((ushort)name.Length);
                    writer.Write(name);
                    writer.Write(places[i].Offset);
                    writer.Write(places[i].Length);
                }
            }
            File.Move(temp, path, overwrite: true);
            return packed;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
