using System;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;

/// <summary>
/// How an actor's shadow pixels (costume colours 1–7) draw, as the v8 engine does them (ScummVM akos.cpp
/// codec 1). In shadow mode 3, colour N turns the screen pixel under it into its colour in shadow table N;
/// the tables scale colours by an R,G,B factor, so the frame's shadow pixels come out as a layer of those
/// factors, <see cref="Image"/>, for the host to multiply onto what's under the actor. A table that
/// brightens (a scale over 256, <see cref="Gains"/>) goes in <see cref="Light"/> instead, for the host to
/// colour-dodge on: room 20's spotlight beams are light, not shadow. In the other modes they are ordinary colours.
/// </summary>
public sealed class AkosShadow
{
    /// <summary>The actor's shadow mode (ScummVM <c>_shadowMode</c>).</summary>
    public int Mode { get; }

    /// <summary>Each shadow table's factors, 8 RGB triples of 0–255 (255: as it was).</summary>
    public byte[] Factors { get; }

    /// <summary>
    /// Each shadow table's brightening, 8 RGB triples: the colour-dodge amount that multiplies a colour by the
    /// table's scale over 256 (0: it doesn't brighten, and <see cref="Factors"/> say what it does).
    /// </summary>
    public byte[] Gains { get; }

    private byte[] _layer, _light;
    private int _width, _height;
    private bool _any, _anyLight;

    public AkosShadow(int mode, byte[] factors, byte[] gains = null)
    {
        Mode = mode;
        Factors = factors ?? throw new ArgumentNullException(nameof(factors));
        if (factors.Length < 8 * 3) throw new ArgumentException("8 RGB factors needed", nameof(factors));
        if (gains != null && gains.Length < 8 * 3) throw new ArgumentException("8 RGB gains needed", nameof(gains));
        Gains = gains;
    }

    /// <summary>The last frame's shadow layer (opaque where it shades, in the factors), or null when it has none.</summary>
    public RgbaImage Image => _any ? new RgbaImage(_width, _height, _layer) : null;

    /// <summary>
    /// The last frame's light layer (opaque where a brightening table shades, in its colour-dodge amounts), or
    /// null when it has none.
    /// </summary>
    public RgbaImage Light => _anyLight ? new RgbaImage(_width, _height, _light) : null;

    internal void Reset() => _any = _anyLight = false;

    internal void Start(int width, int height)
    {
        // The layers made when a pixel first goes in them: most frames shade little or nothing, and two frame-sized arrays
        // made for every frame rendered were most of what a settled room's animation allocated.
        (_width, _height, _any, _anyLight) = (width, height, false, false);
        _layer = _light = null;
    }

    /// <summary>Shadow table <paramref name="table"/> shades pixel offset <paramref name="o"/>; over a shaded one it shades it again.</summary>
    internal void Shade(int o, int table)
    {
        int f = table * 3;
        if (Gains is { } gains && (gains[f] | gains[f + 1] | gains[f + 2]) != 0)
        {
            // A table that brightens: over light, the two scales multiply (1 − (1 − a)(1 − b) in dodge amounts).
            _light ??= new byte[_width * _height * 4];
            if (_light[o + 3] == 0)
            {
                _light[o] = gains[f];
                _light[o + 1] = gains[f + 1];
                _light[o + 2] = gains[f + 2];
                _light[o + 3] = 255;
            }
            else
                for (int k = 0; k < 3; k++) _light[o + k] = (byte)(255 - (255 - _light[o + k]) * (255 - gains[f + k]) / 255);
            _anyLight = true;
            // Its other channels may darken: the verb coin's tables 2–4 brighten red and green and take the blue
            // out, so the coin is gold over any colour; those go in the shadow layer as a darkening table's do.
            byte r = gains[f] != 0 ? (byte)255 : Factors[f], g = gains[f + 1] != 0 ? (byte)255 : Factors[f + 1],
                b = gains[f + 2] != 0 ? (byte)255 : Factors[f + 2];
            if (r != 255 || g != 255 || b != 255) Multiply(o, r, g, b);
            return;
        }
        Multiply(o, Factors[f], Factors[f + 1], Factors[f + 2]);
    }

    private void Multiply(int o, byte r, byte g, byte b)
    {
        _layer ??= new byte[_width * _height * 4];
        if (_layer[o + 3] == 0)
        {
            _layer[o] = r;
            _layer[o + 1] = g;
            _layer[o + 2] = b;
            _layer[o + 3] = 255;
        }
        else
        {
            _layer[o] = (byte)(_layer[o] * r / 255);
            _layer[o + 1] = (byte)(_layer[o + 1] * g / 255);
            _layer[o + 2] = (byte)(_layer[o + 2] * b / 255);
        }
        _any = true;
    }

    /// <summary>An opaque pixel drawn over offset <paramref name="o"/> covers its shade and its light.</summary>
    internal void Clear(int o)
    {
        if (_layer != null && _layer[o + 3] != 0) _layer[o] = _layer[o + 1] = _layer[o + 2] = _layer[o + 3] = 0;
        if (_light != null && _light[o + 3] != 0) _light[o] = _light[o + 1] = _light[o + 2] = _light[o + 3] = 0;
    }

    internal void Mirror()
    {
        Mirror(_layer);
        Mirror(_light);
    }

    private void Mirror(byte[] layer)
    {
        if (layer == null) return;
        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(layer.AsSpan());
        for (int y = 0; y < _height; y++) pixels.Slice(y * _width, _width).Reverse();
    }
}
