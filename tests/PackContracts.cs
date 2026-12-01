// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Wol.Games.Saga.Installation;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the packing of a model that needs more surfaces than a mesh holds: that the geometry of the model is the
/// same, that the windows it is drawn with are packed side by side in one picture, and that the model's own
/// coordinates are moved into the place each window has in it. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class PackContracts : Node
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

            // The map that needs more surfaces than a mesh holds: two of its pictures are packed into one.
            var map = RetailModel.Convert(ArxArchive.Extract(archive.Read("map/MC_GNK04.lex")), normals);
            var sheet = new RetailSheet(ArxArchive.Extract(archive.Read("map/MC_GNK04.xtx")), GodotInstallHost.Instance);
            if (map.Surfaces.Count <= RetailModel.MaxMeshSurfaces) throw new InvalidOperationException("The map should need more surfaces than a mesh holds.");
            var before = Own(map.Surfaces);
            var pictures = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
            var packed = RetailModel.Packed(map.Surfaces, sheet, pictures);
            if (packed.Count > RetailModel.MaxMeshSurfaces) throw new InvalidOperationException("The packed map still needs more surfaces than a mesh holds.");
            if (packed.Count != map.Surfaces.Count - 1) throw new InvalidOperationException("The map should have lost one surface to the packing.");
            CheckGeometry(before, packed);
            // The two surfaces that are drawn in one are drawn with one picture that holds both their windows, and each
            // of them is drawn with the place its own window has in it.
            var together = packed.First(surface => surface.TextureName.StartsWith("pair", StringComparison.Ordinal));
            if (!pictures.TryGetValue(together.TextureName, out var picture)) throw new InvalidOperationException("The packed surface has no picture of its own.");
            var first = before.First(surface => Same(together, surface, 0));
            var second = before.First(surface => Same(together, surface, first.Vertices));
            if (first.TextureName == second.TextureName) throw new InvalidOperationException("The packed surfaces should draw different pictures.");
            float width = picture.Width, height = picture.Height;
            if (width != first.Window + second.Window) throw new InvalidOperationException("The packed picture should hold both windows side by side.");
            if (height != Math.Max(first.Height, second.Height)) throw new InvalidOperationException("The packed picture should be as tall as the taller of the windows.");
            // The first of the two is drawn with the left of the picture, and the second with the right of it.
            Coordinates(together, first, 0, 0, width, height);
            Coordinates(together, second, first.Vertices, first.Window, width, height);

            // The actor that needs more surfaces than a mesh holds: the windows of a group are packed into one picture,
            // and the group is drawn in one surface, so that it can still be shown or hidden on its own.
            var actor = RetailModel.Convert(ArxArchive.Extract(archive.Read("enemy/boss/boss_005.lex")), normals, apart: true);
            var actorSheet = new RetailSheet(ArxArchive.Extract(archive.Read("enemy/boss/boss_005.xtx")), GodotInstallHost.Instance);
            if (actor.Surfaces.Count <= RetailModel.MaxMeshSurfaces) throw new InvalidOperationException("The actor should need more surfaces than a mesh holds.");
            var actorBefore = Own(actor.Surfaces);
            var actorPictures = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
            var actorPacked = RetailModel.Packed(actor.Surfaces, actorSheet, actorPictures);
            if (actorPacked.Count > RetailModel.MaxMeshSurfaces) throw new InvalidOperationException("The packed actor still needs more surfaces than a mesh holds.");
            CheckGeometry(actorBefore, actorPacked);
            // Every group of the actor is drawn in one surface, and the surface names the group it draws.
            var groups = new Dictionary<int, List<RetailModel.Surface>>();
            foreach (var surface in actor.Surfaces)
            {
                if (!groups.TryGetValue(surface.Group, out var list)) groups[surface.Group] = list = [];
                list.Add(surface);
            }
            foreach (var surface in actorPacked)
            {
                if (!groups.TryGetValue(surface.Group, out var list)) throw new InvalidOperationException("A packed surface names a group the actor does not hold.");
                int vertices = 0;
                foreach (var part in list) vertices += part.Vertices.Count;
                if (surface.Vertices.Count != vertices) throw new InvalidOperationException("A packed surface does not draw the whole of its group.");
                foreach (var coordinate in surface.Uv)
                    if (coordinate.X < 0 || coordinate.X > 1 || coordinate.Y < 0 || coordinate.Y > 1)
                        throw new InvalidOperationException("A coordinate of a packed surface lies outside its picture.");
                if (surface.TextureName.StartsWith("group", StringComparison.Ordinal) && !actorPictures.ContainsKey(surface.TextureName))
                    throw new InvalidOperationException("A packed surface has no picture of its own.");
            }
            if (actorPacked.Count != groups.Count) throw new InvalidOperationException($"The actor should be drawn in {groups.Count} surfaces, not {actorPacked.Count}.");

            GD.Print($"PACK_CONTRACTS_OK: the map is drawn in {packed.Count} surfaces and the actor in {actorPacked.Count}, with the geometry of both the same");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("PACK_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>What a surface of a model holds before it is packed: its own coordinates and the window it is drawn with.</summary>
    private sealed record Surface(string TextureName, int Group, int Vertices, System.Numerics.Vector2[] Uv, float Window, float Height, System.Numerics.Vector3[] Points);

    /// <summary>The surfaces of a model as they are before the packing moves their coordinates.</summary>
    private static List<Surface> Own(IReadOnlyList<RetailModel.Surface> surfaces)
    {
        var own = new List<Surface>();
        foreach (var surface in surfaces)
            own.Add(new Surface(surface.TextureName, surface.Group, surface.Vertices.Count, surface.Uv.ToArray(),
                surface.Texture.WindowWidth, surface.Texture.WindowHeight, surface.Vertices.ToArray()));
        return own;
    }

    /// <summary>That the model is drawn with the same triangles as it was before the packing.</summary>
    private static void CheckGeometry(IReadOnlyList<Surface> before, IReadOnlyList<RetailModel.Surface> after)
    {
        int triangles = 0;
        foreach (var surface in before) triangles += surface.Vertices / 3;
        int packed = 0;
        foreach (var surface in after) packed += surface.Vertices.Count / 3;
        if (packed != triangles) throw new InvalidOperationException("The packed model holds other triangles than the model it was packed from.");
        foreach (var surface in after)
            if (surface.Vertices.Count % 3 != 0) throw new InvalidOperationException("A packed surface does not hold whole triangles.");
    }

    /// <summary>That the packed surface draws the vertices of the surface it was packed with, from its own first.</summary>
    private static bool Same(RetailModel.Surface packed, Surface surface, int at)
    {
        if (at + surface.Vertices > packed.Vertices.Count) return false;
        for (int index = 0; index < surface.Vertices; index++)
            if (System.Numerics.Vector3.Distance(packed.Vertices[at + index], surface.Points[index]) > 0.0001f) return false;
        return true;
    }

    /// <summary>
    /// That the coordinates of a surface are moved into the place its window has in the packed picture: the window of
    /// the surface that is drawn first lies at the left of the picture, and the one after it beside it.
    /// </summary>
    private static void Coordinates(RetailModel.Surface packed, Surface surface, int at, float offset, float width, float height)
    {
        for (int index = 0; index < surface.Uv.Length; index++)
        {
            var own = surface.Uv[index];
            var moved = packed.Uv[at + index];
            // The model's own coordinates are drawn in the window, which the packed picture holds at its own place.
            float u = offset + own.X * surface.Window;
            float v = own.Y * surface.Height;
            if (Math.Abs(moved.X * width - u) > 0.001f || Math.Abs(moved.Y * height - v) > 0.001f)
                throw new InvalidOperationException("A coordinate of a packed surface does not lie in the place its window has in the picture.");
        }
    }
}
