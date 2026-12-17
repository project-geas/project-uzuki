// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Wol.Engine.Imaging;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// The game's text font, <c>data\font1.tex</c> (the one <c>xglFontLoad</c> loads at boot; <c>font0.tex</c> is its
/// alternative). The file is a VIF packet: two GS image transfers of 0x3c000 bytes, each 320 × 192 32-bit pixels,
/// followed by a 512-byte proportional width table at 0x78040. The game uploads each transfer as 32-bit pixels into a
/// 5-page-wide buffer and samples that buffer as 4-bit texels, 640 × 768 per transfer; each texel holds two glyph
/// layers of two bits (low bits first), and a palette picks the layer.
/// <para>
/// A glyph is a 20 × 24 cell, 32 to a row of a layer. <c>xglFontGetKanjiClutUV</c> (0x218ab0) turns a two-byte EUC
/// code into a glyph number <c>g</c>: (first byte × 94 + second byte − 0xa1), plus 0xc4e2 below row 0xad, 0xc30c
/// below 0xb0 and 0xc250 from there (16-bit); the cell is column g mod 32, row (g / 32) mod 32, and layer g / 1024.
/// Pixel values are 0 (clear), 1 (the letter's edge) and 3 (its face).
/// </para>
/// <para>
/// Proportional text (<c>xglFontGetProportionalSize</c>, 0x21ac78) uses 256 glyphs in layer 3 (the second transfer's
/// high two bits) at rows 28, 29 and 27 down to 22, indexed by the table at 0x78040 (256 u16 entries packing left and
/// right bounds). <c>xglFontInitial</c> (0x21b620) sets the space width to 4 (drawn/advanced as 5 pixels).
/// </para>
/// </summary>
public sealed class SystemFont
{
    public const int CellWidth = 20, CellHeight = 24, ProportionalCount = 256, ProportionalColumns = 32;
    private const int FileSize = 0x78240, Transfer = 0x3c000, TransferWidth = 320, TransferHeight = 192, Width = 640, Height = 768;
    private const int WidthTableOffset = 0x78040, DefaultSpaceWidth = 4;
    private const uint AsciiToEucAddress = 0x490890, A3OffsetsAddress = 0x490a70;
    private static readonly (uint Address, int Y)[] PauseLines = { (0x362720, 0xc8), (0x362730, 0x100), (0x362760, 0x120) };
    private static readonly (int Dx, int Dy)[] OutlineOffsets =
    {
        (-2, 0), (2, 0), (0, -2), (0, 2),
        (-2, -2), (2, -2), (-2, 2), (2, 2),
        (-1, 0), (1, 0), (0, -1), (0, 1),
    };
    private static readonly int[] TransferData = { 0x20, 0x3c040 };

    private readonly byte[] _texels0;
    private readonly byte[] _texels1;
    private readonly ushort[] _widths = new ushort[ProportionalCount];

    public SystemFont(byte[] file, IPs2GraphicsLayout layout)
    {
        if (file.Length != FileSize) throw new InvalidDataException("The game's font does not match the retail disc.");
        foreach (int data in TransferData)
        {
            // VIF DIRECTHL of 0x3c01 quadwords, then a GIF tag: IMAGE, 0x3c00 quadwords, end of packet.
            if (BitConverter.ToUInt32(file, data - 0x14) != 0x51003c01 || BitConverter.ToUInt64(file, data - 0x10) != 0x080000000000bc00)
                throw new InvalidDataException("The game's font is not the retail image transfer.");
        }
        _texels0 = UnpackTransfer(file, TransferData[0], layout);
        _texels1 = UnpackTransfer(file, TransferData[1], layout);
        for (int i = 0; i < ProportionalCount; i++)
            _widths[i] = BitConverter.ToUInt16(file, WidthTableOffset + i * 2);
    }

    private static byte[] UnpackTransfer(byte[] file, int offset, IPs2GraphicsLayout layout)
    {
        // The engine's native GS layout lays the upload out as the GS's pages hold it, and reads it back the way the
        // GS samples it: the same pages read as 4-bit texels.
        var packed = layout.UnpackCt32AsT4(Width / 128, TransferWidth, TransferHeight, Width / 64, Width, Height,
            file[offset..(offset + Transfer)]);
        if (packed.Length != Width * Height / 2)
            throw new InvalidDataException("The game's font does not match the retail image transfer.");
        var texels = new byte[Width * Height];
        for (int i = 0; i < texels.Length; i++) texels[i] = (byte)(packed[i / 2] >> (i % 2 * 4) & 0xf);
        return texels;
    }

    /// <summary><c>xglFontGetKanjiClutUV</c>'s glyph number for a two-byte EUC code (first byte high).</summary>
    public static int GlyphNumber(int code)
    {
        int first = code >> 8 & 0xff, second = code & 0xff;
        int index = first * 94 + second - 0xa1;
        index += first < 0xad ? 0xc4e2 : first < 0xb0 ? 0xc30c : 0xc250;
        return index & 0xffff;
    }

    /// <summary>A glyph's 20 × 24 pixels, row by row: 0 clear, 1 edge, 3 face.</summary>
    public byte[] Glyph(int code)
    {
        int glyph = GlyphNumber(code);
        int layer = glyph >> 10;
        byte[] texels = layer < 2 ? _texels0 : _texels1;
        int shift = (layer & 1) * 2;
        int u = (glyph & 31) * CellWidth, v = (glyph >> 5 & 31) * CellHeight;
        var pixels = new byte[CellWidth * CellHeight];
        for (int y = 0; y < CellHeight; y++)
            for (int x = 0; x < CellWidth; x++)
                pixels[y * CellWidth + x] = (byte)(texels[(v + y) * Width + u + x] >> shift & 3);
        return pixels;
    }

    /// <summary>
    /// Retail's proportional glyph index (0..255) for a two-byte EUC code (0x21ab78), or -1 when the code is drawn
    /// full-width.
    /// </summary>
    public static int ProportionalIndex(int euc, ReadOnlySpan<sbyte> a3Offsets)
    {
        int first = euc >> 8 & 0xff, second = euc & 0xff;
        if (first == 0xa7) return second switch { 0xa1 => 0x40, 0xa3 => 0x41, 0xa6 => 0x42, _ => -1 };
        if (first == 0xa1) return second switch { 0xa1 => 0x25, 0xa5 => 0x0a, _ => -1 };
        if (first == 0xa3) return a3Offsets[(second - 0xa0) >> 5] + (second & 0x1f);
        if (first < 0xd0) return -1;
        int linear = (first * 94 + second - 0x4d21) & 0xffff;
        int row = ~(linear >> 5) & 7;
        if (row < 2) row ^= 1;
        return (row << 5) | (linear & 31);
    }

    /// <summary>
    /// The left pixel offset in the 20 × 24 cell and the advance width in pixels for proportional glyph
    /// <paramref name="index"/>, matching <c>xglFontGetProportionalSize</c> (0x21ac78) and 0x21b4ec.
    /// </summary>
    public (int Left, int Width) ProportionalMetrics(int index)
    {
        int value = (_widths[index] + 0xff) & 0xffff;
        if ((value & 0xff) == 0xff) return (0, DefaultSpaceWidth + 1);
        int left = value & 0xff, right = value >> 8;
        return (left, right - left + 1);
    }

    /// <summary>Proportional glyph <paramref name="index"/>'s 20 × 24 pixels from layer 3: 0 clear, 1 edge, 3 face.</summary>
    public byte[] ProportionalGlyph(int index)
    {
        int col = index & 31, row = index >> 5;
        int vRow = row < 2 ? 28 + row : 29 - row;
        int u = col * CellWidth, v = vRow * CellHeight;
        var pixels = new byte[CellWidth * CellHeight];
        for (int y = 0; y < CellHeight; y++)
            for (int x = 0; x < CellWidth; x++)
                pixels[y * CellWidth + x] = (byte)(_texels1[(v + y) * Width + u + x] >> 2 & 3);
        return pixels;
    }

    /// <summary>The full-width times sign (EUC 0xa1df) that tskSeisanItem prints before each item's count.</summary>
    public const int TimesSign = 0xa1df;

    /// <summary>The full-width white triangle (EUC 0xa2a4) the battle items' help names the triangle button with: "(Press △ at AP6)".</summary>
    public const int Triangle = 0xa2a4;

    /// <summary>
    /// The full-width glyphs the atlas keeps after the proportional ones, in order: the times sign, the triangle, and the
    /// U.M.N. mails' black square (0xa2a3), down triangle (0xa2a6) and the box-drawing pieces their headings are framed
    /// with (0xa8ac to 0xa8b1).
    /// </summary>
    public static readonly int[] FullWidthCodes = { TimesSign, Triangle, 0xa2a3, 0xa2a6, 0xa8ac, 0xa8ad, 0xa8ae, 0xa8af, 0xa8b0, 0xa8b1 };

    /// <summary>
    /// Exports all 256 proportional glyphs, and after them the full-width glyphs of <see cref="FullWidthCodes"/> (the
    /// times sign as glyph 256, the triangle as glyph 257, then the mails' signs), each a whole cell wide, as a 640 × 216 RGBA8 atlas (white face with 2-bit alpha) and their retail
    /// metrics (ASCII 0x20..0x7f mapping from <c>SLUS_204.69</c>, left offsets and pixel widths, and the two signs' glyphs).
    /// </summary>
    public (RasterImage Atlas, System.Text.Json.Nodes.JsonObject Metrics) ExportProportional(RetailExecutable executable)
    {
        byte[] asciiBytes = executable.Data(AsciiToEucAddress + 0x20 * 2, 0x60 * 2);
        byte[] a3Raw = executable.Data(A3OffsetsAddress, 8);
        var a3Offsets = new sbyte[8];
        for (int i = 0; i < 8; i++) a3Offsets[i] = unchecked((sbyte)a3Raw[i]);

        var ascii = new System.Text.Json.Nodes.JsonArray();
        for (int c = 0; c < 0x60; c++)
        {
            int euc = BitConverter.ToUInt16(asciiBytes, c * 2);
            ascii.Add(ProportionalIndex(euc, a3Offsets));
        }

        int count = ProportionalCount + FullWidthCodes.Length;
        int rows = (count + ProportionalColumns - 1) / ProportionalColumns;
        int atlasW = ProportionalColumns * CellWidth, atlasH = rows * CellHeight;
        var rgba = new byte[atlasW * atlasH * 4];
        var lefts = new System.Text.Json.Nodes.JsonArray();
        var widths = new System.Text.Json.Nodes.JsonArray();
        ReadOnlySpan<byte> alpha = stackalloc byte[] { 0, 128, 192, 255 };
        for (int index = 0; index < count; index++)
        {
            var (left, width) = index < ProportionalCount ? ProportionalMetrics(index) : (0, CellWidth);
            lefts.Add(left);
            widths.Add(width);
            byte[] pixels = index < ProportionalCount ? ProportionalGlyph(index) : Glyph(FullWidthCodes[index - ProportionalCount]);
            int cellX = (index % ProportionalColumns) * CellWidth;
            int cellY = (index / ProportionalColumns) * CellHeight;
            for (int y = 0; y < CellHeight; y++)
                for (int x = 0; x < CellWidth; x++)
                {
                    byte a = alpha[pixels[y * CellWidth + x] & 3];
                    if (a == 0) continue;
                    int dst = ((cellY + y) * atlasW + (cellX + x)) * 4;
                    rgba[dst] = 255;
                    rgba[dst + 1] = 255;
                    rgba[dst + 2] = 255;
                    rgba[dst + 3] = a;
                }
        }
        var atlas = new RasterImage(atlasW, atlasH, RasterFormat.Rgba8, rgba);
        var metrics = new System.Text.Json.Nodes.JsonObject
        {
            ["cell_width"] = CellWidth,
            ["cell_height"] = CellHeight,
            ["columns"] = ProportionalColumns,
            ["ascii"] = ascii,
            ["left"] = lefts,
            ["width"] = widths,
            ["times"] = ProportionalCount,
            ["triangle"] = ProportionalCount + 1,
            ["full_width"] = new System.Text.Json.Nodes.JsonArray(System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(FullWidthCodes, code => (System.Text.Json.Nodes.JsonNode?)code))),
        };
        return (atlas, metrics);
    }

    /// <summary>
    /// Renders the retail movie pause overlay (512 × 448) as <c>0x246398</c> draws it during <c>GameMpeg2Play</c>:
    /// the half-black dim quad (<c>0x3626b0</c>, GS alpha 0x40) and the three centred control-coded strings at
    /// <c>0x362720</c> (y 200), <c>0x362730</c> (y 256) and <c>0x362760</c> (y 288) in <c>SLUS_204.69</c>, using
    /// the game's own font and two-pixel 0x181818 outline.
    /// </summary>
    public RasterImage PausePicture(RetailExecutable executable)
    {
        const int screenW = 512, screenH = 448;
        byte[] asciiBytes = executable.Data(AsciiToEucAddress + 0x20 * 2, 0x60 * 2);
        byte[] a3Raw = executable.Data(A3OffsetsAddress, 8);
        var a3Offsets = new sbyte[8];
        for (int i = 0; i < 8; i++) a3Offsets[i] = unchecked((sbyte)a3Raw[i]);
        var asciiToProp = new int[0x60];
        for (int c = 0; c < 0x60; c++)
            asciiToProp[c] = ProportionalIndex(BitConverter.ToUInt16(asciiBytes, c * 2), a3Offsets);

        // Start with the 0x3626b0 dim quad: RGBA(0, 0, 0, 0x40) where GS alpha 0x80 is opaque.
        var rgba = new byte[screenW * screenH * 4];
        for (int i = 0; i < screenW * screenH; i++) rgba[i * 4 + 3] = 128;

        ReadOnlySpan<byte> alphaLut = stackalloc byte[] { 0, 128, 192, 255 };
        foreach (var (address, lineY) in PauseLines)
        {
            byte[] raw = ReadNullTerminated(executable, address);
            var glyphs = new System.Collections.Generic.List<(byte[] Pixels, int Left, int Width, int X, byte R, byte G, byte B)>();
            byte r = 255, g = 255, b = 255;
            int cursor = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                byte c = raw[i];
                if (c == 0x0b) { r = g = b = 255; continue; }
                if (c == 0x0d || c == 0x19) { i++; continue; }
                if (c == 0x0c && i + 3 < raw.Length)
                {
                    r = (byte)Math.Min(255, raw[i + 1] * 2);
                    g = (byte)Math.Min(255, raw[i + 2] * 2);
                    b = (byte)Math.Min(255, raw[i + 3] * 2);
                    i += 3;
                    continue;
                }
                if (c >= 0x80 && i + 1 < raw.Length)
                {
                    int euc = (c << 8) | raw[++i];
                    glyphs.Add((Glyph(euc), 0, CellWidth, cursor, r, g, b));
                    cursor += CellWidth;
                }
                else if (c >= 0x20 && c < 0x80)
                {
                    int prop = asciiToProp[c - 0x20];
                    if (prop >= 0)
                    {
                        var (left, width) = ProportionalMetrics(prop);
                        glyphs.Add((ProportionalGlyph(prop), left, width, cursor, r, g, b));
                        cursor += width;
                    }
                }
            }
            int x0 = screenW / 2 - cursor / 2;
            foreach (var item in glyphs)
                foreach (var (dx, dy) in OutlineOffsets)
                    BlitGlyph(rgba, screenW, screenH, item.Pixels, item.Left, item.Width, x0 + item.X + dx, lineY + dy, 0x18, 0x18, 0x18, alphaLut);
            foreach (var item in glyphs)
                BlitGlyph(rgba, screenW, screenH, item.Pixels, item.Left, item.Width, x0 + item.X, lineY, item.R, item.G, item.B, alphaLut);
        }
        return new RasterImage(screenW, screenH, RasterFormat.Rgba8, rgba);
    }

    private static byte[] ReadNullTerminated(RetailExecutable executable, uint address)
    {
        byte[] window = executable.Data(address, 128);
        int end = Array.IndexOf(window, (byte)0);
        if (end <= 0) throw new InvalidDataException($"Retail string at 0x{address:x} is empty.");
        return window[..end];
    }

    private static void BlitGlyph(byte[] dst, int width, int height, byte[] pixels, int left, int glyphWidth, int dstX, int dstY, byte r, byte g, byte b, ReadOnlySpan<byte> alphaLut)
    {
        for (int gy = 0; gy < CellHeight; gy++)
        {
            int py = dstY + gy;
            if ((uint)py >= (uint)height) continue;
            for (int gx = 0; gx < glyphWidth; gx++)
            {
                int px = dstX + gx;
                if ((uint)px >= (uint)width) continue;
                int sx = left + gx;
                if ((uint)sx >= (uint)CellWidth) continue;
                byte saByte = alphaLut[pixels[gy * CellWidth + sx] & 3];
                if (saByte == 0) continue;
                int at = (py * width + px) * 4;
                float sa = saByte / 255f, da = dst[at + 3] / 255f;
                float outA = sa + da * (1f - sa);
                if (outA <= 0f) continue;
                dst[at] = (byte)Math.Clamp(MathF.Round((r * sa + dst[at] * da * (1f - sa)) / outA), 0, 255);
                dst[at + 1] = (byte)Math.Clamp(MathF.Round((g * sa + dst[at + 1] * da * (1f - sa)) / outA), 0, 255);
                dst[at + 2] = (byte)Math.Clamp(MathF.Round((b * sa + dst[at + 2] * da * (1f - sa)) / outA), 0, 255);
                dst[at + 3] = (byte)Math.Clamp(MathF.Round(outA * 255f), 0, 255);
            }
        }
    }
}
