using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using MMUCS.Core.Imaging;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// Sprite sheets (<see cref="SpriteSheet"/>) and cutting upscaled ones back into a mod (<see cref="SheetUnpacker"/>), as a
/// ComfyUI run would hand them back: renamed, enlarged, sometimes without their alpha or a little off the scale.
/// </summary>
public sealed class SpriteSheetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-sheets-" + Guid.NewGuid().ToString("N"));

    public SpriteSheetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>A w×h image of one colour, with a different colour in its top-left pixel so cels differ.</summary>
    private static RgbaImage Solid(int w, int h, byte r, byte g, byte b, byte mark = 0)
    {
        var data = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { data[i * 4] = r; data[i * 4 + 1] = g; data[i * 4 + 2] = b; data[i * 4 + 3] = 255; }
        data[0] = mark;
        return new RgbaImage(w, h, data);
    }

    private static void AssertNoOverlap(SpriteSheet.Layout page)
    {
        foreach (var a in page.Frames)
        {
            Assert.True(a.X >= SpriteSheet.Padding && a.Y >= SpriteSheet.Padding);
            Assert.True(a.X + a.W + SpriteSheet.Padding <= page.Width && a.Y + a.H + SpriteSheet.Padding <= page.Height);
            foreach (var b in page.Frames.Where(b => b != a))
                // Apart by the padding at least, one way or the other.
                Assert.True(a.X + a.W + SpriteSheet.Padding <= b.X || b.X + b.W + SpriteSheet.Padding <= a.X ||
                            a.Y + a.H + SpriteSheet.Padding <= b.Y || b.Y + b.H + SpriteSheet.Padding <= a.Y, $"{a} and {b} overlap");
        }
    }

    [Fact]
    public void A_costumes_cels_are_on_a_grid_with_their_origins_lined_up()
    {
        // A body cel and a head cel above it: in each cell they sit where their origins put them.
        var frames = new List<SpriteSheet.Frame>
        {
            new("c/cel_000.png", Solid(20, 40, 255, 0, 0), -10, -40),
            new("c/cel_001.png", Solid(12, 10, 0, 255, 0), -6, -52),
            new("c/cel_002.png", Solid(20, 40, 0, 0, 255), -10, -40),
        };
        var pages = SpriteSheet.Arrange(frames, "costume", anchored: true);
        var page = Assert.Single(pages);
        Assert.Equal(0, page.Width % SpriteSheet.Align);
        Assert.Equal(0, page.Height % SpriteSheet.Align);
        AssertNoOverlap(page);
        var r = page.Frames.ToDictionary(f => f.File);
        // The cell is 20×52 (head top -52 to feet 0); cel 0 and 2 are in their cells at the same place.
        Assert.Equal(r["c/cel_000.png"].Y, r["c/cel_002.png"].Y);
        Assert.Equal(r["c/cel_000.png"].X % (20 + SpriteSheet.Padding), r["c/cel_002.png"].X % (20 + SpriteSheet.Padding));
        Assert.Equal(SpriteSheet.Padding + 12, r["c/cel_000.png"].Y);
    }

    [Fact]
    public void Object_images_are_packed_in_rows_and_too_many_go_on_more_pages()
    {
        var frames = Enumerable.Range(0, 300).Select(i => new SpriteSheet.Frame($"o/{i:D3}_f0.png", Solid(30 + i % 50, 20 + i % 70, 1, 2, 3))).ToList();
        frames.Add(new SpriteSheet.Frame("o/big_f0.png", Solid(1100, 480, 4, 5, 6)));
        var pages = SpriteSheet.Arrange(frames, "objects", anchored: false);
        Assert.True(pages.Count > 1);
        Assert.Equal(frames.Count, pages.Sum(p => p.Frames.Count));
        foreach (var page in pages)
        {
            AssertNoOverlap(page);
            if (page.Frames.Count > 1) Assert.True(page.Width <= SpriteSheet.MaxSide && page.Height <= SpriteSheet.MaxSide);
        }
        // Too wide for any page: one of its own.
        Assert.Contains(pages, p => p.Frames.Count == 1 && p.Frames[0].File == "o/big_f0.png");
    }

    /// <summary>Exports two cels as a sheet and returns the export's folder.</summary>
    private (string Sheets, RgbaImage Cel0, RgbaImage Cel1) Export()
    {
        string sheets = Path.Combine(_dir, "sheets");
        var cel0 = Solid(6, 8, 200, 40, 40, mark: 9);
        var cel1 = Solid(5, 8, 40, 200, 40, mark: 99);
        SpriteSheet.Write(Path.Combine(sheets, "rooms", "009_cannon", "costumes", "akos_00BE5A10"), "costume",
        [
            new("rooms/009_cannon/costumes/akos_00BE5A10/cel_000.png", cel0, -3, -8),
            new("rooms/009_cannon/costumes/akos_00BE5A10/cel_001.png", cel1, -2, -8),
        ], anchored: true);
        return (sheets, cel0, cel1);
    }

    /// <summary>The exported sheet enlarged by the nearest pixel, as ComfyUI would hand back an upscale: dropped alpha goes to black.</summary>
    private string Upscale(string sheets, int scale, bool dropAlpha, string name, int extraW = 0)
    {
        string picture = Directory.EnumerateFiles(sheets, "*.png", SearchOption.AllDirectories).Single();
        var png = PngReader.Load(picture);
        var argb = png.ToArgb();
        int w = png.Width * scale + extraW, h = png.Height * scale;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint c = argb[y / scale * png.Width + Math.Min(png.Width - 1, x * png.Width / w)];
                int o = (y * w + x) * 4;
                byte a = (byte)(c >> 24);
                rgba[o] = a == 0 && dropAlpha ? (byte)0 : (byte)(c >> 16);
                rgba[o + 1] = a == 0 && dropAlpha ? (byte)0 : (byte)(c >> 8);
                rgba[o + 2] = a == 0 && dropAlpha ? (byte)0 : (byte)c;
                rgba[o + 3] = dropAlpha ? (byte)255 : a;
            }
        string output = Path.Combine(_dir, "comfy", name);
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        new RgbaImage(w, h, rgba).SavePng(output);
        return Path.GetDirectoryName(output);
    }

    private static uint At(PngImage png, int x, int y) => png.ToArgb()[y * png.Width + x];

    [Fact]
    public void A_sheets_see_through_pixels_near_an_image_take_its_edge_colours_and_stay_see_through()
    {
        // A red image beside a shadow pixel (40% black) on a sheet.
        var image = new RgbaImage(3, 1, [200, 10, 10, 255, 0, 0, 0, 102, 0, 0, 0, 0]);
        var layout = new SpriteSheet.Layout("costume", 32, 16, [new SpriteSheet.Rect("cel_000.png", 4, 4, 3, 1)]);
        var sheet = SpriteSheet.Draw(layout, new Dictionary<string, SpriteSheet.Frame> { ["cel_000.png"] = new("cel_000.png", image) });
        byte[] Pixel(int x, int y)
        {
            int p = (y * sheet.Width + x) * 4;
            return sheet.Data[p..(p + 4)];
        }

        Assert.Equal([200, 10, 10, 255], Pixel(4, 4));
        Assert.Equal([0, 0, 0, 102], Pixel(5, 4));              // the shadow keeps its own colour
        Assert.Equal([200, 10, 10, 0], Pixel(3, 4));             // beside the image: its colour, see-through
        Assert.Equal([200, 10, 10, 0], Pixel(4, 4 + SpriteSheet.BleedReach));
        Assert.Equal([200, 10, 10, 0], Pixel(6, 4));             // round the shadow, from the image
        Assert.Equal([0, 0, 0, 0], Pixel(4, 4 + SpriteSheet.BleedReach + 1)); // past the reach: untouched
        Assert.All(Enumerable.Range(0, sheet.Width * sheet.Height), i => Assert.True(sheet.Data[i * 4 + 3] is 0 or 102 or 255));
    }

    [Fact]
    public void An_upscaled_sheet_named_anything_is_cut_into_the_mods_cels_at_the_scale()
    {
        var (sheets, _, _) = Export();
        string comfy = Upscale(sheets, 4, dropAlpha: false, "ComfyUI_00012_.png");
        var result = SheetUnpacker.Find(sheets, comfy);
        var match = Assert.Single(result.Pictures);
        Assert.NotNull(match.Sheet);
        Assert.Equal(4, match.Scale);
        Assert.True(match.Score > 0.99, $"score {match.Score}");

        string mod = Path.Combine(_dir, "mod");
        SheetUnpacker.Write(result, mod);
        Assert.Equal(4, (int)JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "mod.json")))!["scale"]!);
        var cel0 = PngReader.Load(Path.Combine(mod, "rooms", "009_cannon", "costumes", "akos_00BE5A10", "cel_000.png"));
        Assert.Equal((24, 32), (cel0.Width, cel0.Height));
        Assert.Equal(0xFF000000u | (200u << 16) | (40u << 8) | 40u, At(cel0, 12, 12));
        // The marked top-left game pixel is the cel's own, not a neighbour's or the padding.
        Assert.Equal(9u, At(cel0, 1, 1) >> 16 & 0xFF);
        var cel1 = PngReader.Load(Path.Combine(mod, "rooms", "009_cannon", "costumes", "akos_00BE5A10", "cel_001.png"));
        Assert.Equal((20, 32), (cel1.Width, cel1.Height));
        Assert.Equal(99u, At(cel1, 1, 1) >> 16 & 0xFF);
    }

    [Fact]
    public void A_sheet_that_lost_its_alpha_takes_the_exported_ones()
    {
        string sheets = Path.Combine(_dir, "sheets");
        // A cel with see-through middle columns (3 to 5): smooth enlarging blurs their edges, not their middle.
        var cel = Solid(9, 6, 250, 250, 250);
        for (int y = 0; y < 6; y++)
            for (int x = 3; x <= 5; x++) cel.Data[(y * 9 + x) * 4 + 3] = 0;
        SpriteSheet.Write(Path.Combine(sheets, "akos_00000001"), "costume", [new("rooms/001_x/costumes/akos_00000001/cel_000.png", cel)], anchored: true);
        string comfy = Upscale(sheets, 4, dropAlpha: true, "out.png");
        var result = SheetUnpacker.Find(sheets, comfy);
        Assert.NotNull(Assert.Single(result.Pictures).Sheet);
        string mod = Path.Combine(_dir, "mod");
        SheetUnpacker.Write(result, mod);
        var png = PngReader.Load(Path.Combine(mod, "rooms", "001_x", "costumes", "akos_00000001", "cel_000.png"));
        Assert.Equal(0u, At(png, 4 * 4 + 2, 12) >> 24);
        Assert.Equal(255u, At(png, 1 * 4 + 2, 12) >> 24);
    }

    [Fact]
    public void A_picture_a_little_off_the_scale_is_stretched_to_it()
    {
        var (sheets, _, _) = Export();
        // A workflow that rounded the width up a few pixels.
        string comfy = Upscale(sheets, 4, dropAlpha: false, "a.png", extraW: 3);
        var result = SheetUnpacker.Find(sheets, comfy);
        Assert.Equal(4, Assert.Single(result.Pictures).Scale);
        string mod = Path.Combine(_dir, "mod");
        SheetUnpacker.Write(result, mod);
        var cel0 = PngReader.Load(Path.Combine(mod, "rooms", "009_cannon", "costumes", "akos_00BE5A10", "cel_000.png"));
        Assert.Equal((24, 32), (cel0.Width, cel0.Height));
    }

    [Fact]
    public void A_picture_of_no_sheets_size_or_picture_is_left_out()
    {
        var (sheets, _, _) = Export();
        string comfy = Path.Combine(_dir, "comfy");
        Directory.CreateDirectory(comfy);
        var layout = SpriteSheet.ReadLayout(Directory.EnumerateFiles(sheets, "*" + SpriteSheet.LayoutExtension, SearchOption.AllDirectories).Single());
        Solid(layout.Width * 4, layout.Height * 4, 10, 10, 200).SavePng(Path.Combine(comfy, "other.png"));
        Solid(123, 45, 10, 10, 200).SavePng(Path.Combine(comfy, "odd.png"));
        var result = SheetUnpacker.Find(sheets, comfy);
        Assert.Empty(result.Matched);
        Assert.All(result.Pictures, p => Assert.NotNull(p.Note));
    }
}
