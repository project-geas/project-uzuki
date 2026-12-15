// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the screen's own effects: the slots the scripts fill, the presets they name, and the wash that fades.
/// </summary>
public partial class DefocusContracts : Node
{
    public override void _Ready()
    {
        try
        {
            var defocus = new DefocusState();
            var resolved = new List<DefocusEffect>();

            // A script sets a slot: the kind and the sixteen numbers, the ones it leaves out being zero.
            defocus.Set(0, 1, new[] { 0, 1, 1048576, 0x40808080, 8, 8, -16, -16 });
            var slot = defocus.Slots[0];
            if (slot.Kind != 1) throw new InvalidOperationException($"The slot holds the kind {slot.Kind}, not 1.");
            if (slot.Numbers[2] != 1048576) throw new InvalidOperationException("The slot does not hold the number the script gave it.");
            if (slot.Numbers[3] != 0x40808080) throw new InvalidOperationException("The slot does not hold the colour the script gave it.");
            if (slot.Numbers[7] != unchecked((uint)-16)) throw new InvalidOperationException("The slot does not hold the negative number the script gave it.");
            if (slot.Numbers[8] != 0) throw new InvalidOperationException("The slot holds a number the script did not give it.");

            // A script sets a kind of its own with no numbers: the kind stays and the numbers are cleared.
            defocus.Set(0, 9, null);
            slot = defocus.Slots[0];
            if (slot.Kind != 9) throw new InvalidOperationException($"The slot holds the kind {slot.Kind}, not 9.");
            if (slot.Numbers[2] != 0) throw new InvalidOperationException("The slot keeps a number the script cleared.");

            // A script sets a kind of zero: the slot holds nothing.
            defocus.Set(0, 0, null);
            if (defocus.Slots[0].Kind != 0) throw new InvalidOperationException("The slot keeps an effect the script stopped.");
            if (defocus.Active) throw new InvalidOperationException("The screen holds an effect the script stopped.");

            // A slot below zero clears every slot; a slot past the last one is not a slot at all.
            defocus.Set(0, 1, new[] { 1 });
            defocus.Set(-1, 1, null);
            if (defocus.Active) throw new InvalidOperationException("A slot below zero did not clear the screen.");
            defocus.Set(16, 1, new[] { 1 });
            if (defocus.Active) throw new InvalidOperationException("A slot past the last one was taken for an effect.");

            // The presets: the first one lays two washes of grey over the picture, one moved along its width and one
            // along its height.
            defocus.Quick(0, 1, 5000, 1);
            var first = defocus.Slots[0];
            var second = defocus.Slots[1];
            if (first.Kind != 1 || second.Kind != 1) throw new InvalidOperationException("The first preset does not hold two washes.");
            if (first.Numbers[1] != 1 || second.Numbers[1] != 1) throw new InvalidOperationException("The first preset does not draw each of its washes once.");
            if (first.Numbers[2] != 5000 || second.Numbers[2] != 5000) throw new InvalidOperationException("The first preset does not hold the number the script gave it.");
            if (first.Numbers[3] != 0x40808080 || second.Numbers[3] != 0x40808080) throw new InvalidOperationException("The first preset does not hold the grey it draws with.");
            if (first.Numbers[4] != 1) throw new InvalidOperationException("The first preset does not move its first wash along the picture's width.");
            if (second.Numbers[5] != 1) throw new InvalidOperationException("The first preset does not move its second wash along the picture's height.");

            // A preset of zero clears the group and leaves the other groups alone.
            defocus.Quick(0, 0, 0, 0);
            if (defocus.Slots[0].Kind != 0 || defocus.Slots[1].Kind != 0) throw new InvalidOperationException("A preset of zero did not clear its group.");
            defocus.Quick(1, 1, 4000, 2);
            if (defocus.Slots[4].Kind != 1) throw new InvalidOperationException("A preset of zero cleared another group.");
            defocus.Quick(4, 1, 3000, 3);
            if (defocus.Slots[4].Numbers[2] != 4000) throw new InvalidOperationException("A group past the last one was taken for an effect.");

            // A script sets one number of one slot.
            defocus.Number(4, 3, 0x1020304);
            if (defocus.Slots[4].Numbers[3] != 0x1020304) throw new InvalidOperationException("The number was not set in the slot.");

            // The wash that fades: its colour falls by the target's amount every frame, and it stops when it has
            // fallen all the way.
            defocus.Set(8, 10, new[] { 0x1000000 });
            defocus.Advance(resolved);
            slot = defocus.Slots[8];
            if (slot.Kind != 10) throw new InvalidOperationException("The fading wash stopped at once.");
            if (slot.Numbers[5] != 0x7f808080) throw new InvalidOperationException($"The fading wash holds the colour {slot.Numbers[5]:X8}, not 7F808080.");
            for (int frame = 0; frame < 126; frame++) defocus.Advance(resolved);
            if (defocus.Slots[8].Kind != 10) throw new InvalidOperationException("The fading wash stopped before it had faded.");
            defocus.Advance(resolved);
            if (defocus.Slots[8].Kind != 0) throw new InvalidOperationException("The fading wash did not stop when it had faded.");

            // The wash drifts: its window moves by the numbers the script gave it.
            defocus.Set(9, 10, new[] { 0x4000000, -1, -1, 2, 2 });
            defocus.Advance(resolved);
            slot = defocus.Slots[9];
            if (slot.Numbers[6] != unchecked((uint)-1) || slot.Numbers[7] != unchecked((uint)-1))
                throw new InvalidOperationException("The fading wash does not drift along the picture's width.");
            if (slot.Numbers[8] != 2 || slot.Numbers[9] != 2)
                throw new InvalidOperationException("The fading wash does not grow along the picture's height.");

            // The depth of field: preset 1 softens what lies beyond its depth, preset 2 what lies nearer. A depth of the
            // 24-bit buffer stands for a distance under the retail's default clip range (0.01 to 99000).
            var focus = new DefocusState();
            if (focus.DepthOfField() != null) throw new InvalidOperationException("A screen with no effect asks for depth of field.");
            focus.Quick(0, 1, 116880, 1);
            if (focus.DepthOfField() is not { } beyond || MathF.Abs(beyond.FarDistance - 1.4354f) > 0.001f || beyond.NearDistance != 0f || beyond.Amount <= 0f)
                throw new InvalidOperationException("Preset 1 does not soften what lies beyond its depth.");
            focus.Quick(0, 2, 16264, 4);
            if (focus.DepthOfField() is not { } nearer || MathF.Abs(nearer.NearDistance - 10.3145f) > 0.01f || nearer.FarDistance != 0f)
                throw new InvalidOperationException("Preset 2 does not soften what lies nearer than its depth.");
            // Preset 2 leaves the colour of the preset before it in a window number of its copies, which is not a shift:
            // its 4-pixel copies blur four times what 1-pixel copies on a fresh screen do.
            var single = new DefocusState();
            single.Quick(0, 2, 16264, 1);
            if (single.DepthOfField() is not { } once || MathF.Abs(nearer.Amount - once.Amount * 4) > 1e-5f)
                throw new InvalidOperationException("A colour left in a slot was read as a shift of the picture.");
            focus.ClipNear = 0.1f; focus.ClipFar = 1000f;
            if (focus.DepthOfField() is not { } clipped || clipped.NearDistance <= nearer.NearDistance)
                throw new InvalidOperationException("The script's clip range does not place the depth.");
            focus.Quick(0, 0, 0, 0);
            if (focus.DepthOfField() != null) throw new InvalidOperationException("A cleared group keeps its depth of field.");

            GD.Print("DEFOCUS_CONTRACTS_OK: the screen's effects hold the slots the scripts fill, the presets they name, the wash that fades and the depth of field");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("DEFOCUS_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
