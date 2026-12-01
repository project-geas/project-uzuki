// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// A retail <c>XTX\0</c> texture sheet: rectangles of 32-bit pixels uploaded to PS2 GS local memory.
/// Uses <see cref="IPs2GraphicsLayout"/> from <c>WolEngine.Core</c> so decoding stays completely backend-free.
/// </summary>
public sealed class RetailSheet
{
    private const int PageBytes = 8192, TransferHeader = 32;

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

    /// <summary>Decodes rectangle <paramref name="index"/> directly as an RGBA8 <see cref="RasterImage"/> with GS alpha expansion.</summary>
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

    /// <summary>Total GS VRAM bytes uploaded across all rectangles in this sheet.</summary>
    public int MemoryBytes => _memory.Length;

    private static int Word(byte[] data, int at) => BitConverter.ToInt32(data, at);
    private static int Half(byte[] data, int at) => BitConverter.ToUInt16(data, at);
}
