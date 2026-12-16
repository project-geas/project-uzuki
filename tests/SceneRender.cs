// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using Wol.Engine.Display;
using Wol.Games.Saga.Runtime;
using Wol.Engine.World;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Draws the opening's realtime scene: the map its place shows, the characters its script places in it and the camera
/// the script looks with, and writes the picture out. Arguments: <c>--install-root=</c> an installation,
/// <c>--out=PNG</c> and <c>--ticks=N</c> (how far the scene's clock is run, 30 ticks a second).
/// </summary>
public partial class SceneRender : Node
{
    public override async void _Ready()
    {
        string output = "";
        int ticks = 0;
        bool all = false;
        bool look = false;
        bool top = false;
        bool trace = false;
        bool bright = false;
        bool window = false;
        Vector3 offset = Vector3.Zero;
        Vector3? probe = null;
        float probeYaw = 0, probePitch = 0;
        string scaleActor = "";
        float scaleFactor = 1f;
        string scene = "";
        var shots = new List<int>();
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument.StartsWith("--scene=", StringComparison.Ordinal)) scene = argument["--scene=".Length..];
            if (argument.StartsWith("--ticks=", StringComparison.Ordinal)) ticks = int.Parse(argument["--ticks=".Length..]);
            if (argument.StartsWith("--probe=", StringComparison.Ordinal))
            {
                string[] parts = argument["--probe=".Length..].Split(',');
                probe = new Vector3(float.Parse(parts[0]), float.Parse(parts[1]), float.Parse(parts[2]));
                if (parts.Length > 3) probeYaw = float.Parse(parts[3]);
                if (parts.Length > 4) probePitch = float.Parse(parts[4]);
            }
            if (argument == "--all") all = true;
            if (argument == "--look") look = true;
            if (argument == "--top") top = true;
            if (argument == "--trace") trace = true;
            if (argument == "--bright") bright = true;
            if (argument == "--window") window = true;
            if (argument.StartsWith("--offset=", StringComparison.Ordinal))
            {
                string[] parts = argument["--offset=".Length..].Split(',');
                offset = new Vector3(float.Parse(parts[0]), float.Parse(parts[1]), float.Parse(parts[2]));
            }
            if (argument.StartsWith("--scale=", StringComparison.Ordinal))
            {
                string[] parts = argument["--scale=".Length..].Split(':');
                scaleActor = parts[0];
                scaleFactor = float.Parse(parts[1]);
            }
            // The ticks the scene is photographed at: each picture is taken at its own tick, so that a whole scene
            // can be compared with the retail's own shots in one run.
            if (argument.StartsWith("--shots=", StringComparison.Ordinal))
                foreach (string tick in argument["--shots=".Length..].Split(',')) shots.Add(int.Parse(tick));
        }
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            var stage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = "Scene" };
            AddChild(stage);
            // The scene to draw: the opening's own by default, any other scene of the installation by its stage name.
            string stageName = scene.Length > 0 ? scene : "SCE01001";
            var place = content.PlaceOfStage(stageName) ?? throw new InvalidOperationException($"The installation holds no place for {stageName}.");
            stage.Show(content, place);
            var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
            stage.Bind(natives);
            // The map changes the game makes for a scene (GameSession.SetSceneLocation): SCE01002 cuts to the ruins.
            natives["xeno/util/Runtime.setLocation(III)V"] = (_, call) => { if (call.Ints[2] == 0) stage.State.ChangeMap(content.Catalog.MapOfNumber(call.Ints[0])); };
            using var document = JsonDocument.Parse(scene.Length > 0 ? content.StageScript(scene) : content.OpeningScenes[1]);
            var script = new SceneScript(document.RootElement, natives);
            script.Start();
            // The scene's movie has played; the realtime part follows.
            if (script.Movie is { }) script.Finished();
            var field0 = stage.GetNode<Wol.Engine.World.FieldScene>("Scene");
            string last = "", lastMessage = "", lastCast = "";
            for (int i = 0; i < ticks; i++)
            {
                script.Advance();
                // The camera's smooth moves run on the script's own clock.
                stage.Advance(script.Tick);
                if (shots.Contains(i)) await Capture(ShotPath(output, i));
                if (!trace) continue;
                if (script.Message != lastMessage)
                {
                    lastMessage = script.Message;
                    GD.Print($"  tick {i}: message {lastMessage.Replace("\n", " / ")}");
                }
                var shot = field0.Camera.Position + " " + field0.Camera.RotationDegrees + " " + field0.Camera.Fov;
                var cast = string.Join(" | ", stage.Characters.Select(character => $"{character.Actor} {character.Position} {character.Rotation} filter {character.Filter} drawn {character.FilterParams.X}"));
                if (shot == last && cast == lastCast) continue;
                last = shot; lastCast = cast; GD.Print($"  tick {i}: {shot}");
                GD.Print($"    {cast}");
            }
            if (all) foreach (var character in new List<SceneStageState.Character>(stage.Characters)) stage.Show(character.Actor, true);
            if (offset != Vector3.Zero) foreach (var entry in field0.Actors) if (entry.Key != "0") entry.Value.Position += offset;
            // A character drawn at another size, to see how big the picture draws it.
            if (scaleActor.Length > 0)
            {
                stage.Resize(scaleActor, Vector3.One * scaleFactor);
                GD.Print($"  scaled {scaleActor} by {scaleFactor}");
            }
            if (window)
            {
                var layer = new CanvasLayer { Layer = 10 };
                var overlay = new GodotScreenOverlay { Name = "Subtitles" };
                layer.AddChild(overlay);
                var lines = MessageLayout.Layout(script.Message, content.SystemFont, MessageLayout.DefaultWidth, script.WindowLines);
                MessageLayout.Present(overlay, "system_font", content.SystemFontAtlas, content.SystemFont, lines, script.WindowX, script.WindowY);
                AddChild(layer);
                // The retail's window box under the letters, as the game draws it.
                stage.State.ShowWindowBox(script.Message, script.WindowX, script.WindowY);
            }
            GD.Print($"SCENE_RENDER: map={stage.Map} characters={stage.Characters.Count} level={stage.RenderLevel}");
            foreach (var character in stage.Characters) GD.Print($"  {character.Model} in {character.Actor} at {character.Position} turned {character.Rotation} sized {character.Scale} level {character.RenderLevel} {(character.Visible ? "shown" : "hidden")}");
            // The natives the scene calls that the stage does not carry out yet.
            foreach (var (native, count) in script.Unpresented) GD.Print($"  not presented: {native} x{count}");
            var field = stage.GetNode<Wol.Engine.World.FieldScene>("Scene");
            foreach (var mesh in field.ModelMeshes)
            {
                var box = mesh.GetAabb();
                GD.Print($"  model surfaces={mesh.GetSurfaceCount()} bounds={box.Position} size={box.Size}");
                if (mesh.GetSurfaceCount() > 1 && mesh.GetSurfaceCount() < 20)
                {
                    using var arrays = mesh.SurfaceGetArrays(0);
                    var bones = arrays[(int)Godot.Mesh.ArrayType.Bones].AsInt32Array();
                    var weights = arrays[(int)Godot.Mesh.ArrayType.Weights].AsFloat32Array();
                    GD.Print($"    surface 0: bones {bones.Length} weights {weights.Length} first bones {string.Join(",", bones.Take(8))} first weights {string.Join(",", weights.Take(8))}");
                    GD.Print($"    surface 0 format {(int)mesh.SurfaceGetFormat(0):x} bones flag {(int)Godot.Mesh.ArrayFormat.FormatBones:x} weights flag {(int)Godot.Mesh.ArrayFormat.FormatWeights:x}");
                }
            }
            foreach (var entry in field.Actors)
            {
                var node = entry.Value;
                GD.Print($"  actor {entry.Key} at {node.Position} scale={node.Scale} basis={node.Basis.Scale} visible={node.Visible} children={node.GetChildCount()} global={node.GlobalTransform.Origin}");
                foreach (var child in node.GetChildren())
                {
                    var view = child as MeshInstance3D;
                    GD.Print($"     child {child.Name} visible={((Node3D)child).Visible} mesh={(child as MeshInstance3D)?.Mesh?.GetSurfaceCount()} " +
                        $"bounds={(view == null ? "none" : view.GetAabb().Position.ToString() + " size " + view.GetAabb().Size.ToString())} " +
                        $"world={(view?.Mesh == null ? "none" : (node.GlobalTransform * view.Mesh.GetAabb().GetCenter()).ToString())} " +
                        $"skin={(view?.Skin == null ? "none" : view.Skin.GetBindCount().ToString())} skeleton={view?.Skeleton} " +
                        $"viewScale={(view == null ? "none" : view.Scale.ToString())} viewBasis={(view == null ? "none" : view.Basis.Scale.ToString())}");
                }
            }
            var camera = field.Camera;
            if (look) camera.LookAt(Vector3.Zero);
            if (top) { camera.Position = new Vector3(0, 30, 0.01f); camera.LookAt(Vector3.Zero); camera.Fov = 120; }
            // A check may light the scene with the sun of the check, to see what the scene's own light hides.
            if (bright) field.SetAmbientLight(Colors.White);
            // A probe stands the camera where the check asks it to, in the retail's own way of turning: its yaw counts
            // from +Z towards +X and its pitch is positive when the camera looks down.
            if (probe is { } spot)
            {
                camera.Position = spot;
                camera.RotationDegrees = new(-probePitch, 180f + probeYaw, 0);
                camera.Fov = 60;
            }
            GD.Print($"  camera at {camera.Position} turned {camera.RotationDegrees} with {camera.Fov} degrees");
            for (int frame = 0; frame < 6; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            }
            foreach (var entry in field.Actors)
            {
                var model = entry.Value.GetNodeOrNull<Godot.MeshInstance3D>("Model");
                if (entry.Key == "character0")
                {
                    var reference = model?.GetSkinReference();
                    GD.Print($"  RENDERER {RenderingServer.GetCurrentRenderingMethod()} version {Godot.Engine.GetVersionInfo()["string"]} " +
                        $"skeleton bones {(reference == null ? -1 : RenderingServer.SkeletonGetBoneCount(reference.GetSkeleton()))}");
                }
                var rig = entry.Value.GetNodeOrNull<Node3D>("Rig");
                if (stage.RigOf(entry.Key) is { } retail && retail.Head >= 0)
                    GD.Print($"  RIG {entry.Key}: head bone {retail.Head} at {retail.WorldPose(retail.Head).Origin} rest {retail.Rest(retail.Head).Origin} bones {retail.Bones}");
                if (entry.Key == "character0" && model?.GetNodeOrNull(model.Skeleton) is Godot.Skeleton3D firstBones)
                {
                    for (int index = 0; index < 3; index++)
                    {
                        GD.Print($"  BONE {index}: parent {firstBones.GetBoneParent(index)} rest {firstBones.GetBoneRest(index).Origin} " +
                            $"global rest {firstBones.GetBoneGlobalRest(index).Origin} global pose {firstBones.GetBoneGlobalPose(index).Origin}");
                        GD.Print($"    bind bone {model.Skin.GetBindBone(index)} pose {model.Skin.GetBindPose(index).Origin}");
                    }
                }
                if (model != null && rig != null && model.Skin != null)
                {
                    var baked = model.BakeMeshFromCurrentSkeletonPose();
                    if (baked == null)
                    {
                        var found = model.GetNodeOrNull(model.Skeleton);
                        GD.Print($"  BAKE {entry.Key}: the mesh could not be baked; skeleton path {model.Skeleton} finds {found?.Name ?? "nothing"} " +
                            $"of type {found?.GetType().Name ?? "-"}, reference {model.GetSkinReference() != null}, binds {model.Skin.GetBindCount()}");
                        continue;
                    }
                    // A model with no bones bakes into a mesh of no surfaces, and there is nothing to compare.
                    if (baked.GetSurfaceCount() == 0 || model.Mesh.GetSurfaceCount() == 0)
                    {
                        GD.Print($"  BAKE {entry.Key}: the mesh bakes into no surface; surfaces {baked.GetSurfaceCount()}, source {model.Mesh.GetSurfaceCount()}");
                        continue;
                    }
                    using var bakedArrays = baked.SurfaceGetArrays(0);
                    using var sourceArrays = model.Mesh.SurfaceGetArrays(0);
                    GD.Print($"    baked mesh centre {(entry.Value.GlobalTransform * baked.GetAabb().GetCenter())} bounds {baked.GetAabb().Position} size {baked.GetAabb().Size}");
                    var bakedVertices = bakedArrays[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
                    var sourceVertices = sourceArrays[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
                    float worst = 0;
                    for (int index = 0; index < Math.Min(bakedVertices.Length, sourceVertices.Length); index++)
                        worst = Math.Max(worst, bakedVertices[index].DistanceTo(sourceVertices[index]));
                    GD.Print($"  BAKE {entry.Key}: {bakedVertices.Length} baked vertices, worst move {worst:F5}");
                    var bones = bakedArrays[(int)Godot.Mesh.ArrayType.Bones].AsInt32Array();
                    GD.Print($"    baked bones first {string.Join(",", bones.Take(8))}");
                }
            }
            // The effects of the scene run on the clock of the screen, so the screen is drawn a few times before it is
            // taken, and the particles of the effects are in the picture with the rest of it.
            for (int frame = 0; frame < 30; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            }
            // The effects of the scene are read at the moment the picture is taken, so that the check sees the particles
            // the screen has drawn.
            foreach (var effect in stage.Effects)
                GD.Print($"  effect {effect.Id} shown={effect.Shown} particles={effect.Sim.Particles} " +
                    $"frames={effect.Sim.Frames} definition={effect.Sim.Definition?.Name ?? "none"} slots={effect.Sim.Definition?.Slots.Count ?? 0} " +
                    $"at {effect.Position} group={effect.GroupId} " +
                    $"turn {effect.Rotation} size {effect.Size} flags {effect.Flags}");
            var picture = await Capture(output);
            GD.Print($"SCENE_RENDER_OK: {picture.Width}x{picture.Height} lit_pixels={picture.Lit} file={output}");
            GetTree().Quit(picture.Lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("SCENE_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }

        /// <summary>
        /// Takes the picture of the screen as it is drawn and writes it out: the screen is drawn a few times first, so
        /// that the picture holds what the scene draws at that moment.
        /// </summary>
        async Task<(int Width, int Height, int Lit)> Capture(string path)
        {
            for (int frame = 0; frame < 3; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            }
            using var drawn = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int y = 0; y < drawn.GetHeight(); y++)
                    for (int x = 0; x < drawn.GetWidth(); x++)
                        drawn.SetPixel(x, y, drawn.GetPixel(x, y).LinearToSrgb());
            if (drawn.GetWidth() < 8 || drawn.GetHeight() < 8) throw new InvalidOperationException("The picture has no size.");
            int lit = 0;
            for (int y = 0; y < drawn.GetHeight(); y++)
                for (int x = 0; x < drawn.GetWidth(); x++)
                    if (drawn.GetPixel(x, y).R > 0.05f) lit++;
            drawn.SavePng(path);
            return (drawn.GetWidth(), drawn.GetHeight(), lit);
        }

        /// <summary>The picture of a tick of the scene, beside the picture the run writes out.</summary>
        static string ShotPath(string path, int tick)
        {
            string folder = Path.GetDirectoryName(path) ?? "";
            return Path.Combine(folder, Path.GetFileNameWithoutExtension(path) + "_t" + tick + ".png");
        }
    }
}
