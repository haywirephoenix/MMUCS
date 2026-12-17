using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Audio;

/// <summary>
/// <c>mprobe bun FILE… [--compare OTHER…] [--lines N]</c>: the entries of Digital iMUSE bundles (voxdisk, musdisk), and
/// with <c>--compare</c> how another set (another language's release) differs: entries only in one, and those in both whose
/// bytes differ. Each side's files are read as one set (a line on either disc). Needs no game.
/// </summary>
internal static class BunCommand
{
    public static int Run(List<string> a, int lines)
    {
        int split = a.IndexOf("--compare");
        var ours = (split < 0 ? a.Skip(1) : a.Skip(1).Take(split - 1)).ToList();
        var theirs = split < 0 ? [] : a.Skip(split + 1).ToList();
        if (ours.Count == 0 || (split >= 0 && theirs.Count == 0)) throw new UsageException("bun FILE… [--compare OTHER…] [--lines N]");
        var mine = Entries(ours);
        if (split < 0) return 0;
        var other = Entries(theirs);

        var onlyMine = mine.Keys.Except(other.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var onlyOther = other.Keys.Except(mine.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        int same = 0, differ = 0;
        foreach (var name in mine.Keys.Intersect(other.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var (fa, ea) = mine[name];
            var (fb, eb) = other[name];
            if (ea.Size == eb.Size && Read(fa, ea).AsSpan().SequenceEqual(Read(fb, eb))) same++;
            else differ++;
        }
        Console.WriteLine($"in both: {same + differ} ({same} the same, {differ} differ)");
        List(onlyMine, "only in the first", lines);
        List(onlyOther, "only in the second", lines);
        return 0;
    }

    private static Dictionary<string, (string File, BundleEntry Entry)> Entries(List<string> files)
    {
        var map = new Dictionary<string, (string, BundleEntry)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!File.Exists(file)) throw new UsageException($"{file} not found");
            using var bundle = Bundle.Open(file);
            Console.WriteLine($"{file}: {bundle.Entries.Count} entries, {bundle.Entries.Sum(e => (long)e.Size):N0} bytes");
            foreach (var e in bundle.Entries) map.TryAdd(e.Name, (file, e));
        }
        return map;
    }

    private static byte[] Read(string file, BundleEntry entry)
    {
        using var bundle = Bundle.Open(file);
        return bundle.Read(entry);
    }

    private static void List(List<string> names, string what, int lines)
    {
        Console.WriteLine($"{what}: {names.Count}");
        foreach (var n in names.Take(lines)) Console.WriteLine($"  {n}");
        if (names.Count > lines) Console.WriteLine($"  … {names.Count - lines} more (--lines N)");
    }
}
