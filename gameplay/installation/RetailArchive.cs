// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// One of the retail disc's three archive sets (XENOSAGA.0x, .1x and .2x): its parts read as one stream, the index at
/// its start naming every member. Members are addressed as the game names them under <c>data\</c>, with forward
/// slashes (<c>yajima/title_obj.xtx</c>). Every part is verified against the retail digest before any of it is read.
/// </summary>
public sealed class RetailArchive
{
    /// <summary>Each set's parts, in stream order; the first holds the index.</summary>
    private static readonly string[][] SetParts =
    {
        new[] { "XENOSAGA.00", "XENOSAGA.01", "XENOSAGA.02" },
        new[] { "XENOSAGA.10", "XENOSAGA.11", "XENOSAGA.12", "XENOSAGA.13" },
        new[] { "XENOSAGA.20", "XENOSAGA.21", "XENOSAGA.22", "XENOSAGA.23", "XENOSAGA.24" },
    };

    private readonly IPS2Disc _disc;
    private readonly string[] _parts;
    private readonly long[] _partSizes;
    private readonly Dictionary<string, (long Offset, int Size)> _members = new(StringComparer.Ordinal);

    public int Set { get; }

    public RetailArchive(IPS2Disc disc, int set)
    {
        if (set < 0 || set >= SetParts.Length) throw new ArgumentOutOfRangeException(nameof(set));
        _disc = disc;
        Set = set;
        _parts = SetParts[set];
        _partSizes = new long[_parts.Length];
        long length = 0;
        for (int i = 0; i < _parts.Length; i++) length += _partSizes[i] = disc.SizeOf(_parts[i]);
        ReadIndex(disc.ReadFile(_parts[0]), length);
    }

    /// <summary>
    /// The index: byte 0 is its own length in sectors, then entries until a zero byte. A directory entry
    /// (<c>0x80 | name length + 2</c>, levels to leave, name) becomes current; a file entry (<c>name length + 1</c>,
    /// with 0x40 when three extra bytes follow; name; 3-byte start sector; 4-byte size) is a member of it.
    /// </summary>
    private void ReadIndex(byte[] index, long length)
    {
        if (index.Length == 0 || index[0] * _disc.SectorSize > index.Length) throw new InvalidDataException("The archive index is malformed.");
        var directory = new List<string>();
        for (int at = 1; at < index.Length && index[at] != 0;)
        {
            int lead = index[at];
            if ((lead & 0x80) != 0)
            {
                int nameLength = (lead & 0x7f) - 2, up = index[at + 1];
                if (nameLength <= 0 || up > directory.Count) throw new InvalidDataException("The archive index is malformed.");
                directory.RemoveRange(directory.Count - up, up);
                directory.Add(Encoding.ASCII.GetString(index, at + 2, nameLength));
                at += 2 + nameLength;
                continue;
            }
            bool extended = (lead & 0x40) != 0;
            int length1 = (lead & 0x3f) - 1;
            if (length1 <= 0 || at + 1 + length1 + 7 > index.Length) throw new InvalidDataException("The archive index is malformed.");
            string name = Encoding.ASCII.GetString(index, at + 1, length1);
            at += 1 + length1;
            long sector = index[at] | index[at + 1] << 8 | index[at + 2] << 16;
            int size = BitConverter.ToInt32(index, at + 3);
            at += extended ? 10 : 7;
            long offset = sector * _disc.SectorSize;
            if (size < 0 || offset + size > length) throw new InvalidDataException("The archive index names data past the end of its set.");
            directory.Add(name);
            _members[string.Join('/', directory)] = (offset, size);
            directory.RemoveAt(directory.Count - 1);
        }
        if (_members.Count == 0) throw new InvalidDataException("The archive index is empty.");
    }

    public bool Contains(string path) => _members.ContainsKey(path);

    public IEnumerable<string> Paths => _members.Keys;

    /// <summary>A member's bytes, which may continue from one part into the next.</summary>
    public byte[] Read(string path)
    {
        if (!_members.TryGetValue(path, out var member)) throw new InvalidDataException($"The disc's archives have no {path}.");
        var data = new byte[member.Size];
        long offset = member.Offset;
        int written = 0;
        for (int part = 0; part < _parts.Length && written < data.Length; part++)
        {
            if (offset >= _partSizes[part]) { offset -= _partSizes[part]; continue; }
            int count = (int)Math.Min(data.Length - written, _partSizes[part] - offset);
            _disc.Read(_parts[part], offset, count).CopyTo(data, written);
            written += count;
            offset = 0;
        }
        return data;
    }
}
