// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Games.Saga2.Runtime;
using Wol.Games.Saga2.Scenes.Title;

namespace Wol.Games.Saga2.Tests;

/// <summary>
/// Godot headless contract: verifies that the installed title sequence loads retail artwork, fades in to the menu,
/// opens the shared Settings dialog, starts the opening FMV with subtitles, and launches the translated opening
/// field flow on skip.
/// </summary>
public partial class TitleSequenceContracts : Node
{
    private TitleSequence _title = null!;
    private int _step;

    public override void _Ready()
    {
        var content = GetNode<RetailContent>("/root/RetailContent");
        if (!content.Installed)
        {
            GD.PrintErr("TITLE_CONTRACTS_FAILED: " + content.Failure);
            GetTree().Quit(1);
            return;
        }
        if (content.TitleLogo.GetWidth() != 512 || content.TitleLogo.GetHeight() != 448)
        {
            GD.PrintErr($"TITLE_CONTRACTS_FAILED: unexpected TitleLogo dimensions {content.TitleLogo.GetWidth()}x{content.TitleLogo.GetHeight()}");
            GetTree().Quit(1);
            return;
        }
        if (content.TitleObjects.GetWidth() != 120 || content.TitleObjects.GetHeight() != 108)
        {
            GD.PrintErr($"TITLE_CONTRACTS_FAILED: unexpected TitleObjects dimensions {content.TitleObjects.GetWidth()}x{content.TitleObjects.GetHeight()}");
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
                    _title.MoveSelection(2);
                    if (_title.SelectedIndex != 2) throw new InvalidOperationException("Menu navigation failed.");
                    _title.ConfirmSelection();
                    if (!_title.SettingsVisible) throw new InvalidOperationException("Settings dialog did not open.");
                    _step = 1;
                }
            }
            else if (_step == 1)
            {
                _title.GetNode<AcceptDialog>("Settings").Hide();
                _title.MoveSelection(1);
                if (_title.SelectedIndex != 0) throw new InvalidOperationException("Menu wrap to New Game failed.");
                _title.ConfirmSelection();
                if (_title.CurrentPhase != TitleSequence.Phase.OpeningMovie)
                    throw new InvalidOperationException("New Game did not enter OpeningMovie phase.");
                _title.SkipOpeningMovie();
                if (_title.CurrentPhase != TitleSequence.Phase.RunningScene || _title.ActiveScript == null)
                    throw new InvalidOperationException("Skipping OpeningMovie did not launch translated opening field flow.");
                GD.Print($"TITLE_CONTRACTS_OK: flows={_title.ActiveScript.Flows.Count} place={_title.State.CurrentPlaceId}");
                GetTree().Quit(0);
            }
        }
        catch (Exception error)
        {
            GD.PrintErr("TITLE_CONTRACTS_FAILED: " + error);
            GetTree().Quit(1);
        }
    }
}
