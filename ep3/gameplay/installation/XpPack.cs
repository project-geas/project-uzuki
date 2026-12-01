// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Unpacks Xenosaga Episode III <c>Xp</c> model/map packs (<c>mdl/map/**/*.map</c>, <c>mdl/chr/**/*.chr</c>,
/// <c>mdl/wpn/**/*.wpn</c>): an <c>Xc\x01\x00</c> or <c>Xc\x01\x04</c> header naming up to 12 4-byte extensions
/// (<c>pxy</c>, <c>txy</c>, <c>id</c>, <c>xhr</c>, <c>epf</c>, ...) followed by their offset/size table and payloads.
/// </summary>
public sealed class XpPack
{
    private readonly Dictionary<string, byte[]> _entries;

    public IReadOnlyCollection<string> Extensions => _entries.Keys;

    private XpPack(Dictionary<string, byte[]> entries) => _entries = entries;

    public bool Contains(string ext) => _entries.ContainsKey(ext);

    public byte[] Get(string ext) =>
        _entries.TryGetValue(ext, out var data)
            ? data
            : throw new InvalidDataException($"XpPack has no '.{ext}' entry.");

    public static XpPack Unpack(byte[] file)
    {
        if (file.Length < 0x40 || !XcArchive.IsXc(file) || file[14] != (byte)'X' || file[15] != (byte)'p')
            throw new InvalidDataException("Not a valid Xenosaga III 'Xp' pack.");

        int count = BitConverter.ToUInt16(file, 12);
        if (count < 0 || count > 12)
            throw new InvalidDataException($"Invalid Xp entry count {count}.");

        byte[] body = XcArchive.Decompress(file);
        if (count * 8 > body.Length)
            throw new InvalidDataException("Xp offset table runs past unpacked body.");

        var entries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            int extStart = 16 + i * 4;
            int extLen = 0;
            while (extLen < 4 && file[extStart + extLen] != 0) extLen++;
            string ext = Encoding.ASCII.GetString(file, extStart, extLen);

            int offset = BitConverter.ToInt32(body, i * 8);
            int size = BitConverter.ToInt32(body, i * 8 + 4);
            if (size < 0 || offset < 0 || offset + size > body.Length)
                throw new InvalidDataException($"Xp entry '.{ext}' ({offset}..{offset + size}) is out of bounds ({body.Length}).");

            var slice = new byte[size];
            if (size > 0) Buffer.BlockCopy(body, offset, slice, 0, size);
            entries[ext] = slice;
        }

        return new XpPack(entries);
    }
}
