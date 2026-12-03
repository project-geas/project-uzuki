// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Text;
using Godot;
using GDictionary = Godot.Collections.Dictionary;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the retail models: the ARX container the disc wraps them in is extracted exactly as the retail executable
/// does, and the model and texture containers it holds have the shape the game reads. The character model is then
/// converted to the engine's model format and loaded through the engine's field scene. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class ModelContracts : Node
{
    public override void _Ready()
    {
        string disc = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
        try
        {
            if (disc.Length == 0) throw new InvalidOperationException("pass --disc=");
            using var image = RetailDisc.Open(disc);
            var archive = new RetailArchive(image, 0);
            var normals = RetailModel.Normals(new RetailExecutable(image.ReadFile("SLUS_204.69")));

            byte[] model = ArxArchive.Extract(archive.Read("char/pc/kosmos.lex"));
            if (model.Length != 421_680) throw new InvalidOperationException($"The character model should hold 421680 bytes, not {model.Length}.");
            if (model[0] != 'l' || model[1] != 'e' || model[2] != 'x' || model[3] != 0) throw new InvalidOperationException("The character model is not a 'lex' container.");
            // The container's own header: the group's count, then the table of the groups themselves.
            int groups = Word(model, 0x44);
            if (groups != 37) throw new InvalidOperationException($"The character model should hold 37 groups, not {groups}.");
            for (int group = 0; group < groups; group++)
            {
                int offset = Word(model, 0xb0 + group * 4);
                if (offset <= 0 || offset + 0x180 > model.Length) throw new InvalidOperationException($"Group {group} is outside the model.");
            }
            // The first group is the head: its bone, the texture it wears and the shader it is drawn with.
            int head = Word(model, 0xb0);
            if (Text(model, head) != "kosmos_kubi") throw new InvalidOperationException($"The first group should be the head, not {Text(model, head)}.");
            if (Text(model, head + 0x150) != "kosmos_face") throw new InvalidOperationException($"The head should wear kosmos_face, not {Text(model, head + 0x150)}.");
            if (Text(model, head + 0x170) != "phong2") throw new InvalidOperationException($"The head should be drawn with phong2, not {Text(model, head + 0x170)}.");

            byte[] texture = ArxArchive.Extract(archive.Read("char/pc/kosmos.xtx"));
            if (texture.Length != 262_224) throw new InvalidOperationException($"The character's texture should hold 262224 bytes, not {texture.Length}.");
            if (texture[0] != 'X' || texture[1] != 'T' || texture[2] != 'X' || texture[3] != 0) throw new InvalidOperationException("The texture is not an 'XTX' container.");
            if (Word(texture, 4) != texture.Length) throw new InvalidOperationException("The texture's size does not match the file.");

            // The retail's normal table: the 114 normals a map block's per-vertex indices name, straight down first
            // and straight up last.
            if (normals.Length != 114) throw new InvalidOperationException($"The retail's normal table should hold 114 normals, not {normals.Length}.");
            foreach (var normal in normals)
                if (Math.Abs(normal.Length() - 1f) > 0.001f) throw new InvalidOperationException("A normal of the retail's table is not a unit vector.");
            if (System.Numerics.Vector3.Distance(normals[0], new System.Numerics.Vector3(0, -1, 0)) > 0.001f) throw new InvalidOperationException($"The retail's first normal should be straight down, not {normals[0]}.");
            if (System.Numerics.Vector3.Distance(normals[113], new System.Numerics.Vector3(0, 1, 0)) > 0.001f) throw new InvalidOperationException($"The retail's last normal should be straight up, not {normals[113]}.");

            // The model itself: the head's triangles, the colours and the texture coordinates the retail file holds.
            var convertedModel = RetailModel.Convert(model, normals, apart: true);
            var converted = convertedModel.Groups;
            var document = RetailModel.ToPortableModel(convertedModel.Surfaces);
            if (converted.Count != 37) throw new InvalidOperationException($"The converted model should hold 37 groups, not {converted.Count}.");
            // The surfaces the model is drawn in keep the groups apart: the retail shows and hides a group of its own,
            // and a script names the group it wants hidden. The surfaces follow the groups in order.
            var surfaces = convertedModel.Surfaces;
            if (surfaces.Count < converted.Count) throw new InvalidOperationException("The converted model should hold at least one surface for each of its groups.");
            int previous = -1;
            foreach (var surface in surfaces)
            {
                if (surface.Group < previous) throw new InvalidOperationException("The surfaces of the converted model do not follow its groups.");
                if (surface.Group < 0 || surface.Group >= converted.Count) throw new InvalidOperationException($"A surface names the group {surface.Group}, which the model does not hold.");
                previous = surface.Group;
            }
            var first = converted[0];
            if (first.Name != "kosmos_kubi" || first.TextureName != "kosmos_face" || first.Shader != "phong2")
                throw new InvalidOperationException($"The head should be kosmos_kubi in kosmos_face, not {first.Name} in {first.TextureName}.");
            // The head's chunks are strips of 26, 6, 11, 7, 7, 4, 4, 10, 6, 3, 5, 3, 4, 3 and 3 vertices.
            var headPart = first.Parts[0];
            int headTriangles = headPart.Vertices.Count / 3;
            if (headTriangles != 72) throw new InvalidOperationException($"The head should hold 72 triangles, not {headTriangles}.");
            if (headPart.Vertices.Count != headPart.Uv.Count || headPart.Vertices.Count != headPart.Colors.Count)
                throw new InvalidOperationException("The head's vertices, texture coordinates and colours do not match.");
            // The head's first vertex sits at the model's own height, and its texture coordinate is the file's.
            if (Math.Abs(headPart.Vertices[0].Y - 1.4810f) > 0.001f) throw new InvalidOperationException($"The head's first vertex should be at 1.481, not {headPart.Vertices[0].Y}.");
            if (Math.Abs(headPart.Uv[0].X - 0.8920f) > 0.001f || Math.Abs(headPart.Uv[0].Y - 0.7650f) > 0.001f)
                throw new InvalidOperationException($"The head's first texture coordinate should be 0.8920, 0.7650, not {headPart.Uv[0]}.");
            // The retail colours run 0 to 128, and 128 is white.
            foreach (var color in headPart.Colors)
                if (color.R > 1.001f || color.A > 1.001f) throw new InvalidOperationException("A colour of the head is outside 0 to 1.");

            // The winding of the triangles follows the retail normals: a triangle's own face points the same way as the
            // normals of its own corners, and no triangle is collapsed. A strip expanded with a repeated corner collapses
            // every other triangle, and one expanded the other way round turns them away from their own corners.
            foreach (var group in converted)
                foreach (var part in group.Parts)
                {
                    if (part.Normals.Count != part.Vertices.Count) throw new InvalidOperationException($"The normals of {group.Name} do not match its vertices.");
                    for (int triangle = 0; triangle < part.Vertices.Count / 3; triangle++)
                    {
                        int corner = triangle * 3;
                        var triangleFace = System.Numerics.Vector3.Cross(part.Vertices[corner + 1] - part.Vertices[corner], part.Vertices[corner + 2] - part.Vertices[corner]);
                        if (triangleFace.LengthSquared() == 0) throw new InvalidOperationException($"A triangle of {group.Name} is collapsed.");
                        triangleFace = System.Numerics.Vector3.Normalize(triangleFace);
                        bool follows = false;
                        for (int i = 0; i < 3; i++) if (System.Numerics.Vector3.Dot(triangleFace, part.Normals[corner + i]) > 0) follows = true;
                        // A few of the retail's own slivers carry normals that do not follow their face; a triangle that
                        // follows none of its corners' normals is a winding that is wrong.
                        if (!follows) throw new InvalidOperationException($"A triangle of {group.Name} does not follow the normals of its own corners.");
                    }
                }

            // The head's texture registers: the sheet is read as 8-bit texels of a 1024 x 256 buffer, and the head takes
            // a 128 x 128 window of it, u 768 to 895 and v 128 to 255, coloured by the palette at block 992.
            var registers = first.Texture;
            if (registers.Format != 19 || registers.BufferWidth != 16 || registers.Width != 1024 || registers.Height != 256)
                throw new InvalidOperationException($"The head should read a 1024 x 256 sheet of 8-bit texels, not {registers.Format} in {registers.BufferWidth}x{registers.Width}x{registers.Height}.");
            if (registers.Palette != 992 || registers.WindowX != 768 || registers.WindowY != 128 || registers.WindowWidth != 128 || registers.WindowHeight != 128)
                throw new InvalidOperationException($"The head should take the window at 768, 128 through the palette at 992, not {registers.WindowX}, {registers.WindowY} through {registers.Palette}.");
            foreach (var group in converted)
                foreach (var part in group.Parts)
                    // A window that is a mask repeats its picture across the triangle, whose coordinates run as far as
                    // the retail's do; a plain window holds them.
                    foreach (var coordinate in part.Uv)
                        if ((part.Texture.MaskU == 0 && (coordinate.X < 0 || coordinate.X > 1)) || (part.Texture.MaskV == 0 && (coordinate.Y < 0 || coordinate.Y > 1)))
                            throw new InvalidOperationException($"A texture coordinate of {group.Name} lies outside its window.");

            // The sheet the character wears: the face the head draws is a 128 x 128 square of skin colours.
            var sheet = new RetailSheet(texture, GodotInstallHost.Instance);
            var face = sheet.Picture(registers);
            if (face.Width != 128 || face.Height != 128) throw new InvalidOperationException("The face should be 128 by 128.");
            var skin = face.Pixel(64, 64);
            if (skin.Red < 153 || skin.Red <= skin.Blue || skin.Alpha < 252)
                throw new InvalidOperationException($"The face should be skin coloured, not {skin}.");
            // The face is a picture, not a flat colour: the palette gives its texels many colours.
            var colours = new System.Collections.Generic.HashSet<uint>();
            for (int y = 0; y < 128; y++)
                for (int x = 0; x < 128; x++)
                {
                    var pixel = face.Pixel(x, y);
                    colours.Add((uint)pixel.Red << 16 | (uint)pixel.Green << 8 | pixel.Blue);
                }
            if (colours.Count < 32) throw new InvalidOperationException($"The face should hold many colours, not {colours.Count}.");
            // Every texture of the character is a window of the one sheet, and each has its own palette.
            var windows = new System.Collections.Generic.Dictionary<string, (int Width, int Height, int Palette)>();
            foreach (var group in converted)
                foreach (var part in group.Parts)
                {
                    if (part.TextureName == "") continue;
                    if (windows.TryGetValue(part.TextureName, out var known))
                    {
                        if (known.Width != part.Texture.WindowWidth || known.Height != part.Texture.WindowHeight || known.Palette != part.Texture.Palette)
                            throw new InvalidOperationException($"The texture {part.TextureName} is drawn with more than one window.");
                        continue;
                    }
                    var picture = sheet.Picture(part.Texture);
                    if (picture.Width != part.Texture.WindowWidth || picture.Height != part.Texture.WindowHeight)
                        throw new InvalidOperationException($"The texture {part.TextureName} is not the window the part draws.");
                    windows[part.TextureName] = (picture.Width, picture.Height, part.Texture.Palette);
                }
            // The character wears 14 textures, and the material batches of its blocks draw a picture of their own with
            // one of them: the model holds 47 parts, one for each run of strips a block is drawn in.
            var worn = new System.Collections.Generic.HashSet<string>();
            foreach (var group in converted) worn.Add(group.TextureName);
            if (worn.Count != 14) throw new InvalidOperationException($"The character should wear 14 textures, not {worn.Count}.");
            if (windows.Count != 15) throw new InvalidOperationException($"The character should draw 15 pictures, not {windows.Count}.");
            int parts = 0;
            foreach (var group in converted) parts += group.Parts.Count;
            if (parts != 47) throw new InvalidOperationException($"The character should hold 47 parts, not {parts}.");

            // The engine takes the converted model as it is: a field with the character in it.
            var field = new FieldScene { Name = "Field" };
            AddChild(field);
            var portable = new Wol.Engine.World.GodotPortableFieldPresentation(field);
            var scene = new Wol.Engine.World.PortableFieldDocument
            {
                Models = new[] { document },
                Objects = new[] { new Wol.Engine.World.PortableSceneObject("0", 0, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, System.Numerics.Vector3.One, true) },
            };
            var materials = new System.Collections.Generic.Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
            foreach (var group in converted)
                foreach (var part in group.Parts)
                    if (part.TextureName != "" && !materials.ContainsKey(part.TextureName))
                        materials[part.TextureName] = sheet.Picture(part.Texture);
            if (!portable.LoadField(scene, materials)) throw new InvalidOperationException("The engine refused the converted character.");
            if (field.ModelMeshes.Count != 1) throw new InvalidOperationException($"The engine should hold one model, not {field.ModelMeshes.Count}.");
            var mesh = field.ModelMeshes[0];
            // Every group of the retail's model is drawn in its own surfaces, and the parts of a group that draw the
            // same picture are drawn as one surface: a mesh holds a limited number of surfaces, and the retail draws
            // a whole run of strips with one texture.
            if (mesh.GetSurfaceCount() != surfaces.Count) throw new InvalidOperationException($"The engine's mesh should hold {surfaces.Count} surfaces, not {mesh.GetSurfaceCount()}.");
            int engineTriangles = 0;
            for (int surface = 0; surface < mesh.GetSurfaceCount(); surface++) engineTriangles += (int)mesh.SurfaceGetArrayLen(surface) / 3;
            // The model's own 3290 triangles, and the pieces of those its repeating pictures are cut into.
            int convertedTriangles = 0;
            foreach (var part in surfaces) convertedTriangles += part.Vertices.Count / 3;
            if (convertedTriangles < 3290 || engineTriangles != convertedTriangles)
                throw new InvalidOperationException($"The engine's mesh should hold the model's {convertedTriangles} triangles (3290 and their cut pieces), not {engineTriangles}.");
            // The engine lights the character by the retail normals, not by the faces' own.
            var engineNormals = mesh.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Normal].AsVector3Array();
            if (engineNormals.Length < headPart.Normals.Count) throw new InvalidOperationException($"The engine's mesh should hold at least {headPart.Normals.Count} normals, not {engineNormals.Length}.");
            for (int vertex = 0; vertex < headPart.Normals.Count; vertex++)
            {
                // ToPortableModel swaps corners 1 and 2 of each triangle to convert PS2 CCW strips to Godot CW front faces.
                int mapped = (vertex % 3) switch { 1 => vertex + 1, 2 => vertex - 1, _ => vertex };
                // The retail normal's length carries the material's diffuse share (the vertex light's); the mesh keeps its direction.
                if (engineNormals[mapped].DistanceTo(new Vector3(headPart.Normals[vertex].X, headPart.Normals[vertex].Y, headPart.Normals[vertex].Z).Normalized()) > 0.001f)
                    throw new InvalidOperationException($"The engine's normal {vertex} is not the retail's.");
            }

            GD.Print("MODEL_CONTRACTS_OK: the ARX container extracts exactly; the character model holds 37 groups and its texture is an XTX container");
            GD.Print("MODEL_CONTRACTS_OK: the character model converts to the engine's format and the engine loads it");
            GD.Print("MODEL_CONTRACTS_OK: the character's sheet reads as 8-bit texels through the palette the model names");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("MODEL_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>A group's name: the string at the group's own offset, ending at the first zero byte.</summary>
    private static string Text(byte[] data, int offset)
    {
        int end = offset;
        while (end < data.Length && data[end] != 0) end++;
        return Encoding.ASCII.GetString(data, offset, end - offset);
    }

    /// <summary>A little-endian word.</summary>
    private static int Word(byte[] data, int offset) =>
        data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24;
}
