using System.Diagnostics;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using SkiaSharp;

namespace MMUCS.Benchmarks;

/// <summary>
/// Reading a costume's mod cels (<see cref="CostumeCelMods.Apply"/>, what an actor waits on before it's drawn hi-res), step by
/// step on one thread: finding the cels, decoding each game cel, reading its packed game-pixel cel, and the palette import;
/// then the whole of <see cref="CostumeCelMods.Apply"/> as the game runs it. Options after the game: <c>--costumes N,N</c>
/// (default: room 13's, Guybrush and the plunder map's), <c>--check</c> (each cel's palette import against the original one, kept here).
/// </summary>
public static class ModIndex
{
    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, "--costumes");
        int[] numbers = at >= 0 && at + 1 < args.Length ? [.. args[at + 1].Split(',').Select(int.Parse)] : [2, 63, 64, 65, 192];
        var mods = CostumeCelMods.Load(Host.GameFile);
        var root = Host.Root;
        bool check = Array.IndexOf(args, "--check") >= 0;
        if (Array.IndexOf(args, "--background") is var b and >= 0 && b + 2 < args.Length)
        {
            Background(args[b + 1], args[b + 2]);
            return;
        }
        foreach (int n in numbers)
        {
            if (RoomActors.CostumeBlock(root, n) is not { } akos) continue;
            var sw = Stopwatch.StartNew();
            mods.Apply(AkosParser.Parse(akos), akos);
            double first = sw.Ms();
            sw.Restart();
            var cels = mods.Find(akos);
            double find = sw.Ms();
            var d = AkosParser.Parse(akos);
            double decode = 0, small = 0, quantize = 0;
            int packed = 0, differ = 0;
            var nearest = new CostumeCelMods.NearestColours();
            foreach (var cel in cels.Values.Where(c => c.Number < d.CelOffsets.Length))
            {
                sw.Restart();
                var game = AkosDecoders.DecodeCel(d, cel.Number, default);
                decode += sw.Ms();
                sw.Restart();
                var done = ModSheets.Find(cel.File) is { Packed: { } p } ? ModPack.Small(p, cel.Scale, cel.OverGame) : null;
                small += sw.Ms();
                if (done == null) continue;
                packed++;
                sw.Restart();
                var surface = CostumeCelMods.Quantize(d, done.Argb, done.Width, done.Height, game, nearest);
                quantize += sw.Ms();
                if (check && !surface.Pixels.AsSpan().SequenceEqual(ReferenceQuantize(d, done.Argb, done.Width, done.Height, game).Pixels)) differ++;
            }
            var fresh = AkosParser.Parse(akos);
            sw.Restart();
            mods.Apply(fresh, akos);
            double apply = sw.Ms();
            if (Array.IndexOf(args, "--lookups") >= 0 && cels.Values.FirstOrDefault() is { } any)
            {
                sw.Restart();
                for (int i = 0; i < 1000; i++) ModSheets.Find(any.File);
                double one = sw.Ms();
                sw.Restart();
                Parallel.For(0, 8, _ => { for (int i = 0; i < 1000; i++) ModSheets.Find(any.File); });
                Console.WriteLine($"  ModSheets.Find: {one:F3} µs on one thread, {sw.Ms() / 8:F3} µs a call with eight at once");
            }
            if (Array.IndexOf(args, "--pixels") >= 0 && fresh.ModCels is { } modCels)
                Pixels(n, [.. modCels.Values.Where(c => c.HiRes != null).Select(c => c.HiRes)], check);
            Console.WriteLine($"  costume {n,4}: {cels.Count,4} cels ({packed} packed): find {find,5:F0} ms, game cels {decode,5:F0} ms, packed cels {small,5:F0} ms, " +
                              $"palette import {quantize,5:F0} ms (one thread); Apply {first,5:F0} ms first, {apply,5:F0} ms again" +
                              (check ? $"; {(differ == 0 ? "the same pixels as the reference import" : $"{differ} CELS DIFFER from the reference import")}" : ""));
        }
    }

    /// <summary>
    /// A costume's hi-res cels decoded as the game view's workers decode them (<see cref="HiResImages"/>: unpacked into the
    /// picture's own pixels, the shadow left out there), against the way they were (<see cref="ReferenceHiResPixels"/>: unpacked,
    /// copied into RGBA leaving the shadow out, then copied into the picture), on one thread, twice (the second time with the
    /// code warm); with <paramref name="check"/>, each cel's pixels against the reference's.
    /// </summary>
    private static void Pixels(int n, List<AkosHiResCel> cels, bool check)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            double now = 0, before = 0;
            long bytes = 0;
            int differ = 0;
            var sw = new Stopwatch();
            foreach (var cel in cels)
            {
                sw.Restart();
                uint[] pixels = null;
                CostumeCelMods.HiResPixels(cel, (w, h) => pixels = GC.AllocateUninitializedArray<uint>(w * h, pinned: true));
                now += sw.Ms();
                sw.Restart();
                var rgba = ReferenceHiResPixels(cel);
                using (SKImage.FromPixelCopy(new SKImageInfo(rgba.Width, rgba.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul), rgba.Data, rgba.Stride)) { }
                before += sw.Ms();
                bytes += (long)rgba.Width * rgba.Height * 4;
                if (!check) continue;
                for (int i = 0; i < pixels.Length; i++)
                {
                    uint c = pixels[i];
                    int o = i * 4;
                    if (rgba.Data[o] != (byte)(c >> 16) || rgba.Data[o + 1] != (byte)(c >> 8) || rgba.Data[o + 2] != (byte)c || rgba.Data[o + 3] != (byte)(c >> 24))
                    {
                        differ++;
                        break;
                    }
                }
            }
            Console.WriteLine($"  costume {n,4} hi-res pixels{(pass == 0 ? " (cold)" : "")}: {cels.Count} cels, {bytes >> 20} MB: {now,5:F0} ms, " +
                              $"{before,5:F0} ms as they were" + (check ? $"; {(differ == 0 ? "the same pixels" : $"{differ} CELS DIFFER")}" : ""));
        }
    }

    /// <summary>
    /// <c>--background PNG DIR</c>: a hi-res background copied into DIR (emptied first), decoded as the game view decodes its
    /// PNG; then copied into two more folders and packed there (<see cref="ModPacker.Pack"/>), one unpacked as the game view
    /// unpacks it to warm the code and the other timed, its pixels compared with the PNG's.
    /// </summary>
    private static void Background(string png, string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        string Copy(string name)
        {
            string folder = Path.Combine(dir, name);
            Directory.CreateDirectory(folder);
            File.Copy(png, Path.Combine(folder, ModPacker.BackgroundFile));
            return folder;
        }
        string plain = Copy("png"), warm = Copy("warm"), timed = Copy("packed");
        var sw = Stopwatch.StartNew();
        var fromPng = HiResImages.Get(Path.Combine(plain, ModPacker.BackgroundFile));
        double decode = sw.Ms();
        sw.Restart();
        var packed = ModPacker.Pack(timed, 4);
        double pack = sw.Ms();
        ModPacker.Pack(warm, 4);
        HiResImages.Get(Path.Combine(warm, ModPacker.BackgroundFile));
        sw.Restart();
        var fromPack = HiResImages.Get(Path.Combine(timed, ModPacker.BackgroundFile));
        double unpack = sw.Ms();
        using var pngPixels = SKBitmap.FromImage(fromPng);
        using var packPixels = fromPack == null ? null : SKBitmap.FromImage(fromPack);
        bool same = packPixels != null && pngPixels.Pixels.AsSpan().SequenceEqual(packPixels.Pixels);
        Console.WriteLine($"  {fromPng.Width}×{fromPng.Height}: PNG ({new FileInfo(png).Length >> 20} MB) decoded in {decode:F0} ms; packed in {pack:F0} ms " +
                          $"({packed.BytesAfter >> 20} MB); unpacked in {unpack:F0} ms; {(same ? "the same pixels" : "PIXELS DIFFER")}");
    }

    /// <summary>A hi-res cel's pixels as they were made for the game view before they were unpacked into its picture: what <c>--check</c> holds them to.</summary>
    private static RgbaImage ReferenceHiResPixels(AkosHiResCel cel)
    {
        var png = ModSheets.Load(cel.File);
        var argb = png.ToArgb();
        int w = png.Width, h = png.Height, s = cel.Scale;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint c = argb[y * w + x];
                uint alpha = c >> 24;
                if (alpha == 0 || ModOverlay.Erases(c)) continue;
                int bx = x / s, by = y / s;
                if (alpha < 255 && bx < cel.Width && by < cel.Height && cel.Shadow[by * cel.Width + bx]) continue;
                int o = (y * w + x) * 4;
                rgba[o] = (byte)(c >> 16);
                rgba[o + 1] = (byte)(c >> 8);
                rgba[o + 2] = (byte)c;
                rgba[o + 3] = (byte)alpha;
            }
        return new RgbaImage(w, h, rgba);
    }

    /// <summary>The palette import as it was first written (a Dictionary per cel): what <c>--check</c> holds the real one to.</summary>
    private static IndexedSurface ReferenceQuantize(AkosData d, uint[] argb, int width, int height, IndexedSurface game)
    {
        var akpl = d.Palette.Span;
        bool passthrough = d.IsPassthroughPalette;
        byte transparent = d.TransparentIndex;
        var colors = d.ResolvedColors;
        int count = passthrough ? 256 : akpl.Length;
        var choices = new List<(byte Local, int R, int G, int B)>();
        var shadows = new List<byte>();
        var drawn = new bool[256];
        if (game != null) foreach (byte v in game.Pixels) drawn[v] = true;
        for (int l = 0; l < count && l < 256; l++)
        {
            if (l == transparent) continue;
            int global = AkosFrames.Global((byte)l, akpl, passthrough);
            if (global is > 0 and < 8) { shadows.Add((byte)l); continue; }
            if (global >= colors.Length) continue;
            if (global < CostumeCelMods.FixedColours && !drawn[l]) continue;
            var c = colors[global];
            choices.Add(((byte)l, (int)Math.Round(c.R * 255), (int)Math.Round(c.G * 255), (int)Math.Round(c.B * 255)));
        }
        int shadow = -1;
        if (shadows.Count > 0)
        {
            // The shadow colour the game's cel draws most, else the costume's first.
            var used = new Dictionary<byte, int>();
            if (game != null)
                foreach (byte v in game.Pixels)
                    if (shadows.Contains(v)) used[v] = used.GetValueOrDefault(v) + 1;
            shadow = used.Count > 0 ? used.MaxBy(kv => kv.Value).Key : shadows[0];
        }

        var pixels = new byte[width * height];
        if (transparent != 0) Array.Fill(pixels, transparent);
        var nearest = new Dictionary<uint, byte>();
        for (int i = 0; i < pixels.Length; i++)
        {
            uint c = argb[i];
            uint alpha = c >> 24;
            if (alpha == 0) continue;
            int r = (int)(c >> 16) & 0xFF, g = (int)(c >> 8) & 0xFF, b = (int)c & 0xFF;
            if (alpha < 255)
            {
                bool dark = r < 48 && g < 48 && b < 48;
                if (dark && alpha >= 51 && shadow >= 0) { pixels[i] = (byte)shadow; continue; }
                if (dark || alpha < 128) continue;
            }
            uint rgb = c & 0xFFFFFF;
            if (!nearest.TryGetValue(rgb, out byte local))
            {
                int best = int.MaxValue;
                foreach (var (Local, R, G, B) in choices)
                {
                    int dr = R - r, dg = G - g, db = B - b, dist = dr * dr + dg * dg + db * db;
                    if (dist < best) { best = dist; local = Local; if (dist == 0) break; }
                }
                nearest[rgb] = local;
            }
            pixels[i] = local;
        }
        return new IndexedSurface { Width = width, Height = height, Pitch = width, Pixels = pixels, TransparentIndex = transparent };
    }
}
