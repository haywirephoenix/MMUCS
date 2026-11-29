using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Scumm;
using MMUCS.Player.Mods;

/// <summary>
/// <c>mprobe backgrounds DIR [--scale N] [--out MOD]</c>: finds the room each image in DIR (PNG or JPEG, a
/// repainted or upscaled background) shows, with <see cref="BackgroundMatcher"/> (as the Modding Tools window does).
/// Lists each image's room, place and score with the runner-up, then the rooms several images landed in, the images
/// left over with what they show of the objects, and the rooms none did. <c>--out MOD</c> makes MOD a hi-res mod
/// (mod.json's "scale"): each room's images, at their places and the scale, go to MOD/rooms/&lt;room&gt;/background.png,
/// an image that is a whole object's to MOD/rooms/&lt;room&gt;/objects/, and the rest to MOD/_unplaced.
/// </summary>
internal static class BackgroundsCommand
{
    public static int Run(ScummBlock root, List<string> a, Func<List<string>, string, string> takeOption)
    {
        string scaleText = takeOption(a, "--scale");
        int scale = scaleText == null ? 4 : int.TryParse(scaleText, out int s) && s > 0 ? s : throw new UsageException($"--scale {scaleText}: a whole number");
        string outDir = takeOption(a, "--out");
        var positional = a.Where(x => !x.StartsWith("--")).ToList();
        string dir = positional.Count > 1 ? positional[1] : throw new UsageException("backgrounds needs DIR");
        if (!Directory.Exists(dir)) throw new UsageException($"{dir} isn't a folder");

        var result = BackgroundMatcher.Match(root, dir, scale);
        Console.WriteLine($"{result.RoomsWithBackground} rooms with a background, {result.RoomsWithoutBackground} without");
        foreach (var file in result.Unreadable) Console.WriteLine($"{Path.GetFileName(file)}: can't be read");
        foreach (var image in result.Images) Console.WriteLine(image);
        Console.WriteLine();
        foreach (var bg in result.Backgrounds.Where(b => b.Parts.Count > 1))
            Console.WriteLine($"{bg.Room}: {string.Join(" + ", bg.Parts.Select(k => $"{k.Name} at {k.X},{k.Y}"))}, {bg.Coverage:0%} covered");
        foreach (var m in result.Images.Where(i => i.LeftOver != null))
        {
            Console.WriteLine($"left over: {m.Name} ({m.Room} {m.Score:0.000} at {m.X},{m.Y}, {m.LeftOver})");
            foreach (var note in m.Notes) Console.WriteLine($"    {note}");
        }
        Console.WriteLine($"rooms with no image ({result.RoomsWithoutImage.Count}): {string.Join(", ", result.RoomsWithoutImage)}");

        if (outDir == null) return 0;
        foreach (var line in result.Write(outDir)) Console.WriteLine(line);
        return 0;
    }
}
