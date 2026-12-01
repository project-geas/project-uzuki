// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Wol.Engine.Imaging;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Decodes Xenosaga Episode III's 4bpp 16×16 glyph bitmap fonts (<c>mnu/us/font0.bin</c>, <c>mnu/us/font1.bin</c>).
/// Each glyph occupies 128 bytes (16 rows × 8 bytes, 2 4-bit alpha nibbles per byte, low nibble first).
/// </summary>
public sealed class RetailFont
{
    public const int GlyphWidth = 16;
    public const int GlyphHeight = 16;
    public const int BytesPerGlyph = GlyphWidth * GlyphHeight / 2;

    private readonly byte[] _data;

    public int GlyphCount { get; }

    private RetailFont(byte[] data)
    {
        _data = data;
        GlyphCount = data.Length / BytesPerGlyph;
    }

    public static RetailFont Parse(byte[] data)
    {
        if (data.Length < BytesPerGlyph || (data.Length % BytesPerGlyph) != 0)
            throw new InvalidDataException($"Invalid retail font size {data.Length}; expected multiple of {BytesPerGlyph}.");
        return new RetailFont(data);
    }

    /// <summary>Decodes glyph <paramref name="glyphIndex"/> into a 16×16 RGBA8 <see cref="RasterImage"/> (white RGB, 4-bit alpha).</summary>
    public RasterImage DecodeGlyph(int glyphIndex)
    {
        if (glyphIndex < 0 || glyphIndex >= GlyphCount)
            throw new ArgumentOutOfRangeException(nameof(glyphIndex));

        var rgba = new byte[GlyphWidth * GlyphHeight * 4];
        int src = glyphIndex * BytesPerGlyph;
        for (int i = 0; i < GlyphWidth * GlyphHeight; i++)
        {
            byte packed = _data[src + (i >> 1)];
            int nibble = (i & 1) == 0 ? (packed & 0x0f) : ((packed >> 4) & 0x0f);
            byte alpha = (byte)(nibble * 17);
            int dst = i * 4;
            rgba[dst] = 255;
            rgba[dst + 1] = 255;
            rgba[dst + 2] = 255;
            rgba[dst + 3] = alpha;
        }
        return new RasterImage(GlyphWidth, GlyphHeight, RasterFormat.Rgba8, rgba);
    }
}
