using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MMUCS.Core;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>The lines a language leaves in English (<see cref="UntranslatedText"/>) and a mod's lines for it (<see cref="GameMods.Text"/>).</summary>
public class ModTextTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-modtext-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string Write(string path, string text)
    {
        string file = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(file, text, Encoding.UTF8);
        return file;
    }

    private static Dictionary<string, byte[]> Table(params (string Tag, string Text)[] lines) =>
        lines.ToDictionary(l => l.Tag, l => Encoding.Latin1.GetBytes(l.Text));

    [Fact]
    public void A_line_is_left_in_english_when_the_table_lacks_it_or_has_englishs_text()
    {
        var scripts = new Dictionary<string, string>
        {
            ["S9SZ366"] = "A pirate I was meant to be!", // in no table: the script's English shows
            ["GDBL303"] = "It was a rousing battle, Cap'n!",
            ["GDNZ397"] = "Bill",
            ["S9HM356"] = "...",
        };
        var english = Table(("GDBL303", "It was a rousing battle, Cap'n!"), ("GDNZ397", "Bill"), ("BT__007", "MONKEY ISLAND 3"), ("S9HM356", "..."));
        var spanish = Table(("GDBL303", "¡Fue una batalla emocionante, capitán!"), ("GDNZ397", "Bill"), ("S9HM356", "..."));

        var lines = UntranslatedText.Find(scripts, english, spanish);

        Assert.Equal([("BT__007", true), ("GDNZ397", false), ("S9SZ366", true)], lines.Select(l => (l.Tag, l.Missing)));
        Assert.Equal("A pirate I was meant to be!", lines[2].English);
    }

    [Fact]
    public void A_mods_lines_are_found_by_the_languages_name_or_code()
    {
        string game = Write("comi.la0", "");
        Write("_mods/A/mod.json", """
            { "text": { "es": { "s9sz366": "¡Un pirata yo debía ser!", "S9SZ367": "" },
                        "French": { "S9SZ366": "Pirate je devais être !" } } }
            """);
        Write("_mods/B/mod.json", """{ "text": { "Spanish": { "S9SZ366": "otro", "S9SZ367": "¡Recoge las velas!" } } }""");
        Write("_mods/C/mod.json", """{ "enabled": false, "text": { "Spanish": { "S9HM321": "apagado" } } }""");
        Write("_mods/D/mod.json", """{ "text": { "Spanish": { "S9HM351": "→" } } }""");
        var spanish = new GameLanguages.Language("Spanish", Path.Combine(_dir, "_languages/Spanish.mpak"), 5, null, [], []);
        var problems = new List<string>();

        var lines = GameMods.Text(game, spanish, problems);

        Assert.Equal(["S9HM351", "S9SZ366", "S9SZ367"], lines.Keys.Order());
        Assert.Equal("¡Un pirata yo debía ser!", Encoding.Latin1.GetString(lines["S9SZ366"])); // A's, the first
        Assert.Equal("¡Recoge las velas!", Encoding.Latin1.GetString(lines["S9SZ367"])); // A's is empty: B's
        Assert.Contains(problems, p => p.Contains("D/mod.json") && p.Contains("S9HM351"));
        Assert.Empty(GameMods.Text(game, spanish with { Name = "Mine", Number = -1 }));
    }
}
