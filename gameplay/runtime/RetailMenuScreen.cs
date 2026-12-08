// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The retail menus' windows (the result screen's and the field menu's), drawn in their 512-by-448 frame onto the
/// field's 320-by-224 screen layer: the striped fills and their edges, the small-capital labels, the figures and the
/// game's own text font. Every part is a screen quad added to <see cref="Quads"/>, moved by <see cref="Offset"/>.
/// </summary>
public sealed class RetailMenuScreen
{
    private const float Across = 320f / 512f, Down = 224f / 448f;

    /// <summary>The game's text font, as the installer saves it.</summary>
    public const string FontPicture = "system_font";

    /// <summary>The names of the menus' pictures, as the installer saves them.</summary>
    public static IEnumerable<string> Pictures()
    {
        foreach (string name in new[] { "result_fill_light", "result_fill_dark", "result_letters", "result_digits", "result_circle" }) yield return name;
        for (int face = 0; face < 6; face++) yield return $"result_face_{face}";
        for (int face = 0; face < 10; face++) yield return $"menu_save_face_{face}";
        for (int frame = 0; frame < 8; frame++) yield return $"menu_arrow_{frame}";
        for (int frame = 0; frame < 4; frame++) yield return $"menu_marker_{frame}";
        for (int frame = 0; frame < 4; frame++) yield return $"menu_up_{frame}";
        yield return "menu_leader";
        yield return "menu_tab_l1";
        yield return "menu_tab_r1";
        yield return "menu_help_grid";
        yield return "menu_help_band";
        yield return "menu_help_bar";
        yield return "window_frame";
        for (int button = 0; button < 4; button++) yield return $"menu_button_{button}";
        yield return "menu_formation_floor";
        yield return "menu_formation_marker";
        for (int tile = 0; tile < 3; tile++) yield return $"ether_tile_{tile}";
        yield return "ether_cursor";
        for (int sprite = 0; sprite < UmnSprites; sprite++) yield return $"umn_sprite_{sprite}";
        yield return FontPicture;
    }

    /// <summary>How many pictures the installer cuts from the U.M.N.'s sheet (sprite table 0x14).</summary>
    public const int UmnSprites = 20;

    /// <summary>
    /// Prints <paramref name="text"/>'s bytes <paramref name="from"/> to <paramref name="to"/> in the retail printer's
    /// codes (xglFontFlushCore) on a fixed pitch, as the U.M.N. prints its mails: an ASCII letter takes one
    /// <paramref name="pitch"/> and stands centred in it, a two-byte full-width glyph takes two. 0x0b sets white, 0x0c
    /// the colour of its three bytes (0x80 the letters' own), 0x0d, 0x19 and 0x1e skip their byte, 0x15 its counted bytes
    /// and the rest below 0x20 nothing; with <paramref name="draw"/> false it only follows the colours. Returns the colour the line ends in, which the next line starts in.
    /// </summary>
    public Vector4 CodedLine(byte[] text, int from, int to, float x, float y, float pitch, Vector4 colour, bool draw = true)
    {
        if (_font == null || !_pictures.TryGetValue(FontPicture, out var atlas)) return colour;
        static float Channel(byte value) => Math.Min(1f, value * 2 / 255f);
        float at = x;
        for (int i = from; i < to; i++)
        {
            byte c = text[i];
            if (c == 0x0b) { colour = White; continue; }
            if (c == 0x0c && i + 3 < to) { colour = new Vector4(Channel(text[i + 1]), Channel(text[i + 2]), Channel(text[i + 3]), 1f); i += 3; continue; }
            if (c is 0x0d or 0x19 or 0x1e) { i++; continue; }
            if (c == 0x15 && i + 1 < to) { i += 1 + text[i + 1]; continue; }
            if (c < 0x20) continue;
            // The mails' own marks, '@*' before a block and '@(' and '@)' about a topic's word, take no room.
            if (c == '@' && i + 1 < to && text[i + 1] is (byte)'*' or (byte)'(' or (byte)')') { i++; continue; }
            bool wide = c >= 0x80 && i + 1 < to;
            int code = wide ? c << 8 | text[i + 1] : c;
            // The heavy box pieces (━ ┃ ┏ ┓ ┛ ┗, EUC 0xa8ac..0xa8b1) are not in the font, whose row 0xa8 holds circled
            // numbers: the mails' heading frames are drawn as rules through the cell's middle, joining cell to cell.
            if (code is >= 0xa8ac and <= 0xa8b1)
            {
                i++;
                if (draw) BoxPiece(code, at, y, 2 * pitch, colour);
                at += 2 * pitch;
                continue;
            }
            int glyph = wide ? _font.GlyphOfCode(c << 8 | text[++i]) : _font.GlyphOf((char)c);
            float cell = wide ? 2 * pitch : pitch;
            if (glyph >= 0 && draw)
            {
                var (sx, sy, sw, sh) = _font.GlyphRect(glyph);
                var uv = new Vector4(sx / (float)atlas.Width, sy / (float)atlas.Height, sw / (float)atlas.Width, sh / (float)atlas.Height);
                Quad(FontPicture, wide ? at : at + (cell - sw) / 2f, y, sw, sh, colour, uv);
            }
            at += cell;
        }
        return colour;
    }

    /// <summary>A heavy box piece in a cell <paramref name="width"/> wide at (<paramref name="x"/>, <paramref name="y"/>), its rules 2 thick.</summary>
    private void BoxPiece(int code, float x, float y, float width, Vector4 colour)
    {
        const float Thick = 2f, Height = 24f;
        float cx = x + width / 2f - Thick / 2f, cy = y + Height / 2f - Thick / 2f;
        bool left = code is 0xa8ac or 0xa8af or 0xa8b0, right = code is 0xa8ac or 0xa8ae or 0xa8b1;
        bool up = code is 0xa8ad or 0xa8b0 or 0xa8b1, down = code is 0xa8ad or 0xa8ae or 0xa8af;
        if (left) Quad("", x, cy, cx + Thick - x, Thick, colour);
        if (right) Quad("", cx, cy, x + width - cx, Thick, colour);
        if (up) Quad("", cx, y, Thick, cy + Thick - y, colour);
        if (down) Quad("", cx, cy, Thick, y + Height - cy, colour);
    }

    /// <summary>The menus' letters (result_letters, from texel 253, 0): each capital's x and width, then each small capital's.</summary>
    private static readonly (int X, int Width)[] Capitals =
    {
        (0, 10), (10, 10), (20, 10), (30, 10), (40, 9), (49, 9), (58, 10), (68, 10), (78, 6), (84, 8), (92, 10), (102, 9), (111, 13),
        (124, 12), (136, 10), (146, 9), (155, 10), (165, 10), (175, 10), (185, 10), (195, 10), (205, 10), (215, 13), (228, 10), (238, 10), (248, 11),
    };
    private static readonly (int X, int Width)[] SmallCapitals =
    {
        (0, 8), (8, 8), (16, 8), (24, 8), (32, 7), (39, 7), (46, 8), (54, 8), (62, 5), (67, 6), (73, 8), (81, 7), (88, 10),
        (98, 9), (107, 8), (115, 8), (123, 8), (131, 8), (139, 8), (147, 7), (154, 8), (162, 9), (171, 11), (182, 9), (191, 8), (199, 8),
    };

    /// <summary>The colour of a window's title bar.</summary>
    public static readonly Vector4 TitleColour = new(0.02f, 0.16f, 0.24f, 1f);

    private static readonly Vector4 White = Vector4.One;
    private static readonly Vector4 TextEdge = new(0x18 / 255f, 0x18 / 255f, 0x18 / 255f, 1f);

    private readonly IReadOnlyDictionary<string, RasterImage> _pictures;
    private readonly RetailFontMetrics? _font;

    public RetailMenuScreen(List<PortableScreenQuad> quads, IReadOnlyDictionary<string, RasterImage> pictures, RetailFontMetrics? font)
    {
        Quads = quads;
        _pictures = pictures;
        _font = font;
    }

    /// <summary>The quads drawn so far.</summary>
    public List<PortableScreenQuad> Quads { get; }

    /// <summary>How far the windows drawn now stand from their places (a window sliding in).</summary>
    public Vector2 Offset { get; set; }

    /// <summary>
    /// The part of the screen the windows drawn now show through, as left, top, width and height (a window opening, which
    /// shows only as much of itself as it has grown); null for the whole screen.
    /// </summary>
    public Vector4? Clip { get; set; }

    /// <summary>The picture of a character's portrait (result_face_n) by the character's number, or -1 for none.</summary>
    public static int Face(int character) => character switch { 3 => 0, 2 => 1, _ => -1 };

    /// <summary>
    /// Where a sliding window stands after <paramref name="steps"/> of the screen's 30 Hz steps (MoveSlide with 3): each
    /// step takes a third of the way left, and a step and a half more, rounded toward the window's place.
    /// </summary>
    public static int Slid(int from, int steps)
    {
        int at = from;
        for (int step = 0; step < steps && at != 0; step++)
        {
            int move = (int)(at / 3.0 + (at > 0 ? 1.5 : -1.5));
            at = at > 0 ? Math.Max(0, at - move) : Math.Min(0, at - move);
        }
        return at;
    }

    public static string Pad(int value, int digits) => Math.Clamp(value, 0, (int)Math.Pow(10, digits) - 1).ToString(new string('0', digits), System.Globalization.CultureInfo.InvariantCulture);

    public void Quad(string picture, float x, float y, float width, float height, Vector4 tint, Vector4? uv = null, string blend = "mix")
    {
        x += Offset.X;
        y += Offset.Y;
        if (Clip is { } clip && width > 0f && height > 0f)
        {
            // Trimmed to the clip, the picture's part trimmed with it.
            float left = Math.Max(x, clip.X), top = Math.Max(y, clip.Y);
            float right = Math.Min(x + width, clip.X + clip.Z), bottom = Math.Min(y + height, clip.Y + clip.W);
            if (right <= left || bottom <= top) return;
            var part = uv ?? new Vector4(0f, 0f, 1f, 1f);
            uv = new Vector4(part.X + part.Z * (left - x) / width, part.Y + part.W * (top - y) / height, part.Z * (right - left) / width, part.W * (bottom - top) / height);
            (x, y, width, height) = (left, top, right - left, bottom - top);
        }
        Quads.Add(new PortableScreenQuad(picture, new Vector2(x * Across, y * Down), new Vector2(width * Across, height * Down), UvRect: uv, Tint: tint, Blend: blend));
    }

    /// <summary>
    /// A window's striped fill, light or dark, in the result screen's shade or <paramref name="tint"/>; cropped, not
    /// stretched, so its stripes keep their pitch.
    /// </summary>
    public void Fill(bool dark, float x, float y, float width, float height, Vector4? tint = null)
    {
        tint ??= dark ? new Vector4(0.55f, 0.55f, 0.55f, 1f) : new Vector4(0.62f, 0.62f, 0.62f, 1f);
        for (float top = y; top < y + height; top += 128)
        {
            float rows = Math.Min(128, y + height - top);
            Quad(dark ? "result_fill_dark" : "result_fill_light", x, top, width, rows, tint.Value, new Vector4(0f, 0f, width / 128f > 1f ? 1f : width / 128f, rows / 128f));
        }
    }

    /// <summary>
    /// The menus' window shade, measured on the longplay's lists, panels and menus (Ether 2231 s, Tech Attacks 1563 and
    /// 1574 s): warm grey at the left, lightening toward the foot, and blue-grey all down the right. As tints of the light
    /// fill, which shows about 105 of 255 at a tint of one.
    /// </summary>
    public static readonly Vector4 ShadeTopLeft = new(0.68f, 0.63f, 0.64f, 1f), ShadeBottomLeft = new(0.88f, 0.87f, 0.86f, 1f), ShadeRight = new(0.49f, 0.56f, 0.65f, 1f);

    /// <summary>
    /// A window: with no tints, the menus' own (WindowDX: <see cref="PrintWindow"/>, its fill and shading as the retail
    /// builds them); with tints, the light striped fill shaded between its corners' tints in 16-texel cells that keep the
    /// stripes' pitch.
    /// </summary>
    public void Window(float x, float y, float width, float height, Vector4? topLeft = null, Vector4? topRight = null, Vector4? bottomLeft = null, Vector4? bottomRight = null)
    {
        if (topLeft == null && topRight == null && bottomLeft == null && bottomRight == null) { PrintWindow(x, y, width, height); return; }
        var tl = topLeft ?? ShadeTopLeft;
        var tr = topRight ?? ShadeRight;
        var bl = bottomLeft ?? (topLeft ?? ShadeBottomLeft);
        var br = bottomRight ?? (topRight ?? ShadeRight);
        const float Cell = 16f;
        for (float down = 0; down < height; down += Cell)
        {
            float rows = Math.Min(Cell, height - down);
            for (float across = 0; across < width; across += Cell)
            {
                float columns = Math.Min(Cell, width - across);
                float u = (across + columns / 2f) / width, v = (down + rows / 2f) / height;
                var tint = Vector4.Lerp(Vector4.Lerp(tl, tr, u), Vector4.Lerp(bl, br, u), v);
                Quad("result_fill_light", x + across, y + down, columns, rows, tint,
                    new Vector4(across % 128f / 128f, down % 128f / 128f, columns / 128f, rows / 128f));
            }
        }
    }

    /// <summary>
    /// The retail's window (WindowDX through PrintWindow, endPrintInfoSet's standard mix of texture by alpha): the light
    /// striped fill inside a frame three texels wide, cut from the menus' sheet (window_frame), tinted WindowDXSet's grey
    /// 0x80 at alpha 0x60 and mixed in display values, as the PS2 mixes.
    /// </summary>
    public void PrintWindow(float x, float y, float width, float height)
    {
        var shade = new Vector4(1f, 1f, 1f, 0x60 / 128f);
        const float Sheet = 147f;
        void Piece(float px, float py, float pw, float ph, float u, float v, float uw, float vh) =>
            Quad("window_frame", px, py, pw, ph, shade, new Vector4(u / Sheet, v / Sheet, uw / Sheet, vh / Sheet), "display");
        float inner = width - 6, tall = height - 6;
        Piece(x, y, 3, 3, 141, 141, 3, 3);
        Piece(x + 3, y, inner, 3, 0, 141, 128, 3);
        Piece(x + width - 3, y, 3, 3, 144, 141, 3, 3);
        Piece(x, y + 3, 3, tall, 141, 0, 3, Math.Min(128, tall));
        Piece(x + width - 3, y + 3, 3, tall, 144, 0, 3, Math.Min(128, tall));
        Piece(x, y + height - 3, 3, 3, 141, 144, 3, 3);
        Piece(x + 3, y + height - 3, inner, 3, 0, 144, 128, 3);
        Piece(x + width - 3, y + height - 3, 3, 3, 144, 144, 3, 3);
        for (float top = 0; top < tall; top += 128)
        {
            float rows = Math.Min(128, tall - top);
            Piece(x + 3, y + 3 + top, inner, rows, 0, 0, 128, rows);
        }
        // WindowDXMain shades the inside with its ribbon (eRibbon type 1 at +0x110): a strip of six corners, the left two
        // and those a tenth across (0x20 0x0f 0x0a) at alpha 0x30 along the top and 0 along the foot, the right two
        // (0x20 0x34 0x40) at alpha 0x60, drawn as triangles (left top, left foot, tenth top), (left foot, tenth top, tenth
        // foot), (tenth top, tenth foot, right top), (tenth foot, right top, right foot), mixed over the fill in display
        // values.
        Vector4 warm = new(0x20 / 255f, 0x0f / 255f, 0x0a / 255f, 0x30 / 128f), warmFoot = warm with { W = 0f }, blue = new(0x20 / 255f, 0x34 / 255f, 0x40 / 255f, 0x60 / 128f);
        float left = x + 3, tenth = left + inner / 10f, right = left + inner;
        const float Cell = 16f;
        for (float down = 0; down < tall; down += 2)
        {
            float rows = Math.Min(2f, tall - down), v = (down + rows / 2f) / tall;
            for (float across = left; across < right; across += Cell)
            {
                float columns = Math.Min(Cell, right - across), cx = across + columns / 2f;
                Vector4 tone;
                if (cx <= tenth) tone = Vector4.Lerp(warm, warmFoot, v);
                else
                {
                    // Right of the tenth: triangle (tenth top, tenth foot, right top) above the diagonal from tenth foot to
                    // right top, (tenth foot, right top, right foot) below it.
                    float u = (cx - tenth) / (right - tenth);
                    tone = v <= 1f - u
                        ? warm * (1f - u - v) + warmFoot * v + blue * u
                        : warmFoot * (1f - u) + blue * (u + v - 1f) + blue * (1f - v);
                }
                if (tone.W > 0f) Quad("", across, y + 3 + down, columns, rows, tone, blend: "display");
            }
        }
    }

    /// <summary>A window's one-texel light edge.</summary>
    public void Edge(float x, float y, float width, float height, Vector4? colour = null)
    {
        var light = colour ?? new Vector4(0.62f, 0.62f, 0.64f, 1f);
        Quad("", x, y, width, 1, light); Quad("", x, y + height - 1, width, 1, light);
        Quad("", x, y, 1, height, light); Quad("", x + width - 1, y, 1, height, light);
    }

    /// <summary>How wide a label in the menus' capitals and small capitals is.</summary>
    public static float LettersWidth(string text)
    {
        float width = 0;
        foreach (char character in text)
            width += character is >= 'A' and <= 'Z' ? Capitals[character - 'A'].Width : character is >= 'a' and <= 'z' ? SmallCapitals[character - 'a'].Width : character == '.' ? 4 : character == ':' ? 8 : character == '/' ? 8 : 7;
        return width;
    }

    /// <summary>A label in the menus' capitals and small capitals, in white or <paramref name="tint"/>; returns where it ends.</summary>
    public float Letters(string text, float x, float y, Vector4? tint = null)
    {
        foreach (char character in text)
        {
            if (character is >= 'A' and <= 'Z')
            {
                var (gx, gw) = Capitals[character - 'A'];
                Quad("result_letters", x, y, gw, 16, tint ?? White, new Vector4(gx / 259f, 0f, gw / 259f, 16 / 27f));
                x += gw;
            }
            else if (character is >= 'a' and <= 'z')
            {
                var (gx, gw) = SmallCapitals[character - 'a'];
                Quad("result_letters", x, y + 5, gw, 11, tint ?? White, new Vector4(gx / 259f, 16 / 27f, gw / 259f, 11 / 27f));
                x += gw;
            }
            else if (character == '.') { Quad("", x + 1, y + 13, 2, 2, new Vector4(0.85f, 0.85f, 0.85f, 1f)); x += 4; }
            // The colon of the Save screen's "Shion:Lv", two such dots with room on both sides.
            else if (character == ':')
            {
                Quad("", x + 3, y + 7, 2, 2, new Vector4(0.85f, 0.85f, 0.85f, 1f));
                Quad("", x + 3, y + 13, 2, 2, new Vector4(0.85f, 0.85f, 0.85f, 1f));
                x += 8;
            }
            // The letters hold no slash; the font's own stands in, as tall as a capital.
            else if (character == '/') { Text("/", x - 1, y - 3, tint); x += 8; }
            else x += 7;
        }
        return x;
    }

    /// <summary>Figures in the menus' digits, small or large, drawn as the sheet holds them (PrintNumber); returns where they end.</summary>
    public float Figures(string text, float x, float y, bool large = false, int spacing = 0, Vector4? tint = null)
    {
        foreach (char character in text)
        {
            (int gx, int gy, int gw, int gh) = character switch
            {
                >= '0' and <= '9' when large => (11 * (character - '0'), 16, 11, 16),
                >= '0' and <= '9' => (10 * (character - '0'), 32, 10, 13),
                ':' => (100, 32, 10, 13),
                '/' => (112, 32, 7, 13),
                '+' => (0, 0, 11, 16),
                '-' => (11, 0, 11, 16),
                '(' => (33, 0, 11, 16),
                ')' => (44, 0, 11, 16),
                _ => (-1, 0, 6, 0),
            };
            float top = gh == 16 && !large ? y - 2 : gh == 13 && large ? y + 2 : y;
            if (gx >= 0) Quad("result_digits", x, top, gw, gh, tint ?? White, new Vector4(gx / 124f, gy / 45f, gw / 124f, gh / 45f));
            x += gw + spacing;
        }
        return x;
    }

    /// <summary>
    /// Text in the game's font, its lines <paramref name="pitch"/> apart; with <paramref name="edged"/> each letter
    /// first inked a texel right, down and both in the font's dark edge, as the message windows ink theirs. Returns where
    /// the last line ends: its right end and its top.
    /// </summary>
    /// <summary>How wide one line of <paramref name="text"/> in the font is, as <see cref="Text"/> lays it out.</summary>
    /// <summary>How many lines <paramref name="text"/> takes in the help's width.</summary>
    public int TextLines(string text) => _font == null ? 1 : Math.Max(1, MessageLayout.Layout(text, _font, 480, 8).Count);

    public float TextWidth(string text) => _font == null ? 0f : MessageLayout.Layout(text, _font, 480, 8) is { Count: > 0 } lines ? lines[0].Width : 0f;

    public Vector2 Text(string text, float x, float y, Vector4? tint = null, bool edged = false, int width = 480, int pitch = 0, int last = 0)
    {
        if (_font == null || !_pictures.TryGetValue(FontPicture, out var atlas)) return new Vector2(x, y);
        // With last, only that many of the text's final rows: a full window that has scrolled on.
        IReadOnlyList<LaidOutLine> lines = MessageLayout.Layout(text, _font, width, last > 0 ? int.MaxValue : 8);
        if (last > 0 && lines.Count > last) lines = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Skip(lines, lines.Count - last));
        int step = pitch > 0 ? pitch : _font.CellHeight;
        foreach (bool face in edged ? new[] { false, true } : new[] { true })
            for (int row = 0; row < lines.Count; row++)
                foreach (var placed in lines[row].Glyphs)
                {
                    var (sx, sy, sw, sh) = _font.GlyphRect(placed.Glyph);
                    var uv = new Vector4(sx / (float)atlas.Width, sy / (float)atlas.Height, sw / (float)atlas.Width, sh / (float)atlas.Height);
                    float gx = x + placed.X, gy = y + row * step;
                    // A letter the message colours (its colour code) takes its colour under the tint.
                    if (face) Quad(FontPicture, gx, gy, sw, sh, (tint ?? White) * new Vector4(placed.Colour.Red / 255f, placed.Colour.Green / 255f, placed.Colour.Blue / 255f, 1f), uv);
                    else foreach (var (dx, dy) in new[] { (1, 0), (0, 1), (1, 1) }) Quad(FontPicture, gx + dx, gy + dy, sw, sh, TextEdge, uv);
                }
        return lines.Count == 0 ? new Vector2(x, y) : new Vector2(x + lines[^1].Width, y + (lines.Count - 1) * step);
    }
}
