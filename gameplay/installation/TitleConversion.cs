// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Text;
using Wol.Engine.Imaging;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Converts the title's images as the boot overlay uploads them to the GS: the menu lettering of
/// <c>data\yajima\title_obj.xtx</c> and the particle texture the overlay keeps in its own data. The lettering gains
/// the added Settings item, composed from the game's own font.
/// </summary>
public static class TitleConversion
{
    /// <summary>
    /// The menu lettering: one 120 by 18 row per item (New Game, Continue, then two rows the US disc leaves blank for
    /// the hard disk's items). The added Settings item takes the first blank row.
    /// </summary>
    public const int WordsWidth = 120, WordsHeight = 72, WordRow = 18, SettingsRow = 2;
    // The retail words: grey 62 on white, capitals 10 lines tall from line 4 of their row, centred on column 60, one
    // column between letters. The font's capitals are 14 lines tall from line 4 of their cell.
    private const int Ink = 62, CapTop = 4, RetailCap = 10, FontCap = 14, WordCentre = 60, LetterGap = 1;
    /// <summary>The particle texture: 8 by 8 RGBA32 texels at overlay address 0xa0f8f0, uploaded by its packet at 0xa0f8e0.</summary>
    public const int ParticleSize = 8;
    private const uint ParticleTexels = 0xa0f8f0;

    /// <summary>
    /// An XTX holding one RGBA32 image: "XTX\0", file size, image count 1, entry table at 0x10 (width u16, height
    /// u32 at +4), GS registers, then the texels at 0x50. GS alpha 0x80 is opaque.
    /// </summary>
    public static RasterImage Words(byte[] xtx, SystemFont font)
    {
        if (xtx.Length != 0x50 + WordsWidth * WordsHeight * 4 || Encoding.ASCII.GetString(xtx, 0, 3) != "XTX" || BitConverter.ToInt32(xtx, 4) != xtx.Length
            || BitConverter.ToInt32(xtx, 8) != 1 || BitConverter.ToUInt16(xtx, 0x10) != WordsWidth || BitConverter.ToInt32(xtx, 0x14) != WordsHeight)
            throw new InvalidDataException("The title lettering does not match the retail disc.");
        var words = Rgba32(xtx, 0x50, WordsWidth, WordsHeight);
        Letter(words, SettingsRow, "Settings", font);
        return words;
    }

    /// <summary>
    /// Letters a word into a blank row in the retail words' style: the font's full-width letters (EUC 0xa3 with the
    /// ASCII code's high bit set), set by their inked columns one column apart, face and edge both inked (the retail
    /// words' heavier stroke), scaled by area to the retail capital height and centred as the retail words are.
    /// </summary>
    private static void Letter(RasterImage words, int row, string word, SystemFont font)
    {
        var white = new Rgba32(255, 255, 255, 255);
        for (int y = row * WordRow; y < (row + 1) * WordRow; y++)
            for (int x = 0; x < WordsWidth; x++)
                if (words.Pixel(x, y) != white) throw new InvalidDataException("The title lettering's blank row is not blank.");
        // The word at the font's size: a column list of ink coverage.
        var columns = new System.Collections.Generic.List<float[]>();
        foreach (char letter in word)
        {
            var glyph = font.Glyph(0xa380 | letter);
            int left = SystemFont.CellWidth, right = -1;
            for (int x = 0; x < SystemFont.CellWidth; x++)
                for (int y = 0; y < SystemFont.CellHeight; y++)
                    if (glyph[y * SystemFont.CellWidth + x] != 0) { left = Math.Min(left, x); right = Math.Max(right, x); }
            if (right < 0) throw new InvalidDataException($"The game's font has no letter {letter}.");
            if (columns.Count > 0) for (int i = 0; i < LetterGap; i++) columns.Add(new float[SystemFont.CellHeight]);
            for (int x = left; x <= right; x++)
            {
                var column = new float[SystemFont.CellHeight];
                for (int y = 0; y < SystemFont.CellHeight; y++) column[y] = glyph[y * SystemFont.CellWidth + x] != 0 ? 1 : 0;
                columns.Add(column);
            }
        }
        // Area-scaled so the capitals stand RetailCap lines from line CapTop of the row.
        float scale = (float)RetailCap / FontCap;
        int width = (int)MathF.Round(columns.Count * scale), height = (int)MathF.Round(SystemFont.CellHeight * scale);
        float top = row * WordRow + CapTop - CapTop * scale;
        int left0 = (int)MathF.Round(WordCentre - width / 2f), top0 = (int)MathF.Round(top);
        if (left0 < 0 || left0 + width > WordsWidth || top0 + height > (row + 1) * WordRow) throw new InvalidOperationException($"{word} does not fit its row.");
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                // The source area this pixel covers, in font pixels.
                float x0 = x / scale, x1 = (x + 1) / scale, y0 = y / scale, y1 = (y + 1) / scale, ink = 0;
                for (int sx = (int)x0; sx < Math.Min(columns.Count, (int)MathF.Ceiling(x1)); sx++)
                {
                    float across = Math.Min(x1, sx + 1) - Math.Max(x0, sx);
                    for (int sy = (int)y0; sy < Math.Min(SystemFont.CellHeight, (int)MathF.Ceiling(y1)); sy++)
                        ink += columns[sx][sy] * across * (Math.Min(y1, sy + 1) - Math.Max(y0, sy));
                }
                ink = Math.Min(1, ink * scale * scale);
                byte grey = (byte)Math.Clamp((int)MathF.Round(255 - (255 - Ink) * ink), 0, 255);
                words.SetPixel(left0 + x, top0 + y, new Rgba32(grey, grey, grey, 255));
            }
    }

    /// <summary>The particle texture, read from the executable's boot overlay segment.</summary>
    public static RasterImage Particle(RetailExecutable executable) =>
        Rgba32(executable.Data(ParticleTexels, ParticleSize * ParticleSize * 4), 0, ParticleSize, ParticleSize);

    /// <summary>GS RGBA32 texels as an image; GS alpha runs 0 to 0x80.</summary>
    private static RasterImage Rgba32(byte[] data, int offset, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int at = offset + i * 4;
            pixels[i * 4] = data[at];
            pixels[i * 4 + 1] = data[at + 1];
            pixels[i * 4 + 2] = data[at + 2];
            pixels[i * 4 + 3] = PS2Gs.ExpandAlpha(data[at + 3]);
        }
        return new RasterImage(width, height, RasterFormat.Rgba8, pixels);
    }

}
