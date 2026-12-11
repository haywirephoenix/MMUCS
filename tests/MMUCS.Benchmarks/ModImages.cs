using System.Diagnostics;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using MMUCS.Runtime.Scripts;
using SkiaSharp;

namespace MMUCS.Benchmarks;

/// <summary>
/// What the image mods beside the game cost the player: reading them at startup, a costume's cels the first time the
/// scripts give it out (on the engine's step, which the window's thread waits for), and the hi-res pictures the view
/// asks for every frame.
/// </summary>
public static class ModImages
{
    public static void Run()
    {
        string game = Host.GameFile;
        Time("GameMods.Load", () => GameMods.Load(game));
        var cels = Time("CostumeCelMods.Load", () => CostumeCelMods.Load(game));
        Time("HiResMods.Load", () => HiResMods.Load(game));
        Time("ObjectImageMods.Load", () => ObjectImageMods.Load(game));
        Console.WriteLine($"  mods with rooms: {string.Join(", ", cels.Mods)}");
        int images = Time("ModSheets.ReadAll (the game window's loading phase)", () => ModSheets.ReadAll(game));
        Console.WriteLine($"  {images} images on sheets; hi-res picture cache {HiResImages.MaxBytes >> 20} MB");

        var root = Time("ScummProject.Load", () => ScummProject.Load(ScummProject.FindRelatedFiles(game)));
        var store = new ScriptStore(root) { CostumeMods = cels };

        // The costumes that have mod cels: the first few, as the scripts would give them out.
        var modded = new List<(int Number, int Cels)>();
        var find = Stopwatch.StartNew();
        for (int n = 1; n < 1200 && modded.Count < 8; n++)
            if (RoomActors.CostumeBlock(root, n) is { } akos && cels.Find(akos) is { Count: > 0 } found) modded.Add((n, found.Count));
        Console.WriteLine($"  finding 8 modded costumes (CostumeCelMods.Find per costume): {find.Elapsed.TotalMilliseconds:F0} ms");

        foreach (var (n, count) in modded)
        {
            var sw = Stopwatch.StartNew();
            var costume = store.Costume(n);
            double apply = sw.Elapsed.TotalMilliseconds;
            var hiRes = costume?.Data?.ModCels?.Values.Where(c => c.HiRes != null).ToList() ?? [];
            sw.Restart();
            foreach (var c in hiRes) HiResImages.Cel(c.HiRes);
            double decode = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            const int lookups = 20;
            for (int i = 0; i < lookups; i++)
                foreach (var c in hiRes) HiResImages.Cel(c.HiRes);
            double lookup = hiRes.Count == 0 ? 0 : sw.Elapsed.TotalMilliseconds / (lookups * hiRes.Count);
            sw.Restart();
            int kept = 0;
            for (int i = 0; i < lookups; i++)
                foreach (var c in hiRes) if (HiResImages.TryCel(c.HiRes, out _)) kept++;
            double tryCel = hiRes.Count == 0 ? 0 : sw.Elapsed.TotalMilliseconds / (lookups * hiRes.Count);
            HiResImages.ForgetWanted();
            Console.WriteLine($"  costume {n,4}: {count,3} mod cels; Costume() with mods {apply,7:F0} ms; hi-res pictures {decode,6:F0} ms; a cached HiResImages.Cel {lookup * 1000,6:F1} µs; TryCel {tryCel * 1000,6:F1} µs ({kept * 100 / Math.Max(1, lookups * hiRes.Count)}% kept)");
        }

        // One sheet decoded: the app's PNG reader against Skia's.
        if (modded.Count > 0 && store.Costume(modded[0].Number)?.Data?.ModCels?.Values.FirstOrDefault()?.File is { } cel &&
            ModSheets.Find(cel) is { } frame)
        {
            var sw = Stopwatch.StartNew();
            var png = PngReader.Load(frame.Picture);
            Console.WriteLine($"  sheet {png.Width}×{png.Height}: PngReader {sw.Elapsed.TotalMilliseconds:F0} ms");
            sw.Restart();
            using var skia = SKImage.FromEncodedData(frame.Picture)?.ToRasterImage(true);
            Console.WriteLine($"  sheet {png.Width}×{png.Height}: Skia {sw.Elapsed.TotalMilliseconds:F0} ms");
            sw.Restart();
            var decoded = HiResImages.DecodeSheet(frame.Picture);
            Console.WriteLine($"  sheet {png.Width}×{png.Height}: HiResImages.DecodeSheet (ModSheets.Decoder) {sw.Elapsed.TotalMilliseconds:F0} ms, " +
                              $"{(decoded.Argb.AsSpan().SequenceEqual(png.ToArgb()) ? "the same pixels as PngReader's" : "PIXELS DIFFER from PngReader's")}");
            sw.Restart();
            for (int i = 0; i < 1000; i++) ModSheets.Written(cel);
            Console.WriteLine($"  ModSheets.Written (a sheet cel): {sw.Elapsed.TotalMilliseconds:F3} µs");
        }
    }

    private static T Time<T>(string what, Func<T> work)
    {
        var sw = Stopwatch.StartNew();
        var result = work();
        Console.WriteLine($"  {what}: {sw.Elapsed.TotalMilliseconds:F0} ms");
        return result;
    }
}
