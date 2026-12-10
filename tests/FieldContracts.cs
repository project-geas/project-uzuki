// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.Imaging;
using Wol.Engine.World;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the field of the game: that a place's stage script runs, that it names the model of every actor it places
/// and where that actor stands, and that every model the scripts of the field name is one the installation holds.
/// Argument: <c>--install-root=DIR</c>.
/// </summary>
public partial class FieldContracts : Node
{
    public override async void _Ready()
    {
        try
        {
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "Field" };
            AddChild(field);

            // The place the opening jumps to: its stage script names Kosmos and the enemy he meets and puts them
            // where the retail puts them.
            field.Show(content, 210);
            if (field.Actors.Count != 2)
                throw new InvalidOperationException($"The place 210 should hold {field.Actors.Count} actors, not 2.");
            if (field.Missing.Count != 0)
                throw new InvalidOperationException($"The place 210 names {field.Missing.Count} models the installation does not hold: {string.Join(", ", field.Missing)}.");
            var kosmos = field.Actors[0];
            if (kosmos.Model != "char/pc/kosmos1") throw new InvalidOperationException($"The first actor should be Kosmos, not {kosmos.Model}.");
            if (Mathf.Abs(kosmos.Position.X - 1.77f) > 0.001f || Mathf.Abs(kosmos.Position.Y) > 0.001f || Mathf.Abs(kosmos.Position.Z - 1.629f) > 0.001f)
                throw new InvalidOperationException($"Kosmos should stand at 1.77, 0, 1.629, not {kosmos.Position}.");
            if (Mathf.Abs(Mathf.RadToDeg(kosmos.Rotation) + 90f) > 0.01f)
                throw new InvalidOperationException($"Kosmos should face -90 degrees, not {Mathf.RadToDeg(kosmos.Rotation)}.");
            var enemy = field.Actors[1];
            if (enemy.Model != "enemy/feso/feso_001") throw new InvalidOperationException($"The second actor should be Feso, not {enemy.Model}.");
            if (Mathf.Abs(enemy.Position.X - 0.98f) > 0.001f || Mathf.Abs(enemy.Position.Y) > 0.001f || Mathf.Abs(enemy.Position.Z + 2.4f) > 0.001f)
                throw new InvalidOperationException($"Feso should stand at 0.98, 0, -2.4, not {enemy.Position}.");

            // The place's lights: the stage's light object writes the studio's own light (set 0), the ambient light and the
            // lights that shine on the map.
            if (field.Lights.Count != 1 || !field.Lights.ContainsKey(0)) throw new InvalidOperationException($"The place 210 should hold the studio's light set alone, not {string.Join(",", field.Lights.Keys)}.");
            var lights = field.Lights[0];
            if (!lights.Lit[0] || Mathf.Abs(lights.Colours[0].X - 0.5f) > 0.001f)
                throw new InvalidOperationException($"The place 210 should be lit by an ambient light of 0.5, not {lights.Colours[0]}.");
            if (!lights.Lit[1] || Mathf.Abs(lights.Colours[1].X - 0.6f) > 0.001f)
                throw new InvalidOperationException($"The place 210 should be lit by a light of 0.6, not {lights.Colours[1]}.");
            var directions = new[] { new Vector3(0, 1, 0), new Vector3(0, 0.834f, 0.551f), new Vector3(0, -0.872f, -0.49f) };
            for (int light = 1; light < 4; light++)
            {
                if (!lights.Lit[light]) throw new InvalidOperationException($"The place 210 should hold {light} lights, not {light - 1}.");
                if (System.Numerics.Vector3.Distance(lights.Directions[light], new System.Numerics.Vector3(directions[light - 1].X, directions[light - 1].Y, directions[light - 1].Z)) > 0.001f)
                    throw new InvalidOperationException($"The place 210's light {light} should shine along {directions[light - 1]}, not {lights.Directions[light]}.");
            }
            if (field.Fogs.Count != 1) throw new InvalidOperationException($"The place 210 should hold {field.Fogs.Count} fogs, not 1.");
            var fog = field.Fogs[1];
            if (Mathf.Abs(fog.Near - 12f) > 0.001f || Mathf.Abs(fog.Far - 18f) > 0.001f)
                throw new InvalidOperationException($"The place 210's fog should run from 12 to 18, not from {fog.Near} to {fog.Far}.");

            // The place's camera: where it stands in relation to the player and how much it sees.
            if (field.Cameras.Count != 1) throw new InvalidOperationException($"The place 210 should hold {field.Cameras.Count} cameras, not 1.");
            var camera = field.Cameras[1];
            if (Mathf.Abs(camera.Pitch - 28f) > 0.001f || Mathf.Abs(camera.Azimuth) > 0.001f || Mathf.Abs(camera.Distance - 10f) > 0.001f || Mathf.Abs(camera.Field - 25f) > 0.001f)
                throw new InvalidOperationException($"The place 210's camera should stand at pitch 28, azimuth 0, 10 units away and see 25 degrees, not {camera}.");

            // The map's camera zones: the zone under the player names the camera that watches it.
            if (field.Camera != 1)
                throw new InvalidOperationException($"The place 210 should be watched by the camera 1, not {field.Camera}.");

            // The walk floor the player walks on: the map's own collision data.
            if (field.Field.WalkmeshLayers.Length != 1)
                throw new InvalidOperationException($"The place 210 should hold {field.Field.WalkmeshLayers.Length} walk floors, not 1.");
            var floor = field.Field.WalkmeshLayers[0];
            if (floor.Triangles.Length == 0) throw new InvalidOperationException("The place 210's walk floor holds no triangle.");
            if (floor.Vertices.Length == 0) throw new InvalidOperationException("The place 210's walk floor holds no vertex.");

            // The player: the actor the game puts under the player's control, drawn with the retail's player model
            // and standing on the map's walk floor.
            var player = field.Player ?? throw new InvalidOperationException("The place 210 holds no player.");
            if (player.Model != "char/pc/shion")
                throw new InvalidOperationException($"The player should be drawn with Shion, not {player.Model}.");
            if (field.Field.PlayerId != "1")
                throw new InvalidOperationException($"The engine should know the player as 1, not {field.Field.PlayerId}.");
            if (field.Field.PlayerTriangle < 0)
                throw new InvalidOperationException("The player does not stand on the map's walk floor.");
            // ST0210 places the player nowhere, so it stands at the map's origin facing +z, as the longplay's Shion does.
            if (player.Position.Length() > 0.001f || Mathf.Abs(player.Rotation) > 0.001f)
                throw new InvalidOperationException($"The player should stand at the origin facing +z, not {player.Position} turned {player.Rotation}.");

            // The game's flags and the party: the place's stage script sets them as the game goes on.
            if (field.State.Flag(1012, 1) != 1)
                throw new InvalidOperationException($"The place 210 should have set the flag 1012, not {field.State.Flag(1012, 1)}.");
            if (field.State.Flag(1010, 1) != 0 || field.State.Flag(1011, 1) != 0)
                throw new InvalidOperationException("The place 210 should have left the flags 1010 and 1011 alone.");
            // The party the script sets: the members it names.
            if (field.State.PartyMembers[0].Character != 3 || field.State.PartyMembers[1].Character != 2 || field.State.PartyMembers[2].Character != 0)
                throw new InvalidOperationException($"The place 210 should have set the party's members to 3, 2 and 0, not {field.State.PartyMembers[0].Character}, {field.State.PartyMembers[1].Character} and {field.State.PartyMembers[2].Character}.");
            // The members are numbered as the battle numbers its characters, and start with the battle table's
            // statistics: the tutorial's Shion and KOS-MOS, as the longplay's battle shows them.
            var shion = field.State.Vitals(3);
            var kosmosVitals = field.State.Vitals(2);
            if (shion.Name != "Shion" || shion.MaxHp != 80 || shion.MaxEp != 14 || kosmosVitals.Name != "KOS-MOS" || kosmosVitals.MaxHp != 120 || kosmosVitals.MaxEp != 20)
                throw new InvalidOperationException($"The party should start as Shion 80/14 and KOS-MOS 120/20, not {shion.Name} {shion.MaxHp}/{shion.MaxEp} and {kosmosVitals.Name} {kosmosVitals.MaxHp}/{kosmosVitals.MaxEp}.");
            // The party the script names by its own numbers reads back what it wrote.
            if (field.State.PartyData(0x01010000) != 3 || field.State.PartyData(0x01010004) != 2 || field.State.PartyData(0x01010008) != 0)
                throw new InvalidOperationException("The place 210 should have set the party's members by the retail's own numbers.");
            if (field.State.PartyData(0x010002) != 1 || field.State.PartyData(0x010006) != 2 || field.State.PartyData(0x01000a) != 0)
                throw new InvalidOperationException("The place 210 should have set the party's own fields by the retail's own numbers.");
            // The characters the script makes friends: the first two are friends, the rest are not. The retail word
            // holds a character at its place in cid2bic's table, so 1 and 2 are bits 2 and 1.
            if (field.State.Friend != 6 || !field.State.IsFriend(1) || !field.State.IsFriend(2) || field.State.IsFriend(3))
                throw new InvalidOperationException($"The place 210 should have made the characters 1 and 2 friends, not {field.State.Friend}.");

            // The player's control: the map unit of the place 210 talks to the player when the place opens, and it
            // takes the control away while it talks. The player has it back once they have answered.
            if (field.HasControl)
                throw new InvalidOperationException("The place 210's map unit should take the control of the player away while it talks.");
            if (field.Message.Length == 0)
                throw new InvalidOperationException("The place 210's map unit should put a message in the window.");
            if (!field.Waiting)
                throw new InvalidOperationException("The place 210's window should wait for the player.");
            if (!field.Message.Contains("Virtual Tutorial", StringComparison.Ordinal))
                throw new InvalidOperationException($"The place 210's window should show the retail's tutorial, but shows '{field.Message}'.");
            // The player presses the button: the window gives the script its signal, which is the key the page waited
            // for, and the script gives the map unit's second message.
            field.Press(FieldWindow.ConfirmKey);
            if (field.Signal != FieldWindow.ConfirmKey)
                throw new InvalidOperationException($"The player's answer should be the signal {FieldWindow.ConfirmKey}, not {field.Signal}.");
            for (int frame = 0; frame < 30; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!field.Message.Contains("trigger a battle", StringComparison.Ordinal))
                throw new InvalidOperationException($"The place 210's window should show the map unit's second message, but shows '{field.Message}'.");
            // The message fills the window's three rows and waits; the button scrolls it on to its last row without
            // answering the script (the longplay, 815 to 821 s).
            if (field.Message.Contains("soldier to start the battle", StringComparison.Ordinal))
                throw new InvalidOperationException($"The full window should hold the message's last row back, but shows '{field.Message}'.");
            field.Press(FieldWindow.ConfirmKey);
            for (int frame = 0; frame < 30; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!field.Message.Contains("soldier to start the battle", StringComparison.Ordinal) || field.Signal != 0)
                throw new InvalidOperationException($"The button should scroll the window on without a signal, but it shows '{field.Message}' with the signal {field.Signal}.");
            // The player answers the map unit again, and the control is theirs again.
            field.Press(FieldWindow.ConfirmKey);
            for (int frame = 0; frame < 30; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!field.HasControl)
                throw new InvalidOperationException("The player should have the control of their actor once the map unit has answered them.");
            if (!field.Field.ControlEnabled)
                throw new InvalidOperationException("The engine should let the player walk.");
            var before = field.Field.Actors["1"].Position;
            Input.ActionPress("ui_up");
            for (int frame = 0; frame < 30; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            Input.ActionRelease("ui_up");
            var after = field.Field.Actors["1"].Position;
            if (after.DistanceTo(before) < 0.5f)
                throw new InvalidOperationException($"The player should walk away from {before}, but stands at {after}.");
            if (field.Field.PlayerTriangle < 0)
                throw new InvalidOperationException("The player walked off the map's walk floor.");

            // The field's menu: the retail's menu takes a piece of text and makes a choice of every line of it, so
            // the tutorial's menu offers two choices, and the menu ends when the player makes one. The field's own
            // scripts open the menu when the player enters one of the place's objects, and the installer does not
            // translate that call, so the menu is checked here on its own.
            var menu = new FieldMenu();
            menu.Add("Yes, understood\nPlease explain destroyable objects");
            if (menu.Items.Count != 2)
                throw new InvalidOperationException($"The menu should offer 2 choices, not {menu.Items.Count}.");
            if (menu.GetSelected() != 0)
                throw new InvalidOperationException($"The menu should have its cursor on the first choice, not {menu.GetSelected()}.");
            menu.Move(1);
            if (menu.GetSelected() != 1)
                throw new InvalidOperationException($"The cursor of the menu should be on the second choice, not {menu.GetSelected()}.");
            menu.Choose();
            if (!menu.Ended || menu.Selected != 1)
                throw new InvalidOperationException($"The player should have made the second choice of the menu, not {menu.Selected}.");
            if (menu.GetSelected() != 1)
                throw new InvalidOperationException($"The menu should keep the choice the player made, not {menu.GetSelected()}.");

            // The place's faces: the face of a character is a model of its own, and the place says which face each of
            // its characters wears. The place 322 puts Shion and Virgil in the room, and both wear a face.
            var dressed = content.Place(322);
            if (dressed is null) throw new InvalidOperationException("The place 322 is not installed.");
            if (dressed.Faces.Count != 2)
                throw new InvalidOperationException($"The place 322 should load {dressed.Faces.Count} faces, not 2.");
            if (dressed.Faces["char/pc/shion"] != "char/pc/shion_face")
                throw new InvalidOperationException($"Shion should wear the face {dressed.Faces["char/pc/shion"]}.");
            if (dressed.Faces["char/npc/virgil1"] != "char/npc/virgil1_face")
                throw new InvalidOperationException($"Virgil should wear the face {dressed.Faces["char/npc/virgil1"]}.");
            if (!content.HasAsset("actor/char/pc/shion_face"))
                throw new InvalidOperationException("The installation does not hold the face of Shion.");
            field.Show(content, 322);
            if (field.Actors.Count == 0) throw new InvalidOperationException("The place 322 holds no actor.");

            // The engine asks the place's script that the player has entered one of the map's groups: the number the
            // script is given is the group of the map less one, and the script of the place 210 keeps it in the
            // game's first register.
            field.Show(content, 210);
            if (field.Script is not { } entered || !entered.Flows.Contains("ST0210.entered"))
                throw new InvalidOperationException("The place 210's script should have a method the engine calls.");
            // The player walks into the group the map holds: the engine tells the script that the player has entered
            // it, and the script keeps the number of the group.
            field.State.SetRegister(0, -7);
            field.Field.Actors["1"].Position = new Vector3(0.129f, 0f, -3.31f);
            field.EnterGroup();
            if (field.State.Register(0) != 0)
                throw new InvalidOperationException($"The script should have been given the group 0, not {field.State.Register(0)}.");
            // The player walks out of the group: the engine tells the script nothing.
            field.State.SetRegister(0, -7);
            field.Field.Actors["1"].Position = new Vector3(0f, 0f, 0f);
            field.EnterGroup();
            if (field.State.Register(0) != -7)
                throw new InvalidOperationException("The script should not have been told that the player entered a group.");

            // The place whose script makes another character the leader of the party: the player is drawn with the
            // model of the character that leads the party, as the retail's field draws it.
            field.RunPlace(content, 701);
            if (field.State.Leader != 6)
                throw new InvalidOperationException($"The place 701 should have made the character 6 the leader, not {field.State.Leader}.");
            if (field.Player?.Model != "char/pc/ziggy")
                throw new InvalidOperationException($"The player should be drawn with Ziggy, not {field.Player?.Model}.");
            // The place 210 again, so that the checks below count its actors and not those of the place 701.
            field.Show(content, 210);

            // Every place of the field: its stage script runs, and every model it names is one the installation holds.
            int placed = field.Actors.Count;
            int places = 0, actors = 0, fields = 0, players = 0, mapped = 0, controlled = 0;
            var windows = new List<int>();
            var menus = new List<int>();
            var unpresented = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var missing = new List<int>();
            var unfinished = new List<string>();
            var withoutPlayer = new List<int>();
            var edgeFalls = new List<int>();
            var elevatorModes = new List<int>();
            var filtered = new List<int>();
            var hairStops = new List<int>();
            var sorted = new List<int>();
            var offsets = new List<float>();
            var controlledPlaces = new List<int>();
            var boxPlaces = new List<(int Place, int Serial)>();
            foreach (var place in content.Places.Values)
            {
                if (place.Id >= 0x10000000) continue;
                fields++;
                if (place.Stage.Length == 0) continue;
                try { field.RunPlace(content, place.Id); }
                catch (Exception error) { unfinished.Add($"{place.Stage}: {error.Message}"); }
                if (field.Unfinished.Length > 0) unfinished.Add($"{place.Stage}: {field.Unfinished}");
                places++;
                actors += field.Actors.Count;
                // A place whose map holds the points of its actors puts the player on one of them.
                if (content.HasAsset($"map/{place.Map}.locators")) mapped++;
                if (field.PlayerPosition is { } point && float.IsFinite(point.Position.X)) players++;
                else withoutPlayer.Add(place.Id);
                if (field.HasControl) controlled++; else controlledPlaces.Add(place.Id);
                if (field.Window is { Open: true }) windows.Add(place.Id);
                if (field.Menu is { Items.Count: > 0 }) menus.Add(place.Id);
                // The places whose scripts put the player in the retail's own flags of the character: the edge fall
                // and the elevator mode.
                if (field.PlayerCharacter.EdgeFall) edgeFalls.Add(place.Id);
                if (field.PlayerCharacter.ElevatorMode) elevatorModes.Add(place.Id);
                // The places whose scripts filter a character, stop a character's hair, or move a character's place
                // in the drawing order.
                if (field.ScriptActors.Any(actor => actor.Filter != 0)) filtered.Add(place.Id);
                if (field.ScriptActors.Any(actor => actor.HairStop != default)) hairStops.Add(place.Id);
                if (field.ScriptActors.Any(actor => actor.SortOffset != 0f))
                {
                    sorted.Add(place.Id);
                    offsets.Add(field.ScriptActors.First(actor => actor.SortOffset != 0f).SortOffset);
                }
                foreach (var itemBox in field.ItemBoxes) boxPlaces.Add((place.Id, itemBox.GetArgument(2, 2)));
                if (field.Script != null) foreach (var (signature, count) in field.Script.Unpresented) unpresented[signature] = unpresented.GetValueOrDefault(signature) + count;
                foreach (int id in field.Missing) if (!missing.Contains(id)) missing.Add(id);
            }
            foreach (string script in unfinished) GD.Print("FIELD_CONTRACT_UNFINISHED: " + script);
            if (unfinished.Count != 1 || !unfinished[0].StartsWith("ST0380", StringComparison.Ordinal))
                throw new InvalidOperationException($"Only ST0380 should fail to finish, but {unfinished.Count} scripts did: {string.Join(", ", unfinished)}.");
            if (placed != 2) throw new InvalidOperationException($"The place 210 should hold {placed} actors, not 2.");
            if (fields != 387) throw new InvalidOperationException($"The installation should hold {fields} places of the field, not 387.");
            if (places != 387) throw new InvalidOperationException($"The installation should hold {places} places of the field that run a stage script, not 387.");
            if (actors == 0) throw new InvalidOperationException("The stage scripts of the field place no actor at all.");
            if (players != mapped)
                throw new InvalidOperationException($"The stage scripts should put the player on a point in the {mapped} places whose map holds points, not {players}: {string.Join(", ", withoutPlayer)}.");
            // Every model the stage scripts name is one the installation holds.
            if (missing.Count != 0) throw new InvalidOperationException($"The stage scripts should name {missing.Count} models the disc does not hold: {string.Join(", ", missing)}.");
            // The places whose scripts put the player in the retail's own flags of the character: the edge fall (the
            // retail's bit 0x8 of the player's own word of flags) in the five places that name it, and the elevator
            // mode (its bit 0x20) in the thirty-six that do.
            if (edgeFalls.Count != 5)
                throw new InvalidOperationException($"The stage scripts should put the player in the edge fall in 5 places, not {edgeFalls.Count}: {string.Join(", ", edgeFalls)}.");
            if (elevatorModes.Count != 36)
                throw new InvalidOperationException($"The stage scripts should put the player in the elevator mode in 36 places, not {elevatorModes.Count}: {string.Join(", ", elevatorModes)}.");
            if (unpresented.ContainsKey("xeno/Chr.setEdgeFall(I)V") || unpresented.ContainsKey("xeno/Chr.setElevatorMode(I)V"))
                throw new InvalidOperationException("The stage scripts should not call the two natives the field does not carry out.");
            // The places whose scripts stop a character's hair (the retail's own two numbers in the character's own
            // hair words) and the places whose scripts move a character in the drawing order (the retail's own
            // offset, which it cuts to a whole number before it keeps it).
            if (hairStops.Count != 1 || hairStops[0] != 1802)
                throw new InvalidOperationException($"The stage scripts should stop a character's hair in the place 1802 alone, not in {string.Join(", ", hairStops)}.");
            if (sorted.Count != 2 || sorted[0] != 1712 || sorted[1] != 1713)
                throw new InvalidOperationException($"The stage scripts should move a character in the drawing order in the places 1712 and 1713, not in {string.Join(", ", sorted)}.");
            if (offsets.Any(offset => offset != 1410065408f))
                throw new InvalidOperationException($"The stage scripts should move the characters in the drawing order by 1410065408, not by {string.Join(", ", offsets)}.");

            // A place whose map watches more than one part of the map with different cameras: the camera follows the
            // player into the zone it walks into.
            field.Show(content, 540);
            if (field.Cameras.Count != 14)
                throw new InvalidOperationException($"The place 540 should hold {field.Cameras.Count} cameras, not 14.");
            var walker = field.Field.Actors["1"];
            int watching = field.CameraAt(walker.Position);
            if (watching == 0)
                throw new InvalidOperationException("The place 540's player should stand in a camera zone.");
            if (field.Camera != watching)
                throw new InvalidOperationException($"The place 540 should be watched by the camera {watching}, not {field.Camera}.");
            // The player walks into the zone of another camera, and the camera watches it from there.
            var (step, followed) = ZonePoint(content, "MC_ELS04", watching);
            walker.Position = step;
            for (int frame = 0; frame < 3; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (field.Camera != followed)
                throw new InvalidOperationException($"The camera should follow the player into the camera {followed}, not {field.Camera}.");

            // Every battle program the installation holds (the AI files' code, the battle maps' cameras) is a set of
            // flows the scene runner compiles.
            int thinkFlows = 0;
            foreach (string kind in new[] { "think", "camera" })
                for (int number = 0; number < 100; number++)
                    if (content.Catalog.InstalledPath($"battle/{kind}/{number:000}.flows") is { } flowsPath)
                    {
                        using var flowDocument = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(flowsPath));
                        thinkFlows += new SceneScript(flowDocument.RootElement).Flows.Count;
                    }
            if (thinkFlows == 0) throw new InvalidOperationException("The installation should hold the battle's translated think code.");
            GD.Print($"FIELD_CONTRACTS_OK: {thinkFlows} flows of the battle's think code compile");
            GD.Print($"FIELD_CONTRACTS_OK: the place 210 holds {placed} actors, placed where the script puts them");
            GD.Print($"FIELD_CONTRACTS_OK: the {places} places of the field run their stage scripts and place {actors} actors");
            GD.Print($"FIELD_CONTRACTS_OK: {players} places put the player on one of the map's points");
            GD.Print($"FIELD_CONTRACTS_OK: {controlled} places give the player the control, and {string.Join(", ", controlledPlaces)} take it away");
            GD.Print($"FIELD_CONTRACTS_OK: {windows.Count} places open the retail's window: {string.Join(", ", windows)}");
            GD.Print($"FIELD_CONTRACTS_OK: {menus.Count} places open the retail's menu: {string.Join(", ", menus)}");
            GD.Print($"FIELD_CONTRACTS_OK: {boxPlaces.Count} item boxes (place:serial): {string.Join(", ", boxPlaces.Select(found => $"{found.Place}:{found.Serial}"))}");
            GD.Print($"FIELD_CONTRACTS_OK: the places load the faces of their characters: {dressed.Faces.Count} in the place 322");
            GD.Print($"FIELD_CONTRACTS_OK: the player is in the edge fall in {edgeFalls.Count} places: {string.Join(", ", edgeFalls)}");
            GD.Print($"FIELD_CONTRACTS_OK: the player is in the elevator mode in {elevatorModes.Count} places: {string.Join(", ", elevatorModes)}");
            GD.Print($"FIELD_CONTRACTS_OK: the places that filter a character: {string.Join(", ", filtered)}");
            GD.Print($"FIELD_CONTRACTS_OK: the places that stop a character's hair: {string.Join(", ", hairStops)}");
            GD.Print($"FIELD_CONTRACTS_OK: the places that move a character in the drawing order: {string.Join(", ", sorted)}");
            int calls = 0;
            foreach (var count in unpresented.Values) calls += count;
            GD.Print($"FIELD_CONTRACTS_OK: the field's scripts call {unpresented.Count} natives that are not carried out, {calls} times: {string.Join(", ", unpresented.Keys)}");
            // FieldWindow parses /[label(name)] into Speaker, strips unknown formatting tags, and keeps /[waitkey(n)] keys.
            var testWindow = new FieldWindow();
            testWindow.Print(new[] { "/[label(Shion)]/[color(1)]Hello there./[wait(30)]/[waitkey(64)]" });
            if (testWindow.Speaker != "Shion" || testWindow.Text != "Hello there." || !testWindow.Waiting)
                throw new InvalidOperationException($"FieldWindow parsed speaker='{testWindow.Speaker}' text='{testWindow.Text}' waiting={testWindow.Waiting}.");
            testWindow.Press(FieldWindow.ConfirmKey);
            if (testWindow.TakeSignal() != FieldWindow.ConfirmKey)
                throw new InvalidOperationException("FieldWindow did not signal confirm key after Press.");
            GD.Print("FIELD_CONTRACTS_OK: FieldWindow preserves speaker labels and waitkey signals");
            // The retail's message window is mixed with the scene under it, so the colour it shows is its own fill and
            // its lighter lines over whatever lies behind: over the tutorial room's white floor the longplay's reads
            // (63, 81, 106) and (74, 91, 119) (815 s), and over the Elsa's cabin (43, 55, 76) and (53, 67, 88)
            // (22800 s). The video's own compression moves a reading by a unit or two, so the box is held to four.
            var (windowFill, windowLines) = FieldMapState.WindowColours;
            foreach (var (under, shown, lighter) in new[]
            {
                ((224, 232, 237), (63, 81, 106), (74, 91, 119)),
                ((119, 108, 96), (43, 55, 76), (53, 67, 88)),
            })
            {
                var dark = Mixed(windowFill, under);
                var light = Mixed(windowLines, under);
                if (Math.Abs(dark.Item1 - shown.Item1) > 4 || Math.Abs(dark.Item2 - shown.Item2) > 4 || Math.Abs(dark.Item3 - shown.Item3) > 4
                    || Math.Abs(light.Item1 - lighter.Item1) > 4 || Math.Abs(light.Item2 - lighter.Item2) > 4 || Math.Abs(light.Item3 - lighter.Item3) > 4)
                    throw new InvalidOperationException($"The window's box over ({under.Item1}, {under.Item2}, {under.Item3}) should read "
                        + $"({shown.Item1}, {shown.Item2}, {shown.Item3}) and ({lighter.Item1}, {lighter.Item2}, {lighter.Item3}), but reads "
                        + $"({dark.Item1}, {dark.Item2}, {dark.Item3}) and ({light.Item1}, {light.Item2}, {light.Item3}).");
            }
            GD.Print("FIELD_CONTRACTS_OK: the field's window is mixed with the scene under it as the retail's reads");
            // A cleared window keeps its speaker until the script gives another label, as ST0010's MWS pages show "Allen"
            // on the page after his first clear() (longplay 3112 s); an empty label() ends the speaker's turn.
            var turns = new FieldWindow();
            turns.Print(new[] { "/[label(Allen)]", "By the way, Chief.", "/[waitkey(1)]/[clear()]", "It's just dummy data.", "/[waitkey(64)]/[clear()]", "/[label()]", "Narration.", "/[waitkey(64)]" });
            turns.Press(FieldWindow.ConfirmKey);
            string second = turns.Speaker;
            turns.Press(FieldWindow.ConfirmKey);
            if (second != "Allen" || turns.Speaker != "" || turns.Text != "Narration.")
                throw new InvalidOperationException($"A cleared window should keep its speaker until label() changes it: second page '{second}', third '{turns.Speaker}' '{turns.Text}'.");
            GD.Print("FIELD_CONTRACTS_OK: a cleared window keeps its speaker until the script labels another");
            // The retail's colour codes (MIF2_color) stay with the letters they colour, at the start of a line too, and
            // the layout gives those letters the colour in the GS's scale (0x80 the letters' own).
            var colourWindow = new FieldWindow();
            colourWindow.Print(new[] { "/[color(0x329bbe)]", "Inserted the /[color(0x329bbe)]Mission Key/[color(0x808080)]!/[waitkey(64)]" });
            if (colourWindow.Text != "Inserted the Mission Key!" || !colourWindow.Lettering.Contains("/[color(0x329bbe)]Mission Key/[color(0x808080)]", StringComparison.Ordinal))
                throw new InvalidOperationException($"FieldWindow should keep its colour codes apart from its text: '{colourWindow.Text}' / '{colourWindow.Lettering}'.");
            var colourLine = MessageLayout.Layout(colourWindow.Lettering, content.Catalog.SystemFont)[0];
            if (colourLine.Glyphs[^2].Colour != new Wol.Engine.Imaging.Rgba32(99, 255, 255) || colourLine.Glyphs[^1].Colour != new Wol.Engine.Imaging.Rgba32(255, 255, 255))
                throw new InvalidOperationException($"The layout should colour the Mission Key light blue and the rest white, not {colourLine.Glyphs[^2].Colour} and {colourLine.Glyphs[^1].Colour}.");
            GD.Print("FIELD_CONTRACTS_OK: the window keeps the retail's colour codes and colours the letters they name");

            // Place 210 (ST0210) registers Chr.talkto("Talk_npc1") on its NPC; talking to it runs the translated
            // ST0210.Talk_npc1 flow and opens the field window. Show(210) also attaches RetailRig skeletons to characters.
            field.Show(content, 210);
            if (field.RigCount == 0)
                throw new InvalidOperationException("Place 210 should attach RetailRig skeletons to its field characters.");
            if (field.TalkActors.Count == 0 || field.TalkActors[0].TalkHandler != "Talk_npc1")
                throw new InvalidOperationException($"Place 210 should register a TalkHandler 'Talk_npc1', found {field.TalkActors.Count}.");
            if (!field.Talk(field.TalkActors[0].Position))
                throw new InvalidOperationException("Talking to Place 210's NPC did not invoke its handler.");
            if (field.Window == null || !field.Window.Open)
                throw new InvalidOperationException("Place 210's talkto handler should open the field window.");
            GD.Print($"FIELD_CONTRACTS_OK: Chr.talkto opens the field window in place 210 and {field.RigCount} rigs are attached");

            // Place 231's item box (InitItemBox, serial 4: the longplay's two Med Kit S): the player stands in front of it, facing it, and presses the circle
            // (checkTalkPoint, checkItemBox). The box gives what itembox.dat says it holds and says so (taskItemGet),
            // sets its opened flag, and its lid turns until its count passes 16 (MAP_updateUnitItemBox).
            field.Show(content, 231);
            var box = field.ItemBoxes.FirstOrDefault(held => held.Step == 0)
                ?? throw new InvalidOperationException($"Place 231 should hold a shut item box, not {field.ItemBoxes.Count} boxes.");
            int serial = box.GetArgument(2, 2);
            var contents = content.Catalog.ItemBox(serial) ?? throw new InvalidOperationException($"The installation should say what item box {serial} holds.");
            string itemName = content.Catalog.ItemName(contents.Kind, contents.Item);
            int held = field.State.ItemCount(contents.Item, contents.Kind), gold = field.State.Gold;
            // The place opens with a message that holds the player; the player answers it first.
            for (int frame = 0; frame < 3000 && !field.HasControl; frame++)
            {
                if (field.Waiting) field.Press(FieldWindow.ConfirmKey);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            if (!field.HasControl) throw new InvalidOperationException($"The player should have the control in place 231, but the window shows '{field.Message}'.");
            float yaw = Mathf.DegToRad(box.Turn.Y);
            field.Field.Actors[field.PlayerNode].Position = new Vector3(box.Position.X - 0.7f * Mathf.Sin(yaw), box.Position.Y, box.Position.Z - 0.7f * Mathf.Cos(yaw));
            ((FieldScene)field.Field).ActorHeadings[field.PlayerNode] = yaw;
            for (int frame = 0; frame < 30; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!field.Core.HandleKey(FieldWindow.ConfirmKey))
                throw new InvalidOperationException($"The circle in front of item box {serial} should open it.");
            for (int frame = 0; frame < 2000 && box.Step != 3; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (box.Step != 3 || box.Count != 17)
                throw new InvalidOperationException($"Item box {serial} should stand open with its count at 17, not step {box.Step} count {box.Count}.");
            if (!field.State.ItemBoxOpened(serial))
                throw new InvalidOperationException($"Opening item box {serial} should set its flag.");
            bool given = contents.Gold != 0 ? field.State.Gold == gold + contents.Gold : field.State.ItemCount(contents.Item, contents.Kind) == held + Math.Min(contents.Count, 99);
            if (!given || !field.Message.StartsWith("Obtained ", StringComparison.Ordinal) || (contents.Gold == 0 && !field.Message.Contains(itemName, StringComparison.Ordinal)))
                throw new InvalidOperationException($"Item box {serial} ({contents}) should give its {itemName} and say so, but says '{field.Message}'.");
            GD.Print($"FIELD_CONTRACTS_OK: place 231's item box {serial} opens: '{field.Message}'");

            // Place 231's item in the open (InitItemSymbol, serial 3) draws the model its contents name (SetItemSymbolRsrc)
            // and turns; the player walking into it takes it (MAP_updateUnitItemSymbol: within 0.8 m, no window up).
            for (int frame = 0; frame < 600 && field.Window is { Open: true }; frame++)
            {
                if (field.Waiting) field.Press(FieldWindow.ConfirmKey);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            var symbol = field.BreakableActors.FirstOrDefault(other => other.GetArgument(0, 2) == 5 && !other.Gone)
                ?? throw new InvalidOperationException("Place 231 should hold an item in the open.");
            int symbolSerial = symbol.GetArgument(2, 2);
            var symbolContents = content.Catalog.ItemBox(symbolSerial) ?? throw new InvalidOperationException($"The installation should say what item {symbolSerial} is.");
            if (!symbol.Model.StartsWith("obj/muobj/MU_", StringComparison.Ordinal))
                throw new InvalidOperationException($"Item {symbolSerial} should draw one of the symbols' models, not '{symbol.Model}'.");
            float turned = symbol.Turn.Y;
            for (int frame = 0; frame < 10; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (symbol.Turn.Y == turned) throw new InvalidOperationException($"Item {symbolSerial} should turn.");
            field.Field.Actors[field.PlayerNode].Position = new Vector3(symbol.Position.X, symbol.Position.Y, symbol.Position.Z);
            for (int frame = 0; frame < 30 && !symbol.Gone; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (!symbol.Gone || !field.State.ItemBoxOpened(symbolSerial) || !field.Message.StartsWith("Obtained ", StringComparison.Ordinal))
                throw new InvalidOperationException($"Walking into item {symbolSerial} ({symbolContents}) should take it, but it is {(symbol.Gone ? "gone" : "there")} and the window says '{field.Message}'.");
            GD.Print($"FIELD_CONTRACTS_OK: place 231's item {symbolSerial} ({symbol.Model}) is taken: '{field.Message}'");

            // Place 231's crates and traps can be shot (InitMapKoware makes their word at 0x44 one unless the script gives it;
            // the trap set-up hides the retail's own points, 0x7012, and clears it): the
            // player standing by one aims at it (AimMapUnit: in reach, the nearest), and the shot breaks the aimed one.
            for (int frame = 0; frame < 600 && field.Window is { Open: true }; frame++)
            {
                if (field.Waiting) field.Press(FieldWindow.ConfirmKey);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            var crate = field.BreakableActors.FirstOrDefault(other => other.GetArgument(0, 2) is 2 or 3 && other.GetArgument(0x44, 4) is var shootable && (shootable == -1 || (shootable & 1) == 1) && !other.Gone && other.Visible && other.Model.Length > 0 && other.GetArgument(48, 2) != -1)
                ?? throw new InvalidOperationException("Place 231 should hold a crate the player can shoot.");
            // The shot is the player's from the places before (Runtime.setShootFlag, setShootRange), which the sweep has left off.
            field.State.ShootEnabled = true;
            field.State.ShootRange = 5f;
            // The player stands on the side away from the door the map's own unit 158 makes, which is nearer the crate's
            // other side.
            field.Field.Actors[field.PlayerNode].Position = new Vector3(crate.Position.X, crate.Position.Y, crate.Position.Z + 1.5f);
            for (int frame = 0; frame < 10; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (field.AimTarget != crate)
                throw new InvalidOperationException($"The player beside crate {crate.Serial} should aim at it, not at {field.AimTarget?.Serial.ToString() ?? "nothing"} (shot {field.State.ShootEnabled}, range {field.State.ShootRange}, height {field.State.ShootHeightCheck}, control {field.HasControl}, crate at {crate.Position} visible {crate.Visible} kind {crate.GetArgument(2, 2)} word {crate.GetArgument(0x44, 4)}).");
            if (!field.Core.HandleKey(FieldMap.KeyShoot) || crate.GetArgument(4, 1) != 1)
                throw new InvalidOperationException($"The shot should break the aimed crate {crate.Serial}.");
            GD.Print($"FIELD_CONTRACTS_OK: place 231's crate {crate.Serial} (kind {crate.GetArgument(2, 2)}) is aimed at and shot");

            // Place 180's item box 33 raises its special symbol (unit 2, MU_055) as it opens: hidden until then, it climbs
            // and grows each frame until whole (MAP_updateUnitSpecialSymbol).
            field.State.Reset();
            field.Show(content, 180);
            var raising = field.ItemBoxes.FirstOrDefault(other => (sbyte)other.GetArgument(5, 1) >= 0)
                ?? throw new InvalidOperationException("Place 180 should hold an item box with a special symbol.");
            var special = field.BreakableActors.First(other => other.Serial == (sbyte)raising.GetArgument(5, 1));
            for (int frame = 0; frame < 30; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (special.Visible) throw new InvalidOperationException("A special symbol should stay hidden in its shut box.");
            float low = special.Position.Y;
            raising.SetArgument(4, 1, 1);
            for (int frame = 0; frame < 600 && special.Step != 2; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (!special.Visible || special.Step != 2 || special.Scale != System.Numerics.Vector3.One || Math.Abs(special.Position.Y - low - 17 * 0.03f) > 0.001f)
                throw new InvalidOperationException($"Item box {raising.GetArgument(2, 2)} should raise its symbol whole 0.51 m, not step {special.Step} scale {special.Scale} rise {special.Position.Y - low}.");
            GD.Print($"FIELD_CONTRACTS_OK: place 180's item box {raising.GetArgument(2, 2)} raises its {special.Model}");

            // Place 230's ladder (ST0230 queues it as command 19: ladder 1, direction 0, 9.26 m, its foot climbed down
            // to): the player who walks onto its foot takes it, climbs it a rung of 0.7 m every fifteen ticks, and steps
            // off sideways at its top onto the balcony's landing, 9.04 m up (Ladder_Main).
            field.State.Reset();
            field.Show(content, 230);
            // The place's script shows the balcony's eight lights and asks for 150 frames of effect, as the retail's
            // progressEffect does (sefProgressEffect at 0x2e7198 runs the effect scheduler once for each of the frames
            // it is given), so the lights stand whole at once and do not grow over the place's first two seconds.
            for (int frame = 0; frame < 8 && !field.Core.EffectFrames.Any(frames => frames > 0); frame++)
                await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            var lit = field.Core.EffectFrames.Where(frames => frames > 0).ToArray();
            if (lit.Length < 8 || lit.Min() < 150)
                throw new InvalidOperationException($"Place 230's eight lights should stand whole, having run the 150 frames the script asked for: [{string.Join(",", field.Core.EffectFrames)}].");
            GD.Print($"FIELD_CONTRACTS_OK: place 230's {lit.Length} lights stand whole, having run the 150 frames the script asked for");
            for (int frame = 0; frame < 6000 && !(field.HasControl && field.Window is not { Open: true }); frame++)
            {
                // The tutorial's windows and its question are answered as they come.
                if (field.Waiting || frame % 30 == 29) field.Core.HandleKey(FieldWindow.ConfirmKey);
                await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            }
            if (!field.HasControl) throw new InvalidOperationException($"Place 230 should give the player the control (window {field.Window?.Open}, waiting {field.Waiting}, message '{field.Message}').");
            field.Field.Actors[field.PlayerNode].Position = new Vector3(-8.475f, 0f, 6.88f);
            for (int frame = 0; frame < 120 && !field.Core.Climbing; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!field.Core.Climbing) throw new InvalidOperationException("The player on place 230's ladder foot should take the ladder.");
            field.Core.HeldPad = FieldMapState.PadUp;
            float climbed = 0f;
            int ticks = 0;
            for (; ticks < 2400 && climbed < 9f; ticks++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
                climbed = field.Field.Actors[field.PlayerNode].Position.Y;
            }
            for (int frame = 0; frame < 60; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            climbed = field.Field.Actors[field.PlayerNode].Position.Y;
            if (Mathf.Abs(climbed - 9.1f) > 0.01f) throw new InvalidOperationException($"The climber should hold the top rung at 9.1 m, not {climbed}.");
            field.Core.HeldPad = FieldMapState.PadRight;
            for (int frame = 0; frame < 240 && field.Core.Climbing; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            field.Core.HeldPad = 0;
            var landed = field.Field.Actors[field.PlayerNode].Position;
            if (field.Core.Climbing || Mathf.Abs(landed.Y - 9.04f) > 0.05f)
                throw new InvalidOperationException($"The climber should step off onto the balcony at 9.04 m, not stand at {landed} (climbing {field.Core.Climbing}).");
            GD.Print($"FIELD_CONTRACTS_OK: place 230's ladder is climbed in {ticks} frames and left onto the balcony at {landed}");

            // The balcony's event line (the map's event points, pair 1: z = 5, walked over) calls ST0230's KickEvent(100, 1),
            // which walks the player on and gives Shion's word on choosing with L1 and R1 (msg_2F).
            for (float z = landed.Z; z > 4.6f; z -= 0.05f)
            {
                field.Field.Actors[field.PlayerNode].Position = new Vector3(landed.X, landed.Y, z);
                await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            }
            for (int frame = 0; frame < 600 && !(field.Message ?? "").Contains("L1 and R1"); frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!(field.Message ?? "").Contains("L1 and R1"))
                throw new InvalidOperationException($"Walking over place 230's balcony line should give Shion's word on L1 and R1, not '{field.Message}'.");
            GD.Print("FIELD_CONTRACTS_OK: place 230's balcony line calls KickEvent and gives the L1 and R1 word");

            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("FIELD_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>
    /// A colour of the retail's message window as the screen shows it: the box's own colour mixed with the scene under
    /// it in the values the PS2 shows.
    /// </summary>
    /// <param name="fill">The box's own colour and how much of it is opaque.</param>
    /// <param name="under">The colour of the scene the box lies over.</param>
    private static (int Red, int Green, int Blue) Mixed(Rgba32 fill, (int Red, int Green, int Blue) under)
    {
        float alpha = fill.Alpha / 255f;
        return ((int)MathF.Round(fill.Red * alpha + under.Red * (1f - alpha)),
            (int)MathF.Round(fill.Green * alpha + under.Green * (1f - alpha)),
            (int)MathF.Round(fill.Blue * alpha + under.Blue * (1f - alpha)));
    }

    /// <summary>
    /// A point of the map that one of the map's camera zones watches with a camera other than the one given, and the
    /// camera that watches it.
    /// </summary>
    /// <param name="content">The installed content the map comes from.</param>
    /// <param name="map">The map's name, as the retail names it ("MC_ELS04").</param>
    /// <param name="except">The camera to look for another one than.</param>
    private static (Vector3 Point, int Camera) ZonePoint(RetailContent content, string map, int except)
    {
        using var document = JsonDocument.Parse(content.Cameras(map));
        var zones = document.RootElement.GetProperty("zones");
        var vertices = zones.GetProperty("vertices");
        foreach (var triangle in zones.GetProperty("triangles").EnumerateArray())
        {
            int camera = triangle.GetProperty("camera").GetInt32();
            if (camera == 0 || camera == except) continue;
            var corners = triangle.GetProperty("vertices");
            var a = vertices[corners[0].GetInt32()];
            var b = vertices[corners[1].GetInt32()];
            var c = vertices[corners[2].GetInt32()];
            return (new Vector3((a[0].GetSingle() + b[0].GetSingle() + c[0].GetSingle()) / 3f,
                (a[1].GetSingle() + b[1].GetSingle() + c[1].GetSingle()) / 3f,
                (a[2].GetSingle() + b[2].GetSingle() + c[2].GetSingle()) / 3f), camera);
        }
        throw new InvalidOperationException($"The map {map} names no camera zone other than {except}.");
    }
}
