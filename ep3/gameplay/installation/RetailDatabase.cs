// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wol.Games.Saga3.Installation;

/// <summary>One unpacked sub-section from a retail count+offset/size <c>.bin</c> container (<c>DBC.bin</c>, <c>MVtext.bin</c>, <c>SegmentFileData.bin</c>).</summary>
public readonly record struct RetailBinChunk(int Index, int Offset, int Size, string Magic);

/// <summary>
/// Parses Xenosaga Episode III's retail menu/database/battle data containers (<c>mnu/us/DBC.bin</c>,
/// <c>mnu/us/SegmentFileData.bin</c>, <c>mnu/us/MVtext.bin</c>, <c>mnu/us/synopsis.txd</c>, <c>bat/us/batdat.bin</c>)
/// directly from the verified retail disc archives.
/// </summary>
public static class RetailDatabase
{
    /// <summary>Unpacks a retail <c>count + (offset, size)[]</c> container (<c>DBC.bin</c>, <c>MVtext.bin</c>, <c>SegmentFileData.bin</c>).</summary>
    public static RetailBinChunk[] ParseOffsetSizeBin(byte[] data)
    {
        if (data.Length < 12)
            throw new InvalidDataException("Retail .bin container is too small.");
        int count = BitConverter.ToInt32(data, 0);
        if (count <= 0 || count > 256 || 4 + count * 8 > data.Length)
            throw new InvalidDataException($"Invalid retail .bin chunk count {count}.");

        var chunks = new RetailBinChunk[count];
        for (int i = 0; i < count; i++)
        {
            int off = BitConverter.ToInt32(data, 4 + i * 8);
            int size = BitConverter.ToInt32(data, 8 + i * 8);
            if (off < 0 || size < 0 || off + size > data.Length)
                throw new InvalidDataException($"Retail .bin chunk {i} (off=0x{off:x}, size=0x{size:x}) out of bounds.");
            string magic = size >= 3 ? Encoding.ASCII.GetString(data, off, Math.Min(4, size)).TrimEnd('\0') : "";
            chunks[i] = new RetailBinChunk(i, off, size, magic);
        }
        return chunks;
    }

    /// <summary>Parses a headerless offset-table <c>.txd</c> string list (<c>mnu/us/synopsis.txd</c>).</summary>
    public static string[] ParseOffsetOnlyTxd(byte[] data)
    {
        if (data.Length < 8)
            throw new InvalidDataException("Retail offset-only .txd is too small.");
        int firstOffset = BitConverter.ToInt32(data, 0);
        if (firstOffset < 4 || (firstOffset % 4) != 0 || firstOffset > data.Length)
            throw new InvalidDataException($"Invalid offset-only .txd table boundary 0x{firstOffset:x}.");

        int count = firstOffset / 4;
        var strings = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int off = BitConverter.ToInt32(data, i * 4);
            if (off < firstOffset || off >= data.Length) continue;
            int end = off;
            while (end < data.Length && data[end] != 0) end++;
            strings.Add(Encoding.UTF8.GetString(data, off, end - off));
        }
        return strings.ToArray();
    }

    /// <summary>Parses <c>bat/us/batdat.bin</c> (<c>sectionCount, fileSize, offsets[]</c>) into section byte slices.</summary>
    public static byte[][] ParseBattleData(byte[] data)
    {
        if (data.Length < 12)
            throw new InvalidDataException("batdat.bin is too small.");
        int count = BitConverter.ToInt32(data, 0);
        int declaredSize = BitConverter.ToInt32(data, 4);
        if (count <= 0 || count > 128 || 8 + count * 4 > data.Length || declaredSize > data.Length)
            throw new InvalidDataException($"Invalid batdat.bin header (count={count}, size={declaredSize}).");

        var offsets = new int[count];
        for (int i = 0; i < count; i++)
            offsets[i] = BitConverter.ToInt32(data, 8 + i * 4);

        var sections = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int start = offsets[i];
            int end = i + 1 < count ? offsets[i + 1] : declaredSize;
            if (start < 0 || end < start || end > data.Length)
                throw new InvalidDataException($"batdat.bin section {i} out of bounds.");
            sections[i] = data[start..end];
        }
        return sections;
    }

    /// <summary>Extracts readable null-terminated English text entries from a <c>DBF</c> / <c>MVD</c> / <c>SEG</c> chunk.</summary>
    public static string[] ExtractAsciiStrings(byte[] data, int offset, int size, int minLength = 4)
    {
        var results = new List<string>();
        int end = Math.Min(data.Length, offset + size);
        int i = offset;
        while (i < end)
        {
            if (data[i] >= 0x20 && data[i] < 0x7f)
            {
                int start = i;
                while (i < end && ((data[i] >= 0x20 && data[i] < 0x7f) || data[i] == '\n' || data[i] == '\r'))
                    i++;
                if (i < end && data[i] == 0 && i - start >= minLength)
                {
                    string s = Encoding.ASCII.GetString(data, start, i - start).Trim();
                    if (s.Length >= minLength)
                        results.Add(s);
                }
            }
            i++;
        }
        return results.ToArray();
    }
}
