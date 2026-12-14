// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Games.Saga2.Runtime;
using Wol.Games.Saga2.Scenes.Title;

namespace Wol.Games.Saga2.Tests;

/// <summary>
/// Isolated-display end-to-end live gameplay render contract:
/// 1. Decodes a real 512x448 RGB video frame from <c>movie/s010100.sfd</c> via <c>SfdStream.OpenMovie()</c>
///    and saves <c>.work/render_sfd_frame.png</c>.
/// 2. Enters live playable Field Place 1010 (<c>E2_KML01</c> + <c>chaos00</c> + <c>canan01</c> + <c>motion/chaos00.xap</c>)
///    through <see cref="FieldMap"/> / <c>IPortableFieldPresentation</c>, moves on the walkmesh, triggers the Save Point
///    (<c>sc1010.goteinei</c> setting flag 55 = 1), and captures <c>.work/render_field_live.png</c>.
/// </summary>
public partial class FieldRenderContracts : Control
{
    private TitleSequence _title = null!;
    private int _frames;
    private bool _enteredField;
    private bool _enteredBattle;
    private bool _enteredEsBattle;
    private bool _enteredMil01;
    private bool _openedMenu;
    private bool _openedSkills;
    private bool _enteredCutscene;
    private bool _enteredOverworld;
    private bool _enteredSubconscious;

    public override void _Ready()
    {
        var content = GetNode<RetailContent>("/root/RetailContent");
        if (!content.Installed)
        {
            GD.PrintErr("FIELD_RENDER_FAILED: " + content.Failure);
            GetTree().Quit(1);
            return;
        }

        // 1. Decode and capture a real opening FMV color frame from movie/s010100.sfd via IMediaTools + Mpeg2VideoDecoder
        using var movie = content.Catalog.OpenSceneMoviePlayer("s010100", maxBytes: 8 * 1024 * 1024, allowTranscode: true);
        if (movie == null)
        {
            GD.PrintErr("FIELD_RENDER_FAILED: Could not open movie/s010100.sfd.");
            GetTree().Quit(1);
            return;
        }
        int decoded = 0;
        byte[]? capturedRgb = null;
        int mw = 0, mh = 0;
        for (int i = 0; i < 180 && movie.TryReadPicture(out var pic) && pic is { } frame; i++)
        {
            decoded++;
            mw = frame.Width;
            mh = frame.Height;
            if (i == 179 || capturedRgb == null) capturedRgb = (byte[])frame.Rgb.Clone();
        }
        if (decoded < 60 || capturedRgb == null || mw != 512 || mh != 448)
        {
            GD.PrintErr($"FIELD_RENDER_FAILED: s010100.sfd full-framerate decode failed (decoded={decoded}, {mw}x{mh})");
            GetTree().Quit(1);
            return;
        }
        int minPx = 255, maxPx = 0;
        for (int k = 0; k < capturedRgb.Length; k += 97)
        {
            if (capturedRgb[k] < minPx) minPx = capturedRgb[k];
            if (capturedRgb[k] > maxPx) maxPx = capturedRgb[k];
        }
        if (maxPx - minPx < 20)
        {
            GD.PrintErr($"FIELD_RENDER_FAILED: s010100.sfd frame {decoded} appears flat (rgb=[{minPx}..{maxPx}])");
            GetTree().Quit(1);
            return;
        }
        System.IO.Directory.CreateDirectory(".work");
        var sfdImg = Image.CreateFromData(mw, mh, false, Image.Format.Rgb8, capturedRgb);
        sfdImg.SavePng(".work/render_sfd_frame.png");

        // 2. Mount TitleSequence and jump directly into live 3D Field Place 1010
        _title = GD.Load<PackedScene>("res://scenes/title/title.tscn").Instantiate<TitleSequence>();
        AddChild(_title);
    }

    public override void _Process(double delta)
    {
        _frames++;
        if (!_enteredField && _frames >= 3)
        {
            _enteredField = true;
            _title.EnterFieldPlace(1010);
            _title.InteractWithNearestActor();
            if (_title.State.GetFlag(55) != 1)
            {
                GD.PrintErr($"FIELD_RENDER_FAILED: sc1010.goteinei did not set flag 55 = 1 (got {_title.State.GetFlag(55)})");
                GetTree().Quit(1);
                return;
            }
            return;
        }

        if (_enteredField && !_enteredBattle && _frames >= 10)
        {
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
                    if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f) nonBlack++;
                }
            }
            img.SavePng(".work/render_field_live.png");
            if (nonBlack < 100)
            {
                GD.PrintErr($"FIELD_RENDER_FAILED: live field frame appears blank (nonBlack={nonBlack})");
                GetTree().Quit(1);
                return;
            }
            _enteredBattle = true;
            _title.StartBattle(new BattleEncounter("U-TIC Soldier", 1, 1, AttackZone.B, AttackZone.C));
            return;
        }

        if (_enteredBattle && !_enteredEsBattle && _frames >= 16)
        {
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
                    if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f) nonBlack++;
                }
            }
            img.SavePng(".work/render_battle_live.png");
            if (nonBlack < 100)
            {
                GD.PrintErr($"FIELD_RENDER_FAILED: live 3D battle frame appears blank (nonBlack={nonBlack})");
                GetTree().Quit(1);
                return;
            }
            _enteredEsBattle = true;
            _title.Battle.Execute("escape");
            _title.StartBattle(new BattleEncounter("Proto Omega", 1, 6, AttackZone.B, AttackZone.C, IsEsBattle: true));
            return;
        }

        if (_enteredEsBattle && !_enteredMil01 && _frames >= 22)
        {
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
                    if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f) nonBlack++;
                }
            }
            img.SavePng(".work/render_es_battle_live.png");
            if (nonBlack < 100)
            {
                GD.PrintErr($"FIELD_RENDER_FAILED: live 3D E.S. battle frame appears blank (nonBlack={nonBlack})");
                GetTree().Quit(1);
                return;
            }
            _enteredMil01 = true;
            _title.Battle.Execute("escape");
            var content = GetNode<RetailContent>("/root/RetailContent");
            _title.State.RecruitMainParty(content.Catalog.LoadBattleData());
            // Put KOS-MOS (index 1) as active leader and Shion (index 0) as companion on Second Miltia Street (1520, E2_MIL02)
            _title.State.SwapPartyMembers(0, 1);
            _title.EnterFieldPlace(1520);
            return;
        }

        if (_enteredMil01 && !_openedMenu && _frames >= 28)
        {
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
                    if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f) nonBlack++;
                }
            }
            img.SavePng(".work/render_mil01_kosmos.png");
            if (nonBlack < 100)
            {
                GD.PrintErr($"FIELD_RENDER_FAILED: Second Miltia (1520) frame appears blank (nonBlack={nonBlack})");
                GetTree().Quit(1);
                return;
            }
            _openedMenu = true;
            _title.ToggleFieldMenu();
            _title.Menu.Execute("tab_citizens");
            return;
        }

        if (_openedMenu && !_openedSkills && _frames >= 32)
        {
            var img = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int ey = 0; ey < img.GetHeight(); ey++)
                    for (int ex = 0; ex < img.GetWidth(); ex++)
                        img.SetPixel(ex, ey, img.GetPixel(ex, ey).LinearToSrgb());
            img.SavePng(".work/render_menu_citizens.png");
            _openedSkills = true;
            _title.Menu.Execute("tab_skills");
            return;
        }

        if (_openedSkills && !_enteredCutscene && _frames >= 36)
        {
            var img = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int ey = 0; ey < img.GetHeight(); ey++)
                    for (int ex = 0; ex < img.GetWidth(); ex++)
                        img.SetPixel(ex, ey, img.GetPixel(ex, ey).LinearToSrgb());
            img.SavePng(".work/render_skill_grid.png");
            _enteredCutscene = true;
            _title.Menu.Execute("close");
            _title.State.ActiveDisc = 2;
            _title.EnterFieldPlace(8050);
            _title.HideScreenOverlay();
            return;
        }

        if (_enteredCutscene && !_enteredOverworld && _frames >= 42)
        {
            var img = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int ey = 0; ey < img.GetHeight(); ey++)
                    for (int ex = 0; ex < img.GetWidth(); ex++)
                        img.SetPixel(ex, ey, img.GetPixel(ex, ey).LinearToSrgb());
            img.SavePng(".work/render_cutscene_elsa.png");
            _enteredOverworld = true;
            _title.State.ActiveDisc = 1;
            _title.EnterFieldPlace(1510);
            return;
        }

        if (_enteredOverworld && !_enteredSubconscious && _frames >= 46)
        {
            var img = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int ey = 0; ey < img.GetHeight(); ey++)
                    for (int ex = 0; ex < img.GetWidth(); ex++)
                        img.SetPixel(ex, ey, img.GetPixel(ex, ey).LinearToSrgb());
            img.SavePng(".work/render_overworld_mil01.png");
            _enteredSubconscious = true;
            _title.EnterFieldPlace(4310);
            return;
        }

        if (_enteredSubconscious && _frames >= 52)
        {
            var img = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int ey = 0; ey < img.GetHeight(); ey++)
                    for (int ex = 0; ex < img.GetWidth(); ex++)
                        img.SetPixel(ex, ey, img.GetPixel(ex, ey).LinearToSrgb());
            int w = img.GetWidth(), h = img.GetHeight();
            int nonBlack = 0;
            for (int y = 0; y < h; y += 8)
            {
                for (int x = 0; x < w; x += 8)
                {
                    var c = img.GetPixel(x, y);
                    if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f) nonBlack++;
                }
            }
            img.SavePng(".work/render_subconscious_sui01.png");
            GD.Print($"FIELD_RENDER_OK: size={w}x{h} nonBlack={nonBlack} flag55={_title.State.GetFlag(55)} place={_title.State.CurrentPlaceId} leader={_title.State.Party[0].Name}");
            GetTree().Quit(0);
        }
    }
}
