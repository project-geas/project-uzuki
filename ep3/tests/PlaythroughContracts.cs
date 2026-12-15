// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Text.Json;
using Godot;
using Wol.Games.Saga3.Installation;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Tests;

/// <summary>
/// End-to-end headless playthrough contract: Place 1010 script &amp; walkmesh -> CTB Battle -> E.S. Mech Battle ->
/// HaKox minigame -> Multi-slot Save/Load -> Place 1020 transition.
/// </summary>
public partial class PlaythroughContracts : Node
{
    public override void _Ready()
    {
        try
        {
            var content = GetNode<RetailContent>("/root/RetailContent");
            if (!content.Installed)
                throw new InvalidOperationException("Not installed: " + content.Failure);

            var state = new GameState();
            var place1010 = content.Place(1010) ?? throw new InvalidOperationException("Place 1010 missing.");
            using (var doc = JsonDocument.Parse(content.StageScript(1010)))
            {
                var host = new FieldHost(state, content.Catalog);
                var script = new SceneScript(doc.RootElement, host);
                script.Start();
                if (script.Flows.Count != 52)
                    throw new InvalidOperationException($"Expected 52 flows in Place 1010, got {script.Flows.Count}.");
            }

            // Skill Line + Supply Shop + CutscenePlayer
            state.Party[0].SkillPoints = 80;
            var skills = new SkillLineSession();
            skills.Open(state);
            skills.Execute("unlock_spell_ray");
            skills.Execute("close");
            if (!state.Party[0].UnlockedSkills.Contains("spell_ray"))
                throw new InvalidOperationException("SkillLineSession did not unlock spell_ray.");

            var shop = new ShopSession();
            shop.Open(state);
            shop.Execute("buy_weapon");
            shop.Execute("close");

            var cutscene = new CutscenePlayer(content.Catalog);
            if (!cutscene.Start("s000100") || !cutscene.Active)
                throw new InvalidOperationException("CutscenePlayer failed to start s000100.");
            cutscene.Advance(1.0);
            cutscene.Skip();
            if (cutscene.Active)
                throw new InvalidOperationException("CutscenePlayer did not stop on Skip.");

            // Normal CTB encounter
            var battle = new BattleSession();
            battle.Start(new BattleEncounter("Macrophage Interceptor", 2, 1), state);
            int guard = 0;
            while (battle.Active && guard++ < 40)
                battle.Execute(state.BoostGauge >= 100 ? "special" : "attack");
            if (battle.LastOutcome != BattleOutcome.Victory)
                throw new InvalidOperationException("Normal battle did not end in Victory.");

            // E.S. mech encounter
            var esBattle = new BattleSession();
            esBattle.Start(new BattleEncounter("E.S. Levi", 1, 2, Forced: true, EsMechBattle: true), state);
            guard = 0;
            while (esBattle.Active && guard++ < 40)
                esBattle.Execute(esBattle.Party[0].AnimaGauge >= 100 ? "anima" : "attack");
            if (esBattle.LastOutcome != BattleOutcome.Victory)
                throw new InvalidOperationException("E.S. battle did not end in Victory.");

            // Retail U.M.N. Database (DBC.bin + synopsis.txd) & 3D Cutscene (.xep) verification
            var db = new DatabaseSession(null, content.Catalog);
            db.Open(state);
            if (db.RetailEntryCount < 100 || db.RetailSynopsisCount < 150)
                throw new InvalidOperationException($"Expected retail DBC/synopsis entries, got db={db.RetailEntryCount} syn={db.RetailSynopsisCount}");
            db.Execute("next");
            db.Execute("mode");
            db.Execute("next");
            db.Close();

            var xepCutscene = new CutscenePlayer(content.Catalog);
            if (!xepCutscene.Start("s000100") || xepCutscene.CurrentPackage == null || xepCutscene.CurrentPackage.Models.Count < 10)
                throw new InvalidOperationException("Failed to load realtime cutscene s000100.xep package.");
            xepCutscene.Stop();

            // HaKox minigame
            var hakox = new HakoxSession();
            hakox.Start(1);
            hakox.Execute("right"); hakox.Execute("right"); hakox.Execute("right");
            hakox.Execute("down"); hakox.Execute("down");
            if (!hakox.Cleared)
                throw new InvalidOperationException("HaKox stage 1 did not clear.");

            // Save Slot 1, transition to Place 1020, then reload Slot 1
            string tempSaves = Path.Combine(Path.GetTempPath(), $"saga3_playthrough_{Guid.NewGuid():N}");
            try
            {
                var menu = new FieldMenu();
                menu.Open(state, tempSaves);
                menu.Execute("save_1");
                menu.Execute("close");

                var place1020 = content.Place(1020) ?? throw new InvalidOperationException("Place 1020 missing.");
                state.CurrentPlaceId = place1020.Id;
                using (var doc2 = JsonDocument.Parse(content.StageScript(1020)))
                {
                    var script2 = new SceneScript(doc2.RootElement, new FieldHost(state, content.Catalog));
                    script2.Start();
                }

                if (!state.LoadSlot(tempSaves, 1) || state.CurrentPlaceId != 1010)
                    throw new InvalidOperationException("Failed to reload Place 1010 from Save Slot 1.");
            }
            finally
            {
                if (Directory.Exists(tempSaves)) Directory.Delete(tempSaves, recursive: true);
            }

            GD.Print($"PLAYTHROUGH_CONTRACTS_OK: place1010={place1010.Map} gold={state.Gold} lv={state.Party[0].Level}");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("PLAYTHROUGH_CONTRACTS_FAILED: " + error);
            GetTree().Quit(1);
        }
    }
}
