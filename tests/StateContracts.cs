// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the game's own state the way the scripts write it: the thirty-two registers the game keeps between the
/// scenes, the map the game is on, and the flags the scripts set and read.
/// </summary>
public partial class StateContracts : Node
{
    public override void _Ready()
    {
        try
        {
            var state = new GameState();
            var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
            state.Bind(natives);
            // A script with no flows of its own: the natives only need a scene to write their result into.
            using var document = JsonDocument.Parse("""{"scene":"state","classes":{},"flows":[]}""");
            var scene = new SceneScript(document.RootElement);

            // The registers: the game keeps thirty-two of them, and the retail masks the number a script names.
            var set = natives["xeno/util/Runtime.setRegister(II)V"] ?? throw new InvalidOperationException("The retail's setRegister is not bound.");
            var get = natives["xeno/util/Runtime.getRegister(I)I"] ?? throw new InvalidOperationException("The retail's getRegister is not bound.");
            // The register a script names is the first argument, and the value it keeps is the second.
            var call = new NativeCall();
            call.Ints[0] = 3;
            call.Ints[1] = 0x1234;
            set(scene, call);
            if (state.Register(3) != 0x1234) throw new InvalidOperationException($"The register 3 should hold 0x1234, not {state.Register(3)}.");
            var read = new NativeCall();
            read.Ints[0] = 3;
            get(scene, read);
            if (read.Int != 0x1234) throw new InvalidOperationException($"The retail's getRegister should give 0x1234, not {read.Int}.");
            // The number a script names is masked to the thirty-two the game keeps.
            call.Ints[0] = 35;
            call.Ints[1] = 7;
            set(scene, call);
            if (state.Register(3) != 7) throw new InvalidOperationException($"The register 35 should be the register 3, not {state.Register(3)}.");
            call.Ints[0] = -1;
            call.Ints[1] = 9;
            set(scene, call);
            if (state.Register(31) != 9) throw new InvalidOperationException($"The register -1 should be the register 31, not {state.Register(31)}.");
            read.Ints[0] = 32;
            get(scene, read);
            if (read.Int != state.Register(0)) throw new InvalidOperationException($"The register 32 should be the register 0, not {read.Int}.");

            // The map the game is on: the first argument names it, the second is of no use and the third says how the
            // map is changed.
            var location = natives["xeno/util/Runtime.setLocation(III)V"] ?? throw new InvalidOperationException("The retail's setLocation is not bound.");
            var where = natives["xeno/util/Runtime.getLocation()I"] ?? throw new InvalidOperationException("The retail's getLocation is not bound.");
            call.Ints[0] = 210;
            call.Ints[1] = -1;
            call.Ints[2] = 0;
            location(scene, call);
            var place = new NativeCall();
            where(scene, place);
            if (place.Int != 210 || state.Location != 210) throw new InvalidOperationException($"The game should be on the map 210, not {place.Int}.");
            // The second argument is of no use: the map the game is on is the first one.
            call.Ints[0] = 540;
            call.Ints[1] = 12345;
            call.Ints[2] = 1;
            location(scene, call);
            where(scene, place);
            if (place.Int != 540) throw new InvalidOperationException($"The game should be on the map 540, not {place.Int}.");

            // The flags: the number a script names is the bit the flag has, and it reads as many bits as it asks for.
            var setFlag = natives["xeno/util/Runtime.setFlags(III)V"] ?? throw new InvalidOperationException("The retail's setFlags is not bound.");
            var getFlag = natives["xeno/util/Runtime.getFlags(II)I"] ?? throw new InvalidOperationException("The retail's getFlags is not bound.");
            call.Ints[0] = 1010;
            call.Ints[1] = 1;
            call.Ints[2] = 1;
            setFlag(scene, call);
            if (state.Flag(1010, 1) != 1) throw new InvalidOperationException($"The flag 1010 should be set, not {state.Flag(1010, 1)}.");
            // A flag of more than one bit holds the value it is given, in the bits it names.
            call.Ints[0] = 2000;
            call.Ints[1] = 4;
            call.Ints[2] = 9;
            setFlag(scene, call);
            if (state.Flag(2000, 4) != 9) throw new InvalidOperationException($"The flag 2000 should hold 9, not {state.Flag(2000, 4)}.");
            var readFlag = new NativeCall();
            readFlag.Ints[0] = 2000;
            readFlag.Ints[1] = 4;
            getFlag(scene, readFlag);
            if (readFlag.Int != 9) throw new InvalidOperationException($"The retail's getFlags should give 9, not {readFlag.Int}.");
            // A flag that is not set reads as nothing.
            readFlag.Ints[0] = 1011;
            readFlag.Ints[1] = 1;
            getFlag(scene, readFlag);
            if (readFlag.Int != 0) throw new InvalidOperationException($"The flag 1011 should not be set, not {readFlag.Int}.");

            // A new game clears the state: the flags, the registers and the map.
            state.Reset();
            if (state.Flag(1010, 1) != 0 || state.Register(3) != 0 || state.Location != 0)
                throw new InvalidOperationException("A new game should clear the flags, the registers and the map.");

            // Save and load round-trip: flags, party, registers, location, gold, items and place/entrance survive.
            state.SetFlag(42, 1, 1);
            state.SetRegister(5, 77);
            state.SetLocation(210);
            state.PartyMembers[0].Character = 1;
            // A new game's purse holds 1000 (PartyDataInit).
            if (state.Gold != 1000) throw new InvalidOperationException($"A new game's purse should hold 1000, not {state.Gold}.");
            state.AddGold(1250);
            state.AddItem(10, 3);
            state.MailFlag(0x04000007);
            state.UnlockEtherTec(12);
            var shion = state.Vitals(1);
            // Without the disc's experience table the points come but the level stays.
            int gained = shion.AwardProgress(150, 25, 25, 25);
            if (gained != 0 || shion.Level != 1 || shion.Exp != 150 || shion.TechPoints != 25 || !shion.SpendTechUpgrade() || !shion.SpendEtherUpgrade() || !shion.SpendSkillUpgrade())
                throw new InvalidOperationException("CharacterVitals level-up or T/E/S point upgrade failed.");
            shion.Weapon = "Mk.2 Frame"; shion.WeaponBonus = 8;
            shion.Armor = "Mk.2 Vest"; shion.ArmorBonus = 6;
            string savePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"saga_state_contract_{Guid.NewGuid():N}.json");
            try
            {
                state.SaveTo(savePath, 210, 2);
                var restored = new GameState();
                var point = restored.LoadFrom(savePath) ?? throw new InvalidOperationException("LoadFrom returned null for existing save.");
                var restoredShion = restored.Vitals(1);
                if (point.Place != 210 || point.Entrance != 2 || restored.Flag(42, 1) != 1 || restored.Register(5) != 77
                    || restored.Location != 210 || restored.PartyMembers[0].Character != 1 || restored.Gold != 2250
                    || !restored.HasItem(10, 3) || restored.ItemCount(10) != 3 || restored.MailFlag(7) != 1 || restored.MailFlag(0x05000000) != 1 || restored.MailFlag(0x05000001) != 1 || !restored.HasEtherTec(12)
                    || restoredShion.Exp != 150 || restoredShion.TechRank != 2 || restoredShion.WeaponBonus != 8 || restoredShion.ArmorBonus != 6)
                    throw new InvalidOperationException("Loaded game state did not match saved state.");
            }
            finally
            {
                if (System.IO.File.Exists(savePath)) System.IO.File.Delete(savePath);
            }

            GD.Print("STATE_CONTRACTS_OK: the game keeps thirty-two registers, the number a script names is masked to them");
            GD.Print("STATE_CONTRACTS_OK: the map the game is on is the first argument of setLocation, and the second is of no use");
            GD.Print("STATE_CONTRACTS_OK: a flag holds the value it is given in the bits it names, and a new game clears the state");
            GD.Print("STATE_CONTRACTS_OK: save and load round-trip flags, party, registers, location, gold and items");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("STATE_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
