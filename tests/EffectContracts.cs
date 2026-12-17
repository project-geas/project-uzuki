// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Godot;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the effects of the retail disc: that the effect a number names reads as the retail writes it, that the
/// installation holds every effect the game's scripts name with the pictures its particles wear, and that the port
/// reads the tracks of an effect as the retail reads them and draws the pictures of its particles as the retail draws
/// them. Arguments: <c>--disc=ISO</c> and <c>--install-root=DIR</c>.
/// </summary>
public partial class EffectContracts : Node
{
    public override async void _Ready()
    {
        string disc = "", root = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
            if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) root = argument["--install-root=".Length..];
        }
        try
        {
            if (disc.Length == 0) throw new InvalidOperationException("pass --disc=");
            using var image = RetailDisc.Open(disc);
            var archive = new RetailArchive(image, 0);

            // The effect of the opening's scene: the retail's own file of it, read as the retail writes it.
            var effect = RetailEffect.Read(archive.Read("simajiri/esd/eve116.esd"), "eve116");
            if (effect.Slots.Count != 2) throw new InvalidOperationException($"The effect eve116 should have two slots, not {effect.Slots.Count}.");
            if (effect.Slots[0].Start != 0) throw new InvalidOperationException("The first slot of eve116 should start at the frame 0.");
            if (effect.Slots[1].Start != 2) throw new InvalidOperationException("The second slot of eve116 should start at the frame 2.");
            var line = effect.Slots[0].Lines[0];
            // The life of a particle is the first word of the local table, and the frames it may live longer the
            // second: the effect's particles live 150 frames, as the curves of the scale and the alpha end.
            if (line.Life != 150) throw new InvalidOperationException($"The particles of eve116 should live 150 frames, not {line.Life}.");
            if (line.Extra != 0) throw new InvalidOperationException($"The particles of eve116 should live no longer, not {line.Extra}.");
            // The scale of the particles is in sixty-fourths: they start at one and grow to three.
            if (line.Scale.Keys.Count != 2) throw new InvalidOperationException("The scale of eve116 should have two keys.");
            if (line.Scale.Keys[0].Frame != 0 || line.Scale.Keys[0].Value[0] != 64)
                throw new InvalidOperationException("The scale of eve116 should start at sixty-four.");
            if (line.Scale.Keys[1].Frame != 150 || line.Scale.Keys[1].Value[0] != 192)
                throw new InvalidOperationException("The scale of eve116 should end at a hundred and ninety-two.");
            // The pictures the particles wear: the first is worn for sixty frames, and the second for the rest.
            if (line.Worn.Count != 1) throw new InvalidOperationException($"The line of eve116 should wear one picture, not {line.Worn.Count}.");
            if (line.Worn[0].Time != 60) throw new InvalidOperationException($"The picture of eve116 should be worn for 60 frames, not {line.Worn[0].Time}.");
            if (line.Worn[0].Image != 1) throw new InvalidOperationException($"The picture of eve116 should be the chunk 1, not {line.Worn[0].Image}.");
            if (line.Worn[0].Table != 2) throw new InvalidOperationException($"The colours of eve116 should be the chunk 2, not {line.Worn[0].Table}.");
            // The blend the particles of a line are drawn with is named by the first word of the track of the alpha, and
            // the retail's own numbers are the ones the engine's vocabulary names in the same order: the plain blend,
            // the additive one and the subtractive one.
            if (line.Alpha.Prefix.Count == 0) throw new InvalidOperationException("The track of the alpha of eve116 should name a blend.");
            int blend = line.Alpha.Prefix[0] & 0xff;
            if (blend is not (0 or 1 or 2)) throw new InvalidOperationException($"The blend of eve116 should be one of the three the retail names, not {blend}.");
            string named = blend switch { 1 => "add", 2 => "subtract", _ => "mix" };
            if (line.Blend != named) throw new InvalidOperationException($"The blend of eve116 should be {named}, not {line.Blend}.");
            // The pictures themselves: the two the effect wears, each of them a hundred and twenty-eight square.
            if (effect.Pictures.Count != 2) throw new InvalidOperationException($"The effect eve116 should hold two pictures, not {effect.Pictures.Count}.");
            foreach (var picture in effect.Pictures)
            {
                if (picture.Width != 128 || picture.Height != 128)
                    throw new InvalidOperationException($"The picture {picture.Id} of eve116 should be 128 by 128, not {picture.Width} by {picture.Height}.");
                if (picture.Pixels.Length != 128 * 128 * 4)
                    throw new InvalidOperationException($"The picture {picture.Id} of eve116 should hold its pixels, not {picture.Pixels.Length} of them.");
                // The retail counts the pictures of an effect in hundredths of a unit of the place, a hundredth for
                // every pixel of the picture.
                if (Math.Abs(picture.Size.X - 1.28f) > 0.0001f || Math.Abs(picture.Size.Y - 1.28f) > 0.0001f)
                    throw new InvalidOperationException($"The picture {picture.Id} of eve116 should be 1.28 by 1.28 units, not {picture.Size.X} by {picture.Size.Y}.");
                // The colours of the retail run from nothing to solid at their middle, so the picture holds a colour
                // that is neither nothing nor nothing at all.
                int opaque = 0;
                for (int i = 3; i < picture.Pixels.Length; i += 4) if (picture.Pixels[i] > 0) opaque++;
                if (opaque == 0) throw new InvalidOperationException($"The picture {picture.Id} of eve116 holds no colour.");
            }

            // The retail reads the frames and the values of a key as signed sixteen-bit words: the size track of the
            // effect of the dust holds the word 65508, which is minus twenty-eight.
            var dust = RetailEffect.Read(archive.Read("simajiri/esd/eve333.esd"), "eve333");
            var dustLine = dust.Slots.SelectMany(slot => slot.Lines).FirstOrDefault(l => l.Size.Keys.Count > 0)
                ?? throw new InvalidOperationException("The effect eve333 should hold a line with a track of the size.");
            if (dustLine.Size.Keys[0].Value[1] != -28)
                throw new InvalidOperationException($"The size of eve333 should be minus twenty-eight, not {dustLine.Size.Keys[0].Value[1]}.");
            if (dustLine.Size.Keys[0].Value[0] != 0)
                throw new InvalidOperationException($"The size of eve333 should hold nothing on its first axis, not {dustLine.Size.Keys[0].Value[0]}.");

            // The installation holds the effects the scripts name, with the pictures their particles wear.
            if (root.Length > 0)
            {
                string manifest = Path.Combine(root, RetailInstallation.ManifestName);
                if (!File.Exists(manifest)) throw new InvalidOperationException($"The installation {root} holds no manifest.");
                var held = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
                string content = Path.Combine(root, (string)held["content_dir"]!);
                var assets = held["assets"]!.AsObject();
                if (!assets.ContainsKey("effect_names")) throw new InvalidOperationException("The installation holds no table of the effects.");
                var names = JsonNode.Parse(File.ReadAllText(Path.Combine(content, (string)assets["effect_names"]!["file"]!)))!.AsObject();
                var effects = names["effects"]!.AsObject();
                if (effects.Count == 0) throw new InvalidOperationException("The installation names no effect.");
                // The opening's scene names the effects of the retail: the number 1515 is the effect eve116.
                if (!effects.ContainsKey("1515") || (string)effects["1515"]! != "eve116")
                    throw new InvalidOperationException("The installation should name the effect eve116 by the number 1515.");
                foreach (var (number, name) in effects)
                {
                    string key = $"effect/{name}";
                    if (!assets.ContainsKey(key)) continue;
                    var document = JsonNode.Parse(File.ReadAllText(Path.Combine(content, (string)assets[key]!["file"]!)))!.AsObject();
                    if (document["pictures"] is not JsonArray pictures) continue;
                    foreach (var picture in pictures.AsArray())
                    {
                        string file = (string)picture!["file"]!;
                        if (!assets.ContainsKey(file)) throw new InvalidOperationException($"The installation holds no picture {file} of the effect {name}.");
                        if (!File.Exists(Path.Combine(content, (string)assets[file]!["file"]!)))
                            throw new InvalidOperationException($"The installation holds no file of the picture {file}.");
                    }
                }
                // The port reads the tracks of an effect as the retail reads them: the values between the keys are
                // mixed in a straight line.
                var installed0 = JsonNode.Parse(File.ReadAllText(Path.Combine(content, (string)assets["effect/eve116"]!["file"]!)))!.AsObject();
                var definition = EffectDefinition.Read(installed0);
                var installed = definition.Slots[0].Lines[0];
                if (installed.Life != 150) throw new InvalidOperationException($"The installed life of eve116 should be 150 frames, not {installed.Life}.");
                // The scale of a particle is in sixty-fourths, so the effect grows from one to three.
                if (Math.Abs(installed.Scale.Value(0) - 64f) > 0.0001f)
                    throw new InvalidOperationException($"The installed scale of eve116 should start at sixty-four, not {installed.Scale.Value(0)}.");
                if (Math.Abs(installed.Scale.Value(75) - 128f) > 0.0001f)
                    throw new InvalidOperationException($"The installed scale of eve116 should be a hundred and twenty-eight at the frame 75, not {installed.Scale.Value(75)}.");
                if (Math.Abs(installed.Scale.Value(150) - 192f) > 0.0001f)
                    throw new InvalidOperationException($"The installed scale of eve116 should be a hundred and ninety-two at the frame 150, not {installed.Scale.Value(150)}.");
                // The alpha of the particles of eve116 fades in over eight frames, holds and fades out by its end.
                if (Math.Abs(installed.Alpha.Value(8) - 12f) > 0.0001f)
                    throw new InvalidOperationException($"The installed alpha of eve116 should be twelve at the frame 8, not {installed.Alpha.Value(8)}.");
                // The installation holds the blend of the line in the engine's own words.
                if (installed.Blend != named)
                    throw new InvalidOperationException($"The installed blend of eve116 should be {named}, not {installed.Blend}.");
                // The installation holds the pictures of the effect at the size they are drawn at, in hundredths of a
                // unit of the place.
                foreach (var picture in definition.Pictures.Values)
                    if (Math.Abs(picture.Size.X - picture.Width * 0.01f) > 0.0001f || Math.Abs(picture.Size.Y - picture.Height * 0.01f) > 0.0001f)
                        throw new InvalidOperationException($"The installed picture {picture.Id} of eve116 should be {picture.Width * 0.01f} by {picture.Height * 0.01f} units, not {picture.Size.X} by {picture.Size.Y}.");
            }

            // The pictures of a particle are drawn as the retail draws them: at the size of the picture they wear,
            // scaled by the scale of their line, in the blend their line names, and put where the track of the size
            // says.
            var field = new FieldScene { Name = "Scene" };
            AddChild(field);
            var portable = new GodotPortableFieldPresentation(field);
            var plainBytes = new byte[64 * 64 * 4];
            Array.Fill<byte>(plainBytes, 255);
            var plainRaster = new Wol.Engine.Imaging.RasterImage(64, 64, Wol.Engine.Imaging.RasterFormat.Rgba8, plainBytes);
            var drawn = EffectDefinition.Read(Drawn());
            var sim = new EffectSimulation { Definition = drawn, Shown = true };
            var billboards = new System.Collections.Generic.List<PortableBillboard>();
            sim.Step();
            sim.FillPortableBillboards(System.Numerics.Matrix4x4.Identity, billboards);
            portable.SetEffectBillboards("contract", billboards, _ => plainRaster);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (billboards.Count == 0) throw new InvalidOperationException("The effect drew no picture.");
            var bb = billboards[0];
            // The picture is a hundredth of a unit of the place for every pixel of it.
            if (Math.Abs(bb.PixelSize - 0.01f) > 0.0001f)
                throw new InvalidOperationException($"The picture of a particle should be drawn at a hundredth of a unit for every pixel, not {bb.PixelSize}.");
            // The scale of the line is in sixty-fourths and scales the picture on each axis.
            if (Math.Abs(bb.Scale.X - 1f) > 0.001f || Math.Abs(bb.Scale.Y - 1f) > 0.001f)
                throw new InvalidOperationException($"The picture of a particle should be scaled to one, not {bb.Scale.X} by {bb.Scale.Y}.");
            // The track of the size says where the picture is put: twenty-eight hundredths below the particle.
            if (Math.Abs(bb.WorldPosition.Y + 0.28f) > 0.001f || Math.Abs(bb.WorldPosition.X) > 0.001f)
                throw new InvalidOperationException($"The picture of a particle should be put twenty-eight hundredths below the particle, not at {bb.WorldPosition}.");
            if (bb.Blend != "add")
                throw new InvalidOperationException($"The picture of a particle should use the additive blend, not {bb.Blend}.");

            GD.Print($"EFFECT_CONTRACTS_OK: {effect.Slots.Count} slots, {effect.Pictures.Count} pictures, the particles live {line.Life} frames");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("EFFECT_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>
    /// The document of an effect with one line, as the installation holds it: the line scales its picture by one, puts
    /// it twenty-eight hundredths of a unit below the particle and draws it with the additive blend.
    /// </summary>
    private static JsonObject Drawn()
    {
        JsonObject Empty() => new() { ["prefix"] = new JsonArray(), ["keys"] = new JsonArray() };
        JsonObject Track(params int[] values) => new()
        {
            ["prefix"] = new JsonArray(),
            ["keys"] = new JsonArray(new JsonObject
            {
                ["frame"] = 0,
                ["value"] = new JsonArray(values.Select(value => (JsonNode)value).ToArray()),
                ["jump"] = -1,
            }),
        };
        var line = new JsonObject
        {
            ["start"] = 0,
            ["end"] = 600,
            ["count"] = 1,
            ["flags"] = 0,
            ["parent"] = -1,
            ["gravity"] = 0,
            ["collision"] = 0,
            ["height"] = 0,
            ["position"] = Track(0, 0, 0),
            ["volume"] = Empty(),
            ["target"] = Track(0, 0, 0),
            ["targetVolume"] = Empty(),
            ["direction"] = Track(0, 0, 0),
            ["speed"] = Track(0),
            ["light"] = Empty(),
            ["particles"] = Track(1),
            ["interval"] = Track(1),
            ["life"] = 600,
            ["extra"] = 0,
            ["scale"] = Track(64, 64, 64),
            ["rotation"] = Track(0, 0, 0),
            ["colour"] = Track(128, 128, 128),
            ["alpha"] = Track(255),
            ["blend"] = "add",
            ["size"] = Track(0, -28, 0),
            ["value"] = Empty(),
            ["pointLight"] = Empty(),
            ["worn"] = new JsonArray(new JsonObject { ["time"] = 1024, ["image"] = 1, ["jump"] = -1 }),
        };
        return new JsonObject
        {
            ["name"] = "drawn",
            ["slots"] = new JsonArray(new JsonObject { ["start"] = 0, ["lines"] = new JsonArray(line) }),
            ["pictures"] = new JsonArray(new JsonObject
            {
                ["id"] = 1,
                ["colours"] = 2,
                ["width"] = 64,
                ["height"] = 64,
                ["size"] = new JsonArray(0.64f, 0.64f),
                ["file"] = "effect/drawn/1-2",
            }),
        };
    }
}
