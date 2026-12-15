// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Runtime;
using Wol.Games.Saga2.Scenes.Title;

namespace Wol.Games.Saga2.Tests;

/// <summary>
/// End-to-end headless playthrough contract: Title -> New Game -> Opening FMV -> Skip -> Place 1010 ->
/// field movement -> live BattleSession over GodotUIOverlay -> Victory rewards -> Save Slot 1 ->
/// Return to Title -> Continue auto-resumes Slot 1 with preserved EXP, flags, and place.
/// </summary>
public partial class PlaythroughContracts : Node
{
    private TitleSequence _title = null!;
    private bool _ran;

    public override void _Ready()
    {
        var content = GetNode<RetailContent>("/root/RetailContent");
        if (!content.Installed)
        {
            GD.PrintErr("PLAYTHROUGH_CONTRACTS_FAILED: " + content.Failure);
            GetTree().Quit(1);
            return;
        }
        _title = GD.Load<PackedScene>("res://scenes/title/title.tscn").Instantiate<TitleSequence>();
        AddChild(_title);
    }

    public override void _Process(double delta)
    {
        if (_ran || _title.CurrentPhase != TitleSequence.Phase.Menu) return;
        _ran = true;

        try
        {
            // 1. New Game -> Opening FMV -> Skip -> Place 1010
            _title.ConfirmSelection();
            if (_title.CurrentPhase != TitleSequence.Phase.OpeningMovie)
                throw new InvalidOperationException("Expected OpeningMovie phase.");
            _title.SkipOpeningMovie();
            if (_title.CurrentPhase != TitleSequence.Phase.RunningScene || _title.ActiveScript == null)
                throw new InvalidOperationException("Expected RunningScene after skipping OpeningMovie.");

            // 2. Walkmesh verification, Save Point dialogue & heal, movement, and place travel (1010 -> 1020 -> 1010)
            if (_title.ActiveWalkmesh == null || _title.ActiveWalkmesh.Triangles.Count != 57)
                throw new InvalidOperationException("Expected 57 walkable triangles on Place 1010 (E2_KML01).");

            _title.State.Party[0].Hp = 50;
            if (!_title.InteractWithNearestActor() || !_title.DialogueWindow.Waiting)
                throw new InvalidOperationException("Save Point interaction did not open FieldWindow dialogue.");
            if (!_title.DialogueWindow.Text.Contains("What is this thing?", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected retail SBL dialogue on Save Point, got '{_title.DialogueWindow.Text}'.");
            if (_title.State.Party[0].Hp != _title.State.Party[0].MaxHp)
                throw new InvalidOperationException("Save Point did not restore party HP.");
            _title.DialogueWindow.Press(FieldWindow.ConfirmKey);
            _title.DialogueWindow.Press(FieldWindow.ConfirmKey);

            // Retail full-screen overlays (Disc Change, Game Over, Ending, Synopsis 01..22)
            _title.ShowDiscChange();
            _title.ShowGameOver();
            _title.ShowEnding();
            _title.ShowSynopsis(1);
            _title.HideScreenOverlay();

            var beforePos = _title.PlayerPosition;
            var walkMid = (_title.ActiveWalkmesh.BoundsMin + _title.ActiveWalkmesh.BoundsMax) * 0.5f;
            var towardCenter = new Vector2(walkMid.X - beforePos.X, walkMid.Z - beforePos.Z);
            if (towardCenter.LengthSquared() < 1e-4f) towardCenter = new Vector2(1f, 0f);
            _title.MovePlayer(towardCenter, 0.25f);
            if (_title.PlayerPosition.DistanceTo(beforePos) < 0.1f)
                throw new InvalidOperationException("Player did not move on the walkmesh.");
            _title.EnterFieldPlace(1020);
            if (_title.State.CurrentPlaceId != 1020 || _title.ActiveScript == null || _title.ActiveWalkmesh == null || _title.ActiveWalkmesh.CameraZones.Count < 100)
                throw new InvalidOperationException("Place transition to 1020 (E2_KML02) failed.");
            _title.EnterFieldPlace(1030);
            if (_title.State.CurrentPlaceId != 1030 || _title.ActiveScript == null)
                throw new InvalidOperationException("Place transition to 1030 (E2_KML03) failed.");
            // Verify sc1030.EOB runs on battle victory in Place 1030 (sets flag 59 = 1)
            _title.StartBattle(new BattleEncounter("U-TIC Soldier", EnemyCount: 1, EnemyLevel: 1, AttackZone.B, AttackZone.C));
            int eobGuard = 0;
            while (_title.Battle.Active && eobGuard++ < 25)
                _title.Battle.Execute(_title.State.BoostGauge >= 100 ? "boost" : "zone_b");
            if (_title.State.GetFlag(59) != 1)
                throw new InvalidOperationException($"Expected sc1030.EOB to set flag 59 = 1 on battle victory, got {_title.State.GetFlag(59)}.");

            // Verify Old Miltia Place 1050 retail script chain: sc1050.kowaremono(102) (flag 20) -> sc1050.segment (Segment #14) -> sc1050.EOB (flag 263)
            _title.EnterFieldPlace(1050);
            if (_title.State.CurrentPlaceId != 1050 || _title.ActiveScript == null)
                throw new InvalidOperationException("Place transition to 1050 failed.");
            _title.State.SetFlag(Wol.Games.Saga2.Installation.SceneTranslation.SwitchArgumentFlagId, 102);
            _title.ActiveScript.StartFlow("sc1050.kowaremono");
            _title.ActiveScript.Advance();
            if (_title.State.GetFlag(20) != 1)
                throw new InvalidOperationException($"Expected sc1050.kowaremono(102) to set flag 20 = 1, got {_title.State.GetFlag(20)}.");
            _title.ActiveScript.StartFlow("sc1050.segment");
            _title.ActiveScript.Advance();
            if (!_title.State.OpenedSegments.Contains(14))
                throw new InvalidOperationException("Expected sc1050.segment to open Segment Address #14.");
            _title.EnterFieldPlace(1010);
            if (_title.State.CurrentPlaceId != 1010 || _title.ActiveScript == null)
                throw new InvalidOperationException("Place transition back to 1010 failed.");

            // 3. Live BattleSession over GodotUIOverlay: multi-enemy character battle + Disc 2 E.S. boss battle
            int beforeItems = _title.State.ItemCount("Med Kit S") + _title.State.ItemCount("Ether Pack S") + _title.State.ItemCount("Med Kit M");
            _title.StartBattle(new BattleEncounter("U-TIC Soldier", EnemyCount: 2, EnemyLevel: 1, AttackZone.B, AttackZone.C));
            if (!_title.Battle.Active || _title.Battle.Enemies.Count != 2) throw new InvalidOperationException("Multi-enemy BattleSession did not start.");
            _title.Battle.Execute("target");
            _title.Battle.Execute("analyze");
            _title.Battle.Execute("stock");
            _title.Battle.Execute("double_tech");
            int guard = 0;
            while (_title.Battle.Active && guard++ < 35)
                _title.Battle.Execute(_title.State.BoostGauge >= 100 ? "boost" : "zone_b");
            if (_title.Battle.LastOutcome != BattleOutcome.Victory)
                throw new InvalidOperationException($"Expected BattleOutcome.Victory, got {_title.Battle.LastOutcome}");
            int earnedExp = _title.State.Party[0].Exp;
            if (earnedExp <= 0) throw new InvalidOperationException("Expected positive EXP after battle victory.");
            int afterItems = _title.State.ItemCount("Med Kit S") + _title.State.ItemCount("Ether Pack S") + _title.State.ItemCount("Med Kit M");
            if (afterItems <= beforeItems) throw new InvalidOperationException("Expected battle victory item drop.");

            // Disc 1 Midgame: Main party -> Second Miltia (1520, E2_MIL02) -> Elsa (2510, E2_ELS01) -> Subconscious Domain (4310, E2_SUI01)
            var content = GetNode<RetailContent>("/root/RetailContent");
            var batData = content.Catalog.LoadBattleData();
            _title.EnterFieldPlace(1520);
            if (_title.State.CurrentPlaceId != 1520) throw new InvalidOperationException("Failed to enter Second Miltia Street (1520).");
            _title.EnterFieldPlace(2510);
            if (_title.State.CurrentPlaceId != 2510) throw new InvalidOperationException("Failed to enter The Elsa (2510).");
            _title.EnterFieldPlace(4310);
            if (_title.State.CurrentPlaceId != 4310) throw new InvalidOperationException("Failed to enter Subconscious Domain (4310).");

            // Disc Change -> Disc 2 Bosses (E.S. Issachar E.S. battle + Albedo 4-hit B->C->C->B Break chain) -> Ending
            _title.ShowDiscChange();
            _title.HideScreenOverlay();
            _title.State.ActiveDisc = 2;
            _title.StartBattle(new BattleEncounter("E.S. Issachar", EnemyCount: 1, EnemyLevel: 6, AttackZone.B, AttackZone.C, IsEsBattle: true));
            if (!_title.Battle.Active || _title.Battle.Party[0].Name != "E.S. Asher")
                throw new InvalidOperationException("Disc 2 E.S. Issachar battle did not stage E.S. units.");
            _title.Battle.Execute("escape");

            _title.StartBattle(new BattleEncounter("Albedo", EnemyCount: 1, EnemyLevel: 7, AttackZone.B, AttackZone.C));
            if (!_title.Battle.Active || _title.Battle.Enemies[0].BreakChain.Length != 4)
                throw new InvalidOperationException("Disc 2 final boss Albedo did not load retail 4-hit Break chain.");
            _title.Battle.Execute("escape");
            _title.ShowEnding();
            _title.HideScreenOverlay();

            // 4. Open portable FieldMenu over GodotUIOverlay, complete G.S. Campaign, unlock Skill, Save Slot 1, Return to Title, Continue
            _title.State.CurrentPlaceId = 1010;
            _title.State.SetFlag(77, 9);
            _title.ToggleFieldMenu();
            if (!_title.FieldMenuOpen) throw new InvalidOperationException("FieldMenu did not open.");
            _title.Menu.Execute("tab_gs");
            _title.Menu.Execute("gs_campaign");
            _title.Menu.Execute("tab_segments");
            _title.Menu.Execute("segment");
            _title.Menu.Execute("tab_citizens");
            _title.Menu.Execute("tab_skills");
            _title.Menu.Execute("skill_next");
            _title.Menu.Execute("tab_shop");
            int goldBeforeShop = _title.State.Gold;
            _title.Menu.Execute("buy_med_s");
            if (_title.State.Gold != goldBeforeShop - 120)
                throw new InvalidOperationException($"Shop purchase did not deduct 120 G (before={goldBeforeShop}, after={_title.State.Gold}).");
            _title.Menu.Execute("tab_es");
            _title.Menu.Execute("cycle_copilot");
            _title.Menu.Execute("cycle_es_weapon");
            _title.Menu.Execute("tab_main");
            _title.State.ActiveDisc = 2;
            _title.State.ClearData = true;
            _title.Menu.Execute("save_1");
            _title.Menu.Execute("title");
            if (_title.CurrentPhase != TitleSequence.Phase.Menu)
                throw new InvalidOperationException("ReturnToTitle via FieldMenu did not return to Menu.");

            _title.State.ResetForNewGame();
            _title.MoveSelection(1); // Continue
            _title.ConfirmSelection();
            if (_title.CurrentPhase != TitleSequence.Phase.RunningScene)
                throw new InvalidOperationException("Continue did not resume saved game.");
            if (_title.State.Party[0].Exp != earnedExp || _title.State.GetFlag(77) != 9
                || _title.State.CurrentPlaceId != 1010 || !_title.State.UnlockedSkills.Contains("Analyze")
                || _title.State.ActiveDisc != 2 || !_title.State.ClearData)
                throw new InvalidOperationException("Continue did not restore saved EXP, flags, skills, disc, ClearData, and place.");

            // Clean up test save slot
            string slot1 = _title.SaveSlotPath(1);
            if (File.Exists(slot1)) File.Delete(slot1);

            GD.Print($"PLAYTHROUGH_CONTRACTS_OK: place={_title.State.CurrentPlaceId} exp={earnedExp} pos={_title.PlayerPosition.X:F1}");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("PLAYTHROUGH_CONTRACTS_FAILED: " + error);
            GetTree().Quit(1);
        }
    }
}
