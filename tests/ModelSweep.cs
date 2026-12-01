// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks that every model the disc holds converts to the engine's format, and that the map blocks which carry the
/// retail's per-vertex normal indices come out lit, with the normals of the retail's own table. Argument:
/// <c>--disc=ISO</c>.
/// </summary>
public partial class ModelSweep : Node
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

            // Every model on the disc converts: the map layout, the float layout, the merged upload of the oldest
            // files and the material batches that switch a block's texture in the middle of it.
            int models = 0, maps = 0, lit = 0, parts = 0, triangles = 0;
            foreach (var member in archive.Paths)
            {
                if (!member.EndsWith(".lex", StringComparison.Ordinal)) continue;
                byte[] raw;
                try { raw = ArxArchive.Extract(archive.Read(member)); }
                catch (Exception error) { throw new InvalidOperationException($"The model {member} does not open: {error.Message}"); }
                if (raw.Length < 0xb0 || raw[0] != 'l' || raw[1] != 'e' || raw[2] != 'x') continue;
                var model = RetailModel.Convert(raw, normals);
                var groups = model.Groups;
                models++;
                if (member.StartsWith("map/MC_", StringComparison.Ordinal)) maps++;
                foreach (var group in groups)
                    foreach (var run in group.Parts)
                    {
                        parts++;
                        triangles += run.Vertices.Count / 3;
                        if (run.Normals.Count > 0) lit++;
                    }
            }
            // The disc holds 1317 models, of which 248 are the maps of the game.
            if (models != 1317) throw new InvalidOperationException($"The disc should hold 1317 models, not {models}.");
            if (maps != 248) throw new InvalidOperationException($"The disc should hold 248 maps, not {maps}.");
            if (parts == 0 || triangles == 0) throw new InvalidOperationException("The disc's models hold no geometry.");

            // A map whose blocks carry the retail's per-vertex normal indices: the smallest of them, a cube of one
            // block with 192 triangles, drawn lit by the point lights of the map.
            var cube = RetailModel.Convert(ArxArchive.Extract(archive.Read("map/MC_KAS39.lex")), normals).Groups;
            if (cube.Count != 1) throw new InvalidOperationException($"The cube should hold one group, not {cube.Count}.");
            var block = cube[0];
            if (block.Parts.Count != 1) throw new InvalidOperationException($"The cube should hold one part, not {block.Parts.Count}.");
            var part = block.Parts[0];
            if (part.Vertices.Count != 576 || part.Vertices.Count / 3 != 192)
                throw new InvalidOperationException($"The cube should hold 576 vertices in 192 triangles, not {part.Vertices.Count}.");
            if (part.Normals.Count != part.Vertices.Count)
                throw new InvalidOperationException($"The cube should hold a normal for each of its {part.Vertices.Count} vertices, not {part.Normals.Count}.");
            if (part.Unshaded) throw new InvalidOperationException("A block with the retail's normal indices is drawn lit, not plain.");
            // Every normal of the block is one of the retail's own table: the block names it by its index.
            foreach (var normal in part.Normals)
            {
                bool known = false;
                foreach (var entry in normals)
                    if (System.Numerics.Vector3.Distance(normal, entry) < 0.001f) { known = true; break; }
                if (!known) throw new InvalidOperationException($"The cube holds a normal the retail's table does not name: {normal}.");
            }
            // The first vertex of the cube sits where the retail's file puts it, and its normal is the one its index
            // names: the block's first normal index is 24.
            if (Math.Abs(part.Vertices[0].X + 80f) > 0.001f || Math.Abs(part.Vertices[0].Y - 140f) > 0.001f || Math.Abs(part.Vertices[0].Z - 140f) > 0.001f)
                throw new InvalidOperationException($"The cube's first vertex should be at -80, 140, 140, not {part.Vertices[0]}.");
            if (System.Numerics.Vector3.Distance(part.Normals[0], normals[24]) > 0.001f)
                throw new InvalidOperationException($"The cube's first normal should be the table's 24th, not {part.Normals[0]}.");

            // A map whose blocks carry no normal indices is drawn plain: the retail keeps its lighting in the colours
            // of its vertices and does not light it.
            var plain = RetailModel.Convert(ArxArchive.Extract(archive.Read("map/MC_VOK23.lex")), normals).Groups;
            int plainBlocks = 0;
            foreach (var group in plain)
                foreach (var plainPart in group.Parts)
                {
                    if (!plainPart.Unshaded) throw new InvalidOperationException($"The block {group.Name} should be drawn plain.");
                    if (plainPart.Normals.Count > 0) throw new InvalidOperationException($"The block {group.Name} should carry no normals of its own.");
                    plainBlocks++;
                }
            if (plainBlocks == 0) throw new InvalidOperationException("The map holds no blocks.");

            GD.Print($"MODEL_SWEEP_OK: all {models} models of the disc convert, {maps} of them maps, {parts} parts and {triangles} triangles");
            GD.Print("MODEL_SWEEP_OK: a map with the retail's normal indices comes out lit, with the normals of the retail's table");
            GD.Print("MODEL_SWEEP_OK: a map without them comes out plain, with the lighting in its colours");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("MODEL_SWEEP_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
