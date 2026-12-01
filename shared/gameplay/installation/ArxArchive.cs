// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// The ARX container the retail disc wraps its models, textures and scene data in. The container is the magic
/// <c>ARX\0</c>, the size of the data it holds, the size of the container itself, a flag word, and then a compressed
/// stream: thirty seed words the stream's matches refer to, and the stream itself.
/// </summary>
/// <remarks>
/// The retail executable extracts the container with <c>xglArxExtract</c> (0x2185a8 in <c>SLUS_204.69</c>), which reads
/// a bit stream of 32-bit words: a zero bit is a literal word, and a one bit starts a match whose offset is a unary run
/// of one bits followed by a payload of the same length, counted from the dictionary the container carries. This is an
/// independent implementation of that format.
/// </remarks>
public static class ArxArchive
{
    /// <summary>The container's magic, 'ARX\0' as a little-endian word.</summary>
    public const uint Magic = 0x00585241;

    /// <summary>Where the compressed stream starts: the header, then the seed words the matches refer to.</summary>
    private const int StreamStart = 0x88;

    /// <summary>The seed words the container carries, copied into the dictionary before the stream is read.</summary>
    private const int SeedWords = 30;

    /// <summary>Where the stream is copied when the output catches up with it, past the seed words.</summary>
    private const int Scratch = 0x80;

    /// <summary>Whether the data is an ARX container.</summary>
    public static bool IsArchive(ReadOnlySpan<byte> data) => data.Length >= 4 && Word(data, 0) == Magic;

    /// <summary>The size the container says its data has.</summary>
    public static int UnpackedSize(ReadOnlySpan<byte> data)
    {
        if (!IsArchive(data)) throw new InvalidDataException("The file is not an ARX container.");
        return (int)Word(data, 4);
    }

    /// <summary>
    /// A retail file's bytes: the container's data when the file is an ARX container, and the file itself when the
    /// retail kept it uncompressed in the archive. The disc's files are verified against the retail digest before they
    /// are read, so a file that is not a container is one the retail stored as it is. The container's own sizes are
    /// checked against what it holds, and its data is exactly as long as the container says.
    /// </summary>
    /// <param name="data">The member's bytes, as the archive holds them.</param>
    public static byte[] Extract(byte[] data)
    {
        if (!IsArchive(data)) return data;
        if (data.Length < StreamStart) throw new InvalidDataException("The ARX container is truncated.");
        if (Word(data, 0xc) != 0) throw new InvalidDataException("The ARX container carries a flag this game does not use.");
        int unpacked = (int)Word(data, 4);
        int packed = (int)Word(data, 8);
        if (unpacked < 0 || packed < 0) throw new InvalidDataException("The ARX container has a negative size.");
        // The packed size counts the whole container, so the stream ends where the container does.
        int streamEnd = Math.Min(data.Length, StreamStart + (packed & ~3));

        // The dictionary: the container's seed words, and past them the space the stream is copied into.
        byte[] dictionary = new byte[Scratch + Math.Max(0, streamEnd - StreamStart)];
        for (int word = 0; word < SeedWords; word++)
            data.AsSpan(0x10 + word * 4, 4).CopyTo(dictionary.AsSpan(word * 4, 4));

        byte[] output = new byte[unpacked];
        byte[] source = data;                              // where the stream is read from
        int cursor = StreamStart;                          // the next unread word of the stream
        uint buffer = 0;                                   // the word the bit reader is reading
        int remaining = 0;                                 // the bits left in it
        int written = 0;
        bool copied = false;                               // whether the stream has been copied into the dictionary

        while (written < unpacked)
        {
            uint word;
            if (NextBit(source, ref cursor, ref buffer, ref remaining) == 0)
            {
                word = Word(source, cursor);
                cursor += 4;
            }
            else
            {
                // A match: a run of one bits, then as many payload bits, counted from the dictionary.
                uint offset = 0;
                int count = 1;
                while (NextBit(source, ref cursor, ref buffer, ref remaining) == 1)
                {
                    offset += 1u << count;
                    count++;
                }
                offset += ReadBits(source, ref cursor, ref buffer, ref remaining, count);
                if ((offset + 1) * 4 > dictionary.Length) throw new InvalidDataException("The ARX container names a word it does not hold.");
                word = Word(dictionary, (int)offset * 4);
            }
            output[written++] = (byte)word;
            if (written < unpacked) output[written++] = (byte)(word >> 8);
            if (written < unpacked) output[written++] = (byte)(word >> 16);
            if (written < unpacked) output[written++] = (byte)(word >> 24);

            // Once the output has caught up with the stream, the rest of the stream is copied into the dictionary and
            // read from there, which is where the retail extractor keeps it.
            if (!copied && written < unpacked && written >= cursor)
            {
                int copy = Scratch;
                while (cursor < streamEnd)
                {
                    source.AsSpan(cursor, 4).CopyTo(dictionary.AsSpan(copy, 4));
                    cursor += 4;
                    copy += 4;
                }
                source = dictionary;
                cursor = Scratch;
                copied = true;
            }
        }
        return output;
    }

    /// <summary>The next bit of the stream, most significant first; a word is read when the reader runs out of bits.</summary>
    private static int NextBit(byte[] source, ref int cursor, ref uint buffer, ref int remaining)
    {
        if (remaining == 0)
        {
            buffer = Word(source, cursor);
            cursor += 4;
            remaining = 31;
        }
        else remaining--;
        int bit = (int)(buffer >> 31);
        buffer <<= 1;
        return bit;
    }

    /// <summary>The next bits of the stream, most significant first.</summary>
    private static uint ReadBits(byte[] source, ref int cursor, ref uint buffer, ref int remaining, int count)
    {
        uint carry = 0;
        if (remaining < count)
        {
            carry = remaining == 0 ? 0 : buffer >> (32 - remaining);
            buffer = Word(source, cursor);
            cursor += 4;
            count -= remaining;
            remaining = 32;
        }
        uint value = (carry << count) | (buffer >> (32 - count));
        buffer <<= count;
        remaining -= count;
        return value;
    }

    /// <summary>A little-endian word.</summary>
    private static uint Word(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
}
