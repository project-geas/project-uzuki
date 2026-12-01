// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Reads the stage scripts the places run: the same container the opening's scene scripts use, translated into flows.
/// Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class StageContracts : Node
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
            var sets = new[] { new RetailArchive(image, 0), new RetailArchive(image, 1), new RetailArchive(image, 2) };
            var library = new[] { new ScriptPackage(sets[0].Read("base.evt")), new ScriptPackage(sets[0].Read("system.evt")) };

            // The stage script of the opening's place: the player, the NPC and the map's units.
            var package = new ScriptPackage(sets[0].Read("scene/ST0210.evt"));
            foreach (var type in package.Classes) GD.Print($"STAGE_CLASS: {type.Name} extends {type.Super}");
            var translation = new SceneTranslation("ST0210", package, library);
            var natives = translation.Document["natives"]!.AsObject();
            int calls = 0;
            foreach (var (_, count) in natives) calls += count!.GetValue<int>();
            GD.Print($"STAGE_CONTRACTS: ST0210 translates to {translation.Document["flows"]!.AsArray().Count} flows and calls {calls} natives over {natives.Count} signatures");
            foreach (var (signature, count) in natives) GD.Print($"STAGE_NATIVE: {signature} x{count}");

            // Every place's stage script reads the same way.
            int stages = 0;
            var failures = new List<string>();
            var called = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var scripts = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string member in sets[0].Paths)
            {
                int id = RetailScene.IdOf(member);
                if (id < 0) continue;
                var place = RetailScene.Parse(id, sets[0].Read(member));
                if (place.Stage.Length == 0) continue;
                scripts.Add(place.Stage);
            }
            foreach (string script in scripts)
            {
                string member = $"scene/{script}.evt";
                RetailArchive? archive = null;
                foreach (var set in sets)
                    if (set.Contains(member)) { archive = set; break; }
                if (archive == null) { failures.Add($"{script} is not on the disc"); continue; }
                try
                {
                    var stage = new SceneTranslation(script, new ScriptPackage(archive.Read(member)), library);
                    foreach (var (signature, count) in stage.Document["natives"]!.AsObject())
                        called[signature] = called.GetValueOrDefault(signature) + count!.GetValue<int>();
                }
                catch (Exception error)
                {
                    failures.Add($"{script}: {error.Message}");
                    foreach (var type in new ScriptPackage(archive.Read(member)).Classes)
                    {
                        GD.Print($"STAGE_CLASS: {type.Name} extends {type.Super}");
                        foreach (var method in type.Methods)
                            GD.Print($"STAGE_METHOD: {type.Name}.{method.Name}{method.Descriptor} flags {method.Flags} code {(method.Code == null ? "none" : method.Code.Length.ToString())}");
                    }
                    continue;
                }
                stages++;
            }
            foreach (string failure in failures) GD.Print("STAGE_FAILURE: " + failure);
            GD.Print($"STAGE_CONTRACTS_OK: {stages} stage scripts translate");
            GD.Print($"STAGE_NATIVES: {called.Count} signatures the stage scripts call");
            foreach (var (signature, count) in called) GD.Print($"STAGE_NATIVE_TOTAL: {signature} x{count}");
            GetTree().Quit(failures.Count == 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("STAGE_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
