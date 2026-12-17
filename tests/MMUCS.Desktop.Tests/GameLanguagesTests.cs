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
        Assert.Equal("OPENING.SAN", Path.GetFileName(languages[2].Video("opening.san")));
        Assert.Null(languages[3].Video("opening.san"));
        Assert.Equal(["voxdisk1.bun"], languages[0].VoiceFiles.Select(Path.GetFileName));
        Assert.False(languages[1].HasVoice);
        Assert.True(languages[3].HasText && languages[3].HasVoice);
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
