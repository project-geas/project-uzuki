// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.World;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the place of the characters of a scene: the way the retail turns them, and the way it moves them.
/// Argument: <c>--install-root=</c> an installation.
/// </summary>
public partial class SceneContracts : Node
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
            // The object of the script that holds the character the retail turns last: the one a size is given to as
            // well, for the retail sizes a character of the scene the same way it turns it.
            object? held = null;
            var rotate = natives["xeno/Chr.setRotate()V"]!;
            natives["xeno/Chr.setRotate()V"] = (scene, call) => { held = call.This; rotate(scene, call); };
            // The peer of every model the script loads: the object a unit of the scene is sized by.
            var peers = new List<object>();
            var load = natives["xeno/util/Toolkit.loadResource(Ljava/lang/Object;I)V"]!;
            natives["xeno/util/Toolkit.loadResource(Ljava/lang/Object;I)V"] = (scene, call) => { peers.Add(call.References[0]!); load(scene, call); };
            // Every character that plays a motion: the character whose own action the retail's system clears.
            var actors = new List<object?>();
            var motion = natives["xeno/Chr.mtn(IIFZ)V"]!;
            natives["xeno/Chr.mtn(IIFZ)V"] = (scene, call) => { actors.Add(call.This); motion(scene, call); };
            using var document = JsonDocument.Parse(content.OpeningScenes[1]);
            var script = new SceneScript(document.RootElement, natives);
            script.Start();
            script.Finished();
            for (int tick = 0; tick < 60; tick++) { script.Advance(); stage.Advance(script.Tick); }

            var field = stage.GetNode<Wol.Engine.World.FieldScene>("Scene");
            const string actor = "character0";
            if (!field.Actors.ContainsKey(actor)) throw new InvalidOperationException("The scene holds no character to turn.");

            // The script places the characters of the opening: two of them stand and face one another.
            var characters = stage.Characters;
            if (characters.Count == 0) throw new InvalidOperationException("The scene places no characters.");
            int standing = 0;
            foreach (var character in characters)
            {
                if (!character.Visible) continue;
                standing++;
                if (character.Rotation.X != 0 || character.Rotation.Z != 0)
                    throw new InvalidOperationException($"The character {character.Model} should stand upright, not turned {character.Rotation}.");
            }
            if (standing == 0) throw new InvalidOperationException("The scene shows no characters.");

            // The retail turns a character of the scene with its tilt first, then its heading and its roll, for its
            // actor is built of its place, its tilt, its heading, its roll and its size, in that order.
            var angles = new Vector3(20f, 35f, 15f);
            stage.Facing(actor, angles);
            var expected = new Basis(Vector3.Back, Mathf.DegToRad(angles.Z))
                         * new Basis(Vector3.Up, Mathf.DegToRad(angles.Y))
                         * new Basis(Vector3.Right, Mathf.DegToRad(angles.X));
            if (!field.Actors[actor].Basis.IsEqualApprox(expected))
                throw new InvalidOperationException($"The character should be turned by its tilt, its heading and its roll in that order, not {field.Actors[actor].Basis}.");

            // The heading of a character counts from +Z towards +X, for a character's own front is +Z: the motions of
            // the disc walk their character along +Z.
            var heading = new Vector3(0f, 40f, 0f);
            stage.Facing(actor, heading);
            var front = field.Actors[actor].Basis * Vector3.Back;
            var turned = new Vector3(Mathf.Sin(Mathf.DegToRad(heading.Y)), 0f, Mathf.Cos(Mathf.DegToRad(heading.Y)));
            if (!front.IsEqualApprox(turned))
                throw new InvalidOperationException($"A character headed {heading.Y} should face {turned}, not {front}.");

            // The retail sizes a character and a unit of the scene alike: the setScale of each writes the size into
            // the actor, whose matrix is built of it, and it is built after the turn, so the size multiplies the
            // columns of the turn.
            var size = natives["xeno/Chr.setScale(FFF)V"];
            var unitSize = natives["xeno/Unit.setScale(FFF)V"];
            if (size == null || unitSize == null) throw new InvalidOperationException("The retail's setScale of a character or of a unit is not bound.");
            if (held == null) throw new InvalidOperationException("The script turned no character to size.");
            if (peers.Count < 2) throw new InvalidOperationException("The scene loads too few models to size two of them.");

            // The retail draws a model in groups, and the script shows or hides the group it names: the front hair of
            // a character, or the ornament that stands in its place.
            var part = natives["xeno/Chr.setVisible(IZ)V"];
            if (part == null) throw new InvalidOperationException("The retail's per-group visibility is not bound.");
            var grouped = new NativeCall { This = held };
            grouped.Ints[0] = 16; grouped.Ints[1] = 0;
            part(script, grouped);
            string groupedActor = stage.ActorOf(held);
            var drawn = stage.Characters.FirstOrDefault(entry => entry.Actor == groupedActor);
            if (drawn == null || !drawn.Hidden.Contains(16))
                throw new InvalidOperationException("A hidden group of a character's model did not reach the character.");
            grouped.Ints[1] = 1;
            part(script, grouped);
            drawn = stage.Characters.FirstOrDefault(entry => entry.Actor == groupedActor);
            if (drawn == null || drawn.Hidden.Contains(16))
                throw new InvalidOperationException("A shown group of a character's model did not reach the character.");

            // The render level the script asks for: the retail's own word is a set of shading flags of its model
            // library, which the stage's map and each character are drawn with. The port carries the word and does not
            // act on it, so what is checked here is that it reaches the stage and the character it names.
            var stageLevel = natives["xeno/Stage.renderCommand(I)V"]!;
            var chrLevel = natives["xeno/Chr.renderCommand(I)V"]!;
            var level = new NativeCall { This = held };
            level.Ints[0] = 4;
            stageLevel(script, level);
            if (stage.RenderLevel != 4) throw new InvalidOperationException($"The stage should keep the render level the script gives it, not {stage.RenderLevel}.");
            chrLevel(script, level);
            drawn = stage.Characters.FirstOrDefault(entry => entry.Actor == groupedActor);
            if (drawn == null || drawn.RenderLevel != 4)
                throw new InvalidOperationException($"A character should keep the render level the script gives it, not {drawn?.RenderLevel.ToString() ?? "none"}.");
            GD.Print("SCENE_CONTRACTS_OK: the stage and a character keep the render level the script gives them");

            // The filter a character is drawn with: the retail's own Gunosys filter (the number 2) and its Stealth one
            // (the number 3) are the two filters its drawing holds, and the filter clears the character's bit 0x800 of
            // its flags. The retail answers -1 for the numbers 0 and 1 and 4 for the numbers 2 and 3.
            var setFilter = natives["xeno/Chr.setFilter(I)I"]!;
            var setFilterParam = natives["xeno/Chr.setFilterParam([F)V"]!;
            var setFlags = natives["xeno/Chr.setFlags(I)V"]!;
            var getFlags = natives["xeno/Chr.getFlags()I"]!;
            string filteredActor = stage.ActorOf(held);
            if (filteredActor.Length == 0) throw new InvalidOperationException("The script turned no character to filter.");
            var filterCall = new NativeCall { This = held };
            filterCall.Ints[0] = 2;
            setFilter(script, filterCall);
            if (filterCall.Int != 4) throw new InvalidOperationException($"The retail's filter of a character answers 4 for the number 2, not {filterCall.Int}.");
            var filtered = stage.Characters.FirstOrDefault(entry => entry.Actor == filteredActor);
            if (filtered == null || filtered.Filter != 2)
                throw new InvalidOperationException($"A character should keep the filter the script gives it, not {filtered?.Filter.ToString() ?? "none"}.");
            // The filter clears the bit 0x800 of the character's flags.
            var flagsCall = new NativeCall { This = held };
            flagsCall.Ints[0] = 0x800;
            setFlags(script, flagsCall);
            filterCall.Ints[0] = 2;
            setFilter(script, filterCall);
            var flagsRead = new NativeCall { This = held };
            getFlags(script, flagsRead);
            if (flagsRead.Int != 0)
                throw new InvalidOperationException($"The filter should clear the bit 0x800 of the character's flags, not leave {flagsRead.Int}.");
            // The four numbers of the filter: the retail writes them into the character, and the first of them is the
            // transparency the character is drawn by.
            var paramCall = new NativeCall { This = held };
            paramCall.References[0] = new float[] { 0.24f, 38f, 50f, 0.85f };
            setFilterParam(script, paramCall);
            filtered = stage.Characters.FirstOrDefault(entry => entry.Actor == filteredActor);
            if (filtered == null || filtered.FilterParams != new System.Numerics.Vector4(0.24f, 38f, 50f, 0.85f))
                throw new InvalidOperationException($"A character should keep the filter's four numbers the script gives it, not {filtered?.FilterParams.ToString() ?? "none"}.");
            // The character is drawn by that transparency: the retail's model draws each of its materials by it, so a
            // character the script gave a transparency of 0.24 is drawn a quarter as strong as it is whole.
            var ghostCall = new NativeCall { This = held };
            ghostCall.References[0] = new float[] { 0.24f, 0f, 0f, 0f };
            setFilterParam(script, ghostCall);
            float ghost = AlphaOf(field, filteredActor);
            if (Math.Abs(ghost - 0.24f) > 0.001f)
                throw new InvalidOperationException($"A character with the Gunosys filter should be drawn by the transparency 0.24, not by {ghost}.");
            // The filter taken away: the character is drawn whole again, and the retail answers -1.
            filterCall.Ints[0] = 0;
            setFilter(script, filterCall);
            if (filterCall.Int != -1) throw new InvalidOperationException($"The retail's filter of a character answers -1 for the number 0, not {filterCall.Int}.");
            filtered = stage.Characters.FirstOrDefault(entry => entry.Actor == filteredActor);
            if (filtered == null || filtered.Filter != 0)
                throw new InvalidOperationException($"A character should lose the filter the script takes away, not keep {filtered?.Filter.ToString() ?? "none"}.");
            float wholeAgain = AlphaOf(field, filteredActor);
            if (wholeAgain >= 0f)
                throw new InvalidOperationException($"A character without a filter should be drawn whole, not by {wholeAgain}.");
            GD.Print("SCENE_CONTRACTS_OK: a character keeps the retail's filter and the flags it clears, and is drawn by the transparency the script gives it");

            // The retail's own words of a character: the flags of its shape, the two numbers its hair is stopped with,
            // the offset its place in the drawing order is moved by, the scale its shadow is cut by and the hand it
            // holds its weapon with.
            var symmetry = natives["xeno/Chr.setSymmetryY(I)V"]!;
            var ignoreShape = natives["xeno/Chr.ignoreShape(I)V"]!;
            var hairStop = natives["xeno/Chr.hairStop(II)V"]!;
            var sortOffset = natives["xeno/Chr.setSortOffset(F)V"]!;
            var shadowClip = natives["xeno/Chr.shadow_clip_scale(F)V"]!;
            var hand = natives["xeno/Chr.setHand(I)V"]!;
            var words = new NativeCall { This = held };
            words.Ints[0] = 1;
            symmetry(script, words);
            ignoreShape(script, words);
            words.Ints[0] = 3; words.Ints[1] = 4;
            hairStop(script, words);
            words.Floats[0] = 1.5f;
            sortOffset(script, words);
            words.Floats[0] = 0.5f;
            shadowClip(script, words);
            words.Ints[0] = 2;
            hand(script, words);
            filtered = stage.Characters.FirstOrDefault(entry => entry.Actor == filteredActor);
            if (filtered == null || filtered.ShapeFlags != 0x410 || filtered.HairStop != (3, 4) || filtered.SortOffset != 1.5f
                || filtered.ShadowClipScale != 0.5f || filtered.Hand != 2)
                throw new InvalidOperationException($"A character should keep the retail's own words the script gives it, not {filtered}.");
            GD.Print("SCENE_CONTRACTS_OK: a character keeps the retail's own words of its shape, its hair, its order, its shadow and its hand");

            var call = new NativeCall { This = held };
            // The size is not even: a size that is the same on every axis would fit either side of the turn.
            call.Floats[0] = 0.5f; call.Floats[1] = 0.75f; call.Floats[2] = 1.25f;
            size(script, call);
            // A unit of the scene is sized the same way, on the actor of its own.
            var unitCall = new NativeCall { This = peers[1] };
            unitCall.Floats[0] = 0.25f; unitCall.Floats[1] = 1.5f; unitCall.Floats[2] = 0.75f;
            unitSize(script, unitCall);
            var sized = new List<SceneStageState.Character>();
            foreach (var character in stage.Characters)
                if (character.Scale != System.Numerics.Vector3.One) sized.Add(character);
            if (sized.Count != 2) throw new InvalidOperationException($"A size should reach two of the scene's characters, not {sized.Count}.");
            if (sized[0].Actor == sized[1].Actor) throw new InvalidOperationException("A size should reach a character of the scene of its own.");
            foreach (var character in sized)
            {
                var turn = new Basis(Vector3.Back, Mathf.DegToRad(character.Rotation.Z))
                         * new Basis(Vector3.Up, Mathf.DegToRad(character.Rotation.Y))
                         * new Basis(Vector3.Right, Mathf.DegToRad(character.Rotation.X));
                if (!field.Actors[character.Actor].Basis.IsEqualApprox(Basis.FromScale(new Vector3(character.Scale.X, character.Scale.Y, character.Scale.Z)) * turn))
                    throw new InvalidOperationException($"The character {character.Actor} should be drawn at the size the script gave it, not {field.Actors[character.Actor].Basis}.");
            }
            // A character that stands upright would not show where the size falls in the matrix, so it is turned.
            var resized = sized[0];
            var tilted = new Vector3(20f, 35f, 15f);
            stage.Facing(resized.Actor, tilted);
            var tilt = new Basis(Vector3.Back, Mathf.DegToRad(tilted.Z))
                     * new Basis(Vector3.Up, Mathf.DegToRad(tilted.Y))
                     * new Basis(Vector3.Right, Mathf.DegToRad(tilted.X));
            if (!field.Actors[resized.Actor].Basis.IsEqualApprox(Basis.FromScale(new Vector3(resized.Scale.X, resized.Scale.Y, resized.Scale.Z)) * tilt))
                throw new InvalidOperationException($"A character of the scene should be drawn at the size the script gave it, not {field.Actors[resized.Actor].Basis}.");
            // The size stands until the script gives another one.
            stage.Resize(resized.Actor, Vector3.One);
            if (!field.Actors[resized.Actor].Basis.IsEqualApprox(tilt))
                throw new InvalidOperationException("A character of the scene should be drawn at the size it was last given.");

            // The script places the characters of the opening: two of them stand and face one another.
            GD.Print($"SCENE_CONTRACTS: the scene places {characters.Count} characters, {standing} of them shown");
            GD.Print("SCENE_CONTRACTS_OK: a character of the scene is turned by its tilt, then its heading and its roll");
            GD.Print("SCENE_CONTRACTS_OK: the heading of a character counts from +Z towards +X");
            GD.Print("SCENE_CONTRACTS_OK: a character of the scene is drawn at the size the script gave it");
            GD.Print("SCENE_CONTRACTS_OK: a unit of the scene is drawn at the size the script gave it");

            // How a character and a unit are carried forward: the retail's paths mean different things for the two,
            // and the paths it does not use start nothing at all.
            var chr = script.Create(script.Class("xeno/Chr"));
            var unit = script.Create(script.Class("xeno/Unit"));
            var startChr = natives["xeno/Chr.start(ILjava/lang/Object;)V"]!;
            var startUnit = natives["xeno/Unit.start(ILjava/lang/Object;)V"]!;
            var start = new NativeCall { This = chr };
            start.Ints[0] = 0;
            startChr(script, start);
            if (stage.BehaviourOf(chr) != SceneStageState.Behaviour.Default)
                throw new InvalidOperationException($"A character started with the first path should stand as it is, not {stage.BehaviourOf(chr)}.");
            start.Ints[0] = 1;
            startChr(script, start);
            if (stage.BehaviourOf(chr) != SceneStageState.Behaviour.Sequence)
                throw new InvalidOperationException($"A character started with the second path should follow a sequence, not {stage.BehaviourOf(chr)}.");
            start.Ints[0] = 2;
            startChr(script, start);
            if (stage.BehaviourOf(chr) != SceneStageState.Behaviour.Player)
                throw new InvalidOperationException($"A character started with the third path should be the player, not {stage.BehaviourOf(chr)}.");
            start.Ints[0] = 4;
            startChr(script, start);
            if (stage.BehaviourOf(chr) != SceneStageState.Behaviour.Sequence)
                throw new InvalidOperationException($"A character started with the fifth path should follow a sequence, not {stage.BehaviourOf(chr)}.");
            start.Ints[0] = 5;
            startChr(script, start);
            if (stage.BehaviourOf(chr) != SceneStageState.Behaviour.MotionPack)
                throw new InvalidOperationException($"A character started with the sixth path should play a motion pack, not {stage.BehaviourOf(chr)}.");
            // The fourth path starts nothing: the character keeps the way it was carried forward.
            start.Ints[0] = 3;
            startChr(script, start);
            if (stage.BehaviourOf(chr) != SceneStageState.Behaviour.MotionPack)
                throw new InvalidOperationException($"A character started with the fourth path should keep its own way, not {stage.BehaviourOf(chr)}.");
            GD.Print("SCENE_CONTRACTS_OK: a character is carried forward as the retail's own paths name it, and the path it does not use starts nothing");

            // A unit: the retail reads the unit's own algorithm and takes the routine of it from the bits it holds.
            var startOf = new NativeCall { This = unit };
            startOf.Ints[0] = 0;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.Default)
                throw new InvalidOperationException($"A unit started with the first path should stand as it is, not {stage.BehaviourOf(unit)}.");
            Set(unit, "algorithm", 0);
            startOf.Ints[0] = 1;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.Sequence)
                throw new InvalidOperationException($"A unit whose algorithm names the first routine should follow a sequence, not {stage.BehaviourOf(unit)}.");
            Set(unit, "algorithm", 0x100);
            startOf.Ints[0] = 2;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.Parts)
                throw new InvalidOperationException($"A unit whose algorithm names the second routine should follow its parts, not {stage.BehaviourOf(unit)}.");
            Set(unit, "algorithm", 0x200);
            startOf.Ints[0] = 2;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.Parts)
                throw new InvalidOperationException($"A unit whose algorithm names the second routine should follow its parts, not {stage.BehaviourOf(unit)}.");
            Set(unit, "algorithm", 0x300);
            startOf.Ints[0] = 2;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.Parts2)
                throw new InvalidOperationException($"A unit whose algorithm names the third routine should follow its parts the other way, not {stage.BehaviourOf(unit)}.");
            // An algorithm that names no routine leaves the unit as it was.
            Set(unit, "algorithm", 0x400);
            startOf.Ints[0] = 2;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.Parts2)
                throw new InvalidOperationException($"A unit whose algorithm names no routine should keep its own way, not {stage.BehaviourOf(unit)}.");
            // The fourth path starts nothing, and the fifth plays a motion pack.
            startOf.Ints[0] = 4;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.Parts2)
                throw new InvalidOperationException($"A unit started with the fifth path should keep its own way, not {stage.BehaviourOf(unit)}.");
            startOf.Ints[0] = 5;
            startUnit(script, startOf);
            if (stage.BehaviourOf(unit) != SceneStageState.Behaviour.MotionPack)
                throw new InvalidOperationException($"A unit started with the sixth path should play a motion pack, not {stage.BehaviourOf(unit)}.");
            GD.Print("SCENE_CONTRACTS_OK: a unit is carried forward by the routine its own algorithm names, and the paths it does not use start nothing");

            // The signal a character or a unit is given.
            var signalChr = natives["xeno/Chr.signal(I)V"]!;
            var signalUnit = natives["xeno/Unit.signal(I)V"]!;
            var signal = new NativeCall { This = chr };
            signal.Ints[0] = 7;
            signalChr(script, signal);
            if (stage.SignalOf(chr) != 7) throw new InvalidOperationException($"A character given the signal 7 should keep it, not {stage.SignalOf(chr)}.");
            var unitSignal = new NativeCall { This = unit };
            unitSignal.Ints[0] = 3;
            signalUnit(script, unitSignal);
            if (stage.SignalOf(unit) != 3) throw new InvalidOperationException($"A unit given the signal 3 should keep it, not {stage.SignalOf(unit)}.");
            GD.Print("SCENE_CONTRACTS_OK: a character and a unit keep the signal they are given");

            // Where a character looks: the point, the thing, the angle of its own eyes and how fast each of them turns.
            var lookDefault = natives["xeno/Chr.look_default()V"]!;
            var lookSpeed = natives["xeno/Chr.look_speed(F)V"]!;
            var lookEyeSpeed = natives["xeno/Chr.look_eye_speed(F)V"]!;
            var lookEyeSet = natives["xeno/Chr.look_eye_set(FF)V"]!;
            var lookPoint = natives["xeno/Chr.look_point(FFF)V"]!;
            var lookChar = natives["xeno/Chr.look_char(Ljava/lang/Object;)V"]!;
            var lookUnit = natives["xeno/Chr.look_unit(Ljava/lang/Object;)V"]!;
            var lookCamera = natives["xeno/Chr.look_camera()V"]!;
            var look = new NativeCall { This = chr };
            lookDefault(script, look);
            var gaze = stage.GazeOfCharacter(chr) ?? throw new InvalidOperationException("A character that looks as it stands should have a gaze.");
            if (gaze.Target != GazeTarget.Default || gaze.EyeSpeed != 1f || gaze.LookSpeed != 1f || gaze.Object != null)
                throw new InvalidOperationException($"A character that looks as it stands should look as it stands, not {gaze.Target} at {gaze.EyeSpeed} and {gaze.LookSpeed}.");
            look.Floats[0] = 0.5f;
            lookSpeed(script, look);
            look.Floats[0] = 0.25f;
            lookEyeSpeed(script, look);
            look.Floats[0] = 30f;
            look.Floats[1] = -15f;
            lookEyeSet(script, look);
            if (Mathf.Abs(gaze.LookSpeed - 0.5f) > 0.0001f || Mathf.Abs(gaze.EyeSpeed - 0.25f) > 0.0001f)
                throw new InvalidOperationException($"The speeds of the gaze should be 0.5 and 0.25, not {gaze.LookSpeed} and {gaze.EyeSpeed}.");
            if (Mathf.Abs(gaze.Eyes.X - Mathf.DegToRad(30f)) > 0.0001f || Mathf.Abs(gaze.Eyes.Y - Mathf.DegToRad(-15f)) > 0.0001f)
                throw new InvalidOperationException($"The eyes of the gaze should be 30 and -15 degrees, not {gaze.Eyes}.");
            if (gaze.EyeMode != 14) throw new InvalidOperationException($"The retail's own way of moving the eyes should be 14, not {gaze.EyeMode}.");
            look.Floats[0] = 1f;
            look.Floats[1] = 2f;
            look.Floats[2] = 3f;
            lookPoint(script, look);
            if (gaze.Target != GazeTarget.Point || gaze.Point != new System.Numerics.Vector3(1, 2, 3))
                throw new InvalidOperationException($"A character that looks at a point should look at {gaze.Point}, not {gaze.Target}.");
            var other = script.Create(script.Class("xeno/Chr"));
            var at = new NativeCall { This = chr };
            at.References[0] = other;
            lookChar(script, at);
            if (gaze.Target != GazeTarget.Character || !ReferenceEquals(gaze.Object, other))
                throw new InvalidOperationException("A character that looks at another should look at that one.");
            lookUnit(script, at);
            if (gaze.Target != GazeTarget.Unit || !ReferenceEquals(gaze.Object, other))
                throw new InvalidOperationException("A character that looks at a unit should look at that one.");
            lookCamera(script, look);
            if (gaze.Target != GazeTarget.Camera) throw new InvalidOperationException($"A character that looks at the camera should look at it, not {gaze.Target}.");
            GD.Print("SCENE_CONTRACTS_OK: a character looks as it stands, at a point, at a character, at a unit or at the camera, with the angles and the speeds the script gives it");

            // The effects of the scene: where they stand, which way they face, how big they are and the retail's own
            // flags of them.
            var effect = script.Create(script.Class("xeno/Effect"));
            var disp = natives["xeno/Effect.disp(Z)V"]!;
            var translate = natives["xeno/Effect.setTranslate()V"]!;
            var effectRotate = natives["xeno/Effect.setRotate()V"]!;
            var scale = natives["xeno/Effect.setScale(FFF)V"]!;
            var clip = natives["xeno/Effect.setClip(Z)Z"]!;
            var forceLoop = natives["xeno/Effect.setForceLoop(Z)V"]!;
            var motionOf = natives["xeno/Effect.setMotion(Z)V"]!;
            var noAttach = natives["xeno/Effect.noAttach(Z)V"]!;
            var clear = natives["xeno/Effect.clearEffect()V"]!;
            var effectCall = new NativeCall { This = effect };
            Set(effect, "id", 1402);
            effectCall.Ints[0] = 1;
            disp(script, effectCall);
            if (stage.EffectOfScript(effect)?.Id != 1402)
                throw new InvalidOperationException($"An effect should keep the id the script gives it, not {stage.EffectOfScript(effect)?.Id}.");
            if (stage.EffectOfScript(effect)?.Shown != true) throw new InvalidOperationException("An effect the script shows should be shown.");
            // The retail makes the effect's own peer with the place the script gives it, so an effect the script has
            // placed stands there from the start, without the script translating it.
            var placed = script.Create(script.Class("xeno/Effect"));
            Set(placed, "id", 1515);
            Set(placed, "px", 4.5f);
            Set(placed, "py", 0.5f);
            Set(placed, "pz", -2.5f);
            var placedCall = new NativeCall { This = placed };
            placedCall.Ints[0] = 1;
            disp(script, placedCall);
            if (stage.EffectOfScript(placed)?.Position != new System.Numerics.Vector3(4.5f, 0.5f, -2.5f))
                throw new InvalidOperationException($"An effect the script has placed should stand there, not at {stage.EffectOfScript(placed)?.Position}.");
            Set(effect, "px", 1.5f);
            Set(effect, "py", 2.5f);
            Set(effect, "pz", 3.5f);
            translate(script, effectCall);
            if (stage.EffectOfScript(effect)?.Position != new System.Numerics.Vector3(1.5f, 2.5f, 3.5f))
                throw new InvalidOperationException($"An effect should stand where the script puts it, not at {stage.EffectOfScript(effect)?.Position}.");
            Set(effect, "rx", 90f);
            Set(effect, "ry", 45f);
            Set(effect, "rz", 0f);
            effectRotate(script, effectCall);
            var effectTurn = stage.EffectOfScript(effect)?.Rotation ?? System.Numerics.Vector3.Zero;
            if (Mathf.Abs(effectTurn.X - Mathf.DegToRad(90f)) > 0.0001f || Mathf.Abs(effectTurn.Y - Mathf.DegToRad(45f)) > 0.0001f)
                throw new InvalidOperationException($"An effect should face the way the script turns it, not {effectTurn}.");
            var effectSize = new NativeCall { This = effect };
            effectSize.Floats[0] = 2f;
            effectSize.Floats[1] = 3f;
            effectSize.Floats[2] = 4f;
            scale(script, effectSize);
            if (stage.EffectOfScript(effect)?.Size != new System.Numerics.Vector3(2, 3, 4))
                throw new InvalidOperationException($"An effect should be as big as the script makes it, not {stage.EffectOfScript(effect)?.Size}.");
            // The pictures of an effect are drawn with the materials of the scene, so the effect is drawn in it.
            if (stage.EffectOfScript(effect)?.GroupId is not { Length: > 0 })
                throw new InvalidOperationException("An effect of the scene should have a portable billboard group.");
            // The retail keeps the flags of an effect in a word of their own, and gives the word back.
            var flags = new NativeCall { This = effect };
            flags.Ints[0] = 1;
            clip(script, flags);
            if (flags.Int != 0x10) throw new InvalidOperationException($"The clip of an effect should be 0x10, not {flags.Int}.");
            forceLoop(script, flags);
            motionOf(script, flags);
            noAttach(script, flags);
            if (stage.EffectOfScript(effect)?.Flags != (0x10 | 0x20 | 0x80 | 0x400))
                throw new InvalidOperationException($"The flags of an effect should be the retail's own, not {stage.EffectOfScript(effect)?.Flags:x}.");
            flags.Ints[0] = 0;
            clip(script, flags);
            if (flags.Int != (0x20 | 0x80 | 0x400)) throw new InvalidOperationException($"The clip of an effect should be cleared, not {flags.Int:x}.");
            clear(script, effectCall);
            if (stage.EffectOfScript(effect)?.Shown != false) throw new InvalidOperationException("An effect the script clears should not be shown.");
            GD.Print("SCENE_CONTRACTS_OK: an effect stands, faces and is as big as the script makes it, and keeps the retail's own flags");

            // The turn and the place of a character, read back into the fields the script keeps them in.
            if (peers.Count == 0) throw new InvalidOperationException("The scene loads no model to read the turn of.");
            var loaded = (ScriptObject)peers[0];
            var getRotate = natives["xeno/Chr.getRotate()V"]!;
            var getTranslate = natives["xeno/Unit.getTranslate()V"]!;
            Set(loaded, "rx", 0f);
            Set(loaded, "ry", 0f);
            Set(loaded, "rz", 0f);
            getRotate(script, new NativeCall { This = loaded });
            var read = stage.Characters.FirstOrDefault(entry => entry.Actor == "character0");
            if (read == null) throw new InvalidOperationException("The scene holds no character to read the turn of.");
            if (Mathf.Abs(SceneScript.Number(loaded, "ry") - read.Rotation.Y) > 0.01f)
                throw new InvalidOperationException($"The turn of a character should be read back as {read.Rotation.Y}, not {SceneScript.Number(loaded, "ry")}.");
            Set(loaded, "px", 0f);
            Set(loaded, "py", 0f);
            Set(loaded, "pz", 0f);
            getTranslate(script, new NativeCall { This = loaded });
            var stood = stage.Characters.FirstOrDefault(entry => entry.Actor == "character0");
            if (stood == null) throw new InvalidOperationException("The scene holds no character to read the place of.");
            if (Mathf.Abs(SceneScript.Number(loaded, "pz") - stood.Position.Z) > 0.01f)
                throw new InvalidOperationException($"The place of a character should be read back as {stood.Position.Z}, not {SceneScript.Number(loaded, "pz")}.");
            GD.Print("SCENE_CONTRACTS_OK: the turn and the place of a character are read back into the fields the script keeps them in");

            // The retail's system signals that the characters' own actions are to be cleared, and the character that
            // starts with the sequence path clears its own action when it does. The opening's own script signals it.
            if (!script.MethodCleared)
                throw new InvalidOperationException("The opening's script should have signalled the characters' own actions to be cleared.");
            // A signal that is not given is of no use: the retail takes no notice of it.
            script.SignalMethod(false);
            if (!script.MethodCleared) throw new InvalidOperationException("The signal should stand until the scene changes.");
            // A character that plays a motion: the script object that plays it and the actor it is drawn in.
            ScriptObject? acted = null;
            string actedActor = "";
            foreach (var candidate in actors)
            {
                if (candidate == null) continue;
                int index = peers.IndexOf(candidate);
                if (index < 0) continue;
                string name = "character" + index;
                if (stage.Characters.FirstOrDefault(entry => entry.Actor == name)?.Playing == null) continue;
                acted = (ScriptObject)candidate;
                actedActor = name;
                break;
            }
            if (acted == null) throw new InvalidOperationException("The scene plays no motion to clear.");
            var clearing = new NativeCall { This = acted };
            clearing.Ints[0] = 1;
            startChr(script, clearing);
            if (stage.Characters.FirstOrDefault(entry => entry.Actor == actedActor)?.Playing != null)
                throw new InvalidOperationException($"The character {actedActor} should have cleared its own action.");
            GD.Print("SCENE_CONTRACTS_OK: the system signals that the characters' own actions are to be cleared, and a character that starts again clears its own action");

            // The studio holds eight cameras (0..7); Camera.change switches which one drives the scene camera, and
            // Camera.start(3, target) records the mode and follow target.
            var createCam = natives["xeno/Camera.create(I)Lxeno/Camera;"]!;
            var setCamPos = natives["xeno/Camera.setTranslate(FFF)V"]!;
            var setCamFov = natives["xeno/Camera.setFov(F)V"]!;
            var changeCam = natives["xeno/Camera.change()V"]!;
            var startCam = natives["xeno/Camera.start(ILjava/lang/Object;)V"]!;
            var c0Call = new NativeCall(); c0Call.Ints[0] = 0; createCam(script, c0Call);
            var c1Call = new NativeCall(); c1Call.Ints[0] = 1; createCam(script, c1Call);
            var cam0 = c0Call.Reference!; var cam1 = c1Call.Reference!;
            var pos0 = new NativeCall { This = cam0 }; pos0.Floats[0] = 1f; pos0.Floats[1] = 2f; pos0.Floats[2] = 3f; setCamPos(script, pos0);
            var fov0 = new NativeCall { This = cam0 }; fov0.Floats[0] = 45f; setCamFov(script, fov0);
            var pos1 = new NativeCall { This = cam1 }; pos1.Floats[0] = 10f; pos1.Floats[1] = 20f; pos1.Floats[2] = 30f; setCamPos(script, pos1);
            var fov1 = new NativeCall { This = cam1 }; fov1.Floats[0] = 60f; setCamFov(script, fov1);
            changeCam(script, new NativeCall { This = cam0 });
            if (stage.ActiveCameraId != 0 || !field.Camera.Position.IsEqualApprox(new Vector3(1f, 2f, 3f)) || Math.Abs(field.Camera.Fov - 45f) > 0.01f)
                throw new InvalidOperationException($"Camera 0 should drive the scene at (1,2,3) fov 45, not id {stage.ActiveCameraId} at {field.Camera.Position} fov {field.Camera.Fov}.");
            changeCam(script, new NativeCall { This = cam1 });
            if (stage.ActiveCameraId != 1 || !field.Camera.Position.IsEqualApprox(new Vector3(10f, 20f, 30f)) || Math.Abs(field.Camera.Fov - 60f) > 0.01f)
                throw new InvalidOperationException($"Camera 1 should drive the scene at (10,20,30) fov 60, not id {stage.ActiveCameraId} at {field.Camera.Position} fov {field.Camera.Fov}.");
            var startCall = new NativeCall { This = cam1 }; startCall.Ints[0] = 3; startCall.References[0] = acted; startCam(script, startCall);
            var studio1 = stage.CameraOf(cam1) ?? throw new InvalidOperationException("Camera 1 was not tracked.");
            if (studio1.Mode != 3 || !ReferenceEquals(studio1.Target, acted))
                throw new InvalidOperationException($"Camera.start(3, target) should keep mode 3 and target, not mode {studio1.Mode}.");
            GD.Print("SCENE_CONTRACTS_OK: the studio keeps independent cameras, Camera.change switches the active camera and Camera.start records mode and target");

            // Runtime.setLocation's MapChange2 draws the map its number names in the scene's place: SCE01001 stands in
            // MC_VOK23 (38), and SCE01002 cuts to the control room, MC_VOK01 (16), and back.
            if (content.Catalog.MapOfNumber(16) != "MC_VOK01" || content.Catalog.MapOfNumber(38) != "MC_VOK23")
                throw new InvalidOperationException($"Map 16 should be MC_VOK01 and map 38 MC_VOK23, not {content.Catalog.MapOfNumber(16)} and {content.Catalog.MapOfNumber(38)}.");
            if (stage.Map != "MC_VOK23") throw new InvalidOperationException($"SCE01001 should stand in MC_VOK23, not {stage.Map}.");
            stage.State.ChangeMap(content.Catalog.MapOfNumber(16));
            if (stage.Map != "MC_VOK01" || !field.Actors.TryGetValue("map/MC_VOK01", out var room) || !room.Visible || field.Actors["0"].Visible)
                throw new InvalidOperationException($"The scene should draw MC_VOK01 in place of its own map, not {stage.Map}.");
            stage.State.ChangeMap(content.Catalog.MapOfNumber(38));
            if (stage.Map != "MC_VOK23" || room.Visible || !field.Actors["0"].Visible)
                throw new InvalidOperationException("The scene should draw its own map again, with the control room hidden.");
            GD.Print("SCENE_CONTRACTS_OK: Runtime.setLocation draws the map its number names in the scene's place, and back");

            // The tutorial's ghosts: the three enemies of the simulator's scene (SCE010B00) are drawn as ghosts that
            // materialise. The retail gives each of them its Gunosys filter (the number 2) and grows the
            // transparency the filter is drawn by by 0.01 a pass, and the longplay shows them appear as thin slivers
            // that grow and fade in (14:23.8 to 14:26 of the longplay).
            var tutorial = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = "Tutorial" };
            AddChild(tutorial);
            var tutorialPlace = content.PlaceOfStage("SCE010B00") ?? throw new InvalidOperationException("The installation holds no place for SCE010B00.");
            tutorial.Show(content, tutorialPlace);
            var tutorialNatives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
            tutorial.Bind(tutorialNatives);
            using var tutorialDocument = JsonDocument.Parse(content.StageScript("SCE010B00"));
            var tutorialScript = new SceneScript(tutorialDocument.RootElement, tutorialNatives);
            tutorialScript.Start();
            if (tutorialScript.Movie is { }) tutorialScript.Finished();
            var tutorialField = tutorial.GetNode<Wol.Engine.World.FieldScene>("Scene");
            string[] ghosts = { "enemy/feso/feso_002", "enemy/feso/feso_001", "enemy/fema/fema_001" };
            var materialised = new Dictionary<string, int>();
            var lastTransparency = new Dictionary<string, float>();
            var drawnBy = new Dictionary<string, float>();
            for (int tick = 0; tick < 700; tick++)
            {
                tutorialScript.Advance();
                tutorial.Advance(tutorialScript.Tick);
                foreach (string ghostModel in ghosts)
                {
                    var character = tutorial.Characters.FirstOrDefault(entry => entry.Model == ghostModel);
                    if (character == null || character.Filter != 2) continue;
                    if (!materialised.ContainsKey(ghostModel)) materialised[ghostModel] = tick;
                    float transparency = character.FilterParams.X;
                    if (lastTransparency.TryGetValue(ghostModel, out float before) && transparency > before)
                    {
                        float step = transparency - before;
                        if (Math.Abs(step - 0.01f) > 0.0001f)
                            throw new InvalidOperationException($"The ghost {ghostModel} should grow its transparency by 0.01 a pass, not by {step}.");
                    }
                    lastTransparency[ghostModel] = transparency;
                    // The ghost is drawn by that transparency: the retail's model draws each of its materials by it,
                    // so a ghost at a third is drawn a third as strong as it would be whole.
                    if (transparency > 0f && transparency < 1f && !drawnBy.ContainsKey(ghostModel))
                    {
                        float drawnAlpha = AlphaOf(tutorialField, character.Actor);
                        if (Math.Abs(drawnAlpha - transparency) > 0.001f)
                            throw new InvalidOperationException($"The ghost {ghostModel} should be drawn by the transparency {transparency}, not by {drawnAlpha}.");
                        drawnBy[ghostModel] = drawnAlpha;
                    }
                }
            }
            if (materialised.Count != ghosts.Length)
                throw new InvalidOperationException($"The scene should give its filter to all three of its ghosts, not to {materialised.Count} of them.");
            if (drawnBy.Count != ghosts.Length)
                throw new InvalidOperationException($"The scene should draw all three of its ghosts by their transparency, not {drawnBy.Count} of them.");
            foreach (string ghostModel in ghosts)
                if (Math.Abs(lastTransparency[ghostModel] - 1f) > 0.0001f)
                    throw new InvalidOperationException($"The ghost {ghostModel} should be whole at the end, not at a transparency of {lastTransparency[ghostModel]}.");
            // The ghosts materialise one after another: the longplay shows the two soldiers first and the crab last.
            var order = materialised.OrderBy(entry => entry.Value).Select(entry => entry.Key).ToArray();
            if (!order.SequenceEqual(ghosts))
                throw new InvalidOperationException($"The ghosts should materialise one after another, not {string.Join(", ", order)}.");
            GD.Print("SCENE_CONTRACTS_OK: the tutorial's ghosts are given the retail's filter, grow their transparency by 0.01 a pass and are drawn by it");

            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("SCENE_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>
    /// The alpha an actor's own surfaces are drawn by, as the engine draws them: a surface lit by a vertex light is
    /// faded by its own shader, which carries the alpha in the "wol_alpha" uniform of the pass that draws its colour;
    /// -1 when the surface is drawn whole.
    /// </summary>
    /// <param name="field">The field the scene is drawn in.</param>
    /// <param name="actor">The actor the character is drawn in.</param>
    private static float AlphaOf(FieldScene field, string actor)
    {
        foreach (var child in field.Actors[actor].FindChildren("*", "MeshInstance3D", true, false))
        {
            var instance = (MeshInstance3D)child;
            if (instance.Mesh == null) continue;
            for (int surface = 0; surface < instance.Mesh.GetSurfaceCount(); surface++)
            {
                if (instance.GetSurfaceOverrideMaterial(surface) is not ShaderMaterial faded) continue;
                if (faded.NextPass is not ShaderMaterial shown) continue;
                return (float)shown.GetShaderParameter("wol_alpha").AsDouble();
            }
        }
        return -1f;
    }

    /// <summary>Writes a float field of an object the script holds, as the script writes it.</summary>
    /// <param name="value">The object the script holds.</param>
    /// <param name="name">The field's name.</param>
    /// <param name="number">The value the field takes.</param>
    private static void Set(ScriptObject value, string name, float number)
    {
        if (value.Class.Field(name) is not { Kind: 'F', Slot: var slot })
            throw new InvalidOperationException($"The class {value.Class.Name} has no float field {name}.");
        value.Floats[slot] = number;
    }

    /// <summary>Writes an int field of an object the script holds, as the script writes it.</summary>
    /// <param name="value">The object the script holds.</param>
    /// <param name="name">The field's name.</param>
    /// <param name="number">The value the field takes.</param>
    private static void Set(ScriptObject value, string name, int number)
    {
        if (value.Class.Field(name) is not { Kind: 'I', Slot: var slot })
            throw new InvalidOperationException($"The class {value.Class.Name} has no int field {name}.");
        value.Ints[slot] = number;
    }
}
