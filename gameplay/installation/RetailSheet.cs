// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Wol.Engine.Imaging;
using Wol.Engine.Install.PS2;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A texture sheet (<c>char\pc\NAME.xtx</c>): the rectangles of 32-bit pixels the game uploads to the Graphics
/// Synthesizer's local memory, and the pictures those pages hold when a model reads them back.
/// </summary>
public sealed class RetailSheet
{
    /// <summary>The size of a page of local memory, of a block in it, and of the header a rectangle's pixels carry.</summary>
    private const int PageBytes = 8192, BlockBytes = 256, TransferHeader = 32;

    private readonly IPs2GraphicsLayout _layout;
    private readonly byte[] _memory;

    /// <summary>
    /// The sheet the model and its texture set are read from: the rectangles are uploaded to the texture area the way
    /// the game uploads them, as 32-bit pixels.
    /// </summary>
    /// <param name="file">The retail 'XTX' container.</param>
    /// <param name="layout">The engine's PS2 GS VRAM layout port.</param>
    public RetailSheet(byte[] file, IPs2GraphicsLayout layout)
    {
        _layout = layout;
        if (file.Length < 0x14 || file[0] != 'X' || file[1] != 'T' || file[2] != 'X' || file[3] != 0)
            throw new InvalidDataException("The texture is not a retail 'XTX' container.");
        if (Word(file, 4) != file.Length) throw new InvalidDataException("The texture's size does not match its container.");
        int count = Word(file, 8);
        var memory = Array.Empty<byte>();
        for (int index = 0; index < count; index++)
        {
            int at = 0x10 + 20 * index;
            if (at + 20 > file.Length) throw new InvalidDataException("The texture's rectangle table runs past its container.");
            int width = Half(file, at), bufferWidth = Half(file, at + 2), height = Half(file, at + 4);
            if (bufferWidth == 0) bufferWidth = (width + 63) / 64;
            int offset = Word(file, at + 8) * 4, packet = Word(file, at + 16);
            if (width <= 0 || height <= 0 || packet + TransferHeader + width * height * 4 > file.Length)
                throw new InvalidDataException("A rectangle of the texture is outside its container.");
            if (offset % PageBytes != 0) throw new InvalidDataException("A rectangle of the texture does not land on a page.");
            var uploaded = layout.Upload(layout.FormatCt32, bufferWidth, width, height,
                file[(packet + TransferHeader)..(packet + TransferHeader + width * height * 4)], memory, offset);
            if (uploaded.Length == 0) throw new InvalidDataException($"A rectangle of the texture ({width} by {height}, in a buffer of {bufferWidth} units) is not a valid upload.");
            memory = uploaded;
        }
        _memory = memory;
    }

    public readonly record struct WindowPlace(float X, float Y, float Width, float Height);

    /// <summary>Draws several windows of the sheet into one picture, side by side, and says where each of them lies in it.</summary>
    public RasterImage Packed(IReadOnlyList<RetailModel.Texture> windows, out WindowPlace[] places)
    {
        var pictures = new RasterImage[windows.Count];
        int width = 0, height = 0;
        for (int index = 0; index < windows.Count; index++)
        {
            pictures[index] = Picture(windows[index]);
            width += pictures[index].Width;
            height = Math.Max(height, pictures[index].Height);
        }
        var packed = new RasterImage(Math.Max(width, 1), Math.Max(height, 1), RasterFormat.Rgba8);
        places = new WindowPlace[windows.Count];
        int at = 0;
        for (int index = 0; index < windows.Count; index++)
        {
            var picture = pictures[index];
            packed.CopyFrom(picture, 0, 0, picture.Width, picture.Height, at, 0);
            places[index] = new WindowPlace(at, 0, picture.Width, picture.Height);
            at += picture.Width;
        }
        return packed;
    }

    /// <summary>The picture a texture takes from the sheet, decoded to portable RGBA8 <see cref="RasterImage"/>.</summary>
    public RasterImage Picture(RetailModel.Texture texture)
    {
        int format = texture.Format;
        int ct32 = _layout.FormatCt32, t8 = _layout.FormatT8, t4 = _layout.FormatT4;
        if (format != t8 && format != t4 && format != ct32) throw new NotSupportedException($"The texture is read in a format the sheet does not hold ({format}).");
        int offset = texture.Base * BlockBytes;
        if (offset < 0 || offset % PageBytes != 0 || offset >= _memory.Length)
            throw new InvalidDataException("The texture starts outside the sheet.");
        int pageWidth = format == ct32 ? 64 : 128, pageHeight = format == ct32 ? 32 : format == t8 ? 64 : 128;
        int pages = (_memory.Length - offset) / PageBytes;
        int perRow = texture.BufferWidth * 64 / pageWidth;
        if (perRow == 0) throw new InvalidDataException("The texture's buffer is not a whole number of pages.");
        int width = texture.BufferWidth * 64;
        int height = pages / perRow * pageHeight;
        if (height <= 0) throw new InvalidDataException("The texture's buffer is not a whole number of pages.");
        var memory = new byte[_memory.Length - offset];
        Array.Copy(_memory, offset, memory, 0, memory.Length);
        var pixels = _layout.Unpack(format, texture.BufferWidth, width, height, memory);
        if (pixels.Length == 0)
            throw new InvalidDataException($"The texture is not a valid read of the sheet (format {format}, buffer width {texture.BufferWidth}, size {width} by {height}, block {texture.Base}).");
        if (texture.WindowX + texture.WindowWidth > width || texture.WindowY + texture.WindowHeight > height)
            throw new InvalidDataException($"The texture's window ({texture.WindowX} by {texture.WindowY}, {texture.WindowWidth} by {texture.WindowHeight}) is outside the sheet, which holds {width} by {height} texels.");

        var rgba = new byte[texture.WindowWidth * texture.WindowHeight * 4];
        if (format == ct32)
        {
            for (int y = 0; y < texture.WindowHeight; y++)
                for (int x = 0; x < texture.WindowWidth; x++)
                {
                    int at = ((texture.WindowY + y) * width + texture.WindowX + x) * 4;
                    int dst = (y * texture.WindowWidth + x) * 4;
                    rgba[dst] = pixels[at];
                    rgba[dst + 1] = pixels[at + 1];
                    rgba[dst + 2] = pixels[at + 2];
                    rgba[dst + 3] = PS2Gs.ExpandAlpha(pixels[at + 3]);
                }
            return new RasterImage(texture.WindowWidth, texture.WindowHeight, RasterFormat.Rgba8, rgba);
        }
        var palette = _layout.Palette(texture.Palette, _memory);
        if (palette.Length != 256 * 4) throw new InvalidDataException("The texture's palette is not in the sheet.");
        for (int y = 0; y < texture.WindowHeight; y++)
            for (int x = 0; x < texture.WindowWidth; x++)
            {
                int at = (texture.WindowY + y) * width + texture.WindowX + x;
                int index = format == t4 ? pixels[at / 2] >> (at % 2 * 4) & 0xf : pixels[at];
                int colour = index * 4;
                int dst = (y * texture.WindowWidth + x) * 4;
                rgba[dst] = palette[colour];
                rgba[dst + 1] = palette[colour + 1];
                rgba[dst + 2] = palette[colour + 2];
                rgba[dst + 3] = PS2Gs.ExpandAlpha(palette[colour + 3]);
            }
        return new RasterImage(texture.WindowWidth, texture.WindowHeight, RasterFormat.Rgba8, rgba);
    }

    private static int Word(byte[] data, int offset) =>
        data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24;

    private static int Half(byte[] data, int offset) => data[offset] | data[offset + 1] << 8;
}
