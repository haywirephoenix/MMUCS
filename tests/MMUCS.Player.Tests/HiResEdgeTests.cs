using MMUCS.Core.Imaging;
using MMUCS.Player.Rooms;
using SkiaSharp;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// A hi-res picture's edge drawn smoothly over the same colour as its own (an object over the background it was cut from)
/// shows no line (<see cref="HiResImages.Premultiply"/>): the see-through pixels a pack keeps as 0 (black,
/// <see cref="ModPacker.Clean"/>), or a PNG has under alpha 0, aren't blended into its edge.
/// </summary>
public class HiResEdgeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-hires-edge-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private const uint Grey = 0xFFA0A0A0u;

    /// <summary>A 16×16 picture, see-through left of x 8 (black under alpha 0, and a half-see-through column at 7), grey from there.</summary>
    private static uint[] Edge()
    {
        var px = new uint[16 * 16];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 8; x < 16; x++) px[y * 16 + x] = Grey;
            px[y * 16 + 7] = 0x80A0A0A0u;
        }
        return px;
    }

    /// <summary>The picture as the game view gets it: from a PNG of its own, or from its folder's pack.</summary>
    private SKImage Loaded(bool packed)
    {
        string dir = Path.Combine(_dir, packed ? "packed" : "png", "rooms", "014_fortbase", "objects");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "001_statue_f0.png");
        var px = Edge();
        if (packed)
        {
            var entry = new ModPack.Entry { Name = "001_statue_f0.png", Scale = 1, W = 16, H = 16, Width = 16, Height = 16 };
            ModPack.Write(Path.Combine(dir, ModPack.FileName), [], [new ModPack.Item(entry, ModPack.PackPixels(px), null)]);
        }
        else File.WriteAllBytes(file, HiResImages.EncodePng(px, 16, 16)!);
        return HiResImages.Get(file)!;
    }

    [Theory]
    [InlineData(false, 2.5f, false)]
    [InlineData(false, 0.75f, false)]
    [InlineData(false, 0.3f, true)]
    [InlineData(true, 2.5f, false)]
    [InlineData(true, 0.75f, false)]
    [InlineData(true, 0.3f, true)]
    public void A_pictures_edge_over_its_own_colour_shows_no_line(bool packed, float scale, bool mipmapped)
    {
        var image = Loaded(packed);
        int size = (int)MathF.Ceiling(16 * scale);
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(Grey));
        canvas.DrawImage(image, SKRect.Create(0, 0, 16 * scale, 16 * scale), mipmapped ? HiResImage.Mipmapped : HiResImage.Sampling);
        using var shown = surface.Snapshot();
        using var pixmap = shown.PeekPixels();
        int darkest = 255;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++) darkest = Math.Min(darkest, pixmap.GetPixelColor(x, y).Red);
        Assert.True(darkest >= 0x9E, $"darkest {darkest} of {0xA0}");
    }
}
