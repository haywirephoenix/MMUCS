using System;
using System.Threading;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Imaging;

namespace MMUCS.Core.Scumm;


public static class RoomDecoders
{
    public readonly struct RoomInfo(int totalPalettes, int defaultPaletteIndex)
    {
        public int TotalPalettes { get; } = totalPalettes;
        public int DefaultPaletteIndex { get; } = defaultPaletteIndex;
    }

    public static bool TryGetRoomInfo(ScummBlock rmhdBlock, ScummBlock roomBlock, out RoomInfo info)
    {
        info = default;
        if (rmhdBlock == null || roomBlock == null) return false;

        var palsBlock = roomBlock.FindChild(ScummTag.PALS);
        var wrapBlock = palsBlock?.FindChild(ScummTag.WRAP);
        var apals = wrapBlock?.FindChildrenRecursive(ScummTag.APAL);
    
        int totalPalettes = apals?.Count ?? 0;
        
        int defaultPaletteIndex = 0; 
        defaultPaletteIndex = Math.Clamp(defaultPaletteIndex, 0, Math.Max(0, totalPalettes - 1));

        info = new RoomInfo(totalPalettes, defaultPaletteIndex);
        return true;
    }
    
    public static bool DecodeBackgroundImage(
        int roomId,
        ScummBlock _rmhdBlock,
        ScummBlock _roomBlock,
        int paletteIndex,
        CancellationToken token,
        out RgbaImage backgroundImage,
        out byte[] indexedPixels,
        out int outPitch,
        out ReadOnlySpan<byte> _roomPalette,
        bool generateImage = false)
    {
        backgroundImage = null;
        indexedPixels = null;
        outPitch = 0;
        _roomPalette = null;

        var rmhd = _rmhdBlock;
        if (rmhd == null) return false;
    
        var smap = _roomBlock.FindChildRecursive(ScummTag.SMAP);
        if (smap == null) return false;

        // Decode the raw SMAP bytes
        var rmhdSpan = rmhd.DataSpan;
        int width = (int)rmhdSpan.U32LE(4);
        int height = (int)rmhdSpan.U32LE(8);

        // Transparent strips leave the room's transparent colour unpainted, as the engine does.
        int transparentIndex = (int)rmhdSpan.U32LE(20);
        if (!ScummDecoders.TryDecodeSmapBlock(smap, width, height, token, out byte[] flatBuffer, out int pitch, transparentIndex))
            return false;
    
        outPitch = pitch;
        indexedPixels = flatBuffer;

        var apals = _roomBlock.FindChild(ScummTag.PALS)?.FindChild(ScummTag.WRAP)?.FindChildrenRecursive(ScummTag.APAL);
        if (apals != null && apals.Count > 0)
        {
            int clampedIdx = Math.Clamp(paletteIndex, 0, apals.Count - 1);
            _roomPalette = apals[clampedIdx].DataSpan;
        }

        if (!generateImage) 
            return true; 
    
        var tempSurface = new IndexedSurface
        {
            Width = width,
            Height = height,
            Pitch = pitch,
            Pixels = flatBuffer
        };

        var (_, resolvedImage) = ResolveImageAndPalette(_roomBlock, rmhd, tempSurface, paletteIndex);
        backgroundImage = resolvedImage;

        return (backgroundImage != null);
    }
    
    /// <summary>
    /// A background made of two screens side by side, each in its own palette: the palette its right one is in (256 RGB
    /// triples) and the x it starts at, or null. COMI's banjo duel (room 25) is the one: its left screen is in palette 0,
    /// its right in palette 1, which script 216 switches to when it shows it.
    /// </summary>
    public static (byte[] Palette, int FromX)? SecondHalf(ScummBlock room)
    {
        if (room?.Offset != 45980903) return null;
        var apals = room.FindChild(ScummTag.PALS)?.FindChild(ScummTag.WRAP)?.FindChildrenRecursive(ScummTag.APAL);
        return apals is { Count: > 1 } ? (apals[1].DataSpan.ToArray(), 640) : null;
    }

    public static (byte[] paletteBytes, RgbaImage image) ResolveImageAndPalette(ScummBlock room, ScummBlock rmhd, IndexedSurface surface, int paletteIndex)
    {
        var apals = room.FindChild(ScummTag.PALS)?.FindChild(ScummTag.WRAP)?.FindChildrenRecursive(ScummTag.APAL);
        if (apals == null || apals.Count == 0) return (null, null);

        int idx = Math.Clamp(paletteIndex, 0, apals.Count - 1);
        byte[] paletteBytes = apals[idx].DataSpan.ToArray();
    
        RgbaImage image;
        if (SecondHalf(room) is var (right, from))
        {
            int transparentIndex = (int)rmhd.DataSpan.U32LE(20);
            image = ScummImageUtils.CreateImageDualPalette(
                surface.Pixels, surface.Width, surface.Height, surface.Pitch, apals[0].DataSpan, right, from, (byte)transparentIndex);
        }
        else
        {
            image = ScummImageUtils.CreateImage(surface.Pixels, surface.Width, surface.Height, surface.Pitch, paletteBytes);
        }

        return (paletteBytes, image);
    }
}