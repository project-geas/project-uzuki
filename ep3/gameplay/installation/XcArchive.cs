// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Decompresses Xenosaga Episode III <c>Xc\x01</c> containers:
/// <list type="bullet">
///   <item><c>Xc\x01\x00</c>: uncompressed body starting at offset <c>0x40</c>.</item>
///   <item><c>Xc\x01\x03</c>: 8-bit MSB-first flag LZSS (3-byte matches) starting at offset <c>0x10</c> (<c>evt/*.xep</c>).</item>
///   <item><c>Xc\x01\x04</c>: variable-bitstream LZSS (<c>1</c>=literal, <c>01</c>=2-byte short match, <c>00</c>=3-byte long match) starting at offset <c>0x40</c> (<c>mdl/**/*.map</c>, <c>*.chr</c>).</item>
/// </list>
/// </summary>
public static class XcArchive
{
    public static bool IsXc(ReadOnlySpan<byte> data) =>
        data.Length >= 16 && data[0] == (byte)'X' && data[1] == (byte)'c' && data[2] == 0x01 && (data[3] is 0x00 or 0x03 or 0x04);

    public static byte[] Decompress(byte[] data)
    {
        if (!IsXc(data))
            throw new InvalidDataException("Not a valid 'Xc\\x01' container.");

        byte mode = data[3];
        int uncompressedSize = BitConverter.ToInt32(data, 4);
        if (uncompressedSize < 0)
            throw new InvalidDataException("Xc container has a negative uncompressed size.");

        if (mode == 0x00)
        {
            if (0x40 + uncompressedSize > data.Length)
                throw new InvalidDataException("Uncompressed Xc\\x01\\x00 payload is truncated.");
            var raw = new byte[uncompressedSize];
            Buffer.BlockCopy(data, 0x40, raw, 0, uncompressedSize);
            return raw;
        }

        if (mode == 0x03)
            return DecompressMode3(data, 0x10, uncompressedSize);

        return DecompressMode4(data, 0x40, uncompressedSize);
    }

    private static byte[] DecompressMode3(byte[] data, int srcStart, int uncompressedSize)
    {
        var output = new byte[uncompressedSize];
        int src = srcStart;
        int dst = 0;

        while (src < data.Length && dst < uncompressedSize)
        {
            byte flags = data[src++];
            for (int bit = 0; bit < 8 && dst < uncompressedSize && src < data.Length; bit++)
            {
                if ((flags & (0x80 >> bit)) != 0)
                {
                    output[dst++] = data[src++];
                }
                else
                {
                    if (src + 2 >= data.Length)
                        throw new InvalidDataException("Truncated LZSS match in Xc\\x01\\x03 container.");
                    int length = data[src] + 1;
                    int dist = (data[src + 1] | (data[src + 2] << 8)) + 1;
                    src += 3;
                    CopyMatch(output, ref dst, dist, length, uncompressedSize);
                }
            }
        }

        if (dst != uncompressedSize)
            throw new InvalidDataException($"Xc\\x01\\x03 produced {dst} bytes, expected {uncompressedSize}.");
        return output;
    }

    private static byte[] DecompressMode4(byte[] data, int srcStart, int uncompressedSize)
    {
        var output = new byte[uncompressedSize];
        int src = srcStart;
        int dst = 0;
        int bitBuf = 0;
        int bitCount = 0;

        int NextBit()
        {
            if (bitCount == 0)
            {
                if (src >= data.Length) throw new InvalidDataException("Truncated bitstream in Xc\\x01\\x04 container.");
                bitBuf = data[src++];
                bitCount = 8;
            }
            int bit = (bitBuf >> 7) & 1;
            bitBuf = (bitBuf << 1) & 0xff;
            bitCount--;
            return bit;
        }

        while (dst < uncompressedSize)
        {
            if (NextBit() == 1)
            {
                if (src >= data.Length) throw new InvalidDataException("Truncated literal in Xc\\x01\\x04 container.");
                output[dst++] = data[src++];
            }
            else if (NextBit() == 1)
            {
                if (src + 1 >= data.Length) throw new InvalidDataException("Truncated short match in Xc\\x01\\x04 container.");
                byte b0 = data[src++];
                byte b1 = data[src++];
                int length = (b0 >> 4) + 3;
                int dist = (((b0 & 0x0f) << 8) | b1) + 1;
                CopyMatch(output, ref dst, dist, length, uncompressedSize);
            }
            else
            {
                if (src + 2 >= data.Length) throw new InvalidDataException("Truncated long match in Xc\\x01\\x04 container.");
                byte b0 = data[src++];
                byte b1 = data[src++];
                byte b2 = data[src++];
                int length = b0 + 1;
                int dist = (b1 | (b2 << 8)) + 1;
                CopyMatch(output, ref dst, dist, length, uncompressedSize);
            }
        }

        return output;
    }

    private static void CopyMatch(byte[] output, ref int dst, int dist, int length, int limit)
    {
        if (dist <= 0 || dist > dst)
            throw new InvalidDataException($"Invalid LZSS back-reference dist={dist} at dst={dst}.");
        for (int i = 0; i < length && dst < limit; i++)
        {
            output[dst] = output[dst - dist];
            dst++;
        }
    }
}
