using System.Text;
using MMUCS.Core;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>
/// The languages beside the game (<see cref="GameLanguages"/>): the game's own first, English by its language.tab, then
/// each "_languages" folder with a language.tab or voice bundles, numbered as COMI's scripts number them by the folder's name.
/// </summary>
public class GameLanguagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-languages-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string Write(string path, string text = "")
    {
        string file = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(file, text, Encoding.Latin1);
        return file;
    }

    [Fact]
    public void Finds_the_games_own_language_and_those_beside_it()
    {
        string game = Write("comi.la0");
        Write("resource/language.tab", "GDBL303\tIt was a rousing battle, Cap'n!\r\n");
        Write("resource/voxdisk1.bun");
        Write("resource/musdisk1.bun");
        Write("_languages/Spanish/resource/language.tab", "GDBL303\t¡Fue una batalla emocionante, capitán!\r\n");
        Write("_languages/Spanish/resource/voxdisk1.bun");
        Write("_languages/de/language.tab", "GDBL303\tEin Kampf!\r\n");
        Write("_languages/Empty/readme.txt");
        Write("_languages/Italian/OPENING.SAN");

        var languages = GameLanguages.Find(game);

        Assert.Equal(["English (the game's)", "de", "Italian", "Spanish"], languages.Select(l => l.Name));
        Assert.True(languages[0].IsOwn);
        Assert.Equal([0, 1, 3, 5], languages.Select(l => l.Number));
        Assert.True(languages[2].HasAudio && !languages[2].HasVoice && !languages[2].HasText);
        Assert.Equal("OPENING.SAN", languages[2].Video("opening.san").Name);
        Assert.Null(languages[3].Video("opening.san"));
        Assert.Equal(["voxdisk1.bun"], languages[0].VoiceFiles.Select(f => f.Name));
        Assert.False(languages[1].HasVoice);
        Assert.True(languages[3].HasText && languages[3].HasVoice);
    }

    [Fact]
    public void A_language_with_the_games_text_is_the_games_own()
    {
        const string spanish = "GDBL303\t¡Fue una batalla emocionante, capitán!\r\n";
        string game = Write("comi.la0");
        Write("resource/language.tab", spanish);
        Write("resource/voxdisk1.bun", "speech");
        Write("_languages/Spanish/language.tab", spanish);
        Write("_languages/Spanish/voxdisk1.bun", "speech");
        LanguagePack.Write(Path.Combine(_dir, "_languages/es.mpak"), LanguagePack.Gather(Path.Combine(_dir, "_languages/Spanish")));
        Write("_languages/English/language.tab", "GDBL303\tIt was a rousing battle, Cap'n!\r\n");

        var languages = GameLanguages.Find(game);

        // Both copies of the game's own are left out; it takes the first one's name and number.
        Assert.Equal(["Spanish (the game's)", "English"], languages.Select(l => l.Name));
        Assert.Equal([5, 0], languages.Select(l => l.Number));
        Assert.True(languages[0].IsOwn);
    }

    [Fact]
    public void A_language_with_the_games_text_and_other_speech_stays()
    {
        const string english = "GDBL303\tIt was a rousing battle, Cap'n!\r\n";
        string game = Write("comi.la0");
        Write("resource/language.tab", english);
        Write("resource/voxdisk1.bun", "speech");
        Write("_languages/English/language.tab", english);
        Write("_languages/English/voxdisk1.bun", "another recording");

        var languages = GameLanguages.Find(game);

        Assert.Equal(["English (the game's)", "English"], languages.Select(l => l.Name));
        Assert.True(languages[1].HasVoice);
    }

    [Fact]
    public void A_language_tab_is_read_by_tag()
    {
        string file = Write("language.tab", "gdbl303\tIt was a rousing battle!\r\nBT__017 Saving '%s'\r\nTWO\tOne\\nTwo\r\n\r\nNOTEXT\r\n");
        var table = GameLanguages.ReadTable(file);
        Assert.Equal("It was a rousing battle!", Encoding.Latin1.GetString(table["GDBL303"]));
        Assert.Equal("Saving '%s'", Encoding.Latin1.GetString(table["BT__017"]));
        Assert.Equal("One\nTwo", Encoding.Latin1.GetString(table["TWO"]));
        Assert.False(table.ContainsKey("NOTEXT"));
    }
}
