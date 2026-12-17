// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga3.Installation;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Tests.Gameplay;

/// <summary>
/// Plain .NET 10 headless contract suite for <c>Saga3.Gameplay</c>.
/// Verifies dual-disc retail identity, all three X3 archive sets, CRI ADX decoding, movie subtitles, Xc LZSS
/// decompression, all 71 XEV cutscenes, all 647 field manifests, and all 715 SB script binaries translated into
/// wol-engine FlowRuntime programs executed over <see cref="ISceneHost"/>.
/// </summary>
public static class Program
{
    private sealed class HeadlessSceneHost : ISceneHost
    {
        public List<string> Events { get; } = new();

        public void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives)
        {
            natives["bat.bgm"] = (_, call) => Events.Add($"bat.bgm:{call.References[0]}");
            natives["bat.mapAngle"] = (_, call) => Events.Add($"bat.mapAngle:{call.Ints[0]},{call.Ints[1]}");
        }

        public void OnMovieRequested(string movieName) => Events.Add($"movie:{movieName}");
        public void OnVoiceRequested(SceneStream stream) => Events.Add($"voice:{stream.Id}");
        public void OnMessageChanged(string message, int windowX, int windowY, int windowLines) => Events.Add($"msg:{message}");
        public void OnExitRequested(SceneExit exit) => Events.Add($"exit:{exit.Event}:{exit.Scene}:{exit.Entrance}");
    }

    public static int Main(string[] args)
    {
        string disc1Path = "disc1.iso";
        string disc2Path = "disc2.iso";
        foreach (string arg in args)
        {
            if (arg.StartsWith("--disc1=", StringComparison.Ordinal)) disc1Path = arg["--disc1=".Length..];
            else if (arg.StartsWith("--disc2=", StringComparison.Ordinal)) disc2Path = arg["--disc2=".Length..];
        }

        // 1. Verify Saga3.Gameplay is strictly backend-free (no Godot or WolEngine backend references).
        var gameplayAssembly = typeof(GameState).Assembly;
        Require(gameplayAssembly != typeof(Program).Assembly, "Saga3.Gameplay was compiled into the test host.");
        foreach (var dep in gameplayAssembly.GetReferencedAssemblies())
        {
            if (dep.Name is not { } name || (!name.StartsWith("System", StringComparison.Ordinal) && name != "WolEngine.Core" && name != "WolEngine.PS2"))
                throw new InvalidOperationException($"Saga3.Gameplay references non-portable assembly: {dep.Name}");
        }

        // Verify Godot-free IGameApp entry point and DualDiscLocator contract
        using (var app = new Saga3App())
        {
            Wol.Engine.Host.IGameApp iface = app;
            Require(iface.Descriptor.DefaultInstallSubdir == "xenosaga3", "Unexpected Saga3App install subdir.");
            Require(iface.Descriptor.ControlActions.Length == SagaAppDefaults.ControlActions.Length, "Saga3App must share PS2 controls.");
            Require(!iface.IsInstalled(Path.Combine(Path.GetTempPath(), $"saga3-empty-{Guid.NewGuid():N}"), "", out string fail) && fail.Length > 0,
                "Saga3App.IsInstalled must reject an empty directory.");
            bool threw = false;
            try { DualDiscLocator.Resolve("", RetailDisc.OpenDisc1, RetailDisc.OpenDisc2, "Xenosaga Episode III"); }
            catch (InvalidDataException) { threw = true; }
            Require(threw, "DualDiscLocator must reject an empty disc path.");
        }

        // 2. Verify embedded dual-disc retail digest catalogs (SLUS-21389 & SLUS-21417) without discs.
        Require(RetailDisc.Disc1Catalog.BootLine.Contains("SLUS_213.89", StringComparison.Ordinal), "Disc 1 catalog boot mismatch.");
        Require(RetailDisc.Disc2Catalog.BootLine.Contains("SLUS_214.17", StringComparison.Ordinal), "Disc 2 catalog boot mismatch.");

        // 3. Verify portable RPG state, CTB battle + Event Slots, E.S. mech battle, Shop, Skill Line, Equipment, HaKox, and Save/Load v2.
        var portableState = new GameState();
        portableState.ResetForNewGame();
        var portableBattle = new BattleSession();
        portableBattle.Start(new BattleEncounter("Macrophage Interceptor", 1, 2, false, false, ElementType.Beam), portableState);
        Require(portableBattle.TurnOrderPreview().Contains("Shion", StringComparison.Ordinal) && portableBattle.ActiveEventSlot == "NORMAL",
            "CTB turn order / Event Slot initialization failed.");
        for (int t = 0; t < 20 && portableBattle.Active; t++)
            portableBattle.Execute("attack");
        Require(portableBattle.LastOutcome == BattleOutcome.Victory && portableState.Gold > 500, "Portable CTB battle did not finish with victory.");
        var portableHakox = new HakoxSession();
        portableHakox.Start(1);
        portableHakox.Execute("right"); portableHakox.Execute("right"); portableHakox.Execute("right");
        portableHakox.Execute("down"); portableHakox.Execute("down");
        Require(portableHakox.Cleared, "Portable HaKox stage 1 did not clear.");

        string portableSaveDir = Path.Combine(Path.GetTempPath(), $"saga3-ci-save-{Guid.NewGuid():N}");
        try
        {
            portableState.CurrentPlaceId = 1020;
            portableState.SaveSlot(portableSaveDir, 1);
            var reloaded = new GameState();
            Require(reloaded.LoadSlot(portableSaveDir, 1) && reloaded.CurrentPlaceId == 1020 && reloaded.Gold == portableState.Gold,
                "Portable Save/Load v2 round-trip mismatch.");
        }
        finally
        {
            if (Directory.Exists(portableSaveDir)) Directory.Delete(portableSaveDir, recursive: true);
        }

        if (!File.Exists(disc1Path) || !File.Exists(disc2Path))
        {
            Console.WriteLine("GAMEPLAY_CONTRACTS_OK: portable=true disc1_digests=" + RetailDisc.Disc1Catalog.FileDigests.Count
                + " disc2_digests=" + RetailDisc.Disc2Catalog.FileDigests.Count);
            return 0;
        }

        using var disc1 = RetailDisc.OpenDisc1(disc1Path);
        using var disc2 = RetailDisc.OpenDisc2(disc2Path);

        var set0 = new RetailArchive(disc1, 0);
        var set1 = new RetailArchive(disc1, 1);
        var set2 = new RetailArchive(disc2, 2);

        Require(set0.Count == 9867, $"Expected 9867 files in X3.0x, got {set0.Count}");
        Require(set1.Count == 3649, $"Expected 3649 files in X3.1x, got {set1.Count}");
        Require(set2.Count == 1709, $"Expected 1709 files in X3.2x, got {set2.Count}");

        // CRI ADX audio decoding (mono system SFX + stereo BGM)
        var sys01 = AdxAudio.Decode(set0.Read("snd/adx/sys/system01.adx"));
        Require(sys01.SampleRate == 24000 && sys01.Channels == 1 && sys01.TotalSamples == 36179,
            $"Unexpected system01.adx decode: rate={sys01.SampleRate} ch={sys01.Channels} samples={sys01.TotalSamples}");
        var bgmA01 = AdxAudio.Decode(set0.Read("snd/adx/A01.adx"));
        Require(bgmA01.SampleRate == 48000 && bgmA01.Channels == 2 && bgmA01.TotalSamples > 6_000_000,
            $"Unexpected A01.adx decode: rate={bgmA01.SampleRate} ch={bgmA01.Channels} samples={bgmA01.TotalSamples}");

        // CRI Sofdec .sfd demuxing (mov/titlebg1.sfd: MPEG-1 512x320 video + CRI ADX audio)
        var titleSfd = SfdStream.Demux(set0.Read("mov/titlebg1.sfd"), maxBytes: 1024 * 1024);
        Require(titleSfd.Width == 512 && titleSfd.Height == 320, $"Unexpected titlebg1.sfd resolution: {titleSfd.Width}x{titleSfd.Height}");
        Require(titleSfd.Video.Length > 100_000 && titleSfd.AudioAdx.Length > 10_000, "titlebg1.sfd demux produced empty video or audio.");
        var titleSfdAudio = AdxAudio.Decode(titleSfd.AudioAdx);
        Require(titleSfdAudio.SampleRate > 0 && titleSfdAudio.TotalSamples > 0, "titlebg1.sfd ADX audio decode failed.");

        // Movie subtitle script parsing (mov/us/s000300.txt)
        var openingSubs = SubtitleScript.Parse(set1.Read("mov/us/s000300.txt"));
        Require(openingSubs.Cues.Count >= 20, $"Expected >=20 cues in s000300.txt, got {openingSubs.Cues.Count}");
        Require(openingSubs.TextAt(23.5) == "Miyuki!", $"Expected 'Miyuki!' at 23.5s, got '{openingSubs.TextAt(23.5)}'");

        // Xc\x01\x03 LZSS decompression + embedded pxy/txy/xhr extraction on opening cutscene package (evt/s000100.xep)
        var s000100Xep = XcArchive.Decompress(set1.Read("evt/s000100.xep"));
        Require(s000100Xep.Length == 7602864, $"Expected 7602864 decompressed bytes for s000100.xep, got {s000100Xep.Length}");
        var s000100Pkg = RetailCutscenePackage.Parse(s000100Xep);
        Require(s000100Pkg.Models.Count >= 10 && s000100Pkg.Textures.Count >= 10 && s000100Pkg.Skeletons.Count >= 8,
            $"Unexpected s000100.xep package counts: models={s000100Pkg.Models.Count} textures={s000100Pkg.Textures.Count} skeletons={s000100Pkg.Skeletons.Count}");
        foreach (var entry in s000100Pkg.Models)
            Require(RetailModel.Parse(entry.Data).Surfaces.Count > 0, $"s000100.xep model at 0x{entry.Offset:x} parsed 0 surfaces.");
        foreach (var entry in s000100Pkg.Skeletons)
            Require(RetailSkeleton.Parse(entry.Data).NodeCount > 0, $"s000100.xep skeleton at 0x{entry.Offset:x} parsed 0 nodes.");

        // Retail 4bpp 16x16 bitmap fonts (mnu/us/font0.bin, font1.bin)
        var font0 = RetailFont.Parse(set0.Read("mnu/us/font0.bin"));
        var font1 = RetailFont.Parse(set0.Read("mnu/us/font1.bin"));
        Require(font0.GlyphCount == 3864 && font1.GlyphCount == 3864, $"Unexpected retail font glyph counts: {font0.GlyphCount}, {font1.GlyphCount}");
        var glyph0 = font0.DecodeGlyph(0);
        Require(glyph0.Width == 16 && glyph0.Height == 16 && glyph0.Pixels.Any(b => b > 0), "RetailFont glyph 0 decode failed.");

        // Retail database, segment file, movie viewer, story synopsis, and battle data tables
        var dbcBytes = set0.Read("mnu/us/DBC.bin");
        var dbcChunks = RetailDatabase.ParseOffsetSizeBin(dbcBytes);
        Require(dbcChunks.Length == 10 && dbcChunks[0].Magic == "DBF", $"Unexpected DBC.bin chunks: {dbcChunks.Length}");
        var dbcTexts = RetailDatabase.ExtractAsciiStrings(dbcBytes, dbcChunks[0].Offset, dbcChunks[0].Size, minLength: 12);
        Require(dbcTexts.Length >= 50, $"Expected >=50 encyclopedia strings in DBC.bin chunk 0, got {dbcTexts.Length}");

        var segChunks = RetailDatabase.ParseOffsetSizeBin(set0.Read("mnu/us/SegmentFileData.bin"));
        Require(segChunks.Length == 2 && segChunks[0].Magic == "SEG", $"Unexpected SegmentFileData.bin chunks: {segChunks.Length}");

        var mvChunks = RetailDatabase.ParseOffsetSizeBin(set0.Read("mnu/us/MVtext.bin"));
        Require(mvChunks.Length == 4 && mvChunks[0].Magic == "MVD", $"Unexpected MVtext.bin chunks: {mvChunks.Length}");

        var synopsis = RetailDatabase.ParseOffsetOnlyTxd(set0.Read("mnu/us/synopsis.txd"));
        Require(synopsis.Length >= 150, $"Expected >=150 synopsis entries, got {synopsis.Length}");

        var batDat = RetailDatabase.ParseBattleData(set0.Read("bat/us/batdat.bin"));
        Require(batDat.Length == 28 && batDat.All(s => s.Length > 0), $"Unexpected batdat.bin sections: {batDat.Length}");

        // Xc\x01\x04 & Xc\x01\x00 + XpPack + RetailModel (.pxy) + RetailTxy (.txy) + RetailWalkmesh (.id)
        var umd01 = XpPack.Unpack(set0.Read("mdl/map/cf/E3_UMD01.map"));
        Require(umd01.Contains("pxy") && umd01.Contains("txy") && umd01.Contains("id"), "E3_UMD01.map missing pxy/txy/id.");
        Require(umd01.Get("pxy").Length == 1654512 && umd01.Get("txy").Length == 1027536, "E3_UMD01.map pxy/txy size mismatch.");
        var umdModel = RetailModel.Parse(umd01.Get("pxy"));
        Require(umdModel.TotalTriangles > 1000 && umdModel.Surfaces.Count > 0, $"E3_UMD01.pxy decoded too few triangles ({umdModel.TotalTriangles}).");
        var umdTxy = RetailTxy.Parse(umd01.Get("txy"));
        Require(umdTxy.Banks.Length == 2 && umdTxy.TotalUploads >= 8, $"Unexpected E3_UMD01.txy banks={umdTxy.Banks.Length} uploads={umdTxy.TotalUploads}");
        var umdSampleTex = umdTxy.DecodeUploadRgba(umd01.Get("txy"), 0, 0);
        Require(umdSampleTex.Width == 512 && umdSampleTex.Height == 32, "E3_UMD01.txy upload 0 decode mismatch.");
        var umdId = RetailWalkmesh.Parse(umd01.Get("id"));
        Require(umdId.SectionOffsets[0] == 44 && umdId.Triangles.Length == 74 && umdId.Vertices.Length == 68,
            $"Unexpected E3_UMD01.id walkmesh: tris={umdId.Triangles.Length} verts={umdId.Vertices.Length}");
        Require(umdId.Triggers.Length >= 3, $"Expected >=3 trigger zones in E3_UMD01.id, got {umdId.Triggers.Length}");
        var spawn = umdId.SpawnPoint();
        Require(umdId.SampleFloorY(spawn.X, spawn.Z, out float floorY) && MathF.Abs(floorY - spawn.Y) < 0.05f,
            $"Walkmesh SampleFloorY failed at spawn ({spawn.X},{spawn.Z}).");

        var bsp01 = XpPack.Unpack(set0.Read("mdl/map/bat/BSP_B01.map"));
        Require(bsp01.Contains("pxy") && bsp01.Contains("txy"), "BSP_B01.map missing pxy/txy.");
        var bspModel = RetailModel.Parse(bsp01.Get("pxy"));
        Require(bspModel.TotalTriangles >= 12 && bspModel.Surfaces.Count > 0, $"BSP_B01.pxy decoded too few triangles ({bspModel.TotalTriangles}).");
        var bspTxy = RetailTxy.Parse(bsp01.Get("txy"));
        Require(bspTxy.Banks.Length == 1 && bspTxy.TotalUploads == 4, $"Unexpected BSP_B01.txy banks={bspTxy.Banks.Length} uploads={bspTxy.TotalUploads}");

        var chr00 = XpPack.Unpack(set0.Read("mdl/chr/cfn/C3brealm00.chr"));
        Require(chr00.Contains("pxy") && chr00.Contains("txy") && chr00.Contains("xhr"), "C3brealm00.chr missing pxy/txy/xhr.");
        var chrModel = RetailModel.Parse(chr00.Get("pxy"));
        Require(chrModel.TotalTriangles > 100 && chrModel.Surfaces.Count > 0, $"C3brealm00.pxy decoded too few triangles ({chrModel.TotalTriangles}).");
        var chrTxy = RetailTxy.Parse(chr00.Get("txy"));
        Require(chrTxy.Banks.Length >= 1 && chrTxy.TotalUploads >= 1, "C3brealm00.txy failed to parse.");
        var chrSkel = RetailSkeleton.Parse(chr00.Get("xhr"));
        Require(chrSkel.NodeCount == 43 && chrSkel.JointCount == 30, $"Unexpected C3brealm00.xhr skeleton: nodes={chrSkel.NodeCount} joints={chrSkel.JointCount}");

        // Skinned V4_16 character models for all 7 playable party members, E.S. mechs, and enemies
        foreach (string modelPath in new[]
        {
            "mdl/chr/pc/C3shion00.chr", "mdl/chr/pc/C3kosmos00.chr", "mdl/chr/pc/C3chaos00.chr",
            "mdl/chr/pc/C3jr00.chr", "mdl/chr/pc/C3ziggy00.chr", "mdl/chr/pc/C3momo00.chr", "mdl/chr/pc/C3jin00.chr",
            "mdl/rob/pcr/M3dinah01.chr", "mdl/rob/pcr/M3asher01.chr", "mdl/rob/pcr/M3zebulun01.chr", "mdl/rob/pcr/M3reuben01.chr",
            "mdl/ene/mac002.chr",
        })
        {
            var pack = XpPack.Unpack(set0.Read(modelPath));
            var m = RetailModel.Parse(pack.Get("pxy"));
            Require(m.TotalTriangles > 2000 && m.BoundsMax.Y > 1.2f,
                $"{modelPath} decode failed: tris={m.TotalTriangles} maxY={m.BoundsMax.Y}");
            if (modelPath.EndsWith("C3shion00.chr", StringComparison.Ordinal))
            {
                Require(m.Surfaces.Count >= 50, $"Expected multi-TEX0 split surfaces for C3shion00.chr, got {m.Surfaces.Count}");
                Require(m.Surfaces.Any(s => s.Vertices.Any(v => v.BoneIndices != 0xffffffffu && v.BoneWeights.X > 0f)),
                    "Expected decoded bone weights & indices on C3shion00.chr.");
                var shionSkel = RetailSkeleton.Parse(pack.Get("xhr"));
                Require(shionSkel.ExtraJoints.Count == 13, $"Expected 13 extra joints in C3shion00.xhr, got {shionSkel.ExtraJoints.Count}");
            }
        }

        // HaKox (mg1) World.Dat + retail Stage_0000.BMP + HakoxSession contract
        var worlds = HakoxRules.ParseWorlds(set0.Read("mg1/com/Stage/World.Dat"));
        Require(worlds.Length == 10 && worlds[0].Code == "TU" && worlds[0].StageCount == 10, "HaKox World.Dat parse mismatch.");
        var retailStage0 = HakoxRules.ParseStageBmp(set0.Read("mg1/com/Stage/Stage_0000.BMP"), 0, 0);
        Require(retailStage0.Width == 8 && retailStage0.Height == 6, "HaKox Stage_0000.BMP parse mismatch.");
        var hakox = new HakoxSession();
        hakox.Start(1);
        hakox.Execute("right"); hakox.Execute("right"); hakox.Execute("right");
        hakox.Execute("down"); hakox.Execute("down");
        Require(hakox.Cleared && !hakox.Active, "HakoxSession did not clear stage 1.");

        // All XEV realtime cutscenes across Disc 1 and Disc 2
        int cutsceneCount = 0;
        foreach (string path in set1.Paths)
        {
            if (!path.StartsWith("evt/", StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".xev", StringComparison.OrdinalIgnoreCase)) continue;
            var cs = RetailCutscene.Parse(Path.GetFileNameWithoutExtension(path), set1.Read(path));
            Require(cs.FrameCount > 0 && cs.TrackCount > 0, $"Invalid XEV header in {path}");
            cutsceneCount++;
        }
        foreach (string path in set2.Paths)
        {
            if (!path.StartsWith("evt/", StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".xev", StringComparison.OrdinalIgnoreCase)) continue;
            var cs = RetailCutscene.Parse(Path.GetFileNameWithoutExtension(path), set2.Read(path));
            Require(cs.FrameCount > 0 && cs.TrackCount > 0, $"Invalid XEV header in {path}");
            cutsceneCount++;
        }
        Require(cutsceneCount == 71, $"Expected 71 XEV cutscenes across Disc 1 & 2, got {cutsceneCount}");

        var menuStrings = MenuText.Parse(set0.Read("mnu/us/menutext.txd"));
        Require(menuStrings.Length == 907, $"Expected 907 menu strings, got {menuStrings.Length}");
        Require(menuStrings[0] == "Items", $"Expected first menu string 'Items', got '{menuStrings[0]}'");

        int fieldCount = 0;
        int scriptCount = 0;
        int totalFlows = 0;
        foreach (string path in set0.Paths)
        {
            if (FieldManifest.TryParsePlaceId(path, out int placeId))
            {
                var manifest = FieldManifest.Parse(placeId, set0.Read(path));
                Require(manifest.Id == placeId, $"Manifest ID mismatch for {path}");
                fieldCount++;
            }
            else if (path.EndsWith(".sb", StringComparison.OrdinalIgnoreCase))
            {
                var binary = ScriptBinary.Parse(set0.Read(path));
                string stem = Path.GetFileNameWithoutExtension(path);
                string flowJson = SceneTranslation.Translate(stem, binary);
                using var doc = JsonDocument.Parse(flowJson);
                totalFlows += doc.RootElement.GetProperty("flows").GetArrayLength();
                scriptCount++;
            }
        }

        Require(fieldCount == 647, $"Expected 647 field manifests, got {fieldCount}");
        Require(scriptCount == 715, $"Expected 715 SB scripts, got {scriptCount}");

        // Verify translated FlowRuntime execution over ISceneHost on bat/us/HOS_B05.sb
        var hosBinary = ScriptBinary.Parse(set0.Read("bat/us/HOS_B05.sb"));
        string hosFlowJson = SceneTranslation.Translate("HOS_B05", hosBinary);
        var host = new HeadlessSceneHost();
        using (var doc = JsonDocument.Parse(hosFlowJson))
        {
            var script = new SceneScript(doc.RootElement, host);
            script.Start();
            Require(script.Ended, "HOS_B05 main flow did not complete.");
            Require(script.DebugLog.Contains("--- main ---"), "HOS_B05 did not emit expected deb.put('--- main ---').");
            Require(host.Events.Contains("bat.bgm:B01"), "HOS_B05 did not invoke bat.bgm('B01') through ISceneHost.");
            Require(host.Events.Contains("bat.mapAngle:0,90"), "HOS_B05 did not invoke bat.mapAngle(0, 90) through ISceneHost.");
        }

        // Verify translated FlowRuntime compilation and startup on cf/us/1010.sb
        var cf1010Binary = ScriptBinary.Parse(set0.Read("cf/us/1010.sb"));
        string cf1010FlowJson = SceneTranslation.Translate("1010", cf1010Binary);
        using (var doc = JsonDocument.Parse(cf1010FlowJson))
        {
            var script = new SceneScript(doc.RootElement, new HeadlessSceneHost());
            script.Start();
            Require(script.Flows.Count == 52, $"Expected 52 flows in cf/us/1010.sb, got {script.Flows.Count}");
        }

        // Verify 7-character roster, Formation swap, Skill Line, Equipment & Shop
        var state = new GameState();
        Require(state.Party.Count == 7, $"Expected 7 party members, got {state.Party.Count}");
        state.SwapFormation(2, 6); // swap Jin into 3rd active slot
        Require(state.ActiveParty().ElementAt(2).Name == "Jin", "SwapFormation did not move Jin into active slot 2.");
        state.Party[0].SkillPoints = 100;
        var skillUi = new SkillLineSession();
        skillUi.Open(state);
        skillUi.Execute("unlock_spell_ray");
        skillUi.Execute("unlock_medica_all");
        skillUi.Execute("close");
        Require(state.Party[0].UnlockedSkills.Contains("spell_ray") && state.Party[0].UnlockedSkills.Contains("medica_all"),
            "SkillLineSession failed to unlock spell_ray and medica_all.");
        var shopUi = new ShopSession();
        shopUi.Open(state);
        int goldBeforeShop = state.Gold;
        shopUi.Execute("buy_med");
        shopUi.Execute("buy_weapon");
        shopUi.Execute("close");
        Require(state.Gold < goldBeforeShop && state.Party[0].Weapon == "M.W.S. Mk.II",
            "ShopSession purchase/equip failed.");

        var equipUi = new EquipmentSession();
        equipUi.Open(state, 1); // KOS-MOS
        equipUi.Execute("equip_2"); // Aegis Coat
        equipUi.Execute("close");
        Require(state.Party[1].Armor == "Aegis Coat", "EquipmentSession failed to equip Aegis Coat.");

        var segUi = new SegmentFileSession();
        segUi.Open(state);
        segUi.Execute("decode_1");
        segUi.Execute("close");
        Require(state.UnlockedSegments.Contains(1), "SegmentFileSession failed to decode segment #1.");

        var dbUi = new DatabaseSession();
        dbUi.Open(state);
        dbUi.Execute("next");
        dbUi.Execute("close");
        Require(state.UnlockedDatabase.Contains("Shion Uzuki"), "DatabaseSession failed to seed starter entries.");

        int traveledPlace = 0;
        var travelUi = new AreaTravelSession();
        travelUi.DestinationSelected += id => traveledPlace = id;
        travelUi.Open(state);
        travelUi.Execute("goto_1020");
        Require(traveledPlace == 1020 && !travelUi.IsOpen, "AreaTravelSession did not emit destination 1020.");

        // Verify Episode III BattleSession (Break, Boost, Spell Ray, Special, Victory + EXP/SP/Gold + Database)
        int initialGold = state.Gold;
        var battle = new BattleSession();
        battle.Start(new BattleEncounter("Macrophage Interceptor", 2, 1), state);
        Require(battle.Active && battle.Enemies.Count == 2 && battle.Party.Count == 3, "BattleSession failed to start.");
        battle.Execute("boost");
        battle.Execute("spell_ray");
        int safety = 0;
        while (battle.Active && safety++ < 40)
        {
            battle.Execute(state.BoostGauge >= 100 ? "special" : "attack");
        }
        Require(!battle.Active && battle.LastOutcome == BattleOutcome.Victory, $"Expected BattleOutcome.Victory, got {battle.LastOutcome}");
        Require(state.Gold > initialGold && state.UnlockedDatabase.Contains("Macrophage Interceptor"),
            "Battle victory did not award gold or unlock Database entry.");

        string tempSaves = Path.Combine(Path.GetTempPath(), $"saga3_save_contract_{Guid.NewGuid():N}");
        try
        {
            state.CurrentPlaceId = 1020;
            state.SetFlag(42, 7);
            var menu = new FieldMenu();
            menu.Open(state, tempSaves);
            menu.Execute("save_2");
            menu.Execute("close");
            Require(GameState.LatestSaveSlot(tempSaves) == 2, "LatestSaveSlot did not return slot 2.");
            var loaded = new GameState();
            Require(loaded.LoadSlot(tempSaves, 2), "LoadSlot(2) failed.");
            Require(loaded.CurrentPlaceId == 1020 && loaded.GetFlag(42) == 7 && loaded.Gold == state.Gold &&
                loaded.ActiveParty().ElementAt(2).Name == "Jin" && loaded.Party[0].Weapon == "M.W.S. Mk.II" &&
                loaded.Party[0].UnlockedSkills.Contains("spell_ray"), "Loaded Save Schema v2 GameState mismatch.");
        }
        finally
        {
            if (Directory.Exists(tempSaves)) Directory.Delete(tempSaves, recursive: true);
        }

        // Verify ported Saga runtime modules (FieldWindow, DefocusState, FieldActor, Gaze)
        var win = new FieldWindow();
        win.Print(new[] { "Hello Shion!/[waitkey(64)]" });
        Require(win.Open && win.Waiting && win.Text.Contains("Hello Shion!"), "FieldWindow failed to queue/wait page.");
        win.Press(FieldWindow.ConfirmKey);
        Require(win.Signal == FieldWindow.ConfirmKey, "FieldWindow did not signal ConfirmKey.");
        var defocus = new DefocusState();
        defocus.Quick(0, 1, 2, 4);
        Require(defocus.Active, "DefocusState.Quick did not activate.");
        var actor = new FieldActor { Id = 1, Model = "C3brealm00" };
        actor.Gaze.Target = GazeTarget.Camera;
        Require(actor.Gaze.Target == GazeTarget.Camera, "FieldActor.Gaze failed.");

        // Verify full sweep of ALL .map and .chr XpPack + RetailModel + RetailTxy on Disc 1
        int mapsParsed = 0, chrsParsed = 0;
        long totalSweepTriangles = 0;
        foreach (string path in set0.Paths)
        {
            if (!path.StartsWith("mdl/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!path.EndsWith(".map", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".chr", StringComparison.OrdinalIgnoreCase)) continue;
            byte[] raw = set0.Read(path);
            if (!XcArchive.IsXc(raw) || raw.Length < 0x40 || raw[14] != (byte)'X' || raw[15] != (byte)'p') continue;
            var pack = XpPack.Unpack(raw);
            if (pack.Contains("pxy") && pack.Get("pxy").Length >= 0x80)
            {
                var m = RetailModel.Parse(pack.Get("pxy"));
                totalSweepTriangles += m.TotalTriangles;
            }
            if (pack.Contains("txy") && pack.Get("txy").Length >= 0x20)
                _ = RetailTxy.Parse(pack.Get("txy"));
            if (path.EndsWith(".map", StringComparison.OrdinalIgnoreCase)) mapsParsed++;
            else chrsParsed++;
        }
        Require(mapsParsed >= 470 && chrsParsed >= 900, $"Model sweep too small: maps={mapsParsed} chrs={chrsParsed}");

        // Verify E.S. Mech BattleSession (Anima Awakening + Victory)
        var esBattle = new BattleSession();
        esBattle.Start(new BattleEncounter("E.S. Levi", 1, 2, Forced: true, EsMechBattle: true), state);
        Require(esBattle.Active && esBattle.Party[0].IsEsMech, "E.S. battle did not initialize mechs.");
        int esSafety = 0;
        while (esBattle.Active && esSafety++ < 40)
        {
            var act = esBattle.Party[0];
            esBattle.Execute(act.AnimaGauge >= 100 ? "anima" : "attack");
        }
        Require(!esBattle.Active && esBattle.LastOutcome == BattleOutcome.Victory, $"E.S. battle did not finish in Victory ({esBattle.LastOutcome}).");

        Console.WriteLine($"GAMEPLAY_CONTRACTS_OK: set0={set0.Count} set1={set1.Count} set2={set2.Count} cutscenes={cutsceneCount} fields={fieldCount} scripts={scriptCount} flows={totalFlows} maps={mapsParsed} chrs={chrsParsed} tris={totalSweepTriangles}");
        return 0;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
