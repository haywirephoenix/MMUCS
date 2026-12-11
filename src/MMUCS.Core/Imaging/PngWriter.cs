using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace MMUCS.Core.Imaging;

/// <summary>
/// Minimal dependency-free RGBA8 PNG encoder so Core can export without a graphics library.
/// </summary>
public static class PngWriter
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void Write(Stream output, int width, int height, ReadOnlySpan<byte> rgba) => Write(output, width, height, rgba, alpha: true);

    /// <summary>
    /// Writes <paramref name="rgba"/> as an RGB PNG, its alpha left out: for programs that read only colour, or mishandle
    /// alpha (waifu2x-ncnn-vulkan scrambles a big picture that has it).
    /// </summary>
    public static void WriteRgb(Stream output, int width, int height, ReadOnlySpan<byte> rgba) => Write(output, width, height, rgba, alpha: false);

    private static void Write(Stream output, int width, int height, ReadOnlySpan<byte> rgba, bool alpha)
    {
        output.Write(Signature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = (byte)(alpha ? 6 : 2);  // colour type RGBA or RGB
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // adaptive filtering
        ihdr[12] = 0; // no interlace
        WriteChunk(output, "IHDR", ihdr);

        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
            {
                int stride = width * 4;
                var rgb = alpha ? null : new byte[width * 3];
                for (int y = 0; y < height; y++)
                {
                    z.WriteByte(0); // filter: none
                    var row = rgba.Slice(y * stride, stride);
                    if (alpha) { z.Write(row); continue; }
                    for (int x = 0; x < width; x++) (rgb[x * 3], rgb[x * 3 + 1], rgb[x * 3 + 2]) = (row[x * 4], row[x * 4 + 1], row[x * 4 + 2]);
                    z.Write(rgb);
                }
            }
            WriteChunk(output, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        }

        WriteChunk(output, "IEND", []);
    }

    /// <summary>
    /// Writes an 8-bit indexed PNG: <paramref name="indices"/> is width × height palette indices and
    /// <paramref name="paletteRgb"/> 256 RGB triplets. Keeps the original indices, so palette effects
    /// can still be applied to the image later. <paramref name="alpha"/>, when given, is each palette
    /// entry's opacity (a tRNS chunk).
    /// </summary>
    public static void WriteIndexed(Stream output, int width, int height, ReadOnlySpan<byte> indices,
        ReadOnlySpan<byte> paletteRgb, CompressionLevel level = CompressionLevel.Optimal, ReadOnlySpan<byte> alpha = default)
    {
        output.Write(Signature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 3;  // colour type: indexed
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(output, "IHDR", ihdr);
        WriteChunk(output, "PLTE", paletteRgb[..Math.Min(paletteRgb.Length, 768)]);
        if (!alpha.IsEmpty) WriteChunk(output, "tRNS", alpha[..Math.Min(alpha.Length, 256)]);

        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, level, leaveOpen: true))
            {
                for (int y = 0; y < height; y++)
                {
                    z.WriteByte(0);
                    z.Write(indices.Slice(y * width, width));
                }
            }
            WriteChunk(output, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        }

        WriteChunk(output, "IEND", []);
    }

    private static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);

        Span<byte> typeBytes = stackalloc byte[4];
        Encoding.ASCII.GetBytes(type, typeBytes);
        s.Write(typeBytes);
        s.Write(data);

        uint crc = 0xFFFFFFFF;
        crc = UpdateCrc(crc, typeBytes);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFF;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        s.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
