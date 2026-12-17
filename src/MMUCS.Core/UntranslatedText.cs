using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace MMUCS.Core;

/// <summary>
/// The lines a language leaves in English. A script's line has a tag, <c>"/S9SZ366/A pirate I was meant to be!"</c>, that the
/// text language's language.tab is looked up by; a tag the table lacks shows the script's English (some of the pirate song's
/// lines are in no release's table, English's included). So a language leaves a line in English when its table lacks the tag,
/// or has English's table's text for it word for word. The second can be right (a name, "Arrgh!"), so each line says which.
/// </summary>
public static class UntranslatedText
{
    /// <summary>A line left in English: its tag, its English (English's table's, else the script's), and whether the language lacks it.</summary>
    public sealed record Line(string Tag, string English, bool Missing);

    /// <summary>
    /// The lines of the scripts (<paramref name="scripts"/>: tag to English, <see cref="Media.VoiceLines.Index"/>) and of
    /// English's table that <paramref name="other"/>'s table lacks or has the same as English's, by tag.
    /// </summary>
    public static List<Line> Find(IReadOnlyDictionary<string, string> scripts, IReadOnlyDictionary<string, byte[]> english,
        IReadOnlyDictionary<string, byte[]> other)
    {
        var tags = scripts.Keys.Select(t => t.ToUpperInvariant()).Concat(english.Keys).Distinct().Order(StringComparer.Ordinal);
        var lines = new List<Line>();
        foreach (string tag in tags)
        {
            byte[] text = english.TryGetValue(tag, out var e) ? e : Encoding.Latin1.GetBytes(scripts[tag]);
            if (!HasWords(text)) continue;
            bool missing = !other.TryGetValue(tag, out var theirs);
            if (missing || theirs.AsSpan().SequenceEqual(text)) lines.Add(new Line(tag, Encoding.Latin1.GetString(text), missing));
        }
        return lines;
    }

    /// <summary>Whether a line has a word to translate: a run of two letters ("..." and "%s" have none).</summary>
    private static bool HasWords(byte[] text)
    {
        string s = Encoding.Latin1.GetString(text);
        for (int i = 1; i < s.Length; i++)
            if (char.IsLetter(s[i]) && char.IsLetter(s[i - 1]) && (i < 2 || s[i - 2] != '%')) return true;
        return false;
    }
}
