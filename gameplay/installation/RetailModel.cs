// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.Install.PS2;
using Wol.Engine.World;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A model file (<c>char\pc\NAME.lex</c> or <c>map\MC_NAME.lex</c>): the groups it is built from, each a run of
/// triangle strips with the positions, texture coordinates and colours of its vertices.
/// </summary>
/// <remarks>
/// The file starts with <c>lex\0</c>, the model's name at 0x10 and the artist's name at 0x30. The group's count is
/// at 0x44 and the table of the groups themselves at 0xb0; each group is a 0x190 byte structure whose payload sits
/// at the offset it holds at +0x24, whose material flags are at +0xc0, whose texture registers are at +0x120 and
/// whose texture and shader names are at +0x150 and +0x170.
/// <para>
/// A group's payload is a run of vector unit packets. Each packet starts with the word 0x01000101, holds the UNPACK
/// commands that fill the vector unit's memory and ends with the word 0x17000000. An UNPACK command's header is the
/// address the records go to, the marker 0x80, the number of records and their format, and the records follow it.
/// </para>
/// <para>
/// A packet of vertices starts with a header record (0x8000 | the vertex count, the count divided by four plus one,
/// and two words saying what the packet is), and the vertices follow it. The material's flags say which of two
/// layouts the packet uses. The float layout, which the characters use, holds the positions (x, y, z, u) at the
/// addresses 1 to V, the normals (nx, ny, nz, v) at V + 1 to 2V and the colours (r, g, b, a) as 0 to 128 at 2V + 1 to
/// 3V, all as records of four floats. The map layout, which the maps use, holds the same positions but its texture
/// coordinate v comes as a record of one float at V + 1 and its colours as a record of four bytes at 2V + 1, and it
/// may carry an index into the retail's normal table at V + 1 as a record of one byte. A packet whose header says
/// 0x4000 is a material: it carries the texture registers, not geometry.
/// </para>
/// <para>
/// The vertices of a packet are a triangle strip: the triangle i is the vertices i, i + 1 and i + 2, with every other
/// triangle's winding turned, which is the winding the retail normals follow.
/// </para>
/// </remarks>
public static class RetailModel
{
    /// <summary>The file's magic, 'lex\0' as a little-endian word.</summary>
    public const uint Magic = 0x0078656c;

    /// <summary>Where the group's count is, and where the table of the groups themselves is.</summary>
    private const int GroupCount = 0x44, GroupTable = 0xb0;

    /// <summary>Where the model holds the number of skin joints, and the offset of its table of bind poses.</summary>
    private const int SampleCount = 0x48, MatrixBinding = 0x5c;

    /// <summary>Where the model holds the number of its parts, whose own matrices its table of skin joints follows.</summary>
    private const int PartCount = 0x40;

    /// <summary>Where the model holds the offset of its parts' own matrices, which place each part in the model.</summary>
    private const int PartMatrices = 0x50;

    /// <summary>Where the group's own table of matrix indices is, and how many entries it holds.</summary>
    private const int MatrixIndices = 0x30, MatrixIndexCount = 32;

    /// <summary>
    /// The number of surfaces a mesh holds, as the renderer counts them. A model that needs more surfaces than this is
    /// drawn in fewer by <see cref="Packed"/>, for the renderer drops a surface past its own count without a word.
    /// </summary>
    public const int MaxMeshSurfaces = 256;

    /// <summary>Portable RGBA vertex colour carrying the retail PS2 GS overbright range (<c>0..255/128</c>).</summary>
    public readonly record struct SurfaceColor(float R, float G, float B, float A);

    /// <summary>
    /// The group a surface names when it draws no group of the retail's own: a map's surface, which draws many groups
    /// at once, as the retail draws a map.
    /// </summary>
    public const int NoGroup = -1;

    /// <summary>The group's own structure: its payload's offset and size, its flags, its material opacity, its texture and shader names.</summary>
    private const int PayloadOffset = 0x24, PayloadSize = 0x28, GroupPart = 0x2c, MaterialFlags = 0xc0, MaterialAlpha = 0xc4, MaterialDiffuse = 0xd0, MaterialDiffuseScale = 0x100, TextureName = 0x150, ShaderName = 0x170;

    /// <summary>The material flags that draw a group's edge soft, and that make it turn solid at 0x7f.</summary>
    private const int SoftEdgeFlag = 0x4, SolidSoftEdgeFlag = 0x10;

    /// <summary>
    /// The material flag that keeps a group undrawn. Only the three pairs of glasses on the disc carry it
    /// (shion_megane in char/pc/shion_face.lex and char/dummy_face.lex, shion_h_zmegane in char/pc/shion_h_face.lex),
    /// and the retail draws none of them: Shion's face in the U.M.N.'s talk wears no glasses (the longplay's 3497 s),
    /// and the protagonist's thin rims are painted into his own face sheet, not geometry (the longplay's 125 s).
    /// </summary>
    private const int UndrawnFlag = 0x40000;

    /// <summary>
    /// The name the retail gives a pair of glasses' frame. Three groups on the disc carry it (shion_frame in
    /// char/pc/shion_face.lex and char/dummy_face.lex, shion_ch_frame in char/pc/shion_ch_face.lex), and the retail
    /// draws none of them: a frame lies on the skin it sits on, two thousandths of a unit in front of it, which the
    /// retail's depth buffer leaves drawn over, while Shion's face in the U.M.N.'s talk wears no glasses at all (the
    /// longplay's 3497 s).
    /// </summary>
    private const string FrameName = "frame";

    /// <summary>The material flag that blends a group by its vertices' alpha.</summary>
    private const int BlendFlag = 0x2;

    /// <summary>The material flag that gives a group a specular colour, and where the colour is.</summary>
    private const int SpecularFlag = 0x8, MaterialSpecular = 0xf0;

    /// <summary>Where a model holds its sphere: centre x, y, z and radius, four floats.</summary>
    private const int ModelBounds = 0x90;

    /// <summary>
    /// Where the material holds how many more times its lit program squares each light's L·R (VU1 1008.x, the loop at
    /// 0x1dd0): the specular falls off as max(0, L·R) to the power 2^(count + 1).
    /// </summary>
    private const int MaterialSpecularSquarings = 0xcc, MaxSpecularSquarings = 8;

    /// <summary>
    /// The material flag that draws a group a second time with a reflection (nmlPacketAddReflectParam): the texture
    /// registers and clamp of the picture it reflects, and the strength it is added with (times 128, the vertex colour
    /// of that pass).
    /// </summary>
    private const int ReflectionFlag = 0x1000, ReflectionTexture = 0x138, ReflectionClamp = 0x148, ReflectionStrength = 0xfc;

    /// <summary>
    /// How much stronger the reflection is drawn than its material's strength, where the picture it reflects is not the
    /// material's own. The pass's blend and strength are decoded (ALPHA_1 0x68, vertex colour +0xfc × 128), yet the
    /// longplay's iris stands about 40 brighter than the decoded pass gives (SCE01002 at 1006.6 s: iris region 120,155,154
    /// against 81,137,131); the lights or the picture behind that are not decoded, so the strength is fitted to the
    /// longplay: 2.5 gives 108,163,157 there. A pass that draws the reflected picture itself, over a picture it reads
    /// whole, needs no fit: the U.M.N.'s cube's own backdrop takes the material's share as it is (0.35).
    /// </summary>
    public const float ReflectionFit = 2.5f;

    /// <summary>The word a packet starts with, and the word it ends with.</summary>
    private const uint PacketStart = 0x01000101, PacketEnd = 0x17000000;

    /// <summary>The VIF commands that are not UNPACKs: the padding NOP and the mask that sets the transfer mask.</summary>
    private const uint NopCommand = 0x00, MaskCommand = 0x20;

    /// <summary>The bit every UNPACK record format has, which tells an UNPACK command from a VIF command.</summary>
    private const byte FormatBit = 0x40;

    /// <summary>The mask the map's blocks write their normal indices under: it keeps the texture coordinate's lane.</summary>
    private const uint NormalIndexMask = 0xc0c0c0c0;

    /// <summary>The marker of an UNPACK command, and the marker that says its byte records are unsigned.</summary>
    private const byte UnpackMarker = 0x80, UnsignedMarker = 0x40;

    /// <summary>
    /// The formats the records of an UNPACK command take: four vectors of four floats, one value of four bytes, four
    /// bytes of colour, one byte of a normal index, three floats of face normal and the quadword a material batch
    /// patches the vector unit's memory with.
    /// </summary>
    private const byte VectorFormat = 0x6c, ScalarFormat = 0x60, ColourFormat = 0x6e, IndexFormat = 0x72, FaceFormat = 0x68, PatchFormat = 0x7c;

    /// <summary>The header of a material packet, and the word a packet of vertices carries where a material says 0x4000.</summary>
    private const int MaterialHeader = 0x4000;

    /// <summary>
    /// The bone number the retail counts the per-vertex bone indices from: an index names the block's own list of
    /// bones, counted in fours.
    /// </summary>
    private const int BoneIndex = 736;

    /// <summary>The number of bones a vertex may be bound to.</summary>
    public const int BoneLanes = 4;

    /// <summary>
    /// The block the texture area starts at. The block headers hold their texture registers relative to it, and the
    /// material batches hold the same registers with it added.
    /// </summary>
    private const int TextureAreaBase = 0x3800;

    /// <summary>The material flag that says a block uses the map's layout, and the one that says it uses the float layout.</summary>
    private const int MapLayout = 0x10, FloatLayout = 0x80;

    /// <summary>The material flag that says a map block carries the retail's per-vertex normal indices.</summary>
    private const int NormalIndices = 0x10000;

    /// <summary>The symbol the retail's normal table is named by, and the size of one of its entries.</summary>
    private const string NormalTableSymbol = "s_aNormalTbl";

    /// <summary>The size of one entry of the retail's normal table: four floats.</summary>
    private const int NormalEntry = 16;

    /// <summary>The retail's 114-entry normal table: the normals a map block's per-vertex indices name.</summary>
    /// <param name="executable">The retail executable, which holds the table.</param>
    public static Vector3[] Normals(RetailExecutable executable)
    {
        var symbol = executable.Symbol(NormalTableSymbol);
        if (symbol.Size % NormalEntry != 0) throw new InvalidDataException("The retail's normal table is not a whole number of entries.");
        var data = executable.Data(symbol.Address, (int)symbol.Size);
        var normals = new Vector3[symbol.Size / NormalEntry];
        for (int index = 0; index < normals.Length; index++)
            normals[index] = new Vector3(Float(data, index * NormalEntry), Float(data, index * NormalEntry + 4), Float(data, index * NormalEntry + 8));
        return normals;
    }

    /// <summary>Reads a model of the disc: the retail's own groups and the surfaces the engine draws them in.</summary>
    /// <param name="model">The retail model file.</param>
    /// <param name="normals">The retail's normal table, which a map block's per-vertex indices name.</param>
    /// <param name="apart">
    /// Whether the model is drawn in the retail's own groups. A character is: the retail shows and hides a group of
    /// its own, and a script names the group it wants hidden. A map is drawn as one model of merged pictures, as the
    /// retail draws it. A model that needs more surfaces than a mesh holds is drawn in fewer by <see cref="Packed"/>.
    /// </param>
    /// <param name="apartParts">
    /// The parts of a model drawn whole (a map) that are kept apart: their surfaces name the part as their group, for the
    /// retail's scripts hide such a part by its number (<c>Stage.setVisible</c>, nmlModelSetPartsVisible).
    /// </param>
    public static Model Convert(byte[] model, Vector3[] normals, bool apart = false, IReadOnlySet<int>? apartParts = null)
    {
        if (model.Length < GroupTable || Word(model, 0) != Magic) throw new InvalidDataException("The model is not a retail 'lex' file.");
        var groups = new List<Group>();
        int count = Word(model, GroupCount);
        for (int index = 0; index < count; index++)
        {
            int offset = Word(model, GroupTable + index * 4);
            if (offset <= 0 || offset + 0x190 > model.Length) throw new InvalidDataException($"The model's group {index} is outside the file.");
            groups.Add(ParseGroup(model, offset, normals));
        }
        // The model's own tables of matrices: the parts, their inverses, the skin joints and the joints' own bind
        // poses. A character is drawn through the last of them, and the retail's own pose of a joint is the inverse
        // of the bind pose that goes with it.
        int samples = Word(model, SampleCount);
        var bindings = new RetailJoint.JointTransform[samples];
        for (int index = 0; index < samples; index++) bindings[index] = Matrix(model, Word(model, MatrixBinding) + index * 64);
        // A model without skin joints (a map, or an object drawn whole) holds each group in the space of the part it
        // is drawn as, and the group stands where that part's matrix places it. So does a model with skin joints whose
        // groups name none (Shion's case): each of its parts is rigid, and follows the skin joint that rests where the
        // part's matrix places it. A part no skin joint rests at (the case's body) follows the joint they all hang from,
        // which the rig counts after them.
        bool rigid = samples > 0 && groups.All(group => group.Bones.Count == 0);
        if (samples == 0 || rigid)
            foreach (var group in groups)
            {
                var place = Matrix(model, Word(model, PartMatrices) + group.Part * 64);
                int follows = -1;
                if (rigid)
                {
                    float nearest = float.MaxValue;
                    for (int index = 0; index < samples; index++)
                    {
                        float off = (bindings[index].Inverse().Origin - place.Origin).Length();
                        if (off < nearest) { nearest = off; follows = index; }
                    }
                    if (nearest > 0.01f) follows = samples;
                }
                foreach (var part in group.Parts)
                {
                    for (int index = 0; index < part.Vertices.Count; index++)
                        part.Vertices[index] = place.Origin + place.Basis.Transform(part.Vertices[index]);
                    for (int index = 0; index < part.Normals.Count; index++)
                    {
                        var turned = place.Basis.Transform(part.Normals[index]);
                        if (turned.LengthSquared() > 0f) part.Normals[index] = Vector3.Normalize(turned) * part.Normals[index].Length();
                    }
                    if (!rigid) continue;
                    part.Bones.Clear();
                    part.Weights.Clear();
                    for (int index = 0; index < part.Vertices.Count; index++)
                        for (int lane = 0; lane < BoneLanes; lane++)
                        {
                            part.Bones.Add(lane == 0 ? follows : 0);
                            part.Weights.Add(lane == 0 ? 1f : 0f);
                        }
                }
            }
        // The model's bones: the skin joints its vertices are bound to are counted from the base the retail counts
        // them from, which is the number of the model's parts, twice over, and one.
        int parts = Word(model, PartCount);
        int lowest = parts * 2 + 1;
        bool named = false;
        foreach (var group in groups)
            foreach (int bone in group.Bones)
            {
                named = true;
                if (bone < lowest || bone >= lowest + samples)
                    throw new InvalidDataException($"The model names the bone {bone}, which is not one of its {samples} skin joints.");
            }
        // Every picture of the model is drawn under a name of its own: the texture name of the block it comes from, and
        // a number when that block draws more than one picture.
        var pictures = new Dictionary<string, string>();
        var names = new Dictionary<string, string>();
        foreach (var group in groups)
            foreach (var part in group.Parts)
                part.TextureName = Name(pictures, names, group.TextureName, part.Texture);
        // The parts that draw the same picture are drawn as one surface: a mesh holds a limited number of surfaces,
        // and the retail draws a whole run of strips with one texture. A model that is drawn in the retail's own
        // groups keeps them apart, for a group's parts are never drawn with another group's surface.
        var surfaces = new Dictionary<string, Surface>();
        var drawn = new List<string>();
        for (int index = 0; index < groups.Count; index++)
        {
            // A group of no opacity draws nothing: the retail blends it by its opacity, so even its specular light is
            // lost (an eye's cornea, lenz_L/R, specular 4.0; the longplay's irises show no white, 1006.9 s).
            if (groups[index].Alpha <= 0.001f) continue;
            // A group the retail keeps undrawn draws nothing either: the flag is on the three pairs of glasses and
            // on nothing else in the whole disc, and the retail's Shion wears no glasses.
            if ((groups[index].Flags & UndrawnFlag) != 0) continue;
            // A pair of glasses' frame lies on the skin it sits on, which the retail's depth buffer leaves drawn over.
            if (groups[index].Name.Contains(FrameName, StringComparison.Ordinal)) continue;
            foreach (var part in groups[index].Parts)
            {
                int kept = apart ? index : apartParts != null && apartParts.Contains(groups[index].Part) ? groups[index].Part : NoGroup;
                string key = $"{(kept != NoGroup ? (apart ? "" : "part") + kept + "|" : "")}{part.TextureName}|{(part.Unshaded ? "plain" : "lit")}|edge{part.SoftEdge}|{(part.Normals.Count > 0 ? "own" : "flat")}|{part.Diffuse}|{part.Specular}|p{groups[index].SpecularPower}{(groups[index].SpecularOwn ? "own" : "")}|{(groups[index].Reflection != null ? "reflect" + index : "")}";
                if (!surfaces.TryGetValue(key, out var surface))
                {
                    // A surface drawn in the retail's own groups names the group it draws; a surface that draws several
                    // groups at once — a map's, which the retail draws as one model — names none, unless its part is one
                    // the scripts hide by number, which it names instead.
                    surface = new Surface { TextureName = part.TextureName, Texture = part.Texture, Unshaded = part.Unshaded, Diffuse = part.Diffuse, Specular = part.Specular, SpecularPower = groups[index].SpecularPower, SpecularOwn = groups[index].SpecularOwn, Reflection = groups[index].Reflection, ReflectionStrength = groups[index].ReflectionStrength, SoftEdge = part.SoftEdge, Group = kept, WrapU = part.Texture.MaskU > 0, WrapV = part.Texture.MaskV > 0 };
                    surfaces[key] = surface;
                    drawn.Add(key);
                }
                surface.Vertices.AddRange(part.Vertices);
                surface.Uv.AddRange(part.Uv);
                surface.Normals.AddRange(part.Normals);
                float alpha = groups[index].Alpha;
                if (alpha >= 0.999f && groups[index].Blended)
                    surface.Colors.AddRange(part.Colors);
                else
                    foreach (var c in part.Colors)
                        surface.Colors.Add(new SurfaceColor(c.R, c.G, c.B, (groups[index].Blended ? c.A : 1f) * alpha));
                // The bones the vertices follow, counted from the model's own lowest bone.
                if (named)
                {
                    if (part.Bones.Count != part.Vertices.Count * BoneLanes)
                        throw new InvalidDataException($"The group {groups[index].Name} holds a strip whose bones do not go with its vertices.");
                    foreach (int bone in part.Bones) surface.Bones.Add(bone == 0 ? 0 : bone - lowest);
                    surface.Weights.AddRange(part.Weights);
                }
                else if (part.Bones.Count == part.Vertices.Count * BoneLanes && part.Bones.Count > 0)
                {
                    // A rigid part already names the skin joint it follows, counted from the first.
                    surface.Bones.AddRange(part.Bones);
                    surface.Weights.AddRange(part.Weights);
                }
            }
        }
        var list = new List<Surface>();
        foreach (string key in drawn) list.Add(surfaces[key]);
        // A surface is drawn as one mesh, so every part of it must be bound to the joints in the same way.
        foreach (var surface in list)
            if (surface.Bones.Count > 0 && surface.Bones.Count != surface.Vertices.Count * BoneLanes)
                throw new InvalidDataException("A part of a model is bound to the joints and another is not.");
        // A picture the engine draws does not repeat, so a surface whose picture repeats across it is cut where its
        // coordinates cross from one copy of its window into the next, and each piece is drawn from the window itself.
        foreach (var surface in list)
            if (surface.WrapU || surface.WrapV) CutAtWindows(surface);
        // Where each part kept apart stands (GetPartsPos): its matrix's translation, and its turn about y from the
        // matrix's third row (atan2 of its x and z).
        var places = new SortedDictionary<int, (Vector3 Position, float Yaw)>();
        if (apartParts != null)
            foreach (int part in apartParts)
            {
                int at = Word(model, PartMatrices) + part * 64;
                if (part < 0 || at < 0 || at + 64 > model.Length || !groups.Any(group => group.Part == part)) continue;
                places[part] = (new Vector3(Float(model, at + 0x30), Float(model, at + 0x34), Float(model, at + 0x38)),
                    MathF.Atan2(Float(model, at + 0x20), Float(model, at + 0x28)));
            }
        return new Model(groups, list, samples, bindings, lowest)
        {
            Bounds = new Vector4(Float(model, ModelBounds), Float(model, ModelBounds + 4), Float(model, ModelBounds + 8), Float(model, ModelBounds + 12)),
            PartPlaces = places,
        };
    }

    /// <summary>
    /// Draws a model in fewer surfaces than a mesh holds: the windows of a group are packed side by side into one
    /// picture, and the group is drawn in one surface, so every group of the model can still be shown or hidden on its
    /// own. A model that has no groups of its own — a map, which the retail draws as one model of merged pictures — has
    /// two of its pictures packed into one instead.
    /// </summary>
    /// <param name="surfaces">The surfaces of the model.</param>
    /// <param name="sheet">The sheet the windows are read from.</param>
    /// <param name="pictures">The packed pictures, by the name they are held under.</param>
    public static List<Surface> Packed(IReadOnlyList<Surface> surfaces, RetailSheet sheet, Dictionary<string, RasterImage> pictures)
    {
        var packed = new List<Surface>();
        if (surfaces.All(surface => surface.Group != NoGroup))
        {
            // A model drawn in the retail's own groups: a group is drawn in one surface, and the surfaces of a group
            // that are drawn with different materials keep their own surface, for one surface is drawn with one material.
            foreach (var group in surfaces.GroupBy(surface => surface.Group))
                foreach (var material in group.GroupBy(surface => (surface.Unshaded, surface.Normals.Count > 0, surface.Diffuse, surface.Specular, surface.SpecularPower, surface.SpecularOwn, surface.SoftEdge)))
                {
                    var set = material.ToList();
                    if (set.Count == 1) { packed.Add(set[0]); continue; }
                    packed.Add(Pack(set, sheet, pictures, $"group{group.Key}"));
                }
        }
        else
        {
            // A map is drawn as merged pictures, and two of them are packed into one while the map needs more surfaces
            // than a mesh holds, so that the map keeps its own pictures for as long as it can. A part the scripts hide
            // by number is packed only with its own pictures.
            packed.AddRange(surfaces);
            int pairs = 0;
            while (packed.Count > MaxMeshSurfaces)
            {
                int at = -1;
                for (int index = packed.Count - 2; index >= 0; index--)
                {
                    var first = packed[index]; var second = packed[index + 1];
                    if (first.TextureName.Length == 0 || second.TextureName.Length == 0 || first.Group != second.Group) continue;
                    if (first.Unshaded != second.Unshaded || (first.Normals.Count > 0) != (second.Normals.Count > 0) || first.Diffuse != second.Diffuse || first.SoftEdge != second.SoftEdge || first.Specular != second.Specular || first.SpecularPower != second.SpecularPower || first.SpecularOwn != second.SpecularOwn || first.Reflection != null || second.Reflection != null) continue;
                    at = index; break;
                }
                if (at < 0) throw new InvalidDataException("The model holds pictures that cannot be drawn in fewer surfaces.");
                var set = new List<Surface> { packed[at], packed[at + 1] };
                var surface = Pack(set, sheet, pictures, $"pair{pairs++}");
                packed.RemoveAt(at + 1);
                packed[at] = surface;
            }
        }
        if (packed.Count > MaxMeshSurfaces) throw new InvalidDataException("The model holds more groups than a mesh holds surfaces.");
        return packed;
    }

    /// <summary>
    /// Draws several surfaces in one: the windows they are drawn with are packed side by side into one picture, and the
    /// surfaces' own coordinates are moved into it. The surfaces are drawn as one surface thereafter.
    /// </summary>
    /// <param name="surfaces">The surfaces to draw in one; they must share their material.</param>
    /// <param name="sheet">The sheet the windows are read from.</param>
    /// <param name="pictures">The packed picture, by the name it is held under.</param>
    /// <param name="name">The name the packed picture is held under, which is the model's own.</param>
    private static Surface Pack(IReadOnlyList<Surface> surfaces, RetailSheet sheet, Dictionary<string, RasterImage> pictures, string name)
    {
        // The windows the surfaces are drawn with, each of them once.
        var names = new List<string>();
        var windows = new List<Texture>();
        foreach (var surface in surfaces)
        {
            if (surface.TextureName.Length == 0 || names.Contains(surface.TextureName)) continue;
            names.Add(surface.TextureName);
            windows.Add(surface.Texture);
        }
        var picture = sheet.Packed(windows, out var places);
        var packed = new Surface
        {
            TextureName = name,
            Texture = surfaces[0].Texture,
            Unshaded = surfaces[0].Unshaded,
            Diffuse = surfaces[0].Diffuse,
            Specular = surfaces[0].Specular,
            SpecularPower = surfaces[0].SpecularPower,
            SpecularOwn = surfaces[0].SpecularOwn,
            SoftEdge = surfaces[0].SoftEdge,
            Group = surfaces[0].Group,
        };
        float width = picture.Width, height = picture.Height;
        for (int index = 0; index < surfaces.Count; index++)
        {
            var surface = surfaces[index];
            int window = names.IndexOf(surface.TextureName);
            // The surface's own coordinates move into the place its window has in the packed picture.
            if (window >= 0)
            {
                var place = places[window];
                for (int vertex = 0; vertex < surface.Uv.Count; vertex++)
                {
                    var coordinate = surface.Uv[vertex];
                    surface.Uv[vertex] = new Vector2((place.X + coordinate.X * place.Width) / width, (place.Y + coordinate.Y * place.Height) / height);
                }
            }
            packed.Vertices.AddRange(surface.Vertices);
            packed.Uv.AddRange(surface.Uv);
            packed.Colors.AddRange(surface.Colors);
            packed.Normals.AddRange(surface.Normals);
            packed.Bones.AddRange(surface.Bones);
            packed.Weights.AddRange(surface.Weights);
        }
        pictures[packed.TextureName] = picture;
        return packed;
    }

    /// <summary>The most copies of its window one triangle is cut into; a triangle past it keeps its first copy.</summary>
    private const int MaxWindowCopies = 1024;

    /// <summary>
    /// Cuts each triangle of a repeating surface along the lines where its coordinates cross whole windows, so each
    /// piece lies within one copy of the window, and moves each piece's coordinates into the window itself (0 to 1).
    /// The corners a cut makes take the position, normal, colour and weights in between, and the joints of the corner
    /// they are cut from.
    /// </summary>
    private static void CutAtWindows(Surface surface)
    {
        int count = surface.Vertices.Count;
        bool skinned = surface.Bones.Count == count * BoneLanes && surface.Weights.Count == count * BoneLanes;
        var vertices = surface.Vertices.ToArray(); var uv = surface.Uv.ToArray(); var colors = surface.Colors.ToArray();
        var normals = surface.Normals.ToArray(); var bones = surface.Bones.ToArray(); var weights = surface.Weights.ToArray();
        surface.Vertices.Clear(); surface.Uv.Clear(); surface.Colors.Clear(); surface.Normals.Clear(); surface.Bones.Clear(); surface.Weights.Clear();
        var piece = new List<(Vector3 Position, Vector2 Uv, Vector3 Normal, SurfaceColor Color, int Source, float[] Weights)>();
        var cut = new List<(Vector3 Position, Vector2 Uv, Vector3 Normal, SurfaceColor Color, int Source, float[] Weights)>();
        for (int first = 0; first + 2 < count; first += 3)
        {
            float minU = MathF.Min(uv[first].X, MathF.Min(uv[first + 1].X, uv[first + 2].X)), maxU = MathF.Max(uv[first].X, MathF.Max(uv[first + 1].X, uv[first + 2].X));
            float minV = MathF.Min(uv[first].Y, MathF.Min(uv[first + 1].Y, uv[first + 2].Y)), maxV = MathF.Max(uv[first].Y, MathF.Max(uv[first + 1].Y, uv[first + 2].Y));
            int u0 = surface.WrapU ? (int)MathF.Floor(minU) : 0, u1 = surface.WrapU ? Math.Max(u0 + 1, (int)MathF.Ceiling(maxU)) : 1;
            int v0 = surface.WrapV ? (int)MathF.Floor(minV) : 0, v1 = surface.WrapV ? Math.Max(v0 + 1, (int)MathF.Ceiling(maxV)) : 1;
            if ((long)(u1 - u0) * (v1 - v0) > MaxWindowCopies) { u1 = u0 + 1; v1 = v0 + 1; }
            for (int cellU = u0; cellU < u1; cellU++)
                for (int cellV = v0; cellV < v1; cellV++)
                {
                    piece.Clear();
                    for (int corner = first; corner < first + 3; corner++)
                    {
                        var w = new float[BoneLanes];
                        if (skinned) Array.Copy(weights, corner * BoneLanes, w, 0, BoneLanes);
                        piece.Add((vertices[corner], uv[corner], normals.Length == count ? normals[corner] : Vector3.Zero, colors.Length == count ? colors[corner] : default, corner, w));
                    }
                    // The four sides of this copy of the window, each keeping the part of the piece on its inner side.
                    for (int side = 0; side < 4 && piece.Count > 0; side++)
                    {
                        bool alongU = side < 2;
                        if (alongU ? !surface.WrapU : !surface.WrapV) continue;
                        float edge = side switch { 0 => cellU, 1 => cellU + 1, 2 => cellV, _ => cellV + 1 };
                        float sign = side % 2 == 0 ? 1f : -1f;
                        cut.Clear();
                        for (int index = 0; index < piece.Count; index++)
                        {
                            var a = piece[index]; var b = piece[(index + 1) % piece.Count];
                            float da = sign * ((alongU ? a.Uv.X : a.Uv.Y) - edge), db = sign * ((alongU ? b.Uv.X : b.Uv.Y) - edge);
                            if (da >= 0) cut.Add(a);
                            if (da >= 0 != db >= 0)
                            {
                                float t = da / (da - db);
                                var w = new float[BoneLanes];
                                for (int lane = 0; lane < BoneLanes; lane++) w[lane] = a.Weights[lane] + (b.Weights[lane] - a.Weights[lane]) * t;
                                cut.Add((Vector3.Lerp(a.Position, b.Position, t), Vector2.Lerp(a.Uv, b.Uv, t), Vector3.Lerp(a.Normal, b.Normal, t),
                                    new SurfaceColor(a.Color.R + (b.Color.R - a.Color.R) * t, a.Color.G + (b.Color.G - a.Color.G) * t, a.Color.B + (b.Color.B - a.Color.B) * t, a.Color.A + (b.Color.A - a.Color.A) * t),
                                    t < 0.5f ? a.Source : b.Source, w));
                            }
                        }
                        (piece, cut) = (cut, piece);
                    }
                    var shift = new Vector2(surface.WrapU ? cellU : 0, surface.WrapV ? cellV : 0);
                    for (int fan = 1; fan + 1 < piece.Count; fan++)
                        foreach (var corner in (ReadOnlySpan<int>)[0, fan, fan + 1])
                        {
                            var at = piece[corner];
                            surface.Vertices.Add(at.Position);
                            surface.Uv.Add(Vector2.Clamp(at.Uv - shift, Vector2.Zero, Vector2.One));
                            if (normals.Length == count) surface.Normals.Add(at.Normal);
                            if (colors.Length == count) surface.Colors.Add(at.Color);
                            if (skinned)
                            {
                                for (int lane = 0; lane < BoneLanes; lane++) surface.Bones.Add(bones[at.Source * BoneLanes + lane]);
                                surface.Weights.AddRange(at.Weights);
                            }
                        }
                }
        }
    }

    /// <summary>
    /// Where part <paramref name="part"/> of a model stands in the model: its own matrix's translation. The item box's
    /// lid is its part 1, and the retail turns the lid about that point (InitItemBox keeps it, MAP_drawUnitItemBox
    /// turns about it); null when the model has no such part.
    /// </summary>
    public static Vector3? PartOrigin(byte[] model, int part)
    {
        if (model.Length < GroupTable || Word(model, 0) != Magic || part < 0 || part >= Word(model, PartCount)) return null;
        return Matrix(model, Word(model, PartMatrices) + part * 64).Origin;
    }

    /// <summary>
    /// One of the retail's own matrices: the translation sits in the last row and the rotation in the three rows above
    /// it, and the retail turns a point that is a row vector. Godot's transforms turn a point that is a column vector,
    /// so the rotation is the other way round and the translation sits in the origin.
    /// </summary>
    /// <param name="model">The retail model file.</param>
    /// <param name="at">Where the matrix starts.</param>
    private static RetailJoint.JointTransform Matrix(byte[] model, int at)
    {
        if (at < 0 || at + 64 > model.Length) throw new InvalidDataException("The model names a matrix outside the file.");
        var basis = new RetailJoint.JointBasis(
            new Vector3(Float(model, at), Float(model, at + 4), Float(model, at + 8)),
            new Vector3(Float(model, at + 16), Float(model, at + 20), Float(model, at + 24)),
            new Vector3(Float(model, at + 32), Float(model, at + 36), Float(model, at + 40)));
        return new RetailJoint.JointTransform(basis, new Vector3(Float(model, at + 48), Float(model, at + 52), Float(model, at + 56)));
    }

    /// <summary>
    /// The name a part is drawn under: the texture name of its block, with a number added when that block draws a
    /// picture of its own, so that every picture of the model is held under a name of its own.
    /// </summary>
    /// <param name="pictures">The names the pictures of the model are already held under.</param>
    /// <param name="names">The pictures the names of the model are already held for.</param>
    /// <param name="textureName">The texture name of the block the part belongs to.</param>
    /// <param name="texture">The texture registers the part draws with.</param>
    private static string Name(Dictionary<string, string> pictures, Dictionary<string, string> names, string textureName, Texture texture)
    {
        // A block whose texture registers name no readable picture is drawn without one.
        if (texture.BufferWidth == 0) return "";
        string picture = $"{texture.Format}/{texture.BufferWidth}/{texture.Width}x{texture.Height}/{texture.Base}/{texture.Palette}/" +
            $"{texture.WindowX},{texture.WindowY} {texture.WindowWidth}x{texture.WindowHeight}/{texture.MaskU},{texture.MaskV}";
        if (pictures.TryGetValue(picture, out var known)) return known;
        string name = textureName;
        for (int number = 1; names.TryGetValue(name, out var taken) && taken != picture; number++) name = $"{textureName}#{number}";
        pictures[picture] = name;
        names[name] = picture;
        return name;
    }

    /// <summary>One group of the model: its name, the material it is drawn with and its triangles.</summary>
    public sealed class Group
    {
        /// <summary>The group's own name, as the retail tool names it.</summary>
        public string Name { get; init; } = "";

        /// <summary>The name of the texture the retail game draws the group with.</summary>
        public string TextureName { get; init; } = "";

        /// <summary>The texture registers the group draws with.</summary>
        public Texture Texture { get; init; } = new();

        /// <summary>The shader the retail game draws the group with.</summary>
        public string Shader { get; init; } = "";

        /// <summary>Whether the group uses the map's vertex layout rather than the float layout.</summary>
        public bool Map { get; init; }

        /// <summary>Whether the retail draws the group without a light, its colours carrying the lighting.</summary>
        public bool Unshaded { get; init; }

        /// <summary>The group's material flags (header offset +0xc0), the retail tool's own word.</summary>
        public int Flags { get; init; }

        /// <summary>Material diffuse opacity (<c>0..1</c>) from header offset <c>+0xc4</c>.</summary>
        public float Alpha { get; init; } = 1f;

        /// <summary>
        /// Whether the group blends by its vertices' alpha (material flag 0x2: the windows, an aquarium's surface, a
        /// screen). The others are drawn solid whatever alpha their vertices carry: battle map 3's every block and the
        /// walls and tables of MC_VOK15 hold alpha 0, and the longplay shows them solid (the Drone G1 arena, 1912 s).
        /// </summary>
        public bool Blended { get; init; }

        /// <summary>
        /// The texel alpha (the GS's, 0x80 a whole) at which the group's soft edge turns solid, zero for none. A group
        /// whose material flags hold 0x4 is drawn in two passes (nmlPacketAddPixelControl 0x239330): first the texels
        /// that pass an alpha test of GEQUAL this reference, solid; then those below it, blended. The reference is the
        /// model's own (CLEAR_LAYOUT_MODEL sets 0x75), or 0x7f when the flags hold 0x10. Allen's hair and lashes.
        /// </summary>
        public int SoftEdge { get; init; }

        /// <summary>
        /// How much of the directional lights the group takes on each channel: the retail's VU renderer scales the lit
        /// share by the material's first vector times its fourth (+0xd0 × +0x100; Shion's is 1.1, a map block's 1,
        /// KOS-MOS's armour (0.7, 0.7, 1), which the longplay shows lavender). The ambient light is not scaled.
        /// </summary>
        public Vector3 Diffuse { get; init; } = Vector3.One;

        /// <summary>
        /// The group's specular colour (+0xf0, sent with its material to VU memory 970), zero for none: the retail's VU1
        /// renderer adds each directional light's colour times max(0, L·R)², R the eye direction reflected about the
        /// normal, times this colour, capped at 1, to the lit colour (0x0890 of its lit program). The flags hold 0x8
        /// exactly when the colour is set; Shion's hair reflects white (1, 1, 1), her jacket purple.
        /// </summary>
        public Vector3 Specular { get; init; }

        /// <summary>
        /// The power the specular light's L·R is raised to: 2 for most of Shion's skin and hair, 16 for her jacket, 64
        /// for her teeth (material +0xcc squarings past the first).
        /// </summary>
        public int SpecularPower { get; init; } = 2;

        /// <summary>
        /// Whether the group's highlights keep their own strength where the model's fade by its size on the screen: the
        /// retail gives a group whose name holds "eye" or "lenz" the fog's share alone (nmlPacketAddBlockMaterial's
        /// strstr, 0x237274), so Shion's eyes keep their shine where her face's skin loses it.
        /// </summary>
        public bool SpecularOwn { get; init; }

        /// <summary>
        /// The picture the group reflects, null for none: the retail draws its strips again with it, the coordinates the
        /// eye's direction reflected about the normal, x and y taken from -1..1 to the picture's 0..1 (its lit program's
        /// 0x1d40), and adds it times <see cref="ReflectionStrength"/>. Shion's eyes reflect a 64 by 64 window.
        /// </summary>
        public Texture? Reflection { get; init; }

        /// <summary>The share of the reflected picture the group adds (material +0xfc; Shion's eyes 0.2).</summary>
        public float ReflectionStrength { get; init; }

        /// <summary>
        /// The runs of strips the group is drawn in: each with the material in force while it is drawn, because a
        /// material batch in the model's own stream switches the texture in the middle of a block.
        /// </summary>
        public List<Part> Parts { get; } = [];

        /// <summary>The part the group is drawn as, whose matrix places it in the model.</summary>
        public int Part { get; init; }

        /// <summary>
        /// The group's own table of matrix indices: the first names the part the group is drawn as, counted from one,
        /// and the rest name the skin joints the group's vertices are bound to.
        /// </summary>
        public IReadOnlyList<int> Matrices { get; init; } = System.Array.Empty<int>();

        /// <summary>
        /// The bones the group's vertices are bound to, in the order the retail's per-vertex bone indices count them:
        /// the group's own table of matrix indices without its part.
        /// </summary>
        public IReadOnlyList<int> Bones { get; init; } = System.Array.Empty<int>();
    }

    /// <summary>
    /// A run of strips drawn with one material: the texture it is drawn with and the geometry it covers.
    /// </summary>
    public sealed class Part
    {
        /// <summary>The name of the picture the part is drawn with.</summary>
        public string TextureName { get; set; } = "";

        /// <summary>The texture registers the part draws with.</summary>
        public Texture Texture { get; init; } = new();

        /// <summary>The group's diffuse share (<see cref="Group.Diffuse"/>).</summary>
        public Vector3 Diffuse { get; init; } = Vector3.One;

        /// <summary>The group's specular colour (<see cref="Group.Specular"/>).</summary>
        public Vector3 Specular { get; init; }

        /// <summary>Whether the retail draws the part without a light, its colours carrying the lighting.</summary>
        public bool Unshaded { get; init; }

        /// <summary>The group's soft edge (<see cref="Group.SoftEdge"/>).</summary>
        public int SoftEdge { get; init; }

        /// <summary>The triangles of the part, three vertices each, as the engine's model format wants them.</summary>
        public List<Vector3> Vertices { get; } = [];

        /// <summary>The texture coordinate of each vertex.</summary>
        public List<Vector2> Uv { get; } = [];

        /// <summary>The normal of each vertex, as the retail game lights the vertex by.</summary>
        public List<Vector3> Normals { get; } = [];

        /// <summary>The colour of each vertex.</summary>
        public List<SurfaceColor> Colors { get; } = [];

        /// <summary>
        /// The bone each vertex is bound to, four to a vertex, as the retail's own bone numbers. A bone of zero is
        /// none: the vertex is bound to the bones beside it alone.
        /// </summary>
        public List<int> Bones { get; } = [];

        /// <summary>The weight each vertex carries each of its four bones with.</summary>
        public List<float> Weights { get; } = [];
    }

    /// <summary>
    /// A model of the disc: the retail's own groups, and the surfaces the engine draws the model in. A surface holds
    /// the parts that draw one picture with one material, which the engine draws as one mesh.
    /// </summary>
    public sealed class Model
    {
        /// <summary>The retail's own groups, with the runs of strips each holds.</summary>
        public IReadOnlyList<Group> Groups { get; }

        /// <summary>The surfaces the model is drawn in.</summary>
        public IReadOnlyList<Surface> Surfaces { get; }

        /// <summary>The number of skin joints the model holds.</summary>
        public int Samples { get; }

        /// <summary>
        /// The bind pose of each skin joint: the pose the joint's own vertices were made for. A joint's animated pose
        /// is turned into the matrix that moves its vertices by its bind pose's inverse.
        /// </summary>
        public IReadOnlyList<RetailJoint.JointTransform> Bindings { get; }

        /// <summary>
        /// The bone number the model's skin joints are counted from: the number of the model's parts, twice over, and
        /// one. The skin joint of a bone is the bone's number less this.
        /// </summary>
        public int BoneBase { get; }

        /// <summary>
        /// The sphere the model's maker gave it (model +0x90): its centre in x, y and z, in the model's own space, and its
        /// radius in w. The retail fades a model's highlights by how large it draws on the screen
        /// (nmlModelCalcSpecularClip).
        /// </summary>
        public Vector4 Bounds { get; init; }

        /// <summary>Where each part kept apart stands: its place and its turn about y in radians (GetPartsPos).</summary>
        public IReadOnlyDictionary<int, (Vector3 Position, float Yaw)> PartPlaces { get; init; } = new Dictionary<int, (Vector3, float)>();

        public Model(IReadOnlyList<Group> groups, IReadOnlyList<Surface> surfaces, int samples, IReadOnlyList<RetailJoint.JointTransform> bindings, int boneBase)
        {
            Groups = groups;
            Surfaces = surfaces;
            Samples = samples;
            Bindings = bindings;
            BoneBase = boneBase;
        }
    }

    /// <summary>A surface of a model: the picture it is drawn with and the triangles it covers.</summary>
    public sealed class Surface
    {
        /// <summary>The name of the picture the surface is drawn with.</summary>
        public string TextureName { get; set; } = "";

        /// <summary>The soft edge the surface is drawn with (<see cref="Group.SoftEdge"/>), zero for none.</summary>
        public int SoftEdge { get; init; }

        /// <summary>The surface's specular colour (<see cref="Group.Specular"/>), zero for none.</summary>
        public Vector3 Specular { get; init; }

        /// <summary>The power the surface's specular L·R is raised to (<see cref="Group.SpecularPower"/>).</summary>
        public int SpecularPower { get; init; } = 2;

        /// <summary>Whether the surface's highlights keep their own strength (<see cref="Group.SpecularOwn"/>).</summary>
        public bool SpecularOwn { get; init; }

        /// <summary>The picture the surface reflects (<see cref="Group.Reflection"/>), null for none; the installation packs it beside the surface's own.</summary>
        public Texture? Reflection { get; init; }

        /// <summary>The share of the reflection the surface adds (<see cref="Group.ReflectionStrength"/>).</summary>
        public float ReflectionStrength { get; init; }

        /// <summary>Where the reflection lies in the surface's picture, as fractions of it: x, width, y, height. Zero for none.</summary>
        public Vector4 ReflectionWindow { get; set; }

        /// <summary>The texture registers the surface is drawn with.</summary>
        public Texture Texture { get; init; } = new();

        /// <summary>
        /// Whether the picture repeats across the surface horizontally: its window is a mask, which folds the
        /// coordinate back into the window however far it runs, and the surface's coordinates run past the window.
        /// </summary>
        public bool WrapU { get; init; }

        /// <summary>Whether the picture repeats across the surface vertically, as <see cref="WrapU"/> says of the other axis.</summary>
        public bool WrapV { get; init; }

        /// <summary>Whether the retail draws the surface without a light, its colours carrying the lighting.</summary>
        public bool Unshaded { get; init; }

        /// <summary>How much of the directional lights the surface takes on each channel (<see cref="Group.Diffuse"/>).</summary>
        public Vector3 Diffuse { get; init; } = Vector3.One;

        /// <summary>
        /// The group of the retail's model the surface belongs to, counted from the model's own first group. The retail
        /// shows and hides a group of its own, and a group's scripts name it by this number. A surface that draws
        /// several groups at once — a map's, or an actor drawn as merged pictures — names none of them.
        /// </summary>
        public int Group { get; init; } = NoGroup;

        /// <summary>The triangles of the surface, three vertices each, as the engine's model format wants them.</summary>
        public List<Vector3> Vertices { get; } = [];

        /// <summary>The texture coordinate of each vertex.</summary>
        public List<Vector2> Uv { get; } = [];

        /// <summary>The normal of each vertex, as the retail game lights the vertex by.</summary>
        public List<Vector3> Normals { get; } = [];

        /// <summary>The colour of each vertex.</summary>
        public List<SurfaceColor> Colors { get; } = [];

        /// <summary>
        /// The skin joint each vertex is bound to, four to a vertex, counted from the model's own lowest bone. A joint
        /// of zero is none: the vertex follows the joints beside it alone.
        /// </summary>
        public List<int> Bones { get; } = [];

        /// <summary>The weight each vertex carries each of its four joints with.</summary>
        public List<float> Weights { get; } = [];
    }

    /// <summary>
    /// The texture registers a group draws with: the format the sheet is read in, the palette that colours it, and the
    /// window it takes from the sheet.
    /// </summary>
    /// <remarks>
    /// The registers are the model's own six words: the texture's format, size, buffer and palette, and the clamp that
    /// folds the model's texture coordinates into the window. The clamp's own two wrap modes are the GS's, but the
    /// models name their windows in two ways, and the low bound tells them apart: a low bound that is a mask, a run of
    /// low bits, keeps a power of two window at the high bound and folds the coordinate into it with that mask
    /// (<c>u = (u &amp; MINU) | MAXU</c>); any other low bound names the rectangle the two bounds give, and the
    /// coordinate folds into that rectangle.
    /// </remarks>
    public sealed class Texture
    {
        /// <summary>The GS's pixel format the sheet is read in.</summary>
        public int Format { get; init; }

        /// <summary>The width of the buffer the sheet is read in, in units of 64 pixels.</summary>
        public int BufferWidth { get; init; }

        /// <summary>The width of the texture, in texels.</summary>
        public int Width { get; init; }

        /// <summary>The height of the texture, in texels.</summary>
        public int Height { get; init; }

        /// <summary>The block of the texture area the texture starts at.</summary>
        public int Base { get; init; }

        /// <summary>The block of the texture area the palette sits at.</summary>
        public int Palette { get; init; }

        /// <summary>The window's left edge, in texels.</summary>
        public int WindowX { get; init; }

        /// <summary>The window's top edge, in texels.</summary>
        public int WindowY { get; init; }

        /// <summary>The window's width, in texels.</summary>
        public int WindowWidth { get; init; }

        /// <summary>The window's height, in texels.</summary>
        public int WindowHeight { get; init; }

        /// <summary>The mask the horizontal coordinate folds with, or zero when the window is a plain rectangle.</summary>
        public int MaskU { get; init; }

        /// <summary>The mask the vertical coordinate folds with, or zero when the window is a plain rectangle.</summary>
        public int MaskV { get; init; }

        /// <summary>
        /// The texture coordinate the retail game samples: the model's own coordinate over the whole texture, folded
        /// into the window the group draws.
        /// </summary>
        /// <param name="s">The model's horizontal texture coordinate.</param>
        /// <param name="t">The model's vertical texture coordinate.</param>
        public Vector2 Coordinate(float s, float t)
        {
            float u = Fold(s * Width, WindowX, WindowWidth, MaskU);
            float v = Fold(t * Height, WindowY, WindowHeight, MaskV);
            return new Vector2((u - WindowX) / WindowWidth, (v - WindowY) / WindowHeight);
        }

        /// <summary>
        /// Folds a triangle's three texture coordinates together so quads spanning [0, 1] or [n, n+1] keep their
        /// full [0, 1] span instead of collapsing the upper edge back to 0.
        /// </summary>
        public (Vector2 A, Vector2 B, Vector2 C) TriangleCoordinates(float sA, float tA, float sB, float tB, float sC, float tC)
        {
            var (uA, uB, uC) = FoldAxis(sA * Width, sB * Width, sC * Width, WindowX, WindowWidth, MaskU);
            var (vA, vB, vC) = FoldAxis(tA * Height, tB * Height, tC * Height, WindowY, WindowHeight, MaskV);
            return (new Vector2(uA, vA), new Vector2(uB, vB), new Vector2(uC, vC));
        }

        private static (float A, float B, float C) FoldAxis(float a, float b, float c, int window, int size, int mask)
        {
            float min = MathF.Min(a, MathF.Min(b, c));
            float max = MathF.Max(a, MathF.Max(b, c));
            // A mask folds every coordinate back into its window, so a triangle runs across as many windows as its
            // coordinates do, and the picture repeats across it (the opening's fences hold three and a half of them).
            if (mask > 0)
            {
                float shift = MathF.Floor(min / (mask + 1)) * (mask + 1);
                return ((a - shift) / size, (b - shift) / size, (c - shift) / size);
            }
            if (max - min <= size + 1e-3f)
            {
                float period = mask > 0 ? mask + 1 : size;
                float origin = mask > 0 ? 0f : window;
                float shift = MathF.Floor((min - origin) / period) * period;
                return (
                    Math.Clamp((a - origin - shift) / size, 0f, 1f),
                    Math.Clamp((b - origin - shift) / size, 0f, 1f),
                    Math.Clamp((c - origin - shift) / size, 0f, 1f));
            }
            return (
                (Fold(a, window, size, mask) - window) / size,
                (Fold(b, window, size, mask) - window) / size,
                (Fold(c, window, size, mask) - window) / size);
        }

        /// <summary>
        /// The texel a coordinate falls on inside a window: masked into it when the window keeps a mask, and folded
        /// around it otherwise.
        /// </summary>
        private static float Fold(float coordinate, int window, int size, int mask)
        {
            if (mask > 0)
            {
                float floor = MathF.Floor(coordinate);
                return ((int)floor & mask | window) + (coordinate - floor);
            }
            float offset = coordinate - window;
            return window + offset - size * MathF.Floor(offset / size);
        }
    }

    /// <summary>A group's geometry: its strips of vertices, their colours and the material they are drawn with.</summary>
    private static Group ParseGroup(byte[] model, int offset, Vector3[] normals)
    {
        int payloadAt = Word(model, offset + PayloadOffset), payloadSize = Word(model, offset + PayloadSize);
        if (payloadAt < 0 || payloadSize < 0 || offset + payloadAt + payloadSize > model.Length) throw new InvalidDataException("A group's payload is outside the model.");
        int flags = Word(model, offset + MaterialFlags);
        bool map = (flags & MapLayout) != 0, floats = (flags & FloatLayout) != 0;
        if (!map && !floats) throw new InvalidDataException($"The group at {offset} has no vertex layout the converter reads.");
        string name = Text(model, offset);
        Texture texture;
        try { texture = ParseTexture(model, offset); }
        catch (InvalidDataException error) { throw new InvalidDataException($"The group {name} holds {error.Message}"); }
        var matrices = Indices(model, offset);
        var group = new Group
        {
            Name = name,
            // A block whose texture registers name no readable picture is drawn without one.
            TextureName = texture.BufferWidth > 0 ? Text(model, offset + TextureName) : "",
            Texture = texture,
            Shader = Text(model, offset + ShaderName),
            Map = map,
            Flags = flags,
            // The map's blocks carry their lighting in their colours, so the retail draws them without a light; the
            // blocks with per-vertex normal indices are lit by point lights instead.
            Unshaded = map && (flags & NormalIndices) == 0,
            Alpha = Math.Clamp(Float(model, offset + MaterialAlpha), 0f, 1f),
            Blended = (flags & BlendFlag) != 0,
            Diffuse = Diffuse(model, offset),
            Specular = (flags & SpecularFlag) == 0 ? Vector3.Zero : new Vector3(Float(model, offset + MaterialSpecular), Float(model, offset + MaterialSpecular + 4), Float(model, offset + MaterialSpecular + 8)),
            SpecularOwn = name.Contains("eye", StringComparison.Ordinal) || name.Contains("lenz", StringComparison.Ordinal),
            SpecularPower = (flags & SpecularFlag) == 0 ? 2 : 1 << (Math.Clamp(Word(model, offset + MaterialSpecularSquarings), 0, MaxSpecularSquarings) + 1),
            Part = Word(model, offset + GroupPart),
            Matrices = matrices,
            Bones = Bones(matrices),
            SoftEdge = (flags & SoftEdgeFlag) == 0 ? 0 : (flags & SolidSoftEdgeFlag) != 0 ? 0x7f : 0x75,
            Reflection = (flags & ReflectionFlag) == 0 ? null : BuildTexture(
                (ulong)(uint)Word(model, offset + ReflectionTexture + 4) << 32 | (uint)Word(model, offset + ReflectionTexture),
                (ulong)(uint)Word(model, offset + ReflectionClamp + 4) << 32 | (uint)Word(model, offset + ReflectionClamp), 0),
            ReflectionStrength = (flags & ReflectionFlag) == 0 ? 0f : Float(model, offset + ReflectionStrength),
        };
        var part = new Part
        {
            Texture = texture,
            Unshaded = group.Unshaded,
            Diffuse = group.Diffuse,
            Specular = group.Specular,
            SoftEdge = group.SoftEdge,
        };
        group.Parts.Add(part);
        int at = offset + payloadAt, end = at + payloadSize;
        while (at < end)
        {
            // The retail pads the stream with NOPs, so that the next batch starts where it wants it.
            while (at + 4 <= end && Word(model, at) == 0) at += 4;
            if (at >= end) break;
            if (Word(model, at) != PacketStart)
            {
                // What is left of the payload must be the padding the last batch's size leaves behind.
                for (int i = at; i < end; i++) if (model[i] != 0) throw new InvalidDataException($"The group {group.Name} holds a word that is not a packet.");
                break;
            }
            at = ParsePacket(model, at, end, group, part, normals, out var material);
            // A material batch switches the texture the strips that follow are drawn with.
            if (material != null)
            {
                part = new Part
                {
                    Texture = material,
                    Unshaded = group.Unshaded,
                    Diffuse = group.Diffuse,
                    Specular = group.Specular,
                    SoftEdge = group.SoftEdge,
                };
                group.Parts.Add(part);
            }
        }
        return group;
    }

    /// <summary>
    /// The matrix indices a group holds: the part it is drawn as and the skin joints its vertices are bound to.
    /// </summary>
    /// <param name="model">The retail model file.</param>
    /// <param name="offset">Where the group starts.</param>
    private static int[] Indices(byte[] model, int offset)
    {
        var indices = new int[MatrixIndexCount];
        for (int index = 0; index < MatrixIndexCount; index++) indices[index] = Word(model, offset + MatrixIndices + index * 2) & 0xffff;
        return indices;
    }

    /// <summary>
    /// The bones a group's vertices are bound to: its own table of matrix indices without the part it is drawn as.
    /// </summary>
    /// <param name="matrices">The group's own table of matrix indices.</param>
    private static int[] Bones(int[] matrices)
    {
        var bones = new List<int>();
        for (int index = 1; index < matrices.Length; index++) if (matrices[index] != 0) bones.Add(matrices[index]);
        return bones.ToArray();
    }

    /// <summary>One packet of a group: a strip of vertices with their texture coordinates and colours.</summary>
    private static int ParsePacket(byte[] model, int at, int end, Group group, Part part, Vector3[] normals, out Texture? material)
    {
        material = null;
        at += 4;
        // The packet's commands: the address the records go to, how many there are and their format.
        var commands = new List<(int Address, int Count, int Format, int Flag, int At)>();
        uint mask = 0;
        while (true)
        {
            if (at + 4 > end) throw new InvalidDataException($"The group {group.Name} has a packet that runs past its payload.");
            uint word = (uint)Word(model, at);
            if (word == PacketEnd) { at += 4; break; }
            int format = model[at + 3];
            // A VIF command holds its id in its upper byte, and an UNPACK command holds the address it writes to
            // there instead. The record format tells the two apart: every UNPACK format has its sixth bit set.
            if ((format & FormatBit) == 0)
            {
                switch (word >> 24)
                {
                    case NopCommand:
                        // A padding NOP takes no data of its own.
                        at += 4;
                        break;
                    case MaskCommand:
                        // STMASK sets the mask that the transfers under it are written with.
                        if (at + 8 > end) throw new InvalidDataException($"The group {group.Name} has a mask command that runs past its payload.");
                        mask = (uint)Word(model, at + 4);
                        at += 8;
                        break;
                    default:
                        throw new InvalidDataException($"The group {group.Name} holds the VIF command 0x{word >> 24:x2} the converter does not read, at 0x{at:x}.");
                }
                continue;
            }
            int address = model[at], flag = model[at + 1], records = model[at + 2];
            // The flag says that the address counts from the vector unit's own register, and that the records are
            // unsigned when its sixth bit is set. The rest of its bits are the transfer's own details.
            if ((flag & UnpackMarker) == 0) throw new InvalidDataException($"The group {group.Name} holds an UNPACK command with the flag 0x{flag:x2} at 0x{at:x}.");
            int size = RecordSize(format);
            if (size == 0) throw new InvalidDataException($"The group {group.Name} holds a record format the converter does not read.");
            at += 4;
            commands.Add((address, records, format, flag, at));
            // The vector unit takes its data in words, so a transfer of whole bytes is padded out to a word.
            at += (records * size + 3) & ~3;
            // The map's blocks write their normal index under a mask that keeps the texture coordinate's lane, so
            // the index lands in the other three lanes and the coordinate stays where the program reads it.
            if (format == IndexFormat && mask != NormalIndexMask)
                throw new InvalidDataException($"The group {group.Name} writes its normal indices under a mask the converter does not know.");
        }
        if (commands.Count == 0) throw new InvalidDataException($"The group {group.Name} has a packet without any records.");
        int first = Word(model, commands[0].At), second = Word(model, commands[0].At + 4);
        // A material packet carries the texture registers and no geometry.
        if (second == MaterialHeader)
        {
            try { material = ParseMaterial(model, commands[0].At); }
            catch (InvalidDataException error) { throw new InvalidDataException($"The group {group.Name} holds {error.Message}"); }
            return at;
        }
        int count = first & 0x7fff;
        // The oldest files upload a whole batch of the float layout in one command and leave the header's second
        // word empty, where the later ones name the length of the header in it.
        bool merged = second == 0;
        if (count < 3 || (!merged && second != count / 4 + 1)) throw new InvalidDataException($"The group {group.Name} holds a packet of {count} vertices that does not add up.");

        // The vertex arrays the packet carries, at the addresses the programs look for them at. The texture array
        // holds the normal and the vertical texture coordinate: the float layout carries both in one record of four
        // floats, the map layout carries the coordinate alone.
        var positions = new Vector4[count];
        var textures = new Vector4[count];
        var vertexColors = new SurfaceColor[count];
        // The bones the vertices are bound to and the weights they carry them with, one set of four per vertex.
        var bones = new int[count * BoneLanes];
        var weights = new float[count * BoneLanes];
        bool haveNormals = false, haveColors = false;
        foreach (var command in commands)
        {
            int address = command.Address, records = command.Count, format = command.Format, start = command.At;
            if (address == 0 && format == VectorFormat && records >= count + 1)
            {
                // The header and the positions, and in the float layout the normals with them in one upload.
                for (int i = 0; i < count; i++)
                    positions[i] = new Vector4(Float(model, start + (i + 1) * 16), Float(model, start + (i + 1) * 16 + 4),
                        Float(model, start + (i + 1) * 16 + 8), Float(model, start + (i + 1) * 16 + 12));
                if (records >= 2 * count + 1)
                {
                    for (int i = 0; i < count; i++)
                        textures[i] = new Vector4(Float(model, start + (count + 1 + i) * 16), Float(model, start + (count + 1 + i) * 16 + 4),
                            Float(model, start + (count + 1 + i) * 16 + 8), Float(model, start + (count + 1 + i) * 16 + 12));
                    haveNormals = true;
                }
                // The oldest files carry the colours in the same upload as well.
                if (records >= 3 * count + 1)
                {
                    for (int i = 0; i < count; i++)
                        vertexColors[i] = new SurfaceColor(Float(model, start + (2 * count + 1 + i) * 16) / 128f, Float(model, start + (2 * count + 1 + i) * 16 + 4) / 128f,
                            Float(model, start + (2 * count + 1 + i) * 16 + 8) / 128f, Float(model, start + (2 * count + 1 + i) * 16 + 12) / 128f);
                    haveColors = true;
                }
            }
            else if (address == count + 1 && format == VectorFormat)
            {
                for (int i = 0; i < count; i++)
                    textures[i] = new Vector4(Float(model, start + i * 16), Float(model, start + i * 16 + 4),
                        Float(model, start + i * 16 + 8), Float(model, start + i * 16 + 12));
                haveNormals = true;
            }
            else if (address == count + 1 && format == ScalarFormat)
                for (int i = 0; i < count; i++)
                    textures[i] = new Vector4(textures[i].X, textures[i].Y, textures[i].Z, Float(model, start + i * 4));
            else if (address == count + 1 && format == IndexFormat)
            {
                // The byte is an index into the retail's normal table, which the map's blocks name per vertex.
                for (int i = 0; i < count; i++)
                {
                    int index = model[start + i];
                    // An index past the table names no normal; the retail reads nothing there, so the table's own
                    // straight-up normal stands in for it.
                    var normal = index < normals.Length ? normals[index] : normals[normals.Length - 1];
                    textures[i] = new Vector4(normal.X, normal.Y, normal.Z, textures[i].W);
                }
                haveNormals = true;
            }
            else if (address == 2 * count + 1 && format == VectorFormat)
            {
                for (int i = 0; i < count; i++)
                    vertexColors[i] = new SurfaceColor(Float(model, start + i * 16) / 128f, Float(model, start + i * 16 + 4) / 128f,
                        Float(model, start + i * 16 + 8) / 128f, Float(model, start + i * 16 + 12) / 128f);
                haveColors = true;
            }
            else if (address == 2 * count + 1 && format == ColourFormat)
            {
                // The retail's byte colours are unsigned in most blocks and signed in a few.
                bool unsignedColours = (command.Flag & UnsignedMarker) != 0;
                for (int i = 0; i < count; i++)
                    vertexColors[i] = new SurfaceColor(Byte(model[start + i * 4], unsignedColours) / 128f,
                        Byte(model[start + i * 4 + 1], unsignedColours) / 128f,
                        Byte(model[start + i * 4 + 2], unsignedColours) / 128f,
                        Byte(model[start + i * 4 + 3], unsignedColours) / 128f);
                haveColors = true;
            }
            else if (address == 4 * count + 1 && format == VectorFormat && group.Bones.Count > 0)
            {
                // The skin data: the bones the vertices are bound to and the weights they carry them with. Four bones
                // take two records per vertex, the four bone numbers in one and the four weights in the other; two
                // bones take one record, the two numbers and the two weights in it.
                if (records == 2 * count)
                {
                    for (int i = 0; i < count; i++)
                        for (int lane = 0; lane < BoneLanes; lane++)
                        {
                            bones[i * BoneLanes + lane] = (int)Word(model, start + i * 16 + lane * 4);
                            weights[i * BoneLanes + lane] = Float(model, start + (count + i) * 16 + lane * 4);
                        }
                }
                else if (records == count)
                    for (int i = 0; i < count; i++)
                    {
                        bones[i * BoneLanes] = (int)Word(model, start + i * 16);
                        bones[i * BoneLanes + 1] = (int)Word(model, start + i * 16 + 4);
                        weights[i * BoneLanes] = Float(model, start + i * 16 + 8);
                        weights[i * BoneLanes + 1] = Float(model, start + i * 16 + 12);
                    }
                else
                    throw new InvalidDataException($"The group {group.Name} holds a skin upload of {records} records for {count} vertices.");
            }
        }
        if (!haveColors) throw new InvalidDataException($"The group {group.Name} holds a packet without its colours.");

        // The strip: the triangle i is the vertices i, i + 1 and i + 2, with every other triangle's winding turned.
        // The retail normals follow that turning exactly, so the order of the corners is what tells the two apart.
        for (int i = 0; i + 2 < count; i++)
        {
            bool turn = i % 2 == 1;
            int a = turn ? i + 2 : i, b = i + 1, c = turn ? i : i + 2;
            var (uvA, uvB, uvC) = part.Texture.TriangleCoordinates(
                positions[a].W, textures[a].W,
                positions[b].W, textures[b].W,
                positions[c].W, textures[c].W);
            AddCorner(positions, textures, vertexColors, bones, weights, group.Bones, a, haveNormals, uvA, part);
            AddCorner(positions, textures, vertexColors, bones, weights, group.Bones, b, haveNormals, uvB, part);
            AddCorner(positions, textures, vertexColors, bones, weights, group.Bones, c, haveNormals, uvC, part);
        }
        return at;
    }

    /// <summary>A byte of a colour, read as the retail stores it.</summary>
    private static float Byte(byte value, bool unsignedValue) => unsignedValue ? value : value < 128 ? value : value - 256;

    /// <summary>The size of a record of an UNPACK command's format, or zero for a format the converter does not read.</summary>
    private static int RecordSize(int format) => format switch
    {
        VectorFormat => 16,
        ScalarFormat => 4,
        ColourFormat => 4,
        IndexFormat => 1,
        FaceFormat => 12,
        PatchFormat => 16,
        _ => 0,
    };

    /// <summary>The texture registers a group holds: the texture's own words and the clamp that folds its coordinates.</summary>
    private static Texture ParseTexture(byte[] model, int offset)
    {
        ulong tex0 = (ulong)(uint)Word(model, offset + 0x124) << 32 | (uint)Word(model, offset + 0x120);
        ulong clamp = (ulong)(uint)Word(model, offset + 0x134) << 32 | (uint)Word(model, offset + 0x130);
        return BuildTexture(tex0, clamp, 0);
    }

    /// <summary>
    /// The texture registers a material batch holds: the clamp and the texture registers it sends to the GS, in the
    /// absolute addresses the stream carries.
    /// </summary>
    /// <remarks>
    /// A material batch holds nine quadwords: the batch's own header, the tag that kicks the registers, the clamp, the
    /// texture registers, a second copy of them for the flip buffer, and the material's own colours. The clamp and the
    /// texture registers sit in the third and fourth quadword, each as the value in its first two words.
    /// </remarks>
    private static Texture ParseMaterial(byte[] model, int at)
    {
        ulong clamp = (ulong)(uint)Word(model, at + 36) << 32 | (uint)Word(model, at + 32);
        ulong tex0 = (ulong)(uint)Word(model, at + 52) << 32 | (uint)Word(model, at + 48);
        return BuildTexture(tex0, clamp, TextureAreaBase);
    }

    /// <summary>
    /// The texture a set of registers draws with: the format the sheet is read in, its size, the palette that colours
    /// it and the window it takes from the sheet.
    /// </summary>
    /// <param name="tex0">The texture registers.</param>
    /// <param name="clamp">The clamp that folds the texture coordinates into the window.</param>
    /// <param name="areaBase">The block the texture area starts at, which the addresses carry when they are absolute.</param>
    private static Texture BuildTexture(ulong tex0, ulong clamp, int areaBase)
    {
        int format = (int)(tex0 >> 20 & 0x1f);
        int bufferWidth = (int)(tex0 >> 14 & 0x1f);
        int width = 1 << (int)(tex0 >> 26 & 0xf);
        int height = 1 << (int)(tex0 >> 30 & 0xf);
        int block = (int)(tex0 & 0x3fff) - areaBase;
        int palette = (int)(tex0 >> 37 & 0x3fff) - areaBase;
        // A window whose low bound is a mask keeps a power of two window at the high bound and folds the coordinate
        // into it with that mask; any other window is the rectangle its two bounds name.
        int minu = (int)(clamp >> 4 & 0x3ff), maxu = (int)(clamp >> 14 & 0x3ff);
        int minv = (int)(clamp >> 24 & 0x3ff), maxv = (int)(clamp >> 34 & 0x3ff);
        bool maskU = IsMask(minu), maskV = IsMask(minv);
        int windowX = maskU ? maxu : minu, windowY = maskV ? maxv : minv;
        int windowWidth = maskU ? minu + 1 : maxu - minu + 1, windowHeight = maskV ? minv + 1 : maxv - minv + 1;
        // Six blocks on the disc name a window whose bounds are the other way round. The window then starts at the
        // high bound and is as wide as the low bound says, as a window of a mask would be.
        if (!maskU && maxu < minu) { windowX = maxu; windowWidth = minu + 1; }
        if (!maskV && maxv < minv) { windowY = maxv; windowHeight = minv + 1; }
        if (windowWidth <= 0 || windowHeight <= 0) throw new InvalidDataException($"a texture window of the model has no size (the clamp is 0x{clamp:x16} and the texture registers are 0x{tex0:x16}).");
        return new Texture
        {
            Format = format,
            BufferWidth = bufferWidth,
            Width = width,
            Height = height,
            Base = block,
            Palette = palette,
            WindowX = windowX,
            WindowY = windowY,
            WindowWidth = windowWidth,
            WindowHeight = windowHeight,
            MaskU = maskU ? minu : 0,
            MaskV = maskV ? minv : 0,
        };
    }

    /// <summary>Whether a window's low bound is a mask: a run of low bits, which the coordinate folds with.</summary>
    private static bool IsMask(int value) => value > 0 && (value & (value + 1)) == 0;

    /// <summary>A group's diffuse share (<see cref="Group.Diffuse"/>), the grey of its two material vectors' product.</summary>
    private static Vector3 Diffuse(byte[] model, int offset)
    {
        var share = new Vector3(
            Float(model, offset + MaterialDiffuse) * Float(model, offset + MaterialDiffuseScale),
            Float(model, offset + MaterialDiffuse + 4) * Float(model, offset + MaterialDiffuseScale + 4),
            Float(model, offset + MaterialDiffuse + 8) * Float(model, offset + MaterialDiffuseScale + 8));
        bool usable = float.IsFinite(share.X) && float.IsFinite(share.Y) && float.IsFinite(share.Z)
                      && share.X >= 0f && share.Y >= 0f && share.Z >= 0f && share.X + share.Y + share.Z > 0f && Math.Max(share.X, Math.Max(share.Y, share.Z)) < 4f;
        return usable ? share : Vector3.One;
    }

    /// <summary>One corner of a triangle: its position, its normal, its texture coordinate and its colour.</summary>
    private static void AddCorner(Vector4[] positions, Vector4[] textures, SurfaceColor[] vertexColors, int[] bones, float[] weights,
        IReadOnlyList<int> list, int corner, bool haveNormals, Vector2 uv, Part part)
    {
        var position = positions[corner];
        var texture = textures[corner];
        part.Vertices.Add(new Vector3(position.X, position.Y, position.Z));
        if (haveNormals)
        {
            var normal = new Vector3(texture.X, texture.Y, texture.Z);
            part.Normals.Add(normal.LengthSquared() > 0f ? Vector3.Normalize(normal) : normal);
        }
        part.Uv.Add(uv);
        part.Colors.Add(vertexColors[corner]);
        // The bone the vertex follows: the retail's own index names the block's list of bones, counted in fours.
        var names = new int[BoneLanes];
        var carried = new float[BoneLanes];
        float total = 0;
        for (int lane = 0; lane < BoneLanes; lane++)
        {
            int index = bones[corner * BoneLanes + lane];
            names[lane] = index == 0 ? 0 : Bone(list, index);
            carried[lane] = weights[corner * BoneLanes + lane];
            total += carried[lane];
        }
        // A block that binds its vertices to one bone alone writes no weights at all: the vertex follows that bone
        // wholly, and the block's own list of bones says which one.
        if (total == 0)
            for (int lane = 0; lane < BoneLanes; lane++)
                if (names[lane] != 0) { carried[lane] = 1f; break; }
        for (int lane = 0; lane < BoneLanes; lane++)
        {
            part.Bones.Add(names[lane]);
            part.Weights.Add(carried[lane]);
        }
    }

    /// <summary>
    /// The bone a per-vertex bone index names: the retail counts its indices from <see cref="BoneIndex"/> in fours,
    /// and each one names an entry of the block's own list of bones.
    /// </summary>
    private static int Bone(IReadOnlyList<int> list, int index)
    {
        if (index < BoneIndex || index % 4 != 0) throw new InvalidDataException($"A model names the bone {index}, which is not one of the retail's.");
        int slot = (index - BoneIndex) / 4;
        if (slot >= list.Count) throw new InvalidDataException($"A model names the bone {slot}, which its block does not hold.");
        return list[slot];
    }

    /// <summary>Four floats of a record.</summary>
    private static float Float(byte[] data, int at) => BitConverter.ToSingle(data.AsSpan(at, 4));

    /// <summary>A string that ends at its first zero byte.</summary>
    private static string Text(byte[] data, int offset)
    {
        int end = offset;
        while (end < data.Length && data[end] != 0) end++;
        return Encoding.ASCII.GetString(data, offset, end - offset);
    }

    /// <summary>A little-endian word.</summary>
    private static int Word(ReadOnlySpan<byte> data, int offset) =>
        data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24;

    /// <summary>Converts retail surfaces into a backend-free <see cref="PortableModel"/> preserving PS2 GS overbright vertex colours and CW front-face winding.</summary>
    /// <param name="culled">Whether the back faces are left out. The retail draws a map's faces from both sides (the opening's
    /// buildings show their walls from within), and a character's from the front only.</param>
    /// <param name="lit">
    /// Whether the surfaces the retail lights take the scene's lights. A map's blocks with normal indices are lit by the
    /// stage's point lights alone, never by its ambient or directional lights; where the stage places no point light
    /// they show their own colours, as the longplay's place 210 floor does (texel × colour, 872 s).
    /// </param>
    /// <param name="fogged">
    /// Whether the scene's fog covers the surfaces. The retail's camera fog covers the map; each actor is drawn with its
    /// own fog settings (ACT_setDrawEnv), which leave the longplay's distant soldiers at place 210 unfogged.
    /// </param>
    /// <param name="actor">
    /// Whether the surfaces are an actor's, lit as the retail's VU1 renderer lights a model: per vertex, in the values
    /// the screen shows, as texel × vertex colour × (ambient + Σ light × max(0, N·L)), clamped (the engine's vertex light).
    /// The engine's own lights work in linear light, where a 0.5 ambient shows 0.72 of the texel and three lights add far
    /// less than they do on the PS2. A map's lit blocks take the stage's point lights instead and keep the engine's lights.
    /// </param>
    public static PortableModel ToPortableModel(IReadOnlyList<Surface> surfaces, string texturePrefix = "", bool culled = true, bool lit = true, bool fogged = false, bool actor = true, string? lightSet = null, string blend = "opaque")
    {
        var list = new PortableSurface[surfaces.Count];
        for (int s = 0; s < surfaces.Count; s++)
        {
            var src = surfaces[s];
            int count = src.Vertices.Count;
            var positions = src.Vertices.ToArray();
            var normals = src.Normals.ToArray();
            var uvs = src.Uv.ToArray();
            bool vertexLit = actor && lit && !src.Unshaded && normals.Length == count;
            // The GS spreads a vertex colour across a polygon in the values the screen shows and multiplies the texel by
            // it there: the colours are given as display values, which the engine spreads as they are and decodes at
            // each pixel (the floor of the ruins' sunlit patch brightens in a straight ramp, longplay 1006.9 s).
            var floatColors = new Vector4[src.Colors.Count];
            for (int i = 0; i < src.Colors.Count; i++)
            {
                var c = src.Colors[i];
                floatColors[i] = new Vector4(c.R, c.G, c.B, c.A);
            }
            var bones = src.Bones.Count > 0 ? src.Bones.ToArray() : Array.Empty<int>();
            var weights = src.Weights.Count > 0 ? src.Weights.ToArray() : Array.Empty<float>();
            // PS2 strips emit right-handed CCW front faces; convert to CW front faces for backface culling.
            for (int i = 0; i + 2 < count; i += 3)
            {
                int b = i + 1, c = i + 2;
                (positions[b], positions[c]) = (positions[c], positions[b]);
                if (c < normals.Length) (normals[b], normals[c]) = (normals[c], normals[b]);
                if (c < uvs.Length) (uvs[b], uvs[c]) = (uvs[c], uvs[b]);
                if (c < floatColors.Length) (floatColors[b], floatColors[c]) = (floatColors[c], floatColors[b]);
                if (c * BoneLanes + 3 < bones.Length)
                {
                    for (int lane = 0; lane < BoneLanes; lane++)
                    {
                        (bones[b * BoneLanes + lane], bones[c * BoneLanes + lane]) = (bones[c * BoneLanes + lane], bones[b * BoneLanes + lane]);
                        (weights[b * BoneLanes + lane], weights[c * BoneLanes + lane]) = (weights[c * BoneLanes + lane], weights[b * BoneLanes + lane]);
                    }
                }
            }
            list[s] = new PortableSurface
            {
                TextureName = src.TextureName,
                Blend = blend,
                Unlit = src.Unshaded || !lit,
                Cull = culled && !src.TextureName.Contains("sky", StringComparison.OrdinalIgnoreCase) ? "back" : "none",
                Positions = positions,
                Normals = normals,
                LightNormals = vertexLit ? normals : null,
                LightDiffuse = vertexLit && src.Diffuse != Vector3.One ? src.Diffuse : null,
                LightSpecular = vertexLit && src.Specular != Vector3.Zero ? src.Specular : null,
                LightSpecularPower = src.SpecularPower,
                LightSpecularOwn = src.SpecularOwn,
                ReflectionWindow = vertexLit && src.ReflectionWindow != Vector4.Zero ? src.ReflectionWindow : null,
                // The engine's model path reflects the picture it draws with, at a window of it, where the retail
                // reflects a picture of its own: the share it adds is fitted to the longplay (see ReflectionFit).
                ReflectionStrength = src.ReflectionStrength * ReflectionFit,
                Uvs = uvs,
                WrapU = src.WrapU,
                WrapV = src.WrapV,
                // The retail's textures hold one picture each and the PS2 draws from it at every distance, so the
                // fences' thin wires stay drawn far off instead of fading into a mipmap.
                Mipmapped = false,
                Fogged = fogged,
                LightSet = lightSet,
                SoftEdge = src.SoftEdge > 0 ? PS2Gs.ExpandAlpha((byte)src.SoftEdge) / 255f : null,
                FloatColours = floatColors,
                DisplayColours = !vertexLit,
                Bones = bones,
                Weights = weights,
            };
        }
        return new PortableModel { TexturePrefix = texturePrefix, Surfaces = list };
    }

}
