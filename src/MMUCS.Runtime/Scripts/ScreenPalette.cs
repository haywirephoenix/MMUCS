using System;

namespace MMUCS.Runtime.Scripts;

/// <summary>
/// The colours on the screen, as ScummVM's v8 engine keeps them (palette.cpp): everything is drawn in
/// palette indices, so the room, its objects, the actors and the texts all show <see cref="Current"/>.
/// Entering a room sets it from the room's first palette; the room instructions then change it.
/// <see cref="Base"/> is ScummVM's <c>_darkenPalette</c>, what <c>palette-intensity</c> and
/// <c>palette-saturation</c> scale from: it follows the room's palette and single colours the scripts set,
/// not the scaled ones, so a fade from black comes back to the room's own colours. The shadow tables
/// (<c>build-palette-shadow</c>) say which colour a shadow pixel turns each colour into.
/// <see cref="Version"/> changes whenever a colour does, so a host knows when to colour its pictures again.
/// </summary>
public sealed class ScreenPalette
{
    public const int Colours = 256, ShadowSlots = 8;

    /// <summary>The first colour <see cref="Nearest"/> picks in v8 (0–23 are the game's fixed colours).</summary>
    public const int FirstFreeColour = 24;

    private byte[] _target;
    private int[] _between;
    private int _transformStart, _transformEnd, _transformLeft;

    /// <summary>The colours shown, 256 RGB triples.</summary>
    public byte[] Current { get; } = new byte[Colours * 3];

    /// <summary>The colours the intensity and saturation instructions scale (ScummVM <c>_darkenPalette</c>).</summary>
    public byte[] Base { get; } = new byte[Colours * 3];

    /// <summary>
    /// How bright each colour is shown against its <see cref="Base"/>, an RGB triple of 0–255 for each (255: as it is):
    /// the last <c>palette-intensity</c> (or <c>palette-saturation</c>'s lightness) over it, until the colour is set again.
    /// Unlike <see cref="Current"/> ÷ <see cref="Base"/> it's known for a black colour too, so a host tinting pictures
    /// made in the room's colours (a hi-res mod's) knows a black colour faded out with the rest.
    /// </summary>
    public byte[] Intensity { get; } = Filled(Colours * 3, 255);

    /// <summary>
    /// The room's light on each colour, an RGB triple for each (255: none, above it brighter): the last <c>palette-intensity</c>
    /// (or <c>palette-saturation</c>'s lightness) over it when that took in <see cref="LightRange"/> colours or more, not clamped.
    /// One over fewer (Bill's glow, slot 224 alone, in room 21) is a colour's own effect, not light: 255 here, as is a colour
    /// set since; unless the colours beside it are lit the same way and make a run that long with it (room 9's lamp, lit in
    /// pieces). A host can light a picture made in the room's colours evenly by this (a hi-res actor partly in a lit range,
    /// Lafoot at night in room 78) and keep the effects colour by colour.
    /// </summary>
    public short[] Light => _light ??= FilledShort(Colours * 3, 255); // made again for a save from before it

    private short[] _light;

    /// <summary>The fewest colours a <c>palette-intensity</c> lights for it to count as light (<see cref="Light"/>), not one colour's effect.</summary>
    public const int LightRange = 8;

    /// <summary>The shadow tables, 256 colours each (ScummVM <c>_shadowPalette</c>).</summary>
    public byte[] Shadows { get; } = new byte[ShadowSlots * Colours];

    /// <summary>
    /// What each shadow table scales a colour by, an RGB triple of 0–255 for each (255: as it was), so a
    /// host drawing in RGB can shade as the tables do. A table never built maps every colour to 0, so 0.
    /// </summary>
    public byte[] ShadowFactors { get; } = new byte[ShadowSlots * 3];

    /// <summary>
    /// How much each shadow table brightens instead, for a scale over 256 (room 20's spotlights: 550, about
    /// ×2.15), an RGB triple for each: the colour-dodge amount 255 − 255·256/scale that multiplies a colour by
    /// scale/256 (clamped to white), as <see cref="MMUCS.Core.Scumm.AkosShadow"/> takes it; 0 where the table doesn't brighten
    /// (its <see cref="ShadowFactors"/> are then what it does).
    /// </summary>
    public byte[] ShadowGains { get; } = new byte[ShadowSlots * 3];

    /// <summary>
    /// The colours each shadow table changes, a first and last for each (0, 255: all): a table leaves the others as
    /// they are, so a shadow pixel over one of them doesn't shade it. Room 71's table 2 (231–255, the actors' colours)
    /// darkens Guybrush outside the lantern's light through a big blob, and leaves the wall under the blob alone.
    /// </summary>
    public byte[] ShadowRanges => _shadowRanges ??= RangesOf(Shadows); // found from the tables for a save from before it

    private byte[] _shadowRanges;

    /// <summary>Goes up each time a colour changes.</summary>
    public int Version { get; private set; }

    /// <summary>Whether a <c>palette-transform</c> is still on its way.</summary>
    public bool IsTransforming => _transformLeft > 0;

    /// <summary>The colour of index <paramref name="i"/>.</summary>
    public (byte R, byte G, byte B) this[int i] => (Current[i * 3], Current[i * 3 + 1], Current[i * 3 + 2]);

    /// <summary>A copy of the colours shown.</summary>
    public byte[] Snapshot() => (byte[])Current.Clone();

    /// <summary>A new palette (ScummVM <c>setPaletteFromPtr</c>): the colours given, the rest left; the base follows.</summary>
    public void Set(ReadOnlySpan<byte> rgb)
    {
        int n = Math.Min(rgb.Length / 3, Colours) * 3;
        bool changed = !rgb[..n].SequenceEqual(Current.AsSpan(0, n));
        rgb[..n].CopyTo(Current);
        Current.AsSpan().CopyTo(Base);
        if (Intensity.AsSpan().ContainsAnyExcept((byte)255) || Light.AsSpan().ContainsAnyExcept((short)255)) changed = true;
        Intensity.AsSpan().Fill(255);
        Light.AsSpan().Fill(255);
        _transformLeft = 0;
        if (changed) Version++;
    }

    /// <summary><c>room palette N is rgb R,G,B</c> (ScummVM <c>setPalColor</c>): the colour and, in v8, its base.</summary>
    public void SetColour(int index, int r, int g, int b)
    {
        if (index is < 0 or >= Colours) throw new ScriptException($"palette colour {index} out of range");
        int o = index * 3;
        Base[o] = (byte)r;
        Base[o + 1] = (byte)g;
        Base[o + 2] = (byte)b;
        SetIntensity(o, 255, 255, 255);
        Write(o, (byte)r, (byte)g, (byte)b);
    }

    /// <summary>
    /// <c>palette-intensity R,G,B slots A to B</c> (ScummVM <c>darkenPalette</c>): each colour in the range is
    /// its base scaled by R/255, G/255 and B/255, at most 255, so 255 is the room's own colour and 0 black.
    /// </summary>
    public void Darken(int redScale, int greenScale, int blueScale, int start, int end)
    {
        if (start > end) return;
        Check(start, end, "palette-intensity");
        bool light = end - start + 1 >= LightRange;
        for (int i = start; i <= end; i++)
        {
            int o = i * 3;
            SetIntensity(o, redScale, greenScale, blueScale, light);
            Write(o, Scale(Base[o], redScale), Scale(Base[o + 1], greenScale), Scale(Base[o + 2], blueScale));
        }
        if (!light) JoinLight(start, end, redScale, greenScale, blueScale);

        static byte Scale(byte c, int scale) => (byte)Math.Clamp(c * scale / 0xFF, 0, 255);
    }

    /// <summary>
    /// A <c>palette-intensity</c> over fewer than <see cref="LightRange"/> colours, <paramref name="start"/> to
    /// <paramref name="end"/> at <paramref name="r"/>,<paramref name="g"/>,<paramref name="b"/>, that the colours either side
    /// of it share (the same proportions, <see cref="LitAlike"/>) is part of their light: when the run reaches
    /// <see cref="LightRange"/> colours, each of them takes its intensity as its <see cref="Light"/>. Room 9 lights its lamp's
    /// colours in pieces (197–199, 200 a little brighter, 201–207, from global 130; 197–207 then 200 from its local 2014), and
    /// 200, Wally's skin, isn't an effect of its own: kept as one, his hi-res art was lit apart from the rest of him in blotches.
    /// Bill's glow (slot 224, blue alone, in room 21) has other proportions from the colours beside it and stays an effect.
    /// </summary>
    private void JoinLight(int start, int end, int r, int g, int b)
    {
        int first = start, last = end;
        while (first > 0 && LitAlike(first - 1, r, g, b)) first--;
        while (last < Colours - 1 && LitAlike(last + 1, r, g, b)) last++;
        if (last - first + 1 < LightRange) return;
        var lit = Light;
        for (int i = first; i <= last; i++)
        {
            int o = i * 3;
            bool own = i >= start && i <= end;
            // A neighbour lit as light keeps it; one marked an effect takes its intensity (not clamped only for this run's own).
            if (!own && (lit[o] != 255 || lit[o + 1] != 255 || lit[o + 2] != 255)) continue;
            short lr = (short)Math.Clamp(own ? r : Intensity[o], 0, 4095), lg = (short)Math.Clamp(own ? g : Intensity[o + 1], 0, 4095),
                lb = (short)Math.Clamp(own ? b : Intensity[o + 2], 0, 4095);
            if (lit[o] == lr && lit[o + 1] == lg && lit[o + 2] == lb) continue;
            (lit[o], lit[o + 1], lit[o + 2]) = (lr, lg, lb);
            Changed();
        }
    }

    /// <summary>
    /// Whether colour <paramref name="i"/>'s <see cref="Intensity"/> is <paramref name="r"/>,<paramref name="g"/>,<paramref name="b"/>
    /// (clamped) in the same proportions, within a few steps: a colour the scripts lit (not left at 255, nor black) the same way,
    /// brighter or dimmer.
    /// </summary>
    private bool LitAlike(int i, int r, int g, int b)
    {
        int o = i * 3;
        int ir = Intensity[o], ig = Intensity[o + 1], ib = Intensity[o + 2];
        if (ir == 255 && ig == 255 && ib == 255) return false; // never lit, or lit full: says nothing
        (r, g, b) = (Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
        int own = ir + ig + ib, theirs = r + g + b;
        if (own == 0 || theirs == 0) return false;
        double k = own / (double)theirs;
        return Close(ir, r * k) && Close(ig, g * k) && Close(ib, b * k);

        static bool Close(int a, double b) => Math.Abs(a - b) <= Math.Max(3, a * 0.04);
    }

    /// <summary>
    /// <c>palette-saturation H,S,L slots A to B</c> (ScummVM <c>desaturatePalette</c>): each colour in the range is
    /// its base with hue, saturation and lightness scaled by H/255, S/255 and L/255 (in the engine's integer HLS).
    /// </summary>
    public void Desaturate(int hueScale, int satScale, int lightScale, int start, int end)
    {
        if (start > end) return;
        Check(start, end, "palette-saturation");
        bool light = end - start + 1 >= LightRange;
        for (int j = start; j <= end; j++)
        {
            int o = j * 3;
            int r = Base[o], g = Base[o + 1], b = Base[o + 2];
            int min = Math.Min(r, Math.Min(g, b)), max = Math.Max(r, Math.Max(g, b));
            int diff = max - min, sum = max + min;
            if (diff != 0)
            {
                int s = sum <= 255 ? 255 * diff / sum : 255 * diff / (255 * 2 - sum);
                int h = r == max ? 60 * (g - b) / diff : g == max ? 120 + 60 * (b - r) / diff : 240 + 60 * (r - g) / diff;
                if (h < 0) h += 360;
                h = h * hueScale / 255;
                s = s * satScale / 255;
                int l = sum * lightScale / 255;
                int m2 = l <= 255 ? l * (255 + s) / (255 * 2) : l * (255 - s) / (255 * 2) + s;
                int m1 = l - m2;
                r = Hls(m1, m2, h + 120);
                g = Hls(m1, m2, h);
                b = Hls(m1, m2, h - 120);
            }
            else r = g = b = r * lightScale / 255;
            SetIntensity(o, lightScale, lightScale, lightScale, light);
            Write(o, (byte)r, (byte)g, (byte)b); // the engine stores a byte: larger values wrap
        }

        static int Hls(int n1, int n2, int hue)
        {
            if (hue > 360) hue -= 360;
            else if (hue < 0) hue += 360;
            if (hue < 60) return n1 + (n2 - n1) * hue / 60;
            if (hue < 180) return n2;
            if (hue < 240) return n1 + (n2 - n1) * (240 - hue) / 60;
            return n1;
        }
    }

    /// <summary>
    /// <c>palette-transform N slots A to B time T</c> (ScummVM v6+ <c>palManipulateInit</c>): colours A up to (not
    /// including) B move to <paramref name="target"/>'s (a room palette) over T frames, a step each <see cref="Step"/>.
    /// </summary>
    public void StartTransform(ReadOnlySpan<byte> target, int start, int end, int time)
    {
        Check(start, Math.Max(start, end - 1), "palette-transform");
        _target ??= new byte[Colours * 3];
        _between ??= new int[Colours * 3];
        for (int i = start * 3; i < end * 3 && i < target.Length; i++)
        {
            _target[i] = target[i];
            _between[i] = Current[i] << 8;
        }
        (_transformStart, _transformEnd, _transformLeft) = (start, end, time);
    }

    /// <summary>A frame of the transform under way, if any (ScummVM <c>palManipulate</c>, once a frame after drawing).</summary>
    public void Step()
    {
        if (_transformLeft <= 0) return;
        for (int i = _transformStart * 3; i < _transformEnd * 3; i++)
        {
            _between[i] += ((_target[i] << 8) - _between[i]) / _transformLeft;
            if (Current[i] != (byte)(_between[i] >> 8))
            {
                Current[i] = (byte)(_between[i] >> 8);
                Changed();
            }
        }
        _transformLeft--;
    }

    /// <summary>
    /// <c>build-palette-shadow N, R,G,B, A, B</c> (ScummVM <c>setShadowPalette</c>): shadow table N maps every
    /// colour to itself, but colours A to B to the colour nearest theirs scaled by R/256, G/256 and B/256.
    /// </summary>
    public void SetShadow(int slot, int redScale, int greenScale, int blueScale, int start, int end)
    {
        if (slot is < 0 or >= ShadowSlots) throw new ScriptException($"shadow palette {slot} out of range");
        if (start is < 0 or > 255 || end is < 0 or > 255 || end < start) throw new ScriptException($"shadow palette range {start} to {end}");
        var table = Shadows.AsSpan(slot * Colours, Colours);
        for (int i = 0; i < Colours; i++) table[i] = (byte)i;
        ShadowFactors[slot * 3] = (byte)Math.Clamp(redScale * 255 / 256, 0, 255);
        ShadowFactors[slot * 3 + 1] = (byte)Math.Clamp(greenScale * 255 / 256, 0, 255);
        ShadowFactors[slot * 3 + 2] = (byte)Math.Clamp(blueScale * 255 / 256, 0, 255);
        ShadowGains[slot * 3] = Gain(redScale);
        ShadowGains[slot * 3 + 1] = Gain(greenScale);
        ShadowGains[slot * 3 + 2] = Gain(blueScale);
        ShadowRanges[slot * 2] = (byte)start;
        ShadowRanges[slot * 2 + 1] = (byte)end;
        for (int i = start; i <= end; i++)
            table[i] = (byte)Nearest(Current[i * 3] * redScale >> 8, Current[i * 3 + 1] * greenScale >> 8, Current[i * 3 + 2] * blueScale >> 8);
    }

    /// <summary>
    /// Every shadow table maps every colour to black (ScummVM v7+ <c>startScene</c>'s memset): a room's tables don't
    /// outlive it. Room 58's firefly glow (tables 2–4) would otherwise brighten the verb coin's dark pixels, which use
    /// the same tables, in every room after it.
    /// </summary>
    public void ClearShadows()
    {
        Array.Clear(Shadows);
        Array.Clear(ShadowFactors);
        Array.Clear(ShadowGains);
        _shadowRanges = null; // every colour to black: all of them changed
    }

    /// <summary>Each table's first and last colour it changes (not mapped to itself), or 0, 255 for a table that changes none.</summary>
    private static byte[] RangesOf(byte[] shadows)
    {
        var ranges = new byte[ShadowSlots * 2];
        for (int slot = 0; slot < ShadowSlots; slot++)
        {
            var table = shadows.AsSpan(slot * Colours, Colours);
            int first = 0, last = Colours - 1;
            while (first < Colours && table[first] == first) first++;
            while (last > first && table[last] == last) last--;
            // A cleared table maps 0 to itself (black), and one that changes nothing is as good as all.
            if (first <= 1 || first == Colours) (first, last) = (0, Colours - 1);
            ranges[slot * 2] = (byte)first;
            ranges[slot * 2 + 1] = (byte)last;
        }
        return ranges;
    }

    /// <summary>A scale's colour-dodge amount (<see cref="ShadowGains"/>): 0 up to 256, as it doesn't brighten.</summary>
    private static byte Gain(int scale) => scale <= 256 ? (byte)0 : (byte)Math.Clamp(255 - 255 * 256 / scale, 0, 255);

    /// <summary>
    /// The colour nearest R,G,B among 24–254 (ScummVM <c>remapPaletteColor</c>, v8): an exact match (to 6 bits)
    /// at once, else the least weighted distance. With a <paramref name="threshold"/>, a match further than it
    /// takes a free colour (a white one from 254 down to 49) and sets it.
    /// </summary>
    public int Nearest(int r, int g, int b, int threshold = -1)
    {
        r = Math.Min(r, 255) & ~3;
        g = Math.Min(g, 255) & ~3;
        b = Math.Min(b, 255) & ~3;
        long best = long.MaxValue;
        int bestItem = 0;
        for (int i = FirstFreeColour; i < 255; i++)
        {
            int ar = Current[i * 3] & ~3, ag = Current[i * 3 + 1] & ~3, ab = Current[i * 3 + 2] & ~3;
            if (ar == r && ag == g && ab == b) return i;
            long sum = Weight(ar - r, ag - g, ab - b);
            if (sum < best) (best, bestItem) = (sum, i);
        }
        if (threshold != -1 && best > Weight(threshold, threshold, threshold))
            for (int i = 254; i > 48; i--)
                if (Current[i * 3] >= 252 && Current[i * 3 + 1] >= 252 && Current[i * 3 + 2] >= 252)
                {
                    SetColour(i, r, g, b);
                    return i;
                }
        return bestItem;

        static long Weight(int dr, int dg, int db) => 3L * dr * dr + 6L * dg * dg + 2L * db * db;
    }

    private void Write(int o, byte r, byte g, byte b)
    {
        if (Current[o] == r && Current[o + 1] == g && Current[o + 2] == b) return;
        Current[o] = r;
        Current[o + 1] = g;
        Current[o + 2] = b;
        Changed();
    }

    private void Changed() => Version++;

    /// <summary>
    /// Sets colour <paramref name="o"/> ÷ 3's <see cref="Intensity"/> (each clamped to 0–255) and its <see cref="Light"/> (the
    /// same, not clamped, when <paramref name="light"/>, else none), a change when either's another.
    /// </summary>
    private void SetIntensity(int o, int r, int g, int b, bool light = false)
    {
        byte br = (byte)Math.Clamp(r, 0, 255), bg = (byte)Math.Clamp(g, 0, 255), bb = (byte)Math.Clamp(b, 0, 255);
        var lit = Light;
        short lr = light ? (short)Math.Clamp(r, 0, 4095) : (short)255, lg = light ? (short)Math.Clamp(g, 0, 4095) : (short)255, lb = light ? (short)Math.Clamp(b, 0, 4095) : (short)255;
        if (Intensity[o] == br && Intensity[o + 1] == bg && Intensity[o + 2] == bb && lit[o] == lr && lit[o + 1] == lg && lit[o + 2] == lb) return;
        Intensity[o] = br;
        Intensity[o + 1] = bg;
        Intensity[o + 2] = bb;
        (lit[o], lit[o + 1], lit[o + 2]) = (lr, lg, lb);
        Changed();
    }

    private static short[] FilledShort(int length, short value)
    {
        var values = new short[length];
        Array.Fill(values, value);
        return values;
    }

    private static byte[] Filled(int length, byte value)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, value);
        return bytes;
    }

    private static void Check(int start, int end, string what)
    {
        if (start is < 0 or >= Colours || end is < 0 or >= Colours) throw new ScriptException($"{what} slots {start} to {end} out of range");
    }
}
