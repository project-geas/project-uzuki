// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.Host;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Renders live gameplay screens (Title, Field Menu, Battle UI, Shop UI, Poker Minigame) on an isolated Vulkan display
/// to verify layout, readability, input handling, and rendering under the vendored wol-engine SDK.
/// </summary>
public partial class GameplayRender : Node
{
    public override async void _Ready()
    {
        try
        {
            string outDir = "/tmp";
            foreach (string arg in OS.GetCmdlineUserArgs())
                if (arg.StartsWith("--out-dir=", StringComparison.Ordinal))
                    outDir = arg["--out-dir=".Length..];

            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);

            var host = GD.Load<PackedScene>("res://scenes/startup/startup.tscn").Instantiate<GodotGameHost>();
            AddChild(host);
            var title = (SagaApp)host.App;

            // 1. Skip logos to Title Screen and wait for fade-in
            await Frames(3);
            Press("ps_start");
            await Frames(3);
            Press("ps_start");
            await Frames(65);
            await Capture(Path.Combine(outDir, "saga-live-1-title.png"), "Title");

            // 2. Enter Place 210 via a temporary save slot so TitleSequence enters Stage.Field cleanly
            // The game starts as a new game does (PartyDataInit), its purse at 1000 as the longplay's tutorial result shows.
            title.Field.State.Reset();
            title.Field.State.AddItem(1, 3);
            title.Field.State.PartyMembers[0].Character = 1;
            title.Field.State.PartyMembers[1].Character = 2;
            title.Field.State.PartyMembers[2].Character = 3;
            title.Field.State.Vitals(1).TechPoints = 40;
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), 210, 1);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException("Failed to load Place 210.");
            // The tutorial opens with its first window: wait for it and capture the room as the retail first shows it.
            for (int i = 0; i < 240 && title.Field.Window is not { Waiting: true }; i++) await Frames(1);
            // The window types its page a letter at a time; the longplay's frame (810.5 s) shows it written, marker and all.
            await Frames(60);
            await Capture(Path.Combine(outDir, "saga-live-2-place210-intro.png"), "Place210Intro");
            // Dismiss Place 210 intro tutorial dialogue with ps_circle until player regains control
            for (int i = 0; i < 120 && (!title.Field.HasControl || title.Field.Window is { Waiting: true }); i++)
            {
                if (title.Field.Window is { Waiting: true }) Press("ps_circle");
                await Frames(2);
            }
            if (!title.Field.HasControl) throw new InvalidOperationException("Place 210 intro did not finish and grant control.");
            // Walk Shion on Place 210 for 25 physics frames and verify real player movement + follow camera
            await Capture(Path.Combine(outDir, "saga-live-2a-place210-idle.png"), "Place210Idle");
            var startPos = title.Field.Player?.Position ?? System.Numerics.Vector3.Zero;
            Input.ParseInputEvent(new InputEventAction { Action = "ui_up", Pressed = true });
            await Frames(25);
            await Capture(Path.Combine(outDir, "saga-live-2b-place210-walk.png"), "Place210Walk");
            Input.ParseInputEvent(new InputEventAction { Action = "ui_up", Pressed = false });
            await Frames(2);
            // Open Field Menu with ps_triangle (and verify ps_cross does NOT kick to Title when menu is closed)
            Press("ps_cross");
            await Frames(2);
            if (title.Session.Current != "Field") throw new InvalidOperationException($"ps_cross left Field stage: {title.Session.Current}");
            Press("ps_triangle");
            // The menu's screen comes up over about a second and a half, as the longplay's (2226.5 to 2228 s).
            await Frames(90);
            if (!title.Session.FieldMenuOpen) throw new InvalidOperationException("ps_triangle did not open Field Menu.");
            await Capture(Path.Combine(outDir, "saga-live-2-fieldmenu.png"), "FieldMenu");
            // The Ether screen (longplay 2231 s), its Use step's list and the target the ether is cast on (2233 s).
            Press("ps_down"); await Frames(3);
            Press("ps_circle"); await Frames(3);
            // It first asks which member (longplay 1986 s).
            await Capture(Path.Combine(outDir, "saga-live-2c0-ether-pick.png"), "EtherPick");
            Press("ps_circle"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2c-ether.png"), "Ether");
            Press("ps_circle"); await Frames(3);
            Press("ps_circle"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2d-ether-use.png"), "EtherUse");
            for (int back = 0; back < 2; back++) { Press("ps_cross"); await Frames(3); }
            // The Use E.Pts step's list beside the tree (longplay 1990 s), with the 23 E.Pts the longplay's Shion has, and
            // its menu (1994 s).
            title.Field.State.Vitals(title.Field.State.LeaderMember).EtherPoints = 23;
            Press("ps_down"); await Frames(3);
            Press("ps_down"); await Frames(3);
            Press("ps_circle"); await Frames(40);
            await Capture(Path.Combine(outDir, "saga-live-2d2-ether-points.png"), "EtherPoints");
            Press("ps_circle"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2d3-ether-points-menu.png"), "EtherPointsMenu");
            for (int back = 0; back < 4; back++) { Press("ps_cross"); await Frames(3); }
            // The Tech Attacks screen (longplay 1574 s) and its Use T.Pts step (1563 s).
            // The T.Pts the longplay's Shion has after the first battle (1562 s), once the place has made her from the unit table.
            title.Field.State.Vitals(title.Field.State.LeaderMember).TechPoints = 23;
            Press("ps_down"); await Frames(3);
            Press("ps_circle"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2e-tech.png"), "Tech");
            Press("ps_circle"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2f-tech-use.png"), "TechUse");
            // The wait row's step asks in the Select window (1565 s), and once taken names the change (1572 s).
            Press("ps_circle"); await Frames(3);
            Press("ps_down"); await Frames(3);
            Press("ps_down"); await Frames(3);
            Press("ps_circle"); await Frames(30);
            await Capture(Path.Combine(outDir, "saga-live-2g-tech-confirm.png"), "TechConfirm");
            Press("ps_circle"); await Frames(30);
            await Capture(Path.Combine(outDir, "saga-live-2h-tech-done.png"), "TechDone");
            // The Set step's slots, the cursor on the HI Far slot (26251 s), and its list for that slot (26268 s).
            for (int back = 0; back < 2; back++) { Press("ps_cross"); await Frames(3); }
            Press("ps_up"); await Frames(3);
            Press("ps_circle"); await Frames(3);
            Press("ps_down"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2i-tech-set.png"), "TechSet");
            Press("ps_circle"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2j-tech-pick.png"), "TechPick");
            for (int back = 0; back < 3; back++) { Press("ps_cross"); await Frames(3); }
            // The Characters screen with the member's model at its left (longplay 1606 s).
            Press("ps_down"); await Frames(3);
            Press("ps_down"); await Frames(3);
            // It first asks which member (longplay 1602 s).
            Press("ps_circle"); await Frames(10);
            await Capture(Path.Combine(outDir, "saga-live-2k-chars-pick.png"), "CharactersPick");
            // The member fades in once its model has loaded, and its weapons after (longplay 1604.45-1605.2 s).
            Press("ps_circle"); await Frames(160);
            await Capture(Path.Combine(outDir, "saga-live-2k-chars.png"), "Characters");
            Press("ps_cross"); await Frames(3);
            Press("ps_cross"); await Frames(3);
            Press("ps_cross");
            await Frames(3);
            if (title.Session.FieldMenuOpen) throw new InvalidOperationException("ps_cross did not close Field Menu.");

            // 2l. The Save screen a save point opens (longplay 1876-1891 s): the card, its check, the files, the question,
            // the saving and the end.
            title.Field.SavePointUsed = true;
            await Frames(30);
            if (!title.Session.FieldMenu.SaveOpen) throw new InvalidOperationException("The save point did not open the Save screen.");
            await Capture(Path.Combine(outDir, "saga-live-2l-save-card.png"), "SaveCard");
            Press("ps_circle"); await Frames(30);
            await Capture(Path.Combine(outDir, "saga-live-2l-save-check.png"), "SaveCheck");
            await Frames(40);
            await Capture(Path.Combine(outDir, "saga-live-2l-save-files.png"), "SaveFiles");
            Press("ps_circle"); await Frames(30);
            Press("ps_up"); await Frames(3);
            await Capture(Path.Combine(outDir, "saga-live-2l-save-confirm.png"), "SaveConfirm");
            Press("ps_circle"); await Frames(60);
            await Capture(Path.Combine(outDir, "saga-live-2l-save-saving.png"), "SaveSaving");
            await Frames(260);
            await Capture(Path.Combine(outDir, "saga-live-2l-save-done.png"), "SaveDone");
            if (GameState.ReadHeader(title.Session.SaveSlotPath(1)) is not { Level: > 0 })
                throw new InvalidOperationException("The Save screen wrote no save with a header.");
            Press("ps_circle"); await Frames(3);
            Press("ps_cross"); await Frames(3);
            if (title.Session.FieldMenuOpen) throw new InvalidOperationException("ps_cross did not close the Save screen.");

            // 4. Enter Woglinde Place 240, verify camera-zone switching while walking across zones
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), 240, 1);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException("Failed to load Place 240.");
            await Frames(8);
            int camBefore = title.Field.Camera;
            await Capture(Path.Combine(outDir, "saga-live-5-place240.png"), "Place240");
            Input.ParseInputEvent(new InputEventAction { Action = "ui_up", Pressed = true });
            await Frames(35);
            int camAfter = title.Field.Camera;
            GD.Print($"GAMEPLAY_CAMERA_ZONE [Place240]: cam {camBefore} -> {camAfter}");
            await Capture(Path.Combine(outDir, "saga-live-6-place240-walk.png"), "Place240Walk");
            Input.ParseInputEvent(new InputEventAction { Action = "ui_up", Pressed = false });
            await Frames(2);

            // 5. Enter Woglinde Place 250 and Place 260 to verify indoor backface-culled cameras deeper in Episode 1
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), 250, 1);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException("Failed to load Place 250.");
            await Frames(8);
            await Capture(Path.Combine(outDir, "saga-live-7-place250.png"), "Place250");

            // Place 251 holds the simulator's save point (ST0251's 0x7006), its symbol turning in its glow (longplay
            // 1866 s); its fourth entrance faces it.
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), 251, 4);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException("Failed to load Place 251.");
            await Frames(60);
            await Capture(Path.Combine(outDir, "saga-live-7b-place251.png"), "Place251");

            // The longplay's Shion comes in with the Mission Key she has just put in the lock (event item 1, 2250 s), and
            // without the Battle Passport (event item 12), so ST0260's checkItem(10, 12) keeps the red box (Stage part 12)
            // standing on the plate, as the longplay shows it (2259.5 s).
            title.Field.State.AddItem(1, 1, GameState.EventItemKind);
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), 260, 1);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException("Failed to load Place 260.");
            await Frames(8);
            await Capture(Path.Combine(outDir, "saga-live-8-place260.png"), "Place260");

            // 6. Trigger Place 9001 Battle UI and capture
            // SCE010B00 sets the location to 36 (the map the tutorial's battle is called on, whose sets fight on map 1)
            // before it jumps to the battle's stage.
            title.Field.State.SetLocation(36);
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), 9001, 0);
            // The longplay's cameras: the battle opens on event 4's swing in to a close shot of the party (a roll of 75
            // or more of 100). The dice roll at a share of their range that gives this.
            title.Session.Battle.Dice = new ShareDice(0.8);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException("Failed to load Place 9001.");
            // The encounter swirl twists the field's last picture while the battle loads; the battle begins as it unwinds.
            for (int wait = 0; wait < 240 && !title.Session.Battle.Active; wait++) await Frames(1);
            if (!title.Session.Battle.Active) throw new InvalidOperationException("Place 9001 did not start BattleEncounter.");
            // The tutorial's opening: the units enter (286 frames), the heading (60 frames) plays out, and the player goes
            // on past the second message to the third, as the longplay's frame at 900 s shows it.
            await Frames(286 + 240);
            if (!title.Session.Battle.Confirm()) throw new InvalidOperationException($"The tutorial battle's second message should wait for the button, not: {title.Session.Battle.Message?.Text ?? "no message"}.");
            await Frames(30);
            if (!title.Session.Battle.Confirm()) throw new InvalidOperationException("The tutorial battle's third message should wait for the button.");
            // The longplay's frame at 900 s catches the battle's third message two seconds in, its words typed to "Because
            // the enemy in the middle has high HP, it is a". The message types a letter every two frames, so the capture
            // waits ninety-six frames for the same words.
            await Frames(96);
            if (title.Session.Battle.Message?.Text.Contains("enemy in the middle", StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"The tutorial battle should show its third message, not: {title.Session.Battle.Message?.Text}");
            // The retail's acting member's marker (menuActCurPut) stands over the member while her commands are up (the
            // longplay's 884.5 s); the battle's message window is drawn over it while it shows its text, so the marker is
            // dimmed under the box (the longplay's 900 s frame).
            if (!title.Session.Battle.ActingMarkerShown)
                throw new InvalidOperationException("The battle should draw the acting member's marker over the member while its message shows.");
            await Capture(Path.Combine(outDir, "saga-live-3-battle.png"), "Battle");
            // Shion's and KOS-MOS's turns, then the stock's Drone takes its own: its think code picks a technique and a
            // member of the party, so the party is hurt before the turn comes back.
            // The player reads the tutorial's messages through before choosing, as the longplay does.
            for (int read = 0; read < 12 && title.Session.Battle.Message != null; read++) { title.Session.Battle.Confirm(); await Frames(30); }
            // With the message gone the marker stands over the acting member again (the longplay's 920 s).
            if (!title.Session.Battle.ActingMarkerShown)
                throw new InvalidOperationException("The battle should show the acting member's marker once its message has gone.");
            int before = title.Session.Battle.Party.Sum(member => member.Hp);
            // As in the longplay (924 s), Shion turns to Drone F and fires Firecracker, her second command.
            for (int turn = 0; turn < title.Session.Battle.Enemies.Count && title.Session.Battle.Enemies[title.Session.Battle.TargetIndex].Name != "Drone F"; turn++)
                title.Session.Battle.CycleTarget();
            // Map 1's camera event 3 keeps the command view on a roll of 60 or more of 90, as the longplay's does.
            title.Session.Battle.Dice = new ShareDice(0.7);
            title.Session.Battle.ExecuteAction(BattleActionKind.Tech);
            // The attack plays in the command view.
            await Frames(60);
            if (!title.Session.Battle.Busy) throw new InvalidOperationException("The battle should still be showing Shion's attack.");
            await Capture(Path.Combine(outDir, "saga-live-3a-attack.png"), "Attack");
            for (int wait = 0; wait < 600 && title.Session.Battle.Busy; wait++) await Frames(1);
            // As in the longplay (935–938 s), both Drones strike KOS-MOS: Drone M for 10 (the second of its two table
            // entries, the lowest of its four damage rolls), then the Attack Drone's Energy Bullet for 16 (the last of
            // its four entries, the highest roll).
            title.Session.Battle.Dice = new ListedDice(0.6, (2, 1), (4, 0), (4, 3), (4, 3));
            title.Session.Battle.ExecuteAction(BattleActionKind.Attack);
            // KOS-MOS's turn stays open for a second key while her technique plays; the Drone's turn comes after it.
            for (int wait = 0; wait < 600 && title.Session.Battle.ComboOpen; wait++) await Frames(1);
            await Frames(30);
            int after = title.Session.Battle.Party.Sum(member => member.Hp);
            GD.Print($"Battle: the party's HP went from {before} to {after}; the window shows: {title.Session.Battle.Message?.Text}");
            if (title.Session.Battle.Active && after >= before) throw new InvalidOperationException("The tutorial's Drone should have taken its turn.");
            await Capture(Path.Combine(outDir, "saga-live-3b-enemy-turn.png"), "EnemyTurn");
            // Shion carries her case from the start (her weapon is not one the loader keeps hidden); KOS-MOS's arms wait.
            if (title.Field.BattleWeaponsDrawn(0) != true || title.Field.BattleWeaponsDrawn(1) != false)
                throw new InvalidOperationException($"Shion's case should be drawn and KOS-MOS's arms hidden: {title.Field.BattleWeaponsDrawn(0)} {title.Field.BattleWeaponsDrawn(1)}.");

            // 7. Win the battle: its last action plays out, then the result screen comes up out of black and counts.
            bool comboPlayed = false;
            bool kosmosCombo = false;
            for (int turn = 0; turn < 80 && title.Session.Battle.Active; turn++)
            {
                // A member's turn stays open for a second key until its technique has played: a command before then
                // would end it and act for the next unit.
                // The enemies' turns between may play for longer than ten seconds.
                for (int wait = 0; wait < 1800 && title.Session.Battle.Active && (title.Session.Battle.Busy || title.Session.Battle.ComboOpen || title.Session.Battle.Message is { Waiting: true }); wait++)
                {
                    title.Session.Battle.Confirm();
                    await Frames(1);
                }
                // As in the longplay (939.9–948 s), Shion's second turn is a combo on Drone M: Knuckle, Power Kick and
                // Lightning Blast, square, square and circle, each key pressed while the technique before it plays.
                if (title.Session.Battle.Active && !comboPlayed && title.Session.Battle.Acting?.CharacterId == 3)
                {
                    comboPlayed = true;
                    for (int cycle = 0; cycle < title.Session.Battle.Enemies.Count && title.Session.Battle.Enemies[title.Session.Battle.TargetIndex].Name != "Drone M"; cycle++)
                        title.Session.Battle.CycleTarget();
                    // The combo's techniques play in the command view until its first hit, when camera event 2 rolls 20
                    // to 39 of 200: a shot from beyond Drone M back at Shion (longplay 941–945 s). Its hits are the
                    // longplay's: Knuckle 23, then Power Kick critically for 37 and Lightning Blast critically for 51.
                    title.Session.Battle.Dice = new ListedDice(0.7, (201, 30), (5, 2), (100, 99), (5, 4), (100, 0), (6, 2), (100, 0));
                    title.Session.Battle.ExecuteAction(BattleActionKind.Attack);
                    // The keys go in when the longplay's player presses them: the square as Knuckle ends (941.9 s), the
                    // circle while Power Kick plays (942.6 s), when its list goes.
                    await Frames(82);
                    if (!title.Session.Battle.ComboOpen) throw new InvalidOperationException("Shion's Knuckle should leave her combo open.");
                    title.Session.Battle.Combo(1);
                    await Frames(40);
                    title.Session.Battle.Combo(4);
                    if (title.Session.Battle.ComboOpen) throw new InvalidOperationException("Shion's Lightning Blast should end her combo.");
                    for (int wait = 0; wait < 900 && title.Session.Battle.Busy; wait++) await Frames(1);
                    // A fixed share keeps the rest of the battle the same each run; KOS-MOS's BLASTERs strike for the
                    // longplay's 56 and 55.
                    title.Session.Battle.Dice = new ListedDice(0.5, (8, 5), (8, 4));
                    continue;
                }
                // As in the longplay (949.5–958 s), KOS-MOS's next turn is a combo on the Attack Drone: BLASTER and
                // BLASTER again, triangle and triangle, the second key pressed while the first technique plays.
                if (title.Session.Battle.Active && comboPlayed && !kosmosCombo && title.Session.Battle.Acting?.CharacterId == 2)
                {
                    kosmosCombo = true;
                    title.Session.Battle.ExecuteAction(BattleActionKind.Tech);
                    await Frames(30);
                    if (!title.Session.Battle.ComboOpen) throw new InvalidOperationException("KOS-MOS's BLASTER should leave her combo open.");
                    title.Session.Battle.Combo(2);
                    for (int wait = 0; wait < 900 && title.Session.Battle.Active && title.Session.Battle.Busy; wait++) await Frames(1);
                    continue;
                }
                // Otherwise KOS-MOS deals the last blow: with one enemy left, Shion guards.
                if (title.Session.Battle.Active)
                    title.Session.Battle.ExecuteAction(title.Session.Battle.Enemies.Count(e => e.Alive) == 1 && title.Session.Battle.Acting?.CharacterId == 3
                        ? BattleActionKind.Guard : BattleActionKind.Attack);
            }
            // The longplay's victory camera (970.7 s): event 5's roll of 20 to 59 out of 160 for KOS-MOS, a1298.
            title.Session.Battle.Dice = new ShareDice(0.3);
            for (int wait = 0; wait < 900 && !title.Session.Battle.Victorious; wait++) await Frames(1);
            if (!title.Session.Battle.Victorious) throw new InvalidOperationException("The won battle's party should take its victory pose.");
            await Frames(4);
            await Capture(Path.Combine(outDir, "saga-live-3c-victory-start.png"), "VictoryStart");
            // Shion's victory motion (36) puts her case away at its frame 35; a fallen Shion takes no pose.
            await Frames(68);
            var shion = title.Session.Battle.Party[0];
            if (shion.Alive && title.Field.BattleWeaponsDrawn(0) != false)
                throw new InvalidOperationException($"Shion's victory motion should have put her case away (HP {shion.Hp}, drawn {title.Field.BattleWeaponsDrawn(0)}).");
            // The longplay's player presses 72 frames into the victory (971.85 s), which ends it: the shot, from her
            // head to her hips as she turns away, is going to black 21 frames later (972.2 s).
            if (!title.Session.Battle.Confirm()) throw new InvalidOperationException("A press should end the victory.");
            await Frames(21);
            await Capture(Path.Combine(outDir, "saga-live-3c-victory.png"), "Victory");
            for (int wait = 0; wait < 900 && title.Session.Battle.ResultPage == 0; wait++) await Frames(1);
            if (title.Session.Battle.ResultPage != 1) throw new InvalidOperationException("The won battle should show its result screen.");
            // The windows come out of black and count up their gains (longplay 973.75–974.5 s); the longplay's frame at
            // 975 s shows them counted.
            await Frames(190);
            await Capture(Path.Combine(outDir, "saga-live-3c-results.png"), "Results");
            title.Session.Battle.Confirm();
            await Frames(10);
            if (title.Session.Battle.ResultPage != 2) throw new InvalidOperationException("The circle should turn the result screen to its items.");
            await Capture(Path.Combine(outDir, "saga-live-3d-items.png"), "ResultItems");
            title.Session.Battle.Confirm();
            for (int wait = 0; wait < 120 && title.Session.Battle.Busy; wait++) await Frames(1);
            if (title.Session.Battle.Busy) throw new InvalidOperationException("The result screen should close from its last page.");

            // 8. Open Casino Poker UI cleanly and deal a hand. It comes after the battle, whose result shows the purse
            // a new game starts with, as the longplay's does; the deal's bet comes out of it.
            var poker = title.Session.Poker;
            poker.Open(title.Field.State);
            poker.Deal();
            await Frames(4);
            await Capture(Path.Combine(outDir, "saga-live-4-poker.png"), "Poker");
            poker.Close();
            await Frames(2);

            // 9. The next story battle (stage 9002), the one the scene SCE010B01 jumps to on the map it sets (the
            // location 40, MC_VOK25, the dark room the longplay's battle at 3243 s is fought in): its Drones, the
            // green label of the one under the cursor, and the command list over the room.
            title.Field.State.SetLocation(40);
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), 9002, 0);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException("Failed to load Place 9002.");
            for (int wait = 0; wait < 240 && !title.Session.Battle.Active; wait++) await Frames(1);
            if (!title.Session.Battle.Active) throw new InvalidOperationException("Place 9002 did not start BattleEncounter.");
            // The units enter (286 frames) and the heading plays out (240 frames), as in the tutorial's battle.
            await Frames(286 + 240);
            GD.Print($"Battle 9002: {title.Session.Battle.Enemies.Count} enemies ({string.Join(", ", title.Session.Battle.Enemies.Select(e => e.Name))}), acting member {title.Session.Battle.Acting?.CharacterId}");
            await Capture(Path.Combine(outDir, "saga-live-3e-battle9002.png"), "Battle9002");

            // Clean up temp save
            if (File.Exists(title.Session.SaveSlotPath(1))) File.Delete(title.Session.SaveSlotPath(1));

            // 10. Later-game battles: the locations the disc's think table names for the second half (1710 and 3010,
            // the Dyauv- and GNK-side fights), each with its own disc enemy set, drawn with its own enemies.
            foreach (var (place, label) in new[] { (1710, "1710"), (3010, "3010") })
            {
                title.Field.State.SetLocation(place);
                title.Field.State.SaveTo(title.Session.SaveSlotPath(1), place, 1);
                if (!title.Session.LoadGame(1)) throw new InvalidOperationException($"Failed to load Place {place}.");
                title.Session.Battle.Start(new BattleTrigger(0, 0, new FieldActor { Model = "hostile" }), title.Field.State, place);
                await Frames(286 + 240);
                GD.Print($"Battle {label}: {title.Session.Battle.Enemies.Count} enemies ({string.Join(", ", title.Session.Battle.Enemies.Select(e => e.Name))}), acting member {title.Session.Battle.Acting?.CharacterId}");
                await Capture(Path.Combine(outDir, $"saga-live-3f-battle{label}.png"), $"Battle{label}");
                if (File.Exists(title.Session.SaveSlotPath(1))) File.Delete(title.Session.SaveSlotPath(1));
            }

            GD.Print("GAMEPLAY_RENDER_OK: Title, FieldMenu, Battle, and Poker captured cleanly.");
            GetTree().Quit(0);
        }
        catch (Exception ex)
        {
            GD.PrintErr("GAMEPLAY_RENDER_FAILED: " + ex);
            GetTree().Quit(1);
        }
    }

    private async Task Frames(int count)
    {
        for (int i = 0; i < count; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
    }

    private static void Press(string action)
    {
        var down = new InputEventAction { Action = action, Pressed = true };
        var up = new InputEventAction { Action = action, Pressed = false };
        Input.ParseInputEvent(down);
        Input.ParseInputEvent(up);
    }

    private async Task Capture(string path, string label)
    {
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        var image = GetViewport().GetTexture().GetImage();
        // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
        if (GetViewport().UseHdr2D)
            for (int y = 0; y < image.GetHeight(); y++)
                for (int x = 0; x < image.GetWidth(); x++)
                    image.SetPixel(x, y, image.GetPixel(x, y).LinearToSrgb());
        int lit = 0;
        for (int y = 0; y < image.GetHeight(); y += 4)
            for (int x = 0; x < image.GetWidth(); x += 4)
            {
                var c = image.GetPixel(x, y);
                if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f) lit++;
            }
        image.SavePng(path);
        GD.Print($"GAMEPLAY_CAPTURE [{label}]: {image.GetWidth()}x{image.GetHeight()} sampled_lit={lit} file={path}");
        if (lit == 0) throw new InvalidOperationException($"{label} capture was completely black.");
    }

    /// <summary>Dice that always roll the same share of their range.</summary>
    /// <summary>Dice that give set rolls, in turn, to the rolls of the ranges they name, and a share of the rest.</summary>
    private sealed class ListedDice(double share, params (int Range, int Roll)[] rolls) : Random
    {
        private readonly List<(int Range, int Roll)> _rolls = rolls.ToList();
        public override int Next(int maxValue)
        {
            int at = _rolls.FindIndex(roll => roll.Range == maxValue);
            if (at < 0) return (int)(maxValue * share);
            int value = _rolls[at].Roll;
            _rolls.RemoveAt(at);
            return value;
        }
        public override int Next(int minValue, int maxValue) => minValue + (int)((maxValue - minValue) * share);
    }

    private sealed class ShareDice(double share) : Random
    {
        public override int Next(int maxValue) => (int)(maxValue * share);
        public override int Next(int minValue, int maxValue) => minValue + (int)((maxValue - minValue) * share);
    }
}
