using MMUCS.Player.Rooms;
using SkiaSharp;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// A fade with a hi-res mod, as COMI's are: <c>palette-intensity</c> over colours 24–255, the game's fixed colours 0–23
/// left lit (room 2's THX logo fading out, room 9 fading in). The hi-res pictures go black wherever the game's colours
/// under them did, also where those were black already (whose ratio is 0 ÷ 0) and, for an actor, where its art reaches
/// past the game's pixels; over the fixed colours they stay lit.
/// </summary>
public class HiResFadeTests
{
    private const int Game = 4, Scale = 4, Size = Game * Scale;
    private const int Fixed = 5, Black = 30, White = 40;

    /// <summary>256 RGB triples: the fixed colour red, <see cref="White"/> white, the rest black.</summary>
    private static byte[] BasePalette()
    {
        var palette = new byte[768];
        palette[Fixed * 3] = 255;
        palette[White * 3] = palette[White * 3 + 1] = palette[White * 3 + 2] = 255;
        return palette;
    }

    /// <summary>The base palette with colours 24–255 faded out, as <c>palette-intensity 0,0,0 slots 24 to 255</c> leaves it.</summary>
    private static (byte[] Screen, byte[] Intensity) FadedOut()
    {
        var screen = BasePalette();
        var intensity = Enumerable.Repeat((byte)255, 768).ToArray();
        for (int i = 24 * 3; i < 768; i++) screen[i] = intensity[i] = 0;
        return (screen, intensity);
    }

    /// <summary>A grey, opaque picture <see cref="Size"/> square: an upscale's soft edges over black game pixels.</summary>
    private static SKImage Grey()
    {
        using var bitmap = new SKBitmap(Size, Size);
        bitmap.Erase(new SKColor(128, 128, 128));
        return SKImage.FromBitmap(bitmap);
    }

    private static SKImage Alpha(byte[] values) =>
        SKImage.FromPixelCopy(new SKImageInfo(Game, Game, SKColorType.Alpha8, SKAlphaType.Premul), values, Game);

    private static bool Lit(SKColor c) => c.Red > 2 || c.Green > 2 || c.Blue > 2;

    /// <summary>The lit pixels of <paramref name="bitmap"/> from picture column <paramref name="fromX"/> on.</summary>
    private static int LitFrom(SKBitmap bitmap, int fromX = 0)
    {
        int lit = 0;
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = fromX; x < bitmap.Width; x++)
                if (Lit(bitmap.GetPixel(x, y))) lit++;
        return lit;
    }

    [Fact]
    public void The_fade_strip_is_the_scripts_intensity_or_else_screen_over_base()
    {
        var (screen, intensity) = FadedOut();
        using (var given = HiResTint.FadeStrip(BasePalette(), screen, intensity))
        using (var bitmap = SKBitmap.FromImage(given))
        {
            Assert.Equal(new SKColor(255, 255, 255), bitmap.GetPixel(Fixed, 0));
            Assert.Equal(new SKColor(0, 0, 0), bitmap.GetPixel(Black, 0)); // known though the colour is black
        }
        var half = BasePalette().Select(b => (byte)(b / 2)).ToArray();
        using (var worked = HiResTint.FadeStrip(BasePalette(), half))
        using (var bitmap = SKBitmap.FromImage(worked))
        {
            Assert.InRange(bitmap.GetPixel(White, 0).Red, 126, 128);
            Assert.Equal(255, bitmap.GetPixel(Black, 0).Red); // a black colour has no ratio: as made
        }
    }

    [Fact]
    public void A_hi_res_background_goes_black_where_the_fade_dims_and_stays_lit_over_the_fixed_colours()
    {
        // The game's pixels: the fixed colour down the left column, black beside it, one white pixel.
        var indices = new byte[Game * Game];
        for (int y = 0; y < Game; y++)
            for (int x = 0; x < Game; x++) indices[y * Game + x] = (byte)(x == 0 ? Fixed : Black);
        indices[2 * Game + 2] = White;
        using var indexImage = Alpha(indices);
        var (screen, intensity) = FadedOut();
        using var image = Grey();
        using var basis = HiResTint.Strip(BasePalette());
        using var screenStrip = HiResTint.Strip(screen);

        SKBitmap Drawn(SKImage fade)
        {
            using var tinted = HiResTint.Create(image, 0, 0, Game, Game, indexImage, basis, screenStrip, fade);
            using var scaled = SKShader.CreateLocalMatrix(tinted, SKMatrix.CreateScale(Scale, Scale));
            var bitmap = new SKBitmap(Size, Size);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Black);
            using var paint = new SKPaint { Shader = scaled };
            canvas.DrawRect(0, 0, Size, Size, paint);
            return bitmap;
        }

        // Without the scripts' intensity the black colours' ratio is 1 and the grey shows through.
        using (var old = Drawn(null)) Assert.True(LitFrom(old, 2 * Scale) > 0);

        using var fade = HiResTint.FadeStrip(BasePalette(), screen, intensity);
        using var faded = Drawn(fade);
        Assert.Equal(0, LitFrom(faded, 2 * Scale)); // away from the fixed colour, all black
        Assert.True(Lit(faded.GetPixel(Scale / 2, Size / 2))); // over it, lit
    }

    /// <summary>
    /// A hi-res picture over <paramref name="indices"/> (<see cref="Game"/> square) in the faded-out screen's colours,
    /// see-through index <paramref name="transparent"/>; with <paramref name="intensity"/> false, as before the fade strip.
    /// </summary>
    private static SKBitmap DrawnFaded(byte[] indices, int transparent = -1, bool intensity = true)
    {
        using var indexImage = Alpha(indices);
        var (screen, scale) = FadedOut();
        using var image = Grey();
        using var basis = HiResTint.Strip(BasePalette());
        using var screenStrip = HiResTint.Strip(screen);
        using var fade = intensity ? HiResTint.FadeStrip(BasePalette(), screen, scale) : null;
        using var tinted = HiResTint.Create(image, 0, 0, Game, Game, indexImage, basis, screenStrip, fade, transparent: transparent);
        using var scaled = SKShader.CreateLocalMatrix(tinted, SKMatrix.CreateScale(Scale, Scale));
        var bitmap = new SKBitmap(Size, Size);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);
        using var paint = new SKPaint { Shader = scaled };
        canvas.DrawRect(0, 0, Size, Size, paint);
        return bitmap;
    }

    /// <summary>The lit pixels over game pixels 1–3 each way (all within reach of game pixel 2,2).</summary>
    private static int LitAround(SKBitmap bitmap)
    {
        int lit = 0;
        for (int y = Scale; y < Size; y++)
            for (int x = Scale; x < Size; x++)
                if (Lit(bitmap.GetPixel(x, y))) lit++;
        return lit;
    }

    [Fact]
    public void Art_over_a_fixed_black_beside_a_faded_colour_fades_with_it()
    {
        // Room 2's "The Monkeys are listening...": white text (faded out) on the fixed black (0, left lit), the upscale's
        // soft edges over the black. A black pixel says nothing about the art over it: it takes the text's tint.
        var indices = new byte[Game * Game];
        indices[2 * Game + 2] = White;
        using (var own = DrawnFaded(indices, intensity: false)) Assert.True(LitAround(own) > 0);
        using var faded = DrawnFaded(indices);
        Assert.Equal(0, LitAround(faded));
    }

    [Fact]
    public void Art_over_an_object_s_see_through_pixels_fades_with_the_object()
    {
        // Room 9's treasure door: its image see-through in a fixed colour (left lit) round its own (faded out).
        var indices = Enumerable.Repeat((byte)Fixed, Game * Game).ToArray();
        indices[2 * Game + 2] = White;
        using (var own = DrawnFaded(indices)) Assert.True(LitAround(own) > 0);
        using var faded = DrawnFaded(indices, transparent: Fixed);
        Assert.Equal(0, LitAround(faded));
    }

    [Fact]
    public void A_hi_res_actor_s_outline_and_edges_go_black_in_a_fade_to_black()
    {
        // The game's frame: a black outline pixel and a white one in the middle of nothing; the art covers the whole picture.
        var indices = new byte[Game * Game];
        var baseRgba = new byte[Game * Game * 4];
        foreach (var (at, index, value) in new[] { (1 * Game + 1, Black, (byte)0), (1 * Game + 2, White, (byte)255) })
        {
            indices[at] = (byte)index;
            baseRgba[at * 4] = baseRgba[at * 4 + 1] = baseRgba[at * 4 + 2] = value;
            baseRgba[at * 4 + 3] = 255;
        }
        var actor = new HiResActor(
            [new HiResActor.Step(new ImageCelArt(Grey()), SKMatrix.CreateScale(1f / Scale, 1f / Scale), new SKRect(0, 0, Game, Game))],
            Alpha(indices),
            SKImage.FromPixelCopy(new SKImageInfo(Game, Game, SKColorType.Rgba8888, SKAlphaType.Premul), baseRgba, Game * 4));
        var (screen, intensity) = FadedOut();
        using var screenStrip = HiResTint.Strip(screen);

        SKBitmap Drawn(SKImage fade)
        {
            var bitmap = new SKBitmap(Size, Size);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Black);
            actor.Draw(canvas, new SKRect(0, 0, Size, Size), screenStrip, fade: fade);
            return bitmap;
        }

        using (var old = Drawn(null)) Assert.True(LitFrom(old) > 0);
        using var fade = HiResTint.FadeStrip(BasePalette(), screen, intensity);
        using var faded = Drawn(fade);
        Assert.Equal(0, LitFrom(faded));
    }
}
