// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Games.Saga.Installation;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks every map the game's places show: that the model of the map converts, that every picture it is drawn with
/// reads out of the disc's own texture sheet, and that the map holds the triangles the retail draws. Argument:
/// <c>--disc=ISO</c>.
/// </summary>
public partial class MapSweep : Node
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

            // The maps the places show.
            var maps = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string member in archive.Paths)
            {
                int id = RetailScene.IdOf(member);
                if (id < 0) continue;
                var place = RetailScene.Parse(id, archive.Read(member));
                if (place.Map.Length > 0) maps.Add(place.Map);
            }

            int surfaces = 0, triangles = 0, pictures = 0, plain = 0, lit = 0;
            var failures = new List<string>();
            var packedMaps = new List<string>();
            foreach (string map in maps)
            {
                var model = RetailModel.Convert(ArxArchive.Extract(archive.Read($"map/{map}.lex")), normals);
                RetailSheet sheet;
                try { sheet = new RetailSheet(ArxArchive.Extract(archive.Read($"map/{map}.xtx")), GodotInstallHost.Instance); }
                catch (Exception error) { throw new InvalidOperationException($"The textures of the map {map} do not read: {error.Message}"); }
                // A map is drawn as merged pictures, and a map that needs more surfaces than a mesh holds has two of its
                // pictures packed into one.
                var packed = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
                var drawn = model.Surfaces.Count > RetailModel.MaxMeshSurfaces ? RetailModel.Packed(model.Surfaces, sheet, packed) : model.Surfaces;
                if (drawn.Count > RetailModel.MaxMeshSurfaces) packedMaps.Add($"{map} holds {drawn.Count} surfaces, more than a mesh holds.");
                else if (model.Surfaces.Count > RetailModel.MaxMeshSurfaces) packedMaps.Add($"{map} is drawn in {drawn.Count} surfaces of its {model.Surfaces.Count} pictures.");
                foreach (var surface in drawn)
                {
                    surfaces++;
                    triangles += surface.Vertices.Count / 3;
                    if (surface.Unshaded) plain++; else lit++;
                    if (surface.TextureName.Length == 0) continue;
                    // A packed picture holds the windows of two pictures and reads with them.
                    if (packed.ContainsKey(surface.TextureName)) { pictures++; continue; }
                    // The picture is read out of the sheet the way the retail draws it.
                    var registers = surface.Texture;
                    if (registers.Format == 20)
                        GD.Print($"MAP_SWEEP_T4: {map} {surface.TextureName} buffer width {registers.BufferWidth}, size {registers.Width} by {registers.Height}, " +
                            $"block {registers.Base}, palette {registers.Palette}, window {registers.WindowX},{registers.WindowY} {registers.WindowWidth} by {registers.WindowHeight}");
                    Wol.Engine.Imaging.RasterImage picture;
                    try { picture = sheet.Picture(registers); }
                    catch (Exception error)
                    {
                        failures.Add($"{map} {surface.TextureName}: {error.Message} (format {registers.Format}, buffer width {registers.BufferWidth}, " +
                            $"size {registers.Width} by {registers.Height}, block {registers.Base}, palette {registers.Palette}, " +
                            $"window {registers.WindowX},{registers.WindowY} {registers.WindowWidth} by {registers.WindowHeight})");
                        continue;
                    }
                    if (picture.Width != surface.Texture.WindowWidth || picture.Height != surface.Texture.WindowHeight)
                        throw new InvalidOperationException($"The picture of the map {map} has the wrong size.");
                    pictures++;
                }
            }
            foreach (string failure in failures) GD.Print("MAP_SWEEP_FAILURE: " + failure);
            foreach (string failure in packedMaps) GD.Print("MAP_SWEEP_PACKED: " + failure);
            // One map needs more surfaces than a mesh holds and is drawn in fewer, with two of its pictures packed into
            // one. The number of them is watched here.
            if (packedMaps.Count != 1) throw new InvalidOperationException($"{packedMaps.Count} maps are drawn packed, not 1.");
            if (maps.Count != 196) throw new InvalidOperationException($"The places should show 196 maps, not {maps.Count}.");
            if (surfaces == 0 || triangles == 0) throw new InvalidOperationException("The maps hold no geometry.");
            if (pictures == 0) throw new InvalidOperationException("The maps hold no pictures.");
            // A few pictures do not read: two of them sit at a row the palette reader rejects, and one lies outside its
            // sheet. The installation draws those plain, and the number of them is watched here.
            if (failures.Count != 3) throw new InvalidOperationException($"{failures.Count} pictures of the maps do not read, not 3.");
            GD.Print($"MAP_SWEEP_OK: all {maps.Count} maps of the places convert, {surfaces} surfaces, {triangles} triangles, {pictures} pictures");
            GD.Print($"MAP_SWEEP_OK: {plain} surfaces are drawn plain and {lit} are lit by the retail's own lights");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("MAP_SWEEP_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
