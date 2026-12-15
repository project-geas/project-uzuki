// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// One of Xenosaga Episode III's archive sets (<c>X3.0x</c> common on both discs, <c>X3.1x</c> on Disc 1,
/// <c>X3.2x</c> on Disc 2): its parts read as one byte stream, the delta-compressed index at its start naming every
/// member with forward slashes (<c>mnu/us/titleobj.xtx</c>, <c>cf/us/1010.sb</c>, <c>evt/s000100.xev</c>).
/// Every part is verified against the retail digest before any of it is read.
/// </summary>
public sealed class RetailArchive
{
    private static readonly string[][] SetParts =
    {
        new[] { "X3.00", "X3.01", "X3.02" },
        new[] { "X3.10", "X3.11", "X3.12", "X3.13" },
        new[] { "X3.20", "X3.21", "X3.22", "X3.23" },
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
    /// Parses the delta-compressed X3 archive index.
    /// Byte 0 is the index length in 2048-byte sectors; entries run until a zero byte.
    /// Directory entries (<c>lead &amp; 0x80 != 0</c>) carry <c>up</c> (levels to pop), <c>cmd</c> (0 for full name,
    /// else high nibble = reverse offset from the popped directory's last non-NUL byte), and replacement bytes.
    /// File entries (<c>lead &amp; 0x80 == 0</c>) carry <c>cmd</c> (delta against the previous filename in the same
    /// directory), replacement bytes, a 3-byte start sector, a 4-byte size, and 3 extra bytes when <c>0x40</c> is set.
    /// </summary>
    private void ReadIndex(byte[] index, long length)
    {
        if (index.Length == 0 || index[0] * _disc.SectorSize > index.Length)
            throw new InvalidDataException("The X3 archive index is malformed.");

        var directories = new List<string>();
        var previousFile = new List<byte>();

        for (int at = 1; at < index.Length && index[at] != 0;)
        {
            int lead = index[at];
            if ((lead & 0x80) != 0)
            {
                int recLen = lead & 0x7f;
                if (recLen < 3 || at + recLen > index.Length)
                    throw new InvalidDataException("The X3 directory record is malformed.");
                int up = index[at + 1];
                int cmd = index[at + 2];
                int rawStart = at + 3;
                int rawLen = recLen - 3;
                at += recLen;

                if (up > directories.Count)
                    throw new InvalidDataException("The X3 directory record pops past the root.");
                string popped = up > 0 ? directories[directories.Count - up] : "";
                if (up > 0) directories.RemoveRange(directories.Count - up, up);

                var buf = new List<byte>();
                if (cmd == 0)
                {
                    for (int i = 0; i < rawLen; i++) buf.Add(index[rawStart + i]);
                }
                else
                {
                    buf.AddRange(Encoding.ASCII.GetBytes(popped));
                    buf.Add(0);
                    ApplyDelta(buf, cmd, index, rawStart, rawLen);
                }

                directories.Add(ReadCString(buf));
                previousFile.Clear();
                continue;
            }

            bool extended = (lead & 0x40) != 0;
            int fileRecLen = lead & 0x3f;
            int tailLen = extended ? 10 : 7;
            if (fileRecLen < 2 || at + fileRecLen + tailLen > index.Length)
                throw new InvalidDataException("The X3 file record is malformed.");

            int fileCmd = index[at + 1];
            int fileRawStart = at + 2;
            int fileRawLen = fileRecLen - 2;
            at += fileRecLen;

            long sector = index[at] | (index[at + 1] << 8) | (index[at + 2] << 16);
            int size = BitConverter.ToInt32(index, at + 3);
            at += tailLen;

            if (fileCmd == 0)
            {
                previousFile.Clear();
                for (int i = 0; i < fileRawLen; i++) previousFile.Add(index[fileRawStart + i]);
            }
            else
            {
                ApplyDelta(previousFile, fileCmd, index, fileRawStart, fileRawLen);
            }

            string fileName = ReadCString(previousFile);
            long offset = sector * _disc.SectorSize;
            if (size < 0 || offset + size > length)
                throw new InvalidDataException($"The X3 archive index names data past the end of set {Set}: {fileName}.");

            string fullPath = directories.Count > 0 ? string.Join('/', directories) + "/" + fileName : fileName;
            _members[fullPath] = (offset, size);
        }

        if (_members.Count == 0)
            throw new InvalidDataException($"The X3 archive index for set {Set} is empty.");
    }

    private static void ApplyDelta(List<byte> buffer, int cmd, byte[] source, int rawStart, int rawLen)
    {
        int back = (cmd >> 4) & 0x0f;
        int nulIndex = buffer.IndexOf(0);
        int baseLen = nulIndex >= 0 ? nulIndex : buffer.Count;
        int start = baseLen - 1 - back;
        if (start < 0)
            throw new InvalidDataException("The X3 archive delta offset underflows the previous name.");

        for (int i = 0; i < rawLen; i++)
        {
            byte value = source[rawStart + i];
            if (start + i < buffer.Count) buffer[start + i] = value;
            else buffer.Add(value);
        }

        if (rawLen > 0 && source[rawStart + rawLen - 1] == 0 && start + rawLen < buffer.Count)
            buffer.RemoveRange(start + rawLen, buffer.Count - (start + rawLen));
    }

    private static string ReadCString(List<byte> buffer)
    {
        int nul = buffer.IndexOf(0);
        int len = nul >= 0 ? nul : buffer.Count;
        var bytes = new byte[len];
        for (int i = 0; i < len; i++) bytes[i] = buffer[i];
        return Encoding.ASCII.GetString(bytes);
    }

    public int Count => _members.Count;
    public bool Contains(string path) => _members.ContainsKey(path);
    public IEnumerable<string> Paths => _members.Keys;

    public int SizeOf(string path) =>
        _members.TryGetValue(path, out var member)
            ? member.Size
            : throw new InvalidDataException($"Archive set {Set} has no {path}.");

    /// <summary>Reads a member's bytes, spanning across split parts when required.</summary>
    public byte[] Read(string path)
    {
        if (!_members.TryGetValue(path, out var member))
            throw new InvalidDataException($"Archive set {Set} has no {path}.");
        var data = new byte[member.Size];
        long offset = member.Offset;
        int written = 0;
        for (int part = 0; part < _parts.Length && written < data.Length; part++)
        {
            if (offset >= _partSizes[part])
            {
                offset -= _partSizes[part];
                continue;
            }
            int count = (int)Math.Min(data.Length - written, _partSizes[part] - offset);
            _disc.Read(_parts[part], offset, count).CopyTo(data, written);
            written += count;
            offset = 0;
        }
        return data;
    }
}
