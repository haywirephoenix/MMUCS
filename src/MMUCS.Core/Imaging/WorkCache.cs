using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MMUCS.Core.Imaging;

/// <summary>
/// Files kept between runs so slow work isn't done twice: a neural upscaler's pictures, traced cels. Each is named by a
/// hash of everything it was made from (<see cref="Hasher"/>), so a change to any of it makes a new one and nothing is
/// ever stale; they live in the system's temp folder (<see cref="Root"/>), and those unused for a fortnight are deleted.
/// </summary>
public static class WorkCache
{
    /// <summary>The cache's folder (null: nothing is kept). %TEMP%/MMUCS/cache by default.</summary>
    public static string Root { get; set; } = Path.Combine(Path.GetTempPath(), "MMUCS", "cache");

    /// <summary>How long a file nobody reads is kept.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);

    private static bool _pruned;

    /// <summary>Hashes what a piece of work was made from, in order, into a file name.</summary>
    public sealed class Hasher : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public Hasher Add(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? "\0null");
            Add(bytes.Length);
            _hash.AppendData(bytes);
            return this;
        }

        public Hasher Add(long v)
        {
            Span<byte> b = stackalloc byte[8];
            BitConverter.TryWriteBytes(b, v);
            _hash.AppendData(b);
            return this;
        }

        public Hasher Add(ReadOnlySpan<byte> bytes)
        {
            Add(bytes.Length);
            _hash.AppendData(bytes);
            return this;
        }

        public Hasher Add(uint[] values) => Add(MemoryMarshal.AsBytes(values.AsSpan()));

        /// <summary>The hash, as 32 hex digits (128 bits is plenty for a cache).</summary>
        public string Finish() => Convert.ToHexString(_hash.GetHashAndReset(), 0, 16).ToLowerInvariant();

        public void Dispose() => _hash.Dispose();
    }

    /// <summary>Where the <paramref name="kind"/> of work named <paramref name="key"/> is kept (its folder made), or null when nothing is kept.</summary>
    public static string PathOf(string kind, string key, string extension)
    {
        if (Root == null) return null;
        Prune();
        string dir = Path.Combine(Root, kind, key[..2]);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, key + extension);
    }

    /// <summary>The file kept for this work, when there is one (marked as used, so it's kept on).</summary>
    public static string Find(string kind, string key, string extension)
    {
        if (Root == null) return null;
        string file = Path.Combine(Root, kind, key[..2], key + extension);
        if (!File.Exists(file)) return null;
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return file;
    }

    /// <summary>Keeps a file for this work: written beside it, then moved into place, so a reader never sees half of one.</summary>
    public static void Save(string kind, string key, string extension, Action<Stream> write)
    {
        string file = PathOf(kind, key, extension);
        if (file == null) return;
        string part = file + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        try
        {
            using (var stream = File.Create(part)) write(stream);
            File.Move(part, file, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { }
        }
    }

    /// <summary>How many bytes are kept.</summary>
    public static long Size()
    {
        if (Root == null || !Directory.Exists(Root)) return 0;
        try { return new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (IOException) { return 0; }
    }

    /// <summary>Deletes everything kept.</summary>
    public static void Clear()
    {
        if (Root == null || !Directory.Exists(Root)) return;
        foreach (var dir in Directory.EnumerateDirectories(Root))
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Once a run: deletes what hasn't been used in <see cref="KeepFor"/>.</summary>
    private static void Prune()
    {
        if (_pruned) return;
        _pruned = true;
        if (!Directory.Exists(Root)) return;
        var before = DateTime.UtcNow - KeepFor;
        try
        {
            foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.LastWriteTimeUtc < before) try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
