// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;
using RetailFontInstaller = Wol.Games.Saga.Installation.SystemFont;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// The game's text font, read from the retail disc and converted through the engine's native GS memory layout. The
/// game uploads the font as 32-bit pixels and samples it as 4-bit texels, so the letters only come out when the
/// layout is right. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class FontContracts : Node
{
    /// <summary>The letters the title's lettering is set in, as their EUC code and the retail glyph's own pixels.</summary>
    private static readonly (int Code, string Pixels)[] Letters =
    {
        (0xa3c1, "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000001100000000000000000133100000000000000003113000000000000000131131000000000000001300310000000000000131001310000000000001310013100000000000031000013000000000001310000131000000000033333333330000000001311111111310000000013000000003100000001310000000013100000013100000000131000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000"),
        (0xa3d3, "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000111111000000000000113333331000000000001310000131000000000131000000131000000001310000000110000000013110000000000000000013111111000000000000003333331100000000000000001131100000000000000000131000000001100000001310000000013100000113100000000013333333310000000000011111110000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000"),
        (0xa3e5, "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000111100000000000000013333100000000000001300003100000000000031000013100000000001311111131000000000013333333300000000000130000000000000000000310000110000000000001311111300000000000001333330000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000"),
        (0xa3e7, "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000013333133100000000001310013100000000000031000013000000000000310000130000000000001311113100000000000011333310000000000001310000000000000000013333333310000000000131111111300000000001300000013000000000013111111310000000000003333330000000000000000000000000000000000000000000000000000000000000000000"),
    };

    public override void _Ready()
    {
        string disc = "", pauseOut = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
            if (argument.StartsWith("--pause-out=", StringComparison.Ordinal)) pauseOut = argument["--pause-out=".Length..];
        }
        try
        {
            if (disc.Length == 0) throw new InvalidOperationException("pass --disc=");
            using var image = RetailDisc.Open(disc);
            var archive = new RetailArchive(image, 0);
            var font = new RetailFontInstaller(archive.Read("font1.tex"), GodotInstallHost.Instance);
            foreach ((int code, string pixels) in Letters)
            {
                var glyph = font.Glyph(code);
                if (glyph.Length != pixels.Length) throw new InvalidOperationException($"Glyph {code:x} should hold {pixels.Length} pixels, not {glyph.Length}.");
                for (int at = 0; at < glyph.Length; at++)
                    if (glyph[at] != pixels[at] - '0')
                        throw new InvalidOperationException($"Glyph {code:x} differs from the retail letter at {at}.");
            }
            var executable = new RetailExecutable(image.ReadFile("SLUS_204.69"));
            var (atlas, metrics) = font.ExportProportional(executable);
            if (atlas.Width != RetailFontInstaller.ProportionalColumns * RetailFontInstaller.CellWidth
                || atlas.Height != (RetailFontInstaller.ProportionalCount / RetailFontInstaller.ProportionalColumns + 1) * RetailFontInstaller.CellHeight)
                throw new InvalidOperationException($"Proportional font atlas is {atlas.Width}x{atlas.Height}.");
            // The times sign the result screen counts items with follows the proportional glyphs, a whole cell wide and inked.
            if ((int?)metrics["times"] != RetailFontInstaller.ProportionalCount || System.Linq.Enumerable.All(font.Glyph(RetailFontInstaller.TimesSign), p => p == 0))
                throw new InvalidOperationException("The font's times sign is missing.");
            var ascii = metrics["ascii"]!.AsArray();
            var lefts = metrics["left"]!.AsArray();
            var widths = metrics["width"]!.AsArray();
            void CheckMetric(char ch, int expectedLeft, int expectedWidth)
            {
                int index = (int)ascii[ch - 0x20]!;
                if (index < 0 || index >= RetailFontInstaller.ProportionalCount)
                    throw new InvalidOperationException($"ASCII '{ch}' has no proportional glyph ({index}).");
                int left = (int)lefts[index]!, width = (int)widths[index]!;
                if (left != expectedLeft || width != expectedWidth)
                    throw new InvalidOperationException($"ASCII '{ch}' (glyph {index}) has left={left}, width={width}, expected ({expectedLeft}, {expectedWidth}).");
            }
            CheckMetric(' ', 0, 5);
            CheckMetric('A', 6, 10);
            CheckMetric('I', 9, 4);
            CheckMetric('i', 9, 4);
            CheckMetric('l', 9, 4);
            CheckMetric('m', 5, 12);
            foreach (char ch in "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789\"%&',-.?!")
            {
                int index = (int)ascii[ch - 0x20]!;
                if (index < 0) throw new InvalidOperationException($"ASCII '{ch}' has no proportional glyph.");
                byte[] pixels = font.ProportionalGlyph(index);
                int inked = 0;
                foreach (byte p in pixels) if (p != 0) inked++;
                if (inked == 0) throw new InvalidOperationException($"Proportional glyph {index} for '{ch}' has no inked pixels.");
            }
            // SceneWindow layout: tag stripping, colour tags and proportional word wrapping within 480 pixels.
            var runtimeFont = RetailFontMetrics.Read(metrics);
            var tagged = MessageLayout.Layout("/[wait(10)]Hello /[color(255,0,0)]world/[color()]!", runtimeFont);
            if (tagged.Count != 1 || tagged[0].Text != "Hello world!")
                throw new InvalidOperationException($"Tag stripping produced {tagged.Count} lines: '{(tagged.Count > 0 ? tagged[0].Text : "")}'.");
            if (tagged[0].Glyphs[0].Colour != new Wol.Engine.Imaging.Rgba32(255, 255, 255, 255) || tagged[0].Glyphs[5].Colour != new Wol.Engine.Imaging.Rgba32(255, 0, 0, 255))
                throw new InvalidOperationException("Colour tag did not colour the expected glyphs.");
            // "mmmm" is 48 px, space is 5 px, so two words are 101 px: fits in 102 px, three words wrap to two lines.
            var wrapped = MessageLayout.Layout("mmmm mmmm mmmm", runtimeFont, maxWidth: 102);
            if (wrapped.Count != 2 || wrapped[0].Text != "mmmm mmmm" || wrapped[1].Text != "mmmm")
                throw new InvalidOperationException($"Proportional word wrap produced: {string.Join(" | ", System.Linq.Enumerable.Select(wrapped, line => $"{line.Text} ({line.Width}px)"))}");
            // Retail pause overlay (0x246398): 512x448 dim quad + centred PAUSE, green Triangle skip prompt and START resume prompt.
            var pause = font.PausePicture(executable);
            if (pause.Width != 512 || pause.Height != 448)
                throw new InvalidOperationException($"Pause picture is {pause.Width}x{pause.Height}, expected 512x448.");
            var corner = pause.Pixel(0, 0);
            if (corner.Red > 2 || corner.Green > 2 || corner.Blue > 2 || Math.Abs(corner.Alpha - 128) > 5)
                throw new InvalidOperationException($"Pause background corner is {corner}, expected half-black dim.");
            int white200 = 0, white256 = 0, green256 = 0, white288 = 0;
            for (int y = 200; y < 224; y++)
                for (int x = 0; x < 512; x++)
                    if (pause.Pixel(x, y) is { Red: > 204, Green: > 204, Blue: > 204 }) white200++;
            for (int y = 256; y < 280; y++)
                for (int x = 0; x < 512; x++)
                {
                    var p = pause.Pixel(x, y);
                    if (p is { Red: > 204, Green: > 204, Blue: > 204 }) white256++;
                    else if (p is { Green: > 178, Red: < 102, Blue: < 102 }) green256++;
                }
            for (int y = 288; y < 312; y++)
                for (int x = 0; x < 512; x++)
                    if (pause.Pixel(x, y) is { Red: > 204, Green: > 204, Blue: > 204 }) white288++;
            if (white200 == 0 || white256 == 0 || green256 == 0 || white288 == 0)
                throw new InvalidOperationException($"Pause picture is missing text bands (y200={white200}, y256={white256}, green={green256}, y288={white288}).");
            if (pauseOut.Length > 0)
            {
                using var pauseImg = Image.CreateFromData(pause.Width, pause.Height, false, Image.Format.Rgba8, pause.Pixels);
                pauseImg.SavePng(pauseOut);
            }
            GD.Print("FONT_CONTRACTS_OK: the retail font's letters, proportional metrics, scene window layout and pause picture match the retail rules");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("FONT_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
