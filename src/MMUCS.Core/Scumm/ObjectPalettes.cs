using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;

/// <summary>
/// Finds a mod's hi-res object images made from an export that gave an object the wrong palette: before 2026-12-13 the
/// export drew a 640-wide object in its room's palette 1 and every other in palette 0, whatever the scripts show it in
/// (<see cref="RoomPalettes"/>). Where the two differ (stancrpt's desk and paper, shown in palette 1; the credits' pages
/// 3–6, in palettes 2–5) an upscale of that export has the wrong colours. A pack made since is <see cref="ModPack"/>
/// version 4; an older objects pack is checked as it's packed again (<see cref="ModPacker.Pack"/>): each such image
/// averaged down to game pixels and held to the game's image in the palette the old export used and in the one it's
/// shown in. Nearer the old one, it was made from that export and is taken out to be upscaled again; else it's kept.
/// </summary>
public sealed class ObjectPalettes
{
    private readonly Dictionary<string, RoomModel> _rooms = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The rooms of the game under <paramref name="root"/>, by their objects folder (rooms/&lt;room&gt;/objects).</summary>
    public ObjectPalettes(ScummBlock root)
    {
        foreach (var (_, room, _, baseName) in ScummExporters.RoomFolders(root))
            _rooms.TryAdd($"rooms/{baseName}/objects", room);
    }

    /// <summary>An image made from the old export: its file, the palette it was made in and the one it's shown in, and how far it is from each (mean RGB distance).</summary>
    public sealed record Wrong(string Name, int MadeIn, int Shown, double FromMadeIn, double FromShown);

    /// <summary>The palette the export before 2026-12-13 drew <paramref name="obj"/> in: 1 for a 640-wide object, else 0.</summary>
    public static int OldExportPalette(RoomModel room, RoomObject obj) => Math.Clamp(obj.Width == 640 ? 1 : 0, 0, Math.Max(0, room.PaletteCount - 1));

    /// <summary>The palette the game shows <paramref name="obj"/> in, which the export draws it in now.</summary>
    public static int Shown(RoomModel room, RoomObject obj) => Math.Clamp(RoomPalettes.For(room.Lflf).Object(room, obj), 0, Math.Max(0, room.PaletteCount - 1));

    /// <summary>The objects of <paramref name="room"/> with images the old export drew in another palette than the game shows them in.</summary>
    public static IEnumerable<(RoomObject Obj, int Old, int Shown)> Changed(RoomModel room) =>
        room == null || room.PaletteCount <= 1 ? []
            : room.Objects.Where(o => o.ImageCount > 0).Select(o => (o, OldExportPalette(room, o), Shown(room, o))).Where(c => c.Item2 != c.Item3);

    /// <summary>The room of an objects folder (a mod's rooms/&lt;room&gt;/objects), or null when the game has none by that name.</summary>
    private RoomModel Room(string objectsDir)
    {
        string full = Path.GetFullPath(objectsDir).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(Path.GetFileName(full), "objects", StringComparison.OrdinalIgnoreCase)) return null;
        return _rooms.GetValueOrDefault($"rooms/{Path.GetFileName(Path.GetDirectoryName(full))}/objects");
    }

    /// <summary>Whether the folder's room has objects the old export drew in the wrong palette, so its hi-res images may have been made in it.</summary>
    public bool Affects(string objectsDir) => Changed(Room(objectsDir)).Any();

    /// <summary>
    /// The images of <paramref name="pack"/>, the objects folder <paramref name="objectsDir"/>'s pack, made from the old
    /// export in the wrong palette; null when its room has no object the old export drew in another palette.
    /// </summary>
    public IReadOnlyList<Wrong> Check(string objectsDir, ModPack pack) => Check(Room(objectsDir), pack);

    /// <inheritdoc cref="Check(string, ModPack)"/>
    /// <remarks><paramref name="room"/> is the folder's room.</remarks>
    public static IReadOnlyList<Wrong> Check(RoomModel room, ModPack pack)
    {
        var changed = Changed(room).ToList();
        if (changed.Count == 0) return null;
        var first = new Dictionary<string, ModPack.Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in pack.Entries) first.TryAdd(e.Name, e); // the first by a name is the one the game reads
        var wrong = new List<Wrong>();
        foreach (var (obj, old, shown) in changed)
            for (int f = 0; f < obj.ImageCount; f++)
            {
                string name = ScummExporters.ObjectFrameFile(obj, f);
                if (!first.TryGetValue(name, out var e)) continue;
                var argb = ModPack.Pixels(e);
                if (e.TidyOnRead) ModSheets.TidyAlpha(argb);
                double fromOld = Distance(argb, e.Width, e.Height, e.Scale, Game(obj, f, old)),
                       fromShown = Distance(argb, e.Width, e.Height, e.Scale, Game(obj, f, shown));
                if (fromOld < fromShown) wrong.Add(new Wrong(name, old, shown, fromOld, fromShown));
            }
        return wrong;
    }

    private static RgbaImage Game(RoomObject obj, int frame, int palette) =>
        ObimCache.GetCachedObimAsync(obj.Block, frame, palette, bakeImage: true, default).GetAwaiter().GetResult().ExecutedImage;

    /// <summary>
    /// How far a hi-res image (<paramref name="argb"/>, at <paramref name="scale"/>) is from <paramref name="game"/>: each
    /// game pixel's block averaged by alpha, the mean RGB distance over the game's opaque pixels. Infinity when none count.
    /// </summary>
    public static double Distance(uint[] argb, int width, int height, int scale, RgbaImage game)
    {
        if (game == null) return double.PositiveInfinity;
        double sum = 0;
        int n = 0;
        for (int y = 0; y < game.Height && (y + 1) * scale <= height; y++)
            for (int x = 0; x < game.Width && (x + 1) * scale <= width; x++)
            {
                int g = (y * game.Width + x) * 4;
                if (game.Data[g + 3] < 255) continue;
                long r = 0, gr = 0, b = 0, w = 0;
                for (int dy = 0; dy < scale; dy++)
                    for (int dx = 0; dx < scale; dx++)
                    {
                        uint c = argb[(y * scale + dy) * width + x * scale + dx];
                        long a = c >> 24;
                        r += ((c >> 16) & 0xFF) * a; gr += ((c >> 8) & 0xFF) * a; b += (c & 0xFF) * a; w += a;
                    }
                if (w == 0) continue;
                double dr = r / (double)w - game.Data[g], dg = gr / (double)w - game.Data[g + 1], db = b / (double)w - game.Data[g + 2];
                sum += Math.Sqrt(dr * dr + dg * dg + db * db);
                n++;
            }
        return n == 0 ? double.PositiveInfinity : sum / n;
    }
}

/// <summary>
/// The checks for a mod's hi-res images made from an export before one of its fixes, read from the loaded game: costume
/// cels with the palette's black see-through (<see cref="SeeThroughBlack"/>, pack version 3) and object images in the
/// wrong palette (<see cref="ObjectPalettes"/>, version 4). Packing (<see cref="ModPacker"/>), copying at a lower scale
/// and the upscaler (<see cref="ModUpscaler"/>) take those out or do them again.
/// </summary>
public sealed class ExportFixes(ScummBlock root)
{
    public SeeThroughBlack Black { get; } = new(root);
    public ObjectPalettes Palettes { get; } = new(root);
}
