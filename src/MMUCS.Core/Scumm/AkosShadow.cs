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

    /// <summary>The tables the frame's shadow layer (<see cref="Image"/>) shades with, a bit for each (bit N: table N).</summary>
    public int Tables { get; private set; }

    private byte[] _layer, _light;
    private int _width, _height;
    private bool _any, _anyLight;
    // The pixels each layer's shading reaches: left, top, right, bottom (exclusive), empty while none.
    private (int L, int T, int R, int B) _layerArea, _lightArea;

    /// <summary>
    /// The layers are rented from the shared pool rather than made (a renderer that copies them out with <see cref="Cropped"/>
    /// gives them back with <see cref="Release"/>, after which <see cref="Image"/> and <see cref="Light"/> mustn't be used).
    /// </summary>
    public bool Pooled { get; init; }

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

    internal void Reset() => (_any, _anyLight, Tables) = (false, false, 0);

    internal void Start(int width, int height)
    {
        // The layers made when a pixel first goes in them: most frames shade little or nothing, and two frame-sized arrays
        // made for every frame rendered were most of what a settled room's animation allocated.
        Release();
        (_width, _height, _any, _anyLight, Tables) = (width, height, false, false, 0);
        _layerArea = _lightArea = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
    }

    /// <summary>A layer for this frame, see-through: made, or rented (<see cref="Pooled"/>) and cleared.</summary>
    private byte[] NewLayer()
    {
        int n = _width * _height * 4;
        if (!Pooled) return new byte[n];
        var layer = System.Buffers.ArrayPool<byte>.Shared.Rent(n);
        Array.Clear(layer, 0, n);
        return layer;
    }

    /// <summary>Gives the rented layers back (<see cref="Pooled"/>); without, lets them go.</summary>
    public void Release()
    {
        if (Pooled)
        {
            if (_layer != null) System.Buffers.ArrayPool<byte>.Shared.Return(_layer);
            if (_light != null) System.Buffers.ArrayPool<byte>.Shared.Return(_light);
        }
        _layer = _light = null;
        _any = _anyLight = false;
    }

    /// <summary>
    /// The last frame's shadow layer (<paramref name="light"/>: its light layer) cut to the pixels its shading reaches, and
    /// where they are in the frame; null when it has none. A shadow is the shape under an actor, a small part of its frame.
    /// </summary>
    public RgbaImage Cropped(bool light, out (int X, int Y, int Width, int Height) area)
    {
        var (layer, any, (l, t, r, b)) = light ? (_light, _anyLight, _lightArea) : (_layer, _any, _layerArea);
        area = default;
        if (!any || layer == null || r <= l || b <= t) return null;
        int w = r - l, h = b - t;
        var cropped = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(layer, ((t + y) * _width + l) * 4, cropped, y * w * 4, w * 4);
        area = (l, t, w, h);
        return new RgbaImage(w, h, cropped);
    }

    /// <summary>Widens <paramref name="area"/> to the pixel at byte offset <paramref name="o"/>.</summary>
    private void Reach(ref (int L, int T, int R, int B) area, int o)
    {
        int pixel = o >> 2, y = pixel / _width, x = pixel - y * _width;
        if (x < area.L) area.L = x;
        if (x >= area.R) area.R = x + 1;
        if (y < area.T) area.T = y;
        if (y >= area.B) area.B = y + 1;
    }

    /// <summary>Shadow table <paramref name="table"/> shades pixel offset <paramref name="o"/>; over a shaded one it shades it again.</summary>
    internal void Shade(int o, int table)
    {
        int f = table * 3;
        if (Gains is { } gains && (gains[f] | gains[f + 1] | gains[f + 2]) != 0)
        {
            // A table that brightens: over light, the two scales multiply (1 − (1 − a)(1 − b) in dodge amounts).
            _light ??= NewLayer();
            Reach(ref _lightArea, o);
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
            if (r != 255 || g != 255 || b != 255) { Multiply(o, r, g, b); Tables |= 1 << table; }
            return;
        }
        Multiply(o, Factors[f], Factors[f + 1], Factors[f + 2]);
        Tables |= 1 << table;
    }

    private void Multiply(int o, byte r, byte g, byte b)
    {
        _layer ??= NewLayer();
        Reach(ref _layerArea, o);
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
        _layerArea = Mirrored(_layerArea);
        _lightArea = Mirrored(_lightArea);
    }

    private (int L, int T, int R, int B) Mirrored((int L, int T, int R, int B) a) => a.R <= a.L ? a : (_width - a.R, a.T, _width - a.L, a.B);

    private void Mirror(byte[] layer)
    {
        if (layer == null) return;
        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(layer.AsSpan());
        for (int y = 0; y < _height; y++) pixels.Slice(y * _width, _width).Reverse(); // a rented layer is longer: its frame's rows only
    }
}
