using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Imaging;

/// <summary>
/// <c>mprobe sheets EXPORT DIR [--scale N] [--out MOD]</c>: matches each upscaled PNG under DIR (a ComfyUI output folder,
/// named anything) with the sprite sheets an export wrote under EXPORT (<see cref="SheetUnpacker"/>), a line per picture,
/// and with --out cuts the matched ones into MOD, a hi-res mod. Needs no game.
/// </summary>
internal static class SheetsCommand
{
    public static int Run(List<string> a, Func<List<string>, string, string> takeOption)
    {
        string scaleText = takeOption(a, "--scale");
        int? scale = null;
        if (scaleText != null) scale = int.TryParse(scaleText, out int n) && n >= 2 ? n : throw new UsageException($"--scale {scaleText}: a whole number, 2 or more");
        string outDir = takeOption(a, "--out");
        var positional = a.Where(x => !x.StartsWith("--")).ToList();
        if (positional.Count < 3) throw new UsageException("sheets needs EXPORT (the folder export wrote) and DIR (the upscaled pictures)");
        string sheets = positional[1], dir = positional[2];
        foreach (var d in new[] { sheets, dir })
            if (!Directory.Exists(d)) throw new UsageException($"{d} isn't a folder");

        var result = SheetUnpacker.Find(sheets, dir, scale);
        foreach (var p in result.Problems) Console.WriteLine($"problem: {p}");
        foreach (var p in result.Pictures) Console.WriteLine(p);
        int matched = result.Matched.Count(m => m.Scale == result.Scale);
        Console.WriteLine($"{matched} of {result.Pictures.Count} pictures matched {result.Sheets.Count} sheets" +
                          (matched > 0 ? $", ×{result.Scale}: {result.FrameCount} images" : ""));
        if (outDir != null && matched > 0)
        {
            foreach (var line in SheetUnpacker.Write(result, outDir)) Console.WriteLine(line);
            Console.WriteLine($"→ {outDir}");
        }
        return matched == result.Pictures.Count ? 0 : 1;
    }
}
