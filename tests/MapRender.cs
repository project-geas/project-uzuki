// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Draws a map the way the game draws it and writes the picture out, so the conversion can be looked at against the
/// retail picture. Arguments: <c>--disc=ISO</c>, <c>--out=PNG</c> and <c>--map=PATH</c> for the map to draw, which
/// is <c>map/MC_VOK23.lex</c> when it is not given. With <c>--place=N</c> the map is the one the place N shows, and
/// it is drawn as the installation holds it: the map is converted into the installation's own map file and its
/// pictures, and read back from them.
/// </summary>
public partial class MapRender : Node
{
    public override async void _Ready()
    {
        string disc = "", output = "", map = "map/MC_VOK23.lex", place = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument.StartsWith("--map=", StringComparison.Ordinal)) map = argument["--map=".Length..];
            if (argument.StartsWith("--place=", StringComparison.Ordinal)) place = argument["--place=".Length..];
        }
        string directory = "";
        try
        {
            if (disc.Length == 0 || output.Length == 0) throw new InvalidOperationException("pass --disc= and --out=");
            using var image = RetailDisc.Open(disc);
            var archive = new RetailArchive(image, 0);
            var normals = RetailModel.Normals(new RetailExecutable(image.ReadFile("SLUS_204.69")));
            var materials = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
            IReadOnlyList<RetailModel.Surface> surfaces;

            if (place.Length > 0)
            {
                // The map of a place, as the installation holds it: the map file and the pictures beside it.
                int id = int.Parse(place, System.Globalization.CultureInfo.InvariantCulture);
                var scene = RetailScene.Parse(id, archive.Read($"scene/{RetailScene.FileName(id)}"));
                if (scene.Map.Length == 0) throw new InvalidOperationException($"The place {id} shows no map.");
                directory = Path.Combine(Path.GetTempPath(), "saga-map-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
                RetailInstallation.ConvertMap(GodotInstallHost.Instance, archive, normals, scene.Map, directory, files);
                var held = RetailAsset.Read(File.OpenRead(Path.Combine(directory, files[$"map/{scene.Map}"])));
                surfaces = held.Surfaces;
                foreach (var surface in surfaces)
                    if (surface.TextureName.Length > 0 && !materials.ContainsKey(surface.TextureName))
                    {
                        materials[surface.TextureName] = Wol.Engine.Display.PixelArtScaler.DecodePng(File.ReadAllBytes(Path.Combine(directory, files[$"map/{scene.Map}/{surface.TextureName}"])));
                    }
                map = $"place {id} ({scene.Map})";
            }
            else
            {
                var converted = RetailModel.Convert(ArxArchive.Extract(archive.Read(map)), normals);
                surfaces = converted.Surfaces;
                var sheet = new RetailSheet(ArxArchive.Extract(archive.Read(map[..^4] + ".xtx")), GodotInstallHost.Instance);
                foreach (var group in converted.Groups)
                    foreach (var part in group.Parts)
                        if (part.TextureName != "" && !materials.ContainsKey(part.TextureName))
                            materials[part.TextureName] = sheet.Picture(part.Texture);
            }

            var field = new FieldScene { Name = "Field" };
            AddChild(field);
            var portable = new Wol.Engine.World.GodotPortableFieldPresentation(field);
            var doc = new Wol.Engine.World.PortableFieldDocument
            {
                Models = new[] { RetailModel.ToPortableModel(surfaces, culled: false, actor: false) },
                Objects = new[] { new Wol.Engine.World.PortableSceneObject("0", 0, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, System.Numerics.Vector3.One, true) },
            };
            if (!portable.LoadField(doc, materials)) throw new InvalidOperationException("The engine refused the converted map.");
            field.PrepareEnvironment();
            field.SetAmbientLight(new Color(0.3f, 0.3f, 0.35f));
            field.Camera.Projection = Camera3D.ProjectionType.Perspective;
            field.Camera.Fov = 60;
            field.Camera.Near = 0.05f;
            field.Camera.Far = 10000;
            field.Camera.Current = true;
            // The camera frames the map by its own bounds, so the picture holds the whole of it.
            var low = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var high = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            foreach (var surface in surfaces)
                foreach (var vertex in surface.Vertices)
                {
                    low = new Vector3(MathF.Min(low.X, vertex.X), MathF.Min(low.Y, vertex.Y), MathF.Min(low.Z, vertex.Z));
                    high = new Vector3(MathF.Max(high.X, vertex.X), MathF.Max(high.Y, vertex.Y), MathF.Max(high.Z, vertex.Z));
                }
            var centre = (low + high) / 2f;
            float radius = (high - low).Length() / 2f;
            field.Camera.Position = centre + new Vector3(0, radius * 0.4f, radius * 1.6f);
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
            int plain = 0;
            foreach (var surface in surfaces) if (surface.Unshaded) plain++;
            drawn.SavePng(output);
            GD.Print($"MAP_RENDER_OK: {drawn.GetWidth()}x{drawn.GetHeight()} lit_pixels={lit} brightest={brightest} surfaces={surfaces.Count} plain={plain} file={output} map={map}");
            GetTree().Quit(lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("MAP_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
        finally
        {
            // The installation the map was read back from is not kept.
            if (directory.Length > 0 && Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
