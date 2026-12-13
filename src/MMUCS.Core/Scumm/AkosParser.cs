using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;


public class AkosParser
{
    /// <summary>
    /// Parses the AKOS block structure using ReadOnlyMemory to avoid redundant array allocations.
    /// This version is non-blocking and safe to run in Task.Run.
    /// </summary>
    public static AkosData Parse(ScummBlock akosBlock, ScummColor[] globalPalette = null)
    {
        var data = new AkosData
        {
            Offset = akosBlock.Offset,
            SourceKey = akosBlock.SourceKey
        };

        // The room it's shown in (RoomPalettes.ShownIn: the ship of room 14 is kept in room 30), and the palette the game
        // shows it in there: 0 unless a script switches the room's palette for it (skulisle's costume 381 is shown in palette 1).
        var lflf = PaletteRoom(akosBlock);
        var roomBlock = lflf.FindChild(ScummTag.ROOM);
        var apals = roomBlock.FindChildrenRecursive(ScummTag.APAL);
        data.DefaultPaletteIndex = apals.Count == 0 ? 0 : Math.Clamp(
            RoomPalettes.For(akosBlock).Costume(RoomScripts.RoomNo(lflf) ?? -1, RoomActors.CostumeNumber(akosBlock)), 0, apals.Count - 1);
        ScummBlock apal = apals.Count > 0 ? apals[data.DefaultPaletteIndex] : null;

        if (apal != null)
            globalPalette = ScummDecoders.ExtractPalette(apal);

        var ahkd = akosBlock.FindChild(ScummTag.AKHD);
        var akpl = akosBlock.FindChild(ScummTag.AKPL);
        var akci = akosBlock.FindChild(ScummTag.AKCI);
        var akcd = akosBlock.FindChild(ScummTag.AKCD);
        var akof = akosBlock.FindChild(ScummTag.AKOF);
        var aksq = akosBlock.FindChild(ScummTag.AKSQ);
        var akch = akosBlock.FindChild(ScummTag.AKCH); // Choreography
        var akfo = akosBlock.FindChild(ScummTag.AKFO); // Frame Offsets
        var rgbs = akosBlock.FindChild(ScummTag.RGBS);
        
        if (ahkd != null) ParseAKHD(data, ahkd);

        // Data Blobs
                                                
        // if (akci != null) data.CelInfoRaw = akci.DataSpan.ToArray().AsMemory();
        // if (akcd != null) data.CelData = akcd.DataSpan.ToArray().AsMemory();
        // if (aksq != null) data.Sequence = aksq.DataSpan.ToArray().AsMemory();
        // if (rgbs != null) data.Rgbs = rgbs.DataSpan.ToArray().AsMemory();
        
        if (akci != null) data.CelInfoRaw = akci.DataMemory;
        if (akcd != null) data.CelData    = akcd.DataMemory;
        if (aksq != null) data.Sequence   = aksq.DataMemory;
        if (rgbs != null) data.Rgbs       = rgbs.DataMemory;
        
        if (akpl != null)
        {
            data.Palette = akpl.DataMemory;
            data.AkplSize = (uint)akpl.DataLength;
        }

        if (akof != null) ParseAKOF(data, akof);
        if (akci != null) ParseAKCI(data, akci);

        if (akch != null)
        {
            data.ChoreData = akch.DataMemory;
            data.ChoreOffsets = akch.DataSpan.ReadU16Table();
        }
        if (akfo != null) data.FrameOffsets = akfo.DataSpan.ReadU16Table();

        ResolvePalette(data, globalPalette);

        return data;
    }
    
    /// <summary>
    /// The LFLF whose palettes the costume in <paramref name="akosBlock"/> is drawn in: the room it's kept in, or the one the
    /// scripts show it in when that's another (<see cref="RoomPalettes.ShownIn"/>).
    /// </summary>
    public static ScummBlock PaletteRoom(ScummBlock akosBlock)
    {
        if (akosBlock?.Parent is not { } own) return null;
        var palettes = RoomPalettes.For(akosBlock);
        return palettes.ShownIn(RoomActors.CostumeNumber(akosBlock)) is int room && palettes.Room(room) is { } shown ? shown : own;
    }

    public static void UpdatePaletteOnly(AkosData data, ScummBlock akosBlock, int paletteIndex)
    {
        ScummColor[] targetPalette = null;

        var roomBlock = PaletteRoom(akosBlock)?.FindChild(ScummTag.ROOM);
        if (roomBlock != null)
        {
            var palsBlock = roomBlock.FindChild(ScummTag.PALS);
            var wrapBlock = palsBlock?.FindChild(ScummTag.WRAP);
            var apals = wrapBlock?.FindChildrenRecursive(ScummTag.APAL);

            if (apals != null && apals.Count > 0)
            {
                var chosenApal = apals[Math.Clamp(paletteIndex, 0, apals.Count - 1)];
                targetPalette = ScummDecoders.ExtractPalette(chosenApal);
            }
        }

        ResolvePalette(data, targetPalette);
    }
    
    private static void ResolvePalette(AkosData data, ScummColor[] globalPalette)
    {
        data.ResolvedColors = new ScummColor[256];
        // for (int i = 0; i < 256; i++) data.ResolvedColors[i] = new ScummColor(1, 0, 1, 1); // debug pink

        if (data.IsPassthroughPalette)
        {
            // AKCD bytes index the room palette directly — copy it straight through
            if (globalPalette != null)
            {
                int limit = Math.Min(256, globalPalette.Length);
                for (int i = 0; i < limit; i++)
                    data.ResolvedColors[i] = globalPalette[i];
            }
            // Transparent index for passthrough costumes is always 255
            data.ResolvedColors[255] = new ScummColor(0, 0, 0, 0);
            return;
        }

        // --- Local-index costume ---
        var akplSpan = data.Palette.Span;

        if (!data.Rgbs.IsEmpty)
        {
            // RGBS present: local index i → direct RGB values.
            // Map into the global slots so the shader finds them at globalIdx.
            var rgbSpan = data.Rgbs.Span;
            for (int i = 0; i < akplSpan.Length; i++)
            {
                int globalIdx = akplSpan[i];
                int rIdx      = i * 3;
                if (rIdx + 2 < rgbSpan.Length)
                {
                    data.ResolvedColors[globalIdx] = new ScummColor(
                        rgbSpan[rIdx    ] / 255f,
                        rgbSpan[rIdx + 1] / 255f,
                        rgbSpan[rIdx + 2] / 255f,
                        1.0f);
                }
            }
        }
        else if (globalPalette != null)
        {
            // No RGBS: fall back to the room palette
            int limit = Math.Min(256, globalPalette.Length);
            for (int i = 0; i < limit; i++)
                data.ResolvedColors[i] = globalPalette[i];
        }
        // Not slot 0 made see-through: these are global colours, and a local-index costume's see-through colour is local 0,
        // left out by its index before the AKPL is looked at. Global 0 is the palette's black, which a costume can draw
        // (costume 318's outlines are local 1 → global 0): made see-through, its cels exported with gaps for outlines.
    }

    private static void ParseAKHD(AkosData data, ScummBlock block)
    {
        block.GetMetadataItem(ScummMeta.AKHD.VersionNo, out var versionNumber);
        block.GetMetadataItem(ScummMeta.AKHD.Codec, out var celCompressionCodec);
        block.GetMetadataItem(ScummMeta.AKHD.CelsCount, out var celsCount);
        block.GetMetadataItem(ScummMeta.AKHD.Flags, out var flags);
        block.GetMetadataItem(ScummMeta.AKHD.ChoreCount, out var choreCount);
        block.GetMetadataItem(ScummMeta.AKHD.LayerCount, out var layerCount);

        data.Header = new AkosHeader
        {
            VersionNumber = (ushort)versionNumber,
            CelCompressionCodec = (ushort)celCompressionCodec,
            CelsCount = (ushort)celsCount,
            CostumeFlags = (ushort)flags,
            ChoreCount = (ushort)choreCount,
            LayerCount = (ushort)layerCount
        };
    }

    private static void ParseAKOF(AkosData data, ScummBlock block)
    {
        int count = block.DataLength / 6;
        data.CelOffsets = new AkosOffset[count];
        var span = block.DataSpan;
        for (int i = 0; i < count; i++)
        {
            data.CelOffsets[i] = new AkosOffset
            {
                AkcdOffset = span.U32LE(i * 6),
                AkciOffset = span.U16LE(i * 6 + 4),
            };
        }
    }

    /// <summary>
    /// One info entry per cel, read through the cel's AKOF offset: AKCI entries are shared between
    /// cels, so AKCI usually has fewer entries than there are cels.
    /// </summary>
    /// <summary>
    /// A cel info entry: width and height, then offset and move. Entries overlap, and the last ones
    /// may be cut short by the end of AKCI: costumes that place cels explicitly (DrawMany, as the
    /// engine then reads only the size) pack them 4 bytes apart. Missing fields read as 0.
    /// </summary>
    public static AkosCelInfo? ReadCelInfo(ReadOnlySpan<byte> akci, int o)
    {
        if (o < 0 || o + 4 > akci.Length) return null;
        return new AkosCelInfo
        {
            Width = akci.U16LE(o + 0),
            Height = akci.U16LE(o + 2),
            RelX = S16OrZero(akci, o + 4),
            RelY = S16OrZero(akci, o + 6),
            MoveX = S16OrZero(akci, o + 8),
            MoveY = S16OrZero(akci, o + 10),
            is640Width = akci.U16LE(o + 0) == 640,
        };
    }

    private static short S16OrZero(ReadOnlySpan<byte> s, int at)
    {
        return at + 2 <= s.Length ? (short)s.U16LE(at) : (short)0;
    }

    private static void ParseAKCI(AkosData data, ScummBlock block)
    {
        int count = data.CelOffsets.Length;
        data.CelInfos = new AkosCelInfo[count];
        var span = block.DataSpan;
        for (int i = 0; i < count; i++)
        {
            if (ReadCelInfo(span, data.CelOffsets[i].AkciOffset) is { } ci) data.CelInfos[i] = ci;
        }
    }
}
