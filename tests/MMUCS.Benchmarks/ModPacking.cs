using System.Diagnostics;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;

namespace MMUCS.Benchmarks;

/// <summary>
/// A packed mod against its PNGs (<see cref="ModPacker"/>): copies costume folders of a mod (default: room 9's and Guybrush's,
/// as entering the cannon room loads them) to a scratch folder, so the mod itself is left alone, and times there, unpacked
/// and then packed, the two things entering a room waits on: reading the costumes' cels as <see cref="CostumeCelMods.Apply"/>
/// does (each cel cut, brought down to game pixels), and the hi-res cels' pixels as the game view's workers load them.
/// Options after the game: <c>--folders DIR;DIR…</c> (under the mod), <c>--mods FOLDER</c> (the mod), <c>--scratch DIR</c>.
/// </summary>
public static class ModPacking
{
    private const int Workers = 4;

    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        string Opt(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        string mod = Opt("--mods") ?? Path.Combine(Path.GetDirectoryName(Host.GameFile)!, "_mods", "UpscaledActors");
        string scratch = Opt("--scratch") ?? Path.Combine(Path.GetTempPath(), "mmucs-modpacking");
        string[] dirs = (Opt("--folders") ?? "rooms/009_cannon/costumes;rooms/001_logo/costumes/akos_005F5BFB").Split(';');
        ModSheets.Decoder = HiResImages.DecodeSheet;
        ModPacker.Encoder = HiResImages.EncodePng;

        if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
        var folders = new List<string>();
        foreach (string d in dirs)
        {
            string from = Path.Combine(mod, d);
            var costumes = File.Exists(Path.Combine(from, "sheet.sheet.json")) || Directory.EnumerateFiles(from, "*.png").Any() ? [from] : Directory.EnumerateDirectories(from).ToList();
            foreach (string c in costumes)
            {
                string to = Path.Combine(scratch, Path.GetRelativePath(mod, c));
                Directory.CreateDirectory(to);
                foreach (string f in Directory.EnumerateFiles(c)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
                folders.Add(to);
            }
        }
        long Bytes() => folders.Sum(f => Directory.EnumerateFiles(f).Sum(x => new FileInfo(x).Length));
        var cels = folders.SelectMany(f => ModSheets.In(f).Frames.Keys.Where(k => k.StartsWith("cel_")).Select(k => Path.Combine(f, k))).ToList();
        Console.WriteLine($"  {folders.Count} costume folders, {cels.Count} cels, {Bytes() / 1048576.0:F0} MiB, copied to {scratch}");
        Console.WriteLine();

        var unpacked = Time(cels, packed: false);
        var sw = Stopwatch.StartNew();
        foreach (string f in folders) ModPacker.Pack(f, 4);
        Console.WriteLine($"  packed in {sw.Elapsed.TotalSeconds:F1} s (a folder at a time), {Bytes() / 1048576.0:F0} MiB");
        var packed = Time(cels, packed: true);
        Console.WriteLine();
        Console.WriteLine($"  {"",-34} {"PNG",9} {"packed",9} {"faster",7}");
        Console.WriteLine($"  {"costume cels read (×" + Workers + ")",-34} {unpacked.Read,7:F0}ms {packed.Read,7:F0}ms {unpacked.Read / packed.Read,6:F1}×");
        Console.WriteLine($"  {"hi-res cel pixels (×" + Workers + ")",-34} {unpacked.Pixels,7:F0}ms {packed.Pixels,7:F0}ms {unpacked.Pixels / packed.Pixels,6:F1}×");

        var sw2 = Stopwatch.StartNew();
        foreach (string f in folders) ModPacker.Unpack(f);
        Console.WriteLine($"  unpacked again in {sw2.Elapsed.TotalSeconds:F1} s (a folder at a time), {Bytes() / 1048576.0:F0} MiB");
        Directory.Delete(scratch, true);
    }

    /// <summary>
    /// The cels read as CostumeCelMods.Read reads them (unpacked: by sheet, each sheet's picture decoded once; packed: each
    /// cel's game-pixel cel from the pack), then each cel's hi-res pixels as the view's workers load them, in ms.
    /// </summary>
    private static (double Read, double Pixels) Time(List<string> cels, bool packed)
    {
        GC.Collect();
        var groups = cels.GroupBy(c => ModSheets.Find(c) is { Packed: null } f ? f.Picture : c).ToList();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Workers };
        var sw = Stopwatch.StartNew();
        Parallel.ForEach(groups, options, group =>
        {
            foreach (string cel in group)
            {
                var frame = ModSheets.Find(cel)!;
                if (packed && ModPack.Small(frame.Packed!, frame.Scale, false) is not null) continue;
                var png = ModSheets.Load(cel);
                CostumeCelMods.DownScale(png.ToArgb(), png.Width, png.Height, frame.Scale);
            }
        });
        double read = sw.Elapsed.TotalMilliseconds;
        GC.Collect();
        sw.Restart();
        Parallel.ForEach(cels, options, cel => ModSheets.Load(cel));
        return (read, sw.Elapsed.TotalMilliseconds);
    }
}
