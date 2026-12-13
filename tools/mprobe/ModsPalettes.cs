using System;
using System.Linq;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;

/// <summary>
/// <c>mprobe mods --palettes ROOM</c>: which of the room's palettes each hi-res mod object image was made in. Each image of
/// each object the enabled hi-res mods have is averaged down to game pixels and held to the game's image in every palette
/// of the room: the mean distance (RGB, over the game's opaque pixels) for each, the closest marked, against the palette
/// MMUCS draws and tints it from (<see cref="MMUCS.Player.Rooms.RoomSceneBuilder.PaletteOf"/>). A picture made in a palette
/// other than that one shows in the wrong colours: drawn as made in the Room viewer, tinted from the wrong colours in the game.
/// </summary>
internal static class ModsPalettes
{
    public static int Run(ScummBlock root, string gameFile, string roomArg)
    {
        if (roomArg == "all") return All(root);
        var room = root.FindChildrenRecursive(ScummTag.LFLF)
            .Select(l => RoomModel.TryCreate(l, out var r) ? r : null)
            .FirstOrDefault(r => r != null && (int.TryParse(roomArg, out int n) ? r.RoomNo == n : ScummExporters.RoomFolderName(r).Contains(roomArg, StringComparison.OrdinalIgnoreCase)));
        if (room == null) { Console.Error.WriteLine($"mods --palettes: no room {roomArg}"); return 2; }
        var mods = HiResMods.Load(gameFile);
        int palettes = Math.Max(1, room.PaletteCount);
        Console.WriteLine($"room {room.RoomNo} {ScummExporters.RoomFolderName(room)}: {palettes} palettes; hi-res mods {string.Join(", ", mods.Mods)}");
        int off = 0;
        foreach (var obj in room.Objects)
        {
            for (int f = 0; f < obj.ImageCount; f++)
            {
                if (mods.Object(room, obj, f) is not { } image) continue;
                var png = ModSheets.Load(image.File);
                var argb = png.ToArgb();
                int s = image.Scale, used = MMUCS.Player.Rooms.RoomSceneBuilder.PaletteOf(room, obj);
                var dist = new double[palettes];
                int counted = 0;
                for (int p = 0; p < palettes; p++)
                {
                    var game = ObimCache.GetCachedObimAsync(obj.Block, f, p, bakeImage: true, default).GetAwaiter().GetResult().ExecutedImage;
                    if (game == null) continue;
                    double sum = 0;
                    int n = 0;
                    for (int y = 0; y < game.Height && (y + 1) * s <= png.Height; y++)
                    for (int x = 0; x < game.Width && (x + 1) * s <= png.Width; x++)
                    {
                        int g = (y * game.Width + x) * 4;
                        if (game.Data[g + 3] < 255) continue;
                        long r = 0, gr = 0, b = 0, w = 0;
                        for (int dy = 0; dy < s; dy++)
                        for (int dx = 0; dx < s; dx++)
                        {
                            uint c = argb[(y * s + dy) * png.Width + x * s + dx];
                            long a = c >> 24;
                            r += ((c >> 16) & 0xFF) * a; gr += ((c >> 8) & 0xFF) * a; b += (c & 0xFF) * a; w += a;
                        }
                        if (w == 0) continue;
                        double dr = r / (double)w - game.Data[g], dg = gr / (double)w - game.Data[g + 1], db = b / (double)w - game.Data[g + 2];
                        sum += Math.Sqrt(dr * dr + dg * dg + db * db);
                        n++;
                    }
                    dist[p] = n == 0 ? double.NaN : sum / n;
                    counted = Math.Max(counted, n);
                }
                int best = Enumerable.Range(0, palettes).Where(p => !double.IsNaN(dist[p])).DefaultIfEmpty(-1).MinBy(p => p < 0 ? 0 : dist[p]);
                bool wrong = best >= 0 && best != used && palettes > 1;
                if (wrong) off++;
                Console.WriteLine($"  {ScummExporters.ObjectFrameFile(obj, f)}: " +
                                  string.Join(", ", Enumerable.Range(0, palettes).Select(p => $"palette {p} {dist[p]:0.0}{(p == best ? "*" : "")}")) +
                                  $"; drawn from palette {used}{(wrong ? $"  ← made in palette {best}" : "")}  ({counted} game pixels)");
            }
        }
        Console.WriteLine($"{off} images made in another palette than MMUCS draws them from");
        return 0;
    }

    /// <summary><c>--palettes all</c>: every object of the game MMUCS draws in a palette other than its room's 0, to compare before and after a change to <see cref="RoomPalettes"/>.</summary>
    private static int All(ScummBlock root)
    {
        int n = 0;
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            if (!RoomModel.TryCreate(lflf, out var room)) continue;
            foreach (var obj in room.Objects)
                if (MMUCS.Player.Rooms.RoomSceneBuilder.PaletteOf(room, obj) is int p and > 0)
                {
                    Console.WriteLine($"{ScummExporters.RoomFolderName(room)} {obj.Name}: palette {p}");
                    n++;
                }
        }
        Console.WriteLine($"{n} objects in a palette other than 0");
        return 0;
    }
}
