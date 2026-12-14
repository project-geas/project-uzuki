// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Godot;
using Wol.Games.Saga3.Runtime;
using Wol.Games.Saga3.Scenes.Title;

namespace Wol.Games.Saga3.Tests;

/// <summary>
/// Godot headless contract: verifies that the installed title sequence loads retail artwork, fades in to the menu,
/// opens the shared Settings dialog, and launches the translated opening field flow on New Game.
/// </summary>
public partial class TitleSequenceContracts : Node
{
    private TitleSequence _title = null!;
    private int _step;
    private int _waitFrames;

    public override void _Ready()
    {
        var content = GetNode<RetailContent>("/root/RetailContent");
        if (!content.Installed)
        {
            GD.PrintErr("TITLE_CONTRACTS_FAILED: " + content.Failure);
            GetTree().Quit(1);
            return;
        }

        _title = GD.Load<PackedScene>("res://scenes/title/title.tscn").Instantiate<TitleSequence>();
        AddChild(_title);
    }

    public override void _Process(double delta)
    {
        try
        {
            if (_step == 0)
            {
                if (_title.CurrentPhase == TitleSequence.Phase.Menu)
                {
                    CaptureViewport("title_screen.png");
                    // Verify Extra menu (index 2) opens & closes
                    _title.MoveSelection(2);
                    if (_title.SelectedIndex != 2) throw new InvalidOperationException("Menu navigation to Extra failed.");
                    _title.ConfirmSelection();
                    if (!_title.ExtraVisible) throw new InvalidOperationException("Extra menu did not open.");
                    _title.CloseExtraMenu();
                    // Navigate to Settings (index 3) and open it
                    _title.MoveSelection(1);
                    if (_title.SelectedIndex != 3) throw new InvalidOperationException("Menu navigation to Settings failed.");
                    _title.ConfirmSelection();
                    if (!_title.SettingsVisible) throw new InvalidOperationException("Settings dialog did not open.");
                    _step = 1;
                }
            }
            else if (_step == 1)
            {
                // Close settings, return to New Game, and start the translated opening script
                _title.GetNode<AcceptDialog>("Settings").Hide();
                _title.MoveSelection(1); // wraps from 2 -> 0 (New Game)
                if (_title.SelectedIndex != 0) throw new InvalidOperationException("Menu wrap to New Game failed.");
                _title.ConfirmSelection();
                if (_title.CurrentPhase != TitleSequence.Phase.OpeningMovie)
                    throw new InvalidOperationException("New Game did not enter OpeningMovie phase.");
                _title.SkipOpeningMovie();
                if (_title.CurrentPhase != TitleSequence.Phase.RunningScene || _title.ActiveScript == null)
                    throw new InvalidOperationException("Skipping OpeningMovie did not launch translated opening field flow.");
                _step = 2;
                _waitFrames = 0;
            }
            else if (_step == 2)
            {
                if (++_waitFrames < 4) return;
                CaptureViewport("field_1010.png");
                _title.BeginBattle(BattleRules.StoryBosses[0]);
                _step = 3;
                _waitFrames = 0;
            }
            else if (_step == 3)
            {
                if (++_waitFrames < 4) return;
                CaptureViewport("battle_scene.png");
                _title.ExecuteBattleAction("escape");
                _title.OnExitRequested(new SceneExit(false, 1020, 0));
                _step = 4;
                _waitFrames = 0;
            }
            else if (_step == 4)
            {
                if (++_waitFrames < 4) return;
                if (_title.State.CurrentPlaceId != 1020)
                    throw new InvalidOperationException("Failed to transition to Place 1020.");
                CaptureViewport("field_1020.png");
                GD.Print($"TITLE_CONTRACTS_OK: flows={_title.ActiveScript!.Flows.Count} place={_title.State.CurrentPlaceId}");
                GetTree().Quit(0);
            }
        }
        catch (Exception error)
        {
            GD.PrintErr("TITLE_CONTRACTS_FAILED: " + error);
            GetTree().Quit(1);
        }
    }

    private void CaptureViewport(string fileName)
    {
        if (DisplayServer.GetName() == "headless") return;
        string dir = ProjectSettings.GlobalizePath("res://.work/captures");
        Directory.CreateDirectory(dir);
        var img = GetViewport().GetTexture()?.GetImage();
        if (img == null) return;
        // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
        if (GetViewport().UseHdr2D)
            for (int y = 0; y < img.GetHeight(); y++)
                for (int x = 0; x < img.GetWidth(); x++)
                    img.SetPixel(x, y, img.GetPixel(x, y).LinearToSrgb());
        img.SavePng(Path.Combine(dir, fileName));
    }
}
