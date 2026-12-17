// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Wol.Engine.Display;
using Wol.Engine.World;
using Wol.Games.Saga2.Runtime;

namespace Wol.Games.Saga2.Tests;

/// <summary>
/// Draws a place of the episode 2 field the way the game draws it, from the installed content, and writes the picture
/// out: the map the place shows and the actors it holds, drawn with the engine's field scene. Arguments:
/// <c>--install-root=</c> an installation, <c>--disc1=</c> and <c>--disc2=</c> the player's disc images, <c>--out=PNG</c>
/// and <c>--place=N</c> for the place to draw, <c>--entrance=N</c> for the entrance it is entered by (1 when not given),
/// and <c>--frames=N</c> runs the place's own script on for N frames before the shot, so the picture can be taken at the
/// moment the longplay's is.
/// </summary>
public partial class PlaceRender : Node
{
    public override async void _Ready()
    {
        string output = "", place = "1010", entrance = "1", disc1 = "", disc2 = "";
        int frames = 0;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument.StartsWith("--place=", StringComparison.Ordinal)) place = argument["--place=".Length..];
            if (argument.StartsWith("--entrance=", StringComparison.Ordinal)) entrance = argument["--entrance=".Length..];
            if (argument.StartsWith("--disc1=", StringComparison.Ordinal)) disc1 = argument["--disc1=".Length..];
            if (argument.StartsWith("--disc2=", StringComparison.Ordinal)) disc2 = argument["--disc2=".Length..];
            if (argument.StartsWith("--frames=", StringComparison.Ordinal)) frames = int.Parse(argument["--frames=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        }
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            using var catalog = new RetailCatalog();
            if (!catalog.Load(Path.GetFullPath(Argument("--install-root=") ?? ".work/ep2/install"),
                    disc1.Length == 0 ? null : disc1, disc2.Length == 0 ? null : disc2))
                throw new InvalidOperationException("The installation did not load: " + catalog.Failure);
            int id = int.Parse(place, System.Globalization.CultureInfo.InvariantCulture);

            var field = new FieldScene { Name = "Field" };
            AddChild(field);
            var portable = new GodotPortableFieldPresentation(field);
            var effectsLayer = new CanvasLayer { Layer = 5, Name = "Effects" };
            AddChild(effectsLayer);
            effectsLayer.AddChild(new BackBufferCopy { CopyMode = BackBufferCopy.CopyModeEnum.Viewport });
            var overlay = new GodotScreenOverlay { Name = "Defocus" };
            effectsLayer.AddChild(overlay);

            var core = new FieldMapState();
            core.Show(catalog, id, int.Parse(entrance, System.Globalization.CultureInfo.InvariantCulture),
                portable, overlay, null, null, playAudio: false);
            var held = core.Place ?? throw new InvalidOperationException("The place was not shown.");

            // The camera looks at the player, or the first actor where the place holds none: the actors are a metre or
            // two tall in a map that is a hundred metres wide, so a view of the whole of the map would not show them
            // at all, and a distant actor would pull the shot away from the player.
            var low = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var high = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            var player = core.PlayerPosition;
            low = new Vector3(player.X - 1f, player.Y - 1f, player.Z - 1f);
            high = new Vector3(player.X + 1f, player.Y + 2f, player.Z + 1f);
            foreach (var actor in core.Actors)
            {
                if (actor.Gone) continue;
                low = new Vector3(MathF.Min(low.X, actor.Position.X), MathF.Min(low.Y, actor.Position.Y), MathF.Min(low.Z, actor.Position.Z));
                high = new Vector3(MathF.Max(high.X, actor.Position.X), MathF.Max(high.Y, actor.Position.Y), MathF.Max(high.Z, actor.Position.Z));
            }
            var centre = (low + high) / 2f;
            var eye = centre + new Vector3(0.5f, 3.2f, 0.3f);
            field.CameraScriptMode = true;
            field.CameraEye = eye;
            field.CameraTarget = centre;
            field.Camera.Position = eye;
            field.Camera.LookAt(centre);
            GD.Print($"PLACE_RENDER_FRAME: low={low} high={high} centre={centre}");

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
            GD.Print($"PLACE_RENDER_CAMERA: camera={field.Camera.Position} turned {field.Camera.RotationDegrees} fov {field.Camera.Fov}");
            GD.Print($"PLACE_RENDER_OK: {drawn.GetWidth()}x{drawn.GetHeight()} lit_pixels={lit} brightest={brightest} " +
                $"place={id} map={held.Map} actors={core.Actors.Count} player={core.PlayerPosition} file={output}");
            GetTree().Quit(lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("PLACE_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    private static string? Argument(string prefix)
    {
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith(prefix, StringComparison.Ordinal)) return argument[prefix.Length..];
        return null;
    }
}