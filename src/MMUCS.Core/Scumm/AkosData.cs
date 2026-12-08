using System;
using System.Collections.Generic;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;


/// <summary>
/// Parsed representation of an AKOS costume resource.
/// Mirrors the C++ structs and data pointers in akos.cpp.
/// </summary>
public class AkosData
{
    public long Offset;
    /// <summary><see cref="ScummBlock.SourceKey"/> of the AKOS block's file.</summary>
    public long SourceKey;
    public bool IsPassthroughPalette =>
        !Palette.IsEmpty && Palette.Span[0] == 0xFF;
    
    public int DefaultPaletteIndex { get; set; } = 0;

    public byte TransparentIndex => IsPassthroughPalette ? (byte)255 : (byte)0;
    // ── Data Blobs (Memory views) ────────────────────────────────────────────
    public ReadOnlyMemory<byte> CelInfoRaw;
    public ReadOnlyMemory<byte> Palette;
    public ReadOnlyMemory<byte> CelData;
    public ReadOnlyMemory<byte> Sequence;
    public ReadOnlyMemory<byte> Rgbs;
    /// <summary>Raw AKCH: chore offset table followed by each chore's limb definitions.</summary>
    public ReadOnlyMemory<byte> ChoreData;

    // ── Header & Metadata ────────────────────────────────────────────────────
    public AkosHeader Header;
    public uint AkplSize;
    public ScummColor[] ResolvedColors = [];
    
    // ── Tables (Parsed upfront) ──────────────────────────────────────────────
    public AkosOffset[] CelOffsets = [];
    public AkosCelInfo[] CelInfos = [];
    public ushort[] ChoreOffsets = []; // From AKCH
    public ushort[] FrameOffsets = []; // From AKFO
    
    // ── Lazy-loaded data ─────────────────────────────────────────────────────
    // public readonly Dictionary<int, RgbaImage> DecodedCels = new();
    public readonly Dictionary<long, IndexedSurface> DecodedCels = [];

    /// <summary>
    /// Cels a mod replaces (<see cref="CostumeCelMods"/>), by cel: drawn in place of the costume's, in its own
    /// indices, with their top-left moved by the mod's offset. Null without any.
    /// </summary>
    public IReadOnlyDictionary<int, AkosModCel> ModCels;

    // ── Calculated Properties ────────────────────────────────────────────────
    public int DirectionCount => (Header.CostumeFlags & 2) != 0 ? 8 : 4;
    
    // Logic: ChoreCount is (Anims * Directions). 
    // We use Math.Max to avoid division by zero if a block is malformed.
    public int AnimCount => DirectionCount > 0 ? Header.ChoreCount / DirectionCount : 0;
}

public struct AkosHeader
{
    public ushort VersionNumber;
    public ushort CostumeFlags;
    public ushort ChoreCount;      // total chore entries (anims × directions)
    public ushort CelsCount;
    public ushort CelCompressionCodec;
    public ushort LayerCount;

    public readonly bool HasManyDirections => (CostumeFlags & 2) != 0;
    public readonly bool MirroredCostume   => (CostumeFlags & 1) != 0;

    public readonly AkosCodec Codec => (AkosCodec)CelCompressionCodec;
}

public struct AkosOffset
{
    public uint AkcdOffset;   // byte offset into AKCD blob
    public ushort AkciOffset; // byte offset into AKCI blob
}

public struct AkosCelInfo
{
    public ushort Width;
    public ushort Height;
    public short  RelX;    // draw position relative to actor origin
    public short  RelY;
    public short  MoveX;   // advance actor origin after drawing
    public short  MoveY;
    public bool   is640Width;
}

public enum AkosCodec : ushort
{
    ByleRLE  = 1,   // AKOS_BYLE_RLE_CODEC
    CdatRLE  = 5,   // AKOS_CDAT_RLE_CODEC  (BOMP)
    MajMin   = 16,   // AKOS_RUN_MAJMIN_CODEC
    TRLE     = 32,  // AKOS_TRLE_CODEC (HE)
}

public struct CelExportConfig
{
    public bool AlphaEnabled { get; set; } = true;
    public bool ShadowColorEnabled { get; set; } = true;
    public float ShadowAmount { get; set; } = 0.4f;
    public bool UseLinearFilter { get; set; } = false;
    public CelExportConfig() {}
}

/// <summary>A mod's cel: its pixels in the costume's own indices, where its top-left is from the game cel's, and its file.</summary>
/// <remarks>
/// A cel drawn over the game's (<c>"base": "game"</c>) has <paramref name="Overlay"/>: its PNG's pixels and the game cel's,
/// and where the PNG goes. <paramref name="Surface"/> and the offset are then the two drawn together.
/// <para>
/// A hi-res mod's cel has <paramref name="HiRes"/>: <paramref name="Surface"/> is then its PNG brought down to game pixels
/// (what everything but the game view draws, and what places, hit-tests and shades it), and the game view draws the PNG.
/// </para>
/// </remarks>
public sealed record AkosModCel(IndexedSurface Surface, int OffsetX, int OffsetY, string File, AkosModOverlay Overlay = null, AkosHiResCel HiRes = null)
{
    /// <summary>
    /// Whether the hi-res PNG covers pixel (<paramref name="x"/>,<paramref name="y"/>) of <see cref="Surface"/>: the game view
    /// leaves the game-pixel cel out there and draws the PNG instead. False for a cel that isn't hi-res.
    /// </summary>
    public bool HiResCovers(int x, int y)
    {
        if (HiRes is not { } h) return false;
        int px = x - (PlaceX - OffsetX), py = y - (PlaceY - OffsetY);
        return px >= 0 && py >= 0 && px < h.Width && py < h.Height && h.Covers[py * h.Width + px];
    }

    /// <summary>Where the mod's PNG goes from the game cel's top-left: the offset meta.json gives it.</summary>
    public int PlaceX => Overlay?.X ?? OffsetX;

    /// <inheritdoc cref="PlaceX"/>
    public int PlaceY => Overlay?.Y ?? OffsetY;

    /// <summary>The cel with its PNG at offset <paramref name="x"/>,<paramref name="y"/> (drawn over the game's again, for an overlay).</summary>
    public AkosModCel MovedTo(int x, int y)
    {
        if (Overlay is not { } o) return this with { OffsetX = x, OffsetY = y };
        var (surface, left, top) = ModOverlay.Over(o.Game, 0, 0, o.Png, x, y, o.Transparent, o.Erased);
        return new AkosModCel(surface, left, top, File, o with { X = x, Y = y }, HiRes);
    }
}

/// <summary>
/// A hi-res mod cel's PNG (<see cref="CostumeCelMods"/>): its file, its scale (its pixels to a game pixel), its size in game
/// pixels (the PNG's divided by the scale, rounded up), which of those game pixels it covers (opaque in it: the game view
/// draws the PNG there instead of the cel), and which are its shadow (left to the game's shadow, so the game view leaves
/// the PNG's own see-through pixels out there). An SVG cel (<paramref name="Vector"/>, its fills' costume colours found)
/// covers its shadow too, which it draws itself.
/// </summary>
public sealed record AkosHiResCel(string File, int Scale, int Width, int Height, bool[] Covers, bool[] Shadow, Imaging.Vector.SvgCel Vector = null);

/// <summary>
/// A mod cel drawn over the game's: its PNG in the costume's indices, the game's cel, the PNG's offset, the costume's
/// see-through index, and the PNG's pixels that erase the game's (<see cref="ModOverlay.Erase"/>; null: none).
/// </summary>
public sealed record AkosModOverlay(IndexedSurface Png, IndexedSurface Game, int X, int Y, byte Transparent, bool[] Erased = null);
