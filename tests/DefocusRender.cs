// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.World;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Draws the opening's realtime scene with and without the screen's own effects, to see that the effects are drawn
/// over the picture. Arguments: <c>--install-root=</c> an installation and <c>--out=PNG</c>.
/// </summary>
public partial class DefocusRender : Node
{
    public override async void _Ready()
    {
        string output = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            var stage = new SceneStage { Presentations = static name => new FieldScene { Name = name }, Name = "Scene" };
            AddChild(stage);
            var place = content.PlaceOfStage("SCE01001") ?? throw new InvalidOperationException("The installation holds no place for SCE01001.");
            stage.Show(content, place);
            // The check measures the light of the picture the washes are drawn over, so the scene is run to the shot
            // where the camera looks at the lit part of it.
            var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
            stage.Bind(natives);
            using var document = JsonDocument.Parse(content.OpeningScenes[1]);
            var script = new SceneScript(document.RootElement, natives);
            script.Start();
            if (script.Movie is { }) script.Finished();
            for (int tick = 0; tick < 400; tick++) { script.Advance(); stage.Advance(script.Tick); }
            await Frames();

            var defocus = stage.Defocus ?? throw new InvalidOperationException("The scene holds no effects.");
            // The scene's own script asks for washes of its own; the picture is drawn without them first.
            defocus.Set(-1, 0, null);
            stage.Advance(script.Tick);
            await Frames();
            var before = GetViewport().GetTexture().GetImage();
            double plain = Brightness(before);

            // The script's own preset: two washes of grey over the picture.
            defocus.Quick(0, 1, 5000, 1);
            stage.Advance(script.Tick);
            GD.Print($"  the effects are active={defocus.Active}");
            await Frames();
            var washed = GetViewport().GetTexture().GetImage();
            double grey = Brightness(washed);

            GD.Print($"DEFOCUS_RENDER: the picture is {plain:F2} before the washes and {grey:F2} after them");
            if (plain < 0.05) throw new InvalidOperationException($"The picture is too dark to measure ({plain:F2}).");
            if (Math.Abs(plain - grey) < 0.005)
                throw new InvalidOperationException("The washes were not drawn over the picture.");
            // The retail's grey washes take a quarter of the picture's light with them.
            if (grey >= plain)
                throw new InvalidOperationException("The washes did not take any light from the picture.");
            // An HDR 2D canvas holds linear light (the washes are measured in it); the screen receives it sRGB-encoded,
            // so the picture is saved encoded.
            if (GetViewport().UseHdr2D)
                for (int y = 0; y < washed.GetHeight(); y++)
                    for (int x = 0; x < washed.GetWidth(); x++)
                        washed.SetPixel(x, y, washed.GetPixel(x, y).LinearToSrgb());
            washed.SavePng(output);
            GD.Print($"DEFOCUS_RENDER_OK: {washed.GetWidth()}x{washed.GetHeight()} file={output}");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("DEFOCUS_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>Waits for the picture to be drawn.</summary>
    private async System.Threading.Tasks.Task Frames()
    {
        for (int frame = 0; frame < 6; frame++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        }
    }

    /// <summary>The average light of a picture.</summary>
    private static double Brightness(Image image)
    {
        double sum = 0;
        int count = 0;
        for (int y = 0; y < image.GetHeight(); y += 4)
            for (int x = 0; x < image.GetWidth(); x += 4)
            {
                var colour = image.GetPixel(x, y);
                sum += colour.R + colour.G + colour.B;
                count += 3;
            }
        return count == 0 ? 0 : sum / count;
    }
}
