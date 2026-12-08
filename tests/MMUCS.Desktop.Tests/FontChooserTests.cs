using System.IO;
using MMUCS.Desktop.Services;
using MMUCS.Desktop.ViewModels;
using MMUCS.Player.Text;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>
/// The font the game's text is drawn in: the bundled Caslon Antique until one is picked, a pick kept, and a bundled
/// typeface found by its name when the settings name it in another install's folder (the editor's, the player's).
/// </summary>
public class FontChooserTests
{
    [Fact]
    public void New_settings_draw_in_Caslon_Antique()
    {
        var fonts = new FontChooser(new AppSettings());
        Assert.Equal(SubtitleFontKind.Typeface, fonts.Selected.Kind);
        Assert.Equal(FontChooser.DefaultTypeface, Path.GetFileName(fonts.Selected.Path));
    }

    [Fact]
    public void Game_fonts_picked_stay_picked()
    {
        var fonts = new FontChooser(new AppSettings { SubtitleFontKind = "game", SubtitleFontChosen = true });
        Assert.Equal(SubtitleFontKind.Game, fonts.Selected.Kind);
    }

    [Fact]
    public void A_bundled_typeface_from_another_install_is_found_by_its_name()
    {
        var fonts = new FontChooser(new AppSettings
        {
            SubtitleFontKind = "typeface",
            SubtitleFontPath = Path.Combine(Path.GetTempPath(), "gone", "fonts", "Weatherd SF", "Weatherd SF.TTF"),
            SubtitleFontChosen = true,
        });
        Assert.Equal(SubtitleFontKind.Typeface, fonts.Selected.Kind);
        Assert.True(File.Exists(fonts.Selected.Path));
        Assert.Equal("Weatherd SF.TTF", Path.GetFileName(fonts.Selected.Path));
    }
}
