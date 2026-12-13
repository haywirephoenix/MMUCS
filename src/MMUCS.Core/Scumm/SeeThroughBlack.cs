using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;

/// <summary>
/// Finds a mod's hi-res costume cels made from an export that made the palette's black see-through: before 2026-12-13
/// a costume's colours were resolved with global colour 0 see-through (meant for local 0), so a costume whose AKPL draws
/// black through a local colour (78 of COMI's 445: costume 318's outlines) was exported with gaps where its black is, and
/// an upscale of that export kept them. A pack made since is <see cref="ModPack"/> version 3; an older costume pack is
/// checked as it's packed again (<see cref="ModPacker.Pack"/>): its cels' game-pixel cover (<see cref="ModPack.Small"/>)
/// against the game cels' black pixels. Most of them see-through, it was made from that export, and is taken out to be
/// upscaled again; else it's kept. Read from the loaded game: a folder's costume by its export folder name.
/// </summary>
public sealed class SeeThroughBlack
{
    /// <summary>The share of a costume's black pixels left see-through at which its cels count as made from that export.</summary>
    public const double GapShare = 0.5;

    /// <summary>Fewer black pixels than this in a costume's cels aren't enough to tell (a costume with a speck of black).</summary>
    public const int MinBlack = 16;

    private readonly Dictionary<string, ScummBlock> _costumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AkosData> _parsed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The costumes of the game under <paramref name="root"/>, by their folder (rooms/&lt;room&gt;/costumes/akos_&lt;offset&gt;).</summary>
    public SeeThroughBlack(ScummBlock root)
    {
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
            foreach (var akos in lflf.Children.Where(c => c.Tag == ScummTag.AKOS))
                if (CostumeCelMods.FolderOf(akos) is { } f) _costumes.TryAdd(f.Replace('\\', '/'), akos);
    }

    /// <summary>What a costume folder's check found: its game cels' black pixels, those its hi-res cels leave see-through, and whether that's most of them.</summary>
    public sealed record Found(int Black, int Gaps)
    {
        /// <summary>Made from the export that made black see-through: enough black, most of it a gap.</summary>
        public bool MadeSeeThrough => Black >= MinBlack && Gaps >= Black * GapShare;
    }

    /// <summary>A costume folder's costume (a mod's rooms/&lt;room&gt;/costumes/akos_&lt;offset&gt;), or null when the game has none by that name.</summary>
    private AkosData Costume(string costumeDir)
    {
        string full = Path.GetFullPath(costumeDir).TrimEnd(Path.DirectorySeparatorChar);
        string akos = Path.GetFileName(full), costumes = Path.GetDirectoryName(full), room = Path.GetDirectoryName(costumes);
        if (!string.Equals(Path.GetFileName(costumes), "costumes", StringComparison.OrdinalIgnoreCase)) return null;
        string key = $"rooms/{Path.GetFileName(room)}/costumes/{akos}";
        lock (_parsed)
        {
            if (_parsed.TryGetValue(key, out var d)) return d;
            d = _costumes.TryGetValue(key, out var block) ? AkosParser.Parse(block) : null;
            _parsed[key] = d;
            return d;
        }
    }

    /// <summary>The locals of <paramref name="d"/> that draw global 0 (a local-index costume's; none for a passthrough one, whose black is a room colour).</summary>
    public static bool[] BlackLocals(AkosData d)
    {
        var black = new bool[256];
        if (d == null || d.IsPassthroughPalette) return black;
        var akpl = d.Palette.Span;
        for (int l = 0; l < akpl.Length && l < 256; l++) black[l] = l != d.TransparentIndex && akpl[l] == 0;
        return black;
    }

    private readonly Dictionary<AkosData, bool> _drawsBlack = [];

    /// <summary>
    /// Whether the folder's costume draws black through a local colour (a cel has a pixel of it, not just its AKPL an entry),
    /// so its hi-res cels may have been made with gaps.
    /// </summary>
    public bool DrawsBlack(string costumeDir)
    {
        if (Costume(costumeDir) is not { } d) return false;
        lock (_drawsBlack)
            if (_drawsBlack.TryGetValue(d, out bool known)) return known;
        bool draws = DrawsBlack(d);
        lock (_drawsBlack) _drawsBlack[d] = draws;
        return draws;
    }

    /// <summary>Whether a cel of <paramref name="d"/> has a pixel of a local colour that draws global 0.</summary>
    public static bool DrawsBlack(AkosData d)
    {
        var black = BlackLocals(d);
        if (!black.Any(b => b)) return false;
        for (int cel = 0; cel < d.CelOffsets.Length; cel++)
            if (AkosDecoders.DecodeCel(d, cel, default) is { } surface)
                foreach (byte v in surface.Pixels)
                    if (black[v]) return true;
        return false;
    }

    /// <summary>
    /// The check of <paramref name="pack"/>, the costume folder <paramref name="costumeDir"/>'s pack: each hi-res cel's
    /// game-pixel cover (worked out again from its pixels when the pack's is out of date), placed by the folder's
    /// meta.json offsets, against its game cel's black pixels. Null when the folder's costume draws no black.
    /// </summary>
    public Found Check(string costumeDir, ModPack pack) => Check(Costume(costumeDir), costumeDir, pack);

    /// <inheritdoc cref="Check(string, ModPack)"/>
    /// <remarks><paramref name="d"/> is the folder's costume.</remarks>
    public static Found Check(AkosData d, string costumeDir, ModPack pack)
    {
        if (d == null) return null;
        var black = BlackLocals(d);
        if (!black.Any(b => b)) return null;
        // Null, as for none, when no cel draws it: an AKPL entry nothing uses.
        var offsets = CostumeCelMods.ReadOffsets(costumeDir, null);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int blackPixels = 0, gaps = 0;
        foreach (var e in pack.Entries)
        {
            // The first image by a name is the one the game reads.
            if (!seen.Add(e.Name) || e.Scale <= 1 || !e.Name.StartsWith("cel_", StringComparison.OrdinalIgnoreCase)) continue;
            string stem = Path.GetFileNameWithoutExtension(e.Name);
            if (!int.TryParse(stem.AsSpan(4), out int number) || AkosDecoders.DecodeCel(d, number, default) is not { } game) continue;
            var (x0, y0, over) = offsets.GetValueOrDefault(stem);
            var small = ModPack.Small(e, e.Scale, over) ?? DownScaled(e, over);
            for (int y = 0; y < game.Height; y++)
                for (int x = 0; x < game.Width; x++)
                {
                    if (!black[game.Pixels[y * game.Pitch + x]]) continue;
                    blackPixels++;
                    int sx = x - (x0 ?? 0), sy = y - (y0 ?? 0);
                    if (sx < 0 || sy < 0 || sx >= small.Width || sy >= small.Height || !small.Covers[sy * small.Width + sx]) gaps++;
                }
        }
        return blackPixels == 0 ? null : new Found(blackPixels, gaps);
    }

    private static CostumeCelMods.Small DownScaled(ModPack.Entry e, bool over)
    {
        var argb = ModPack.Pixels(e);
        if (e.TidyOnRead) ModSheets.TidyAlpha(argb);
        var erased = over ? ModOverlay.TakeErased(argb) : null;
        return CostumeCelMods.DownScale(argb, e.Width, e.Height, e.Scale, erased);
    }
}
