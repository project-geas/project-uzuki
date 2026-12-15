// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Games.Saga2.Runtime;
using Wol.Games.Saga2.Scenes.Title;

namespace Wol.Games.Saga2.Tests;

/// <summary>
/// Isolated-display render contract for the Xenosaga Episode II title screen: loads the installed retail artwork
/// and ARX-unpacked 512x448 title logo, waits for the fade-in to complete into <see cref="TitleSequence.Phase.Menu"/>,
/// verifies non-black pixels, and captures <c>.work/render_title.png</c>.
/// </summary>
public partial class TitleRenderContracts : Control
{
    private TitleSequence _title = null!;
    private int _menuFrames;

    public override void _Ready()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        var content = GetNode<RetailContent>("/root/RetailContent");
        if (!content.Installed)
        {
            GD.PrintErr("TITLE_RENDER_FAILED: " + content.Failure);
            GetTree().Quit(1);
            return;
        }
        _title = GD.Load<PackedScene>("res://scenes/title/title.tscn").Instantiate<TitleSequence>();
        AddChild(_title);
    }

    public override void _Process(double delta)
    {
        if (_title == null || _title.CurrentPhase != TitleSequence.Phase.Menu) return;
        _menuFrames++;
        if (_menuFrames < 4) return;

        var img = GetViewport().GetTexture().GetImage();
        // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
        if (GetViewport().UseHdr2D)
            for (int ey = 0; ey < img.GetHeight(); ey++)
                for (int ex = 0; ex < img.GetWidth(); ex++)
                    img.SetPixel(ex, ey, img.GetPixel(ex, ey).LinearToSrgb());
        int nonBlack = 0;
        int w = img.GetWidth(), h = img.GetHeight();
        for (int y = 0; y < h; y += 8)
        {
            for (int x = 0; x < w; x += 8)
            {
                var c = img.GetPixel(x, y);
                if (c.R > 0.05f || c.G > 0.05f || c.B > 0.05f) nonBlack++;
            }
        }
        System.IO.Directory.CreateDirectory(".work");
        img.SavePng(".work/render_title.png");
        if (nonBlack < 500)
        {
            GD.PrintErr($"TITLE_RENDER_FAILED: rendered title screen appears blank (nonBlack={nonBlack})");
            GetTree().Quit(1);
            return;
        }
        GD.Print($"TITLE_RENDER_OK: size={w}x{h} nonBlack={nonBlack} phase={_title.CurrentPhase}");
        GetTree().Quit(0);
    }
}
