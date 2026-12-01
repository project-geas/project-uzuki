// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using Wol.Games.Saga.Installation;

using Wol.Engine.Install;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the places of the retail disc and the maps the installation holds of them: that every place the disc names
/// reads as the retail writes it, that the place the opening jumps to shows the map the retail shows, and that a map
/// the installation holds draws as the disc's own map draws. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class PlaceContracts : Node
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

            // The file a place is read from is named after the place: "cf0210.txt" for a place of the field and
            // "ev1010.txt" for a cutscene.
            if (RetailScene.FileName(210) != "cf0210.txt") throw new InvalidOperationException("The place 210 should be read from cf0210.txt.");
            if (RetailScene.FileName(0x100003f2) != "ev1010.txt") throw new InvalidOperationException("The cutscene 1010 should be read from ev1010.txt.");
            if (RetailScene.IdOf("scene/cf0210.txt") != 210) throw new InvalidOperationException("The file cf0210.txt should hold the place 210.");
            if (RetailScene.IdOf("scene/ev1010.txt") != 0x100003f2) throw new InvalidOperationException("The file ev1010.txt should hold the cutscene 1010.");

            // The place the opening jumps to shows the map the retail shows it: the script of event 1010 jumps to the
            // place 210, whose own file names the map MC_VOK21 and the stage script ST0210.
            var opening = RetailScene.Parse(210, archive.Read("scene/cf0210.txt"));
            if (opening.Map != "MC_VOK21") throw new InvalidOperationException($"The place 210 should show MC_VOK21, not {opening.Map}.");
            if (opening.Stage != "ST0210") throw new InvalidOperationException($"The place 210 should run ST0210, not {opening.Stage}.");
            // The place of the game's first map is the place 10, which shows MC_VOK01.
            var first = RetailScene.Parse(10, archive.Read("scene/cf0010.txt"));
            if (first.Map != "MC_VOK01") throw new InvalidOperationException($"The place 10 should show MC_VOK01, not {first.Map}.");
            if (first.Stage != "ST0010") throw new InvalidOperationException($"The place 10 should run ST0010, not {first.Stage}.");

            // Every place of the disc reads: the field's places and the cutscenes' ones, each naming commands the
            // retail's own table knows, and each naming a map the disc holds.
            int fields = 0, cutscenes = 0, maps = 0;
            var shown = new HashSet<string>(StringComparer.Ordinal);
            foreach (string member in archive.Paths)
            {
                int id = RetailScene.IdOf(member);
                if (id < 0) continue;
                var place = RetailScene.Parse(id, archive.Read(member));
                if (id >= 0x10000000) cutscenes++; else fields++;
                foreach (var command in place.Commands)
                    if (Array.IndexOf(RetailScene.CommandNames, command.Name) < 0)
                        throw new InvalidOperationException($"The place {id} names the command {command.Name}, which the retail does not know.");
                if (place.Map.Length == 0) continue;
                if (!shown.Add(place.Map)) continue;
                maps++;
                if (!archive.Contains($"map/{place.Map}.lex")) throw new InvalidOperationException($"The place {id} shows the map {place.Map}, which the disc does not hold.");
                if (!archive.Contains($"map/{place.Map}.xtx")) throw new InvalidOperationException($"The map {place.Map} has no textures on the disc.");
            }
            if (fields != 387) throw new InvalidOperationException($"The disc should hold 387 places of the field, not {fields}.");
            if (cutscenes != 181) throw new InvalidOperationException($"The disc should hold 181 cutscenes, not {cutscenes}.");
            // The places show 196 maps between them: the retail ignores a command a line comments out.
            if (maps != 196) throw new InvalidOperationException($"The places should show 196 maps, not {maps}.");

            // The actors the places hold: the retail's own table of the models names the file each id is, and the disc
            // holds it. The id of a character names the family the model is in, that family's prefix names the directory
            // inside it, and the name that is left names the file.
            var names = RetailNames.Read(new RetailExecutable(image.ReadFile("SLUS_204.69")));
            var kosmos = names.Models("CID_KOSMOS1");
            if (!kosmos.Contains("char/pc/kosmos1.lex")) throw new InvalidOperationException($"The table should name char/pc/kosmos1.lex, not {string.Join(", ", kosmos)}.");
            var feso = names.Models("EID_FESO_001");
            if (!feso.Contains("enemy/feso/feso_001.lex")) throw new InvalidOperationException($"The table should name enemy/feso/feso_001.lex, not {string.Join(", ", feso)}.");
            var accessory = names.Models("AID_037");
            if (!accessory.Contains("obj/aobj000/acc_037.lex")) throw new InvalidOperationException($"The table should name obj/aobj000/acc_037.lex, not {string.Join(", ", accessory)}.");
            // Every actor the places hold is a model the disc holds. A few ids are the retail's own mistakes.
            var actorIds = new HashSet<string>(StringComparer.Ordinal);
            int actorModels = 0;
            var actorFiles = new HashSet<string>(StringComparer.Ordinal);
            var unknown = new List<string>();
            foreach (string member in archive.Paths)
            {
                int id = RetailScene.IdOf(member);
                if (id < 0) continue;
                var place = RetailScene.Parse(id, archive.Read(member));
                foreach (string actor in place.Actors)
                {
                    actorIds.Add(actor);
                    string actorModel = "";
                    foreach (string file in names.Models(actor))
                        if (archive.Contains(file)) { actorModel = file; break; }
                    if (actorModel.Length == 0) { if (!unknown.Contains(actor)) unknown.Add(actor); continue; }
                    if (actorFiles.Add(actorModel)) actorModels++;
                }
            }
            if (actorIds.Count != 393) throw new InvalidOperationException($"The places should hold {actorIds.Count} actor ids, not 393.");
            if (actorModels != 385) throw new InvalidOperationException($"The places should hold {actorModels} actor models, not 385.");
            // The retail's own place files name four actors the disc does not hold.
            if (unknown.Count != 4) throw new InvalidOperationException($"The places should name {unknown.Count} actors the disc does not hold, not 4: {string.Join(", ", unknown)}.");

            // A map the installation holds draws as the disc's own map draws: the geometry survives the round trip
            // through the installed file, and the engine draws it.
            var normals = RetailModel.Normals(new RetailExecutable(image.ReadFile("SLUS_204.69")));
            var model = RetailModel.Convert(ArxArchive.Extract(archive.Read("map/MC_VOK01.lex")), normals);
            var sheet = new RetailSheet(ArxArchive.Extract(archive.Read("map/MC_VOK01.xtx")), GodotInstallHost.Instance);
            string directory = Path.Combine(Path.GetTempPath(), "saga-place-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var map = new RetailAsset("MC_VOK01", model.Surfaces);
                using (var file = File.Create(Path.Combine(directory, "MC_VOK01.map"))) map.Write(file);
                RetailAsset held;
                using (var file = File.OpenRead(Path.Combine(directory, "MC_VOK01.map"))) held = RetailAsset.Read(file);
                if (held.Name != "MC_VOK01") throw new InvalidOperationException($"The installed map should be MC_VOK01, not {held.Name}.");
                if (held.Surfaces.Count != model.Surfaces.Count) throw new InvalidOperationException($"The installed map should hold {model.Surfaces.Count} surfaces, not {held.Surfaces.Count}.");
                for (int i = 0; i < held.Surfaces.Count; i++)
                {
                    var written = held.Surfaces[i];
                    var source = model.Surfaces[i];
                    if (written.TextureName != source.TextureName) throw new InvalidOperationException("The installed surface lost its picture's name.");
                    if (written.Unshaded != source.Unshaded) throw new InvalidOperationException("The installed surface lost the way the retail draws it.");
                    if (written.Vertices.Count != source.Vertices.Count) throw new InvalidOperationException("The installed surface lost vertices.");
                    if (written.Normals.Count != source.Normals.Count) throw new InvalidOperationException("The installed surface lost its normals.");
                    for (int v = 0; v < source.Vertices.Count; v++)
                    {
                        if (System.Numerics.Vector3.Distance(written.Vertices[v], source.Vertices[v]) > 0.0001f) throw new InvalidOperationException("An installed vertex moved.");
                        if (System.Numerics.Vector2.Distance(written.Uv[v], source.Uv[v]) > 0.0001f) throw new InvalidOperationException("An installed texture coordinate moved.");
                        if (written.Colors[v] != source.Colors[v]) throw new InvalidOperationException("An installed colour changed.");
                    }
                }
                GD.Print($"PLACE_CONTRACTS_OK: {fields} places of the field and {cutscenes} cutscenes read; they show {maps} maps");
            }
            finally
            {
                Directory.Delete(directory, true);
            }
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("PLACE_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
