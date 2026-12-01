// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Text;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Parses retail <c>.txd</c> string tables (e.g. <c>mnu/us/menutext.txd</c>): a little-endian uint32 string count,
/// followed by that many uint32 byte offsets into the file's NUL-terminated strings.
/// </summary>
public static class MenuText
{
    public static string[] Parse(byte[] data)
    {
        if (data.Length < 4) throw new InvalidDataException("The TXD table is truncated.");
        int count = BitConverter.ToInt32(data, 0);
        if (count < 0 || 4 + count * 4 > data.Length)
            throw new InvalidDataException("The TXD table header is malformed.");

        var strings = new string[count];
        for (int i = 0; i < count; i++)
        {
            int offset = BitConverter.ToInt32(data, 4 + i * 4);
            if (offset < 0 || offset >= data.Length)
                throw new InvalidDataException($"TXD string {i} offset {offset} is out of bounds.");
            int end = Array.IndexOf<byte>(data, 0, offset);
            if (end < 0) end = data.Length;
            strings[i] = Encoding.Latin1.GetString(data, offset, end - offset);
        }
        return strings;
    }
}
