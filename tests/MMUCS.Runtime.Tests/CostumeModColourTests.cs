using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using Xunit;

namespace MMUCS.Runtime.Tests;

/// <summary>
/// A costume mod's PNG taken into the costume's colours (<see cref="CostumeCelMods"/>): never into the game's fixed colours
/// (0 and 8–23), which the scripts' fades leave lit, unless the game's cel draws in them. Wally's hi-res cels in room 9 had
/// red and yellow pixels matched to fixed colours 11 and 20 that stayed lit while the room faded in.
/// </summary>
public class CostumeModColourTests
{
    private const int Fixed = 11, Room = 60;

    /// <summary>A costume that draws in the palette as it is: fixed colour 11 pure red, room colour 60 a red near it.</summary>
    private static AkosData Costume()
    {
        var colors = new ScummColor[256];
        for (int i = 0; i < 256; i++) colors[i] = new ScummColor(0.5f, 0.5f, 0.5f);
        colors[Fixed] = new ScummColor(1, 0, 0);
        colors[Room] = new ScummColor(200 / 255f, 10 / 255f, 10 / 255f);
        return new AkosData { Palette = new byte[] { 0xFF, 0, 0, 0 }, ResolvedColors = colors };
    }

    private static IndexedSurface Cel(byte colour) => new() { Width = 2, Height = 1, Pitch = 2, Pixels = [colour, 255] };

    private static readonly uint[] Red = [0xFFFF0000, 0x00000000];

    [Fact]
    public void A_mod_pixel_goes_to_the_nearest_room_colour_not_a_fixed_one()
    {
        var surface = CostumeCelMods.Quantize(Costume(), Red, 2, 1, Cel(Room));
        Assert.Equal(Room, surface.Pixels[0]);
        Assert.Equal(255, surface.Pixels[1]); // see-through stays see-through
    }

    [Fact]
    public void A_fixed_colour_the_game_s_cel_draws_in_is_kept()
    {
        var surface = CostumeCelMods.Quantize(Costume(), Red, 2, 1, Cel(Fixed));
        Assert.Equal(Fixed, surface.Pixels[0]);
    }
}
