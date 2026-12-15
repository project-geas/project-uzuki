// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Text;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// Parses retail string tables such as <c>yosikawa/MainMenu.txd</c>: a flat table of little-endian 32-bit byte
/// offsets followed by NUL-terminated strings.
/// </summary>
public static class MenuText
{
    public static string[] Parse(byte[] raw)
    {
        if (raw.Length < 4)
            throw new InvalidDataException("The retail menu string table is empty.");

        int firstOffset = BitConverter.ToInt32(raw, 0);
        if (firstOffset < 4 || firstOffset > raw.Length || (firstOffset & 3) != 0)
            throw new InvalidDataException("The retail menu string table header is malformed.");

        int count = firstOffset / 4;
        var strings = new string[count];
        for (int i = 0; i < count; i++)
        {
            int offset = BitConverter.ToInt32(raw, i * 4);
            if (offset < firstOffset || offset >= raw.Length)
            {
                strings[i] = "";
                continue;
            }
            int end = Array.IndexOf<byte>(raw, 0, offset);
            if (end < 0) end = raw.Length;
            strings[i] = Encoding.Latin1.GetString(raw, offset, end - offset);
        }
        return strings;
    }
}
