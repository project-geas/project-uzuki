// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A map's collision and layout data: the map's <c>.id</c> file, the retail's undulation data. It holds the walk
/// floors the player walks on, the camera zones and floors, the locator groups and the record lists.
/// </summary>
/// <remarks>
/// The file starts with a header that gives the number of the walk floors, the camera floors and the locator groups
/// and the offsets of the four tables that follow it. Each walk floor is a mesh header that points at its own
/// vertices, its triangles and the attribute table the file shares. The fourth table holds the camera zones: the
/// mesh that says which of the place's cameras watches each part of the map.
/// </remarks>
public sealed class RetailUndu
{
    /// <summary>One walk floor: the vertices it is made of and the triangles that join them.</summary>
    public sealed class Floor
    {
        /// <summary>The floor's vertices, in the order the triangles name them.</summary>
        public Vector3[] Vertices { get; }
        /// <summary>The floor's triangles.</summary>
        public Triangle[] Triangles { get; }

        public Floor(Vector3[] vertices, Triangle[] triangles) => (Vertices, Triangles) = (vertices, triangles);
    }

    /// <summary>
    /// One triangle of a walk floor: the corners it joins, the triangles across its three edges (minus one where the
    /// edge is open), whether the player may walk on it, and the group of the map the triangle belongs to.
    /// </summary>
    public readonly record struct Triangle(int[] Corners, int[] Neighbours, bool Walkable, int Group, int Mark = 0);

    /// <summary>The walk floors of the map; the first is the one the player walks on unless a script names another.</summary>
    public IReadOnlyList<Floor> Floors { get; }

    /// <summary>
    /// The map's locator groups: the points a script places its actors at. Each group holds the points of one kind,
    /// the entrances among them.
    /// </summary>
    public IReadOnlyList<Locator[]> Groups { get; }

    /// <summary>A point a script places an actor at: where it stands and which way it faces.</summary>
    public readonly record struct Locator(float X, float Y, float Z, float Yaw);

    /// <summary>
    /// The map's camera zones: the mesh that says which of the place's cameras watches each part of the map. Each of
    /// its triangles names the camera that watches it, or none.
    /// </summary>
    public sealed class Zone
    {
        /// <summary>The zone mesh's vertices, in the order its triangles name them.</summary>
        public Vector3[] Vertices { get; }
        /// <summary>The zone's triangles: the corners each joins and the camera that watches it.</summary>
        public ZoneTriangle[] Triangles { get; }

        public Zone(Vector3[] vertices, ZoneTriangle[] triangles) => (Vertices, Triangles) = (vertices, triangles);
    }

    /// <summary>
    /// One triangle of a camera zone: the corners it joins and the camera that watches it. The camera is the one the
    /// stage script names that camera with; zero when the triangle names none.
    /// </summary>
    public readonly record struct ZoneTriangle(int[] Corners, int[] Neighbours, int Camera);

    /// <summary>The map's camera zones, when the map has them.</summary>
    public Zone? Zones { get; }

    /// <summary>
    /// The map's light zones: the mesh whose triangles say which light lights the characters that stand on them. Each
    /// triangle names one of the lights a script sets with <c>Runtime.setIdLightCol</c>, or none (zero), and the
    /// characters on a triangle that names none are lit by the stage's own light.
    /// </summary>
    public sealed class LightZone
    {
        /// <summary>The mesh's vertices, in the order its triangles name them.</summary>
        public Vector3[] Vertices { get; }
        /// <summary>The mesh's triangles: the corners each joins and the light it names.</summary>
        public LightTriangle[] Triangles { get; }

        public LightZone(Vector3[] vertices, LightTriangle[] triangles) => (Vertices, Triangles) = (vertices, triangles);
    }

    /// <summary>One triangle of the light zones: the corners it joins and the light it names (zero for the stage's own).</summary>
    public readonly record struct LightTriangle(int[] Corners, int Light);

    /// <summary>
    /// The map's light zones. The retail reads them (UnduDataGetHeader(0x306, 0x8000)) from the fourth table's seventh
    /// group, and a map whose group holds no mesh is read from its first walk floor instead.
    /// </summary>
    public LightZone? Lights { get; }

    /// <summary>
    /// One of a map's camera floors: the ground one of the place's cameras watches. The camera is the one the stage
    /// script names that camera with.
    /// </summary>
    /// <param name="Camera">The number the stage script names that camera with.</param>
    /// <param name="Height">How high the floor's ground lies.</param>
    /// <param name="MinX">The floor's western edge.</param>
    /// <param name="MaxX">The floor's eastern edge.</param>
    /// <param name="MinZ">The floor's northern edge.</param>
    /// <param name="MaxZ">The floor's southern edge.</param>
    public readonly record struct CameraArea(int Camera, float Height, float MinX, float MaxX, float MinZ, float MaxZ);

    /// <summary>The camera floors of the map: the ground each of the place's cameras watches.</summary>
    public IReadOnlyList<CameraArea> Areas { get; }

    /// <param name="data">The map's collision data, as the disc holds it.</param>
    public RetailUndu(byte[] data)
    {
        if (data.Length < 20) throw new InvalidDataException("The map's collision data is too short to hold a header.");
        byte kind = data[0];
        if (kind != 2 && kind != 0x82) throw new InvalidDataException($"The map's collision data is of the kind {kind}, which the retail does not read.");
        int floors = data[1];
        int direct = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        var held = new List<Floor>(floors);
        for (int index = 0; index < floors; index++) held.Add(ReadFloor(data, direct + index * 20));
        Floors = held;

        int groups = data[3];
        int table = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0xC));
        var points = new List<Locator[]>(groups);
        for (int index = 0; index < groups; index++)
        {
            int at = table + index * 8;
            int count = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(at + 2));
            int locators = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 4));
            var group = new Locator[count];
            for (int locator = 0; locator < count; locator++)
            {
                int point = locators + locator * 16;
                group[locator] = new(BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(point)),
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(point + 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(point + 8)),
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(point + 12)));
            }
            points.Add(group);
        }
        Groups = points;

        // The camera zones: the mesh that says which of the place's cameras watches each part of the map. The retail
        // reads it with UnduDataGetHeader(0x302, 0x8000), which walks the file's fourth table to its third group.
        Zones = ReadZones(data);
        Lights = ReadLights(data, floors > 0 ? direct : -1);

        // The camera floors: each is a rectangle of ground that one of the place's cameras watches. The number the
        // table gives it is the one the stage script names that camera with.
        int areas = data[2];
        int areaTable = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        var watched = new List<CameraArea>(areas);
        for (int index = 0; index < areas; index++)
        {
            int at = areaTable + index * 20;
            int number = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + 2));
            int vertices = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 4));
            int normals = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 8));
            var corners = new Vector3[(normals - vertices) / 12];
            for (int corner = 0; corner < corners.Length; corner++)
            {
                int point = vertices + corner * 12;
                corners[corner] = new(BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(point)),
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(point + 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(point + 8)));
            }
            if (corners.Length == 0) continue;
            float minX = corners[0].X, maxX = corners[0].X, minZ = corners[0].Z, maxZ = corners[0].Z;
            foreach (var corner in corners)
            {
                minX = MathF.Min(minX, corner.X); maxX = MathF.Max(maxX, corner.X);
                minZ = MathF.Min(minZ, corner.Z); maxZ = MathF.Max(maxZ, corner.Z);
            }
            watched.Add(new CameraArea(number, corners[0].Y, minX, maxX, minZ, maxZ));
        }
        Areas = watched;
    }

    /// <summary>A mesh of the map's data: its triangles and the places they are held.</summary>
    private readonly record struct Mesh(int Triangles, int VerticesAt, int NormalsAt, int TrianglesAt, int AttributesAt);

    /// <summary>One walk floor: the mesh header gives its vertices, its triangles and the attribute table they share.</summary>
    private static Floor ReadFloor(byte[] data, int at)
    {
        var mesh = ReadMesh(data, at);
        var vertices = ReadVertices(data, mesh);
        var faces = new Triangle[mesh.Triangles];
        for (int index = 0; index < faces.Length; index++)
        {
            int triangle = mesh.TrianglesAt + index * 24;
            int attribute = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(mesh.AttributesAt + 8 * BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(triangle))));
            var corners = new int[3];
            for (int corner = 0; corner < 3; corner++)
                corners[corner] = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(triangle + 8 + corner * 2)) / 12;
            var neighbours = new int[3];
            for (int edge = 0; edge < 3; edge++)
            {
                int across = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(triangle + 0x10 + edge * 2));
                neighbours[edge] = across < 0 ? -1 : across / 24;
            }
            // The low three bits of the attribute are the wall bits: a triangle that has all of them is a wall the
            // player cannot walk on. The five bits above them are the group of the map the triangle belongs to: the
            // retail's engine reads that group from the triangle the player stands on and asks the place's script
            // that the player has entered it, giving it the group less one.
            int group = (attribute >> 8) & 0x1f;
            // The byte above them marks a ladder's floor: 0x10 to 0x1f the foot of ladder 0 to 15, 0x20 to 0x23 the
            // floor a ladder is left onto, by the direction it is left in (Ready_Ladder, Get_Arrival).
            faces[index] = new(corners, neighbours, (attribute & 7) != 7, group, (attribute >> 16) & 0xff);
        }
        return new(vertices, faces);
    }

    /// <summary>
    /// The camera zones of the map. The retail reads them from the fourth table of the file: a list of groups, each
    /// of a number of meshes, and the camera zones are the third group's first mesh.
    /// </summary>
    private static Zone? ReadZones(byte[] data)
    {
        if (data.Length < 0x14) return null;
        int table = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x10));
        if (table <= 0) return null;
        int node = table;
        // The retail walks two groups into the table, and gives up when a group has no meshes.
        for (int level = 2; level > 0; level--)
        {
            node += 8;
            if (node + 8 > data.Length) return null;
            if (BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(node)) < 0) return null;
        }
        int at = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(node + 4));
        if (at <= 0 || at + 20 > data.Length) return null;

        var mesh = ReadMesh(data, at);
        var vertices = ReadVertices(data, mesh);
        var faces = new ZoneTriangle[mesh.Triangles];
        for (int index = 0; index < faces.Length; index++)
        {
            int triangle = mesh.TrianglesAt + index * 24;
            int attribute = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(mesh.AttributesAt + 8 * BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(triangle))));
            var corners = new int[3];
            for (int corner = 0; corner < 3; corner++)
                corners[corner] = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(triangle + 8 + corner * 2)) / 12;
            var neighbours = new int[3];
            for (int edge = 0; edge < 3; edge++)
            {
                int across = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(triangle + 0x10 + edge * 2));
                neighbours[edge] = across < 0 ? -1 : across / 24;
            }
            // The camera a triangle is watched by is in its attribute: the zone bits tell whether the triangle is
            // watched at all, and the seven bits above them name the camera that watches it.
            int camera = (attribute & 0x38000000) == 0x20000000 ? ((attribute >> 20) & 0x7f) + 1 : 0;
            faces[index] = new(corners, neighbours, camera);
        }
        return new(vertices, faces);
    }

    /// <summary>
    /// The light zones of the map: the first mesh of the fourth table's seventh group, or the first walk floor
    /// (<paramref name="floor"/>, the place of its mesh header) when that group holds none. A triangle names a light when
    /// its attribute's kind bits (0xe000) are 0x6000, the light then in the five bits above the wall bits.
    /// </summary>
    private static LightZone? ReadLights(byte[] data, int floor)
    {
        int at = -1;
        int table = data.Length >= 0x14 ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x10)) : 0;
        if (table > 0)
        {
            // The retail walks six groups into the table, and gives up when it ends first.
            int node = table;
            bool reached = true;
            for (int group = 0; group <= 6; group++, node += 8)
                if (node + 8 > data.Length || BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(node)) < 0) { reached = false; break; }
            node -= 8;
            if (reached && BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(node)) > 0) at = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(node + 4));
        }
        if (at <= 0 || at + 20 > data.Length) at = floor;
        if (at <= 0 || at + 20 > data.Length) return null;
        var mesh = ReadMesh(data, at);
        var vertices = ReadVertices(data, mesh);
        var faces = new LightTriangle[mesh.Triangles];
        for (int index = 0; index < faces.Length; index++)
        {
            int triangle = mesh.TrianglesAt + index * 24;
            int attribute = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(mesh.AttributesAt + 8 * BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(triangle))));
            var corners = new int[3];
            for (int corner = 0; corner < 3; corner++)
                corners[corner] = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(triangle + 8 + corner * 2)) / 12;
            faces[index] = new(corners, (attribute & 0xe000) == 0x6000 ? (attribute >> 8) & 0x1f : 0);
        }
        return new(vertices, faces);
    }

    /// <summary>The mesh header of a map's data: the triangles it holds and the places they are held.</summary>
    private static Mesh ReadMesh(byte[] data, int at) => new(
        BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(at)),
        BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 4)),
        BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 8)),
        BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 12)),
        BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 16)));

    /// <summary>The vertices of a mesh, in the order its triangles name them.</summary>
    private static Vector3[] ReadVertices(byte[] data, Mesh mesh)
    {
        var vertices = new Vector3[(mesh.NormalsAt - mesh.VerticesAt) / 12];
        for (int index = 0; index < vertices.Length; index++)
        {
            int corner = mesh.VerticesAt + index * 12;
            vertices[index] = new(BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(corner)),
                BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(corner + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(corner + 8)));
        }
        return vertices;
    }
}
