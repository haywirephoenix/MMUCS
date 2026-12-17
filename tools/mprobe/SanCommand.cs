using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Smush;

/// <summary>
/// <c>mprobe san FILE [--compare OTHER] [--lines N]</c>: a SMUSH video's chunks (by tag: how many, how many bytes), and with
/// <c>--compare</c> what another copy of it (another language's release) does differently, frame by frame: per tag the
/// chunks that differ, and each differing TEXT line side by side. Needs no game.
/// <c>mprobe san FILE… --sound-only OUT</c> writes each video's sound alone (<see cref="SmushSoundOnly"/>) into the folder OUT,
/// under the same name, and checks the copy: the same frames, and the same sound decoded from it.
/// </summary>
internal static class SanCommand
{
    public static int Run(List<string> a, Func<List<string>, string, string> takeOption)
    {
        string other = takeOption(a, "--compare");
        string soundOnly = takeOption(a, "--sound-only");
        int lines = int.TryParse(takeOption(a, "--lines"), out int l) ? l : 40;
        if (a.Count < 2) throw new UsageException("san FILE [--compare OTHER] [--lines N] | san FILE… --sound-only OUT");
        if (soundOnly != null) return SoundOnly([.. a.Skip(1)], soundOnly);
        var video = Load(a[1]);
        Summary(video);
        if (other == null) return 0;
        var theirs = Load(other);
        Console.WriteLine();
        Summary(theirs);
        Console.WriteLine();
        Compare(video, theirs, lines);
        return 0;
    }

    private static int SoundOnly(List<string> files, string outDir)
    {
        Directory.CreateDirectory(outDir);
        long before = 0, after = 0;
        int failed = 0;
        foreach (string file in files)
        {
            var video = Load(file);
            string target = Path.Combine(outDir, Path.GetFileName(file));
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(file), StringComparison.Ordinal))
                throw new UsageException($"{file}: OUT is its own folder; give another");
            if (SmushSoundOnly.IsSoundOnly(video)) Console.WriteLine($"{Path.GetFileName(file)}: already sound only");
            byte[] bytes = SmushSoundOnly.Write(video);
            File.WriteAllBytes(target, bytes);
            var copy = SmushVideo.Load(target);
            var sound = SmushAudio.Decode(video);
            var copied = SmushAudio.Decode(copy);
            string problem = copy.Frames.Count != video.Frames.Count ? $"{copy.Frames.Count} frames, not {video.Frames.Count}"
                : !SmushSoundOnly.IsSoundOnly(copy) ? "has no sound"
                : sound == null || copied == null || !sound.Pcm.AsSpan().SequenceEqual(copied.Pcm) ? "its sound differs"
                : null;
            if (problem != null) failed++;
            before += video.Data.Length;
            after += bytes.Length;
            Console.WriteLine($"{Path.GetFileName(file)}: {video.Data.Length:N0} → {bytes.Length:N0} bytes, {copy.Frames.Count} frames, " +
                              $"{sound?.Duration.TotalSeconds ?? 0:0.0} s{(problem == null ? "" : $"; PROBLEM: {problem}")}");
        }
        Console.WriteLine($"{files.Count} files, {before:N0} → {after:N0} bytes ({(before == 0 ? 0 : 100.0 * after / before):0}%) → {outDir}" +
                          (failed > 0 ? $", {failed} with problems" : ""));
        return failed > 0 ? 1 : 0;
    }

    private static SmushVideo Load(string path) =>
        File.Exists(path) ? SmushVideo.Load(path) : throw new UsageException($"{path} not found");

    private static void Summary(SmushVideo v)
    {
        var h = v.Header;
        Console.WriteLine($"{v.Path}: {v.Width}×{v.Height}, {h.FrameCount} frames at {h.FrameRate} fps, sound {h.SampleRate} Hz, {v.Data.Length:N0} bytes");
        foreach (var g in v.Frames.SelectMany(f => f.Children(v.Data)).GroupBy(c => c.TagName).OrderBy(g => g.Key))
            Console.WriteLine($"  {g.Key}: {g.Count(),6} chunks, {g.Sum(c => (long)c.Data(v.Data).Length),12:N0} bytes");
    }

    private static void Compare(SmushVideo a, SmushVideo b, int maxLines)
    {
        if (a.Frames.Count != b.Frames.Count) Console.WriteLine($"frames: {a.Frames.Count} against {b.Frames.Count} (compared up to the fewer)");
        var differing = new SortedDictionary<string, (int Chunks, int Frames, int First)>();
        var texts = new List<string>();
        int framesDiffering = 0;
        for (int i = 0; i < Math.Min(a.Frames.Count, b.Frames.Count); i++)
        {
            var ca = a.Frames[i].Children(a.Data).ToList();
            var cb = b.Frames[i].Children(b.Data).ToList();
            bool any = false;
            foreach (string tag in ca.Concat(cb).Select(c => c.TagName).Distinct())
            {
                var xa = ca.Where(c => c.TagName == tag).ToList();
                var xb = cb.Where(c => c.TagName == tag).ToList();
                int n = Math.Max(xa.Count, xb.Count), diff = 0;
                for (int k = 0; k < n; k++)
                    if (k >= xa.Count || k >= xb.Count || !xa[k].Data(a.Data).SequenceEqual(xb[k].Data(b.Data))) diff++;
                if (diff == 0) continue;
                any = true;
                differing[tag] = differing.TryGetValue(tag, out var d) ? (d.Chunks + diff, d.Frames + 1, d.First) : (diff, 1, i);
                if (tag == "TEXT")
                    for (int k = 0; k < n; k++)
                    {
                        var ta = k < xa.Count ? SmushText.Parse(xa[k].Data(a.Data)) : null;
                        var tb = k < xb.Count ? SmushText.Parse(xb[k].Data(b.Data)) : null;
                        if (ta == tb) continue;
                        string line = $"  frame {i}: {Describe(ta)}\n  {new string(' ', 6 + i.ToString().Length)}→ {Describe(tb)}";
                        if (texts.Count == 0 || texts[^1] != line) texts.Add(line);
                    }
            }
            if (any) framesDiffering++;
        }
        Console.WriteLine($"frames that differ: {framesDiffering}");
        foreach (var (tag, d) in differing)
            Console.WriteLine($"  {tag}: {d.Chunks} chunks in {d.Frames} frames, from frame {d.First}");
        if (texts.Count == 0) return;
        Console.WriteLine($"TEXT lines that differ ({texts.Count}, a line repeated on following frames once):");
        foreach (string t in texts.Take(maxLines)) Console.WriteLine(t);
        if (texts.Count > maxLines) Console.WriteLine($"  … {texts.Count - maxLines} more (--lines N)");
    }

    private static string Describe(SmushText t) =>
        t == null ? "(none)" : $"[{t.Code ?? "-"}] at {t.X},{t.Y} font {t.Font} colour {t.Color} {t.Flags}: \"{t.Text?.Replace("\n", "\\n")}\"";
}
