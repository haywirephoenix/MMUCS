using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MMUCS.Core.Diagnostics;

namespace MMUCS.Core;

/// <summary>
/// The languages the game can be played in: the game's own, and those beside it in "_languages/&lt;Language&gt;/", each
/// holding what another release of the game has in its resource folder for one language:
/// <code>
/// _languages/Spanish/language.tab     the text (COMI's scripts hold English, with a tag the table translates)
/// _languages/Spanish/voxdisk1.bun     the speech (any voice bundles; voxdisk1.bun and voxdisk2.bun in COMI)
/// _languages/Spanish/opening.san      a video's sound (the release's copy: only its sound differs, so the game's
///                                     own pictures play with it)
///                                     (a copy of just its sound does as well, a quarter of the size: see
///                                     <see cref="Smush.SmushSoundOnly"/> and <c>mprobe san FILE… --sound-only OUT</c>)
/// </code>
/// A folder can have any of them (a "resource" folder inside it is looked in too). They can be packed into one file instead,
/// "_languages/Spanish.mpak" (<see cref="LanguagePack"/>); a folder of the same name comes first. Its name says the language,
/// in English or its own (Spanish, Español), or as a code (es).
/// </summary>
public static class GameLanguages
{
    /// <summary>
    /// A language: its <see cref="Name"/>, its folder or pack (null for the game's own), COMI's number for it (the scripts'
    /// <c>language</c> variable: 0 English, 1 German, 2 French, 3 Italian, 4 Portuguese, 5 Spanish, 6 Japanese, 7
    /// Chinese, 8 Korean; -1 when the name isn't one), its text table, voice bundles and videos (empty when it has none).
    /// </summary>
    public sealed record Language(string Name, string Folder, int Number, LanguageFile TextFile, IReadOnlyList<LanguageFile> VoiceFiles,
        IReadOnlyList<LanguageFile> VideoFiles)
    {
        public bool IsOwn => Folder == null;
        public bool HasText => TextFile != null;
        public bool HasVoice => VoiceFiles.Count > 0;

        /// <summary>Whether it has anything spoken: voice bundles or videos.</summary>
        public bool HasAudio => HasVoice || VideoFiles.Count > 0;

        /// <summary>Its copy of a video by file name (any case), or null.</summary>
        public LanguageFile Video(string name) =>
            VideoFiles.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        public override string ToString() => Name;
    }

    /// <summary>COMI's language numbers (ScummVM <c>ScummEngine_v8::resetScummVars</c>) by the names a folder may have.</summary>
    private static readonly (int Number, string[] Names)[] Numbers =
    [
        (0, ["English", "en"]),
        (1, ["German", "Deutsch", "de"]),
        (2, ["French", "Français", "Francais", "fr"]),
        (3, ["Italian", "Italiano", "it"]),
        (4, ["Portuguese", "Português", "Portugues", "Brazilian", "pt", "br"]),
        (5, ["Spanish", "Español", "Espanol", "es"]),
        (6, ["Japanese", "ja", "jp"]),
        (7, ["Chinese", "zh", "tw"]),
        (8, ["Korean", "ko", "kr"]),
    ];

    /// <summary>COMI's number for a language's name or code, or -1.</summary>
    public static int NumberOf(string name)
    {
        foreach (var (number, names) in Numbers)
            if (names.Any(x => string.Equals(x, name?.Trim(), StringComparison.OrdinalIgnoreCase))) return number;
        return -1;
    }

    /// <summary>The languages folder for <paramref name="gameFile"/>: "_languages" beside it, or null without a game file.</summary>
    public static string Folder(string gameFile) =>
        string.IsNullOrEmpty(gameFile) || Path.GetDirectoryName(Path.GetFullPath(gameFile)) is not { } dir
            ? null : Path.Combine(dir, "_languages");

    /// <summary>
    /// The game's own language first, then each "_languages" folder or pack with a language.tab, voice bundles or videos, by name.
    /// The game's own is English when its language.tab is English's (or it has none), else just "Game's own". But when a
    /// language beside it has the same language.tab, that's the game's own language: the game's own takes its name and number
    /// ("Spanish (the game's)", 5; of more than one, the longest name: Spanish rather than es), and it's left out of the list unless its speech is another (<see cref="SameSpeech"/>).
    /// </summary>
    public static List<Language> Find(string gameFile)
    {
        var own = OwnText(gameFile);
        bool english = own == null || IsEnglish(own);
        var list = new List<Language>
        {
            Make(english ? "English (the game's)" : "The game's own", null, english ? 0 : -1,
                [.. GameFiles.Find(gameFile, ".tab").Concat(GameFiles.Find(gameFile, ".bun")).Concat(GameFiles.Find(gameFile, ".san")).Select(LanguageFile.Loose)]),
        };
        if (Folder(gameFile) is not { } folder || !Directory.Exists(folder)) return list;
        var found = new List<Language>();
        foreach (var dir in Directory.GetDirectories(folder))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;
            if (Make(name, dir, NumberOf(name), [.. Files(dir).Select(LanguageFile.Loose)]) is { } language) found.Add(language);
        }
        foreach (var pack in Directory.GetFiles(folder, "*" + LanguagePack.Extension))
        {
            string name = Path.GetFileNameWithoutExtension(pack);
            if (name.StartsWith('.') || found.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                if (Make(name, pack, NumberOf(name), LanguagePack.Open(pack)) is { } language) found.Add(language);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Log.Warn($"Languages: {pack}: {ex.Message}");
            }
        }
        found.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        if (list[0].TextFile is { } ownText && found.Where(l => l.TextFile is { } t && SameBytes(ownText, t)).OrderByDescending(l => l.Name.Length).ToList() is [var same, ..] matching)
        {
            list[0] = list[0] with { Name = $"{same.Name} (the game's)", Number = same.Number >= 0 ? same.Number : list[0].Number };
            found.RemoveAll(l => matching.Contains(l) && SameSpeech(list[0], l));
        }
        list.AddRange(found);
        return list;
    }

    /// <summary>
    /// Whether a language with the game's text brings no speech of its own: none, or voice bundles the size of the game's by
    /// name. Its videos aren't compared: a pack holds their sound alone, so they're never the size of the game's.
    /// </summary>
    private static bool SameSpeech(Language own, Language other) =>
        other.VoiceFiles.Count == 0 || other.VoiceFiles.All(v => own.VoiceFiles.Any(o =>
            string.Equals(o.Name, v.Name, StringComparison.OrdinalIgnoreCase) && o.Length == v.Length));

    private static bool SameBytes(LanguageFile a, LanguageFile b)
    {
        try
        {
            return a.Length == b.Length && a.ReadAllBytes().AsSpan().SequenceEqual(b.ReadAllBytes());
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A language of these files (by <see cref="LanguagePack.Kind"/>), or null when it has none of them (the game's own is always made).</summary>
    private static Language Make(string name, string folder, int number, List<LanguageFile> files)
    {
        var text = files.FirstOrDefault(f => LanguagePack.Kind(f.Name) == "text");
        List<LanguageFile> voices = [.. files.Where(f => LanguagePack.Kind(f.Name) == "voice")];
        List<LanguageFile> videos = [.. files.Where(f => LanguagePack.Kind(f.Name) == "video")];
        return folder == null || text != null || voices.Count > 0 || videos.Count > 0 ? new Language(name, folder, number, text, voices, videos) : null;
    }

    /// <summary>The game's own language.tab, or null.</summary>
    private static string OwnText(string gameFile) =>
        GameFiles.Find(gameFile, ".tab").FirstOrDefault(f => string.Equals(Path.GetFileName(f), "language.tab", StringComparison.OrdinalIgnoreCase));

    /// <summary>The files in a folder and in a "resource" folder inside it, by name.</summary>
    internal static List<string> Files(string dir)
    {
        var folders = new List<string> { dir };
        folders.AddRange(Directory.GetDirectories(dir).Where(d => string.Equals(Path.GetFileName(d), "resource", StringComparison.OrdinalIgnoreCase)));
        return [.. folders.SelectMany(Directory.GetFiles).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Whether a language.tab is the English one: Bill's "It was a rousing battle, Cap'n!" (GDBL303) is in English.</summary>
    private static bool IsEnglish(string file)
    {
        try
        {
            foreach (var line in File.ReadLines(file, Encoding.Latin1))
                if (line.StartsWith("GDBL303", StringComparison.OrdinalIgnoreCase))
                    return line[7..].Trim() == "It was a rousing battle, Cap'n!";
        }
        catch (IOException) { }
        return false;
    }

    /// <summary>
    /// A language.tab (ScummVM <c>ScummEngine_v7::loadLanguageBundle</c> for COMI): a line to a tag, its first 8
    /// characters up to a space or tab (upper-cased), then one space or tab, then the text, where "\n" is a new line.
    /// The text is Latin-1, as the game's fonts are indexed.
    /// </summary>
    public static Dictionary<string, byte[]> ReadTable(string file) => ReadTable(LanguageFile.Loose(file));

    /// <inheritdoc cref="ReadTable(string)"/>
    public static Dictionary<string, byte[]> ReadTable(LanguageFile file)
    {
        var table = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var reader = new StreamReader(file.OpenRead(), Encoding.Latin1);
        for (string line; (line = reader.ReadLine()) != null;)
        {
            int j = 0;
            while (j < 8 && j < line.Length && !char.IsWhiteSpace(line[j])) j++;
            if (j == 0 || j >= line.Length) continue;
            string tag = line[..j].ToUpperInvariant();
            table.TryAdd(tag, Encoding.Latin1.GetBytes(line[(j + 1)..].Replace("\\n", "\n")));
        }
        return table;
    }
}
