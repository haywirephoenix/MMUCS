using System;
using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Scumm;
using SkiaSharp;

namespace MMUCS.Player.Rooms;

/// <summary>An object image placed in the room (its top left in room pixels), or a hi-res mod's picture drawn in its place.</summary>
public sealed record SceneObject(RoomObject Object, SKImage Image, int X, int Y, HiResImage HiRes = null)
{
    /// <summary>The game's image of a hi-res object as an index image (<see cref="PaletteImages.Indices"/>), made when a shade needs what's under it; or null.</summary>
    public Lazy<SKImage> Indices { get; init; }
}

/// <summary>
/// An actor's frame placed in the room: its top left in room pixels, drawn <paramref name="Scale"/> times its
/// size, cut by z-plane <paramref name="ZPlane"/> (0: none). Actors are drawn in order of
/// <paramref name="Depth"/> (y before elevation), then <paramref name="Actor"/>. <paramref name="HiRes"/> is its hi-res mod
/// cels' layer, drawn over the image (which has holes where they cover), or null.
/// </summary>
public sealed record SceneActor(SKImage Image, float X, float Y, float Scale = 1, int ZPlane = 0, int Depth = 0, int Actor = 0, SKImage Shadow = null, SKImage Light = null,
    HiResActor HiRes = null, float ScaleY = 0, SKRectI ShadowArea = default, SKRectI LightArea = default)
{
    /// <summary>The image's scale down (<see cref="ScaleY"/>, or <see cref="Scale"/>, its scale across, when that's 0).</summary>
    public float Down => ScaleY > 0 ? ScaleY : Scale;

    /// <summary>The frame's size: its image's, or its hi-res layer's when it has no image (its hi-res cels cover it whole); 0 draws nothing.</summary>
    public int Width => Image?.Width ?? HiRes?.Indices.Width ?? 0;

    public int Height => Image?.Height ?? HiRes?.Indices.Height ?? 0;

    /// <summary>
    /// The colours under it that <see cref="Shadow"/> shades, first to last (its tables leave the others alone,
    /// <c>ScreenPalette.ShadowRanges</c>), or null for all of them.
    /// </summary>
    public (int Start, int End)? ShadowRange { get; init; }

    /// <summary>Where a layer cut to <paramref name="area"/> of the frame (empty: the whole frame) goes in its <paramref name="bounds"/>.</summary>
    public SKRect Place(SKRect bounds, SKRectI area) => area.IsEmpty ? bounds
        : SKRect.Create(bounds.Left + area.Left * Scale, bounds.Top + area.Top * Down, area.Width * Scale, area.Height * Down);
}

/// <summary>
/// A room as the engine draws it, ready to draw on any thread: the background, the objects shown in the
/// engine's draw order, then the actors in theirs, each cut by its z-plane (the room's planes with the shown
/// objects' planes over them). Everything is in room pixels; the images belong to whoever built the scene
/// (the Room viewer frees its own, <see cref="RoomSceneBuilder"/> leaves them to the garbage collector).
/// </summary>
public sealed class RoomScene
{
    private static readonly SKPaint MaskOut = new() { BlendMode = SKBlendMode.DstOut };

    /// <summary>A room with nothing in it (the canvas stays black).</summary>
    public static RoomScene Blank { get; } = new();

    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>The background and where its top left is (a full-width object image can stand in for the room's own).</summary>
    public SKImage Background { get; init; }
    public int BackgroundX { get; init; }
    public int BackgroundY { get; init; }

    /// <summary>A hi-res mod's background, drawn in place of <see cref="Background"/>, or null.</summary>
    public HiResImage HiResBackground { get; init; }

    /// <summary>The game's background under <see cref="HiResBackground"/>, an alpha image of its indices (<see cref="HiResTint.Indices"/>), or null.</summary>
    public SKImage BackgroundIndices { get; init; }

    /// <summary>
    /// Where the background covers, in room pixels: the hi-res background's place, else the background image's,
    /// else the room's size. The game view cuts the room's objects and actors to it, so a room whose background
    /// isn't widened yet shows black beside it rather than actors and objects over nothing.
    /// </summary>
    public SKRect BackgroundBounds =>
        HiResBackground is { } hi ? SKRect.Create(hi.X, hi.Y, hi.Width, hi.Height)
        : Background != null ? SKRect.Create(BackgroundX, BackgroundY, Background.Width, Background.Height)
        : SKRect.Create(0, 0, Width, Height);

    /// <summary>Object images in draw order, later ones on top.</summary>
    public IReadOnlyList<SceneObject> Objects { get; init; } = [];

    /// <summary>Actors, in any order: <see cref="Draw"/> sorts them as the engine does.</summary>
    public IReadOnlyList<SceneActor> Actors { get; init; } = [];

    /// <summary>
    /// The colours on the screen as a palette strip (<see cref="PaletteImages.Strip"/>) when the background's,
    /// objects' and actors' images are index images (<see cref="PaletteImages"/>), drawn in these colours; null
    /// when they're in colour already.
    /// </summary>
    public SKImage Palette { get; init; }

    /// <summary>
    /// How bright the screen shows each index against the colour it was made in, as a strip (<see cref="HiResTint.FadeStrip"/>),
    /// or null (no change): a hi-res actor's cels follow it where the game's colour under them is black, so a fade to black
    /// leaves no outlines showing.
    /// </summary>
    public SKImage Fade { get; init; }

    /// <summary>
    /// The room's light on each index (<c>ScreenPalette.Light</c>, an RGB triple for each, 255: none), or null: what a hi-res
    /// actor tinted evenly (<see cref="HiResActor.EvenTint"/>) spreads over itself, its colours' other changes kept as they are.
    /// </summary>
    public short[] Light { get; init; }

    /// <summary>The z-plane masks (plane 1 first) as alpha images of the room's size: opaque where they hide actors.</summary>
    public IReadOnlyList<SKImage> ZMasks { get; init; } = [];

    /// <summary>The same room with other actors (the background, objects and planes are shared).</summary>
    public RoomScene WithActors(IReadOnlyList<SceneActor> actors) => new()
    {
        Width = Width, Height = Height,
        Background = Background, BackgroundX = BackgroundX, BackgroundY = BackgroundY, HiResBackground = HiResBackground, BackgroundIndices = BackgroundIndices,
        Objects = Objects, Actors = actors ?? [], ZMasks = ZMasks, Palette = Palette, Fade = Fade, Light = Light,
    };

    /// <summary>
    /// Draws the room at room pixels on <paramref name="canvas"/> (transform it to place and scale the room).
    /// <paramref name="beforeActors"/> draws between the objects and the actors (the Room viewer's tinted
    /// planes), so what a plane hides shows through the actors' cut-outs. With <paramref name="cutColor"/>,
    /// pixels a plane hides are painted in that colour instead of left out.
    /// </summary>
    public void Draw(SKCanvas canvas, SKSamplingOptions sampling, Action<SKCanvas> beforeActors = null, SKColor? cutColor = null)
    {
        if (HiResBackground != null) HiResBackground.Draw(canvas);
        else if (Background != null) DrawImage(canvas, Background, SKRect.Create(BackgroundX, BackgroundY, Background.Width, Background.Height), sampling, Palette);
        foreach (var o in Objects)
            if (o.HiRes != null) o.HiRes.Draw(canvas);
            else if (o.Image != null) DrawImage(canvas, o.Image, SKRect.Create(o.X, o.Y, o.Image.Width, o.Image.Height), sampling, Palette);
        beforeActors?.Invoke(canvas);
        // In draw order, sorted into this thread's list (drawn every frame: Ordered's sort made a few objects each time).
        var ordered = _ordered ??= [];
        ordered.Clear();
        for (int i = 0; i < Actors.Count; i++)
        {
            var a = Actors[i];
            if (a == null || a.Width == 0) continue;
            // Insertion, after any equal: stable, as OrderBy is (a handful of actors).
            int at = ordered.Count;
            while (at > 0 && (ordered[at - 1].Depth > a.Depth || ordered[at - 1].Depth == a.Depth && ordered[at - 1].Actor > a.Actor)) at--;
            ordered.Insert(at, a);
        }
        for (int i = 0; i < ordered.Count; i++)
        {
            var a = ordered[i];
            // A shade whose tables change some colours only, over what's drawn in indices: kept off the rest of what's under it.
            var outOfRange = a.Shadow != null && a.ShadowRange != null && Palette != null ? OutOfRange(ordered, i, a.ShadowRange.Value) : null;
            DrawActor(canvas, a, Mask(a.ZPlane), sampling, cutColor, Palette, Fade, Light, outOfRange);
        }
        ordered.Clear(); // lets go of the frame's actors
    }

    /// <summary>
    /// What's under <paramref name="place"/> before actor <paramref name="before"/> of <paramref name="ordered"/> is drawn, as
    /// its game colours outside <paramref name="start"/> to <paramref name="end"/>: white there, black in it
    /// (<see cref="PaletteImages.DrawRange"/>): the background, the objects, then the actors drawn before it, each cut by its plane.
    /// </summary>
    private Action<SKCanvas, SKRect> OutOfRange(List<SceneActor> ordered, int before, (int Start, int End) range) =>
        (canvas, place) => OutOfRange(canvas, place, ordered, before, range.Start, range.End);

    private void OutOfRange(SKCanvas canvas, SKRect place, List<SceneActor> ordered, int before, int start, int end)
    {
        canvas.Save();
        canvas.ClipRect(place);
        if (BackgroundIndices is { } under)
            PaletteImages.DrawRange(canvas, under, SKRect.Create(BackgroundX, BackgroundY, under.Width, under.Height), start, end, alpha: true, zeroDrawn: true);
        else if (Background is { } background)
            PaletteImages.DrawRange(canvas, background, SKRect.Create(BackgroundX, BackgroundY, background.Width, background.Height), start, end);
        foreach (var o in Objects)
            if ((o.HiRes == null ? o.Image : o.Indices?.Value) is { } image)
            {
                var at = SKRect.Create(o.X, o.Y, image.Width, image.Height);
                if (at.IntersectsWith(place)) PaletteImages.DrawRange(canvas, image, at, start, end);
            }
        for (int k = 0; k < before; k++)
        {
            var b = ordered[k];
            var bounds = SKRect.Create(b.X, b.Y, b.Width * b.Scale, b.Height * b.Down);
            if (!bounds.IntersectsWith(place)) continue;
            var mask = Mask(b.ZPlane);
            if (mask != null) canvas.SaveLayer(SKRect.Intersect(bounds, place), null);
            if (b.Image != null) PaletteImages.DrawRange(canvas, b.Image, bounds, start, end);
            if (b.HiRes != null) PaletteImages.DrawRange(canvas, b.HiRes.Indices, bounds, start, end, alpha: true);
            if (mask == null) continue;
            canvas.DrawImage(mask, 0, 0, MaskOut);
            canvas.Restore();
        }
        canvas.Restore();
    }

    private static readonly SKPaint Lighten = new() { BlendMode = SKBlendMode.Lighten }, KeepIn = new() { BlendMode = SKBlendMode.DstIn };

    /// <summary>
    /// Draws a shade <paramref name="layer"/> over <paramref name="place"/> (into a layer that blends it), lightened to white
    /// where <paramref name="outOfRange"/> draws white (colours its tables leave alone), kept to the layer's own pixels.
    /// </summary>
    private static void ShadeLayer(SKCanvas canvas, SKImage layer, SKRect place, SKSamplingOptions sampling, Action<SKCanvas, SKRect> outOfRange)
    {
        canvas.DrawImage(layer, place, sampling);
        if (outOfRange == null) return;
        canvas.SaveLayer(place, Lighten);
        outOfRange(canvas, place);
        canvas.Restore();
        canvas.DrawImage(layer, place, sampling, KeepIn);
    }

    [ThreadStatic] private static List<SceneActor> _ordered;

    /// <summary>An image over <paramref name="bounds"/>: in colour, or an index image in <paramref name="palette"/>'s colours.</summary>
    private static void DrawImage(SKCanvas canvas, SKImage image, SKRect bounds, SKSamplingOptions sampling, SKImage palette, SKPaint paint = null)
    {
        if (palette != null) PaletteImages.Draw(canvas, image, palette, bounds, sampling, paint);
        else canvas.DrawImage(image, bounds, sampling, paint);
    }

    /// <summary>Actors in the engine's draw order: by y before elevation, then actor number.</summary>
    public static IEnumerable<SceneActor> Ordered(IEnumerable<SceneActor> actors) =>
        actors.Where(a => a != null && a.Width > 0).OrderBy(a => a.Depth).ThenBy(a => a.Actor);

    /// <summary>The mask of plane <paramref name="plane"/> (from 1), or null.</summary>
    public SKImage Mask(int plane) => plane > 0 && plane <= ZMasks.Count ? ZMasks[plane - 1] : null;

    /// <summary>
    /// Draws an actor's frame with the pixels behind its z-plane removed (the engine skips masked pixels):
    /// the frame goes into a layer and the plane's mask, in room pixels, cuts it out. With <paramref name="palette"/>
    /// the frame is an index image, drawn in its colours; its hi-res cels follow <paramref name="fade"/> (<see cref="Fade"/>) where they can't follow those.
    /// </summary>
    public static void DrawActor(SKCanvas canvas, SceneActor a, SKImage mask, SKSamplingOptions sampling, SKColor? cutColor = null, SKImage palette = null,
        SKImage fade = null, short[] light = null, Action<SKCanvas, SKRect> outOfRange = null)
    {
        var bounds = SKRect.Create(a.X, a.Y, a.Width * a.Scale, a.Height * a.Down);
        // The frame's picture (none when its hi-res cels cover it whole), then its hi-res cels over it (tinted to the screen's colours).
        void Frame(SKPaint paint)
        {
            if (a.Image != null) DrawImage(canvas, a.Image, bounds, sampling, palette, paint);
            a.HiRes?.Draw(canvas, bounds, palette, paint, fade, light: light);
        }
        if (mask == null)
        {
            Frame(null);
            if (a.Shadow != null && outOfRange != null)
            {
                var place = a.Place(bounds, a.ShadowArea);
                canvas.SaveLayer(place, Multiply);
                ShadeLayer(canvas, a.Shadow, place, sampling, outOfRange);
                canvas.Restore();
            }
            else if (a.Shadow != null) canvas.DrawImage(a.Shadow, a.Place(bounds, a.ShadowArea), sampling, Multiply);
            a.HiRes?.DrawShadow(canvas, bounds, Multiply);
            if (a.Light != null) canvas.DrawImage(a.Light, a.Place(bounds, a.LightArea), sampling, Dodge);
            return;
        }
        if (cutColor is { } color)
        {
            // The hidden pixels in the colour: the frame's shape, tinted, kept only where the mask is.
            canvas.SaveLayer(bounds, null);
            using (var tint = new SKPaint { ColorFilter = SKColorFilter.CreateBlendMode(color, SKBlendMode.SrcIn) })
                Frame(tint);
            using (var keep = new SKPaint { BlendMode = SKBlendMode.DstIn })
                canvas.DrawImage(mask, 0, 0, keep);
            canvas.Restore();
        }
        else if (a.Scale == 1 && a.Down == 1 && a.HiRes == null && a.Image != null && outOfRange == null)
        {
            // The frame and its shade cut by the plane once for where they stand (on the CPU, in room pixels),
            // and drawn as they are: no offscreen layers, and nothing cut where the plane has nothing under them.
            int x = (int)MathF.Round(a.X), y = (int)MathF.Round(a.Y);
            DrawImage(canvas, Cut(a.Image, x, y, mask), bounds, sampling, palette);
            if (a.Shadow != null)
                canvas.DrawImage(Cut(a.Shadow, x + a.ShadowArea.Left, y + a.ShadowArea.Top, mask), a.Place(bounds, a.ShadowArea), sampling, Multiply);
            if (a.Light != null)
                canvas.DrawImage(Cut(a.Light, x + a.LightArea.Left, y + a.LightArea.Top, mask), a.Place(bounds, a.LightArea), sampling, Dodge);
            return;
        }
        // In a layer the plane's mask cuts, in room pixels; a hi-res frame's by the mask with its steps smoothed (SmoothMask).
        canvas.SaveLayer(bounds, null);
        Frame(null);
        CutOut(canvas, mask, bounds, a.HiRes != null);
        canvas.Restore();
        // The shade (the hi-res cels' own with it), cut by the same plane, multiplied onto what's under it (the actor
        // included); then the light.
        Cut(canvas, a.Shadow, a.Place(bounds, a.ShadowArea), Multiply, a.HiRes is { HasShadow: true } ? a.HiRes : null, bounds, mask, sampling, a.HiRes != null, outOfRange);
        Cut(canvas, a.Light, a.Place(bounds, a.LightArea), Dodge, null, bounds, mask, sampling, a.HiRes != null);
    }

    /// <summary>Cuts <paramref name="mask"/> out of the layer over <paramref name="bounds"/>: <paramref name="smooth"/>, by <see cref="SmoothMask"/>.</summary>
    private static void CutOut(SKCanvas canvas, SKImage mask, SKRect bounds, bool smooth)
    {
        if (smooth) SmoothMask.CutOut(canvas, mask, bounds, MaskOut);
        else canvas.DrawImage(mask, 0, 0, MaskOut);
    }

    /// <summary>
    /// A shade or light <paramref name="layer"/> over <paramref name="place"/> (and <paramref name="hiRes"/>'s own shadows, over
    /// <paramref name="bounds"/>) cut by <paramref name="mask"/> (<paramref name="smooth"/>: with its steps smoothed), blended with <paramref name="blend"/>.
    /// </summary>
    private static void Cut(SKCanvas canvas, SKImage layer, SKRect place, SKPaint blend, HiResActor hiRes, SKRect bounds, SKImage mask, SKSamplingOptions sampling,
        bool smooth, Action<SKCanvas, SKRect> outOfRange = null)
    {
        if (layer == null && hiRes == null) return;
        canvas.SaveLayer(bounds, blend);
        if (layer != null) ShadeLayer(canvas, layer, place, sampling, outOfRange);
        hiRes?.DrawShadow(canvas, bounds, null);
        CutOut(canvas, mask, bounds, smooth);
        canvas.Restore();
    }

    /// <summary>The cuts made of an image, by where it stood and the mask: an actor standing still is cut once.</summary>
    private sealed class Cuts
    {
        public readonly Dictionary<(int X, int Y, SKImage Mask), SKImage> ByPlace = [];
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SKImage, Cuts> CutsOf = [];

    /// <summary>
    /// <paramref name="image"/> (32-bit, in memory) with the pixels <paramref name="mask"/> hides at (<paramref name="x"/>,
    /// <paramref name="y"/>) in the room left out; the image itself when the mask hides none of it, or when either
    /// isn't in memory. Kept while the image lives, for a few places (an actor walking makes a new cut each step).
    /// </summary>
    public static SKImage Cut(SKImage image, int x, int y, SKImage mask)
    {
        var cuts = CutsOf.GetOrCreateValue(image);
        lock (cuts)
        {
            if (cuts.ByPlace.TryGetValue((x, y, mask), out var cut)) return cut;
            cut = MakeCut(image, x, y, mask) ?? image;
            if (cuts.ByPlace.Count >= 8) cuts.ByPlace.Clear(); // the old cuts are left to the finalizer: a frame may still be drawing one
            cuts.ByPlace[(x, y, mask)] = cut;
            return cut;
        }
    }

    private static SKImage MakeCut(SKImage image, int x, int y, SKImage mask)
    {
        using var pixels = image.PeekPixels();
        using var plane = mask.PeekPixels();
        if (pixels == null || plane == null || pixels.ColorType is not (SKColorType.Rgba8888 or SKColorType.Bgra8888) || plane.ColorType != SKColorType.Alpha8) return null;
        var from = pixels.GetPixelSpan();
        var hides = plane.GetPixelSpan();
        int w = image.Width, h = image.Height, mw = mask.Width, mh = mask.Height;
        byte[] rgba = null;
        for (int j = 0; j < h; j++)
        {
            int my = y + j;
            if (my < 0 || my >= mh) continue;
            for (int i = 0; i < w; i++)
            {
                int mx = x + i;
                if (mx < 0 || mx >= mw || hides[my * plane.RowBytes + mx] == 0) continue;
                int o = j * pixels.RowBytes + i * 4;
                if (from[o + 3] == 0) continue;
                if (rgba == null)
                {
                    rgba = new byte[w * h * 4];
                    for (int r = 0; r < h; r++) from.Slice(r * pixels.RowBytes, w * 4).CopyTo(rgba.AsSpan(r * w * 4));
                }
                rgba.AsSpan(j * w * 4 + i * 4, 4).Clear();
            }
        }
        return rgba == null ? null : SKImage.FromPixelCopy(new SKImageInfo(w, h, pixels.ColorType, pixels.AlphaType), rgba, w * 4);
    }

    /// <summary>
    /// How a shadow layer draws: the engine turns each colour under a shadow pixel into its shadow table's
    /// (the colour scaled by the table's factors), so the layer, in those factors, multiplies.
    /// </summary>
    private static readonly SKPaint Multiply = new() { BlendMode = SKBlendMode.Multiply };

    /// <summary>
    /// How a light layer draws: a shadow table that brightens multiplies the colour under it by more than 1,
    /// clamped to white, which colour dodge does (what's under ÷ (1 − the layer's amount)).
    /// </summary>
    private static readonly SKPaint Dodge = new() { BlendMode = SKBlendMode.ColorDodge };

    /// <summary>A z-plane as an alpha image of <paramref name="width"/>×<paramref name="height"/>: opaque where it hides actors.</summary>
    public static SKImage MaskImage(ZPlane plane, int width, int height)
    {
        var alpha = new byte[width * height];
        for (int y = 0; y < height && y < plane.Height; y++)
        {
            int row = y * plane.Strips, o = y * width;
            for (int s = 0; s < plane.Strips; s++)
            {
                byte b = plane.Data[row + s];
                if (b == 0) continue;
                for (int bit = 0, x = s * 8; bit < 8 && x < width; bit++, x++)
                    if ((b & (0x80 >> bit)) != 0) alpha[o + x] = 255;
            }
        }
        var info = new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul);
        return SKImage.FromPixelCopy(info, alpha, width);
    }

    /// <summary>
    /// The planes actors are cut by while <paramref name="shown"/> objects are drawn (in draw order, each
    /// with the image it shows, from 0): the room's planes with each object's written over them, a later one
    /// over an earlier one's. Callers that keep the decoded planes pass them in (<paramref name="roomPlanes"/>,
    /// <paramref name="objectPlanes"/>); otherwise they're decoded here.
    /// </summary>
    public static ZPlane[] Planes(RoomModel room, IEnumerable<(RoomObject Object, int Image)> shown,
        Func<RoomObject, int, ZPlane[]> objectPlanes = null, ZPlane[] roomPlanes = null)
    {
        int count = ZPlanes.Count(room);
        if (count == 0 || room.Width <= 0) return [];
        objectPlanes ??= (o, image) => ZPlanes.Object(o, image);
        return ZPlanes.Compose(roomPlanes ?? ZPlanes.Room(room), count, room.Width, room.Height, shown.Select(s => (s.Object, objectPlanes(s.Object, s.Image))));
    }
}
