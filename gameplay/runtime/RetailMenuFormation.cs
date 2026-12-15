// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The main menu's formation cubes (the retail's tskMenuTai and tskMenuTaiPointa): beside each member's window, a wire
/// cage two cells wide, three deep and two high over a blue floor, turned to the viewer, with the member's marker
/// standing on its place. Each cage is drawn through the menu's own camera, 4 units back with a field of 0.078
/// radians, at a scale of 0.077: almost flat. Its turn eases in from (−60°, −11.25°, 0) to (45°, 18°, 11.25°) and its
/// width grows from nothing, as the marker's does.
/// </summary>
public sealed class RetailMenuFormation
{
    /// <summary>
    /// A surface of the cage's floor or of its marker: its part, its picture ("" for none), its material's diffuse share
    /// (which colours the parallel lights) and its triangles' corners. The U.M.N.'s cube also names the picture its
    /// material reflects and the share of it the material adds.
    /// </summary>
    public sealed record Surface(string Part, string Picture, Vector3 Diffuse, Vector3[] Points, Vector3[] Normals, Vector2[] Uvs, string Reflection, float ReflectionStrength);

    private const float Scale = 0.077f, Eye = 4f, Field = 0.078f, Cell = 0.1875f;

    /// <summary>The places a marker can stand on: the centres of the floor's six cells (the executable's table at 0x4c36c0).</summary>
    private static readonly Vector3[] Places =
    {
        new(-0.1f, 0f, 0.21f), new(-0.1f, 0f, 0.02f), new(-0.1f, 0f, -0.17f), new(0.1f, 0f, 0.21f), new(0.1f, 0f, 0.02f), new(0.1f, 0f, -0.17f),
    };

    /// <summary>
    /// The parallel lights, three of 0.8 each, over the cage's ambient 0.5 and the marker's brown ambient (the first of the
    /// executable's three at 0x4c3790). A light of 1 shows the texel as it is, and the GS lets one brighten it to 255/128.
    /// </summary>
    private static readonly Vector3[] Lights = { Vector3.Normalize(new(1f, 1f, 0.5f)), Vector3.Normalize(new(-1f, 1f, 0f)), Vector3.Normalize(new(0f, 1f, -1f)) };

    private static readonly Vector3 CageAmbient = new(0.5f), MarkerAmbient = new(0.405f, 0.27f, 0.18f);

    private readonly Surface[] _surfaces;
    private readonly IReadOnlyDictionary<string, RasterImage> _pictures;
    private readonly List<PortableScreenPolygon> _polygons = new();

    public RetailMenuFormation(Surface[] surfaces, IReadOnlyDictionary<string, RasterImage> pictures)
    {
        _surfaces = surfaces;
        _pictures = pictures;
    }

    /// <summary>The cages' pictures, by name.</summary>
    public IReadOnlyDictionary<string, RasterImage> Pictures => _surfaces.Where(surface => surface.Picture.Length > 0 && _pictures.ContainsKey(surface.Picture))
        .DistinctBy(surface => surface.Picture).ToDictionary(surface => surface.Picture, surface => _pictures[surface.Picture], StringComparer.Ordinal);

    /// <summary>
    /// The screen's polygons of a cage for each of the members in <paramref name="places"/> (each member's place, 1 to 6,
    /// by the window it stands beside), <paramref name="steps"/> of the menu's 30 Hz steps after they came in, at
    /// <paramref name="depth"/>.
    /// </summary>
    public IReadOnlyList<PortableScreenPolygon> Polygons(IReadOnlyList<int> places, int steps, float depth)
    {
        _polygons.Clear();
        // The cage eases a tenth of the way to its turn each step, and its width a fifth of the way to its scale; the
        // marker's width and depth ease a fifth of the way to its own size.
        float Eased(float from, float to, float share) => to + (from - to) * MathF.Pow(1f - share, steps);
        var turn = Matrix4x4.CreateRotationX(Eased(-MathF.PI / 3f, MathF.PI / 4f, 0.1f))
            * Matrix4x4.CreateRotationY(Eased(-MathF.PI / 16f, MathF.PI / 10f, 0.1f))
            * Matrix4x4.CreateRotationZ(Eased(0f, MathF.PI / 16f, 0.1f));
        var widths = new Vector3(Eased(0f, Scale, 0.2f), Scale, Scale);
        float grown = Eased(0f, 1f, 0.2f);
        float focal = 224f / MathF.Tan(Field / 2f), across = focal * 512f / (448f * 4f / 3f);
        // The markers draw after every cage, as their tasks run after the cages'.
        var markers = new List<PortableScreenPolygon>();
        for (int slot = 0; slot < places.Count; slot++)
        {
            var place = new Vector3(0.28f, (1 - slot) * 1.08f + 0.1f, 0f);
            Vector3 World(Vector3 point) => (Vector3.Transform(point, turn) + place) * widths;
            // The 512-by-448 frame's point, carried to the screen layer's 320 by 224.
            Vector2 Seen(Vector3 point)
            {
                var at = World(point);
                float away = Eye - at.Z;
                return new Vector2((256f + across * at.X / away) * 320f / 512f, (224f - focal * at.Y / away) / 2f);
            }
            // The screen's polygons show texel times colour, so the light is the colour: the ambient, and the parallel
            // lights by the material's diffuse share (the marker's 1.23 drives its red past the GS's limit, so the
            // orange picture shows yellow, as the longplay's marker does at 2228 s).
            Vector4 Lit(Vector3 normal, Vector3 ambient, Vector3 diffuse)
            {
                var facing = Vector3.Normalize(Vector3.TransformNormal(normal, turn));
                float parallel = Lights.Sum(direction => 0.8f * MathF.Max(0f, Vector3.Dot(facing, direction)));
                var light = Vector3.Min(ambient + diffuse * parallel, new Vector3(255f / 128f));
                return new Vector4(light, 1f);
            }

            foreach (var surface in _surfaces.Where(surface => surface.Part == "floor"))
                for (int corner = 0; corner + 2 < surface.Points.Length; corner += 3)
                    _polygons.Add(Triangle(surface, corner, Seen, normal => Lit(normal, CageAmbient, surface.Diffuse), depth));

            // The cage: rows across the floor's front and back and every row across the top, runs front to back along
            // the floor's sides and every run along the top, and the twelve uprights. The floor's rows are light.
            Vector3 Corner(int i, int j, int k) => new(i * Cell - Cell, k * 2f * Cell, j * Cell - 0.253125f);
            // The lines' colours are the GS's own, untextured.
            const float Carried = 1f / 255f;
            var light = new Vector4(0x80 * Carried, 0xc0 * Carried, 0xc0 * Carried, 1f);
            var dark = new Vector4(0x40 * Carried, 0x80 * Carried, 0x80 * Carried, 1f);
            for (int k = 0; k < 2; k++)
            {
                for (int j = 0; j < 4; j++)
                    if (k == 1 || j is 0 or 3)
                        for (int i = 0; i < 2; i++) Line(Seen(Corner(i, j, k)), Seen(Corner(i + 1, j, k)), k == 0 ? light : dark, depth);
                for (int i = 0; i < 3; i++)
                    if (k == 1 || i != 1)
                        for (int j = 0; j < 3; j++) Line(Seen(Corner(i, j, k)), Seen(Corner(i, j + 1, k)), dark, depth);
            }
            for (int j = 0; j < 4; j++)
                for (int i = 0; i < 3; i++) Line(Seen(Corner(i, j, 0)), Seen(Corner(i, j, 1)), dark, depth);

            // The marker on the member's place, its triangles drawn farthest first.
            int standing = Math.Clamp(places[slot], 1, Places.Length) - 1;
            var size = new Vector3(grown, 1f, grown);
            var marker = new List<(float Far, PortableScreenPolygon Polygon)>();
            foreach (var surface in _surfaces.Where(surface => surface.Part == "marker"))
            {
                var moved = surface with { Points = surface.Points.Select(point => Places[standing] + point * size).ToArray() };
                for (int corner = 0; corner + 2 < moved.Points.Length; corner += 3)
                {
                    float far = -(World(moved.Points[corner]).Z + World(moved.Points[corner + 1]).Z + World(moved.Points[corner + 2]).Z);
                    // The untextured surface is the marker's shadow on the floor, facing down: the brown ambient alone.
                    var polygon = Triangle(moved, corner, Seen, normal => Lit(normal, MarkerAmbient, moved.Diffuse), depth);
                    marker.Add((moved.Picture.Length == 0 ? float.MaxValue : far, polygon));
                }
            }
            marker.Sort((p, q) => q.Far.CompareTo(p.Far));
            markers.AddRange(marker.Select(entry => entry.Polygon));
        }
        _polygons.AddRange(markers);
        return _polygons;
    }

    private static PortableScreenPolygon Triangle(Surface surface, int corner, Func<Vector3, Vector2> seen, Func<Vector3, Vector4> lit, float depth)
    {
        var points = new[] { seen(surface.Points[corner]), seen(surface.Points[corner + 1]), seen(surface.Points[corner + 2]) };
        var colours = new[] { lit(surface.Normals[corner]), lit(surface.Normals[corner + 1]), lit(surface.Normals[corner + 2]) };
        return surface.Picture.Length > 0
            ? new PortableScreenPolygon(points, colours, new[] { surface.Uvs[corner], surface.Uvs[corner + 1], surface.Uvs[corner + 2] }, surface.Picture, Depth: depth)
            : new PortableScreenPolygon(points, colours, Depth: depth);
    }

    /// <summary>A line of the cage, a texel of the 512-by-448 frame wide.</summary>
    private void Line(Vector2 from, Vector2 to, Vector4 colour, float depth)
    {
        var along = to - from;
        if (along.LengthSquared() < 1e-6f) return;
        var aside = Vector2.Normalize(new Vector2(-along.Y, along.X)) * new Vector2(320f / 512f, 0.5f) * 0.5f;
        _polygons.Add(new PortableScreenPolygon(new[] { from - aside, to - aside, from + aside, to + aside }, new[] { colour, colour, colour, colour }, Depth: depth));
    }
}
