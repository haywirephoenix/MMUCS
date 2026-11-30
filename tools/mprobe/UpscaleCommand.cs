using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// <c>mprobe upscale MOD [--method xbrz|trace] [--scale N] [--start N] [--limit N]</c>: upscales the game-size PNGs
/// under MOD/rooms (a hi-res mod laid out as the export, like the UpscaledIcons template) to the mod's scale, in place,
/// with <see cref="Upscaler"/>, printing a line per picture. Identical pictures (both discs' copies of a room) are
/// upscaled once and written to each, and counted once by --start and --limit. The originals are kept in MOD/_source and read from there
/// on later runs, so a run can be repeated or done in chunks. Needs no game.
/// </summary>
internal static class UpscaleCommand
{
    public static int Run(List<string> a, Func<List<string>, string, string> takeOption)
    {
        string methodText = takeOption(a, "--method") ?? "xbrz";
        var method = methodText.ToLowerInvariant() switch
        {
            "xbrz" => UpscaleMethod.Xbrz,
            "trace" => UpscaleMethod.Trace,
            _ => throw new UsageException($"--method {methodText}: xbrz or trace"),
        };
        int? Number(string option, int min)
        {
            string text = takeOption(a, option);
            if (text == null) return null;
            return int.TryParse(text, out int n) && n >= min ? n : throw new UsageException($"{option} {text}: a whole number, {min} or more");
        }
        int? scaleOption = Number("--scale", 2);
        int start = Number("--start", 0) ?? 0;
        int? limit = Number("--limit", 1);
        var positional = a.Where(x => !x.StartsWith("--")).ToList();
        string dir = positional.Count > 1 ? positional[1] : throw new UsageException("upscale needs MOD");
        if (!Directory.Exists(dir)) throw new UsageException($"{dir} isn't a folder");
        int scale = scaleOption ?? Upscaler.ModScale(dir) ?? throw new UsageException($"{dir}/mod.json gives no \"scale\": add one or give --scale");

        int files = Upscaler.Pictures(dir).Count, count = Upscaler.Distinct(dir).Count;
        if (start >= count) throw new UsageException($"--start {start}: the mod has {count} distinct pictures (0–{count - 1})");
        int todo = limit is int l ? Math.Min(l, count - start) : count - start;
        Console.WriteLine($"{todo} of {count} distinct pictures ({files} files) from {start}, {method.ToString().ToLowerInvariant()} ×{scale}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int done = 0;
        int failed = Upscaler.Run(dir, new Upscaler.Options(method, scale, start, limit), p =>
        {
            done++;
            string what = p.Error != null ? $"failed: {p.Error}" : $"{p.Width}×{p.Height} → {p.OutWidth}×{p.OutHeight}  {p.Time.TotalMilliseconds:0} ms";
            string copies = p.Copies.Count == 0 ? "" : p.Copies.Count == 1 ? $"  (also {p.Copies[0]})" : $"  (and {p.Copies.Count} copies)";
            Console.WriteLine($"[{done}/{todo}] #{p.Index} {p.Name}  {what}{copies}");
        });
        int next = start + todo;
        Console.WriteLine($"{todo - failed} upscaled{(failed > 0 ? $", {failed} failed" : "")} in {sw.Elapsed.TotalSeconds:0.0} s" +
                          (next < count ? $"; next: --start {next}" : ""));
        return failed > 0 ? 1 : 0;
    }
}
