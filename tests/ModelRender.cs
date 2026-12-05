// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Godot;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Draws the character the disc holds with the textures the retail game draws it with, and writes the picture out, so
/// the conversion can be looked at against the retail picture. Arguments: <c>--disc=ISO</c> and <c>--out=PNG</c>.
/// </summary>
public partial class ModelRender : Node
{
    public override async void _Ready()
    {
        string disc = "", output = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
        }
        try
        {
            if (disc.Length == 0 || output.Length == 0) throw new InvalidOperationException("pass --disc= and --out=");
            using var image = RetailDisc.Open(disc);
            var archive = new RetailArchive(image, 0);
            var normals = RetailModel.Normals(new RetailExecutable(image.ReadFile("SLUS_204.69")));
            var converted = RetailModel.Convert(ArxArchive.Extract(archive.Read("char/pc/kosmos.lex")), normals, apart: true);
            var groups = converted.Groups;
            var model = RetailModel.ToPortableModel(converted.Surfaces);
            var sheet = new RetailSheet(ArxArchive.Extract(archive.Read("char/pc/kosmos.xtx")), GodotInstallHost.Instance);
            var materials = new System.Collections.Generic.Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
            foreach (var group in groups)
                foreach (var part in group.Parts)
                    if (part.TextureName != "" && !materials.ContainsKey(part.TextureName))
                        materials[part.TextureName] = sheet.Picture(part.Texture);

            var field = new FieldScene { Name = "Field" };
            AddChild(field);
            var portable = new Wol.Engine.World.GodotPortableFieldPresentation(field);
            var scene = new Wol.Engine.World.PortableFieldDocument
            {
                Models = new[] { model },
                Objects = new[] { new Wol.Engine.World.PortableSceneObject("0", 0, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, System.Numerics.Vector3.One, true) },
            };
            if (!portable.LoadField(scene, materials)) throw new InvalidOperationException("The engine refused the converted character.");
            // The retail scene lights the field; this one only needs a light to see the character by.
            var light = new DirectionalLight3D { LightColor = Colors.White, LightEnergy = 1.4f, ShadowEnabled = false };
            light.RotationDegrees = new Vector3(-30, -125, 0);
            AddChild(light);
            field.SetAmbientLight(new Color(0.3f, 0.3f, 0.35f));
            field.Camera.Projection = Camera3D.ProjectionType.Perspective;
            field.Camera.Fov = 40;
            field.Camera.Near = 0.05f;
            field.Camera.Far = 100;
            field.Camera.Current = true;
            // The camera frames the model by its own bounds, so the picture holds the whole of it.
            var low = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var high = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            foreach (var group in groups)
                foreach (var part in group.Parts)
                    foreach (var vertex in part.Vertices)
                    {
                        low = new Vector3(MathF.Min(low.X, vertex.X), MathF.Min(low.Y, vertex.Y), MathF.Min(low.Z, vertex.Z));
                        high = new Vector3(MathF.Max(high.X, vertex.X), MathF.Max(high.Y, vertex.Y), MathF.Max(high.Z, vertex.Z));
                    }
            var centre = (low + high) / 2f;
            float radius = (high - low).Length() / 2f;
            field.Camera.Position = centre + new Vector3(0, 0, radius / MathF.Tan(field.Camera.Fov * MathF.PI / 360f) * 1.15f);
            field.Camera.LookAt(centre);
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
            for (int y = 0; y < drawn.GetHeight(); y++)
                for (int x = 0; x < drawn.GetWidth(); x++)
                    if (drawn.GetPixel(x, y).R > 0.05f) lit++;
            drawn.SavePng(output);
            GD.Print($"MODEL_RENDER_OK: {drawn.GetWidth()}x{drawn.GetHeight()} lit_pixels={lit} file={output}");
            GetTree().Quit(lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("MODEL_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
