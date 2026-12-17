// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Plays through the opening field gameplay (Place 210 Virtual Tutorial -> NPC dialogue & menus -> event cutscene ->
/// next field places) to catch real gameplay bugs, dead-ends, or missing interactions.
/// </summary>
public partial class PlaythroughContracts : Node
{
    public override async void _Ready()
    {
        try
        {
            bool sweepEvents = false, sweepFields = false, sweepInteractions = false, sweepBosses = false;
            string singleEvent = "";
            foreach (string arg in OS.GetCmdlineUserArgs())
            {
                if (arg == "--sweep-events") sweepEvents = true;
                if (arg == "--sweep-fields") sweepFields = true;
                if (arg == "--sweep-interactions") sweepInteractions = true;
                if (arg == "--sweep-bosses") sweepBosses = true;
                if (arg.StartsWith("--event=", StringComparison.Ordinal)) singleEvent = arg["--event=".Length..];
            }

            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);

            if (sweepBosses)
            {
                SweepAllBosses(content);
                GetTree().Quit(0);
                return;
            }
            if (sweepInteractions)
            {
                SweepAllInteractions(content);
                GetTree().Quit(0);
                return;
            }
            if (sweepFields)
            {
                SweepAllFields(content);
                GetTree().Quit(0);
                return;
            }
            if (sweepEvents || singleEvent.Length > 0)
            {
                SweepAllEvents(content, singleEvent);
                GetTree().Quit(0);
                return;
            }

            var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "Field" };
            AddChild(field);

            // Step 1: Enter Place 210 (Encephalon Virtual Tutorial — the first playable field after SCE01001).
            field.Show(content, 210, 1);
            GD.Print($"PLAY: Entered Place 210 (map={field.Place?.Map}, actors={field.Actors.Count}, rigs={field.RigCount}, control={field.HasControl}, winOpen={field.Window?.Open})");

            // Dismiss any intro message/cutscene window until the player has control!
            string lastText = "";
            for (int step = 0; step < 120 && (!field.HasControl || (field.Window is { Open: true })); step++)
            {
                await Frames(1);
                if (field.Window is { Open: true } introWin && introWin.Text != lastText)
                {
                    lastText = introWin.Text;
                    GD.Print($"PLAY [210-intro] WIN speaker='{introWin.Speaker}' waiting={introWin.Waiting} text='{introWin.Text.Replace("\n", " | ")}'");
                }
                if (field.Window is { Waiting: true } introWait) introWait.Press(FieldWindow.ConfirmKey);
            }
            GD.Print($"PLAY: After intro: control={field.HasControl}, winOpen={field.Window?.Open}, jump={field.Jump}");

            if (field.TalkActors.Count == 0)
                throw new InvalidOperationException("Place 210 has no talkable NPC.");
            var npc = field.TalkActors[0];
            GD.Print($"PLAY: Moving player to NPC '{npc.Model}' at {npc.Position} (handler={npc.TalkHandler})");

            // Move the actual player actor node next to the NPC and talk!
            var playerNode = field.Field.Actors["1"];
            playerNode.Position = new Vector3(npc.Position.X, npc.Position.Y, npc.Position.Z + 1.0f);
            await Frames(2);

            // Step 2: Talk to KOS-MOS and play through dialogue + menus until Place 210 jumps!
            bool talked = field.Talk();
            if (!talked) throw new InvalidOperationException("Failed to talk to KOS-MOS in Place 210.");

            string lastMenu = "";
            for (int step = 0; step < 300 && field.Jump == null; step++)
            {
                await Frames(1);
                if (field.Window is { Open: true } win && win.Text != lastText)
                {
                    lastText = win.Text;
                    GD.Print($"PLAY [210] WIN speaker='{win.Speaker}' waiting={win.Waiting} text='{win.Text.Replace("\n", " | ")}'");
                }
                if (field.Menu is { Items.Count: > 0, Ended: false } menu)
                {
                    string joined = string.Join(" / ", menu.Items);
                    if (joined != lastMenu)
                    {
                        lastMenu = joined;
                        GD.Print($"PLAY [210] MENU items=[{joined}] cursor={menu.Cursor}");
                    }
                    // Choose the last option if it looks like Skip/End, otherwise first.
                    for (int i = 0; i < menu.Items.Count; i++)
                    {
                        if (menu.Items[i].Contains("Switch", StringComparison.OrdinalIgnoreCase)
                            || menu.Items[i].Contains("End", StringComparison.OrdinalIgnoreCase)
                            || menu.Items[i].Contains("Skip", StringComparison.OrdinalIgnoreCase)
                            || menu.Items[i].Contains("Quit", StringComparison.OrdinalIgnoreCase)
                            || menu.Items[i].Contains("Yes", StringComparison.OrdinalIgnoreCase))
                        {
                            menu.SetCursor(i);
                            break;
                        }
                    }
                    GD.Print($"PLAY [210] MENU choosing [{menu.Cursor}] '{menu.Items[menu.Cursor]}'");
                    menu.Choose();
                    continue;
                }
                if (field.Window is { Waiting: true } waiting)
                {
                    waiting.Press(FieldWindow.ConfirmKey);
                }
            }

            if (field.Jump is not { } jump1)
                throw new InvalidOperationException($"Place 210 Talk_npc1 did not produce a jump after 300 steps! (unfinished='{field.Unfinished}', control={field.HasControl}, winOpen={field.Window?.Open}, menuEnded={field.Menu?.Ended})");

            GD.Print($"PLAY: Place 210 jumped to {(jump1.Event ? "EVENT" : "FIELD")} {jump1.Place} (entrance={jump1.Entrance})");

            // Step 3: If it jumped to an event cutscene, run that cutscene on SceneStage to its exit!
            int nextField = jump1.Place;
            int nextEntrance = jump1.Entrance;
            if (jump1.Event)
            {
                var evPlace = content.Place(jump1.Place | 0x10000000)
                    ?? throw new InvalidOperationException($"Event {jump1.Place} is not installed in places.");
                GD.Print($"PLAY: Running Event {jump1.Place} (stage={evPlace.Stage}, map={evPlace.Map})");
                var stage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = "Scene" };
                AddChild(stage);
                stage.Show(content, evPlace);
                var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
                field.State.Bind(natives);
                stage.Bind(natives);
                using var doc = JsonDocument.Parse(content.StageScript(evPlace.Stage));
                var script = new SceneScript(doc.RootElement, natives);
                script.Start();
                int ticks = 0;
                int messages = 0;
                string prevMsg = "";
                while (!script.Ended && ticks < 20000)
                {
                    if (script.Movie != null) script.Finished();
                    script.Advance();
                    stage.Advance(script.Tick);
                    if (script.Message.Length > 0 && script.Message != prevMsg)
                    {
                        prevMsg = script.Message;
                        messages++;
                    }
                    ticks++;
                }
                GD.Print($"PLAY: Event {jump1.Place} ended={script.Ended} ticks={ticks} messages={messages} exit={script.Exit} unpresented={script.Unpresented.Count}");
                foreach (var (sig, cnt) in script.Unpresented)
                    GD.Print($"  UNPRESENTED in {evPlace.Stage}: {sig} x{cnt}");
                stage.QueueFree();
                if (!script.Ended || script.Exit is not { } evExit)
                    throw new InvalidOperationException($"Event {jump1.Place} ({evPlace.Stage}) did not end cleanly after {ticks} ticks.");
                if (!evExit.Event)
                {
                    nextField = evExit.Scene;
                    nextEntrance = evExit.Entrance;
                }
            }

            // Step 4: Enter Place 9001 (JumpBattle), fight and win the turn-based BattleEncounter, then follow
            // PostBattleEvent(9001) -> EV1020 (SCE01002) -> Place 230 (MC_VOK23) -> Place 240 (MC_VOK24)!
            GD.Print($"PLAY: Entering next field place {nextField} (entrance={nextEntrance})");
            field.Show(content, nextField, nextEntrance);
            GD.Print($"PLAY: Place {nextField} loaded (map={field.Place?.Map}, actors={field.Actors.Count}, rigs={field.RigCount}, talk={field.TalkActors.Count}, touch={field.TouchActors.Count}, breakables={field.BreakableActors.Count}, control={field.HasControl})");
            await Frames(3);
            if (field.PendingBattle is not { } battle || battle.Group != 3 || (battle.Mode & 8) == 0)
                throw new InvalidOperationException($"Place {nextField} should trigger JumpBattle group 3, got {field.PendingBattle}.");
            GD.Print($"PLAY: Place {nextField} triggered PendingBattle group={battle.Group} mode={battle.Mode} source={battle.Source.Model}");
            field.ClearPendingBattle();

            var combat = new BattleSession(catalog: content.Catalog);
            BattleOutcome? outcome = null;
            combat.Finished += (res, _, _) => outcome = res;
            combat.Start(battle, field.State, nextField);
            int rounds = 0;
            while (combat.Active && rounds < 40)
            {
                combat.ExecuteAction(rounds % 2 == 0 ? BattleActionKind.Tech : BattleActionKind.Attack);
                rounds++;
            }
                        if (outcome != BattleOutcome.Victory)
                throw new InvalidOperationException($"Expected Victory in Place {nextField} battle, got {outcome} after {rounds} turns.");
            GD.Print($"PLAY: Won Place {nextField} battle in {rounds} turns (gold={field.State.Gold})");
            // The tutorial's three drones are worth 2 experience and a T, E and S point each, and no money (batdat's gain
            // records 115-117): the longplay's result screen shows each of the two +3 experience, 37 to the next level.
            // The 6 experience is split among the members still standing: when the Drone's grenade fells one, the other
            // takes it all (34 to the next level).
            int standing = combat.Rewards.Count, share = standing > 0 ? 6 / standing : 0;
            if (combat.RewardMoney != 0 || standing is < 1 or > 2 || combat.Rewards.Any(r => r.Gain.Experience != share || r.Gain.Tech < 1 || r.Levels != 0)
                || combat.Rewards.Any(r => field.State.Vitals(r.Character).ToNextLevel(field.State.Units) != 40 - share))
                throw new InvalidOperationException($"The tutorial battle's rewards differ from the retail's: {string.Join(", ", combat.Rewards)} money {combat.RewardMoney}.");
            // calcLvUp: a level grows each statistic toward the growth table's level-99 mark. Shion (3) starts her HP's
            // growth at 80 with 1,404 to reach, so level 2 adds (100 × 1,324 ÷ 98 + 25) ÷ 50 = 27, and strength
            // (8 toward 79) adds (100 × 71 ÷ 98 + 25) ÷ 50 = 1.
            var grower = new GameState { Units = field.State.Units };
            var shion = grower.Vitals(3);
            int hpBefore = shion.MaxHp, strengthBefore = shion.Attack;
            if (shion.AwardProgress(40, 0, 0, 0, grower.Units) != 1 || shion.MaxHp != hpBefore + 27 || shion.Attack != strengthBefore + 1)
                throw new InvalidOperationException($"Shion's level 2 should add 27 HP and 1 strength: level {shion.Level}, HP {hpBefore} -> {shion.MaxHp}, strength {strengthBefore} -> {shion.Attack}.");
            // dataEtherInitGet and dataEthGet: Shion starts with Medica alone, whose technique takes 2 EP (calcTakeEpGet) and
            // restores her ether attack × its power of 5 (calcDmg's kind 1), as the longplay's Ether screen shows.
            int medica = grower.Units!.EtherTechnique(1);
            if (!shion.Ethers.SequenceEqual(new[] { 1 }) || grower.Units.EpCost(medica) != 2 || !grower.Units.Restores(medica) || grower.Units.Power(medica) != 5
                || field.State.EtherTexts is not { Length: 79 } etherTexts || etherTexts[0].Name != "Medica" || etherTexts[0].Description[1] != "HP recovery/Low")
                throw new InvalidOperationException($"Shion's ethers differ from the retail's: [{string.Join(", ", shion.Ethers)}], Medica technique {medica} costs {grower.Units.EpCost(medica)}.");
            GD.Print($"PLAYTHROUGH: Shion at level {shion.Level} has ether attack {shion.EtherAttack}; Medica restores {shion.EtherAttack * grower.Units.Power(medica)}.");

            // ev1032's list plays the Hilbert effect's movie 1003B2 before SCE01003B2 runs, as the longplay shows it from
            // 2423 s to 2531 s, after the Drone GX battle.
            var ev1032 = content.Place(1032 | 0x10000000) ?? throw new InvalidOperationException("EV1032 not installed.");
            if (!ev1032.Movies.SequenceEqual(new[] { "1003B2" }) || ev1032.Stage != "SCE01003B2")
                throw new InvalidOperationException($"EV1032 should play 1003B2 before SCE01003B2: [{string.Join(", ", ev1032.Movies)}] then {ev1032.Stage}.");
            using (var hilbert = content.Catalog.OpenSceneMovie("1003B2") ?? throw new InvalidOperationException("The movie 1003B2 does not open."))
            {
                if (hilbert.Sound.Seconds is < 105 or > 110)
                    throw new InvalidOperationException($"The movie 1003B2 should last the 108 s the longplay plays it for: {hilbert.Sound.Seconds:0.0} s.");
                GD.Print($"PLAYTHROUGH: EV1032 plays 1003B2 ({hilbert.Sound.Seconds:0.0} s) before SCE01003B2.");
            }

            int postEvent = BattleRules.PostBattleEvent(nextField);
            if (postEvent != 1020) throw new InvalidOperationException($"Expected PostBattleEvent(9001) == 1020, got {postEvent}.");
            var ev1020 = content.Place(postEvent | 0x10000000) ?? throw new InvalidOperationException("EV1020 not installed.");
            var postStage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = "PostBattleScene" };
            AddChild(postStage);
            postStage.Show(content, ev1020);
            var postNatives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
            field.State.Bind(postNatives);
            postStage.Bind(postNatives);
            using (var evDoc = JsonDocument.Parse(content.StageScript(ev1020.Stage)))
            {
                var evScript = new SceneScript(evDoc.RootElement, postNatives);
                evScript.Start();
                int evTicks = 0;
                while (!evScript.Ended && evTicks < 15000)
                {
                    if (evScript.Movie != null) evScript.Finished();
                    evScript.Advance();
                    postStage.Advance(evScript.Tick);
                    evTicks++;
                }
                GD.Print($"PLAY: Post-battle Event {postEvent} ({ev1020.Stage}) ended={evScript.Ended} ticks={evTicks} exit={evScript.Exit}");
                if (!evScript.Ended || evScript.Exit is not { Event: false, Scene: 230 } labExit)
                    throw new InvalidOperationException($"EV1020 should exit to field 230, got ended={evScript.Ended} exit={evScript.Exit}.");
                nextField = labExit.Scene;
                nextEntrance = labExit.Entrance;
            }
            postStage.QueueFree();

            // Step 5: Enter Place 230 (Woglinde KOS-MOS Lab) from EV1020 -> verify spawn doesn't bounce, dismiss intro,
            // test remapped ps_circle input, and walk onto exit floor group to jump to Place 240!
            field.Show(content, nextField, nextEntrance);
            await Frames(3);
            GD.Print($"PLAY: Entered Place {nextField} at location {field.State.Location}");
            if (field.Jump != null)
                throw new InvalidOperationException($"Place 230 bounced immediately on spawn to {field.Jump}.");
            // The lab's intro talks and asks (its menus are answered with their first item) until the player has control.
            for (int step = 0; step < 3000 && !(field.HasControl && field.Window is not { Open: true }); step++)
            {
                if (field.Menu is { Ended: false, Items.Count: > 0 } menu) menu.Choose();
                else if (field.Window is { Open: true, Waiting: true }) field.Press(FieldWindow.ConfirmKey);
                await Frames(2);
            }
            // Find a non-zero floor group triangle in MC_VOK23 and step the player onto it to trigger the door jump
            // (ST0230.entered waits 30 ticks for the door effect before calling jumpCF(240, 5)).
            var exitPos = GroupTrianglePoint(content, "MC_VOK23", 1);
            if (exitPos is { } door)
            {
                field.Field.Actors[field.PlayerNode].Position = door;
                for (int step = 0; step < 240 && field.Jump == null; step++) await Frames(1);
                GD.Print($"PLAY: Stepped onto MC_VOK23 floor group -> jump={field.Jump} at {door}");
                if (field.Jump is not { Event: false } nextRoom)
                    throw new InvalidOperationException("Stepping onto MC_VOK23 exit floor group did not jump to the next room.");
                field.Show(content, nextRoom.Place, nextRoom.Entrance);
                await Frames(3);
                GD.Print($"PLAY: Entered Place {nextRoom.Place} (map={field.Place?.Map}, actors={field.Actors.Count}, rigs={field.RigCount}, breakables={field.BreakableActors.Count})");
            }

            // Step 5b: Shoot a breakable crate in Place 240 (ST0240.broken), then walk through Woglinde rooms
            // (240 -> 250 -> 240 -> 260 -> 240 -> 220) via real floor-group door transitions!
            if (field.BreakableActors.Count > 0)
            {
                // The first object the player can see and shoot (the place's invisible trigger points are not shot).
                var crate = field.BreakableActors.First(actor => actor.Visible && !actor.Broken);
                bool shot = field.Shoot(crate.Position);
                for (int step = 0; step < 30 && !crate.Gone; step++) await Frames(1);
                GD.Print($"PLAY: Shot crate in Place 240 (shot={shot}, broken={crate.Broken}, gone={crate.Gone})");
                if (!shot || !crate.Broken)
                    throw new InvalidOperationException($"Failed to break crate in Place 240 (shot={shot}, broken={crate.Broken}).");
            }
            var visitedWoglinde = new HashSet<int>();
            foreach (int group in AllFloorGroups(content, "MC_VOK24"))
            {
                if (GroupTrianglePoint(content, "MC_VOK24", group) is not { } doorPt) continue;
                field.Show(content, 240, 6);
                await Frames(2);
                for (int step = 0; step < 600 && !(field.HasControl && field.Window is not { Open: true }); step++)
                {
                    if (field.Menu is { Ended: false, Items.Count: > 0 } menu) menu.Choose();
                    else if (field.Window is { Open: true, Waiting: true }) field.Press(FieldWindow.ConfirmKey);
                    await Frames(2);
                }
                field.Field.Actors[field.PlayerNode].Position = doorPt;
                for (int step = 0; step < 240 && field.Jump == null; step++) await Frames(1);
                if (field.Jump is { Event: false } dest && visitedWoglinde.Add(dest.Place))
                {
                    field.Show(content, dest.Place, dest.Entrance);
                    await Frames(2);
                    GD.Print($"PLAY: Woglinde door group {group} -> Place {dest.Place} (map={field.Place?.Map}, actors={field.Actors.Count}, rigs={field.RigCount})");
                }
            }
            if (!visitedWoglinde.Contains(250) || !visitedWoglinde.Contains(230) || !visitedWoglinde.Contains(220))
                throw new InvalidOperationException($"Expected Place 240 doors to reach 250, 230, and 220; reached [{string.Join(", ", visitedWoglinde)}].");

            // Step 5c: Enter Place 390 (Elsa Shop), talk to TalkNPC1 (proving wait(FieldWindow) completes cleanly!),
            // then with Elsa shop flag 3001=1 talk again to trigger Runtime.enterShop(1)!
            field.Show(content, 390, 1);
            await Frames(3);
            var shopNpc = field.TalkActors.FirstOrDefault(a => a.TalkHandler == "TalkNPC1")
                ?? throw new InvalidOperationException("Elsa Place 390 missing TalkNPC1 shopkeeper.");
            for (int attempt = 0; attempt < 2 && field.PendingShop < 0; attempt++)
            {
                if (attempt == 1) field.State.SetFlag(3001, 2, 1);
                bool shopTalked = field.Talk(shopNpc.Position);
                GD.Print($"PLAY: Elsa Place 390 TalkNPC1 attempt={attempt} talked={shopTalked} visible={shopNpc.Visible}");
                if (!shopTalked)
                    throw new InvalidOperationException($"Elsa Place 390 TalkNPC1 attempt {attempt} failed to start (stuck wait?).");
                // The script may wait (ST0390 waits 30 ticks after its last window before it opens the shop).
                for (int step = 0, idle = 0; step < 1500 && field.PendingShop < 0; step++)
                {
                    if (field.Menu is { Items.Count: > 0, Ended: false } sm)
                    {
                        GD.Print($"PLAY [390] MENU items=[{string.Join(" / ", sm.Items)}] cursor={sm.Cursor}");
                        if (sm.Items.Count > 1 && sm.Cursor == 0) sm.Move(1);
                        sm.Choose();
                    }
                    else if (field.Window is { Open: true, Waiting: true })
                    {
                        field.Press(FieldWindow.ConfirmKey);
                    }
                    else if (field.Window is not { Open: true } && field.HasControl && ++idle > 90)
                    {
                        break;
                    }
                    await Frames(1);
                }
            }
            GD.Print($"PLAY: Elsa Place 390 TalkNPC1 -> PendingShop={field.PendingShop}");
            if (field.PendingShop < 0)
                throw new InvalidOperationException("Elsa Place 390 TalkNPC1 did not trigger Runtime.enterShop.");
            field.ClearPendingShop();
            field.Show(content, 240, 6);
            await Frames(2);

            // Step 6: Buy a Med Kit S, trigger a field battle, use the item in combat, and win! The tutorial battle pays no
            // money (its drones' gain records hold none), so the purse is given what the purchase costs.
            field.State.AddGold(40);
            int goldBeforeShop = field.State.Gold;
            if (!field.State.RemoveGold(40))
                throw new InvalidOperationException($"Expected at least 40 Gold before the shop, got {goldBeforeShop}.");
            field.State.AddItem(1, 1);
            if (!field.State.HasItem(1, 1) || field.State.Gold != goldBeforeShop - 40)
                throw new InvalidOperationException("Shop purchase did not update Gold/Items.");
            GD.Print($"PLAY: Bought Med Kit S (gold {goldBeforeShop} -> {field.State.Gold})");

            // Step into a field enemy if one is present in Place 240, otherwise enter Place 9002 (forced story battle).
            if (field.Field.Actors.TryGetValue("1", out var pActor))
            {
                foreach (var a in field.Actors)
                {
                    if (a.Model.Contains("gno", StringComparison.OrdinalIgnoreCase) || a.Model.Contains("ene", StringComparison.OrdinalIgnoreCase))
                    {
                        pActor.Position = new Vector3(a.Position.X, a.Position.Y, a.Position.Z);
                        await Frames(2);
                        field.CheckEncounters();
                        if (field.PendingBattle != null) break;
                    }
                }
            }
            if (field.PendingBattle is null)
            {
                field.Show(content, 9002, 1);
                await Frames(3);
                field.CheckEncounters();
            }
            if (field.PendingBattle is not { } battle2)
                throw new InvalidOperationException("Expected a second battle encounter to trigger.");
            field.ClearPendingBattle();
            var combat2 = new BattleSession(catalog: content.Catalog);
            BattleOutcome? outcome2 = null;
            combat2.Finished += (res, _, _) => outcome2 = res;
            combat2.Start(battle2, field.State, field.Place?.Id ?? 9002);
            // Take 1 round using AGWS, Ether, Boost, and Med Kit S, then finish the fight to verify RPG progression!
            combat2.ExecuteAction(BattleActionKind.Agws);
            combat2.ExecuteAction(BattleActionKind.Ether);
            combat2.ExecuteAction(BattleActionKind.Boost);
            combat2.ExecuteAction(BattleActionKind.Item);
            if (field.State.HasItem(1, 1))
                throw new InvalidOperationException("Battle Item action did not consume Med Kit S.");
            int rounds2 = 4;
            while (combat2.Active && rounds2 < 40)
            {
                combat2.ExecuteAction(rounds2 % 2 == 0 ? BattleActionKind.Tech : BattleActionKind.Attack);
                rounds2++;
            }
            // Points go to the members still standing at the end, so the check follows one of them.
            int leadId = (combat2.Party.FirstOrDefault(member => member.Alive) ?? combat2.Party[0]).CharacterId;
                        if (outcome2 != BattleOutcome.Victory)
                throw new InvalidOperationException($"Expected Victory in second battle, got {outcome2}.");
            battle2.Source.Visible = false;
            var leadVitals = field.State.Vitals(leadId);
            if (leadVitals.TechPoints <= 0 || leadVitals.EtherPoints <= 0 || leadVitals.SkillPoints <= 0)
                throw new InvalidOperationException($"Expected T.Pts/E.Pts/S.Pts rewards after battle for {leadVitals.Name}, got T={leadVitals.TechPoints} E={leadVitals.EtherPoints} S={leadVitals.SkillPoints}.");
            GD.Print($"PLAY: Won second battle with AGWS+Ether+Boost+Item in {rounds2} turns (gold={field.State.Gold}, {leadVitals.Name} Lv.{leadVitals.Level}, T={leadVitals.TechPoints}, E={leadVitals.EtherPoints}, S={leadVitals.SkillPoints})");

            // Step 7: Save Game + Load round-trip via GameState.SaveTo / LoadFrom (including persistent party vitals).
            string savePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"saga-playthrough-save-{System.Environment.ProcessId}.json");
            int savedGold = field.State.Gold;
            int savedLocation = field.State.Location;
            int savedLeader = field.State.Leader;
            int savedPlace = field.Place?.Id ?? 240;
            int savedHp = field.State.Vitals(1).Hp;
            field.State.SaveTo(savePath, savedPlace, 1);
            field.State.Reset();
            var savePoint = field.State.LoadFrom(savePath);
            System.IO.File.Delete(savePath);
            if (savePoint is not { Place: int loadedPlace } || loadedPlace != savedPlace || field.State.Gold != savedGold || field.State.Location != savedLocation || field.State.Leader != savedLeader || field.State.Vitals(1).Hp != savedHp)
                throw new InvalidOperationException($"Save/Load mismatch: place {savePoint?.Place}/{savedPlace}, gold {field.State.Gold}/{savedGold}, loc {field.State.Location}/{savedLocation}, leader {field.State.Leader}/{savedLeader}, hp {field.State.Vitals(1).Hp}/{savedHp}.");
            field.State.RecoverAll();
            if (field.State.Vitals(1).Hp != field.State.Vitals(1).MaxHp)
                throw new InvalidOperationException($"RecoverAll did not restore Shion HP ({field.State.Vitals(1).Hp}/{field.State.Vitals(1).MaxHp}).");
            GD.Print($"PLAY: Save/Load + Vitals + RecoverAll verified (place={savedPlace}, gold={savedGold}, hp={savedHp}->{field.State.Vitals(1).Hp})");

            // Step 8: Verify MC_DYU04 (Durandal, place 1740) loads cleanly and late-game forced battles map to valid cutscenes.
            field.Show(content, 1740, 1);
            await Frames(2);
            if (field.Place?.Map != "MC_DYU04")
                throw new InvalidOperationException($"Expected MC_DYU04 for place 1740, got {field.Place?.Map}.");
            GD.Print($"PLAY: Loaded Place 1740 (MC_DYU04, actors={field.Actors.Count}, rigs={field.RigCount})");

            // Step 8b: Play through mid-game and late-game forced battles -> post-battle cutscenes -> next field!
            foreach (int bossPlace in new[] { 9011, 9021, 9025 })
            {
                field.Show(content, bossPlace, 1);
                await Frames(3);
                field.CheckEncounters();
                if (field.PendingBattle is not { } bossBattle)
                    throw new InvalidOperationException($"Forced battle place {bossPlace} did not trigger PendingBattle.");
                field.ClearPendingBattle();
                var bossCombat = new BattleSession();
                BattleOutcome? bossOutcome = null;
                bossCombat.Finished += (res, _, _) => bossOutcome = res;
                bossCombat.Start(bossBattle, field.State, bossPlace);
                int bRounds = 0;
                while (bossCombat.Active && bRounds < 60)
                {
                    bossCombat.ExecuteAction(bRounds % 2 == 0 ? BattleActionKind.Tech : BattleActionKind.Attack);
                    bRounds++;
                }
                                if (bossOutcome != BattleOutcome.Victory)
                    throw new InvalidOperationException($"Expected Victory in Place {bossPlace}, got {bossOutcome}.");

                int evId = BattleRules.PostBattleEvent(bossPlace);
                var evPlace = content.Place(evId | 0x10000000)
                    ?? throw new InvalidOperationException($"Post-battle cutscene {evId} for {bossPlace} not installed.");
                var evStage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = $"Ev_{evId}" };
                AddChild(evStage);
                evStage.Show(content, evPlace);
                var evNatives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
                field.State.Bind(evNatives);
                evStage.Bind(evNatives);
                SceneExit? evExit = null;
                int evTicks = 0;
                using (var doc = JsonDocument.Parse(content.StageScript(evPlace.Stage)))
                {
                    var s = new SceneScript(doc.RootElement, evNatives);
                    s.Start();
                    while (!s.Ended && evTicks < 20000)
                    {
                        if (s.Movie != null) s.Finished();
                        s.Advance();
                        evStage.Advance(s.Tick);
                        evTicks++;
                    }
                    if (!s.Ended) throw new InvalidOperationException($"Post-battle cutscene {evId} ({evPlace.Stage}) did not end.");
                    evExit = s.Exit;
                }
                evStage.QueueFree();
                GD.Print($"PLAY: Boss Place {bossPlace} (won in {bRounds} turns) -> EV{evId} ({evPlace.Stage}, {evTicks} ticks) -> exit={evExit}");
                // Follow the cutscene's exit: either enter the destination field place or run the chained cutscene!
                if (evExit is { Event: false } nextPl && content.Place(nextPl.Scene) != null)
                {
                    field.Show(content, nextPl.Scene, nextPl.Entrance);
                    await Frames(2);
                    GD.Print($"PLAY:   Followed EV{evId} -> Field Place {nextPl.Scene} (map={field.Place?.Map}, actors={field.Actors.Count}, rigs={field.RigCount})");
                }
                else if (evExit is { Event: true } chainEv && content.Place(chainEv.Scene | 0x10000000) is { } chainPlace)
                {
                    var cStage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = $"Ev_{chainEv.Scene}" };
                    AddChild(cStage);
                    cStage.Show(content, chainPlace);
                    var cNatives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
                    field.State.Bind(cNatives);
                    cStage.Bind(cNatives);
                    int cTicks = 0;
                    SceneExit? cExit = null;
                    using (var cdoc = JsonDocument.Parse(content.StageScript(chainPlace.Stage)))
                    {
                        var cs = new SceneScript(cdoc.RootElement, cNatives);
                        cs.Start();
                        while (!cs.Ended && cTicks < 20000)
                        {
                            if (cs.Movie != null) cs.Finished();
                            cs.Advance();
                            cStage.Advance(cs.Tick);
                            cTicks++;
                        }
                        if (!cs.Ended) throw new InvalidOperationException($"Chained cutscene {chainEv.Scene} ({chainPlace.Stage}) did not end.");
                        cExit = cs.Exit;
                    }
                    cStage.QueueFree();
                    GD.Print($"PLAY:   Chained EV{evId} -> EV{chainEv.Scene} ({chainPlace.Stage}, {cTicks} ticks) -> exit={cExit}");
                }
            }

            GD.Print("PLAYTHROUGH_CONTRACTS_OK");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("PLAYTHROUGH_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    private static int[] AllFloorGroups(RetailContent content, string map)
    {
        if (!content.HasAsset($"map/{map}.groups")) return Array.Empty<int>();
        using var gdoc = JsonDocument.Parse(content.Groups(map));
        var set = new SortedSet<int>();
        foreach (var g in gdoc.RootElement.GetProperty("groups").EnumerateArray())
        {
            int id = g.GetInt32();
            if (id > 0) set.Add(id);
        }
        return set.ToArray();
    }

    private static Vector3? GroupTrianglePoint(RetailContent content, string map, int wantedGroup = -1)
    {
        if (!content.HasAsset($"map/{map}.groups") || !content.HasAsset($"map/{map}.walk")) return null;
        using var gdoc = JsonDocument.Parse(content.Groups(map));
        var groups = gdoc.RootElement.GetProperty("groups");
        int targetTri = -1;
        for (int i = 0; i < groups.GetArrayLength(); i++)
        {
            int g = groups[i].GetInt32();
            if (wantedGroup > 0 ? g == wantedGroup : g > 0) { targetTri = i; break; }
        }
        if (targetTri < 0) return null;
        using var wdoc = JsonDocument.Parse(content.Walkmesh(map));
        var layer = wdoc.RootElement.GetProperty("layers")[0];
        var verts = layer.GetProperty("vertices");
        var tri = layer.GetProperty("triangles")[targetTri].GetProperty("vertices");
        Vector3 sum = Vector3.Zero;
        for (int c = 0; c < 3; c++)
        {
            var v = verts[tri[c].GetInt32()];
            sum += new Vector3(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle());
        }
        return sum / 3f;
    }

    private void SweepAllBosses(RetailContent content)
    {
        int[] bossPlaces = { 9001, 9002, 9003, 9004, 9005, 9011, 9012, 9013, 9014, 9015, 9021, 9022, 9023, 9024, 9025, 9026 };
        var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "SweepBossField" };
        AddChild(field);
        int ok = 0, failed = 0;
        foreach (int placeId in bossPlaces)
        {
            try
            {
                field.State.Reset();
                field.RunPlace(content, placeId, 1);
                field.CheckEncounters();
                if (field.PendingBattle is not { } enc)
                    throw new InvalidOperationException($"Place {placeId} did not trigger PendingBattle.");
                field.ClearPendingBattle();
                var combat = new BattleSession();
                BattleOutcome? outcome = null;
                combat.Finished += (res, _, _) => outcome = res;
                combat.Start(enc, field.State, placeId);
                int turns = 0;
                while (combat.Active && turns < 60)
                {
                    combat.ExecuteAction(turns % 2 == 0 ? BattleActionKind.Tech : BattleActionKind.Attack);
                    turns++;
                }
                                if (outcome != BattleOutcome.Victory)
                    throw new InvalidOperationException($"Battle {placeId} outcome={outcome}.");
                int evId = BattleRules.PostBattleEvent(placeId);
                var evPlace = content.Place(evId | 0x10000000)
                    ?? throw new InvalidOperationException($"EV{evId} not installed.");
                var stage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = $"S_{evId}" };
                AddChild(stage);
                stage.Show(content, evPlace);
                var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
                field.State.Bind(natives);
                stage.Bind(natives);
                int ticks = 0;
                SceneExit? exit = null;
                using (var doc = JsonDocument.Parse(content.StageScript(evPlace.Stage)))
                {
                    var s = new SceneScript(doc.RootElement, natives);
                    s.Start();
                    while (!s.Ended && ticks < 20000)
                    {
                        if (s.Movie != null) s.Finished();
                        s.Advance();
                        stage.Advance(s.Tick);
                        ticks++;
                    }
                    if (!s.Ended) throw new InvalidOperationException($"EV{evId} did not end.");
                    exit = s.Exit;
                }
                stage.QueueFree();
                ok++;
                GD.Print($"BOSS_OK {placeId}: group={enc.Group} turns={turns} -> EV{evId} ({evPlace.Stage}, {ticks} ticks) -> exit={exit}");
            }
            catch (Exception ex)
            {
                failed++;
                GD.Print($"BOSS_FAIL {placeId}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        field.QueueFree();
        GD.Print($"BOSS_SWEEP: total={bossPlaces.Length} ok={ok} failed={failed}");
        if (failed > 0) throw new InvalidOperationException($"{failed} forced boss battles failed.");
    }

    private void SweepAllInteractions(RetailContent content)
    {
        var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "SweepInteract" };
        AddChild(field);
        int talks = 0, touches = 0, breaks = 0, crashed = 0;
        var failures = new List<string>();
        foreach (var place in content.Places.Values)
        {
            if (place.Id > 0xffff || place.Stage.Length == 0) continue;
            try
            {
                field.State.Reset();
                field.RunPlace(content, place.Id, 1);
            }
            catch { continue; }

            foreach (var npc in field.TalkActors)
            {
                if (!npc.Visible || npc.Gone) continue;
                talks++;
                try
                {
                    field.Talk(npc.Position);
                    for (int t = 0; t < 20 && field.Script != null; t++)
                    {
                        if (field.Menu is { Items.Count: > 0, Ended: false } m) m.Choose();
                        if (field.Window is { Open: true, Waiting: true }) field.Press(FieldWindow.ConfirmKey);
                        field.Script.Advance();
                    }
                }
                catch (Exception ex)
                {
                    crashed++;
                    failures.Add($"TALK {place.Id} ({place.Stage}.{npc.TalkHandler}): {ex.GetType().Name}: {ex.Message}");
                }
            }

            foreach (var touch in field.TouchActors)
            {
                if (!touch.Visible || touch.Gone) continue;
                touches++;
                try
                {
                    field.CheckTouch(touch.Position);
                    for (int t = 0; t < 15 && field.Script != null; t++)
                    {
                        if (field.Menu is { Items.Count: > 0, Ended: false } m) m.Choose();
                        if (field.Window is { Open: true, Waiting: true }) field.Press(FieldWindow.ConfirmKey);
                        field.Script.Advance();
                    }
                }
                catch (Exception ex)
                {
                    crashed++;
                    failures.Add($"TOUCH {place.Id} ({place.Stage}.{touch.TouchHandler}): {ex.GetType().Name}: {ex.Message}");
                }
            }

            if (field.BreakableActors.Count > 0)
            {
                var crate = field.BreakableActors[0];
                breaks++;
                try
                {
                    if (field.Shoot(crate.Position))
                        for (int t = 0; t < 10 && field.Script != null; t++) field.Script.Advance();
                }
                catch (Exception ex)
                {
                    crashed++;
                    failures.Add($"BREAK {place.Id} ({place.Stage}): {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        field.QueueFree();
        GD.Print($"INTERACTION_SWEEP: talks={talks} touches={touches} breaks={breaks} crashed={crashed}");
        foreach (string f in failures.Take(30)) GD.Print("  " + f);
    }

    private void SweepAllFields(RetailContent content)
    {
        var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "SweepField" };
        AddChild(field);
        int total = 0, ok = 0, crashed = 0;
        var failures = new List<string>();
        foreach (var place in content.Places.Values)
        {
            if (place.Id > 0xffff || place.Map.Length == 0) continue;
            total++;
            try
            {
                field.State.Reset();
                field.Show(content, place.Id, 1);
                field.CheckEncounters();
                ok++;
            }
            catch (Exception ex)
            {
                crashed++;
                failures.Add($"CRASH field {place.Id} ({place.Stage}/{place.Map}): {ex.GetType().Name}: {ex.Message}");
            }
        }
        field.QueueFree();
        GD.Print($"FIELD_SWEEP: total={total} ok={ok} crashed={crashed}");
        foreach (string f in failures) GD.Print("  " + f);
    }

    private void SweepAllEvents(RetailContent content, string filter = "")
    {
        var state = new GameState();
        var stage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = "SweepScene" };
        AddChild(stage);
        int total = 0, ended = 0, stuck = 0, crashed = 0;
        var failures = new List<string>();
        foreach (var place in content.Places.Values)
        {
            if (place.Id <= 0xffff || place.Stage.Length == 0 || !content.HasAsset($"script/{place.Stage}")) continue;
            if (filter.Length > 0 && !place.Stage.Equals(filter, StringComparison.OrdinalIgnoreCase)) continue;
            total++;
            try
            {
                state.Reset();
                stage.Show(content, place);
                var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
                state.Bind(natives);
                stage.Bind(natives);
                using var doc = JsonDocument.Parse(content.StageScript(place.Stage));
                var script = new SceneScript(doc.RootElement, natives);
                script.Start();
                int ticks = 0;
                while (!script.Ended && ticks < 15000)
                {
                    if (script.Movie != null) script.Finished();
                    script.Advance();
                    stage.Advance(script.Tick);
                    ticks++;
                }
                if (script.Ended) ended++;
                else { stuck++; failures.Add($"STUCK {place.Stage} (ev {place.Id & 0xffff}) after {ticks} ticks"); }
            }
            catch (Exception ex)
            {
                crashed++;
                failures.Add($"CRASH {place.Stage} (ev {place.Id & 0xffff}): {ex.GetType().Name}: {ex.Message}");
                if (filter.Length > 0) GD.Print(ex.ToString());
            }
        }
        stage.QueueFree();
        GD.Print($"EVENT_SWEEP: total={total} ended={ended} stuck={stuck} crashed={crashed}");
        foreach (string f in failures) GD.Print("  " + f);
    }

    private async Task Frames(int count)
    {
        for (int i = 0; i < count; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }
}
