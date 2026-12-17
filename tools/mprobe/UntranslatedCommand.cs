using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using MMUCS.Core;

/// <summary>
/// <c>mprobe untranslated OUT.json [--same]</c>: the lines each language beside the game leaves in English
/// (<see cref="UntranslatedText"/>), as a mod's <c>"text"</c> map: per language, each line's tag and its English, to be
/// translated and put in a mod.json. By default the lines its language.tab lacks, so the scripts' English shows; <c>--same</c>
/// adds those it has word for word as English's (some rightly: names, "Arrgh!"). English's table is the English language's,
/// the game's or beside it. Each language's count says how many of its lines the enabled mods give (<see cref="GameMods.Text"/>),
/// and <c>--left</c> writes only the lines no mod gives.
/// </summary>
internal static class UntranslatedCommand
{
    private static readonly JsonSerializerOptions JsonText = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Run(MMUCS.Core.Scumm.ScummBlock root, List<string> a, string game)
    {
        bool same = a.Remove("--same"), left = a.Remove("--left");
        if (a.Count < 2) throw new UsageException("untranslated OUT.json [--same] [--left]");
        var languages = GameLanguages.Find(game);
        var english = languages.FirstOrDefault(l => l.Number == 0 && l.HasText)
                      ?? throw new UsageException("no English language.tab: the game's, or one in _languages (English.mpak)");
        var englishTable = GameLanguages.ReadTable(english.TextFile);
        var scripts = MMUCS.Core.Media.VoiceLines.Index(root).ToDictionary(kv => kv.Key, kv => kv.Value.Text);
        Console.WriteLine($"English: {english.Name}, {englishTable.Count} lines in its table, {scripts.Count} in the scripts, " +
                          $"{scripts.Keys.Count(t => !englishTable.ContainsKey(t.ToUpperInvariant()))} of them not in the table");

        var map = new JsonObject();
        foreach (var language in languages.Where(l => l != english && l.HasText))
        {
            var lines = UntranslatedText.Find(scripts, englishTable, GameLanguages.ReadTable(language.TextFile));
            var problems = new List<string>();
            var mods = GameMods.Text(game, language, problems);
            var kept = lines.Where(l => same || l.Missing).ToList();
            int given = kept.Count(l => mods.ContainsKey(l.Tag));
            if (left) kept.RemoveAll(l => mods.ContainsKey(l.Tag));
            Console.WriteLine($"{language.Name}: {lines.Count(l => l.Missing)} lines missing, {lines.Count(l => !l.Missing)} the same as English" +
                              (same ? "" : " (left out; --same adds them)") + $"; mods give {given} of them{(left ? " (left out)" : "")}");
            foreach (string problem in problems.Distinct()) Console.WriteLine($"  PROBLEM: {problem}");
            var entry = new JsonObject();
            foreach (var line in kept) entry[line.Tag] = line.English;
            map[Key(language)] = entry;
        }
        File.WriteAllText(a[1], map.ToJsonString(JsonText) + "\n");
        Console.WriteLine($"→ {a[1]}");
        return 0;
    }

    /// <summary>A language's name as a mod's "text" names it: the game's own without "(the game's)".</summary>
    private static string Key(GameLanguages.Language language) =>
        language.IsOwn && language.Name.EndsWith(" (the game's)", StringComparison.Ordinal) ? language.Name[..^" (the game's)".Length] : language.Name;
}
