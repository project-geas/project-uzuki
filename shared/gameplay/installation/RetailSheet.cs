// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A retail <c>XTX\0</c> texture sheet: rectangles of 32-bit pixels uploaded to PS2 GS local memory,
/// and the decoded RGBA8 pictures read back from those pages.
/// </summary>
public sealed partial class RetailSheet
{
    private const int PageBytes = 8192, BlockBytes = 256, TransferHeader = 32;

    public readonly record struct RectangleEntry(int Width, int BufferWidth, int Height, int WordOffset, int PacketLength, int PacketOffset);

    private readonly IPs2GraphicsLayout _layout;
    private readonly byte[] _memory;

    public RectangleEntry[] Rectangles { get; }

    public RetailSheet(byte[] file, IPs2GraphicsLayout layout)
    {
        _layout = layout;
        if (file.Length < 0x14 || file[0] != 'X' || file[1] != 'T' || file[2] != 'X' || file[3] != 0)
            throw new InvalidDataException("The texture is not a retail 'XTX' container.");
        if (Word(file, 4) != file.Length)
            throw new InvalidDataException("The texture's size does not match its container.");
        int count = Word(file, 8);
        var rects = new RectangleEntry[count];
        var memory = Array.Empty<byte>();
        for (int index = 0; index < count; index++)
        {
            int at = 0x10 + 20 * index;
            if (at + 20 > file.Length)
                throw new InvalidDataException("The texture's rectangle table runs past its container.");
            int width = Half(file, at), bufferWidth = Half(file, at + 2), height = Half(file, at + 4);
            if (bufferWidth == 0) bufferWidth = (width + 63) / 64;
            int wordOffset = Word(file, at + 8);
            int offset = wordOffset * 4;
            int packetLength = Word(file, at + 12);
            int packet = Word(file, at + 16);
            if (width <= 0 || height <= 0 || packet + TransferHeader + width * height * 4 > file.Length)
                throw new InvalidDataException("A rectangle of the texture is outside its container.");
            if (offset % PageBytes != 0)
                throw new InvalidDataException("A rectangle of the texture does not land on a page.");
            rects[index] = new RectangleEntry(width, bufferWidth, height, wordOffset, packetLength, packet);
            var uploaded = layout.Upload(
                layout.FormatCt32,
                bufferWidth,
                width,
                height,
                file[(packet + TransferHeader)..(packet + TransferHeader + width * height * 4)],
                memory,
                offset);
            if (uploaded.Length == 0)
                throw new InvalidDataException($"A rectangle of the texture ({width} by {height}, in a buffer of {bufferWidth} units) is not a valid upload.");
            memory = uploaded;
        }
        Rectangles = rects;
        _memory = memory;
    }

    /// <summary>Decodes rectangle <paramref name="index"/> directly as an RGBA8 <see cref="RasterImage"/> with GS alpha expansion.</summary>
    public RasterImage DecodeRectangle32(int index, byte[] file)
    {
        var rect = Rectangles[index];
        int src = rect.PacketOffset + TransferHeader;
        var rgba = new byte[rect.Width * rect.Height * 4];
        for (int i = 0; i < rect.Width * rect.Height; i++)
        {
            int s = src + i * 4;
            int d = i * 4;
            rgba[d] = file[s];
            rgba[d + 1] = file[s + 1];
            rgba[d + 2] = file[s + 2];
            rgba[d + 3] = PS2Gs.ExpandAlpha(file[s + 3]);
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
    /// Decodes a standard 8-bit palettized UI/portrait <c>XTX\0</c> sheet
    /// (<c>bw=8</c>, width &gt;= 80, where page 0..N hold PSMT8 pixels and page 1 at <c>0x2000</c> holds the 256-color CSM1 CLUT).
    /// </summary>
    public RasterImage? DecodeStandardPsmt8(IPs2GraphicsLayout layout)
    {
        if (Rectangles.Length == 0) return null;
        var rect = Rectangles[0];
        if (rect.BufferWidth <= 0 || rect.Width < 80 || rect.Height <= 0) return null;
        return DecodePsmt8(layout, 0, rect.BufferWidth * 2, 128, rect.Height * 2, 0x2000);
    }

    /// <summary>Total GS VRAM bytes uploaded across all rectangles in this sheet.</summary>
    public int MemoryBytes => _memory.Length;

    private static int Word(byte[] data, int at) => BitConverter.ToInt32(data, at);
    private static int Half(byte[] data, int at) => BitConverter.ToUInt16(data, at);
}
