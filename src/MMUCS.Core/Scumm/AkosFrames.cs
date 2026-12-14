using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;

/// <summary>One limb (layer) of a chore: the AKSQ range its sequence plays through.</summary>
public readonly record struct AkosLimb(int Index, int Code, int Start, int Length)
{
    public int End => Start + Length;
}

/// <summary>A cel placed relative to the actor's origin (top-left corner, unflipped).</summary>
public readonly record struct AkosPlacedCel(int Cel, int X, int Y, int Width, int Height);

/// <summary>A composed costume frame: the cels of every limb at one point in their sequences.</summary>
public sealed class AkosFrame
{
    public List<AkosPlacedCel> Cels { get; } = [];
    public bool IsEmpty => Cels.Count == 0;

    /// <summary>Bounds relative to the actor origin.</summary>
    public (int Left, int Top, int Right, int Bottom) Bounds
    {
        get
        {
            if (Cels.Count == 0) return default;
            int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
            foreach (var c in Cels)
            {
                l = Math.Min(l, c.X); t = Math.Min(t, c.Y);
                r = Math.Max(r, c.X + c.Width); b = Math.Max(b, c.Y + c.Height);
            }
            return (l, t, r, b);
        }
    }
}

/// <summary>
/// AKOS chores as the engine plays them (ScummVM akos.cpp): an animation index picks an AKCH entry,
/// which lists the limbs it drives (a 16-bit mask, MSB = limb 0) and an AKSQ range per limb. Each
/// step of a limb's sequence draws one cel, several cels at explicit offsets (DrawMany, used for
/// almost every COMI frame), nothing (EmptyCel), or is a control op. A frame is every limb's
/// current step drawn together.
/// </summary>
public static class AkosFrames
{
    public const int InitFrame = 1, StandFrame = 3;

    private const int OpEmptyCel = 0xC001, OpDrawMany = 0xC020, OpDrawCondA = 0xC021, OpDrawCondB = 0xC022, OpDrawMany2 = 0xC025;

    /// <summary>
    /// The chore of an animation in one of the costume's directions: anim × 4 + dir for four-direction
    /// costumes (0 W, 1 E, 2 S, 3 N), anim × 8 + dir for eight-direction ones (0 N, then clockwise),
    /// as the engine indexes them (ScummVM akosDecodeData).
    /// </summary>
    public static int ChoreIndex(AkosData d, int anim, int dir)
    {
        return anim * d.DirectionCount + dir;
    }

    /// <summary>The costume direction for a facing in degrees (0 north, 90 east, 180 south).</summary>
    public static int DirectionOf(AkosData d, int degrees)
    {
        degrees = ((degrees % 360) + 360) % 360;
        if (d.DirectionCount == 8)
        {
            // ScummVM toSimpleDir: sectors around N, NE, E, SE, S, SW, W, NW.
            ReadOnlySpan<int> bounds = [22, 72, 107, 157, 202, 252, 287, 337];
            for (int i = 1; i < 8; i++)
                if (degrees >= bounds[i - 1] && degrees <= bounds[i]) return i;
            return 0;
        }
        // ScummVM newDirToOldDir.
        if (degrees >= 71 && degrees <= 109) return 1;
        if (degrees >= 109 && degrees <= 251) return 2;
        if (degrees >= 251 && degrees <= 289) return 0;
        return 3;
    }

    /// <summary>
    /// Whether the engine draws the costume mirrored for this facing: ScummVM's AkosRenderer::setFacing
    /// draws "to the right" unless the actor faces west (newDirToOldDir 0), or the costume says it's
    /// never mirrored (AKHD flags bit 0); west-facing frames are the others flipped.
    /// </summary>
    public static bool IsMirrored(AkosData d, int degrees)
    {
        degrees = ((degrees % 360) + 360) % 360;
        return degrees is >= 251 and <= 289 && !d.Header.MirroredCostume;
    }

    /// <summary>Names of the costume's directions, by direction index.</summary>
    public static IReadOnlyList<string> DirectionNames(AkosData d)
    {
        return d.DirectionCount == 8
        ? ["N", "NE", "E", "SE", "S", "SW", "W", "NW"]
        : ["W", "E", "S", "N"];
    }

    public static int ChoreCount(AkosData d)
    {
        return Math.Min(d.Header.ChoreCount, d.ChoreData.Length / 2);
    }

    public static bool HasChore(AkosData d, int chore)
    {
        var ch = d.ChoreData.Span;
        return chore >= 0 && chore < ChoreCount(d) && ch.U16LE(chore * 2) != 0;
    }

    /// <summary>The limbs a chore starts (init/stop/resume entries carry no sequence and are skipped).</summary>
    public static List<AkosLimb> GetLimbs(AkosData d, int chore)
    {
        var list = new List<AkosLimb>();
        var ch = d.ChoreData.Span;
        if (chore < 0 || chore >= ChoreCount(d)) return list;
        int p = ch.U16LE(chore * 2);
        if (p == 0 || p + 2 > ch.Length) return list;

        ushort mask = ch.U16LE(p);
        p += 2;
        for (int limb = 0; mask != 0 && p < ch.Length; limb++, mask <<= 1)
        {
            if ((mask & 0x8000) == 0) continue;
            byte code = ch[p++];
            if (code is 1 or 4 or 5) continue;
            if (p + 4 > ch.Length) break;
            list.Add(new AkosLimb(limb, code, ch.U16LE(p), ch.U16LE(p + 2)));
            p += 4;
        }
        return list;
    }

    /// <summary>
    /// The default chore an actor shows when placed: stand, then init (facing <paramref name="degrees"/>
    /// if it has that direction, else another), then the first that exists.
    /// </summary>
    public static int FindDefaultChore(AkosData d, int degrees = 180)
    {
        int n = d.DirectionCount, facing = DirectionOf(d, degrees);
        foreach (int anim in new[] { StandFrame, InitFrame })
            for (int k = 0; k < n; k++)
            {
                int chore = ChoreIndex(d, anim, (facing + k) % n);
                if (HasChore(d, chore)) return chore;
            }
        for (int i = 0; i < ChoreCount(d); i++)
            if (HasChore(d, i)) return i;
        return -1;
    }

    private static int ReadCode(ReadOnlySpan<byte> seq, int pos)
    {
        return (seq[pos] & 0x80) != 0 && pos + 1 < seq.Length ? (seq[pos] << 8) | seq[pos + 1] : seq[pos];
    }

    private static bool IsDrawStep(int code)
    {
        return (code & 0xC000) != 0xC000 || code is OpEmptyCel or OpDrawMany;
    }

    /// <summary>Byte length of the step at <paramref name="pos"/>, or 0 if unknown.</summary>
    public static int StepLength(ReadOnlySpan<byte> seq, int pos)
    {
        int code = ReadCode(seq, pos);
        if ((code & 0xC000) != 0xC000) return (code & 0x8000) != 0 ? 2 : 1;
        if (code == OpDrawMany)
        {
            if (pos + 2 >= seq.Length) return 0;
            int n = seq[pos + 2], r = pos + 3;
            for (int i = 0; i < n && r + 4 < seq.Length; i++) r += (seq[r + 4] & 0x80) != 0 ? 6 : 5;
            return r - pos;
        }
        return code switch
        {
            0xC001 or 0xC086 or 0xC09F or 0xC0FF => 2,
            0xC015 or 0xC016 or 0xC017 or 0xC018 or 0xC019 or 0xC050 or 0xC060 or 0xC061
                or 0xC080 or 0xC081 or 0xC083 or 0xC08A or 0xC08D or 0xC08E => 3,
            0xC030 or 0xC084 or 0xC089 or 0xC08B or 0xC08C => 4,
            0xC010 or 0xC031 or 0xC040 or 0xC042 or 0xC044 => 5,
            0xC085 or 0xC087 or >= 0xC090 and <= 0xC095 => 6,
            >= 0xC070 and <= 0xC075 or 0xC082 => 7,
            _ => 0,
        };
    }

    /// <summary>AKSQ positions of a limb's frames (draw steps) in order; control ops are skipped.</summary>
    public static List<int> GetFrameSteps(AkosData d, AkosLimb limb)
    {
        var steps = new List<int>();
        var seq = d.Sequence.Span;
        int pos = limb.Start, end = Math.Min(limb.End, seq.Length);
        if (limb.Length == 0) end = seq.Length; // no length: read until the first unknown op / end marker
        while (pos < end && steps.Count < 4096)
        {
            int code = ReadCode(seq, pos);
            if (IsDrawStep(code)) steps.Add(pos);
            int len = StepLength(seq, pos);
            if (len <= 0 || code == 0xC0FF) break;
            if (limb.Length == 0 && code == OpEmptyCel && steps.Count > 0) break;
            pos += len;
        }
        return steps;
    }

    /// <summary>Adds the cels drawn by the step at <paramref name="pos"/>.</summary>
    public static void AddStep(AkosData d, int pos, AkosFrame frame, ref int xmove, ref int ymove)
    {
        var seq = d.Sequence.Span;
        if (pos < 0 || pos >= seq.Length) return;
        int code = ReadCode(seq, pos);
        if (code == OpEmptyCel) return;

        if (code == OpDrawMany)
        {
            int n = seq[pos + 2], r = pos + 3;
            for (int i = 0; i < n && r + 4 < seq.Length; i++)
            {
                int x = (short)seq.U16LE(r), y = (short)seq.U16LE(r + 2);
                int celCode = ReadCode(seq, r + 4);
                r += (seq[r + 4] & 0x80) != 0 ? 6 : 5;
                AddCel(d, celCode & 0xFFF, xmove + x, ymove + y, frame);
            }
            return;
        }

        if ((code & 0xC000) == 0xC000) return; // control op
        int cel = code & 0xFFF;
        if (cel >= d.CelInfos.Length) return;
        var ci = d.CelInfos[cel];
        AddCel(d, cel, xmove + ci.RelX, ymove + ci.RelY, frame);
        xmove += ci.MoveX;
        ymove -= ci.MoveY;
    }

    private static void AddCel(AkosData d, int cel, int x, int y, AkosFrame frame)
    {
        if (cel < 0 || cel >= d.CelInfos.Length) return;
        if (d.ModCels != null && d.ModCels.TryGetValue(cel, out var mod))
        {
            // A mod's cel: its size, its top-left moved by its offset from the game cel's.
            frame.Cels.Add(new AkosPlacedCel(cel, x + mod.OffsetX, y + mod.OffsetY, mod.Surface.Width, mod.Surface.Height));
            return;
        }
        var ci = d.CelInfos[cel];
        if (ci.Width == 0 || ci.Height == 0) return;
        frame.Cels.Add(new AkosPlacedCel(cel, x, y, ci.Width, ci.Height));
    }

    /// <summary>
    /// Cel <paramref name="cel"/> alone, where the first step that draws it places it (looking through
    /// <paramref name="preferChore"/>'s limbs first, then every chore's), or at its own RelX/RelY when no step does.
    /// </summary>
    public static AkosFrame CelInPlace(AkosData d, int cel, int preferChore = -1)
    {
        if (d == null || cel < 0 || cel >= d.CelInfos.Length) return null;
        var chores = Enumerable.Range(0, ChoreCount(d));
        if (preferChore >= 0) chores = chores.Prepend(preferChore);
        foreach (int chore in chores)
            foreach (var limb in GetLimbs(d, chore))
                foreach (int pos in GetFrameSteps(d, limb))
                {
                    var step = new AkosFrame();
                    int xm = 0, ym = 0;
                    AddStep(d, pos, step, ref xm, ref ym);
                    if (step.Cels.FirstOrDefault(c => c.Cel == cel) is { Width: > 0 } placed)
                    {
                        var frame = new AkosFrame();
                        frame.Cels.Add(placed);
                        return frame;
                    }
                }
        var own = new AkosFrame();
        AddCel(d, cel, d.CelInfos[cel].RelX, d.CelInfos[cel].RelY, own);
        return own;
    }

    /// <summary>
    /// <paramref name="frame"/>, composed from the game's cels, as <paramref name="modded"/> (the costume with its
    /// mods' cels, <see cref="AkosData.ModCels"/>) composes it: each cel a mod replaces moved by its offset and at its size.
    /// </summary>
    public static AkosFrame WithModCels(AkosData modded, AkosFrame frame)
    {
        if (frame == null || modded?.ModCels is not { Count: > 0 } mods) return frame;
        var moved = new AkosFrame();
        foreach (var c in frame.Cels)
            moved.Cels.Add(mods.TryGetValue(c.Cel, out var m)
                ? new AkosPlacedCel(c.Cel, c.X + m.OffsetX, c.Y + m.OffsetY, m.Surface.Width, m.Surface.Height)
                : c);
        return moved;
    }

    /// <summary>Composes a chore's frame with each limb at step <paramref name="step"/> (wrapping per limb).</summary>
    public static AkosFrame Compose(AkosData d, int chore, int step = 0)
    {
        var frame = new AkosFrame();
        int xmove = 0, ymove = 0;
        foreach (var limb in GetLimbs(d, chore))
        {
            var steps = GetFrameSteps(d, limb);
            if (steps.Count == 0) continue;
            AddStep(d, steps[step % steps.Count], frame, ref xmove, ref ymove);
        }
        return frame;
    }

    /// <summary>
    /// A chore's frame as the engine shows it on an actor: setting a costume plays its init animation
    /// (ScummVM setActorCostume → startAnimActor(initFrame)), which starts every limb it lists; a later
    /// chore restarts only its own limbs, stops those it gives code 1, and leaves the rest on init's.
    /// Wally's stand animation in cannon drives only his body: his head stays init's.
    /// </summary>
    public static AkosFrame ComposeAfterInit(AkosData d, int chore, int step = 0)
    {
        int init = ChoreIndex(d, InitFrame, d.DirectionCount > 0 ? chore % d.DirectionCount : 0);
        if (chore / Math.Max(1, d.DirectionCount) == InitFrame || !HasChore(d, init)) return Compose(d, chore, step);
        var limbs = new SortedDictionary<int, AkosLimb>();
        foreach (int c in new[] { init, chore })
        {
            var ch = d.ChoreData.Span;
            int p = ch.U16LE(c * 2);
            if (p == 0 || p + 2 > ch.Length) continue;
            ushort mask = ch.U16LE(p);
            p += 2;
            for (int limb = 0; mask != 0 && p < ch.Length; limb++, mask <<= 1)
            {
                if ((mask & 0x8000) == 0) continue;
                byte code = ch[p++];
                if (code == 1) { limbs.Remove(limb); continue; }
                if (code is 4 or 5) continue; // stop / resume: the limb keeps its sequence
                if (p + 4 > ch.Length) break;
                limbs[limb] = new AkosLimb(limb, code, ch.U16LE(p), ch.U16LE(p + 2));
                p += 4;
            }
        }
        var frame = new AkosFrame();
        int xmove = 0, ymove = 0;
        foreach (var limb in limbs.Values)
        {
            var steps = GetFrameSteps(d, limb);
            if (steps.Count > 0) AddStep(d, steps[step % steps.Count], frame, ref xmove, ref ymove);
        }
        return frame;
    }

    /// <summary>
    /// The frame an actor shows with its limbs at these AKSQ positions, in limb order (ScummVM
    /// <c>AkosRenderer::drawLimb</c> for each active limb that isn't stopped): a cel, a list of cels
    /// (0xC020, 0xC025 with its extra offset, the conditional 0xC021/0xC022 drawn like their plain
    /// forms), or nothing for a control step.
    /// </summary>
    public static AkosFrame ComposeAt(AkosData d, IEnumerable<int> positions)
    {
        var frame = new AkosFrame();
        var seq = d.Sequence.Span;
        int xmove = 0, ymove = 0;
        foreach (int start in positions)
        {
            int pos = start;
            if (pos < 0 || pos + 1 >= seq.Length) continue;
            int code = ReadCode(seq, pos);
            if (code is OpDrawCondA or OpDrawCondB)
            {
                if (pos + 3 >= seq.Length) continue;
                pos += seq[pos + 3] + 2;
                code = code == OpDrawCondA ? OpDrawMany : OpDrawMany2;
            }
            if (code == OpDrawMany2) pos += 4;
            if (code is OpDrawMany or OpDrawMany2)
            {
                if (pos + 2 >= seq.Length) continue;
                int n = seq[pos + 2], r = pos + 3;
                for (int i = 0; i < n && r + 4 < seq.Length; i++)
                {
                    int x = (short)seq.U16LE(r), y = (short)seq.U16LE(r + 2);
                    int celCode = ReadCode(seq, r + 4);
                    r += (seq[r + 4] & 0x80) != 0 ? 6 : 5;
                    AddCel(d, celCode & 0xFFF, xmove + x, ymove + y, frame);
                }
                continue;
            }
            AddStep(d, pos, frame, ref xmove, ref ymove);
        }
        return frame;
    }

    /// <summary>Number of steps before every limb of a chore is back at its start (capped).</summary>
    public static int CycleLength(AkosData d, int chore)
    {
        int lcm = 1;
        foreach (var limb in GetLimbs(d, chore))
        {
            int n = GetFrameSteps(d, limb).Count;
            if (n <= 0) continue;
            lcm = Lcm(lcm, n);
            if (lcm > 512) return 512;
        }
        return lcm;
    }

    private static int Lcm(int a, int b)
    {
        int x = a, y = b;
        while (y != 0) (x, y) = (y, x % y);
        return a / x * b;
    }

    /// <summary>
    /// The palette index a costume colour is drawn in (ScummVM <c>AkosRenderer::setPalette</c>): the actor's own
    /// colour for it when <paramref name="remap"/> has one (not 0xFF), else the costume's (AKPL), or the colour
    /// itself in a costume that uses the palette as it is.
    /// </summary>
    public static int Global(byte local, ReadOnlySpan<byte> akpl, bool passthrough, int[] remap = null) =>
        remap != null && local < remap.Length && remap[local] != 0xFF ? remap[local] & 0xFF
        : passthrough ? local : local < akpl.Length ? akpl[local] : local;

    /// <summary>Writes palette index <paramref name="global"/>'s colour, from the screen's colours when given, else the costume's resolved ones.</summary>
    private static void Paint(byte[] rgba, int o, int global, ScummColor[] colors, byte[] screen)
    {
        if (screen != null && global * 3 + 2 < screen.Length)
        {
            rgba[o] = screen[global * 3];
            rgba[o + 1] = screen[global * 3 + 1];
            rgba[o + 2] = screen[global * 3 + 2];
        }
        else
        {
            var col = global < colors.Length ? colors[global] : new ScummColor(1, 0, 1, 1);
            rgba[o] = (byte)(col.R * 255);
            rgba[o + 1] = (byte)(col.G * 255);
            rgba[o + 2] = (byte)(col.B * 255);
        }
        rgba[o + 3] = 255;
    }

    /// <summary>
    /// A shadow pixel (colours 1–7): without <paramref name="shadow"/>, translucent black where nothing is
    /// drawn yet; in shadow mode 3, a pixel of the shadow layer; in the other modes it isn't one (false), and
    /// is drawn in its own colour as the engine does.
    /// </summary>
    private static bool Shade(byte[] rgba, int o, int global, AkosShadow shadow)
    {
        if (shadow == null)
        {
            if (rgba[o + 3] == 0) { rgba[o] = rgba[o + 1] = rgba[o + 2] = 0; rgba[o + 3] = 102; }
            return true;
        }
        if (shadow.Mode != 3) return false;
        shadow.Shade(o, global);
        return true;
    }

    /// <summary>
    /// Renders a frame with the costume's resolved colours. Shadow indices (1–7) become translucent
    /// black, or with <paramref name="shadow"/> go as the actor's shadow mode says. <paramref name="originX"/>/<paramref name="originY"/> give the actor origin within the image.
    /// </summary>
    /// <param name="mirror">Flip it about the actor's origin (<see cref="IsMirrored"/>).</param>
    /// <param name="screen">The colours on the screen (256 RGB triples) to draw in instead of the costume's resolved ones, as the engine does.</param>
    /// <param name="remap">The actor's own colours (<see cref="Global"/>), or null.</param>
    /// <param name="hiRes">Leave out the pixels a hi-res mod cel's PNG covers (<see cref="AkosModCel.HiResCovers"/>), for the game view to draw the PNG there (<see cref="HiResPlan"/>).</param>
    /// <param name="buffer">Gives the picture's buffer (at least the bytes asked for, cleared), as a pooled one; null makes one.</param>
    public static RgbaImage Render(AkosData d, AkosFrame frame, out int originX, out int originY, bool mirror = false,
        byte[] screen = null, int[] remap = null, AkosShadow shadow = null, bool hiRes = false,  CancellationToken token = default,
        Func<int, byte[]> buffer = null)
    {
        originX = originY = 0;
        shadow?.Reset();
        if (frame == null || frame.IsEmpty) return null;
        var (l, t, r, b) = frame.Bounds;
        int w = r - l, h = b - t;
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;
        originX = -l;
        originY = -t;

        var rgba = buffer?.Invoke(w * h * 4) ?? new byte[w * h * 4]; // a buffer given is see-through (zeroes) for the frame
        shadow?.Start(w, h);
        var akpl = d.Palette.Span;
        var colors = d.ResolvedColors;
        bool passthrough = d.IsPassthroughPalette;
        byte transparent = d.TransparentIndex;

        foreach (var c in frame.Cels)
        {
            var surface = GetCel(d, c.Cel, token);
            if (surface == null) continue;
            var holes = hiRes && !MadeShadow(surface, d, remap, shadow?.Mode == 3) ? HiResOf(d, c.Cel) : null;
            int x0 = c.X - l, y0 = c.Y - t;
            for (int y = 0; y < surface.Height; y++)
            {
                int dy = y0 + y;
                if (dy < 0 || dy >= h) continue;
                for (int x = 0; x < surface.Width; x++)
                {
                    int dx = x0 + x;
                    if (dx < 0 || dx >= w) continue;
                    byte local = surface.Pixels[y * surface.Pitch + x];
                    if (local == transparent) continue;
                    int o = (dy * w + dx) * 4;
                    int global = Global(local, akpl, passthrough, remap);
                    if (holes != null && holes.HiResCovers(x, y) && !ShadedOver(local, global, akpl, passthrough, shadow?.Mode == 3)) { Hole(rgba, o, shadow); continue; }
                    if (global > 0 && global < 8 && Shade(rgba, o, global, shadow)) continue;
                    Paint(rgba, o, global, colors, screen);
                    shadow?.Clear(o);
                }
            }
        }
        if (mirror)
        {
            for (int y = 0; y < h; y++)
                for (int i = y * w, j = i + w - 1; i < j; i++, j--)
                    for (int k = 0; k < 4; k++)
                        (rgba[i * 4 + k], rgba[j * 4 + k]) = (rgba[j * 4 + k], rgba[i * 4 + k]);
            originX = w - originX;
            shadow?.Mirror();
        }
        return new RgbaImage(w, h, rgba);
    }

    /// <summary>
    /// ScummVM's bigCostumeScaleTable (akos.cpp): the 8-bit bit-reversal permutation. A cel's column or
    /// row at table index i is kept at scale s when entry i &lt; s; the table repeats every 256.
    /// </summary>
    private static readonly byte[] ScaleTable = BuildScaleTable();

    private static byte[] BuildScaleTable()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int r = 0;
            for (int b = 0; b < 8; b++) if ((i & (1 << b)) != 0) r |= 0x80 >> b;
            t[i] = (byte)r;
        }
        return t;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool Kept(int index, int scale) => ScaleTable[index & 0xFF] < scale;

    /// <summary>
    /// Where the engine draws each of a cel's columns at <paramref name="scale"/>, relative to the actor's
    /// origin (ScummVM BaseCostumeRenderer::paintCelByleRLECommon and byleRLEDecode, AKOS's 384-entry
    /// table). The walk starts at index 384 − |offset|, so it isn't the same as scaling about the origin:
    /// cels at different offsets drop different columns, which is how cannon's three gunner pieces,
    /// two columns apart in the art, meet without a gap. A column that doesn't advance is overdrawn
    /// by the next one.
    /// </summary>
    private static int[] ScaledColumns(int offset, int width, int scale, bool mirror)
    {
        var cols = new int[width];
        ScaledColumns(cols, offset, scale, mirror);
        return cols;
    }

    /// <summary><see cref="ScaledColumns(int, int, int, bool)"/> into <paramref name="cols"/>, a cel's width of them.</summary>
    private static void ScaledColumns(Span<int> cols, int offset, int scale, bool mirror)
    {
        const int Size = 384;
        int width = cols.Length;
        int step = -1, move = offset, x = 0;
        if (move < 0) { move = -move; step = 1; }
        if (!mirror)
        {
            // _drawActorToRight
            int j = Size - move, start = j;
            for (int i = 0; i < move; i++) if (Kept(j++, scale)) x -= step;
            for (int c = 0, idx = start; c < width; c++, idx++)
            {
                cols[c] = x;
                if (Kept(idx, scale)) x++;
            }
        }
        else
        {
            int j = Size + move, start = j;
            for (int i = 0; i < move; i++) if (Kept(j--, scale)) x += step;
            for (int c = 0, idx = start; c < width; c++, idx--)
            {
                cols[c] = x;
                if (Kept(idx, scale)) x--;
            }
        }
    }

    /// <summary>Where the engine draws each of a cel's rows at <paramref name="scale"/>, or int.MinValue for a dropped row.</summary>
    private static int[] ScaledRows(int offset, int height, int scale)
    {
        var rows = new int[height];
        ScaledRows(rows, offset, scale);
        return rows;
    }

    /// <summary><see cref="ScaledRows(int, int, int)"/> into <paramref name="rows"/>, a cel's height of them.</summary>
    private static void ScaledRows(Span<int> rows, int offset, int scale)
    {
        const int Size = 384;
        int height = rows.Length;
        int step = -1, move = offset, y = 0;
        if (move < 0) { move = -move; step = 1; }
        int j = Size - move, start = j;
        for (int i = 0; i < move; i++) if (Kept(j++, scale)) y -= step;
        for (int r = 0, idx = start; r < height; r++, idx++)
            rows[r] = Kept(idx, scale) ? y++ : int.MinValue;
    }

    /// <summary>
    /// The scale the engine draws a costume at for an actor's <paramref name="scale"/>: only codec 1 (byle RLE)
    /// scales; codecs 5 and 16 always draw full size (ScummVM's <c>codec5</c> sets the BOMP scale to 255,
    /// <c>codec16</c> has none). The alligator Guybrush pulls the tongue of in room 30 (costume 171) is one.
    /// </summary>
    public static int DrawnScale(AkosData d, int scale) => d.Header.Codec == AkosCodec.ByleRLE ? scale : 255;

    /// <summary>
    /// Renders a frame at an actor's scale (255 is full size) the way the engine draws it: each cel scaled
    /// on its own with SCUMM's scale table (<see cref="ScaledColumns"/>), so the result is drawn unscaled.
    /// At 255 this is <see cref="Render"/>.
    /// </summary>
    public static RgbaImage RenderScaled(AkosData d, AkosFrame frame, int scale, out int originX, out int originY, bool mirror = false,
        byte[] screen = null, int[] remap = null, AkosShadow shadow = null, bool hiRes = false, CancellationToken token = default,
        Func<int, byte[]> buffer = null)
    {
        scale = DrawnScale(d, scale);
        if (scale >= 255) return Render(d, frame, out originX, out originY, mirror, screen, remap, shadow, hiRes, token, buffer);
        originX = originY = 0;
        shadow?.Reset();
        if (frame == null || frame.IsEmpty) return null;
        scale = Math.Max(scale, 1);

        var placed = new List<(IndexedSurface Cel, int[] Cols, int[] Rows, AkosModCel Holes)>(frame.Cels.Count);
        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
        foreach (var c in frame.Cels)
        {
            var surface = GetCel(d, c.Cel, token);
            if (surface == null) continue;
            var cols = ScaledColumns(c.X, surface.Width, scale, mirror);
            var rows = ScaledRows(c.Y, surface.Height, scale);
            foreach (int x in cols) { l = Math.Min(l, x); r = Math.Max(r, x + 1); }
            foreach (int y in rows) if (y != int.MinValue) { t = Math.Min(t, y); b = Math.Max(b, y + 1); }
            placed.Add((surface, cols, rows, hiRes && !MadeShadow(surface, d, remap, shadow?.Mode == 3) ? HiResOf(d, c.Cel) : null));
        }
        int w = r - l, h = b - t;
        if (l == int.MaxValue || t == int.MaxValue || w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;
        originX = -l;
        originY = -t;

        var rgba = buffer?.Invoke(w * h * 4) ?? new byte[w * h * 4]; // a buffer given is see-through (zeroes) for the frame
        shadow?.Start(w, h);
        var akpl = d.Palette.Span;
        var colors = d.ResolvedColors;
        bool passthrough = d.IsPassthroughPalette;
        byte transparent = d.TransparentIndex;
        foreach (var (surface, cols, rows, holes) in placed)
            for (int x = 0; x < surface.Width; x++)
            {
                int dx = cols[x] - l;
                // A column the scale drops lands on the one before: the engine doesn't shade there again (skipColumn).
                bool repeat = x > 0 && cols[x] == cols[x - 1];
                for (int y = 0; y < surface.Height; y++)
                {
                    if (rows[y] == int.MinValue) continue;
                    byte local = surface.Pixels[y * surface.Pitch + x];
                    if (local == transparent) continue;
                    int o = ((rows[y] - t) * w + dx) * 4;
                    int global = Global(local, akpl, passthrough, remap);
                    if (holes != null && holes.HiResCovers(x, y) && !ShadedOver(local, global, akpl, passthrough, shadow?.Mode == 3)) { Hole(rgba, o, shadow); continue; }
                    if (global > 0 && global < 8 && (repeat && shadow?.Mode == 3 || Shade(rgba, o, global, shadow))) continue;
                    Paint(rgba, o, global, colors, screen);
                    shadow?.Clear(o);
                }
            }
        return new RgbaImage(w, h, rgba);
    }

    /// <summary>
    /// The picture's bounds from the actor's origin (right and bottom exclusive) as <see cref="RenderScaled"/> draws
    /// <paramref name="frame"/> at <paramref name="scale"/>, without drawing it; null for an empty frame. A frame drawn
    /// another way (scaled smoothly from full size) fits these to meet its neighbours as the engine's pieces do.
    /// </summary>
    public static (int Left, int Top, int Right, int Bottom)? DrawnBounds(AkosData d, AkosFrame frame, int scale, bool mirror, CancellationToken token = default)
    {
        if (frame == null || frame.IsEmpty) return null;
        scale = Math.Max(DrawnScale(d, scale), 1);
        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
        // The cels' columns and rows worked out in this buffer (asked for each capture for each actor drawn smoothly scaled:
        // an array of each made kilobytes of garbage a capture), or a pooled one for a cel larger than it.
        Span<int> stack = stackalloc int[1024];
        foreach (var c in frame.Cels)
        {
            var surface = GetCel(d, c.Cel, token);
            if (surface == null) continue;
            int n = Math.Max(surface.Width, surface.Height);
            int[] rented = n > stack.Length ? System.Buffers.ArrayPool<int>.Shared.Rent(n) : null;
            var buffer = rented ?? stack;
            var cols = buffer[..surface.Width];
            Columns(cols, c.X, scale, mirror);
            foreach (int x in cols) { l = Math.Min(l, x); r = Math.Max(r, x + 1); }
            var rows = buffer[..surface.Height];
            Rows(rows, c.Y, scale);
            foreach (int y in rows) if (y != int.MinValue) { t = Math.Min(t, y); b = Math.Max(b, y + 1); }
            if (rented != null) System.Buffers.ArrayPool<int>.Shared.Return(rented);
        }
        return l == int.MaxValue || t == int.MaxValue || r <= l || b <= t ? null : (l, t, r, b);
    }

    /// <summary>The mod cel <paramref name="cel"/> is when it's a hi-res one (<see cref="AkosModCel.HiRes"/>), else null.</summary>
    private static AkosModCel HiResOf(AkosData d, int cel) =>
        d.ModCels != null && d.ModCels.TryGetValue(cel, out var mod) && mod.HiRes != null ? mod : null;

    /// <summary>
    /// Whether a pixel a hi-res PNG covers is a shadow pixel all the same: the actor's own colours (<paramref name="global"/>
    /// through its remap) made a painted colour a shadow colour, and its shadow pixels go into a <paramref name="shadowLayer"/>.
    /// Room 71's actor 18 is Guybrush's shadow on the wall, his costume with every colour made 3: the PNG drawn there, tinted
    /// to colour 3 (brown), showed him in brown with his outlines where the game shades the wall.
    /// </summary>
    private static bool ShadedOver(byte local, int global, ReadOnlySpan<byte> akpl, bool passthrough, bool shadowLayer) =>
        shadowLayer && global is > 0 and < 8 && Global(local, akpl, passthrough) != global;

    /// <summary>
    /// Whether the actor's colours (<paramref name="remap"/>) make a cel more shade than picture, its shadow pixels going into
    /// a <paramref name="shadowLayer"/>: then it's drawn in game pixels, not its hi-res PNG, whose soft edges past the game's
    /// pixels would show round the shade (room 71's Guybrush on the wall, all but a few pixels in colour 3).
    /// </summary>
    private static bool MadeShadow(IndexedSurface cel, AkosData d, int[] remap, bool shadowLayer)
    {
        if (!shadowLayer || remap == null || d.ModCels == null) return false;
        var akpl = d.Palette.Span;
        bool passthrough = d.IsPassthroughPalette;
        Span<sbyte> kind = stackalloc sbyte[256]; // each local colour: 1 shaded through the remap, -1 painted, 0 neither
        bool any = false;
        for (int i = 0; i < 256; i++)
        {
            int global = Global((byte)i, akpl, passthrough, remap);
            bool shaded = ShadedOver((byte)i, global, akpl, passthrough, true);
            kind[i] = (sbyte)(shaded ? 1 : global is > 0 and < 8 ? 0 : -1);
            any |= shaded;
        }
        if (!any) return false;
        kind[d.TransparentIndex] = 0;
        int balance = 0;
        for (int y = 0; y < cel.Height; y++)
        {
            var row = cel.Pixels.AsSpan(y * cel.Pitch, cel.Width);
            for (int x = 0; x < row.Length; x++) balance += kind[row[x]];
        }
        return balance > 0;
    }

    /// <summary>A pixel a hi-res PNG covers: nothing drawn there, nor the shadow of a cel under it (the PNG covers that too).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void Hole(byte[] rgba, int o, AkosShadow shadow)
    {
        rgba[o] = rgba[o + 1] = rgba[o + 2] = rgba[o + 3] = 0;
        shadow?.Clear(o);
    }

    /// <summary>
    /// Where each column of a cel <paramref name="width"/> wide at <paramref name="offset"/> lands from the actor's origin as
    /// <see cref="RenderScaled"/> draws it at <paramref name="scale"/> (at 255, as <see cref="Render"/> does, mirrored about the origin).
    /// </summary>
    private static int[] Columns(int offset, int width, int scale, bool mirror)
    {
        var cols = new int[width];
        Columns(cols, offset, scale, mirror);
        return cols;
    }

    /// <summary><see cref="Columns(int, int, int, bool)"/> into <paramref name="cols"/>, a cel's width of them.</summary>
    private static void Columns(Span<int> cols, int offset, int scale, bool mirror)
    {
        if (scale < 255)
        {
            ScaledColumns(cols, offset, scale, mirror);
            return;
        }
        for (int i = 0; i < cols.Length; i++) cols[i] = mirror ? -(offset + i) - 1 : offset + i;
    }

    /// <summary>The rows' counterpart of <see cref="Columns"/>: int.MinValue for a dropped row.</summary>
    private static int[] Rows(int offset, int height, int scale)
    {
        var rows = new int[height];
        Rows(rows, offset, scale);
        return rows;
    }

    /// <summary><see cref="Rows(int, int, int)"/> into <paramref name="rows"/>, a cel's height of them.</summary>
    private static void Rows(Span<int> rows, int offset, int scale)
    {
        if (scale < 255)
        {
            ScaledRows(rows, offset, scale);
            return;
        }
        for (int i = 0; i < rows.Length; i++) rows[i] = offset + i;
    }

    /// <summary>
    /// How the game view draws a frame with hi-res mod cels in it (<see cref="AkosModCel.HiRes"/>), in the frame's picture as
    /// <see cref="RenderScaled"/> makes it (<see cref="Width"/>×<see cref="Height"/>, the origin at <see cref="OriginX"/>,<see cref="OriginY"/>):
    /// the picture, made with <c>hiRes</c>, has holes where the PNGs cover; over it go <see cref="Steps"/> in order, in a layer
    /// of their own: each PNG drawn where its cel lands, and the pixels of the cels drawn after it punched out of what's
    /// there, so a limb drawn later stays in front. <see cref="Scale"/> is the largest of the PNGs' scales.
    /// <see cref="Indices"/> and <see cref="Base"/> say, for each picture pixel a PNG covers, the screen colour it's drawn in
    /// and the colour its PNG was made in (the costume's room's, as the export draws it), so the layer can be tinted as the
    /// colours on the screen change (a fade, a light, the actor's own colours): elsewhere <see cref="Base"/> is see-through.
    /// </summary>
    public sealed record HiResFrame(int Width, int Height, int OriginX, int OriginY, int Scale, IReadOnlyList<HiResStep> Steps, byte[] Indices, byte[] Base)
    {
        /// <summary>The screen colours (of 256) the actor's remap put in place of another of its colours: null without one.</summary>
        public bool[] Remapped { get; init; }
    }

    /// <summary>
    /// A step of a <see cref="HiResFrame"/>: <see cref="Cel"/>'s PNG drawn over its area of
    /// <see cref="Left"/>..<see cref="Right"/> × <see cref="Top"/>..<see cref="Bottom"/> picture pixels (the cel's Width×Height
    /// game pixels, as the scale draws them), flipped when <see cref="Mirror"/>; or, without a cel, <see cref="Punch"/>'s
    /// pixels (one byte a picture pixel, 255: punched) taken out of the layer.
    /// </summary>
    public sealed record HiResStep(AkosHiResCel Cel, int Left, int Top, int Right, int Bottom, bool Mirror, byte[] Punch = null);

    /// <summary>
    /// The <see cref="HiResFrame"/> of <paramref name="frame"/> drawn as <see cref="RenderScaled"/> draws it (the same
    /// <paramref name="scale"/>, <paramref name="mirror"/> and <paramref name="remap"/>; <paramref name="shadowLayer"/>: its
    /// shadow pixels go into a layer, shadow mode 3), or null when no hi-res cel of it is drawn.
    /// </summary>
    public static HiResFrame HiResPlan(AkosData d, AkosFrame frame, int scale, bool mirror, int[] remap = null, bool shadowLayer = false, CancellationToken token = default)
    {
        if (frame == null || frame.IsEmpty || d.ModCels == null || !frame.Cels.Any(c => HiResOf(d, c.Cel) != null)) return null;
        scale = Math.Max(DrawnScale(d, scale), 1);
        var placed = new List<(IndexedSurface Cel, int[] Cols, int[] Rows, AkosModCel Mod)>(frame.Cels.Count);
        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
        foreach (var c in frame.Cels)
        {
            var surface = GetCel(d, c.Cel, token);
            if (surface == null) continue;
            var cols = Columns(c.X, surface.Width, scale, mirror);
            var rows = Rows(c.Y, surface.Height, scale);
            foreach (int x in cols) { l = Math.Min(l, x); r = Math.Max(r, x + 1); }
            foreach (int y in rows) if (y != int.MinValue) { t = Math.Min(t, y); b = Math.Max(b, y + 1); }
            placed.Add((surface, cols, rows, MadeShadow(surface, d, remap, shadowLayer) ? null : HiResOf(d, c.Cel)));
        }
        int w = r - l, h = b - t;
        if (l == int.MaxValue || t == int.MaxValue || w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;

        var akpl = d.Palette.Span;
        var colors = d.ResolvedColors;
        bool passthrough = d.IsPassthroughPalette;
        byte transparent = d.TransparentIndex;
        var indices = new byte[w * h];
        var baseRgba = new byte[w * h * 4];
        var steps = new List<HiResStep>();
        byte[] punch = null;
        bool[] remapped = null;
        int layerScale = 1;
        foreach (var (surface, cols, rows, mod) in placed)
        {
            byte[] shaded = null; // the pixels its PNG covers that the actor's colours make shadow
            for (int x = 0; x < surface.Width; x++)
                for (int y = 0; y < surface.Height; y++)
                {
                    if (rows[y] == int.MinValue) continue;
                    byte local = surface.Pixels[y * surface.Pitch + x];
                    if (local == transparent) continue;
                    int at = (rows[y] - t) * w + cols[x] - l;
                    if (mod != null && mod.HiResCovers(x, y))
                    {
                        int shown = Global(local, akpl, passthrough, remap), own = Global(local, akpl, passthrough);
                        if (ShadedOver(local, shown, akpl, passthrough, shadowLayer))
                        {
                            // Shaded in game pixels (RenderScaled leaves it in the picture's shade): cut out of this cel's PNG.
                            (shaded ??= new byte[w * h])[at] = 255;
                            continue;
                        }
                        indices[at] = (byte)shown;
                        if (shown != own) (remapped ??= new bool[256])[shown & 0xFF] = true;
                        var col = own < colors.Length ? colors[own] : new ScummColor(1, 0, 1, 1);
                        (baseRgba[at * 4], baseRgba[at * 4 + 1], baseRgba[at * 4 + 2], baseRgba[at * 4 + 3]) =
                            ((byte)(col.R * 255), (byte)(col.G * 255), (byte)(col.B * 255), 255);
                        continue;
                    }
                    // A pixel the picture draws (a shadow pixel in a layer only shades): in front of the PNGs drawn so far.
                    int global = Global(local, akpl, passthrough, remap);
                    if (steps.Count == 0 || (shadowLayer && global > 0 && global < 8)) continue;
                    (punch ??= new byte[w * h])[at] = 255;
                }
            if (mod?.HiRes is not { } hi) continue;
            if (punch != null) { steps.Add(new HiResStep(null, 0, 0, w, h, false, punch)); punch = null; }
            // The PNG's area: its Width×Height game pixels from where it goes in the cel's surface, as the scale draws them.
            int px = mod.PlaceX - mod.OffsetX, py = mod.PlaceY - mod.OffsetY;
            int left = int.MaxValue, right = int.MinValue, top = int.MaxValue, bottom = int.MinValue;
            for (int x = Math.Max(0, px); x < Math.Min(surface.Width, px + hi.Width); x++) { left = Math.Min(left, cols[x]); right = Math.Max(right, cols[x] + 1); }
            for (int y = Math.Max(0, py); y < Math.Min(surface.Height, py + hi.Height); y++)
                if (rows[y] != int.MinValue) { top = Math.Min(top, rows[y]); bottom = Math.Max(bottom, rows[y] + 1); }
            if (left == int.MaxValue || top == int.MaxValue) continue;
            steps.Add(new HiResStep(hi, left - l, top - t, right - l, bottom - t, mirror));
            layerScale = Math.Max(layerScale, hi.Scale);
            if (shaded != null) steps.Add(new HiResStep(null, 0, 0, w, h, false, shaded));
        }
        if (punch != null) steps.Add(new HiResStep(null, 0, 0, w, h, false, punch));
        return steps.Any(s => s.Cel != null) ? new HiResFrame(w, h, -l, -t, layerScale, steps, indices, baseRgba) { Remapped = remapped } : null;
    }

    /// <summary>
    /// ScummVM <c>actorHitTest</c> (codec 1's <c>_actorHitMode</c>): whether the frame, drawn at
    /// <paramref name="scale"/> as <see cref="RenderScaled"/> draws it, puts a costume pixel at
    /// (<paramref name="x"/>, <paramref name="y"/>) relative to the actor's origin. Shadow pixels count.
    /// </summary>
    public static bool HitTest(AkosData d, AkosFrame frame, int scale, bool mirror, int x, int y)
    {
        if (frame == null || frame.IsEmpty) return false;
        scale = DrawnScale(d, scale);
        bool scaled = scale < 255;
        scale = Math.Max(scale, 1);
        byte transparent = d.TransparentIndex;
        foreach (var c in frame.Cels)
        {
            var cel = GetCel(d, c.Cel);
            if (cel == null) continue;
            int[] cols = scaled ? ScaledColumns(c.X, cel.Width, scale, mirror) : null;
            int[] rows = scaled ? ScaledRows(c.Y, cel.Height, scale) : null;
            for (int cy = 0; cy < cel.Height; cy++)
            {
                if ((scaled ? rows[cy] : c.Y + cy) != y) continue;
                for (int cx = 0; cx < cel.Width; cx++)
                {
                    int rx = scaled ? cols[cx] : mirror ? -(c.X + cx) - 1 : c.X + cx;
                    if (rx == x && cel.Pixels[cy * cel.Pitch + cx] != transparent) return true;
                }
            }
        }
        return false;
    }

    /// <summary>Union of a chore's frame bounds over <paramref name="steps"/> steps (relative to the actor origin).</summary>
    public static (int Left, int Top, int Right, int Bottom) CycleBounds(AkosData d, int chore, int steps)
    {
        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
        for (int i = 0; i < Math.Max(1, steps); i++)
        {
            var f = Compose(d, chore, i);
            if (f.IsEmpty) continue;
            var (Left, Top, Right, Bottom) = f.Bounds;
            l = Math.Min(l, Left); t = Math.Min(t, Top); r = Math.Max(r, Right); b = Math.Max(b, Bottom);
        }
        return l == int.MaxValue ? default : (l, t, r, b);
    }

    /// <summary>
    /// Composes a frame into one surface of the costume's own (local) indices, so it renders like a
    /// single cel. <paramref name="bounds"/> fixes the canvas (e.g. a whole animation's extent);
    /// by default it is the frame's own bounds.
    /// </summary>
    public static IndexedSurface ComposeSurface(AkosData d, AkosFrame frame,
        (int Left, int Top, int Right, int Bottom)? bounds = null, CancellationToken token = default)
    {
        if (frame == null) return null;
        var (l, t, r, b) = bounds ?? frame.Bounds;
        int w = r - l, h = b - t;
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;
        byte transparent = d.TransparentIndex;
        var pixels = new byte[w * h];
        if (transparent != 0) Array.Fill(pixels, transparent);

        foreach (var c in frame.Cels)
        {
            var cel = GetCel(d, c.Cel, token);
            if (cel == null) continue;
            int x0 = c.X - l, y0 = c.Y - t;
            for (int y = 0; y < cel.Height; y++)
            {
                int dy = y0 + y;
                if (dy < 0 || dy >= h) continue;
                for (int x = 0; x < cel.Width; x++)
                {
                    int dx = x0 + x;
                    if (dx < 0 || dx >= w) continue;
                    byte v = cel.Pixels[y * cel.Pitch + x];
                    if (v != transparent) pixels[dy * w + dx] = v;
                }
            }
        }
        return new IndexedSurface { Width = w, Height = h, Pitch = w, Pixels = pixels, TransparentIndex = transparent };
    }

    /// <summary>Decodes a cel, sharing the costume's decoded-cel cache; a mod's cel (<see cref="AkosData.ModCels"/>) in place of the game's.</summary>
    public static IndexedSurface GetCel(AkosData d, int cel, CancellationToken token = default)
    {
        if (cel < 0 || cel >= d.CelOffsets.Length) return null;
        if (d.ModCels != null && d.ModCels.TryGetValue(cel, out var mod)) return mod.Surface;
        long key = AkosCelCache.BuildCelCacheKey(d, cel);
        lock (d.DecodedCels)
            if (d.DecodedCels.TryGetValue(key, out var cached)) return cached;
        var surface = AkosDecoders.DecodeCel(d, cel, token);
        if (surface != null)
            lock (d.DecodedCels) d.DecodedCels[key] = surface;
        return surface;
    }
}
