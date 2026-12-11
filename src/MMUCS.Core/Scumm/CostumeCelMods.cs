using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;

/// <summary>
/// Costume cels from the mods (<see cref="GameMods"/>): a PNG where the export writes a costume's cel,
/// "rooms/&lt;room&gt;/costumes/akos_&lt;offset&gt;/cel_&lt;NNN&gt;.png" in a mod, is drawn in place of that cel
/// (<see cref="AkosData.ModCels"/>). It can be any size; the costume folder's one meta.json says where each
/// cel's top-left is from the game cel's, by file name:
/// <code>
/// { "cels": { "cel_037": { "x": -13, "y": -3 }, "cel_048": { "x": -13, "y": 0 } } }
/// </code>
/// (a cel it doesn't list goes at the game cel's corner; <c>mprobe mods --place</c> works the offsets out).
/// The PNG is taken into the costume's own colours, so the actor's colours, shadows and scaling apply as to
/// the game's: an opaque pixel is the costume colour nearest it; a dark pixel at least a fifth opaque (the
/// export's 40% black) is the costume's shadow colour (the one the game cel uses most); anything fainter, or
/// a pale see-through pixel under half opaque, is transparent. A cel whose entry has <c>"base": "game"</c>
/// (<c>{ "x": -13, "y": 0, "base": "game" }</c>) is drawn over the game's cel (<see cref="ModOverlay"/>) instead of
/// in place of it, so its PNG need only hold the pixels its author drew. The first enabled mod by name with a cel wins.
/// A costume folder's sprite sheets (<see cref="ModSheets"/>, "sheet.png" with its "sheet.sheet.json" as the export writes
/// them) give the cels they hold that the folder has no PNG of, at the sheet's own scale (its size over its layout's: a
/// ×2 sheet in a ×4 mod gives ×2 cels; over 1, hi-res cels even in a palette mod).
/// <para>
/// A hi-res mod (mod.json's <c>"scale"</c> over 1, <see cref="HiResMods"/>) has its cels in the same place, at its scale: the
/// PNG is the cel's area in game pixels times the scale, and meta.json's offsets are still in game pixels (whole ones: the
/// PNG's top-left sits on a game pixel's). Its cel is brought down to game pixels (<see cref="DownScale"/>) and taken into
/// the costume's colours as above, so it places, hit-tests and shades as a palette cel does and every view but the game's
/// draws that; the game view draws the PNG itself (<see cref="AkosModCel.HiRes"/>). As with backgrounds and object images,
/// a hi-res mod's cel comes before any palette mod's (the hi-res mods first, by name, then the palette mods, by name), and
/// a cel no hi-res mod has is the palette mods' as before.
/// </para>
/// </summary>
public sealed class CostumeCelMods
{
    private const string MetaFile = "meta.json";
    private readonly List<GameMods.Mod> _mods = [];

    /// <summary>The enabled mods that have a rooms/ folder (folder names): the hi-res ones first, then the palette ones.</summary>
    public List<string> Mods { get; } = [];

    /// <summary>What couldn't be read: a broken mod.json or meta.json, a PNG that won't decode.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>The costume cels in the mods beside <paramref name="gameFile"/>; none without a mods folder.</summary>
    public static CostumeCelMods Load(string gameFile)
    {
        var mods = new CostumeCelMods();
        foreach (var mod in GameMods.Load(gameFile, mods.Problems))
        {
            if (!mod.Enabled || !Directory.Exists(Path.Combine(mod.Folder, "rooms"))) continue;
            mods._mods.Add(mod);
        }
        // A hi-res mod's cel comes before a palette mod's, as its backgrounds and object images do (GameMods gives them by name).
        mods._mods.Sort((a, b) => (b.Scale > 1).CompareTo(a.Scale > 1));
        mods.Mods.AddRange(mods._mods.Select(m => m.Name));
        return mods;
    }

    /// <summary>A costume's folder from a mod's: rooms/&lt;its room&gt;/costumes/akos_&lt;offset&gt;, or null when it isn't in a room.</summary>
    public static string FolderOf(ScummBlock akos)
    {
        if (akos?.FindParent(ScummTag.LFLF) is not { } lflf) return null;
        int roomNo = 0;
        string name = null;
        if (lflf.GetMetaDataDict() is { } meta)
        {
            if (meta.TryGetValue(MetaValue.From(ScummMeta.LFLF.roomNo), out var no)) roomNo = (int)no;
            if (meta.TryGetValue(MetaValue.From(ScummMeta.LFLF.roomName), out var nm)) name = (string)nm;
        }
        long roomOffset = lflf.FindChild(ScummTag.ROOM)?.Offset ?? lflf.Offset;
        return Path.Combine("rooms", ScummExporters.RoomFolderName(roomNo, name, roomOffset), "costumes", ScummExporters.CostumeFolderName(akos));
    }

    /// <summary>
    /// A mod cel found: the mod, its PNG, the offset meta.json gives (null: none), whether it's drawn over the game's, and the
    /// mod's scale (over 1: a hi-res cel).
    /// </summary>
    public sealed record Cel(string Mod, int Number, string File, int? X, int? Y, bool OverGame = false, int Scale = 1);

    /// <summary>The cels the mods have for the costume in <paramref name="akos"/>, by cel number (the first mod's for each).</summary>
    public Dictionary<int, Cel> Find(ScummBlock akos)
    {
        var cels = new Dictionary<int, Cel>();
        if (_mods.Count == 0 || FolderOf(akos) is not { } relative) return cels;
        foreach (var mod in _mods)
        {
            string dir = Path.Combine(mod.Folder, relative);
            if (!Directory.Exists(dir)) continue;
            var offsets = ReadOffsets(mod, dir);
            foreach (var file in Directory.EnumerateFiles(dir, "cel_*.png").Order(StringComparer.Ordinal))
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (!int.TryParse(stem.AsSpan(4), out int number) || cels.ContainsKey(number)) continue;
                var (X, Y, OverGame) = offsets.GetValueOrDefault(stem);
                cels[number] = new Cel(mod.Name, number, file, X, Y, OverGame, Math.Max(1, mod.Scale));
            }
            // The cels its sheets hold, where it has no PNG of its own: found at their own paths (ModSheets reads them).
            var sheets = ModSheets.In(dir);
            foreach (string problem in sheets.Problems) AddProblem($"{mod.Name}: {relative.Replace('\\', '/')}/{problem}");
            foreach (var (name, frame) in sheets.Frames.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                string stem = Path.GetFileNameWithoutExtension(name);
                if (!stem.StartsWith("cel_", StringComparison.Ordinal) || !int.TryParse(stem.AsSpan(4), out int number) || cels.ContainsKey(number)) continue;
                // At the sheet's own scale (its size over its layout's), whatever the mod's.
                var (X, Y, OverGame) = offsets.GetValueOrDefault(stem);
                cels[number] = new Cel(mod.Name, number, Path.Combine(dir, name), X, Y, OverGame, frame.Scale);
            }
        }
        return cels;
    }

    /// <summary>Adds a problem once: <see cref="Find"/> runs for a costume each time it's read.</summary>
    private void AddProblem(string problem)
    {
        lock (Problems) if (!Problems.Contains(problem)) Problems.Add(problem);
    }

    /// <summary>
    /// Saves cels' offsets (by file name, "cel_037") to the meta.json of the costume folder
    /// <paramref name="folder"/>, keeping the other cels and fields it has.
    /// </summary>
    public static void SaveOffsets(string folder, IReadOnlyDictionary<string, (int X, int Y)> offsets, bool? overGame = null)
    {
        string meta = Path.Combine(folder, MetaFile);
        var root = GameMods.ReadForEdit(meta);
        if (root["cels"] is not System.Text.Json.Nodes.JsonObject cels) root["cels"] = cels = [];
        foreach (var (name, at) in offsets)
        {
            // The entry's other fields ("base") stay.
            string key = Path.GetFileNameWithoutExtension(name);
            if (cels[key] is not System.Text.Json.Nodes.JsonObject entry) cels[key] = entry = [];
            entry["x"] = at.X;
            entry["y"] = at.Y;
            if (overGame == true) entry["base"] = "game";
            else if (overGame == false) entry.Remove("base");
        }
        // In cel order, so the file reads like the folder.
        var sorted = cels.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, kv.Value?.DeepClone())).ToList();
        cels.Clear();
        foreach (var (key, value) in sorted) cels[key] = value;
        GameMods.WriteEdited(meta, root);
    }

    /// <summary>The costume folder's meta.json offsets by cel file name ("cel_037").</summary>
    private Dictionary<string, (int? X, int? Y, bool OverGame)> ReadOffsets(GameMods.Mod mod, string dir) =>
        ReadOffsets(dir, problem => { lock (Problems) Problems.Add($"{mod.Name}: {problem}"); });

    /// <summary>The costume folder <paramref name="dir"/>'s meta.json offsets by cel file name ("cel_037"); <paramref name="problem"/> hears a broken one.</summary>
    internal static Dictionary<string, (int? X, int? Y, bool OverGame)> ReadOffsets(string dir, Action<string> problem)
    {
        var offsets = new Dictionary<string, (int?, int?, bool)>(StringComparer.OrdinalIgnoreCase);
        string meta = Path.Combine(dir, MetaFile);
        if (!File.Exists(meta)) return offsets;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meta), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("cels", out var cels) || cels.ValueKind != JsonValueKind.Object) return offsets;
            foreach (var p in cels.EnumerateObject())
            {
                int? Int(string name) => p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty(name, out var v) && v.TryGetInt32(out int n) ? n : null;
                bool over = p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("base", out var b) &&
                            b.ValueKind == JsonValueKind.String && b.GetString() == "game";
                offsets[Path.GetFileNameWithoutExtension(p.Name)] = (Int("x"), Int("y"), over);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            problem?.Invoke($"{Path.Combine(Path.GetFileName(dir), MetaFile)}: {ex.Message}");
        }
        return offsets;
    }

    /// <summary>
    /// Puts the mods' cels for <paramref name="akos"/> into <paramref name="d"/> (its <see cref="AkosData.ModCels"/>),
    /// or clears them when the mods have none. <paramref name="d"/>'s colours (<see cref="AkosData.ResolvedColors"/>)
    /// must be the room palette's, as the parser leaves them.
    /// </summary>
    public void Apply(AkosData d, ScummBlock akos)
    {
        if (d == null) return;
        var found = Find(akos);
        if (found.Count == 0) { d.ModCels = null; return; }
        var cels = new System.Collections.Concurrent.ConcurrentDictionary<int, AkosModCel>();
        // A sheet's cels together, each sheet's picture decoded once (a hi-res costume's sheets are some 50 MB each decoded, too
        // many to keep), and the sheets on several cores: a costume of 700 cels on 20 sheets is read in a few seconds, not twenty.
        // A packed cel is read on its own (it's no sheet to decode), so each is its own group.
        var bySheet = found.Values.Where(c => c.Number < d.CelOffsets.Length)
            .GroupBy(c => ModSheets.Find(c.File) is { Packed: null } frame ? frame.Picture : c.File, StringComparer.OrdinalIgnoreCase).ToList();
        System.Threading.Tasks.Parallel.ForEach(bySheet, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Workers }, sheet =>
        {
            foreach (var cel in sheet)
            {
                try { cels[cel.Number] = Read(d, cel); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or IndexOutOfRangeException)
                {
                    lock (Problems) Problems.Add($"{cel.Mod}: {Path.GetFileName(cel.File)}: {ex.Message}");
                }
            }
        });
        // In cel order, as the cels were found: a view going through them goes through the sheets in turn.
        d.ModCels = cels.IsEmpty ? null : cels.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>How many of a costume's sheets <see cref="Apply"/> reads at once: half the cores, up to 4 (each holds a sheet's picture).</summary>
    private static int Workers => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>Whether the mods have any cel for the costume in <paramref name="akos"/>.</summary>
    public bool Has(ScummBlock akos) => _mods.Count > 0 && Find(akos).Count > 0;

    /// <summary>
    /// <paramref name="cel"/>'s PNG as the costume in <paramref name="d"/> draws it: in its own colours, at its offset,
    /// over the game's cel when it's <see cref="Cel.OverGame"/>. It throws when the PNG won't read.
    /// </summary>
    public static AkosModCel Read(AkosData d, Cel cel)
    {
        var game = AkosDecoders.DecodeCel(d, cel.Number, default);
        uint[] argb;
        int width, height;
        bool[] erased;
        AkosHiResCel hiRes = null;
        // A packed hi-res cel has its game-pixel cel worked out already (ModPack): its hi-res pixels aren't decoded here.
        if (cel.Scale > 1 && !File.Exists(cel.File) && ModSheets.Find(cel.File) is { Packed: { } packed } && ModPack.Small(packed, cel.Scale, cel.OverGame) is { } done)
        {
            hiRes = new AkosHiResCel(cel.File, cel.Scale, done.Width, done.Height, done.Covers, done.Shadow);
            (argb, width, height, erased) = (done.Argb, done.Width, done.Height, done.Erased);
        }
        else
        {
            var png = ModSheets.Load(cel.File);
            argb = png.ToArgb();
            (width, height) = (png.Width, png.Height);
            erased = cel.OverGame ? ModOverlay.TakeErased(argb) : null;
            if (cel.Scale > 1)
            {
                var small = DownScale(argb, width, height, cel.Scale, erased);
                hiRes = new AkosHiResCel(cel.File, cel.Scale, small.Width, small.Height, small.Covers, small.Shadow);
                (argb, width, height, erased) = (small.Argb, small.Width, small.Height, small.Erased);
            }
        }
        var surface = Quantize(d, argb, width, height, game);
        var placed = new AkosModCel(surface, cel.X ?? 0, cel.Y ?? 0, cel.File, HiRes: hiRes);
        return cel.OverGame && game != null
            ? (placed with { Overlay = new AkosModOverlay(surface, game, cel.X ?? 0, cel.Y ?? 0, d.TransparentIndex, erased) }).MovedTo(cel.X ?? 0, cel.Y ?? 0)
            : placed;
    }

    /// <summary>
    /// The version of <see cref="DownScale"/>'s rules: a pack's game-pixel cels (<see cref="ModPack.Small"/>) worked out by
    /// another are worked out again. Up it when <see cref="DownScale"/>, <see cref="Kind"/> or <see cref="ModOverlay.TakeErased"/> change.
    /// </summary>
    public const int DownScaleVersion = 1;

    /// <summary>A hi-res cel brought down to game pixels: its ARGB pixels and size, the game pixels it covers, its shadow and those that erase.</summary>
    public sealed record Small(uint[] Argb, int Width, int Height, bool[] Covers, bool[] Shadow, bool[] Erased);

    /// <summary>
    /// A hi-res cel's ARGB pixels (<paramref name="width"/>×<paramref name="height"/>, <paramref name="scale"/> to a game pixel)
    /// in game pixels, each from its <paramref name="scale"/>×<paramref name="scale"/> block (a block past the PNG's edge counts
    /// what it has as see-through): opaque in the average colour of its opaque pixels when at least half of the block is
    /// opaque; the palette import's 40% black (the costume's shadow) when it has no opaque pixel and at least half of it is
    /// shadow (dark and part see-through, a fifth opaque or more); else see-through. A thin line is see-through here but is
    /// still drawn in the PNG; an outline's soft edge (dark, part see-through, beside opaque pixels) isn't taken for shadow.
    /// With <paramref name="erased"/> (an overlay's erasing pixels) a block at least half of them erases.
    /// </summary>
    public static Small DownScale(uint[] argb, int width, int height, int scale, bool[] erased = null)
    {
        int w = (width + scale - 1) / scale, h = (height + scale - 1) / scale, n = scale * scale;
        var small = new uint[w * h];
        var covers = new bool[w * h];
        var shadow = new bool[w * h];
        bool[] smallErased = null;
        for (int by = 0; by < h; by++)
            for (int bx = 0; bx < w; bx++)
            {
                int opaque = 0, shade = 0, gone = 0;
                long r = 0, g = 0, b = 0;
                for (int y = by * scale; y < Math.Min(height, (by + 1) * scale); y++)
                    for (int x = bx * scale; x < Math.Min(width, (bx + 1) * scale); x++)
                    {
                        int i = y * width + x;
                        if (erased != null && erased[i]) { gone++; continue; }
                        uint c = argb[i];
                        switch (Kind(c))
                        {
                            case PixelKind.Opaque:
                                opaque++;
                                r += (c >> 16) & 0xFF; g += (c >> 8) & 0xFF; b += c & 0xFF;
                                break;
                            case PixelKind.Shadow: shade++; break;
                        }
                    }
                int o = by * w + bx;
                if (opaque * 2 >= n)
                {
                    small[o] = 0xFF000000u | (uint)(r / opaque) << 16 | (uint)(g / opaque) << 8 | (uint)(b / opaque);
                    covers[o] = true;
                }
                else if (opaque == 0 && shade * 2 >= n)
                {
                    small[o] = ShadowArgb;
                    shadow[o] = true;
                }
                else if (gone * 2 >= n) (smallErased ??= new bool[w * h])[o] = true;
            }
        return new Small(small, w, h, covers, shadow, smallErased);
    }

    /// <summary>The palette import's shadow pixel: black, 40% opaque (an export's shadow).</summary>
    private const uint ShadowArgb = 0x66000000;

    private enum PixelKind { Clear, Opaque, Shadow }

    /// <summary>How the palette import (<see cref="Quantize"/>) reads an ARGB pixel: a colour, the costume's shadow, or nothing.</summary>
    private static PixelKind Kind(uint c)
    {
        uint alpha = c >> 24;
        if (alpha == 0) return PixelKind.Clear;
        if (alpha == 255) return PixelKind.Opaque;
        int r = (int)(c >> 16) & 0xFF, g = (int)(c >> 8) & 0xFF, b = (int)c & 0xFF;
        bool dark = r < 48 && g < 48 && b < 48;
        if (dark) return alpha >= 51 ? PixelKind.Shadow : PixelKind.Clear;
        return alpha >= 128 ? PixelKind.Opaque : PixelKind.Clear;
    }

    /// <summary>
    /// A hi-res cel's PNG as the game view draws it (RGBA, unpremultiplied): as its author drew it, but for the part-see-through
    /// pixels in the game pixels that are its shadow (<see cref="AkosHiResCel.Shadow"/>), which are left out for the game's
    /// shadow to draw; and an overlay's erasing pixels left out. It throws when the PNG won't read.
    /// </summary>
    public static RgbaImage HiResPixels(AkosHiResCel cel)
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

    /// <summary>
    /// A mod cel PNG that holds the whole cel (the game's pixels as well as its author's) as an overlay on the game's
    /// cel (<see cref="ModOverlay.Strip"/>), compared where its offset <paramref name="x"/>,<paramref name="y"/> puts it
    /// (the overlay's offset is that moved by the result's ShiftX/ShiftY);
    /// null when there's no such cel or the PNG won't read. <paramref name="d"/>'s colours must be the room palette's.
    /// </summary>
    public static ModOverlay.Stripped Strip(AkosData d, int number, string file, int x, int y)
    {
        if (d == null || number < 0 || number >= d.CelOffsets.Length) return null;
        PngImage png;
        try { png = ModSheets.Load(file); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or IndexOutOfRangeException) { return null; }
        var game = AkosDecoders.DecodeCel(d, number, default);
        if (game == null) return null;
        var argb = png.ToArgb();
        var modded = Quantize(d, argb, png.Width, png.Height, game);
        return ModOverlay.Strip(argb, modded, game, -x, -y, d.TransparentIndex);
    }

    /// <summary>
    /// ARGB pixels as the costume's own indices (see the class summary); <paramref name="game"/> (the game's cel,
    /// or null) picks the shadow colour. The game's fixed colours (0 and 8–23, <see cref="FixedColours"/>) are left out
    /// unless the game's cel draws in them, as the engine's own nearest-colour search leaves them out: the scripts' fades
    /// leave them lit, so a pixel matched to one would stay lit in a fade, over a hi-res cel too, whose tint follows them.
    /// </summary>
    /// <summary>The colours below this the game keeps for itself (v8: 0–23, ScummVM <c>remapPaletteColor</c>'s search starts after them).</summary>
    public const int FixedColours = 24;

    internal static IndexedSurface Quantize(AkosData d, uint[] argb, int width, int height, IndexedSurface game)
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
            if (global < FixedColours && !drawn[l]) continue;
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

    /// <summary>
    /// Where the game's cel sits in a mod's (its top-left from the mod cel's, negated: the mod cel's offset), found by
    /// trying every place it fits and counting the pixels that match, with the share of the game cel's pixels that
    /// match there; null when it doesn't fit in the mod's at all.
    /// </summary>
    public static (int X, int Y, double Share)? Place(IndexedSurface game, IndexedSurface mod, byte transparent)
    {
        if (game == null || mod == null || game.Width > mod.Width || game.Height > mod.Height) return null;
        int opaque = 0;
        for (int i = 0; i < game.Height; i++)
            for (int j = 0; j < game.Width; j++)
                if (game.Pixels[i * game.Pitch + j] != transparent) opaque++;
        if (opaque == 0) return null;
        (int X, int Y)? best = null;
        int bestScore = -1;
        for (int y = 0; y <= mod.Height - game.Height; y++)
            for (int x = 0; x <= mod.Width - game.Width; x++)
            {
                int score = 0;
                for (int i = 0; i < game.Height; i++)
                    for (int j = 0; j < game.Width; j++)
                    {
                        byte v = game.Pixels[i * game.Pitch + j];
                        if (v != transparent && mod.Pixels[(y + i) * mod.Pitch + x + j] == v) score++;
                    }
                if (score > bestScore) { bestScore = score; best = (-x, -y); }
            }
        return best is { } at ? (at.X, at.Y, bestScore / (double)opaque) : null;
    }

    /// <summary>
    /// The share of the game cel's pixels the mod's has where an offset of <paramref name="offsetX"/>,<paramref name="offsetY"/>
    /// puts them (a game pixel outside the mod's counts as missing); 0 for a cel with no pixels.
    /// </summary>
    public static double Match(IndexedSurface game, IndexedSurface mod, byte transparent, int offsetX, int offsetY)
    {
        if (game == null || mod == null) return 0;
        int opaque = 0, score = 0;
        for (int i = 0; i < game.Height; i++)
            for (int j = 0; j < game.Width; j++)
            {
                byte v = game.Pixels[i * game.Pitch + j];
                if (v == transparent) continue;
                opaque++;
                int x = j - offsetX, y = i - offsetY;
                if (x >= 0 && y >= 0 && x < mod.Width && y < mod.Height && mod.Pixels[y * mod.Pitch + x] == v) score++;
            }
        return opaque == 0 ? 0 : score / (double)opaque;
    }
}
