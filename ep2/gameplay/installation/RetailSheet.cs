// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// A retail <c>XTX\0</c> texture sheet: rectangles of 32-bit pixels uploaded to PS2 GS local memory.
/// Uses <see cref="IPs2GraphicsLayout"/> from <c>WolEngine.Core</c> so decoding stays completely backend-free.
/// </summary>
public sealed class RetailSheet
{
    private const int PageBytes = 8192, TransferHeader = 32;

    public readonly record struct RectangleEntry(int Width, int BufferWidth, int Height, int WordOffset, int PacketLength, int PacketOffset);

    private readonly byte[] _memory;
    public RectangleEntry[] Rectangles { get; }

    public RetailSheet(byte[] file, IPs2GraphicsLayout layout)
    {
        if (file.Length < 0x14 || file[0] != 'X' || file[1] != 'T' || file[2] != 'X' || file[3] != 0)
            throw new InvalidDataException("The texture is not a retail 'XTX' container.");
        if (Word(file, 4) != file.Length)
            throw new InvalidDataException("The texture's size does not match its container.");

        int count = Word(file, 8);
        int tableStart = Word(file, 12);
        if (tableStart < 0x10) tableStart = 0x10;
        Rectangles = new RectangleEntry[count];
        var memory = Array.Empty<byte>();

        for (int index = 0; index < count; index++)
        {
            int at = tableStart + 20 * index;
            if (at + 20 > file.Length)
                throw new InvalidDataException("The texture's rectangle table runs past its container.");
            int width = Half(file, at);
            int bufferWidth = Half(file, at + 2);
            int height = Half(file, at + 4);
            if (bufferWidth == 0) bufferWidth = (width + 63) / 64;
            int wordOffset = Word(file, at + 8);
            int packetLength = Word(file, at + 12);
            int packetOffset = Word(file, at + 16);
            Rectangles[index] = new RectangleEntry(width, bufferWidth, height, wordOffset, packetLength, packetOffset);

            int byteOffset = wordOffset * 4;
            if (width <= 0 || height <= 0 || packetOffset + TransferHeader + width * height * 4 > file.Length)
                throw new InvalidDataException("A rectangle of the texture is outside its container.");
            if (byteOffset % PageBytes != 0)
                throw new InvalidDataException("A rectangle of the texture does not land on a page.");

            var uploaded = layout.Upload(layout.FormatCt32, bufferWidth, width, height,
                file[(packetOffset + TransferHeader)..(packetOffset + TransferHeader + width * height * 4)],
                memory, byteOffset);
            if (uploaded.Length == 0)
                throw new InvalidDataException($"A rectangle of the texture ({width}x{height}, bw={bufferWidth}) is not a valid upload.");
            memory = uploaded;
        }

        _memory = memory;
    }

    public RasterImage DecodeRectangle32(int index, byte[] file)
    {
        var rect = Rectangles[index];
        int srcStart = rect.PacketOffset + TransferHeader;
        var rgba = new byte[rect.Width * rect.Height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = file[srcStart + i];
            rgba[i + 1] = file[srcStart + i + 1];
            rgba[i + 2] = file[srcStart + i + 2];
            rgba[i + 3] = PS2Gs.ExpandAlpha(file[srcStart + i + 3]);
        }
        return new RasterImage(rect.Width, rect.Height, RasterFormat.Rgba8, rgba);
    }

    /// <summary>Decodes a PSMT8 (8-bit palettized) sprite region from uploaded GS VRAM using <c>wol-engine</c>'s <see cref="PS2Gs"/>.</summary>
    public RasterImage? DecodePsmt8(IPs2GraphicsLayout layout, int byteOffset, int bufferWidth, int width, int height, int clutByteOffset)
    {
        if (byteOffset < 0 || clutByteOffset < 0 || byteOffset >= _memory.Length || clutByteOffset >= _memory.Length) return null;
        byte[] indices = layout.Unpack(layout.FormatT8, bufferWidth, width, height, _memory[byteOffset..]);
        int minClutBytes = Math.Max(_memory.Length - clutByteOffset, 8192);
        var clutSlice = new byte[minClutBytes];
        Buffer.BlockCopy(_memory, clutByteOffset, clutSlice, 0, _memory.Length - clutByteOffset);
        byte[] clut = layout.Unpack(layout.FormatCt32, 1, 16, 16, clutSlice);
        if (indices.Length < width * height || clut.Length < 1024) return null;
        return PS2Gs.DecodePsmt8(indices, clut, width, height, csm1Clut: true, expandAlpha: true);
    }

    /// <summary>Decodes a PSMT4 (4-bit palettized) sprite region from uploaded GS VRAM using <c>wol-engine</c>'s <see cref="PS2Gs"/>.</summary>
    public RasterImage? DecodePsmt4(IPs2GraphicsLayout layout, int byteOffset, int bufferWidth, int width, int height, int clutByteOffset)
    {
        if (byteOffset < 0 || clutByteOffset < 0 || byteOffset >= _memory.Length || clutByteOffset >= _memory.Length) return null;
        byte[] indices = layout.Unpack(layout.FormatT4, bufferWidth, width, height, _memory[byteOffset..]);
        int minClutBytes = Math.Max(_memory.Length - clutByteOffset, 8192);
        var clutSlice = new byte[minClutBytes];
        Buffer.BlockCopy(_memory, clutByteOffset, clutSlice, 0, _memory.Length - clutByteOffset);
        byte[] clut = layout.Unpack(layout.FormatCt32, 1, 8, 2, clutSlice);
        if (clut.Length < 64) return null;
        if (indices.Length >= width * height)
        {
            var packed = new byte[(width * height + 1) / 2];
            for (int i = 0; i < packed.Length; i++)
            {
                byte lo = (byte)(indices[i * 2] & 0x0f);
                byte hi = (i * 2 + 1 < width * height) ? (byte)(indices[i * 2 + 1] & 0x0f) : (byte)0;
                packed[i] = (byte)(lo | (hi << 4));
            }
            return PS2Gs.DecodePsmt4(packed, clut, width, height, expandAlpha: true);
        }
        return indices.Length >= (width * height + 1) / 2 ? PS2Gs.DecodePsmt4(indices, clut, width, height, expandAlpha: true) : null;
    }

    /// <summary>
    /// Decodes a standard 8-bit palettized Episode II UI/portrait <c>XTX\0</c> sheet
    /// (<c>bw=8</c>, width &gt;= 80, where page 0..N hold PSMT8 pixels and page 1 at <c>0x2000</c> holds the 256-color CSM1 CLUT).
    /// </summary>
    public RasterImage? DecodeStandardPsmt8(IPs2GraphicsLayout layout)
    {
        if (Rectangles.Length == 0) return null;
        var rect = Rectangles[0];
        if (rect.BufferWidth <= 0 || rect.Width < 80 || rect.Height <= 0) return null;
        return DecodePsmt8(layout, 0, rect.BufferWidth * 2, 128, rect.Height * 2, 0x2000);
    }

    public int MemoryBytes => _memory.Length;

    private static int Word(byte[] data, int at) => BitConverter.ToInt32(data, at);
    private static int Half(byte[] data, int at) => BitConverter.ToUInt16(data, at);
}
