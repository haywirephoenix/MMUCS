using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SkiaSharp;

namespace MMUCS.Player.Rooms;

/// <summary>
/// A z-plane mask (an alpha image in room pixels, <see cref="RoomScene.MaskImage"/>) with its stair-stepped edges smoothed,
/// for cutting a hi-res actor: drawn scaled up as it is, the mask's game-pixel steps show along the actor's cut. Its outline
/// is traced once along the pixels' edges, each staircase (steps up to <see cref="StepMax"/> game pixels across, alternating
/// turns) straightened through its steps' middles, and other corners only nicked (<see cref="Chamfer"/>), so long straight
/// edges and real corners stay where they are; it's then drawn antialiased, in tiles of <see cref="Tile"/> room pixels at the
/// scale the canvas shows the room (a power of two, up to <see cref="MaxScale"/>), each made when first drawn.
/// </summary>
/// <remarks>
/// Worked out from the mask alone: the edges move by at most half a step, about where an upscaled background's edges are.
/// Kept with the mask image (<see cref="Of"/>), so every scene that shares the masks shares them.
/// </remarks>
public sealed class SmoothMask
{
    /// <summary>Whether hi-res actors are cut by the smoothed masks (else by the masks as they are).</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>The longest step (game pixels) of a staircase that's straightened.</summary>
    public const int StepMax = 2;

    /// <summary>How far along a staircase's long runs (game pixels) the straightening reaches from each corner.</summary>
    public const float RunReach = 4;

    /// <summary>How much of a corner that isn't a staircase's is cut off along each side (game pixels).</summary>
    public const float Chamfer = 0.35f;

    /// <summary>A tile's size in room pixels.</summary>
    public const int Tile = 64;

    public const int MaxScale = 8;

    /// <summary>The most tiles kept per mask before they're all let go.</summary>
    private const int MaxTiles = 192;

    private static readonly ConditionalWeakTable<SKImage, SmoothMask> ByMask = [];

    private static readonly SKPaint Fill = new() { IsAntialias = true, Color = SKColors.White, Style = SKPaintStyle.Fill };

    private static readonly SKSamplingOptions Linear = new(SKFilterMode.Linear);

    private readonly SKImage _mask;
    private List<(SKPath Path, SKRect Bounds)> _loops;
    private readonly Dictionary<(int Scale, int X, int Y), SKImage> _tiles = [];

    private SmoothMask(SKImage mask) => _mask = mask;

    /// <summary>The smoothed mask of <paramref name="mask"/>, made the first time it's asked for.</summary>
    public static SmoothMask Of(SKImage mask) => ByMask.GetValue(mask, m => new SmoothMask(m));

    /// <summary>
    /// Cuts <paramref name="mask"/> out of what's drawn over <paramref name="bounds"/> (room pixels) with <paramref name="paint"/>
    /// (destination-out): smoothed when <see cref="Enabled"/> and the canvas shows a room pixel at 2 or more device pixels,
    /// else the mask itself.
    /// </summary>
    public static void CutOut(SKCanvas canvas, SKImage mask, SKRect bounds, SKPaint paint)
    {
        var m = canvas.TotalMatrix;
        float shown = MathF.Max(MathF.Abs(m.ScaleX) + MathF.Abs(m.SkewY), MathF.Abs(m.ScaleY) + MathF.Abs(m.SkewX));
        if (!Enabled || shown < 1.5f)
        {
            canvas.DrawImage(mask, 0, 0, paint);
            return;
        }
        int scale = 2;
        while (scale < MaxScale && scale < shown - 0.01f) scale *= 2;
        var smooth = Of(mask);
        if (smooth.Loops() is not { } loops)
        {
            canvas.DrawImage(mask, 0, 0, paint); // not in memory: drawn as it is
            return;
        }
        var clip = SKRect.Intersect(bounds, SKRect.Create(0, 0, mask.Width, mask.Height));
        if (clip.IsEmpty) return;
        int x0 = (int)MathF.Floor(clip.Left / Tile), x1 = (int)MathF.Ceiling(clip.Right / Tile);
        int y0 = (int)MathF.Floor(clip.Top / Tile), y1 = (int)MathF.Ceiling(clip.Bottom / Tile);
        for (int ty = y0; ty < y1; ty++)
            for (int tx = x0; tx < x1; tx++)
                if (smooth.TileImage(loops, scale, tx, ty) is { } tile)
                    canvas.DrawImage(tile, SKRect.Create(tx * Tile, ty * Tile, Tile, Tile), Linear, paint);
    }

    /// <summary>A tile at <paramref name="scale"/>, or null where the mask has nothing.</summary>
    private SKImage TileImage(List<(SKPath Path, SKRect Bounds)> loops, int scale, int tx, int ty)
    {
        lock (_tiles)
        {
            if (_tiles.TryGetValue((scale, tx, ty), out var tile)) return tile;
            if (_tiles.Count >= MaxTiles) _tiles.Clear(); // the old tiles are left to the finalizer: a frame may still be drawing one
            var area = SKRect.Create(tx * Tile, ty * Tile, Tile, Tile);
            using var path = new SKPath { FillType = SKPathFillType.EvenOdd };
            foreach (var (loop, b) in loops)
                if (b.IntersectsWith(area)) path.AddPath(loop);
            if (!path.IsEmpty)
            {
                int size = Tile * scale;
                using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Alpha8, SKAlphaType.Premul));
                var c = surface.Canvas;
                c.Clear(SKColors.Transparent);
                c.Scale(scale);
                c.Translate(-area.Left, -area.Top);
                c.DrawPath(path, Fill);
                tile = surface.Snapshot();
            }
            _tiles[(scale, tx, ty)] = tile;
            return tile;
        }
    }

    /// <summary>The smoothed outline's closed loops (outsides and holes, filled even-odd) with their bounds; null if the mask can't be read.</summary>
    private List<(SKPath Path, SKRect Bounds)> Loops()
    {
        lock (this)
        {
            if (_loops != null) return _loops;
            using var pixels = _mask.PeekPixels();
            if (pixels == null || pixels.ColorType != SKColorType.Alpha8) return null;
            var span = pixels.GetPixelSpan();
            int w = _mask.Width, h = _mask.Height, rowBytes = pixels.RowBytes;
            var set = new bool[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    set[y * w + x] = span[y * rowBytes + x] != 0;
            _loops = [];
            foreach (var outline in Outline.Trace(set, w, h))
            {
                var points = Smooth(outline);
                if (points.Count < 3) continue;
                var path = new SKPath();
                path.AddPoly([.. points], close: true);
                _loops.Add((path, path.Bounds));
            }
            return _loops;
        }
    }

    /// <summary>A traced loop's points once smoothed: each run's ends moved in from its corners, by <see cref="Inset"/>.</summary>
    public static List<SKPoint> Smooth(List<Outline.Run> runs)
    {
        int n = runs.Count;
        var points = new List<SKPoint>(n * 2);
        // A run is a step when it turns one way into it and the other out of it (a staircase's), rather than the same way (a corner's side).
        bool Step(int i) => Outline.Right(runs[(i - 1 + n) % n].Dir, runs[i].Dir) != Outline.Right(runs[i].Dir, runs[(i + 1) % n].Dir);
        var step = new bool[n];
        for (int i = 0; i < n; i++) step[i] = Step(i);
        for (int i = 0; i < n; i++)
        {
            int prev = (i - 1 + n) % n, next = (i + 1) % n;
            var r = runs[i];
            float start = Inset(r.Length, step[i], runs[prev].Length), end = Inset(r.Length, step[i], runs[next].Length);
            var (dx, dy) = Outline.Delta(r.Dir);
            var a = new SKPoint(r.X + dx * start, r.Y + dy * start);
            var b = new SKPoint(r.X + dx * (r.Length - end), r.Y + dy * (r.Length - end));
            if (points.Count == 0 || points[^1] != a) points.Add(a);
            if (b != a) points.Add(b);
        }
        if (points.Count > 1 && points[0] == points[^1]) points.RemoveAt(points.Count - 1);
        return points;
    }

    /// <summary>
    /// How far a run of <paramref name="length"/> starts or ends from its corner with a run of <paramref name="other"/>: half way
    /// (up to <see cref="RunReach"/>) on a staircase's step where the corner has a short step, so the line goes through the steps'
    /// middles; else <see cref="Chamfer"/>.
    /// </summary>
    private static float Inset(int length, bool step, int other) =>
        step && Math.Min(length, other) <= StepMax ? MathF.Min(length / 2f, RunReach) : MathF.Min(Chamfer, length / 2f);

    /// <summary>The outlines of a 1-bit image, traced along its pixels' edges.</summary>
    public static class Outline
    {
        /// <summary>A straight run of a loop: from (<see cref="X"/>, <see cref="Y"/>), a pixel corner, <see cref="Length"/> pixels in <see cref="Dir"/>.</summary>
        public readonly record struct Run(int X, int Y, int Dir, int Length);

        /// <summary>The way a direction goes: 0 right, 1 down, 2 left, 3 up.</summary>
        public static (int Dx, int Dy) Delta(int dir) => dir switch { 0 => (1, 0), 1 => (0, 1), 2 => (-1, 0), _ => (0, -1) };

        /// <summary>Whether going from <paramref name="from"/> to <paramref name="to"/> is a right turn (on the screen, y down).</summary>
        public static bool Right(int from, int to) => to == ((from + 1) & 3);

        /// <summary>
        /// Every closed loop around the set pixels of <paramref name="set"/> (<paramref name="width"/>×<paramref name="height"/>,
        /// outside it unset), clockwise on the screen with the set pixels on the right (a hole's loop goes the other way). Where
        /// two set pixels touch only at a corner they're kept apart.
        /// </summary>
        public static List<List<Run>> Trace(bool[] set, int width, int height)
        {
            int w1 = width + 1;
            var outs = new byte[w1 * (height + 1)]; // at each pixel corner, the edges leaving it (a bit per direction)
            bool Set(int x, int y) => x >= 0 && y >= 0 && x < width && y < height && set[y * width + x];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    if (!set[y * width + x]) continue;
                    if (!Set(x, y - 1)) outs[y * w1 + x] |= 1;
                    if (!Set(x + 1, y)) outs[y * w1 + x + 1] |= 2;
                    if (!Set(x, y + 1)) outs[(y + 1) * w1 + x + 1] |= 4;
                    if (!Set(x - 1, y)) outs[(y + 1) * w1 + x] |= 8;
                }
            var loops = new List<List<Run>>();
            for (int v = 0; v < outs.Length; v++)
            {
                while (outs[v] != 0)
                {
                    var runs = new List<Run>();
                    int x = v % w1, y = v / w1;
                    int dir = System.Numerics.BitOperations.TrailingZeroCount(outs[v]);
                    int rx = x, ry = y, length = 0;
                    while (true)
                    {
                        outs[y * w1 + x] &= (byte)~(1 << dir);
                        var (dx, dy) = Delta(dir);
                        x += dx; y += dy; length++;
                        int here = outs[y * w1 + x];
                        if (here == 0) break; // back where it started
                        // On: a right turn first (keeps pixels touching only at a corner apart), else straight, else left.
                        int next = (here & (1 << ((dir + 1) & 3))) != 0 ? (dir + 1) & 3
                            : (here & (1 << dir)) != 0 ? dir
                            : (dir + 3) & 3;
                        if (next == dir) continue;
                        runs.Add(new Run(rx, ry, dir, length));
                        rx = x; ry = y; length = 0; dir = next;
                    }
                    runs.Add(new Run(rx, ry, dir, length));
                    if (runs.Count > 1 && runs[^1].Dir == runs[0].Dir)
                    {
                        // Started part way along a run: the last run and the first are one.
                        var last = runs[^1];
                        runs[0] = new Run(last.X, last.Y, last.Dir, last.Length + runs[0].Length);
                        runs.RemoveAt(runs.Count - 1);
                    }
                    loops.Add(runs);
                }
            }
            return loops;
        }
    }
}
