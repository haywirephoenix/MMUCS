using System;
using System.Collections.Generic;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using SkiaSharp;

namespace MMUCS.Player.Rooms;

/// <summary>
/// An object image in palette indices, placed in the room, with the index it leaves out. With <paramref name="HiRes"/>
/// a hi-res mod's picture is drawn in its place (<paramref name="Scale"/> of its pixels to a game pixel), tinted by
/// the image's indices from <paramref name="Palette"/>, the colours the picture was made in.
/// </summary>
public sealed record IndexedObject(RoomObject Object, IndexedSurface Surface, int Transparent, int X, int Y,
    SKImage HiRes = null, int Scale = 1, byte[] Palette = null)
{
    internal readonly Lazy<(SKImage Indices, bool[] Used)> Tint = new(() => (HiResTint.Indices(Surface), HiResTint.Used(Surface)));

    /// <summary>The image as an index image (<see cref="PaletteImages"/>), made once.</summary>
    internal readonly Lazy<SKImage> Indices = new(() => PaletteImages.Indices(Surface, Transparent));
}

/// <summary>
/// A room as the engine keeps it before it's shown: the background and the objects shown, in palette
/// indices, and the z-plane masks. <see cref="Colour"/> makes the <see cref="RoomScene"/> for the colours on
/// the screen, so the room changes with the palette (the scripts' fades and lights) as it does in the game.
/// </summary>
public sealed class IndexedRoom
{
    public int Width { get; init; }
    public int Height { get; init; }
    public IndexedSurface Background { get; init; }
    public IReadOnlyList<IndexedObject> Objects { get; init; } = [];
    public IReadOnlyList<SKImage> ZMasks { get; init; } = [];

    /// <summary>A hi-res mod's background drawn over the room in place of <see cref="Background"/>, or null.</summary>
    public SKImage HiResBackground { get; init; }

    /// <summary>The colours the background was made in (256 RGB triples; the room's palette 0): what a hi-res background's tint starts from.</summary>
    public byte[] Palette { get; init; }

    /// <summary>
    /// The colours a background made of two screens in two palettes was made in from <see cref="SecondPaletteX"/> on (the
    /// banjo duel's right screen, in palette 1: <see cref="RoomDecoders.SecondHalf"/>), or null. Its hi-res picture's right
    /// half is tinted from these, so when script 216 shows it in palette 1 it's drawn as it was made, not recoloured again.
    /// </summary>
    public byte[] SecondPalette { get; init; }

    /// <summary>Where <see cref="SecondPalette"/> starts, in game pixels.</summary>
    public int SecondPaletteX { get; init; } = int.MaxValue;

    private (SKImage Indices, bool[] Used)? _backgroundTint;
    private SKImage _backgroundIndices;

    /// <summary>
    /// Makes the index images <see cref="Paletted"/> draws through (and a hi-res picture's tint indices) now, so the
    /// first colouring, on the game's thread, only has a palette strip to make: call it where the room is built.
    /// </summary>
    public IndexedRoom Prepare()
    {
        if (HiResBackground != null && Background is { } under && Palette != null) _backgroundTint ??= (HiResTint.Indices(under), HiResTint.Used(under));
        else if (Background is { } plain) _backgroundIndices ??= PaletteImages.Indices(plain);
        foreach (var o in Objects)
            if (o.HiRes != null && o.Palette != null) _ = o.Tint.Value;
            else _ = o.Indices.Value;
        return this;
    }

    /// <summary>
    /// The pictures <see cref="Paletted"/> draws (after <see cref="Prepare"/>): the background's, the objects', their tint
    /// indices and the z-plane masks, to send to the GPU before the room is first drawn (<see cref="GpuUploads"/>).
    /// </summary>
    public IEnumerable<SKImage> Pictures()
    {
        if (HiResBackground != null) yield return HiResBackground;
        if (_backgroundTint is { } tint) yield return tint.Indices;
        if (_backgroundIndices != null) yield return _backgroundIndices;
        foreach (var o in Objects)
        {
            if (o.HiRes != null) yield return o.HiRes;
            if (o.Tint.IsValueCreated) yield return o.Tint.Value.Indices;
            if (o.Indices.IsValueCreated) yield return o.Indices.Value;
        }
        foreach (var mask in ZMasks) yield return mask;
    }

    /// <summary>
    /// The room in <paramref name="palette"/>'s colours (256 RGB triples); the z-planes are shared. <paramref name="intensity"/>
    /// is how bright the scripts made each colour (<c>ScreenPalette.Intensity</c>), which hi-res pictures fade by where the
    /// colour is black (<see cref="HiResTint.FadeStrip"/>); null: worked out from the colours.
    /// </summary>
    public RoomScene Colour(byte[] palette, byte[] intensity = null) => Scene(palette, intensity, indexed: false);

    /// <summary>
    /// The room drawn in <paramref name="palette"/>'s colours (256 RGB triples) as it's drawn, from index images
    /// made once (<see cref="PaletteImages"/>): for colours that change often, a new palette costs a 256×1 strip.
    /// <paramref name="intensity"/> is as for <see cref="Colour"/>.
    /// </summary>
    public RoomScene Paletted(byte[] palette, byte[] intensity = null, short[] light = null) => Scene(palette, intensity, indexed: true, light);

    private RoomScene Scene(byte[] palette, byte[] intensity, bool indexed, short[] light = null)
    {
        ArgumentNullException.ThrowIfNull(palette);
        var fade = HiResTint.FadeStrip(Palette, palette, intensity);
        SKImage background = null;
        HiResImage hiRes = null;
        SKImage screen = null;
        if (HiResBackground != null && Background is { } under && Palette != null)
        {
            _backgroundTint ??= (HiResTint.Indices(under), HiResTint.Used(under));
            var backgroundFade = SecondPalette == null || intensity != null ? fade : HiResTint.FadeStrip(Palette, palette, null, SecondPalette);
            hiRes = HiRes(HiResBackground, 0, 0, under.Width, under.Height, _backgroundTint.Value, Palette, palette, intensity, backgroundFade, ref screen,
                second: SecondPalette, split: SecondPaletteX);
        }
        else if (Background is { } plain && indexed)
            background = _backgroundIndices ??= PaletteImages.Indices(plain);
        else if (Background is { } bg)
            background = SkiaImages.Of(ScummImageUtils.CreateImage(bg.Pixels, bg.Width, bg.Height, bg.Pitch, palette));
        var objects = new List<SceneObject>(Objects.Count);
        foreach (var o in Objects)
        {
            if (o.HiRes != null && o.Palette != null)
            {
                var tint = o.Tint.Value;
                objects.Add(new SceneObject(o.Object, null, o.X, o.Y,
                    HiRes(o.HiRes, o.X, o.Y, o.HiRes.Width / (float)o.Scale, o.HiRes.Height / (float)o.Scale, tint, o.Palette, palette, intensity, fade, ref screen, o.Transparent))
                { Indices = o.Indices });
                continue;
            }
            if (indexed)
            {
                if (o.Indices.Value is { } indices) objects.Add(new SceneObject(o.Object, indices, o.X, o.Y));
                continue;
            }
            var rgba = ScummImageUtils.CreateImage(o.Surface.Pixels, o.Surface.Width, o.Surface.Height, o.Surface.Pitch, palette, o.Transparent);
            if (rgba != null) objects.Add(new SceneObject(o.Object, SkiaImages.Of(rgba), o.X, o.Y));
        }
        return new RoomScene { Width = Width, Height = Height, Background = background, HiResBackground = hiRes, BackgroundIndices = _backgroundTint?.Indices,
            Objects = objects, ZMasks = ZMasks,
            Palette = indexed ? PaletteImages.Strip(palette) : null, Fade = fade, Light = light };
    }

    /// <summary>
    /// A hi-res picture placed in the room, tinted when the screen shows its indices in other colours than its base ones or
    /// the scripts dimmed them (<paramref name="intensity"/>); <paramref name="roomFade"/> is the room's fade strip, for a
    /// picture made in the room's colours. A picture made in <paramref name="second"/>'s colours from game pixel x
    /// <paramref name="split"/> on is tinted from those there.
    /// </summary>
    private HiResImage HiRes(SKImage image, float x, float y, float width, float height, (SKImage Indices, bool[] Used) tint,
        byte[] basePalette, byte[] screenPalette, byte[] intensity, SKImage roomFade, ref SKImage screen, int transparent = -1,
        byte[] second = null, int split = int.MaxValue)
    {
        SKShader tinted = null, mipmapped = null;
        if (HiResTint.Differs(tint.Used, basePalette, screenPalette) || second != null && HiResTint.Differs(tint.Used, second, screenPalette)
            || HiResTint.Dimmed(tint.Used, intensity))
        {
            screen ??= HiResTint.Strip(screenPalette);
            var basis = HiResTint.Strip(basePalette, second);
            var fade = intensity != null || ReferenceEquals(basePalette, Palette) ? roomFade : HiResTint.FadeStrip(basePalette, screenPalette);
            tinted = HiResTint.Create(image, x, y, width, height, tint.Indices, basis, screen, fade, transparent: transparent, split: split);
            mipmapped = HiResTint.Create(image, x, y, width, height, tint.Indices, basis, screen, fade, mipmapped: true, transparent: transparent, split: split);
        }
        return new HiResImage(image, x, y, width, height, tinted, mipmapped);
    }
}
