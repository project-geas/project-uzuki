// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.World;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Draws a place of the field the way the game draws it, from the installed content, and writes the picture out: the
/// map the place shows and the actors it holds, drawn with the engine's field scene. Arguments: <c>--install-root=</c>
/// an installation, <c>--out=PNG</c> and <c>--place=N</c> for the place to draw, <c>--entrance=N</c> for the entrance it is
/// entered by (1 when not given), <c>--aim</c> to stand the player by the place's first crate with the shot, <c>--look=WORDS</c> to view the first object whose model's name holds them, and <c>--lid=N</c> to draw the place's first item box close up with its lid turned
/// as far as count N turns it. <c>--frames=N</c> runs the place's own script on for N frames before the shot, so the
/// picture can be taken at the moment the longplay's is.
/// </summary>
public partial class PlaceRender : Node
{
    public override async void _Ready()
    {
        string output = "", place = "210", camera = "check", entrance = "1", lid = "";
        bool aim = false;
        string look = "";
        int frames = 0;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument.StartsWith("--frames=", StringComparison.Ordinal)) frames = int.Parse(argument["--frames=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            if (argument.StartsWith("--place=", StringComparison.Ordinal)) place = argument["--place=".Length..];
            if (argument.StartsWith("--camera=", StringComparison.Ordinal)) camera = argument["--camera=".Length..];
            if (argument.StartsWith("--entrance=", StringComparison.Ordinal)) entrance = argument["--entrance=".Length..];
            if (argument.StartsWith("--lid=", StringComparison.Ordinal)) lid = argument["--lid=".Length..];
            if (argument == "--aim") aim = true;
            if (argument.StartsWith("--look=", StringComparison.Ordinal)) look = argument["--look=".Length..];
        }
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            int id = int.Parse(place, System.Globalization.CultureInfo.InvariantCulture);

            var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "Field" };
            AddChild(field);
            field.Show(content, id, int.Parse(entrance, System.Globalization.CultureInfo.InvariantCulture));
            var held = field.Place ?? throw new InvalidOperationException("The place was not shown.");

            // The camera looks at the player, or the first actor where the place holds none: the actors are a metre or
            // two tall in a map that is a hundred metres wide, so a view of the whole of the map would not show them at
            // all, and a distant actor would pull the shot away from the player.
            var low = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var high = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            var figures = new List<FieldMapState.Actor>();
            if (field.Player is { } player) figures.Add(player);
            else if (field.Actors.Count > 0) figures.Add(field.Actors[0]);
            foreach (var actor in figures)
            {
                low = new Vector3(MathF.Min(low.X, actor.Position.X), MathF.Min(low.Y, actor.Position.Y), MathF.Min(low.Z, actor.Position.Z));
                high = new Vector3(MathF.Max(high.X, actor.Position.X), MathF.Max(high.Y, actor.Position.Y), MathF.Max(high.Z, actor.Position.Z));
                foreach (var surface in content.Actor(actor.Model).Surfaces)
                    foreach (var vertex in surface.Vertices)
                    {
                        low = new Vector3(MathF.Min(low.X, actor.Position.X + vertex.X), MathF.Min(low.Y, actor.Position.Y + vertex.Y), MathF.Min(low.Z, actor.Position.Z + vertex.Z));
                        high = new Vector3(MathF.Max(high.X, actor.Position.X + vertex.X), MathF.Max(high.Y, actor.Position.Y + vertex.Y), MathF.Max(high.Z, actor.Position.Z + vertex.Z));
                    }
            }
            if (figures.Count > 0 && camera != "game")
            {
                var centre = (low + high) / 2f;
                float radius = MathF.Max((high - low).Length() / 2f, 1f);
                var eye = centre + new Vector3(0.5f, 3.2f, 0.3f);
                // The check frames the actors itself, so the engine's camera does not follow the player.
                field.Field.CameraScriptMode = true;
                field.Field.CameraEye = eye;
                field.Field.CameraTarget = centre;
                field.Field.Camera.Position = eye;
                field.Field.Camera.LookAt(centre);
                GD.Print($"PLACE_RENDER_FRAME: low={low} high={high} centre={centre} radius={radius}");
            }

            if (lid.Length > 0 && field.ItemBoxes.Count > 0)
            {
                var box = field.ItemBoxes[0];
                box.Count = int.Parse(lid, System.Globalization.CultureInfo.InvariantCulture);
                box.Step = 3;
                float yaw = Mathf.DegToRad(box.Turn.Y);
                var centre = new Vector3(box.Position.X, box.Position.Y + 0.4f, box.Position.Z);
                // From the box's front (away from its lid's hinge) and to one side, a little above it.
                var eye = centre + new Vector3(-1.4f * Mathf.Sin(yaw) + 0.8f * Mathf.Cos(yaw), 0.9f, -1.4f * Mathf.Cos(yaw) - 0.8f * Mathf.Sin(yaw));
                field.Field.CameraScriptMode = true;
                field.Field.CameraEye = eye;
                field.Field.CameraTarget = centre;
                field.Field.Camera.Position = eye;
                field.Field.Camera.LookAt(centre);
            }

            // The shot's cursor: the player, with the shot, a metre and a half from the place's first crate or trap.
            if (aim && field.BreakableActors.FirstOrDefault(other => other.GetArgument(0, 2) is 2 or 3 && !other.Gone) is { } crate)
            {
                field.State.ShootEnabled = true;
                field.State.ShootRange = 5f;
                field.Field.Actors[field.PlayerNode].Position = new Vector3(crate.Position.X + 1.5f, crate.Position.Y, crate.Position.Z);
                var centre = new Vector3(crate.Position.X + 0.75f, crate.Position.Y + 0.8f, crate.Position.Z);
                var eye = centre + new Vector3(0.5f, 3.2f, 0.3f);
                field.Field.CameraScriptMode = true;
                field.Field.CameraEye = eye;
                field.Field.CameraTarget = centre;
                field.Field.Camera.Position = eye;
                field.Field.Camera.LookAt(centre);
                for (int frame = 0; frame < 40; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                GD.Print($"PLACE_RENDER_AIM: {field.AimTarget?.Serial.ToString() ?? "nothing"}");
            }

            // An object of the place up close: the first whose model's name holds the given words, with the player beside it.
            if (look.Length > 0 && field.Actors.FirstOrDefault(other => other.Model.Contains(look, StringComparison.OrdinalIgnoreCase)) is { } seen)
            {
                field.Field.Actors[field.PlayerNode].Position = new Vector3(seen.Position.X + 1.2f, seen.Position.Y, seen.Position.Z);
                var centre = new Vector3(seen.Position.X + 0.5f, seen.Position.Y + 1f, seen.Position.Z);
                var eye = centre + new Vector3(0.6f, 0.8f, 3.6f);
                field.Field.CameraScriptMode = true;
                field.Field.CameraEye = eye;
                field.Field.CameraTarget = centre;
                field.Field.Camera.Position = eye;
                field.Field.Camera.LookAt(centre);
                for (int frame = 0; frame < 40; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                GD.Print($"PLACE_RENDER_LOOK: {seen.Model} at {seen.Position}");
            }

            // The place's own script runs on, so the shot can be taken at the moment the longplay's is.
            for (int frame = 0; frame < frames; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            for (int frame = 0; frame < 6; frame++)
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
            // The maps the retail lights with its own point lights are dark until those lights are converted, so the
            // picture is checked for any light at all.
            int lit = 0;
            float brightest = 0;
            for (int y = 0; y < drawn.GetHeight(); y++)
                for (int x = 0; x < drawn.GetWidth(); x++)
                {
                    float value = drawn.GetPixel(x, y).R;
                    if (value > brightest) brightest = value;
                    if (value > 0.01f) lit++;
                }
            drawn.SavePng(output);
            GD.Print($"PLACE_RENDER_CAMERA: camera={field.Field.Camera.Position} turned {field.Field.Camera.RotationDegrees} fov {field.Field.Camera.Fov} " +
                $"player_actor={(field.Field.Actors.TryGetValue("1", out var who) ? who.Position.ToString() : "none")}");
            GD.Print($"PLACE_RENDER_OK: {drawn.GetWidth()}x{drawn.GetHeight()} lit_pixels={lit} brightest={brightest} " +
                $"place={id} map={held.Map} actors={field.Actors.Count} player={field.Player?.Position} file={output}");
            GetTree().Quit(lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("PLACE_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
