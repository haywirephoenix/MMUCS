using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Scumm;
using MMUCS.Player.Mods;

/// <summary>
/// <c>mprobe actors DIR [--scale N] [--out MOD]</c>: finds the costume cel each image under DIR (PNG or JPEG, an upscaled
/// cel) stands for, with <see cref="CelMatcher"/> (as the Modding Tools window's Actors does): by the export's names
/// (…/akos_&lt;offset&gt;/cel_NNN.png) where it has them, else by its picture. Lists each image's cels and score with the
/// runner-up, then what's unplaced. <c>--out MOD</c> makes MOD a hi-res cel mod (mod.json's "scale"), each image at its
/// cels under MOD/rooms/&lt;room&gt;/costumes/, and the rest in MOD/_unplaced.
/// </summary>
internal static class ActorsCommand
{
    public static int Run(ScummBlock root, List<string> a, Func<List<string>, string, string> takeOption)
    {
        string scaleText = takeOption(a, "--scale");
        int scale = scaleText == null ? 4 : int.TryParse(scaleText, out int s) && s > 0 ? s : throw new UsageException($"--scale {scaleText}: a whole number");
        string outDir = takeOption(a, "--out");
        var positional = a.Where(x => !x.StartsWith("--")).ToList();
        string dir = positional.Count > 1 ? positional[1] : throw new UsageException("actors needs DIR");
        if (!Directory.Exists(dir)) throw new UsageException($"{dir} isn't a folder");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = CelMatcher.Match(root, dir, scale);
        foreach (var file in result.Unreadable) Console.WriteLine($"{Path.GetRelativePath(dir, file)}: can't be read");
        foreach (var image in result.Images) Console.WriteLine(image);
        Console.WriteLine();
        Console.WriteLine($"{result.Images.Count} images in {sw.Elapsed.TotalSeconds:0.0} s: {result.Placed.Count(i => i.Placement == CelMatcher.Placement.Named)} by name, " +
                          $"{result.Placed.Count(i => i.Placement == CelMatcher.Placement.Matched)} by picture, {result.Unplaced.Count()} unplaced; " +
                          $"{result.CelCount} cels in {result.CostumeCount} costumes" +
                          (result.GameCels > 0 ? $" (compared with {result.GameDrawings} drawings of their sizes, of the game's {result.GameCels} cels)" : ""));
        if (outDir == null) return 0;
        foreach (var line in result.Write(outDir)) Console.WriteLine(line);
        return 0;
    }
}
