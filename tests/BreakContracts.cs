// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.World;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the objects the player can break: the models they are drawn with, the flag that breaks them, and the event
/// the place's script is told of it with.
/// Argument: <c>--install-root=DIR</c>.
/// </summary>
public partial class BreakContracts : Node
{
    public override async void _Ready()
    {
        try
        {
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "Field" };
            AddChild(field);

            // The field notices a break in its own process, so the test lets the field run before it looks.
            async Task Settle(int frames = 2)
            {
                for (int frame = 0; frame < frames; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            // The place 140: its script makes the crates the player breaks, and gives each of them a number of its own.
            field.Show(content, 140);
            var breakables = field.BreakableActors;
            if (breakables.Count != 12)
                throw new InvalidOperationException($"The place 140 should make {breakables.Count} objects the player can break, not 12.");
            // The crates the script gives a number to are drawn with the models of the disc.
            var crates = breakables.Where(actor => actor.GetArgument(48, 2) != -1).ToList();
            if (crates.Count != 5)
                throw new InvalidOperationException($"The place 140 should make {crates.Count} crates the script numbers, not 5.");
            var models = crates.Select(actor => actor.Model).OrderBy(model => model, StringComparer.Ordinal).ToList();
            var expected = new[] { "obj/muobj/MU_040", "obj/muobj/MU_040", "obj/muobj/MU_041", "obj/muobj/MU_042", "obj/muobj/MU_042" };
            if (!models.SequenceEqual(expected))
                throw new InvalidOperationException($"The place 140 should draw its crates with {string.Join(", ", expected)}, not {string.Join(", ", models)}.");
            // The numbers the script gives them are the ones its own broken method knows.
            var calls = crates.Select(actor => actor.GetArgument(48, 2)).OrderBy(call => call).ToList();
            if (!calls.SequenceEqual(new[] { 0, 1, 2, 3, 4 }))
                throw new InvalidOperationException($"The place 140 should number its crates 0 to 4, not {string.Join(", ", calls)}.");
            // The trigger the retail keeps for itself has no mesh, and the disc holds no model of it.
            var triggers = breakables.Where(actor => actor.ModelId == 0x7012).ToList();
            if (triggers.Count != 2)
                throw new InvalidOperationException($"The place 140 should make {triggers.Count} of the retail's own triggers, not 2.");
            foreach (var trigger in triggers)
                if (trigger.Model.Length > 0)
                    throw new InvalidOperationException($"The retail's own trigger should have no mesh, but it is drawn with {trigger.Model}.");

            // The game has not been told of a break yet.
            if (field.State.Flag(4004, 1) != 0)
                throw new InvalidOperationException("The place 140 should not have been told of a break before one was made.");

            // The player breaks the crate the script numbered 0: the place's script is told of it, with that number.
            var first = crates.First(actor => actor.GetArgument(48, 2) == 0);
            first.SetArgument(4, 1, 1);
            await Settle();
            if (field.State.Flag(4004, 1) != 1)
                throw new InvalidOperationException($"The place 140's script should have been told of the break, not {field.State.Flag(4004, 1)}.");
            // The broken trap stays while its burst counts its frames (MAP_updateUnitTrap), hidden.
            if (first.Gone)
                throw new InvalidOperationException("The place 140's broken trap was taken away before its burst counted its frames.");
            // The crate is broken, and the flag it was broken with is the one the retail keeps.
            if (!first.Broken)
                throw new InvalidOperationException("The place 140's crate was not marked as broken.");
            if (first.GetArgument(4, 1) != 1)
                throw new InvalidOperationException("The place 140's crate does not hold the flag it was broken with.");

            // The retail's own trigger is taken away without a word: no sound, no effect and no event.
            var silent = triggers[0];
            silent.SetArgument(4, 1, 1);
            await Settle();
            if (!silent.Gone)
                throw new InvalidOperationException("The retail's own trigger was not taken away when it was broken.");
            if (field.State.Flag(4005, 1) != 0)
                throw new InvalidOperationException("The retail's own trigger raised an event.");

            // The door of the place is not an object the player can break: the flag means something else there.
            var door = breakables.First(actor => actor.GetArgument(0, 2) == 1);
            door.SetArgument(4, 1, 1);
            await Settle();
            if (door.Broken || door.Gone)
                throw new InvalidOperationException("The place 140's door was broken by the flag that breaks a crate.");

            // The engine takes the broken crate of the retail away itself, after the frames the retail counts: its word at 0x3c,
            // thirty a second (MAP_updateUnitKoware).
            var other = crates.First(actor => actor.GetArgument(48, 2) == 1);
            other.SetArgument(0, 2, 2);
            other.SetArgument(4, 1, 1);
            await Settle();
            if (other.Gone)
                throw new InvalidOperationException("The broken crate was taken away before the retail's own count of frames.");
            for (int frame = 0; frame < other.GetArgument(0x3c, 4) * 2 + 6; frame++) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (!other.Gone)
                throw new InvalidOperationException("The broken crate was not taken away after the retail's own count of frames.");

            // Shooting a crate within ShootRange sets the broken flag and breaks it on the next tick.
            var target = crates.FirstOrDefault(actor => !actor.Broken && !actor.Gone);
            if (target != null)
            {
                field.State.ShootEnabled = true;
                target.Visible = true;
                target.SetArgument(0, 2, 2);
                if (!field.Shoot(target.Position))
                    throw new InvalidOperationException("FieldMap.Shoot did not hit the crate at its own position.");
                await Settle();
                if (!target.Broken)
                    throw new InvalidOperationException("Shot crate was not marked broken.");
            }

            GD.Print("BREAK_CONTRACTS_OK: the place 140 makes the crates the player breaks, and the script is told of a break with the number it gave the crate");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("BREAK_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
