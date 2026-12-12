using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;

/// <summary>
/// <c>mprobe mods --compare A B [--only TEXT]</c>: the hi-res mod B (a copy of A at a lower scale, <see cref="ModPacker.RescaleMod"/>)
/// against A. Each picture B has is held to A's halved to B's scale as the copy halves it (<see cref="ModPacker.Halved"/>,
/// nothing kept under alpha 0): how many pixels differ, and by how much at most, and how A's and B's alpha are spread
/// (see-through, part, opaque). Each costume cel of B is read as the game reads it (<see cref="CostumeCelMods.Read"/>: brought
/// down to game pixels and matched to the costume's colours) beside A's, and the game pixels whose colour differs are
/// counted, with the most common changes (A's colour → B's, as palette index and RGB) and how many of each cel's game pixels
/// each covers. --only keeps the folders whose path has TEXT in it.
/// </summary>
internal static class ModsCompare
{
    public static int Run(ScummBlock root, string a, string b, string only)
    {
        int scaleA = Scale(a), scaleB = Scale(b);
        if (scaleA <= scaleB || scaleA % scaleB != 0 || !int.IsPow2(scaleA / scaleB))
        {
            Console.Error.WriteLine($"mods --compare: {a} is at ×{scaleA} and {b} at ×{scaleB}: B must be A halved");
            return 2;
        }
        int levels = int.Log2(scaleA / scaleB);
        var costumes = root.FindChildrenRecursive(ScummTag.AKOS)
            .Select(k => (Folder: CostumeCelMods.FolderOf(k), Akos: k)).Where(c => c.Folder != null)
            .GroupBy(c => c.Folder.Replace('\\', '/')).ToDictionary(g => g.Key, g => g.First().Akos);

        foreach (string dirB in ModPacker.Folders(b))
        {
            string rel = Path.GetRelativePath(b, dirB).Replace('\\', '/'), dirA = Path.Combine(a, rel);
            if (only != null && !rel.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Directory.Exists(dirA)) { Console.WriteLine($"{rel}: not in {a}"); continue; }
            var names = Names(dirB);
            Console.WriteLine($"{rel}: {names.Count} pictures");
            foreach (string name in names)
            {
                string fileA = Path.Combine(dirA, name), fileB = Path.Combine(dirB, name);
                if (!ModSheets.Exists(fileA)) { Console.WriteLine($"  {name}: not in A"); continue; }
                var pa = ModSheets.Load(fileA);
                var pb = ModSheets.Load(fileB);
                var (halved, w, h) = ModPacker.Halved(pa.ToArgb(), pa.Width, pa.Height, levels);
                var argbB = pb.ToArgb();
                if ((w, h) != (pb.Width, pb.Height)) { Console.WriteLine($"  {name}: A halved is {w}×{h}, B {pb.Width}×{pb.Height}"); continue; }
                int differ = 0, most = 0;
                for (int i = 0; i < argbB.Length; i++)
                {
                    uint x = halved[i] >> 24 == 0 ? 0 : halved[i], y = argbB[i];
                    if (x == y) continue;
                    differ++;
                    for (int s = 0; s < 32; s += 8) most = Math.Max(most, Math.Abs((int)((x >> s) & 0xFF) - (int)((y >> s) & 0xFF)));
                }
                Console.WriteLine($"  {name}: {pa.Width}×{pa.Height} → {pb.Width}×{pb.Height}; {differ} pixels differ from A halved (most {most}); " +
                                  $"alpha A {Spread(pa.ToArgb())}, B {Spread(argbB)}");
            }
            if (rel.Split('/') is [_, _, "costumes", _] && costumes.TryGetValue(rel, out var akos)) Cels(akos, dirA, dirB, scaleA, scaleB, names);
        }
        return 0;
    }

    /// <summary>The cels of a costume folder as the game reads them from A and from B, game pixel by game pixel.</summary>
    private static void Cels(ScummBlock akos, string dirA, string dirB, int scaleA, int scaleB, List<string> names)
    {
        var d = AkosParser.Parse(akos);
        var over = OverGame(dirB);
        var changes = new Dictionary<(byte A, byte B), int>();
        int cels = 0, differing = 0, pixels = 0;
        foreach (string name in names.Where(n => n.StartsWith("cel_", StringComparison.OrdinalIgnoreCase)))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(name)[4..], out int number) || number >= d.CelOffsets.Length) continue;
            bool o = over.Contains(Path.GetFileNameWithoutExtension(name));
            var ca = CostumeCelMods.Read(d, new CostumeCelMods.Cel("A", number, Path.Combine(dirA, name), 0, 0, o, scaleA)).Surface;
            var cb = CostumeCelMods.Read(d, new CostumeCelMods.Cel("B", number, Path.Combine(dirB, name), 0, 0, o, scaleB)).Surface;
            cels++;
            if (ca.Width != cb.Width || ca.Height != cb.Height) { Console.WriteLine($"  {name}: game pixels A {ca.Width}×{ca.Height}, B {cb.Width}×{cb.Height}"); continue; }
            int here = 0;
            for (int y = 0; y < ca.Height; y++)
                for (int x = 0; x < ca.Width; x++)
                {
                    byte va = ca.Pixels[y * ca.Pitch + x], vb = cb.Pixels[y * cb.Pitch + x];
                    if (va == vb) continue;
                    here++;
                    changes[(va, vb)] = changes.GetValueOrDefault((va, vb)) + 1;
                }
            if (here > 0) differing++;
            pixels += here;
        }
        Console.WriteLine($"  game pixels: {pixels} differ in {differing} of {cels} cels");
        string Colour(byte local)
        {
            if (local == d.TransparentIndex) return $"{local} (see-through)";
            int global = AkosFrames.Global(local, d.Palette.Span, d.IsPassthroughPalette);
            if (global is > 0 and < 8) return $"{local} (shadow {global})";
            if (global >= d.ResolvedColors.Length) return $"{local} (global {global})";
            var c = d.ResolvedColors[global];
            return $"{local} (global {global}, #{(int)Math.Round(c.R * 255):X2}{(int)Math.Round(c.G * 255):X2}{(int)Math.Round(c.B * 255):X2})";
        }
        foreach (var ((va, vb), n) in changes.OrderByDescending(kv => kv.Value).Take(12))
            Console.WriteLine($"    {n,6}× {Colour(va)} → {Colour(vb)}");
    }

    /// <summary>The pictures of a folder: its PNGs, its sheets' images and its pack's, by name.</summary>
    private static List<string> Names(string dir)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var sheets = ModSheets.In(dir);
        foreach (string name in sheets.Frames.Keys) names.Add(name);
        var pictures = Directory.EnumerateFiles(dir, "*" + SpriteSheet.LayoutExtension).Select(l => Path.GetFileName(l[..^SpriteSheet.LayoutExtension.Length] + ".png")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(dir, "*.png"))
            if (!pictures.Contains(Path.GetFileName(file))) names.Add(Path.GetFileName(file));
        return [.. names];
    }

    /// <summary>The cels meta.json draws over the game's ("base": "game").</summary>
    private static HashSet<string> OverGame(string dir)
    {
        var over = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string meta = Path.Combine(dir, "meta.json");
        if (File.Exists(meta) && JsonNode.Parse(File.ReadAllText(meta))?["cels"] is JsonObject cels)
            foreach (var (name, value) in cels)
                if ((string)value?["base"] == "game") over.Add(name);
        return over;
    }

    /// <summary>How a picture's alpha is spread: see-through, part see-through, opaque, as percentages of its pixels.</summary>
    private static string Spread(uint[] argb)
    {
        int clear = 0, opaque = 0;
        foreach (uint c in argb)
            if (c >> 24 == 0) clear++;
            else if (c >> 24 == 255) opaque++;
        double n = Math.Max(1, argb.Length);
        return $"{100 * clear / n:0.0}/{100 * (argb.Length - clear - opaque) / n:0.0}/{100 * opaque / n:0.0}%";
    }

    private static int Scale(string mod) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "mod.json")))?["scale"] is { } s ? (int)s : 1;
}
