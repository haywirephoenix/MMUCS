using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using SkiaSharp;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>A hi-res actor is cut by its z-plane with the plane's stair-steps smoothed (SmoothMask).</summary>
public class SmoothMaskTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    private static bool[] Pixels(int w, int h, Func<int, int, bool> set)
    {
        var p = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                p[y * w + x] = set(x, y);
        return p;
    }

    [Fact]
    public void A_rectangle_keeps_its_sides_and_only_nicks_its_corners()
    {
        var loops = SmoothMask.Outline.Trace(Pixels(10, 10, (x, y) => x is >= 2 and < 6 && y is >= 2 and < 5), 10, 10);
        var runs = Assert.Single(loops);
        Assert.Equal(4, runs.Count);
        var points = SmoothMask.Smooth(runs);
        Assert.Equal(8, points.Count);
        foreach (var p in points)
        {
            Assert.True(p.X is >= 2 and <= 6 && p.Y is >= 2 and <= 5);
            float fromCorner = Math.Min(Math.Min(Math.Abs(p.X - 2), Math.Abs(p.X - 6)), Math.Min(Math.Abs(p.Y - 2), Math.Abs(p.Y - 5)));
            Assert.True(fromCorner < 0.01f); // on a side
        }
    }

    [Fact]
    public void A_one_pixel_staircase_becomes_a_straight_line()
    {
        // Below the diagonal: the outline's staircase from (1,1) down to (8,8).
        var loops = SmoothMask.Outline.Trace(Pixels(12, 12, (x, y) => x < 8 && y < 8 && x < y), 12, 12);
        var points = SmoothMask.Smooth(Assert.Single(loops));
        // The points along the staircase (away from its two ends) lie on x - y = -0.5.
        var diagonal = points.Where(p => p.X > 1.5f && p.X < 6.5f && p.Y > 1.5f && p.Y < 7.5f && p.X > 0.01f).ToList();
        Assert.True(diagonal.Count >= 4);
        Assert.All(diagonal, p => Assert.Equal(-0.5f, p.X - p.Y, 3));
    }

    [Fact]
    public void A_hole_is_a_loop_of_its_own()
    {
        var loops = SmoothMask.Outline.Trace(Pixels(8, 8, (x, y) => x is >= 1 and < 7 && y is >= 1 and < 7 && !(x is >= 3 and < 5 && y is >= 3 and < 5)), 8, 8);
        Assert.Equal(2, loops.Count);
    }

    [Fact]
    public void Pixels_touching_at_a_corner_are_kept_apart()
    {
        var loops = SmoothMask.Outline.Trace(Pixels(4, 4, (x, y) => (x, y) is (1, 1) or (2, 2)), 4, 4);
        Assert.Equal(2, loops.Count);
        Assert.All(loops, l => Assert.Equal(4, l.Count));
    }

    [Fact]
    public void Cuts_a_hi_res_layer_where_the_plane_is_at_the_scale_drawn()
    {
        // A plane over the room's left half; a white layer over the room drawn at 4 device pixels a room pixel.
        var plane = new ZPlane(20, 10);
        for (int y = 0; y < 10; y++) plane.Data[y * 20 + 0] = 0xFF; // x 0..7
        var mask = RoomScene.MaskImage(plane, 160, 10);
        using var bitmap = new SKBitmap(640, 40);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(4);
        var bounds = SKRect.Create(0, 0, 160, 10);
        canvas.SaveLayer(bounds, null);
        canvas.DrawRect(bounds, new SKPaint { Color = SKColors.White });
        SmoothMask.CutOut(canvas, mask, bounds, new SKPaint { BlendMode = SKBlendMode.DstOut });
        canvas.Restore();
        canvas.Flush();
        Assert.Equal(0, bitmap.GetPixel(10, 20).Alpha);    // room x 2.5: hidden
        Assert.Equal(255, bitmap.GetPixel(60, 20).Alpha);  // room x 15: shown
        Assert.Equal(255, bitmap.GetPixel(600, 20).Alpha); // past the first tile
    }

    [Fact]
    public void A_wide_room_s_planes_cut_as_the_masks_do_away_from_their_edges()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        RoomModel town = null;
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
            if (RoomModel.TryCreate(lflf, out var room) && room.RoomNo == 15) { town = room; break; }
        Assert.NotNull(town);
        var planes = RoomScene.Planes(town, []);
        Assert.Equal(6, planes.Length);
        const int scale = 4;
        foreach (var plane in planes)
        {
            var mask = RoomScene.MaskImage(plane, town.Width, town.Height);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var bitmap = new SKBitmap(town.Width * scale, town.Height * scale);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(scale);
                var bounds = SKRect.Create(0, 0, town.Width, town.Height);
                canvas.SaveLayer(bounds, null);
                canvas.DrawRect(bounds, new SKPaint { Color = SKColors.White });
                SmoothMask.CutOut(canvas, mask, bounds, new SKPaint { BlendMode = SKBlendMode.DstOut });
                canvas.Restore();
            }
            output.WriteLine($"plane: {clock.ElapsedMilliseconds} ms for the whole room at {scale}x");
            // Each room pixel whose 5×5 neighbours are all alike is cut (or not) at its middle as the mask says.
            int checkedPixels = 0;
            for (int y = 2; y < town.Height - 2; y += 3)
                for (int x = 2; x < town.Width - 2; x += 3)
                {
                    bool set = plane.IsSet(x, y), alike = true;
                    for (int j = -2; j <= 2 && alike; j++)
                        for (int i = -2; i <= 2 && alike; i++)
                            alike = plane.IsSet(x + i, y + j) == set;
                    if (!alike) continue;
                    checkedPixels++;
                    Assert.Equal(set ? 0 : 255, bitmap.GetPixel(x * scale + scale / 2, y * scale + scale / 2).Alpha);
                }
            Assert.True(checkedPixels > 1000);
        }
    }
}
