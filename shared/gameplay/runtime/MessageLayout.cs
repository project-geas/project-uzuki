// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Imaging;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Pure retail proportional font metrics from <c>data\font1.tex</c> and <c>SLUS_204.69</c>
/// (<c>xglFontGetProportionalSize</c>, 0x21ac78), with zero rendering-backend dependencies.
/// </summary>
public sealed class RetailFontMetrics
{
    public int CellWidth { get; }
    public int CellHeight { get; }
    public int Columns { get; }
    private readonly int[] _ascii;
    private readonly int[] _left;
    private readonly int[] _width;

    /// <summary>The glyph of the full-width times sign, '×', or -1 when the font has none.</summary>
    private readonly int _times;

    /// <summary>The glyph of the full-width white triangle, '△', or -1 when the font has none.</summary>
    private readonly int _triangle;

    /// <summary>The two-byte codes of the full-width glyphs after the proportional ones, the first at glyph 256.</summary>
    private readonly int[] _fullWidth;

    public RetailFontMetrics(int cellWidth, int cellHeight, int columns, int[] ascii, int[] left, int[] width, int times = -1, int triangle = -1, int[]? fullWidth = null)
    {
        _fullWidth = fullWidth ?? Array.Empty<int>();
        _times = times;
        _triangle = triangle;
        CellWidth = cellWidth;
        CellHeight = cellHeight;
        Columns = columns;
        _ascii = ascii;
        _left = left;
        _width = width;
    }

    public static RetailFontMetrics Read(JsonObject metrics)
    {
        int cellWidth = (int)metrics["cell_width"]!;
        int cellHeight = (int)metrics["cell_height"]!;
        int columns = (int)metrics["columns"]!;
        return new RetailFontMetrics(cellWidth, cellHeight, columns,
            ReadArray(metrics["ascii"]!.AsArray()),
            ReadArray(metrics["left"]!.AsArray()),
            ReadArray(metrics["width"]!.AsArray()),
            metrics["times"] is { } times ? (int)times : -1,
            metrics["triangle"] is { } triangle ? (int)triangle : -1,
            metrics["full_width"] is JsonArray fullWidth ? ReadArray(fullWidth) : null);
    }

    private static int[] ReadArray(JsonArray array)
    {
        var values = new int[array.Count];
        for (int i = 0; i < array.Count; i++) values[i] = (int)array[i]!;
        return values;
    }

    public int GlyphOf(char ch) => ch == '\u00d7' ? _times : ch == '\u25b3' ? _triangle : ch >= 0x20 && ch - 0x20 < _ascii.Length ? _ascii[ch - 0x20] : -1;

    /// <summary>The glyph of a full-width two-byte code (0xa2a3), or -1 when the atlas does not keep it.</summary>
    public int GlyphOfCode(int code)
    {
        int at = Array.IndexOf(_fullWidth, code);
        // The full-width glyphs follow one another from the times sign, the first of them.
        return at < 0 || _times < 0 ? -1 : _times + at;
    }

    public int MeasureChar(char ch)
    {
        int glyph = GlyphOf(ch);
        return glyph >= 0 && glyph < _width.Length ? _width[glyph] : CellWidth;
    }

    public int MeasureWord(string text, int start)
    {
        int width = 0;
        for (int i = start; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == ' ' || ch == '\n') break;
            width += MeasureChar(ch);
        }
        return width;
    }

    public (int X, int Y, int Width, int Height) GlyphRect(int glyph)
    {
        int col = glyph % Columns, row = glyph / Columns;
        return (col * CellWidth + _left[glyph], row * CellHeight, _width[glyph], CellHeight);
    }
}

/// <summary>One positioned glyph on a laid-out retail message line.</summary>
public readonly record struct PlacedGlyph(int Glyph, int X, Rgba32 Colour);

/// <summary>One laid-out line of retail message text: its plain text, pixel width, and positioned glyphs.</summary>
public sealed record LaidOutLine(string Text, int Width, IReadOnlyList<PlacedGlyph> Glyphs);

/// <summary>
/// Pure retail message tag parser (<c>MSG_convert</c>, 0x25c8f0) and proportional line wrapper
/// (<c>MSG_queuePop</c>, 0x25b688).
/// </summary>
public static class MessageLayout
{
    public const int ScreenWidth = 512, ScreenHeight = 448;
    public const int DefaultWidth = 480, DefaultHeight = 86, DefaultLines = 3, LineSpacing = 26;
    public const int OffsetX = 16, OffsetY = 16, TextOffsetY = 4;
    /// <summary>How much wider than the font a subtitle's letters are drawn.</summary>
    public const float SubtitleStretch = 1.25f;

    private readonly record struct Segment(string Text, Rgba32 Colour);

    private static readonly Rgba32 White = new(255, 255, 255, 255);
    public static readonly Rgba32 OutlineColour = new(0x18, 0x18, 0x18, 255);

    /// <summary>Submits laid-out retail cutscene subtitles (horizontally centered when <paramref name="windowX"/> is 0) directly to a portable <see cref="IScreenOverlay"/>.</summary>
    public static void Present(
        IScreenOverlay overlay,
        string atlasId,
        RasterImage? atlas,
        RetailFontMetrics font,
        IReadOnlyList<LaidOutLine> lines,
        float windowX,
        float windowY)
    {
        if (lines.Count == 0)
        {
            overlay.ClearBitmapGlyphs();
            return;
        }
        float effectiveY = windowY > 0 ? windowY : ScreenHeight - DefaultHeight - OffsetY;
        float originY = effectiveY + TextOffsetY;
        // The retail sets a subtitle's letters a quarter wider than the font holds them, a column apart, and inks each
        // twice a column over for its heavier stroke: the longplay's lines stand 1.4 times as wide as the font's own
        // widths at the same height. The letters are placed in a screen a quarter narrower, which the overlay widens.
        float width = ScreenWidth / SubtitleStretch;
        var glyphs = new List<OverlayGlyph>();
        for (int row = 0; row < lines.Count; row++)
        {
            var line = lines[row];
            int set = line.Width + line.Glyphs.Count;
            float lineX = windowX > 0 ? (windowX + OffsetX) / SubtitleStretch : MathF.Floor((width - set) * 0.5f);
            float y = originY + row * LineSpacing;
            for (int index = 0; index < line.Glyphs.Count; index++)
            {
                var placed = line.Glyphs[index];
                var (sx, sy, sw, sh) = font.GlyphRect(placed.Glyph);
                float x = lineX + placed.X + index;
                glyphs.Add(new OverlayGlyph(sx, sy, sw, sh, x, y, placed.Colour));
                glyphs.Add(new OverlayGlyph(sx, sy, sw, sh, x + 1, y, placed.Colour));
            }
        }
        overlay.SetBitmapGlyphs(atlasId, atlas, width, ScreenHeight, glyphs, OutlineColour);
    }

    public static IReadOnlyList<LaidOutLine> Layout(string raw, RetailFontMetrics font, int maxWidth = DefaultWidth, int maxLines = DefaultLines)
    {
        if (string.IsNullOrEmpty(raw)) return Array.Empty<LaidOutLine>();
        var segments = ParseTags(raw);
        if (segments.Count == 0) return Array.Empty<LaidOutLine>();

        var chars = new StringBuilder();
        var colours = new List<Rgba32>();
        foreach (var segment in segments)
        {
            chars.Append(segment.Text);
            for (int i = 0; i < segment.Text.Length; i++) colours.Add(segment.Colour);
        }
        string text = chars.ToString();

        var lines = new List<LaidOutLine>();
        var lineText = new StringBuilder();
        var glyphs = new List<PlacedGlyph>();
        int x = 0;
        int spaceWidth = font.MeasureChar(' ');

        void FinishLine()
        {
            lines.Add(new LaidOutLine(lineText.ToString(), x, glyphs.ToArray()));
            lineText.Clear();
            glyphs.Clear();
            x = 0;
        }

        for (int i = 0; i < text.Length && lines.Count < maxLines; i++)
        {
            char ch = text[i];
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                FinishLine();
                continue;
            }
            if (ch == ' ')
            {
                int nextWord = font.MeasureWord(text, i + 1);
                if (x > 0 && x + spaceWidth + nextWord >= maxWidth)
                {
                    FinishLine();
                    continue;
                }
                lineText.Append(' ');
                x += spaceWidth;
                continue;
            }
            int glyph = font.GlyphOf(ch);
            int advance = font.MeasureChar(ch);
            if (x > 0 && x + advance > maxWidth)
            {
                FinishLine();
                if (lines.Count >= maxLines) break;
            }
            lineText.Append(ch);
            if (glyph >= 0) glyphs.Add(new PlacedGlyph(glyph, x, colours[i]));
            x += advance;
        }
        if (lines.Count < maxLines && (lineText.Length > 0 || glyphs.Count > 0))
            FinishLine();
        return lines;
    }

    private static List<Segment> ParseTags(string raw)
    {
        var segments = new List<Segment>();
        var colour = White;
        var current = new StringBuilder();
        int at = 0;
        while (at < raw.Length)
        {
            int open = raw.IndexOf("/[", at, StringComparison.Ordinal);
            if (open < 0)
            {
                current.Append(raw, at, raw.Length - at);
                break;
            }
            if (open > at) current.Append(raw, at, open - at);
            int close = raw.IndexOf(']', open + 2);
            if (close < 0)
            {
                current.Append(raw, open, raw.Length - open);
                break;
            }
            string body = raw[(open + 2)..close].Trim();
            if (body.StartsWith("color", StringComparison.OrdinalIgnoreCase))
            {
                if (current.Length > 0) { segments.Add(new Segment(current.ToString(), colour)); current.Clear(); }
                colour = ParseColour(body[5..], colour);
            }
            at = close + 1;
        }
        if (current.Length > 0) segments.Add(new Segment(current.ToString(), colour));
        return segments;
    }

    private static Rgba32 ParseColour(string argument, Rgba32 fallback)
    {
        string trimmed = argument.Trim().Trim('(', ')');
        if (trimmed.Length == 0) return White;
        string[] parts = trimmed.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        // The retail's own code is one word, 0xrrggbb (MIF2_color), in the GS's scale where 0x80 is the letters' own
        // colour and above it brighter, as far as they go: 0x808080 white, the names' 0x329bbe a light blue.
        if (parts.Length == 1 && parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(parts[0][2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int packed))
        {
            static byte Lit(int channel) => (byte)Math.Min(255, channel * 255 / 0x80);
            return new Rgba32(Lit(packed >> 16 & 0xff), Lit(packed >> 8 & 0xff), Lit(packed & 0xff), 255);
        }
        if (parts.Length < 3) return fallback;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int g)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int b))
            return fallback;
        return new Rgba32((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255), 255);
    }
}
