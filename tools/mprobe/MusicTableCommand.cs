using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Audio;

/// <summary>
/// <c>mprobe music-table [--out FILE]</c>: COMI's music tables as read from its program (comi.exe beside the game, or in
/// its install folder), against MMUCS's embedded copy (Names/music.json): how many states and sequences each has, and the
/// rows that differ. <c>--out</c> writes the program's tables as music.json (src/MMUCS.Core/Names/music.json is the copy).
/// </summary>
internal static class MusicTableCommand
{
    public static int Run(List<string> a, Func<List<string>, string, string> takeOption, string gameFile)
    {
        string output = takeOption(a, "--out");
        var builtIn = MusicTable.BuiltIn;
        Console.WriteLine(builtIn == null ? "MMUCS's copy: none" : $"MMUCS's copy: {builtIn.States.Count} states, {builtIn.Sequences.Count} sequences");
        if (MusicTable.FindProgram(gameFile) is not { } exe)
        {
            Console.WriteLine("no comi.exe beside the game or in its install folder: the game uses MMUCS's copy");
            if (output != null) throw new UsageException("--out needs the game's comi.exe");
            return 0;
        }
        var table = MusicTable.Read(File.ReadAllBytes(exe)) ?? throw new UsageException($"{exe} has no music tables");
        Console.WriteLine($"{exe}: {table.States.Count} states, {table.Sequences.Count} sequences");
        if (builtIn != null)
        {
            int differ = Compare("state", table.States, builtIn.States) + Compare("sequence", table.Sequences, builtIn.Sequences);
            Console.WriteLine(differ == 0 ? "the same as MMUCS's copy" : $"{differ} rows differ from MMUCS's copy");
        }
        if (output != null)
        {
            File.WriteAllText(output, table.ToJson());
            Console.WriteLine($"wrote {output}");
        }
        return 0;
    }

    private static int Compare(string what, IReadOnlyList<MusicCue> program, IReadOnlyList<MusicCue> copy)
    {
        int differ = 0;
        for (int i = 0; i < Math.Max(program.Count, copy.Count); i++)
        {
            var p = i < program.Count ? program[i] : null;
            var c = i < copy.Count ? copy[i] : null;
            if (p == c) continue;
            differ++;
            Console.WriteLine($"  {what} {i}: program {p?.ToString() ?? "(none)"}, copy {c?.ToString() ?? "(none)"}");
        }
        return differ;
    }
}
