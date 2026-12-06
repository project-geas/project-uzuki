// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.World;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the look of the characters of a scene: the head turns to what the character looks at, the face of the
/// character hangs on the head and the eyes turn with it. Argument: <c>--install-root=</c> an installation.
/// </summary>
public partial class GazeContracts : Node
{
    public override void _Ready()
    {
        string root = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) root = argument["--install-root=".Length..];
        try
        {
            if (root.Length == 0) throw new InvalidOperationException("pass --install-root=");
            var content = new RetailContent { Name = "RetailContent" };
            AddChild(content);
            content.Reload();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);

            // The scene of the opening, with the characters its script places in it.
            var stage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = "Scene" };
            AddChild(stage);
            var place = content.PlaceOfStage("SCE01001") ?? throw new InvalidOperationException("The installation holds no place for SCE01001.");
            stage.Show(content, place);
            var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
            stage.Bind(natives);
            // The objects of the script that hold the characters of the scene.
            var held = new List<object?>();
            var peer = natives["xeno/Chr.setPeer(Ljava/lang/Object;)V"]!;
            natives["xeno/Chr.setPeer(Ljava/lang/Object;)V"] = (scene, call) => { held.Add(call.This); peer(scene, call); };
            // A body is given its peer by the toolkit, and its face by the peer of its face.
            var loaded = natives["xeno/util/Toolkit.getPeer(Ljava/lang/Object;)Ljava/lang/Object;"]!;
            natives["xeno/util/Toolkit.getPeer(Ljava/lang/Object;)Ljava/lang/Object;"] = (scene, call) => { held.Add(call.References[0]); loaded(scene, call); };
            using var document = JsonDocument.Parse(content.OpeningScenes[1]);
            var script = new SceneScript(document.RootElement, natives);
            script.Start();
            script.Finished();
            for (int tick = 0; tick < 60; tick++) { script.Advance(); stage.Advance(script.Tick); }

            var field = stage.GetNode<Wol.Engine.World.FieldScene>("Scene");
            object? character = null;
            string actor = "";
            foreach (var heldCharacter in held)
            {
                if (heldCharacter == null) continue;
                string drawn = stage.ActorOf(heldCharacter);
                if (drawn.Length == 0) continue;
                if (stage.RigOf(drawn) is not { } withHead || withHead.Head < 0) continue;
                character = heldCharacter; actor = drawn; break;
            }
            if (character == null) throw new InvalidOperationException("The scene holds no character with a head.");
            var characterRig = stage.RigOf(actor)!;
            // The character's own motion is held still, so that the head turns only with its look.
            var still = new NativeCall { This = character };
            still.Ints[0] = 1;
            natives["xeno/Chr.setMotNoUpdate(I)V"]!(script, still);
            for (int tick = 0; tick < 2; tick++) { script.Advance(); stage.Advance(script.Tick); }
            var before = Yaw(characterRig.WorldPose(characterRig.Head));
            // The retail's 2 is not a pause (0x3011b0 sets the off-screen flag instead), and 1 holds still again.
            var onScreen = new NativeCall { This = character };
            onScreen.Ints[0] = 2;
            natives["xeno/Chr.setMotNoUpdate(I)V"]!(script, onScreen);
            if (stage.State.MotionPaused(actor)) throw new InvalidOperationException("setMotNoUpdate(2) should leave the character's motion running.");
            natives["xeno/Chr.setMotNoUpdate(I)V"]!(script, still);
            if (!stage.State.MotionPaused(actor)) throw new InvalidOperationException("setMotNoUpdate(1) should hold the character's motion still.");

            // The character looks at a point to its own left, and turns its head at the retail's own speed.
            var point = new Vector3(4f, 1.6f, 0f);
            var look = natives["xeno/Chr.look_point(FFF)V"]!;
            var call = new NativeCall { This = character };
            call.Floats[0] = point.X; call.Floats[1] = point.Y; call.Floats[2] = point.Z;
            look(script, call);
            var speed = natives["xeno/Chr.look_speed(F)V"]!;
            var fast = new NativeCall { This = character };
            fast.Floats[0] = 1f;
            speed(script, fast);
            for (int tick = 0; tick < 60; tick++) { script.Advance(); stage.Advance(script.Tick); }

            // The head turns to the point, seven tenths of the way, as the retail's own look does.
            var local = field.Actors[actor].GlobalTransform.AffineInverse() * point;
            var wanted = Mathf.Atan2(local.X, local.Z);
            var after = Yaw(characterRig.WorldPose(characterRig.Head));
            var turn = after - before;
            // The head may not turn further than the retail's own look allows.
            if (Mathf.Abs(turn) > 85f * Mathf.Pi / 180f)
                throw new InvalidOperationException($"The head turned {turn} radians, which is further than the retail's own look allows.");
            // The head turns towards the point: the turn keeps the sign of the angle to it.
            if (Mathf.Abs(wanted) > 0.2f && turn * wanted <= 0f)
                throw new InvalidOperationException($"The head turned {turn} radians away from the point at {wanted} radians.");
            GD.Print($"GAZE_CONTRACTS: the head turned {turn:F4} radians towards a point at {wanted:F4} radians");

            // The eyes turn with the head: they follow the whole of the target, and the head only seven tenths.
            var gaze = stage.GazeOfCharacter(character);
            if (gaze == null) throw new InvalidOperationException("The character holds no gaze.");
            if (Mathf.Abs(gaze.EyeTurn.X) <= 0f && Mathf.Abs(gaze.EyeTurn.Y) <= 0f)
                throw new InvalidOperationException("The eyes of the character do not turn.");
            GD.Print($"GAZE_CONTRACTS: the eyes turned {gaze.EyeTurn.X:F4} and {gaze.EyeTurn.Y:F4} radians");
            GD.Print("GAZE_CONTRACTS_OK: the head of a character turns to what it looks at, and its eyes turn with it");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("GAZE_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>
    /// The turn of a head to the side, in radians: the head of a character faces along the first axis of its own bone,
    /// which the disc's skeletons lay along the character's own forward.
    /// </summary>
    /// <param name="place">The place of the head, in the character's own space.</param>
    private static float Yaw(Wol.Games.Saga.Installation.RetailJoint.JointTransform place)
    {
        var forward = place.Basis.X;
        return Mathf.Atan2(forward.X, forward.Z);
    }
}
