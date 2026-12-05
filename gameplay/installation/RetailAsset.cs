// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A model of the retail game as the installation holds it: the surfaces the engine draws it in. A map of the field is
/// such a model, and so is a character the player meets. The pictures the surfaces are drawn with are installed beside
/// it, one file each.
/// </summary>
/// <remarks>
/// The file holds the model's name, its skin joints and its sphere and, for every surface, the name of its picture, whether the retail draws it
/// plain, the group of the retail's model the surface belongs to — or none, when the surface draws several groups at
/// once — and the vertices, texture coordinates, colours and normals of its triangles. A surface without normals of
/// its own is lit by the faces' own, as the retail draws it.
/// The file is deflated: a model's vertices hold little that compresses, but the file is a third of the size the
/// retail's own model file has.
/// </remarks>
public sealed class RetailAsset
{
    /// <summary>The file's magic, 'XSGM'.</summary>
    public const string Magic = "XSGM";

    /// <summary>The version of the file the installation writes.</summary>
    public const byte Version = 10;

    /// <summary>The group number that means the surface draws no group of the retail's own.</summary>
    private const ushort NoGroup = ushort.MaxValue;

    /// <summary>The model's name, as the retail names it ("MC_VOK21", "kosmos1").</summary>
    public string Name { get; }

    /// <summary>
    /// The number of skin joints the model holds: the joints its vertices are bound to, which are the links of the
    /// character's chains. Zero for a model that is not skinned, such as a map.
    /// </summary>
    public int Samples { get; }

    /// <summary>The sphere the retail gives the model (<see cref="RetailModel.Model.Bounds"/>): centre, then radius.</summary>
    public Vector4 Bounds { get; init; }

    /// <summary>The surfaces the model is drawn in.</summary>
    public IReadOnlyList<RetailModel.Surface> Surfaces { get; }

    public RetailAsset(string name, IReadOnlyList<RetailModel.Surface> surfaces, int samples = 0)
    {
        Name = name;
        Surfaces = surfaces;
        Samples = samples;
    }

    /// <summary>
    /// Reads a model the installation holds.
    /// </summary>
    /// <param name="file">The model's file. It is deflated, and the caller keeps it open.</param>
    public static RetailAsset Read(Stream file)
    {
        using var deflate = new DeflateStream(file, CompressionMode.Decompress, true);
        using var reader = new BinaryReader(deflate);
        byte[] magic = reader.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != 'X' || magic[1] != 'S' || magic[2] != 'G' || magic[3] != 'M')
            throw new InvalidDataException("The installed model is not a model file.");
        if (reader.ReadByte() != Version) throw new InvalidDataException("The installed model is of another version.");
        string name = reader.ReadString();
        int samples = reader.ReadInt32();
        if (samples < 0) throw new InvalidDataException("The installed model holds a negative number of skin joints.");
        var bounds = new Vector4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        int count = reader.ReadInt32();
        if (count < 0) throw new InvalidDataException("The installed model holds a negative number of surfaces.");
        var surfaces = new List<RetailModel.Surface>();
        for (int index = 0; index < count; index++)
        {
            string texture = reader.ReadString();
            // The surface's flags: unshaded, then whether its picture repeats across it horizontally and vertically, then
            // whether its edge is soft, whose reference follows, then whether it has a specular colour, which follows, then
            // the power its L·R is raised to, then whether its highlights keep their own strength (32), then whether it adds a reflection, whose window in its picture
            // and strength follow.
            int flags = reader.ReadByte();
            int softEdge = (flags & 8) != 0 ? reader.ReadByte() : 0;
            var specular = (flags & 16) != 0 ? new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()) : Vector3.Zero;
            int power = (flags & 16) != 0 ? reader.ReadUInt16() : 2;
            var reflection = (flags & 64) != 0 ? new Vector4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()) : Vector4.Zero;
            float reflects = (flags & 64) != 0 ? reader.ReadSingle() : 0f;
            bool unshaded = (flags & 1) != 0;
            int named = reader.ReadUInt16();
            int group = named == NoGroup ? RetailModel.NoGroup : named;
            // The share of the directional lights the surface takes on each channel.
            var diffuse = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            int vertices = reader.ReadInt32();
            if (vertices < 0) throw new InvalidDataException("The installed model holds a negative number of vertices.");
            var surface = new RetailModel.Surface { TextureName = texture, Unshaded = unshaded, Diffuse = diffuse, Group = group, WrapU = (flags & 2) != 0, WrapV = (flags & 4) != 0, SoftEdge = softEdge, Specular = specular, SpecularPower = power, SpecularOwn = (flags & 32) != 0, ReflectionWindow = reflection, ReflectionStrength = reflects };
            for (int i = 0; i < vertices; i++)
                surface.Vertices.Add(new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
            for (int i = 0; i < vertices; i++)
                surface.Uv.Add(new Vector2(reader.ReadSingle(), reader.ReadSingle()));
            for (int i = 0; i < vertices; i++)
                surface.Colors.Add(Colour(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte()));
            if (reader.ReadByte() != 0)
                for (int i = 0; i < vertices; i++)
                    surface.Normals.Add(new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
            // A skinned surface carries the joint each of its vertices follows and the weight it follows it with.
            if (reader.ReadByte() != 0)
            {
                for (int i = 0; i < vertices * RetailModel.BoneLanes; i++) surface.Bones.Add(reader.ReadInt32());
                for (int i = 0; i < vertices * RetailModel.BoneLanes; i++) surface.Weights.Add(reader.ReadSingle());
                if (surface.Bones.Count != vertices * RetailModel.BoneLanes)
                    throw new InvalidDataException("The installed model's bones do not go with its vertices.");
            }
            surfaces.Add(surface);
        }
        return new RetailAsset(name, surfaces, samples) { Bounds = bounds };
    }

    /// <summary>
    /// Writes a model into the installation.
    /// </summary>
    /// <param name="file">The model's file. It is deflated, and the caller keeps it open.</param>
    public void Write(Stream file)
    {
        using var deflate = new DeflateStream(file, CompressionLevel.Optimal, true);
        using var writer = new BinaryWriter(deflate);
        writer.Write(new byte[] { (byte)'X', (byte)'S', (byte)'G', (byte)'M' });
        writer.Write(Version);
        writer.Write(Name);
        writer.Write(Samples);
        writer.Write(Bounds.X); writer.Write(Bounds.Y); writer.Write(Bounds.Z); writer.Write(Bounds.W);
        writer.Write(Surfaces.Count);
        foreach (var surface in Surfaces)
        {
            writer.Write(surface.TextureName);
            writer.Write((byte)((surface.Unshaded ? 1 : 0) | (surface.WrapU ? 2 : 0) | (surface.WrapV ? 4 : 0) | (surface.SoftEdge > 0 ? 8 : 0) | (surface.Specular != Vector3.Zero ? 16 : 0) | (surface.SpecularOwn ? 32 : 0) | (surface.ReflectionWindow != Vector4.Zero ? 64 : 0)));
            if (surface.SoftEdge > 0) writer.Write((byte)surface.SoftEdge);
            if (surface.Specular != Vector3.Zero) { writer.Write(surface.Specular.X); writer.Write(surface.Specular.Y); writer.Write(surface.Specular.Z); writer.Write((ushort)surface.SpecularPower); }
            if (surface.ReflectionWindow != Vector4.Zero)
            {
                writer.Write(surface.ReflectionWindow.X); writer.Write(surface.ReflectionWindow.Y); writer.Write(surface.ReflectionWindow.Z); writer.Write(surface.ReflectionWindow.W);
                writer.Write(surface.ReflectionStrength);
            }
            if (surface.Group == RetailModel.NoGroup) writer.Write(NoGroup);
            else
            {
                if (surface.Group is < 0 or > ushort.MaxValue)
                    throw new InvalidDataException($"The model holds a group the installation cannot name: {surface.Group}.");
                writer.Write((ushort)surface.Group);
            }
            writer.Write(surface.Diffuse.X); writer.Write(surface.Diffuse.Y); writer.Write(surface.Diffuse.Z);
            writer.Write(surface.Vertices.Count);
            foreach (var vertex in surface.Vertices) { writer.Write(vertex.X); writer.Write(vertex.Y); writer.Write(vertex.Z); }
            foreach (var uv in surface.Uv) { writer.Write(uv.X); writer.Write(uv.Y); }
            foreach (var color in surface.Colors) { writer.Write(Byte(color.R)); writer.Write(Byte(color.G)); writer.Write(Byte(color.B)); writer.Write(Byte(color.A)); }
            writer.Write((byte)(surface.Normals.Count > 0 ? 1 : 0));
            foreach (var normal in surface.Normals) { writer.Write(normal.X); writer.Write(normal.Y); writer.Write(normal.Z); }
            writer.Write((byte)(surface.Bones.Count > 0 ? 1 : 0));
            foreach (var bone in surface.Bones) writer.Write(bone);
            foreach (var weight in surface.Weights) writer.Write(weight);
        }
    }

    /// <summary>
    /// A colour of the retail, which runs from 0 to 128 for white: the byte the installation keeps is that value.
    /// </summary>
    private static byte Byte(float value) => (byte)Math.Clamp(MathF.Round(value * 128f), 0f, 255f);

    /// <summary>A colour read back from the installation.</summary>
    private static RetailModel.SurfaceColor Colour(byte r, byte g, byte b, byte a) => new(r / 128f, g / 128f, b / 128f, a / 128f);
}
