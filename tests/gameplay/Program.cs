// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;

// 1. Verify Saga.Gameplay is strictly backend-free (no Godot or WolEngine backend references).
var gameplayAssembly = typeof(GameState).Assembly;
if (gameplayAssembly == typeof(Program).Assembly)
    throw new InvalidOperationException("Saga.Gameplay was compiled into the test host.");
foreach (var dep in gameplayAssembly.GetReferencedAssemblies())
{
    if (dep.Name is not { } name || (!name.StartsWith("System", StringComparison.Ordinal) && name != "WolEngine.Core" && name != "WolEngine.PS2"))
        throw new InvalidOperationException($"Saga.Gameplay references non-portable assembly: {dep.Name}");
}

// 2. Verify embedded retail digest catalog without Godot.
if (RetailDisc.Catalog.FileDigests.Count != 32 || !RetailDisc.Catalog.BootLine.Contains("SLUS_204.69", StringComparison.Ordinal))
    throw new InvalidOperationException($"Unexpected embedded retail catalog: {RetailDisc.Catalog.FileDigests.Count} digests.");

// 3. Verify GameState RPG progression, vitals, upgrades, EVS return, and save/load round-trip without Godot.
var state = new GameState();
state.SetFlag(5, 0x0F, 9);
state.SetRegister(3, 42);
state.AddGold(250);
state.AddItem(1, 3);
// An event item (the retail's kind 10, such as the Mission Key, 12) is held apart from the item of the same number.
state.AddItem(12, 1, GameState.EventItemKind);
// An opened item box (the retail's flag 0x79ec7 plus its serial) stays open.
state.OpenItemBox(17);
state.EvsReturn = new GameState.ReturnPoint(240, 1f, 0f, 2f, 0f);
var shion = state.Vitals(1);
shion.AwardProgress(150, 30, 25, 20);
if (shion.Exp != 150 || shion.TechPoints != 30 || !shion.SpendTechUpgrade() || !shion.SpendEtherUpgrade() || !shion.SpendSkillUpgrade())
    throw new InvalidOperationException("GameState progression/upgrade contract failed.");

string tempSave = Path.Combine(Path.GetTempPath(), $"saga-gameplay-save-{Guid.NewGuid():N}.json");
try
{
    state.SaveTo(tempSave, 240, 2);
    var loaded = new GameState();
    var saved = loaded.LoadFrom(tempSave) ?? throw new InvalidOperationException("Save/Load returned null.");
    if (saved.Place != 240 || saved.Entrance != 2 || loaded.Flag(5, 0x0F) != 9 || loaded.Register(3) != 42
        || loaded.Gold != 250 || loaded.ItemCount(1) != 3 || loaded.ItemCount(12, GameState.EventItemKind) != 1 || loaded.ItemCount(12) != 0 || loaded.EvsReturn?.Place != 240
        || !loaded.ItemBoxOpened(17) || loaded.ItemBoxOpened(16)
        || loaded.Vitals(1).Level != shion.Level || loaded.Vitals(1).TechRank != shion.TechRank)
        throw new InvalidOperationException("GameState save/load round-trip mismatch.");
}
finally
{
    if (File.Exists(tempSave)) File.Delete(tempSave);
}

// 4. Verify SceneScript executes translated wol-engine flows through ISceneHost without Godot.
const string flowDoc = """
{
  "scene": "TEST_HOST",
  "classes": { "TEST_HOST": { "super": null, "ints": 0, "floats": 0, "references": 0, "static_ints": 0, "static_floats": 0, "static_references": 0 } },
  "flows": [
    {
      "id": "TEST_HOST",
      "slots": { "ints": 0, "floats": 0, "references": 0 },
      "flow": {
        "id": "TEST_HOST",
        "entry": "start",
        "nodes": {
          "start": {
            "transitions": [
              {
                "automatic": true,
                "effects": [
                  { "call": "xeno/util/Window.print(Ljava/lang/String;)V", "args": [ { "s": "Hello from ISceneHost" } ] },
                  { "call": "xeno/Sound.streamPlay(IIII)V", "args": [ { "i": 1191000 }, { "i": 48000 }, { "i": 127 }, { "i": 64 } ] },
                  { "call": "xeno/util/Runtime.jumpCF(II)V", "args": [ { "i": 210 }, { "i": 1 } ] }
                ],
                "end": "complete"
              }
            ]
          }
        }
      }
    }
  ]
}
""";
var host = new InMemorySceneHost();
using (var doc = JsonDocument.Parse(flowDoc))
{
    var script = new SceneScript(doc.RootElement, host);
    script.Start();
    script.Advance();
    if (!script.Ended || host.Messages.Count != 1 || host.Messages[0] != "Hello from ISceneHost"
        || host.Voices.Count != 1 || host.Voices[0].Id != 1191000
        || host.Exit is not { Event: false, Scene: 210, Entrance: 1 })
        throw new InvalidOperationException("SceneScript -> ISceneHost contract failed.");
}

// 4a. Verify the retail's Java strings are the runtime's own: a string buffer builds the text a script prints, as
// ST0240 builds the item box's message with String.valueOf and StringBuffer.
const string stringsDoc = """
{
  "scene": "TEST_STRINGS",
  "classes": {
    "TEST_STRINGS": { "super": null, "ints": 0, "floats": 0, "references": 0, "static_ints": 0, "static_floats": 0, "static_references": 0 },
    "java/lang/StringBuffer": { "super": null, "ints": 1, "floats": 0, "references": 1, "static_ints": 0, "static_floats": 0, "static_references": 0 }
  },
  "flows": [
    {
      "id": "TEST_STRINGS",
      "slots": { "ints": 0, "floats": 0, "references": 4 },
      "flow": {
        "id": "TEST_STRINGS",
        "entry": "start",
        "nodes": {
          "start": {
            "transitions": [
              {
                "automatic": true,
                "effects": [
                  { "set": "local", "slot": 0, "k": "A", "v": { "new": "java/lang/StringBuffer" } },
                  { "call": "java/lang/StringBuffer.<init>(Ljava/lang/String;)V", "args": [ { "s": "Mission Key" } ], "this": { "l": 0, "k": "A" } },
                  { "set": "local", "slot": 1, "k": "A", "v": { "call": "java/lang/StringBuffer.append(Ljava/lang/String;)Ljava/lang/StringBuffer;", "args": [ { "s": " obtained!" } ], "this": { "l": 0, "k": "A" } } },
                  { "set": "local", "slot": 2, "k": "A", "v": { "call": "java/lang/StringBuffer.toString()Ljava/lang/String;", "args": [], "this": { "l": 1, "k": "A" } } },
                  { "call": "xeno/util/Window.print(Ljava/lang/String;)V", "args": [ { "l": 2, "k": "A" } ] },
                  { "set": "local", "slot": 3, "k": "A", "v": { "call": "java/lang/String.valueOf(Ljava/lang/Object;)Ljava/lang/String;", "args": [ { "l": 2, "k": "A" } ] } },
                  { "call": "xeno/util/Window.print(Ljava/lang/String;)V", "args": [ { "l": 3, "k": "A" } ] }
                ],
                "end": "complete"
              }
            ]
          }
        }
      }
    }
  ]
}
""";
var stringHost = new InMemorySceneHost();
using (var doc = JsonDocument.Parse(stringsDoc))
{
    var script = new SceneScript(doc.RootElement, stringHost);
    script.Start();
    script.Advance();
    if (script.Unpresented.Count != 0)
        throw new InvalidOperationException($"The Java string natives are not carried out: {string.Join(", ", script.Unpresented.Keys)}.");
    if (stringHost.Messages.Count != 2 || stringHost.Messages[0] != "Mission Key obtained!" || stringHost.Messages[1] != "Mission Key obtained!")
        throw new InvalidOperationException($"A string buffer did not build the text the script prints: '{string.Join("', '", stringHost.Messages)}'.");
}


// 5. Verify BattleRules, PokerRules, SlotsRules, XenocardRules, and AgwsArenaRules without Godot.
int[] forcedPlaces = { 9001, 9002, 9003, 9004, 9005, 9011, 9012, 9013, 9014, 9015, 9021, 9022, 9023, 9024, 9025, 9026 };
foreach (int place in forcedPlaces)
{
    if (BattleRules.PostBattleEvent(place) <= 0)
        throw new InvalidOperationException($"BattleRules.PostBattleEvent({place}) returned 0.");
}
if (BattleRules.PostBattleEvent(210) != 0)
    throw new InvalidOperationException("Non-battle place 210 unexpectedly mapped to a post-battle event.");
// A member is no A.G.W.S. until it calls one: the battle changes it for the A.G.W.S.'s own unit (unitCmdUnitChange).
var combatant = BattleRules.MakePartyMember(state, 1);
if (combatant.IsAgws || combatant.Pilot != null)
    throw new InvalidOperationException("A party member should not start as an A.G.W.S.");
if (BattleRules.FormatEnemyName("enemy/gnosis_cyclops", 2) != "GNOSIS CYCLOPS")
    throw new InvalidOperationException("BattleRules.FormatEnemyName contract failed.");
// The battle's message window is mixed with the scene under it, so the colour it shows is its own fill and its lighter
// lines over whatever lies behind: over the simulation room's wall the longplay's reads (44, 64, 95) and (57, 77, 107)
// (900 s), and over the hangar's dark wall (10, 28, 54) and (25, 42, 69) (1680 s). The video's own compression moves a
// reading by a unit or two, so the box is held to four.
var (battleWindowFill, battleWindowLines) = BattleSession.WindowColours;
foreach (var (under, shown, lighter) in new[]
{
    ((113, 121, 137), (44, 64, 95), (57, 77, 107)),
    ((18, 15, 20), (10, 28, 54), (25, 42, 69)),
})
{
    var dark = Mixed(battleWindowFill, under);
    var light = Mixed(battleWindowLines, under);
    if (Math.Abs(dark.Item1 - shown.Item1) > 4 || Math.Abs(dark.Item2 - shown.Item2) > 4 || Math.Abs(dark.Item3 - shown.Item3) > 4
        || Math.Abs(light.Item1 - lighter.Item1) > 4 || Math.Abs(light.Item2 - lighter.Item2) > 4 || Math.Abs(light.Item3 - lighter.Item3) > 4)
        throw new InvalidOperationException($"The battle's window over ({under.Item1}, {under.Item2}, {under.Item3}) should read "
            + $"({shown.Item1}, {shown.Item2}, {shown.Item3}) and ({lighter.Item1}, {lighter.Item2}, {lighter.Item3}), but reads "
            + $"({dark.Item1}, {dark.Item2}, {dark.Item3}) and ({light.Item1}, {light.Item2}, {light.Item3}).");
}
Console.WriteLine("SAGA_GAMEPLAY_CONTRACTS_OK: the battle's window is mixed with the scene under it as the retail's reads");

static (int, int, int) Mixed(System.Numerics.Vector4 tint, (int Red, int Green, int Blue) under)
{
    float alpha = tint.W;
    return ((int)MathF.Round(tint.X * alpha * 255f + under.Red * (1 - alpha)),
        (int)MathF.Round(tint.Y * alpha * 255f + under.Green * (1 - alpha)),
        (int)MathF.Round(tint.Z * alpha * 255f + under.Blue * (1 - alpha)));
}

var joker = new PokerCard(PokerSuit.Joker, 15);
static PokerCard C(PokerSuit s, int r) => new(s, r);
if (PokerRules.EvaluateHand(new[] { C(PokerSuit.Spades, 14), C(PokerSuit.Hearts, 14), C(PokerSuit.Diamonds, 14), C(PokerSuit.Clubs, 14), joker }) != PokerHandRank.FiveOfAKind
    || PokerRules.EvaluateHand(new[] { C(PokerSuit.Spades, 10), C(PokerSuit.Spades, 11), C(PokerSuit.Spades, 12), C(PokerSuit.Spades, 13), C(PokerSuit.Spades, 14) }) != PokerHandRank.RoyalFlush
    || PokerRules.EvaluateHand(new[] { C(PokerSuit.Spades, 14), C(PokerSuit.Hearts, 2), C(PokerSuit.Diamonds, 3), C(PokerSuit.Clubs, 4), C(PokerSuit.Spades, 5) }) != PokerHandRank.Straight
    || PokerRules.EvaluateHand(new[] { C(PokerSuit.Spades, 10), C(PokerSuit.Hearts, 10), C(PokerSuit.Diamonds, 3), C(PokerSuit.Clubs, 7), C(PokerSuit.Spades, 9) }) != PokerHandRank.None
    || PokerRules.PayoutMultiplier(PokerHandRank.FiveOfAKind) != 100
    || PokerRules.PayoutMultiplier(PokerHandRank.RoyalFlush) != 100)
    throw new InvalidOperationException("PokerRules evaluation/payout contract failed.");

if (SlotsRules.EvaluateMultiplier(SlotsSymbol.Seven, SlotsSymbol.Seven, SlotsSymbol.Seven) != 100
    || SlotsRules.EvaluateMultiplier(SlotsSymbol.Bar, SlotsSymbol.Bar, SlotsSymbol.Bar) != 50
    || SlotsRules.EvaluateMultiplier(SlotsSymbol.Cherry, SlotsSymbol.Cherry, SlotsSymbol.Blank) != 2
    || SlotsRules.EvaluateMultiplier(SlotsSymbol.Cherry, SlotsSymbol.Blank, SlotsSymbol.Blank) != 1
    || SlotsRules.EvaluateMultiplier(SlotsSymbol.Blank, SlotsSymbol.Blank, SlotsSymbol.Blank) != 0)
    throw new InvalidOperationException("SlotsRules payout contract failed.");

if (XenocardRules.StarterCatalog.Length < 10 || AgwsArenaRules.PlayerFrames.Length != 3 || AgwsArenaRules.ArenaOpponents.Length != 3)
    throw new InvalidOperationException("XenocardRules / AgwsArenaRules catalog contract failed.");


// 6. Verify DefocusState (retail 16-slot look-canvas defocus/wash math), MessageLayout (MSG_convert/MSG_queuePop), EffectDefinition, and EffectSimulation without Godot.
var defocus = new DefocusState();
defocus.Quick(0, 1, 12, 4);
var effects = new List<DefocusEffect>();
defocus.Advance(effects);
if (!defocus.Active || effects.Count != 2)
    throw new InvalidOperationException($"DefocusState preset 1 failed: active={defocus.Active}, count={effects.Count}.");
defocus.Set(-1, 0, null);
defocus.Quick(0, 10, 0, 0x40);
defocus.Advance(effects);
if (effects.Count != 1 || effects[0].Tint.Alpha != 0x40)
    throw new InvalidOperationException($"DefocusState preset 10 fade step 1 failed: count={effects.Count}.");
defocus.Advance(effects);
if (defocus.Active || effects.Count != 0)
    throw new InvalidOperationException("DefocusState preset 10 did not complete fade.");

var ascii = new int[96];
var left = new int[96];
var width = new int[96];
for (int i = 0; i < 96; i++) { ascii[i] = i; left[i] = 0; width[i] = 10; }
var fontMetrics = new RetailFontMetrics(20, 24, 32, ascii, left, width);
var laidOut = MessageLayout.Layout("Hello /[color(255,0,0)]KOS-MOS/[color()] world", fontMetrics, maxWidth: 100, maxLines: 3);
if (laidOut.Count != 3 || laidOut[0].Text != "Hello" || laidOut[1].Text != "KOS-MOS" || laidOut[2].Text != "world" || laidOut[1].Glyphs[0].Colour.Red != 255 || laidOut[1].Glyphs[0].Colour.Green != 0)
    throw new InvalidOperationException($"MessageLayout contract failed: lines={laidOut.Count}.");

var effectJson = System.Text.Json.Nodes.JsonNode.Parse("""
{
  "name": "test_fx",
  "pictures": [{ "id": 1, "colours": 2, "width": 32, "height": 16, "file": "fx/test_1" }],
  "slots": [{
    "start": 0,
    "lines": [{
      "start": 0, "end": 10, "count": 1, "flags": 0, "parent": -1, "gravity": 0, "collision": 0, "height": 0,
      "position": { "prefix": [], "keys": [] }, "volume": { "prefix": [], "keys": [] },
      "target": { "prefix": [], "keys": [] }, "targetVolume": { "prefix": [], "keys": [] },
      "direction": { "prefix": [], "keys": [] }, "speed": { "prefix": [], "keys": [] },
      "light": { "prefix": [], "keys": [] }, "particles": { "prefix": [], "keys": [{ "frame": 0, "value": [2], "jump": 0 }] },
      "interval": { "prefix": [], "keys": [{ "frame": 0, "value": [1], "jump": 0 }] }, "life": 10, "extra": 0,
      "scale": { "prefix": [], "keys": [] }, "rotation": { "prefix": [], "keys": [] },
      "colour": { "prefix": [], "keys": [] }, "alpha": { "prefix": [], "keys": [] },
      "blend": "add", "size": { "prefix": [], "keys": [] }, "value": { "prefix": [], "keys": [] },
      "pointLight": { "prefix": [], "keys": [] }, "worn": [{ "time": 10, "image": 1, "jump": 0 }]
    }]
  }]
}
""")!.AsObject();
var effectDef = EffectDefinition.Read(effectJson);
if (effectDef.Name != "test_fx" || effectDef.Pictures[1].File != "fx/test_1" || effectDef.Slots[0].Lines[0].Blend != "add")
    throw new InvalidOperationException("EffectDefinition Godot-free read contract failed.");
var sim = new EffectSimulation { Definition = effectDef, Shown = true };
sim.Step();
if (sim.Frames != 1 || sim.Particles != 2 || sim.Sprites.Count != 2 || sim.Sprites[0].Picture.File != "fx/test_1")
    throw new InvalidOperationException($"EffectSimulation contract failed: frames={sim.Frames}, particles={sim.Particles}, sprites={sim.Sprites.Count}.");
var portableBillboards = new List<Wol.Engine.World.PortableBillboard>();
sim.FillPortableBillboards(System.Numerics.Matrix4x4.Identity, portableBillboards);
if (portableBillboards.Count != 2 || portableBillboards[0].TextureName != "fx/test_1")
    throw new InvalidOperationException("EffectSimulation.FillPortableBillboards contract failed.");
sim.Rewind();
if (sim.Frames != 0 || sim.Particles != 0)
    throw new InvalidOperationException("EffectSimulation Rewind contract failed.");



// 7. Verify RetailInstallation and SystemSounds live in Godot-free Saga.Gameplay behind IInstallHost / IPs2IopAudioSandbox.
var coreAssembly = typeof(Wol.Engine.Install.IInstallHost).Assembly;
if (typeof(RetailInstallation).Assembly != gameplayAssembly || typeof(SystemSounds).Assembly != gameplayAssembly
    || typeof(Wol.Engine.Install.IPs2GraphicsLayout).Assembly != coreAssembly || typeof(Wol.Engine.Audio.IPs2IopAudioSandbox).Assembly != coreAssembly
    || typeof(Wol.Engine.World.IPortableFieldPresentation).Assembly != coreAssembly
    || typeof(Wol.Engine.Display.IScreenOverlay).Assembly != coreAssembly
    || typeof(Wol.Engine.UI.IUIOverlay).Assembly != coreAssembly
    || typeof(Wol.Engine.Audio.IAudioHost).Assembly != coreAssembly
    || RetailInstallation.Schema != 138 || SystemSounds.Title.Length != 3 || SystemSounds.SystemAsset(1) != "system_sound_1")
    throw new InvalidOperationException("RetailInstallation / SystemSounds Godot-free boundary check failed.");

// 7a. Verify the U.M.N.'s talk file reads as the retail's text maker reads it, on a made-up talk: each speech's speaker
// after <char>, its message between <msg> and </msg> in C's octal escapes, cut into pages at the button wait (\37), its
// colour code (\14 and three bytes) a colour tag and its other codes (\15 and one byte) dropped.
{
    byte[] talk = System.Text.Encoding.Latin1.GetBytes("<speech>01\n<char>UKUN\n<msg>\n\\15\\2So, \\14\\200\\100\\100RIOS\\14\\200\\200\\200.\nYes\\37Next\\37\n</msg>\n</speech>\n<speech>02\n<char>SHION\n<msg>Sure.\\37</msg>\n</speech>\n");
    var pages = System.Linq.Enumerable.ToList(RetailInstallation.UmnTalkPages(talk));
    if (pages.Count != 3 || pages[0] != ("UKUN", "So, /[color 0x804040]RIOS/[color 0x808080].\nYes") || pages[1] != ("UKUN", "Next") || pages[2] != ("SHION", "Sure."))
        throw new InvalidOperationException("The U.M.N. talk pages did not read as the retail's: " + string.Join(" | ", pages));
}

// 7b. Verify the Ether screen's tree lays a character's ethers out as the retail's subPosSet passes do, on a made-up tree
// of the same shape as the longplay's Shion's: 1 evolving into 2 and 3, those into 4 to 7, and on to the leaves; each
// evolution 57 to the right, a pair 36 above and below spread 36 for each further leaf, and two-way parents centred
// between their first and last. Ethers learnt from another character sit in rows of four under the lowest leaf.
{
    var shape = new int[12][];
    for (int ether = 0; ether < shape.Length; ether++) shape[ether] = Array.Empty<int>();
    shape[0] = new[] { 2, 3 }; shape[1] = new[] { 4, 5 }; shape[2] = new[] { 6, 7 }; shape[3] = new[] { 8, 9 }; shape[4] = new[] { 10, 11 }; shape[5] = new[] { 12 };
    var roots = new int[7][];
    for (int character = 0; character < roots.Length; character++) roots[character] = character == 2 ? new[] { 1 } : Array.Empty<int>();
    var tree = new RetailEtherTree(roots, shape);
    var tiles = System.Linq.Enumerable.ToDictionary(tree.Tiles(3, new[] { 1, 20 }), tile => tile.Ether, tile => tile.At);
    var expected = new Dictionary<int, (float X, float Y)>
    {
        [1] = (57, -36), [2] = (114, -144), [3] = (114, 72), [4] = (171, -216), [5] = (171, -72), [6] = (171, 36), [7] = (171, 108),
        [8] = (228, -252), [11] = (228, -36), [12] = (228, 36), [20] = (57, 180),
    };
    foreach (var (ether, (x, y)) in expected)
        if (!tiles.TryGetValue(ether, out var at) || Math.Abs(at.X - x) > 0.01f || Math.Abs(at.Y - y) > 0.01f)
            throw new InvalidOperationException($"Ether tree tile {ether} at {(tiles.TryGetValue(ether, out var got) ? got.ToString() : "nowhere")}, expected ({x}, {y}).");
    if (RetailEtherTree.Owner(1) != 3 || RetailEtherTree.Owner(17) != 2 || RetailEtherTree.Owner(80) != 0 || tree.Evolutions(1).Count != 2)
        throw new InvalidOperationException("Ether tree ownership or evolutions are wrong.");
}

// 8. Verify think code translates into flows that run its control flow: a program of the overlay's own form (opcode,
// operands; registers with bit 15) sets r1 to 2, branches on it, calls a subroutine that positions the camera, selects
// through ONGO, waits three ticks and shows a message, then ends.
{
    List<ushort> program = new();
    void Code(params int[] words) { foreach (int word in words) program.Add((ushort)word); }
    Code(7, 0x8001, 2);                // 0x00 RSET r1, 2
    Code(4, 0x8001, 0, 2, 0x16);       // 0x06 BRA r1 EQ 2 -> 0x16
    Code(0);                           // 0x10 EXIT (not taken)
    Code(0, 0);                        // 0x12 padding
    Code(2, 0x30);                     // 0x16 GOSUB 0x30
    Code(5, 0x8001, 3, 0x2c, 0x2c, 0x3a); // 0x1a ONGO r1 of 3 -> 0x3a (index 2)
    Code(0, 0, 0, 0, 0);               // 0x26..0x2e EXIT
    Code(65, 10, 20, 30);              // 0x30 CAM_SET_POS 10 20 30   (subroutine)
    Code(3);                           // 0x36 RETURN
    Code(82, 3);                       // 0x3a WAIT_CNT 3
    Code(33);                          // 0x3e MSG "Hi" 1
    Code('H' | ('i' << 8), 0, 1);
    Code(0);                           // EXIT
    byte[] image = new byte[program.Count * 2];
    for (int index = 0; index < program.Count; index++) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(index * 2), program[index]);
    var flows = ThinkTranslation.Translate("probe", image, new[] { ("main", 0) });
    int[] registers = new int[8];
    var calls = new List<string>();
    int Value(int raw) => (raw & 0x8000) != 0 ? registers[raw & 0x3fff] : ((raw & 0x7fff) ^ 0x4000) - 0x4000;
    var natives = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal)
    {
        [ThinkTranslation.ValueCall] = (_, call) => call.Int = Value(call.Ints[0]),
        ["think/RSET(II)V"] = (_, call) => { calls.Add("rset"); registers[call.Ints[0] & 0x3fff] = Value(call.Ints[1]); },
        ["think/CAM_SET_POS(III)V"] = (_, call) => calls.Add($"cam {call.Ints[0]} {call.Ints[1]} {call.Ints[2]}"),
        ["think/MSG(Ljava/lang/String;I)V"] = (_, call) => calls.Add($"msg {call.References[0]} {call.Ints[0]}"),
    };
    using var document = JsonDocument.Parse(flows.ToJsonString());
    var script = new SceneScript(document.RootElement, natives);
    if (!script.InvokeHandler("main", null)) throw new InvalidOperationException("ThinkTranslation contract: the flow did not start.");
    int ticks = 0;
    while (calls.Count < 3 && ticks++ < 20) script.Advance();
    if (string.Join("|", calls) != "rset|cam 10 20 30|msg Hi 1" || ticks != 3)
        throw new InvalidOperationException($"ThinkTranslation contract failed: {string.Join("|", calls)} after {ticks} ticks.");
}

var testOverlay = new InMemoryScreenOverlay();
defocus.Quick(0, 5, 12, 4);
defocus.Present(testOverlay);
MessageLayout.Present(testOverlay, "system_font", null, fontMetrics, laidOut, 0, 320);
if (testOverlay.Quads.Count != 1 || testOverlay.Glyphs.Count == 0)
    throw new InvalidOperationException("DefocusState / MessageLayout -> IScreenOverlay contract failed.");

var uiOverlay = new InMemoryUIOverlay();
var slotsSession = new SlotsSession(uiOverlay);
slotsSession.Open(state, new Random(7));
slotsSession.Spin(10);
if (!slotsSession.Active || uiOverlay.LastDocument == null || uiOverlay.LastDocument.Buttons.Count != 2)
    throw new InvalidOperationException("SlotsSession -> IUIOverlay contract failed.");
slotsSession.Close();

var pokerSession = new PokerSession(uiOverlay);
pokerSession.Open(state, new Random(7));
if (!pokerSession.Deal(10) || pokerSession.CurrentPhase != PokerPhase.Holding)
    throw new InvalidOperationException("PokerSession -> IUIOverlay contract failed.");
pokerSession.Draw();
pokerSession.Close();

var fieldMenuSession = new FieldMenuSession(uiOverlay);
state.AddGold(200);
state.AddItem(1, 1);
state.Vitals(state.LeaderMember).Hp = Math.Max(1, state.Vitals(state.LeaderMember).MaxHp - 50);
fieldMenuSession.OpenMenu(state, 210, "MC_VOK21");
if (!fieldMenuSession.MenuOpen || uiOverlay.LastDocument == null || uiOverlay.LastDocument.Buttons.Count != 12)
    throw new InvalidOperationException("FieldMenuSession -> IUIOverlay contract failed.");
if (!fieldMenuSession.HealOrRestore())
    throw new InvalidOperationException("FieldMenuSession.HealOrRestore failed.");
if (!fieldMenuSession.EquipUpgrade())
    throw new InvalidOperationException("FieldMenuSession.EquipUpgrade failed.");
fieldMenuSession.OpenShop(state, 1);
if (!fieldMenuSession.ShopOpen || !fieldMenuSession.BuyShopItem(0))
    throw new InvalidOperationException("FieldMenuSession shop contract failed.");
// Verify retail menu_shopdata.bin decoding (0x170 bytes/shop, items +0x00, weapons +0x28, acc +0x50) and EquipMaskFor.
if (RetailUnitTable.EquipMaskFor(1) != 0x8000 || RetailUnitTable.EquipMaskFor(2) != 0x4000 || RetailUnitTable.EquipMaskFor(6) != 0x0400)
    throw new InvalidOperationException("RetailUnitTable.EquipMaskFor did not match chrEquipGet (0x28fbb8).");
var shopBytes = new byte[0x170 * 2];
BitConverter.TryWriteBytes(shopBytes.AsSpan(0x170 + 0x00), (ushort)1);
BitConverter.TryWriteBytes(shopBytes.AsSpan(0x170 + 0x28), (ushort)2);
BitConverter.TryWriteBytes(shopBytes.AsSpan(0x170 + 0x50), (ushort)65);
fieldMenuSession.ShopData = shopBytes;
fieldMenuSession.ItemName = (kind, id) => $"{kind}:{id}";
var decodedStock = fieldMenuSession.ShopStock();
if (decodedStock.Count != 3 || decodedStock[0].Kind != 0 || decodedStock[1].Kind != 1 || decodedStock[2].Kind != 3)
    throw new InvalidOperationException($"FieldMenuSession.ShopStock decoded {decodedStock.Count} entries unexpectedly.");
if (!fieldMenuSession.BuyShopItem(2) || state.ItemCount(65, 3) != 1)
    throw new InvalidOperationException("FieldMenuSession.BuyShopItem did not store purchased accessory in kind 3 inventory.");
var umnBytes = new byte[768];
System.Text.Encoding.Latin1.GetBytes("Mail Plug-in").CopyTo(umnBytes, 0);
System.Text.Encoding.Latin1.GetBytes("Email client.").CopyTo(umnBytes, 32);
fieldMenuSession.UmnTextData = umnBytes;
var plugin0 = fieldMenuSession.UmnPluginText(0);
if (plugin0.Title != "Mail Plug-in" || plugin0.Description != "Email client.")
    throw new InvalidOperationException($"FieldMenuSession.UmnPluginText(0) decoded '{plugin0.Title}' / '{plugin0.Description}'.");
fieldMenuSession.UmnTextData = null;
fieldMenuSession.ShopData = null;
fieldMenuSession.ItemName = null;
fieldMenuSession.CloseAll();
state.SoundStereo = false;
state.CursorMemory = false;
state.Vibration = false;
state.RadarDisplay = false;
state.EncounteredUnits.Add(101);
state.EncounteredUnits.Add(105);
var agws17 = state.Agws(17);
agws17.FrameId = 3;
agws17.EngineId = 2;
agws17.DamageHp = 250;
agws17.Weapons[0] = 42;
agws17.Accessories[0] = 15;
var shionV = state.Vitals(1);
shionV.WeaponId = 7;
shionV.ArmorId = 12;
shionV.AgwsId = 17;
shionV.Accessories[0] = 9;
shionV.EquippedSkills[0] = 4;
if (!shionV.ExtractedSkills.Contains(4)) shionV.ExtractedSkills.Add(4);
shionV.BattleEthers.Clear();
shionV.BattleEthers.Add(1);
shionV.BattleEthers.Add(3);
string cfgSave = Path.Combine(Path.GetTempPath(), $"saga_cfg_{Guid.NewGuid():N}.json");
try
{
    state.SaveTo(cfgSave, 210, 1);
    var loadedCfg = new GameState();
    loadedCfg.LoadFrom(cfgSave);
    if (loadedCfg.SoundStereo || loadedCfg.CursorMemory || loadedCfg.Vibration || loadedCfg.RadarDisplay)
        throw new InvalidOperationException("GameState config toggles did not round-trip through SaveTo/LoadFrom.");
    if (!loadedCfg.EncounteredUnits.Contains(101) || !loadedCfg.EncounteredUnits.Contains(105))
        throw new InvalidOperationException("GameState.EncounteredUnits did not round-trip through SaveTo/LoadFrom.");
    var loadedAgws = loadedCfg.Agws(17);
    if (loadedAgws.FrameId != 3 || loadedAgws.EngineId != 2 || loadedAgws.DamageHp != 250 || loadedAgws.Weapons[0] != 42 || loadedAgws.Accessories[0] != 15)
        throw new InvalidOperationException("GameState.AgwsLoadout did not round-trip through SaveTo/LoadFrom.");
    var loadedShion = loadedCfg.Vitals(1);
    if (loadedShion.WeaponId != 7 || loadedShion.ArmorId != 12 || loadedShion.AgwsId != 17 || loadedShion.Accessories[0] != 9 || loadedShion.EquippedSkills[0] != 4 || !loadedShion.ExtractedSkills.Contains(4)
        || loadedShion.BattleEthers.Count != 2 || loadedShion.BattleEthers[0] != 1 || loadedShion.BattleEthers[1] != 3)
        throw new InvalidOperationException("CharacterVitals equipment/skills/AGWS/BattleEthers did not round-trip through SaveTo/LoadFrom.");
}
finally { if (File.Exists(cfgSave)) File.Delete(cfgSave); }

// Verify OV02.OVL UmnSimulationScriptNoTbl (7 retail EVS stages) & multi-quantity shop buy.
if (FieldMenuSession.EvsStages.Length != 7 || FieldMenuSession.EvsStages[0].PlaceId != 239 || FieldMenuSession.EvsStages[0].Entry != 3 || FieldMenuSession.EvsStages[6].PlaceId != 2869)
    throw new InvalidOperationException("FieldMenuSession.EvsStages did not match OV02.OVL UmnSimulationScriptNoTbl.");
state.AddGold(1000);
fieldMenuSession.OpenShop(state, 0);
int beforeCount = state.ItemCount(1, 0);
if (!fieldMenuSession.BuyShopItem(0, 3) || state.ItemCount(1, 0) != beforeCount + 3)
    throw new InvalidOperationException("FieldMenuSession.BuyShopItem multi-quantity contract failed.");
fieldMenuSession.CloseShop();

// Verify OV11.OVL PokerRate (0,1,2,3,5,7,10,20,50,100) & PokerCoinRate (5,10,30,100) + Mail attachment download.
if (!PokerRules.CoinRates.SequenceEqual(new[] { 5, 10, 30, 100 })
    || PokerRules.PayoutMultiplier(PokerHandRank.Straight) != 5
    || PokerRules.PayoutMultiplier(PokerHandRank.Flush) != 7
    || PokerRules.PayoutMultiplier(PokerHandRank.FullHouse) != 10
    || PokerRules.PayoutMultiplier(PokerHandRank.FourOfAKind) != 20
    || PokerRules.PayoutMultiplier(PokerHandRank.RoyalFlush) != 100)
    throw new InvalidOperationException("PokerRules payouts/coin rates did not match OV11.OVL.");
state.SetMailAttachment(2, 1);
if (state.MailAttachmentState(2) != 1 || state.MailFlag((2 << 24) | 2) != 1)
    throw new InvalidOperationException("GameState mail attachment pending state failed.");
if (!state.DownloadMailAttachment(2) || state.MailAttachmentState(2) != 2 || state.MailFlag((2 << 24) | 2) != 2 || state.DownloadMailAttachment(2))
    throw new InvalidOperationException("GameState mail attachment download contract failed.");

// Verify OV01.OVL calcCfEncount (Bonus bit 1 -> Critical slot + Wait=0; bit 2 -> +1 BoostGauge + Wait=0) and RetailMusic.FoldToMono.
var bonusBattle = new BattleSession();
var dummySource = new FieldActor { Model = "enemy/test" };
bonusBattle.Start(new BattleTrigger(1, 0, dummySource, Bonus: 1), state, 210);
if (bonusBattle.CurrentEventSlot != BattleEventSlotKind.Critical)
    throw new InvalidOperationException("BattleSession calcCfEncount stunned bonus (bit 1) did not set Critical event slot.");
foreach (var pm in bonusBattle.Party)
    if (pm.Wait != 0) throw new InvalidOperationException("BattleSession calcCfEncount stunned bonus (bit 1) did not zero Wait.");
bonusBattle.Start(new BattleTrigger(1, 0, dummySource, Bonus: 2), state, 210);
foreach (var pm in bonusBattle.Party)
    if (pm.Wait != 0 || pm.BoostGauge < 1) throw new InvalidOperationException("BattleSession calcCfEncount burnt bonus (bit 2) contract failed.");
byte[] stereoSample = new byte[4];
BitConverter.TryWriteBytes(stereoSample.AsSpan(0), (short)1000);
BitConverter.TryWriteBytes(stereoSample.AsSpan(2), (short)-200);
RetailMusic.FoldToMono(stereoSample);
if (BitConverter.ToInt16(stereoSample, 0) != 400 || BitConverter.ToInt16(stereoSample, 2) != 400)
    throw new InvalidOperationException("RetailMusic.FoldToMono contract failed.");

var attract = new TitleAttractState();
attract.Start();
if (attract.Fade != TitleAttractState.FadeStart || attract.Selected != 0)
    throw new InvalidOperationException("TitleAttractState.Start contract failed.");
for (int i = 0; i < 64; i++) attract.StepFrame();
if (attract.Fade != 0)
    throw new InvalidOperationException($"TitleAttractState fade did not clear in 32 retail frames ({attract.Fade}).");
attract.QueueMove(1);
attract.StepFrame();
if (attract.StepFrame() != TitleAttractState.StepResult.Moved || attract.Selected != 1)
    throw new InvalidOperationException("TitleAttractState move contract failed.");

_ = new SceneStageState();
_ = new FieldMapState();

var sessionHost = new InMemorySessionHost();
var sessionAudio = new InMemoryAudioHost();
var sessionCatalog = new RetailCatalog();
using (var session = new GameSession(sessionHost, sessionCatalog, null, sessionAudio, testOverlay, new SceneStageState(), new FieldMapState(), uiOverlay))
{
    session.Start();
    if (session.Stage != GameStage.Publisher || sessionHost.LastLogo != 0)
        throw new InvalidOperationException("GameSession.Start did not begin on Publisher logo.");
    session.OnLogoFinished();
    if (session.Stage != GameStage.Developer || sessionHost.LastLogo != 1)
        throw new InvalidOperationException("GameSession did not advance to Developer logo.");
    session.HandleAction(GameAction.Start);
    if (session.Stage != GameStage.Title || session.Selected != 0 || session.Fade != TitleAttractState.FadeStart)
        throw new InvalidOperationException("GameSession Start skip did not enter Title.");
    for (int i = 0; i < 64; i++) session.StepPhysics();
    session.HandleAction(GameAction.Down);
    session.StepPhysics(); session.StepPhysics();
    session.HandleAction(GameAction.Down);
    session.StepPhysics(); session.StepPhysics();
    if (session.Selected != 2)
        throw new InvalidOperationException("GameSession title navigation did not reach Settings.");
    for (int i = 0; i < 10; i++) session.StepPhysics();
    session.HandleAction(GameAction.Circle);
    session.StepPhysics(); session.StepPhysics();
    if (!sessionHost.SettingsOpen)
        throw new InvalidOperationException("GameSession Settings confirm did not open settings.");
}

var sagaApp = new SagaApp();
if (sagaApp.Descriptor.Title != "Xenosaga Episode I" || sagaApp.Descriptor.ControlActions.Length != 15)
    throw new InvalidOperationException("SagaApp descriptor contract failed.");

Console.WriteLine("SAGA_GAMEPLAY_CONTRACTS_OK: backend-free Saga.Gameplay assembly (50 Godot-free files) behind IGameApp, IGameHost, IInstallHost, IPs2GraphicsLayout, IPs2IopAudioSandbox, ISceneHost, IGameSessionHost, IPortableFieldPresentation, IScreenOverlay, IUIOverlay, and IAudioHost without Godot");

sealed class InMemorySceneHost : ISceneHost
{
    public List<string> Messages { get; } = new();
    public List<SceneStream> Voices { get; } = new();
    public SceneExit? Exit { get; private set; }
    public void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives) { }
    public void OnMovieRequested(string movieName) { }
    public void OnVoiceRequested(SceneStream stream) => Voices.Add(stream);
    public void OnMessageChanged(string message, int windowX, int windowY, int windowLines) => Messages.Add(message);
    public void OnExitRequested(SceneExit exit) => Exit = exit;
}

sealed class InMemoryScreenOverlay : Wol.Engine.Display.IScreenOverlay
{
    public List<Wol.Engine.Display.OverlayQuad> Quads { get; } = new();
    public List<Wol.Engine.Display.OverlayGlyph> Glyphs { get; } = new();
    public void SetDefocusQuads(float w, float h, IReadOnlyList<Wol.Engine.Display.OverlayQuad> quads) { Quads.Clear(); Quads.AddRange(quads); }
    public void ClearDefocusQuads() => Quads.Clear();
    public void SetBitmapGlyphs(string atlasId, Wol.Engine.Imaging.RasterImage? atlas, float w, float h, IReadOnlyList<Wol.Engine.Display.OverlayGlyph> glyphs, Wol.Engine.Imaging.Rgba32? outlineColour = null) { Glyphs.Clear(); Glyphs.AddRange(glyphs); }
    public void ClearBitmapGlyphs() => Glyphs.Clear();
    public float FadeAlpha { get; private set; }
    public void SetFade(Wol.Engine.Imaging.Rgba32 color, float alpha) => FadeAlpha = alpha;
    public void ClearFade() => FadeAlpha = 0f;
    public List<Wol.Engine.Display.OverlayCircle> Circles { get; } = new();
    public void SetCircles(IReadOnlyList<Wol.Engine.Display.OverlayCircle> circles) { Circles.Clear(); Circles.AddRange(circles); }
    public void ClearCircles() => Circles.Clear();
}

sealed class InMemoryUIOverlay : Wol.Engine.UI.IUIOverlay
{
    public bool Visible { get; set; }
    public Wol.Engine.UI.UIPanelDocument? LastDocument { get; private set; }
    public event Action<string>? ActionPressed;
    public void Present(Wol.Engine.UI.UIPanelDocument document) { Visible = true; LastDocument = document; }
    public void Hide() => Visible = false;
    public void Trigger(string id) => ActionPressed?.Invoke(id);
}

sealed class InMemorySessionHost : IGameSessionHost
{
    public string SaveRoot => Path.GetTempPath();
    public bool SettingsOpen { get; private set; }
    public int LastLogo { get; private set; } = -1;
    public void OpenSettings() => SettingsOpen = true;
    public void ApplyStageView(GameStage stage) { }
    public void SetNoticeText(string text) { }
    public void SetPauseVisible(bool visible) { }
    public void PlayLogo(int index) => LastLogo = index;
    public void StopLogo() { }
    public void ShowMovieFrame(Wol.Engine.Media.MoviePicture frame) { }
    public void ClearMoviePicture() { }
    public void RedrawTitle() { }
    public void ShowSceneStage(FieldPlace? place) { }
    public void ShowFieldPlace(int place, int entrance) { }
    public void SetFieldControl(bool enabled) { }
}

sealed class InMemoryAudioHost : Wol.Engine.Audio.IAudioHost
{
    private readonly HashSet<string> _playing = new(StringComparer.Ordinal);
    public bool IsPlaying(string channel) => _playing.Contains(channel);
    public void PlayWav(string channel, byte[] wavBytes, float volumeDb = 0f) => _playing.Add(channel);
    public void PlayOgg(string channel, string path, float volumeDb = 0f) => _playing.Add(channel);
    public void PlayPcm(string channel, byte[] pcm16Le, int sampleRate, float volumeDb = 0f) => _playing.Add(channel);
    public void PlayPcm(string channel, byte[] pcm16Le, int sampleRate, bool stereo, float volumeDb = 0f) => _playing.Add(channel);
    public void SetPaused(string channel, bool paused) { }
    public void Stop(string channel) => _playing.Remove(channel);
    public void StopAll() => _playing.Clear();
}
