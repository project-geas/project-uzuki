// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Godot;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Draws an effect of the retail with the pictures the installation holds of it, and writes the picture out, so that
/// the particles can be looked at. It also draws the same picture in the three blends of the engine's vocabulary over a
/// grey ground, so that the blends can be told apart, and checks the size a picture is drawn at. Arguments:
/// <c>--install-root=</c> an installation, <c>--out=PNG</c> and <c>--effect=N</c> the number of the effect.
/// </summary>
public partial class EffectRender : Node
{
    public override async void _Ready()
    {
        string output = "";
        int effect = 1515;
        int frames = 90;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument.StartsWith("--effect=", StringComparison.Ordinal)) effect = int.Parse(argument["--effect=".Length..]);
            if (argument.StartsWith("--frames=", StringComparison.Ordinal)) frames = int.Parse(argument["--frames=".Length..]);
        }
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            var definition = content.Effect(effect) ?? throw new InvalidOperationException($"The installation holds no effect {effect}.");

            // The scene owns the materials the pictures of the effect are drawn with.
            var field = new FieldScene { Name = "Scene" };
            AddChild(field);
            // The camera looks at the place the effect stands in.
            var camera = new Camera3D { Position = new Vector3(0, 0, 6), Fov = 40, Near = 0.05f, Far = 1000, Current = true };
            AddChild(camera);
            camera.LookAt(Vector3.Zero);
            var portable = new Wol.Engine.World.GodotPortableFieldPresentation(field);
            var sim = new EffectSimulation { Definition = definition, Shown = true };
            var billboards = new List<Wol.Engine.World.PortableBillboard>();

            // The three blends of the engine's vocabulary, drawn over a grey ground: the picture of the effect is put
            // above them, so the blends can be seen and measured in the same picture.
            var picture = Image.CreateEmpty(8, 8, false, Image.Format.Rgba8);
            picture.Fill(new Color(0.5f, 0.5f, 0.5f, 1f));
            var texture = ImageTexture.CreateFromImage(picture);
            var ground = new MeshInstance3D
            {
                Mesh = new QuadMesh
                {
                    Size = new Vector2(20, 20),
                    Material = new StandardMaterial3D
                    {
                        AlbedoColor = new Color(0.25f, 0.25f, 0.25f),
                        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                    },
                },
                Position = new Vector3(0, 0, -2),
            };
            field.AddChild(ground);
            var samples = new List<(string Blend, Vector2 At)>();
            var blends = new HashSet<Node>();
            int blend = 0;
            foreach (string name in new[] { "mix", "add", "subtract" })
            {
                var sprite = new Sprite3D
                {
                    Texture = texture,
                    PixelSize = 0.1f,
                    // Below the effect, whose smoke rises over the top of the picture.
                    Position = new Vector3((blend - 1) * 1.2f, -1.6f, 0),
                    MaterialOverride = field.PictureMaterial(texture, name),
                };
                field.AddChild(sprite);
                blends.Add(sprite);
                samples.Add((name, camera.UnprojectPosition(sprite.Position)));
                blend++;
            }

            for (int frame = 0; frame < frames; frame++)
            {
                sim.Step();
                sim.FillPortableBillboards(System.Numerics.Matrix4x4.Identity, billboards);
                portable.SetEffectBillboards("effect", billboards, content.LoadRasterImage);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            }
            using var drawn = GetViewport().GetTexture().GetImage();
            if (drawn.GetWidth() < 8 || drawn.GetHeight() < 8) throw new InvalidOperationException("The picture has no size.");
            int lit = 0;
            for (int y = 0; y < drawn.GetHeight(); y++)
                for (int x = 0; x < drawn.GetWidth(); x++)
                    if (drawn.GetPixel(x, y).A > 0.02f) lit++;

            // The particles of the effect are drawn with the material of the blend their line names, and at the size
            // their picture and the scale of their line name.
            var sprites = new List<Sprite3D>();
            var stack = new Stack<Node>();
            stack.Push(field);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                // The samples of the blends are the scene's own, not the effect's.
                if (cur is Sprite3D found && found.Visible && !blends.Contains(found)) sprites.Add(found);
                foreach (Node child in cur.GetChildren()) stack.Push(child);
            }
            if (sprites.Count == 0) throw new InvalidOperationException("The effect drew no picture.");
            var line = definition.Slots[0].Lines[0];
            var picture3 = definition.Pictures.Values.FirstOrDefault(p => p.Width > 0)
                ?? throw new InvalidOperationException("The effect holds no picture.");
            foreach (Sprite3D sprite in sprites)
            {
                if (sprite.MaterialOverride != field.PictureMaterial(sprite.Texture, line.Blend))
                    throw new InvalidOperationException("The picture of the effect is not drawn with the material of the blend of its line.");
                // The picture is a hundredth of a unit of the place for every pixel of it.
                if (Math.Abs(sprite.PixelSize - 0.01f) > 0.0001f)
                    throw new InvalidOperationException($"The picture of the effect should be drawn at a hundredth of a unit for every pixel, not {sprite.PixelSize}.");
                // The scale of the line is in sixty-fourths and scales the picture on each axis. The scale of a line
                // is a curve, so the picture is drawn at the scale of the line at the age of its particle.
                Vector3 basis = sprite.GlobalTransform.Basis.Scale;
                float smallest = float.MaxValue, largest = float.MinValue;
                foreach (var key in line.Scale.Keys)
                    for (int axis = 0; axis < 2; axis++)
                    {
                        smallest = Math.Min(smallest, key.Value[axis] / 64f);
                        largest = Math.Max(largest, key.Value[axis] / 64f);
                    }
                if (basis.X < smallest - 0.001f || basis.X > largest + 0.001f || basis.Y < smallest - 0.001f || basis.Y > largest + 0.001f)
                    throw new InvalidOperationException($"The picture of the effect should be scaled between {smallest} and {largest}, not {basis.X} by {basis.Y}.");
                // The picture is as wide as the picture it wears.
                float width = sprite.Texture.GetWidth() * sprite.PixelSize * basis.X;
                if (Math.Abs(width - picture3.Size.X * basis.X) > 0.01f)
                    throw new InvalidOperationException($"The picture of the effect should be {picture3.Size.X * basis.X} units wide, not {width}.");
            }

            // An HDR 2D canvas holds linear light (the pictures are measured in it); the screen receives it sRGB-encoded,
            // so the picture is saved encoded.
            using (var shown = (Image)drawn.Duplicate())
            {
                if (GetViewport().UseHdr2D)
                    for (int y = 0; y < shown.GetHeight(); y++)
                        for (int x = 0; x < shown.GetWidth(); x++)
                            shown.SetPixel(x, y, shown.GetPixel(x, y).LinearToSrgb());
                shown.SavePng(output);
            }

            // The blends of the engine's vocabulary are told apart: the additive picture is brighter than the plain
            // one over the grey ground, and the subtractive one is darker.
            float plain = Brightness(drawn, samples[0].At);
            float additive = Brightness(drawn, samples[1].At);
            float subtractive = Brightness(drawn, samples[2].At);
            if (additive <= plain)
                throw new InvalidOperationException($"The additive picture should be brighter than the plain one, not {additive} against {plain} (the pictures are at {samples[0].At}, {samples[1].At} and {samples[2].At} of {drawn.GetWidth()} by {drawn.GetHeight()}).");
            if (subtractive >= plain)
                throw new InvalidOperationException($"The subtractive picture should be darker than the plain one, not {subtractive} against {plain}.");

            GD.Print($"EFFECT_RENDER_OK: {drawn.GetWidth()}x{drawn.GetHeight()} lit_pixels={lit} particles={sprites.Count} "
                + $"blends={plain:0.000}/{additive:0.000}/{subtractive:0.000} file={output}");
            GetTree().Quit(lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("EFFECT_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>The brightness of the picture around a place, as the eye reads it.</summary>
    /// <param name="drawn">The picture that was drawn.</param>
    /// <param name="at">The place to look at.</param>
    private static float Brightness(Image drawn, Vector2 at)
    {
        float sum = 0f;
        int count = 0;
        for (int y = (int)at.Y - 4; y <= (int)at.Y + 4; y++)
            for (int x = (int)at.X - 4; x <= (int)at.X + 4; x++)
            {
                if (x < 0 || y < 0 || x >= drawn.GetWidth() || y >= drawn.GetHeight()) continue;
                Color pixel = drawn.GetPixel(x, y);
                sum += (pixel.R + pixel.G + pixel.B) / 3f * pixel.A;
                count++;
            }
        return count == 0 ? 0f : sum / count;
    }
}
