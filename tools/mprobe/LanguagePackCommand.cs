using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core;
using MMUCS.Core.Smush;

/// <summary>
/// <c>mprobe language-pack SOURCE OUT.mpak</c>: packs a language (<see cref="LanguagePack"/>) from SOURCE: another release of
/// the game (its folder or its resource folder), a "_languages" folder or a pack. Its language.tab, voice bundles and videos
/// go in, the videos as their sound alone. The pack is checked as written: each file there, each video's frames as many as
/// SOURCE's and, when the game is known, as the game's own copy's. <c>mprobe language-pack PACK</c> lists a pack. Needs no game.
/// </summary>
internal static class LanguagePackCommand
{
    public static int Run(List<string> a, string game)
    {
        if (a.Count < 2) throw new UsageException("language-pack SOURCE OUT.mpak | language-pack PACK");
        string source = a[1];
        if (!File.Exists(source) && !Directory.Exists(source)) throw new UsageException($"{source} not found");
        if (a.Count < 3)
        {
            if (!File.Exists(source)) throw new UsageException("language-pack SOURCE OUT.mpak (give where to write the pack)");
            List(source);
            return 0;
        }
        string output = a[2];
        if (!string.Equals(Path.GetExtension(output), LanguagePack.Extension, StringComparison.OrdinalIgnoreCase))
            throw new UsageException($"{output}: a pack's name ends in {LanguagePack.Extension} (Spanish{LanguagePack.Extension})");
        var files = LanguagePack.Gather(source);
        if (files.Count == 0) throw new UsageException($"{source} has no language.tab, voice bundles or videos");

        Console.WriteLine($"{source} → {output}");
        var packed = LanguagePack.Write(output, files, p =>
            Console.WriteLine($"  {p.Name,-14} {p.Before,14:N0} → {p.Length,14:N0} bytes"));
        Console.WriteLine($"{packed.Count} files, {packed.Sum(p => p.Before):N0} → {new FileInfo(output).Length:N0} bytes");
        return Check(output, files, game);
    }

    private static int Check(string pack, List<LanguageFile> sources, string game)
    {
        var files = LanguagePack.Open(pack);
        var own = string.IsNullOrEmpty(game) || !File.Exists(game) ? null : GameLanguages.Find(game)[0];
        var problems = new List<string>();
        foreach (var source in sources)
        {
            var file = files.FirstOrDefault(f => f.Name == source.Name);
            if (file == null) { problems.Add($"{source.Name} isn't in the pack"); continue; }
            if (LanguagePack.Kind(file.Name) != "video")
            {
                if (file.Length != source.Length) problems.Add($"{file.Name}: {file.Length:N0} bytes, not {source.Length:N0}");
                continue;
            }
            var video = SmushVideo.Load(file);
            int frames = SmushVideo.FromBytes(source.Name, source.ReadAllBytes()).Frames.Count;
            if (!SmushSoundOnly.IsSoundOnly(video)) problems.Add($"{file.Name} isn't its sound alone");
            if (video.Frames.Count != frames) problems.Add($"{file.Name}: {video.Frames.Count} frames, not {frames}");
            if (own?.Video(file.Name) is { } ours && SmushVideo.ReadHeader(ours.Path).FrameCount is var count && count != video.Frames.Count)
                problems.Add($"{file.Name}: {video.Frames.Count} frames, the game's has {count} (the game's sound will play)");
        }
        if (own == null) Console.WriteLine("(no game given, so the videos weren't checked against the game's)");
        foreach (string p in problems) Console.WriteLine($"PROBLEM: {p}");
        if (problems.Count == 0) Console.WriteLine("checked: every file is there, and the videos have their frames");
        return problems.Count > 0 ? 1 : 0;
    }

    private static void List(string pack)
    {
        var files = LanguagePack.Open(pack);
        Console.WriteLine($"{pack}: {files.Count} files, {new FileInfo(pack).Length:N0} bytes");
        foreach (var f in files) Console.WriteLine($"  {f.Name,-14} {LanguagePack.Kind(f.Name),-6} {f.Length,14:N0} bytes");
    }
}
