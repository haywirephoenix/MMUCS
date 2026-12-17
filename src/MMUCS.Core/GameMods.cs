using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MMUCS.Core;

/// <summary>
/// The mods beside the game: "_mods/&lt;mod&gt;/" folders, each with a mod.json, laid out like an export, so a mod
/// holds what it replaces where the export writes it:
/// <code>
/// _mods/COMI_FLAC_Music/mod.json                 "tracks": the game's music the mod's audio stands in for
/// _mods/COMI_FLAC_Music/music/…/01 - ….flac       the audio, in any folder under music/
/// _mods/WideScreenMod/mod.json
/// _mods/WideScreenMod/rooms/022_clring-a/objects/041_clring-a-haggis-caber_f0.png   an object's image
/// </code>
/// A mod.json with "enabled": false turns its mod off. Mods are read in their folders' name order, and where two
/// replace one thing the first wins.
/// </summary>
public static class GameMods
{
    /// <summary>A mod: its folder's name, the folder, and its mod.json (null when it couldn't be read).</summary>
    /// <remarks>
    /// <c>Scale</c> is mod.json's "scale": how many of the mod's pixels make a game pixel. A mod with a scale over 1
    /// is a hi-res mod: its room backgrounds and object images are drawn at that resolution in full colour
    /// (<see cref="Scumm.HiResMods"/>), and the palette mods (object images, costume cels) leave it alone.
    /// </remarks>
    public sealed record Mod(string Name, string Folder, bool Enabled, JsonDocument Json)
    {
        public int Scale => Json.RootElement.ValueKind == JsonValueKind.Object && Json.RootElement.TryGetProperty("scale", out var s) &&
                            s.TryGetInt32(out int n) && n > 1 ? n : 1;

        /// <summary>
        /// mod.json's <c>"widescreen": true</c>: while the mod is on, the game window shows the 16:9 view, a wide room
        /// filling the canvas beside the 640 screen; with no such mod on, it keeps to the 4:3 screen.
        /// </summary>
        public bool Widescreen => Json.RootElement.ValueKind == JsonValueKind.Object && Json.RootElement.TryGetProperty("widescreen", out var w) &&
                                  w.ValueKind == JsonValueKind.True;

        /// <summary>
        /// mod.json's <c>"pirate-song": true</c>: while the mod is on, the pirate song on the Sea Cucumber's deck (room 52)
        /// plays whatever language the text is in; the game leaves it out of all but English.
        /// </summary>
        public bool PirateSong => Json.RootElement.ValueKind == JsonValueKind.Object && Json.RootElement.TryGetProperty("pirate-song", out var p) &&
                                  p.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// The lines enabled mods give <paramref name="language"/>, by tag, from their mod.json's <c>"text"</c>: per language (by
    /// name or code, as a "_languages" folder is named: Spanish, es), its lines by tag, standing in for its language.tab's.
    /// <code>"text": { "Spanish": { "S9SZ366": "¡Un pirata yo debía ser!" }, "French": { … } }</code>
    /// This fills the lines a release left in English (<c>mprobe untranslated</c> lists them; some of the pirate song's are in
    /// no release's table). An empty line is skipped, so a list can be filled in bit by bit. Where two mods give one line the
    /// first wins. The text is Latin-1, as the game's fonts are; a character outside it goes in <paramref name="problems"/>
    /// and shows as "?".
    /// </summary>
    public static Dictionary<string, byte[]> Text(string gameFile, GameLanguages.Language language, List<string> problems = null)
    {
        var lines = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (language == null || string.IsNullOrEmpty(gameFile)) return lines;
        foreach (var mod in Load(gameFile, problems).Where(m => m.Enabled))
        {
            if (mod.Json.RootElement.ValueKind != JsonValueKind.Object || !mod.Json.RootElement.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.Object) continue;
            foreach (var entry in text.EnumerateObject())
            {
                if (!IsLanguage(entry.Name, language) || entry.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var line in entry.Value.EnumerateObject())
                {
                    if (line.Value.ValueKind != JsonValueKind.String || line.Value.GetString() is not { Length: > 0 } s) continue;
                    if (s.FirstOrDefault(c => c > 0xFF) is var c and not '\0')
                        problems?.Add($"{mod.Name}/mod.json: text {entry.Name} {line.Name}: '{c}' isn't in the game's fonts (Latin-1)");
                    lines.TryAdd(line.Name.ToUpperInvariant(), System.Text.Encoding.Latin1.GetBytes(s));
                }
            }
        }
        return lines;
    }

    /// <summary>Whether a mod's "text" key names <paramref name="language"/>: by its number when both are known, else by its name.</summary>
    private static bool IsLanguage(string key, GameLanguages.Language language)
    {
        int number = GameLanguages.NumberOf(key);
        if (number >= 0 && language.Number >= 0) return number == language.Number;
        return string.Equals(key, language.Name, StringComparison.OrdinalIgnoreCase) ||
               string.Equals($"{key} (the game's)", language.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether an enabled mod beside <paramref name="gameFile"/> turns on the widescreen view (<see cref="Mod.Widescreen"/>).</summary>
    public static bool AnyWidescreen(string gameFile) => Load(gameFile).Any(m => m.Enabled && m.Widescreen);

    /// <summary>Whether an enabled mod beside <paramref name="gameFile"/> brings back the pirate song in every language (<see cref="Mod.PirateSong"/>).</summary>
    public static bool AnyPirateSong(string gameFile) => Load(gameFile).Any(m => m.Enabled && m.PirateSong);

    /// <summary>Gives <paramref name="modFolder"/>/mod.json the scale, so the game draws its pictures as a hi-res mod's,
    /// keeping what else it says; a new one is turned on.</summary>
    public static void SetScale(string modFolder, int scale)
    {
        Directory.CreateDirectory(modFolder);
        string file = Path.Combine(modFolder, "mod.json");
        System.Text.Json.Nodes.JsonObject json = null;
        if (File.Exists(file))
            try { json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file)) as System.Text.Json.Nodes.JsonObject; }
            catch (JsonException) { }
        json ??= new() { ["enabled"] = true };
        json["scale"] = scale;
        File.WriteAllText(file, json.ToJsonString(JsonText) + "\n");
    }

    /// <summary>The mods folder for <paramref name="gameFile"/>: "_mods" beside it, or null without a game file.</summary>
    public static string Folder(string gameFile) =>
        string.IsNullOrEmpty(gameFile) || Path.GetDirectoryName(Path.GetFullPath(gameFile)) is not { } dir
            ? null : Path.Combine(dir, "_mods");

    /// <summary>
    /// The mods beside <paramref name="gameFile"/> that have a mod.json, in name order, enabled or not; a mod.json
    /// that can't be read is listed in <paramref name="problems"/> and its mod left out. A hidden folder (its name starting
    /// with ".") isn't a mod: one being made (<see cref="Imaging.ModPacker.RebuildCopy"/>, a download).
    /// </summary>
    public static List<Mod> Load(string gameFile, List<string> problems = null)
    {
        var mods = new List<Mod>();
        if (Folder(gameFile) is not { } folder || !Directory.Exists(folder)) return mods;
        foreach (var dir in Directory.GetDirectories(folder).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(dir).StartsWith('.')) continue;
            string map = Path.Combine(dir, "mod.json");
            if (!File.Exists(map)) continue;
            string name = Path.GetFileName(dir);
            try
            {
                var json = JsonDocument.Parse(File.ReadAllText(map), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                bool enabled = !(json.RootElement.ValueKind == JsonValueKind.Object &&
                                 json.RootElement.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.False);
                mods.Add(new Mod(name, dir, enabled, json));
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                problems?.Add($"{name}/mod.json: {ex.Message}");
            }
        }
        return mods;
    }

    /// <summary>
    /// A file a mod names, looked for under <paramref name="subfolder"/> of the mod (a path from there), then
    /// as a path from the mod's folder, then by its name in any folder under <paramref name="subfolder"/>; null if none.
    /// </summary>
    public static string Find(Mod mod, string subfolder, string file) => Find(mod.Folder, subfolder, file);

    /// <inheritdoc cref="Find(Mod, string, string)"/>
    public static string Find(string modFolder, string subfolder, string file)
    {
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrEmpty(modFolder)) return null;
        string under = Path.Combine(modFolder, subfolder);
        foreach (var path in new[] { Path.Combine(under, file), Path.Combine(modFolder, file) })
            if (File.Exists(path)) return path;
        if (!Directory.Exists(under)) return null;
        string name = Path.GetFileName(file);
        return Directory.EnumerateFiles(under, name, SearchOption.AllDirectories).Order(StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>Reads a JSON object file for editing, or a new object when it's missing or isn't one.</summary>
    internal static System.Text.Json.Nodes.JsonObject ReadForEdit(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
                { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as System.Text.Json.Nodes.JsonObject ?? [];
        }
        catch (JsonException) { return []; }
    }

    internal static void WriteEdited(string path, System.Text.Json.Nodes.JsonObject root) =>
        File.WriteAllText(path, root.ToJsonString(JsonText) + "\n");

    /// <summary>
    /// How mod.json, meta.json and mods.json are written: indented, with "×", "é" and apostrophes as themselves
    /// rather than "\u00D7", since people read and edit these files.
    /// </summary>
    public static readonly JsonSerializerOptions JsonText = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
