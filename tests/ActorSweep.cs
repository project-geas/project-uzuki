// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Wol.Games.Saga.Installation;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks every actor the game's places hold: that the retail's table of the models names the file each actor id is,
/// that the model of the actor converts, and that every picture it is drawn with reads out of the disc's own texture
/// sheet. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class ActorSweep : Node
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
            var executable = new RetailExecutable(image.ReadFile("SLUS_204.69"));
            var normals = RetailModel.Normals(executable);
            var names = RetailNames.Read(executable);

            // The actors the places hold, by the id a place names them by.
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string member in archive.Paths)
            {
                int id = RetailScene.IdOf(member);
                if (id < 0) continue;
                var place = RetailScene.Parse(id, archive.Read(member));
                foreach (string actor in place.Actors) ids.Add(actor);
            }

            // The retail's table names the file an id is. An id the disc does not hold is the retail's own mistake.
            var models = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var unresolved = new List<string>();
            foreach (string id in ids)
            {
                string model = "";
                foreach (string file in names.Models(id))
                    if (archive.Contains(file)) { model = file; break; }
                if (model.Length == 0) { unresolved.Add(id); continue; }
                models[model] = id;
            }

            // The place the opening jumps to holds Kosmos and the enemy he meets.
            var opening = RetailScene.Parse(210, archive.Read("scene/cf0210.txt"));
            if (!opening.Actors.Contains("CID_KOSMOS1")) throw new InvalidOperationException("The place 210 should hold Kosmos.");
            if (!opening.Actors.Contains("EID_FESO_001")) throw new InvalidOperationException("The place 210 should hold the enemy Feso.");

            int surfaces = 0, triangles = 0, pictures = 0, plain = 0, lit = 0, sheets = 0, widest = 0;
            var failures = new List<string>();
            var packedModels = new List<string>();
            foreach (var (model, id) in models)
            {
                var converted = RetailModel.Convert(ArxArchive.Extract(archive.Read(model)), normals, apart: true);
                string sheet = model[..model.LastIndexOf('.')] + ".xtx";
                RetailSheet? picturesOf = null;
                if (archive.Contains(sheet))
                {
                    sheets++;
                    picturesOf = new RetailSheet(ArxArchive.Extract(archive.Read(sheet)), GodotInstallHost.Instance);
                }
                // An actor is drawn in the retail's own groups, and a mesh holds a limited number of surfaces: an actor
                // whose groups need more than that is drawn in fewer, with the windows of a group packed into one
                // picture, so that every group of it can still be shown or hidden on its own.
                var packed = new Dictionary<string, Wol.Engine.Imaging.RasterImage>(StringComparer.Ordinal);
                var drawn = converted.Surfaces.Count > RetailModel.MaxMeshSurfaces && picturesOf != null
                    ? RetailModel.Packed(converted.Surfaces, picturesOf, packed)
                    : converted.Surfaces;
                if (drawn.Count > RetailModel.MaxMeshSurfaces)
                    packedModels.Add($"{id} ({model}) holds {drawn.Count} surfaces, more than a mesh holds.");
                else if (converted.Surfaces.Count > RetailModel.MaxMeshSurfaces)
                    packedModels.Add($"{id} ({model}) is drawn in {drawn.Count} surfaces of its {converted.Groups.Count} groups.");
                widest = Math.Max(widest, drawn.Count);
                if (picturesOf == null) continue;
                foreach (var surface in drawn)
                {
                    surfaces++;
                    triangles += surface.Vertices.Count / 3;
                    if (surface.Unshaded) plain++; else lit++;
                    if (surface.TextureName.Length == 0) continue;
                    // A packed picture holds the windows of its group and reads with them.
                    if (packed.ContainsKey(surface.TextureName)) { pictures++; continue; }
                    try { picturesOf.Picture(surface.Texture); }
                    catch (Exception error)
                    {
                        failures.Add($"{id} ({model}) {surface.TextureName}: {error.Message}");
                        continue;
                    }
                    pictures++;
                }
            }
            foreach (string failure in failures) GD.Print("ACTOR_SWEEP_FAILURE: " + failure);
            foreach (string failure in packedModels) GD.Print("ACTOR_SWEEP_PACKED: " + failure);
            // Two actors need more surfaces than a mesh holds and are drawn in fewer, with the windows of a group packed
            // into one picture. The number of them is watched here.
            if (packedModels.Count != 2) throw new InvalidOperationException($"{packedModels.Count} actors are drawn packed, not 2.");
            if (models.Count == 0) throw new InvalidOperationException("The places hold no actors.");
            if (surfaces == 0 || triangles == 0) throw new InvalidOperationException("The actors hold no geometry.");
            if (pictures == 0) throw new InvalidOperationException("The actors hold no pictures.");
            // A few pictures do not read: two of the models carry their pictures inside themselves, and one enemy keeps a
            // picture outside its sheet. The installation draws those plain, and the number of them is watched here.
            // A picture that does not read is counted once for every surface that draws it, and a group of the retail's
            // model is drawn in surfaces of its own.
            if (failures.Count != 12) throw new InvalidOperationException($"{failures.Count} pictures of the actors do not read, not 12.");
            // The retail's own place files name a few actors the disc does not hold.
            GD.Print($"ACTOR_SWEEP_OK: {models.Count} models of the {ids.Count} actor ids convert, {surfaces} surfaces, {triangles} triangles, {pictures} pictures");
            GD.Print($"ACTOR_SWEEP_OK: {plain} surfaces are drawn plain and {lit} are lit by the retail's own lights");
            GD.Print($"ACTOR_SWEEP_OK: the widest actor is drawn in {widest} surfaces");
            foreach (string id in unresolved) GD.Print($"ACTOR_SWEEP_UNRESOLVED: {id}");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("ACTOR_SWEEP_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
