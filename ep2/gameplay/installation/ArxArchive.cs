// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// The ARX container the retail disc wraps its models, textures and scene data in. The container is the magic
/// <c>ARX\0</c>, the size of the data it holds, the size of the container itself, a flag word, and then a compressed
/// stream: thirty seed words the stream's matches refer to, and the stream itself.
/// </summary>
public static class ArxArchive
{
    public const uint Magic = 0x00585241;
    private const int StreamStart = 0x88;
    private const int SeedWords = 30;
    private const int Scratch = 0x80;

    public static bool IsArchive(ReadOnlySpan<byte> data) => data.Length >= 4 && Word(data, 0) == Magic;

    public static int UnpackedSize(ReadOnlySpan<byte> data)
    {
        if (!IsArchive(data)) throw new InvalidDataException("The file is not an ARX container.");
        return (int)Word(data, 4);
    }

    public static byte[] Extract(byte[] data)
    {
        if (!IsArchive(data)) return data;
        if (data.Length < StreamStart) throw new InvalidDataException("The ARX container is truncated.");
        if (Word(data, 0xc) != 0) throw new InvalidDataException("The ARX container carries a flag this game does not use.");
        int unpacked = (int)Word(data, 4);
        int packed = (int)Word(data, 8);
        if (unpacked < 0 || packed < 0) throw new InvalidDataException("The ARX container has a negative size.");
        int streamEnd = Math.Min(data.Length, StreamStart + (packed & ~3));

        byte[] dictionary = new byte[Scratch + Math.Max(0, streamEnd - StreamStart)];
        for (int word = 0; word < SeedWords; word++)
            data.AsSpan(0x10 + word * 4, 4).CopyTo(dictionary.AsSpan(word * 4, 4));

        byte[] output = new byte[unpacked];
        byte[] source = data;
        int cursor = StreamStart;
        uint buffer = 0;
        int remaining = 0;
        int written = 0;
        bool copied = false;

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
            output[written++] = (byte)(word >> 8);
            output[written++] = (byte)(word >> 16);
            output[written++] = (byte)(word >> 24);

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

    private static uint Word(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
}
