using System;
using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Scumm;

/// <summary>
/// <c>costume N [ANIM…] [--dir D]</c>: a costume's chores (AKCH) as the engine reads them, and with ANIM,
/// each limb's AKSQ steps in order: the op, and the cels a draw step places (relative to the actor).
/// </summary>
internal static class CostumeCommand
{
    public static int Run(ScummBlock root, List<string> a, Func<List<string>, string, string> takeOption)
    {
        string dirOption = takeOption(a, "--dir");
        bool palette = a.Remove("--palette");
        if (a.Count >= 2 && a[1] == "all") return All(root);
        if (a.Count < 2 || !int.TryParse(a[1], out int number)) throw new UsageException("costume N [ANIM…] [--dir D] | costume all");
        var anims = new List<int>();
        foreach (string s in a.Skip(2))
            anims.Add(int.TryParse(s, out int n) ? n : throw new UsageException($"{s} isn't an animation number"));
        if (RoomActors.CostumeBlock(root, number) is not { } akos) throw new UsageException($"no costume {number}");
        var d = AkosParser.Parse(akos);
        var dirNames = AkosFrames.DirectionNames(d);
        int? onlyDir = dirOption == null ? null
            : int.TryParse(dirOption, out int dn) ? dn
            : dirNames.ToList().IndexOf(dirOption.ToUpperInvariant()) is >= 0 and var di ? di
            : throw new UsageException($"--dir {dirOption}: a direction number or one of {string.Join(" ", dirNames)}");

        // The shadow colours its cels draw with (1–7: a shadow table, set by build-palette-shadow), and how often.
        var shadows = new Dictionary<int, int>();
        for (int cel = 0; cel < d.CelOffsets.Length; cel++)
            if (AkosFrames.GetCel(d, cel) is { } surface)
                foreach (byte v in surface.Pixels)
                    if (v != d.TransparentIndex && AkosFrames.Global(v, d.Palette.Span, d.IsPassthroughPalette) is int g and > 0 and < 8)
                        shadows[g] = shadows.GetValueOrDefault(g) + 1;
        // How its cels are stored, and how many pixels draw the palette's black (global 0) through a local colour: an export
        // before 2026-12-13 made those see-through (costume 318's outlines), and upscales made from it have gaps there.
        Console.WriteLine($"codec {(int)d.Header.Codec} ({d.Header.Codec}), palette {d.Palette.Length} colours{(d.IsPassthroughPalette ? " (passthrough)" : "")}, " +
                          $"black (global 0) pixels: {BlackPixels(d)}");
        Console.WriteLine($"shadow colours: {(shadows.Count == 0 ? "none" : string.Join(", ", shadows.OrderBy(kv => kv.Key).Select(kv => $"table {kv.Key} ({kv.Value} pixels)")))}");

        int chores = AkosFrames.ChoreCount(d);
        Console.WriteLine($"costume {number}: {chores} chores, {d.DirectionCount} directions ({string.Join(" ", dirNames)}), " +
                          $"{d.CelInfos.Length} cels, AKSQ {d.Sequence.Length} bytes");
        Console.WriteLine($"exported as {MMUCS.Core.Scumm.CostumeCelMods.FolderOf(akos)?.Replace('\\', '/') ?? "(in no room)"}");
        if (palette) PrintPalette(d);

        var ch = d.ChoreData.Span;
        int animCount = (chores + d.DirectionCount - 1) / d.DirectionCount;
        foreach (int anim in anims.Count > 0 ? anims : Enumerable.Range(0, animCount))
            for (int dir = 0; dir < d.DirectionCount; dir++)
            {
                if (onlyDir is int od && od != dir) continue;
                int chore = AkosFrames.ChoreIndex(d, anim, dir);
                if (!AkosFrames.HasChore(d, chore)) continue;
                Console.WriteLine($"anim {anim} {dirNames[dir]} (chore {chore}): {LimbCodes(ch, chore)}");
                if (anims.Count == 0) continue;
                foreach (var limb in AkosFrames.GetLimbs(d, chore))
                    PrintSteps(d, limb);
            }
        return 0;
    }

    /// <summary>
    /// How many of <paramref name="d"/>'s cel pixels draw global 0 (the palette's black) through a local colour of a
    /// local-index costume (a passthrough costume's black is a room colour, not slot 0).
    /// </summary>
    private static int BlackPixels(AkosData d)
    {
        if (d.IsPassthroughPalette) return 0;
        var akpl = d.Palette.Span;
        var black = new bool[256];
        for (int l = 1; l < akpl.Length && l < 256; l++) black[l] = akpl[l] == 0;
        int n = 0;
        for (int cel = 0; cel < d.CelOffsets.Length; cel++)
            if (AkosFrames.GetCel(d, cel) is { } surface)
                foreach (byte v in surface.Pixels)
                    if (v != d.TransparentIndex && black[v]) n++;
        return n;
    }

    /// <summary>
    /// <c>--palette</c>: each local colour's global (AKPL), that global's colour in the costume's room palette, the costume's own
    /// colour for it (RGBS, what <c>remap-costume</c> matches) and how many cel pixels draw it.
    /// </summary>
    private static void PrintPalette(AkosData d)
    {
        var akpl = d.Palette.Span;
        var rgbs = d.Rgbs.Span;
        var used = new int[akpl.Length];
        for (int cel = 0; cel < d.CelOffsets.Length; cel++)
            if (AkosFrames.GetCel(d, cel) is { } surface)
                foreach (byte v in surface.Pixels)
                    if (v != d.TransparentIndex && v < used.Length) used[v]++;
        Console.WriteLine("local  global  room colour     RGBS            pixels");
        for (int i = 0; i < akpl.Length; i++)
        {
            int g = akpl[i];
            string room = g < d.ResolvedColors.Length ? Rgb(d.ResolvedColors[g]) : "-";
            string own = rgbs.Length >= (i + 1) * 3 ? $"{rgbs[i * 3],3},{rgbs[i * 3 + 1],3},{rgbs[i * 3 + 2],3}" : "-";
            Console.WriteLine($"{i,5}  {g,6}  {room,-14}  {own,-14}  {used[i],6}");
        }
        static string Rgb(MMUCS.Core.Imaging.ScummColor c) => $"{(int)Math.Round(c.R * 255),3},{(int)Math.Round(c.G * 255),3},{(int)Math.Round(c.B * 255),3}";
    }

    /// <summary><c>costume all</c>: every costume that draws the palette's black through a local colour (<see cref="BlackPixels"/>), with its folder.</summary>
    private static int All(ScummBlock root)
    {
        int costumes = 0, found = 0, misses = 0;
        for (int number = 1; misses < 64; number++)
        {
            if (RoomActors.CostumeBlock(root, number) is not { } akos) { misses++; continue; }
            misses = 0;
            costumes++;
            var d = AkosParser.Parse(akos);
            int black = BlackPixels(d);
            if (black == 0) continue;
            found++;
            Console.WriteLine($"costume {number,4}: {black,7} black pixels  {MMUCS.Core.Scumm.CostumeCelMods.FolderOf(akos)?.Replace('\\', '/') ?? "(in no room)"}");
        }
        Console.WriteLine($"{found} of {costumes} costumes draw black (global 0) through a local colour");
        return 0;
    }

    /// <summary>Every limb an AKCH entry names, with its code: 1 clears, 4 stops, 5 resumes, others start a range.</summary>
    private static string LimbCodes(ReadOnlySpan<byte> ch, int chore)
    {
        int p = ch.U16LE(chore * 2);
        ushort mask = ch.U16LE(p);
        p += 2;
        var parts = new List<string>();
        for (int limb = 0; mask != 0 && p < ch.Length; limb++, mask <<= 1)
        {
            if ((mask & 0x8000) == 0) continue;
            byte code = ch[p++];
            if (code is 1 or 4 or 5)
            {
                parts.Add($"limb {limb} {code switch { 1 => "clear", 4 => "stop", _ => "resume" }}");
                continue;
            }
            parts.Add($"limb {limb} code {code} AKSQ {ch.U16LE(p)}+{ch.U16LE(p + 2)}");
            p += 4;
        }
        return parts.Count == 0 ? "no limbs" : string.Join(", ", parts);
    }

    private static void PrintSteps(AkosData d, AkosLimb limb)
    {
        var seq = d.Sequence.Span;
        // A chore with no length runs on until the sequence's end op (C0FF) or one this listing doesn't know.
        int pos = limb.Start, end = limb.Length == 0 ? seq.Length : Math.Min(limb.End, seq.Length);
        while (pos < end)
        {
            int code = (seq[pos] & 0x80) != 0 && pos + 1 < seq.Length ? (seq[pos] << 8) | seq[pos + 1] : seq[pos];
            int len = AkosFrames.StepLength(seq, pos);
            var frame = new AkosFrame();
            int xm = 0, ym = 0;
            AkosFrames.AddStep(d, pos, frame, ref xm, ref ym);
            string what = frame.IsEmpty
                ? (code & 0xC000) == 0xC000 ? $"op {code:X4} {Hex(seq, pos + 2, Math.Max(0, len - 2))}" : $"cel {code & 0xFFF} (empty)"
                : string.Join(" ", frame.Cels.Select(c => $"cel {c.Cel} {c.X},{c.Y} {c.Width}x{c.Height}"));
            if (!frame.IsEmpty)
            {
                var (l, t, r, b) = frame.Bounds;
                what = $"[{l},{t}–{r},{b}] {what}";
            }
            Console.WriteLine($"  limb {limb.Index} {pos,5}  {what}");
            if (len <= 0) { Console.WriteLine("  (unknown op: stops here)"); break; }
            if (code == 0xC0FF) break;
            pos += len;
        }
    }

    private static string Hex(ReadOnlySpan<byte> s, int at, int n)
    {
        var parts = new List<string>();
        for (int i = 0; i < n && at + i < s.Length; i++) parts.Add(s[at + i].ToString("X2"));
        return string.Join(" ", parts);
    }
}
