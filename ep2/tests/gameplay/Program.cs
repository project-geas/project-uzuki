// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Installation;
using Wol.Games.Saga2.Runtime;

namespace Wol.Games.Saga2.Tests.Gameplay;

/// <summary>
/// Plain .NET 10 headless contract suite for <c>Saga2.Gameplay</c>.
/// Verifies dual-disc retail identity, all three XENOSAGA archive sets, CRI ADX decoding, movie subtitles,
/// menu strings, all 314 field manifests, and all 352 SB v1.0 + SBL v1.0 scripts translated into wol-engine
/// FlowRuntime programs executed over <see cref="ISceneHost"/>.
/// </summary>
public static class Program
{
    private sealed class HeadlessSceneHost : ISceneHost
    {
        public List<string> Events { get; } = new();

        public void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives)
        {
            natives["runtime.System"] = (_, call) => Events.Add($"runtime.System:{call.Ints[0]}");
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
        string installRoot = ".work/install";
        foreach (string arg in args)
        {
            if (arg.StartsWith("--disc1=", StringComparison.Ordinal)) disc1Path = arg["--disc1=".Length..];
            else if (arg.StartsWith("--disc2=", StringComparison.Ordinal)) disc2Path = arg["--disc2=".Length..];
            else if (arg.StartsWith("--install-root=", StringComparison.Ordinal)) installRoot = arg["--install-root=".Length..];
        }

        // Verify Saga2.Gameplay has zero Godot/host engine dependencies (matches Saga's strict boundary)
        foreach (var reference in typeof(GameState).Assembly.GetReferencedAssemblies())
        {
            string name = reference.Name ?? "";
            Require(name.StartsWith("System", StringComparison.Ordinal) || name is "WolEngine.Core" or "WolEngine.PS2",
                $"Saga2.Gameplay must not reference host assembly '{name}'.");
        }

        // Verify Godot-free IGameApp entry point and DualDiscLocator contract
        using (var app = new Saga2App())
        {
            Wol.Engine.Host.IGameApp iface = app;
            Require(iface.Descriptor.DefaultInstallSubdir == "xenosaga2", "Unexpected Saga2App install subdir.");
            Require(iface.Descriptor.ControlActions.Length == SagaAppDefaults.ControlActions.Length, "Saga2App must share PS2 controls.");
            Require(!iface.IsInstalled(Path.Combine(Path.GetTempPath(), $"saga2-empty-{Guid.NewGuid():N}"), "", out string fail) && fail.Length > 0,
                "Saga2App.IsInstalled must reject an empty directory.");
            bool threw = false;
            try { DualDiscLocator.Resolve("", RetailDisc.OpenDisc1, RetailDisc.OpenDisc2, "Xenosaga Episode II"); }
            catch (InvalidDataException) { threw = true; }
            Require(threw, "DualDiscLocator must reject an empty disc path.");
        }

        // Portable-core unit contracts (run in CI without retail disc images)
        {
            var unitState = new GameState();
            unitState.SetFlag(42, 7);
            Require(unitState.GetFlag(42) == 7, "GameState flag roundtrip failed.");
            var unitBattle = new BattleSession();
            unitBattle.Start(new BattleEncounter("U-TIC Soldier", 2, 1, AttackZone.B, AttackZone.C), unitState);
            Require(unitBattle.Active && unitBattle.Enemies.Count == 2, "Portable BattleSession did not start.");
            unitBattle.Execute("stock");
            unitBattle.Execute("zone_b");
            unitBattle.Execute("escape");
            Require(!unitBattle.Active && unitBattle.LastOutcome == BattleOutcome.Escaped, "Portable BattleSession escape failed.");
            var unitWindow = new FieldWindow();
            unitWindow.Print(new[] { "Hello/[waitkey(64)]/[close()]" });
            Require(unitWindow.Open && unitWindow.Waiting && unitWindow.Text.Contains("Hello", StringComparison.Ordinal), "Shared FieldWindow contract failed.");
        }

        if (!File.Exists(disc1Path) || !File.Exists(disc2Path))
        {
            Console.WriteLine("GAMEPLAY_CONTRACTS_OK: portable-core verified (local disc images not present)");
            return 0;
        }

        using var disc1 = RetailDisc.OpenDisc1(disc1Path);
        using var disc2 = RetailDisc.OpenDisc2(disc2Path);

        var set0 = new RetailArchive(disc1, 0);
        var set1 = new RetailArchive(disc1, 1);
        var set2 = new RetailArchive(disc2, 2);

        Require(set0.Count == 8605, $"Expected 8605 files in XENOSAGA.0x, got {set0.Count}");
        Require(set1.Count == 233, $"Expected 233 files in XENOSAGA.1x, got {set1.Count}");
        Require(set2.Count == 192, $"Expected 192 files in XENOSAGA.2x, got {set2.Count}");

        // ARX\0 decompression (yajima/title.bin & yajima/title2.bin 512x448 RGBA + yajima/titleobj.xtx XTX\0)
        byte[] titleLogo = ArxArchive.Extract(set0.Read("yajima/title.bin"));
        Require(titleLogo.Length == 512 * 448 * 4, $"Unexpected unpacked yajima/title.bin length: {titleLogo.Length}");
        byte[] titleLogo2 = ArxArchive.Extract(set0.Read("yajima/title2.bin"));
        Require(titleLogo2.Length == 512 * 448 * 4, $"Unexpected unpacked yajima/title2.bin length: {titleLogo2.Length}");
        byte[] titleObj = ArxArchive.Extract(set0.Read("yajima/titleobj.xtx"));
        Require(titleObj.Length == 51920 && titleObj[0] == 'X' && titleObj[1] == 'T' && titleObj[2] == 'X' && titleObj[3] == 0,
            $"Unexpected unpacked yajima/titleobj.xtx: len={titleObj.Length}");

        // CRI ADX stereo BGM decoding (yajima/M-01.adx, field BGM, battle BGM, victory fanfare)
        var titleBgm = AdxAudio.Decode(set0.Read("yajima/M-01.adx"));
        Require(titleBgm.SampleRate == 48000 && titleBgm.Channels == 2 && titleBgm.TotalSamples == 6929610,
            $"Unexpected M-01.adx decode: rate={titleBgm.SampleRate} ch={titleBgm.Channels} samples={titleBgm.TotalSamples}");
        var fieldBgm = AdxAudio.Decode(set0.Read("sound/adx/CF_OLM02_01.adx"));
        var battleBgm = AdxAudio.Decode(set0.Read("sound/adx/battle01.adx"));
        var fanfare = AdxAudio.Decode(set0.Read("sound/adx/fanfale01.adx"));
        Require(fieldBgm.TotalSamples > 0 && battleBgm.TotalSamples > 0 && fanfare.TotalSamples > 0,
            "Failed to decode retail field/battle/fanfare ADX tracks.");

        // Movie subtitle script parsing (movie/en/s010100.txt)
        var openingSubs = SubtitleScript.Parse(set1.Read("movie/en/s010100.txt"));
        Require(openingSubs.Cues.Count >= 20, $"Expected >=20 cues in s010100.txt, got {openingSubs.Cues.Count}");
        Require(openingSubs.TextAt(15.0).Contains("actual footage", StringComparison.Ordinal),
            $"Unexpected opening subtitle at 15.0s: '{openingSubs.TextAt(15.0)}'");

        // CRI Sofdec .sfd demux + ADX audio decode + PS2Movie MPEG-2 PS re-mux decode on opening FMV (movie/s010100.sfd, first 2 MB)
        var openingSfd = SfdStream.Demux(set1.ReadPrefix("movie/s010100.sfd", 2 * 1024 * 1024));
        Require(openingSfd.Width > 0 && openingSfd.Height > 0 && openingSfd.Video.Length > 0,
            $"Unexpected s010100.sfd video demux: {openingSfd.Width}x{openingSfd.Height} bytes={openingSfd.Video.Length}");
        Require(openingSfd.AudioAdx.Length >= 20, $"Expected ADX audio in s010100.sfd, got {openingSfd.AudioAdx.Length} bytes");
        var openingSfdAudio = AdxAudio.Decode(openingSfd.AudioAdx);
        Require(openingSfdAudio.SampleRate > 0 && openingSfdAudio.TotalSamples > 0,
            $"Unexpected s010100.sfd ADX decode: rate={openingSfdAudio.SampleRate} samples={openingSfdAudio.TotalSamples}");
        using (var sfdMovie = openingSfd.OpenMovie())
        {
            int decodedFrames = 0;
            int w = 0, h = 0;
            for (int f = 0; f < 5 && sfdMovie.TryReadPicture(out var pic) && pic is { } frame; f++)
            {
                w = frame.Width;
                h = frame.Height;
                decodedFrames++;
            }
            Require(decodedFrames >= 5 && w == 512 && h == 448 && sfdMovie.Sound.SampleRate == 48000 && sfdMovie.Sound.Pcm.Length > 0,
                $"SfdStream.OpenMovie failed on s010100.sfd (decoded={decodedFrames}, {w}x{h}, rate={sfdMovie.Sound.SampleRate})");
        }

        // Opening 3D field model (E2_KML01.pxy), texture bank (E2_KML01.txy), and walkmesh (E2_KML01.id)
        var kmlModel = RetailModel.Parse(set0.Read("model/map/E2_KML01.pxy"));
        Require(kmlModel.Surfaces.Count >= 200 && kmlModel.TotalTriangles > 0,
            $"Expected per-material split surfaces (>=200) in E2_KML01.pxy, got surfaces={kmlModel.Surfaces.Count} tris={kmlModel.TotalTriangles}");
        var kmlTxy = RetailTxy.Parse(set0.Read("model/map/E2_KML01.txy"));
        Require(kmlTxy.Banks.Length > 0 && kmlTxy.TotalUploads > 0,
            $"Expected texture uploads in E2_KML01.txy, got banks={kmlTxy.Banks.Length} uploads={kmlTxy.TotalUploads}");
        var kmlWalk = RetailWalkmesh.Parse(set0.Read("model/map/E2_KML01.id"));
        Require(kmlWalk.TotalBytes == 4080 && kmlWalk.Triangles.Count == 57,
            $"Unexpected E2_KML01.id walkmesh: bytes={kmlWalk.TotalBytes} tris={kmlWalk.Triangles.Count}");
        Require(RetailWalkmesh.Parse(set0.Read("model/map/E2_MIL02.id")).Triangles.Count == 338,
            "Expected 338 walkable triangles in E2_MIL02.id.");
        Require(RetailWalkmesh.Parse(set0.Read("model/map/E2_ELS01.id")).Triangles.Count == 76,
            "Expected 76 walkable triangles in E2_ELS01.id.");
        Require(RetailWalkmesh.Parse(set0.Read("model/map/E2_SUI01.id")).Triangles.Count == 1288,
            "Expected 1288 walkable triangles in E2_SUI01.id.");
        Require(kmlWalk.TrySampleHeight(kmlWalk.SpawnPoint.X, kmlWalk.SpawnPoint.Z, out float spawnY),
            "Walkmesh failed to sample height at SpawnPoint.");
        var clampedFar = kmlWalk.ClampMove(kmlWalk.SpawnPoint, kmlWalk.SpawnPoint + new System.Numerics.Vector3(500f, 0f, 500f));
        Require(System.Numerics.Vector3.Distance(clampedFar, kmlWalk.SpawnPoint) < 1e-3f,
            "Walkmesh ClampMove failed to block far out-of-bounds movement.");

        // Skeleton joints (chaos00.xhr) and XAC animation clip metadata + decoded keyframe tracks (motion/chaos00.xap)
        var chaosSkel = RetailSkeleton.Parse(set0.Read("model/char/pc/chaos00.xhr"));
        Require(chaosSkel.Joints.Count == 30, $"Expected 30 joints in chaos00.xhr, got {chaosSkel.Joints.Count}");
        var chaosMot = RetailMotion.Parse(set0.Read("motion/chaos00.xap"), decodeTracks: true);
        Require(chaosMot.Clips.Length == 22 && chaosMot.Clips[1].Tracks.Length == 30,
            $"Unexpected XAC tracks in motion/chaos00.xap: clips={chaosMot.Clips.Length}");
        var (hip0, _, _) = chaosMot.Clips[1].SampleJoint(1, 0.0f);
        var (hipMid, _, _) = chaosMot.Clips[1].SampleJoint(1, 0.4f);
        Require(hip0.Y > 0.5f && hipMid.Y > 0.5f && MathF.Abs(hipMid.Y - hip0.Y) > 1e-3f,
            $"Expected animated pelvis Y curve in motion/chaos00.xap clip 1, got y0={hip0.Y} yMid={hipMid.Y}");

        // Character 3D models (chaos00.pxy + canan01.pxy)
        var chaosModel = RetailModel.Parse(set0.Read("model/char/pc/chaos00.pxy"));
        Require(chaosModel.TotalTriangles > 0, $"Expected 3D triangles in chaos00.pxy, got {chaosModel.TotalTriangles}");
        var cananModel = RetailModel.Parse(set0.Read("model/char/npc/canan01.pxy"));
        Require(cananModel.TotalTriangles > 0, $"Expected 3D triangles in canan01.pxy, got {cananModel.TotalTriangles}");

        // Episode II Stock / Zone Break / Analyze / Ether / Double Tech / Boost combat
        var state = new GameState();
        var battle = new BattleSession();
        battle.Start(new BattleEncounter("U-TIC Soldier", EnemyCount: 1, EnemyLevel: 1, AttackZone.B, AttackZone.C), state);
        battle.Party[1].Hp = 0;
        battle.Execute("item");
        Require(battle.Party[1].Alive && state.ItemCount("Revive") == 1, "Battle Revive item did not revive KO'd party member.");
        battle.Execute("analyze");
        Require(battle.Enemies[0].Analyzed, "Analyze did not mark enemy as analyzed.");
        battle.Execute("ether"); // casts Aura Sword when full HP
        battle.Execute("stock");
        battle.Execute("double_tech"); // unleashes Double Tech (100 Boost + 1 Stock)
        int safety = 0;
        while (battle.Active && safety++ < 20)
            battle.Execute(state.BoostGauge >= 100 ? "boost" : (safety % 2 == 0 ? "zone_b" : "zone_c"));
        Require(battle.LastOutcome == BattleOutcome.Victory, $"Expected BattleOutcome.Victory, got {battle.LastOutcome}");
        Require(state.Party[0].Exp > 0 && state.Party[0].SkillPoints > 0 && state.Party[0].ClassPoints > 0,
            "Battle victory did not grant EXP/SP/CP rewards.");

        Require(state.UnlockSkill("Analyze", spCost: 10, cpCost: 5), "Failed to unlock Analyze skill with earned SP/CP.");
        Require(state.CompleteGsCampaign(1), "Failed to complete G.S. Campaign #1.");
        Require(state.OpenSegmentAddress(1), "Failed to open Segment Address #1.");
        Require(state.EsCoPilots["E.S. Reuben"] == "Jin", "Missing E.S. Reuben co-pilot Jin.");

        // Portable FieldWindow, FieldActor, DefocusState, and FieldMenu contracts
        var win = new FieldWindow();
        win.Print(new[] { "/[label(chaos)]It's a save point./[waitkey(64)]/[close()]" });
        Require(win.Waiting && win.Speaker == "chaos" && win.Text.Contains("save point", StringComparison.Ordinal), "FieldWindow paging failed.");
        win.Press(FieldWindow.ConfirmKey);
        Require(!win.Open && win.TakeSignal() == FieldWindow.ConfirmKey, "FieldWindow confirm signal failed.");
        var actor = new FieldActor { Model = "model/char/pc/chaos00.pxy", Id = 1 };
        Require(actor.GetArgument(2, 2) == -1, "FieldActor default argument block failed.");
        var defocus = new DefocusState();
        defocus.Set(0, 6, new[] { 0, unchecked((int)0x80ffffff), 0, 0, 512, 448 });
        var effects = new List<DefocusEffect>();
        defocus.Advance(effects);
        Require(defocus.Active && effects.Count == 1, "DefocusState advance failed.");

        // E.S. Mech Battle (E.S. Asher / E.S. Dinah / E.S. Zebulun) + Zone A + Co-pilots
        Require(state.EsCoPilots["E.S. Asher"] == "Canaan" && state.EsCoPilots["E.S. Dinah"] == "KOS-MOS", "Default E.S. co-pilots mismatch.");
        battle.Start(new BattleEncounter("A.M.W.S. Guard", EnemyCount: 1, EnemyLevel: 1, AttackZone.A, AttackZone.B, IsEsBattle: true), state);
        Require(battle.Party.Count == 4 && battle.Party[0].Name == "E.S. Asher", "E.S. battle did not deploy all 4 E.S. units.");
        int esGuard = 0;
        while (battle.Active && esGuard++ < 30)
            battle.Execute(state.BoostGauge >= 100 ? "boost" : (esGuard % 2 == 0 ? "zone_a" : "zone_b"));
        Require(battle.LastOutcome == BattleOutcome.Victory, $"Expected E.S. BattleOutcome.Victory, got {battle.LastOutcome}");

        // Full story boss ladder (Disc 1 -> Disc 2 -> Final Boss Albedo -> Clear Data Save/Load)
        state.RecruitMainParty();
        state.ActiveDisc = 2;
        foreach (var boss in BattleRules.StoryBosses)
        {
            battle.Start(boss, state);
            int bGuard = 0;
            while (battle.Active && bGuard++ < 60)
                battle.Execute(state.BoostGauge >= 100 ? "boost" : (bGuard % 2 == 0 ? "zone_b" : "zone_c"));
            Require(battle.LastOutcome == BattleOutcome.Victory, $"Expected Victory vs {boss.Name}, got {battle.LastOutcome}");
        }
        state.ClearData = true;

        string savePath = Path.Combine(Path.GetTempPath(), $"saga2_save_contract_{Environment.ProcessId}.json");
        try
        {
            state.SetFlag(42, 7);
            state.SaveToFile(savePath);
            var reloaded = new GameState();
            Require(reloaded.LoadFromFile(savePath), "Save/Load failed to reload GameState.");
            Require(reloaded.GetFlag(42) == 7 && reloaded.Party[0].Exp == state.Party[0].Exp
                && reloaded.UnlockedSkills.Contains("Analyze") && reloaded.CompletedGsCampaigns.Contains(1)
                && reloaded.ActiveDisc == 2 && reloaded.ClearData,
                "Reloaded GameState mismatch.");
        }
        finally
        {
            if (File.Exists(savePath)) File.Delete(savePath);
        }

        // Retail menu strings (yosikawa/MainMenu.txd)
        var menuStrings = MenuText.Parse(set0.Read("yosikawa/MainMenu.txd"));
        Require(menuStrings.Length == 569, $"Expected 569 menu strings, got {menuStrings.Length}");
        Require(menuStrings[0] == "chaos" && menuStrings[1] == "KOS-MOS",
            $"Unexpected menu strings: '{menuStrings[0]}', '{menuStrings[1]}'");

        // Retail RPG battle database (yamamoto/batdat.us), G.S. Campaign (iwase/QuestMes.txt),
        // Segment Addresses (iwase/Treasure.txt), and Location names (yosikawa/Location.txd)
        var battleData = RetailBattleData.Parse(
            set0.Read("yamamoto/batdat.us"),
            set0.Read("iwase/QuestMes.txt"),
            set0.Read("iwase/Treasure.txt"),
            set0.Read("yosikawa/Location.txd"),
            set0.Read("matumoto/kowaremono.dat"),
            set0.Read("matumoto/treasurebox.dat"),
            set0.Read("matumoto/enemyorder.dat"),
            set0.Read("iwase/Citizen.txt"));
        Require(battleData.FindParty("chaos") is { Hp: 232, Str: 16 }, "Unexpected chaos base stats in yamamoto/batdat.us.");
        Require(battleData.FindParty("KOS-MOS") is { Hp: 1066, Str: 34 }, "Unexpected KOS-MOS base stats in yamamoto/batdat.us.");
        Require(battleData.FindParty("E.S.Dinah") is { Hp: 11927, IsEs: true }, "Unexpected E.S.Dinah base stats in yamamoto/batdat.us.");
        Require(battleData.Enemies.Count >= 100, $"Expected >=100 retail enemies in batdat.us, got {battleData.Enemies.Count}");
        Require(battleData.FindEnemy("Ai Apaec") is { Hp: 8160 } && battleData.FindEnemy("Infected U.R.T.V.") is { Hp: 480 },
            "Expected named retail enemies from yamamoto/batdat.us section 1.");
        Require(battleData.FindEnemy("U-TIC Soldier A") is { Hp: 110, BreakZone0: 2, BreakZone1: 2, FireAffinity: 30 },
            "Expected U-TIC Soldier A retail Break B->B and Fire 1.5x weakness from batdat.us.");
        Require(battleData.FindEnemy("Albedo") is { ThunderAffinity: 35, BreakZone0: 2, BreakZone1: 4, BreakZone2: 4, BreakZone3: 2 },
            "Expected Albedo 4-hit Break chain B->C->C->B and Thunder 1.75x weakness from batdat.us.");
        Require(battleData.Citizens.Count >= 30 && battleData.Citizens[0].Name == "Sikes",
            $"Expected >=30 Second Miltia citizens from iwase/Citizen.txt, got {battleData.Citizens.Count}");
        Require(battleData.Items.Any(i => i.Name == "Med Kit S"), "Missing Med Kit S in batdat.us items.");
        Require(battleData.Skills.Any(s => s.Name == "Medica"), "Missing Medica in batdat.us skills.");
        Require(battleData.DoubleTechs.Any(d => d.Name == "Ice Brand"), "Missing Ice Brand in batdat.us double techs.");
        Require(battleData.Quests.Count >= 30, $"Expected >=30 G.S. Campaign quests, got {battleData.Quests.Count}");
        Require(battleData.SegmentAddresses.Count >= 18, $"Expected >=18 Segment Addresses, got {battleData.SegmentAddresses.Count}");
        Require(battleData.Locations.Count >= 70 && battleData.Locations[0] == "Old Miltia", $"Unexpected Location.txd: count={battleData.Locations.Count}");
        Require(battleData.Breakables.Count >= 200 && battleData.TreasureBoxes.Count >= 200 && battleData.EnemyOrders.Count >= 200,
            $"Unexpected matumoto tables: brk={battleData.Breakables.Count} box={battleData.TreasureBoxes.Count} ord={battleData.EnemyOrders.Count}");

        // Retail .id trigger zones, camera zones, and locators on Old Miltia maps
        var kml01Id = RetailWalkmesh.Parse(set0.Read("model/map/E2_KML01.id"));
        Require(kml01Id.Locators.Count >= 2 && kml01Id.TriggerZones.Count >= 6 && kml01Id.CameraZones.Count >= 20,
            $"Unexpected E2_KML01.id zones: loc={kml01Id.Locators.Count} trig={kml01Id.TriggerZones.Count} cam={kml01Id.CameraZones.Count}");
        var kml02Id = RetailWalkmesh.Parse(set0.Read("model/map/E2_KML02.id"));
        Require(kml02Id.TriggerZones.Count >= 80 && kml02Id.CameraZones.Count >= 100,
            $"Unexpected E2_KML02.id zones: trig={kml02Id.TriggerZones.Count} cam={kml02Id.CameraZones.Count}");

        // Retail cutscene voice ADX decoding
        var voicePcm = AdxAudio.Decode(set0.Read("sound/adx/cfevent/BE6302/BE6302.adx"));
        Require(voicePcm.SampleRate >= 22050 && voicePcm.Pcm.Length > 100_000,
            $"Unexpected cutscene voice ADX decode: rate={voicePcm.SampleRate} bytes={voicePcm.Pcm.Length}");

        int fieldCount = 0;
        int scriptCount = 0;
        int totalFlows = 0;
        int mapModelCount = 0;
        int charModelCount = 0;
        int enemyModelCount = 0;
        int roboModelCount = 0;
        int skeletonCount = 0;
        int motionPackCount = 0;
        int txyCount = 0;
        int walkmeshCount = 0;
        int sfdCount = 0;
        int subScriptCount = 0;
        long totalMapTriangles = 0;
        using var emptyCatalog = new RetailCatalog();
        var scriptHost = new FieldHost(new GameState(), emptyCatalog);
        var boundNatives = new Dictionary<string, Action<SceneScript, NativeCall>>(StringComparer.Ordinal);
        scriptHost.BindNatives(boundNatives);
        var unboundSyscalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in set0.Paths)
        {
            if (FieldManifest.TryParsePlaceId(path, out int placeId))
            {
                var manifest = FieldManifest.Parse(placeId, set0.Read(path));
                Require(manifest.Id == placeId, $"Manifest ID mismatch for {path}");
                if (placeId == 8070) Require(manifest.Disc == 2, $"Expected cf/cf8070.txt to declare disc 2, got {manifest.Disc}");
                fieldCount++;
            }
            else if (path.EndsWith(".sb", StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                string sblPath = $"cf/en/{stem}.sbl";
                byte[]? sblBytes = set0.Contains(sblPath) ? set0.Read(sblPath) : null;
                var binary = ScriptBinary.Parse(set0.Read(path), sblBytes);
                foreach (var sys in binary.Syscalls)
                    if (!boundNatives.ContainsKey(sys.FullName) && sys.FullName != "runtime.jumpCF")
                        unboundSyscalls.Add(sys.FullName);
                string flowJson = SceneTranslation.Translate(stem, binary);
                using var doc = JsonDocument.Parse(flowJson);
                totalFlows += doc.RootElement.GetProperty("flows").GetArrayLength();
                var compiled = new SceneScript(doc.RootElement, scriptHost);
                compiled.Start();
                scriptCount++;
            }
            else if (path.EndsWith(".pxy", StringComparison.OrdinalIgnoreCase))
            {
                var mdl = RetailModel.Parse(set0.Read(path));
                if (path.StartsWith("model/map/", StringComparison.OrdinalIgnoreCase)) { mapModelCount++; totalMapTriangles += mdl.TotalTriangles; }
                else if (path.StartsWith("model/char/", StringComparison.OrdinalIgnoreCase)) charModelCount++;
                else if (path.StartsWith("model/enemy/", StringComparison.OrdinalIgnoreCase)) enemyModelCount++;
                else if (path.StartsWith("model/robo/", StringComparison.OrdinalIgnoreCase)) roboModelCount++;
            }
            else if (path.EndsWith(".xhr", StringComparison.OrdinalIgnoreCase))
            {
                var skel = RetailSkeleton.Parse(set0.Read(path));
                Require(skel.NodeCount > 0, $"Expected positive node count in {path}");
                skeletonCount++;
            }
            else if (path.EndsWith(".xap", StringComparison.OrdinalIgnoreCase))
            {
                var mot = RetailMotion.Parse(set0.Read(path));
                Require(mot.ClipCount > 0, $"Expected clips in {path}");
                motionPackCount++;
            }
            else if (path.EndsWith(".id", StringComparison.OrdinalIgnoreCase))
            {
                var wm = RetailWalkmesh.Parse(set0.Read(path));
                Require(wm.TotalBytes > 0, $"Empty walkmesh {path}");
                walkmeshCount++;
            }
            else if (path.EndsWith(".txy", StringComparison.OrdinalIgnoreCase))
            {
                byte[] rawTxy = set0.Read(path);
                if (rawTxy.Length >= 4 && rawTxy[0] == 0xff && rawTxy[1] == 0xd8)
                {
                    txyCount++; // E2_KUK01.txy & E2_MIL01.txy are JFIF JPEG backdrops
                }
                else
                {
                    var txy = RetailTxy.Parse(rawTxy);
                    Require(txy.Banks != null, $"Failed to parse texture banks in {path}");
                    txyCount++;
                }
            }
        }
        foreach (string path in set1.Paths)
        {
            if (path.EndsWith(".xap", StringComparison.OrdinalIgnoreCase))
            {
                var mot = RetailMotion.Parse(set1.Read(path));
                Require(mot.ClipCount > 0, $"Expected clips in {path}");
                motionPackCount++;
            }
            else if (path.EndsWith(".sfd", StringComparison.OrdinalIgnoreCase))
            {
                var sfd = SfdStream.Demux(set1.ReadPrefix(path, 256 * 1024));
                Require(sfd.Width > 0 && sfd.Height > 0, $"Invalid SFD sequence header in {path}");
                sfdCount++;
            }
            else if (path.StartsWith("movie/en/", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                _ = SubtitleScript.Parse(set1.Read(path));
                subScriptCount++;
            }
        }
        foreach (string path in set2.Paths)
        {
            if (path.EndsWith(".xap", StringComparison.OrdinalIgnoreCase))
            {
                var mot = RetailMotion.Parse(set2.Read(path));
                Require(mot.ClipCount > 0, $"Expected clips in {path}");
                motionPackCount++;
            }
            else if (path.EndsWith(".sfd", StringComparison.OrdinalIgnoreCase))
            {
                var sfd = SfdStream.Demux(set2.ReadPrefix(path, 256 * 1024));
                Require(sfd.Width > 0 && sfd.Height > 0, $"Invalid SFD sequence header in {path}");
                sfdCount++;
            }
            else if (path.StartsWith("movie/en/", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                _ = SubtitleScript.Parse(set2.Read(path));
                subScriptCount++;
            }
        }

        Require(fieldCount == 314, $"Expected 314 field manifests, got {fieldCount}");
        Require(scriptCount == 352, $"Expected 352 SB v1.0 scripts, got {scriptCount}");
        Require(mapModelCount == 246 && totalMapTriangles > 1_000_000,
            $"Expected 246 map models with >1M triangles, got {mapModelCount} ({totalMapTriangles} tris)");
        Require(charModelCount == 219 && enemyModelCount == 107 && roboModelCount == 122,
            $"Unexpected model counts: char={charModelCount} enemy={enemyModelCount} robo={roboModelCount}");
        Require(skeletonCount == 564, $"Expected 564 XHR skeletons, got {skeletonCount}");
        Require(motionPackCount == 549, $"Expected 549 XAP motion packs across both discs, got {motionPackCount}");
        Require(txyCount == 943, $"Expected 943 TXY texture banks, got {txyCount}");
        Require(walkmeshCount == 214, $"Expected 214 .id walkmeshes, got {walkmeshCount}");
        Require(sfdCount == 50, $"Expected 50 SFD FMVs across Disc 1 & 2, got {sfdCount}");
        Require(subScriptCount == 45, $"Expected 45 movie subtitle scripts across Disc 1 & 2, got {subScriptCount}");

        // Verify translated FlowRuntime execution over ISceneHost on cf/sc7065.sb (calls runtime.mpeg2("s06over"))
        var sc7065 = ScriptBinary.Parse(set0.Read("cf/sc7065.sb"), set0.Read("cf/en/sc7065.sbl"));
        string sc7065Flow = SceneTranslation.Translate("sc7065", sc7065);
        var host = new HeadlessSceneHost();
        using (var doc = JsonDocument.Parse(sc7065Flow))
        {
            var script = new SceneScript(doc.RootElement, host);
            script.Start();
            Require(script.Ended, "sc7065 main flow did not complete.");
            Require(host.Events.Contains("movie:s06over"), "sc7065 did not invoke runtime.mpeg2('s06over') through ISceneHost.");
        }

        // Verify translated FlowRuntime compilation and execution on opening field cf/sc1010.sb (main, goteinei, mapjump)
        var sc1010 = ScriptBinary.Parse(set0.Read("cf/sc1010.sb"), set0.Read("cf/en/sc1010.sbl"));
        string sc1010Flow = SceneTranslation.Translate("sc1010", sc1010);
        using (var doc = JsonDocument.Parse(sc1010Flow))
        {
            var host1010 = new HeadlessSceneHost();
            var script = new SceneScript(doc.RootElement, host1010);
            script.Start();
            Require(script.Flows.Count == 5, $"Expected 5 flows (main + 4 functions) in cf/sc1010.sb, got {script.Flows.Count}");

            // Running translated goteinei flow must emit the real localized SBL save-point dialogue lines
            Require(script.StartFlow("sc1010.goteinei"), "Failed to start translated sc1010.goteinei flow.");
            script.Advance();
            Require(host1010.Events.Exists(e => e.Contains("What is this thing?", StringComparison.Ordinal)),
                "sc1010.goteinei did not emit localized SBL dialogue '[Canaan]What is this thing?'.");
            Require(host1010.Events.Exists(e => e.Contains("It's a save point.", StringComparison.Ordinal)),
                "sc1010.goteinei did not emit localized SBL dialogue '[chaos]It's a save point.'.");

            // Running translated mapjump flow must request runtime.jumpCF(1020, 1) -> next Old Miltia field!
            var hostJump = new HeadlessSceneHost();
            var jumpScript = new SceneScript(doc.RootElement, hostJump);
            Require(jumpScript.StartFlow("sc1010.mapjump"), "Failed to start translated sc1010.mapjump flow.");
            jumpScript.Advance();
            Require(hostJump.Events.Contains("exit:False:1020:1"),
                $"sc1010.mapjump did not invoke runtime.jumpCF(1020, 1): events=[{string.Join(", ", hostJump.Events)}]");

            // Verify conditional flag branching in translated sc1010.locater: when flag 55 == 0, spawns goteinei and sets flag 55 = 1
            var branchState = new GameState();
            var branchHost = new FieldHost(branchState, emptyCatalog);
            var branchScript = new SceneScript(doc.RootElement, branchHost);
            Require(branchState.GetFlag(55) == 0, "Expected initial flag 55 == 0.");
            Require(branchScript.StartFlow("sc1010.locater"), "Failed to start sc1010.locater flow.");
            branchScript.Advance();
            branchScript.Advance();
            Require(branchState.GetFlag(55) == 1, $"Expected sc1010.locater conditional branch to spawn goteinei and set flag 55 = 1, got {branchState.GetFlag(55)}.");
        }

        // Verify E.S. Mech 3D battle assets, field props, per-place enemies (cf1030), and Disc 1 Set1 cutscene motion
        Require(RetailModel.Parse(set0.Read("model/robo/pc_robo/pcr02a.pxy")).TotalTriangles > 500, "E.S. Asher pcr02a.pxy parse failed.");
        Require(RetailMotion.Parse(set0.Read("yamamoto/mot/pcr02.xap"), decodeTracks: true).Clips.Length > 0, "E.S. battle motion pcr02.xap parse failed.");
        Require(RetailModel.Parse(set0.Read("model/enemy/uso001.pxy")).TotalTriangles > 100, "U-TIC Soldier uso001.pxy parse failed.");
        Require(RetailModel.Parse(set0.Read("matumoto/Save_P.pxy")).TotalTriangles > 10, "Save Point Save_P.pxy parse failed.");
        Require(RetailModel.Parse(set0.Read("matumoto/Tre001.pxy")).TotalTriangles > 10, "Treasure Chest Tre001.pxy parse failed.");
        Require(RetailMotion.Parse(set1.Read("motion/cfevent/021300_chaos.xap"), decodeTracks: true).Clips.Length > 0, "Disc 1 cutscene motion 021300_chaos.xap parse failed.");
        var cf1030 = FieldManifest.Parse(1030, set0.Read("cf/cf1030.txt"));
        Require(cf1030.Actors.Contains("uro001") && set0.Contains("model/enemy/uro001.pxy"), "Expected cf1030 to reference model/enemy/uro001.pxy.");
        foreach (string pcName in new[] { "chaos", "Shion", "KOS-MOS", "Jr.", "MOMO", "Ziggy", "Jin", "Canaan" })
        {
            var rig = RetailCatalog.CharacterRigPaths(pcName);
            Require(set0.Contains(rig.Pxy) && set0.Contains(rig.Xhr) && set0.Contains(rig.FieldXap) && set0.Contains(rig.BattleXap),
                $"Missing retail rig asset for {pcName}: {rig}");
        }

        // Verify SceneStageState cfe.* keyframe timeline interpolation (camera + actor + light at 30 fps)
        var stage = new SceneStageState();
        stage.ResetTimeline(0, 60);
        stage.AddCameraKey(0, new System.Numerics.Vector3(0f, 2f, 10f), System.Numerics.Vector3.Zero, 50f);
        stage.AddCameraKey(60, new System.Numerics.Vector3(10f, 4f, 0f), System.Numerics.Vector3.Zero, 40f);
        stage.Step(1.0f); // frame 30 (midpoint)
        Require(stage.CurrentCameraEye is { } midEye && MathF.Abs(midEye.X - 5f) < 0.05f && !stage.TimelineFinished,
            $"Unexpected SceneStageState midpoint camera: {stage.CurrentCameraEye}");
        stage.Step(1.0f); // frame 60 (end)
        Require(stage.TimelineFinished, "Expected SceneStageState timeline to finish at frame 60.");

        // Stress-test loading ALL installed field places (Disc 1 & Disc 2) headlessly through FieldMapState.Show
        string workInstall = Path.GetFullPath(installRoot);
        if (Directory.Exists(workInstall))
        {
            using var installedCatalog = new RetailCatalog();
            if (installedCatalog.Load(workInstall, disc1Path, disc2Path))
            {
                int loadedPlaces = 0;
                var probeField = new FieldMapState();
                foreach (int pid in installedCatalog.Places.Keys)
                {
                    probeField.Show(installedCatalog, pid, entrance: 1, presentation: null, overlay: null, graphicsLayout: null, audio: null, playAudio: false);
                    if (probeField.Script != null) loadedPlaces++;
                }
                Require(loadedPlaces >= 300, $"Expected >=300 playable places to load cleanly via FieldMapState.Show, got {loadedPlaces}");

                // Verify Second Miltia Street (1520, E2_MIL02) spawns per-place NPCs & mobj props and U.M.N. (4310) + Elsa (2510) load cleanly
                probeField.Show(installedCatalog, 1520, entrance: 1, presentation: null, overlay: null, graphicsLayout: null, audio: null, playAudio: false);
                Require(probeField.Actors.Any(a => a.TalkHandler.StartsWith("npc:", StringComparison.Ordinal)),
                    "Expected Place 1520 (E2_MIL02) to spawn at least one retail NPC from cf/cf1520.txt.");
                Require(probeField.Actors.Any(a => a.TalkHandler == "mobj:mobj083"),
                    "Expected Place 1520 (E2_MIL02) to spawn retail map object mobj083 from cf/cf1520.txt.");
                probeField.Show(installedCatalog, 2510, entrance: 1, presentation: null, overlay: null, graphicsLayout: null, audio: null, playAudio: false);
                Require(probeField.Place?.Map == "E2_ELS01", "Expected Place 2510 to map to E2_ELS01.");
                probeField.Show(installedCatalog, 4310, entrance: 1, presentation: null, overlay: null, graphicsLayout: null, audio: null, playAudio: false);
                Require(probeField.Place?.Map == "E2_SUI01", "Expected Place 4310 to map to E2_SUI01.");

                // Verify Disc 1 -> Disc 2 major story bosses exist in batdat.us and stage cleanly in BattleSession
                var batData = installedCatalog.LoadBattleData();
                Require(batData != null, "Expected retail batdat.us to load.");
                var bossState = new GameState();
                bossState.RecruitMainParty(batData);
                foreach (var (bossName, isEs) in new[] { ("Margulis", false), ("Orgulla", false), ("E.S. Issachar", true), ("Patriarch", false), ("Albedo", false), ("Dark Erde Kaiser", false) })
                {
                    var bStats = batData!.FindEnemy(bossName);
                    Require(bStats is { Hp: > 0 }, $"Expected retail boss '{bossName}' in yamamoto/batdat.us.");
                    int expectedHp = bStats!.Value.Hp;
                    var bs = new BattleSession();
                    bs.Start(new BattleEncounter(bossName, 1, 5, AttackZone.B, AttackZone.C, IsEsBattle: isEs), bossState, batData);
                    Require(bs.Active && bs.Enemies[0].MaxHp == expectedHp, $"Boss '{bossName}' did not load retail HP {expectedHp}.");
                }

                // Verify all 12 U.M.N. Subconscious Domain maps (E2_SUI01..12) parse cleanly
                for (int sui = 1; sui <= 12; sui++)
                {
                    byte[]? suiPxy = set0.Contains($"model/map/E2_SUI{sui:D2}.pxy") ? set0.Read($"model/map/E2_SUI{sui:D2}.pxy") : null;
                    Require(suiPxy != null && RetailModel.Parse(suiPxy).TotalTriangles > 0, $"Expected valid E2_SUI{sui:D2}.pxy map.");
                }

                // Verify Disc 2 SFD movie streaming via SfdStream (set2)
                string? disc2Sfd = set2.Paths.FirstOrDefault(p => p.EndsWith(".sfd", StringComparison.OrdinalIgnoreCase));
                Require(disc2Sfd != null, "Expected at least one .sfd movie in Disc 2 archive (set2).");
                var d2Demux = SfdStream.Demux(set2.ReadPrefix(disc2Sfd!, 512 * 1024));
                Require(d2Demux.Video.Length > 0 && d2Demux.AudioAdx.Length > 0, $"Disc 2 movie '{disc2Sfd}' failed SFD demux.");

                // Verify 3D Camp Menu (yosikawa/model/back.pxy) and 3D Skill Grid (yosikawa/skillmdl/skil.pxy) models parse cleanly
                var menuBack = RetailModel.Parse(set0.Read("yosikawa/model/back.pxy"));
                var skillGrid = RetailModel.Parse(set0.Read("yosikawa/skillmdl/skil.pxy"));
                Require(menuBack.TotalTriangles > 0 && skillGrid.TotalTriangles > 0,
                    $"Expected valid 3D menu/skill models (back={menuBack.TotalTriangles}, skil={skillGrid.TotalTriangles}).");

                // Verify all 8 playable & companion character rigs have 30-joint skeletons matching 30-track field & battle motions,
                // and verify all 7 playable character PXY meshes have 0% out-of-range skinned vertices under the 63-bone VIF1 palette rule.
                foreach (string charName in new[] { "chaos", "Shion", "KOS-MOS", "Jr.", "MOMO", "Ziggy", "Jin", "Canaan" })
                {
                    var rig = RetailCatalog.CharacterRigPaths(charName);
                    var skel = RetailSkeleton.Parse(set0.Read(rig.Xhr));
                    var fmot = RetailMotion.Parse(set0.Read(rig.FieldXap), decodeTracks: true);
                    var bmot = RetailMotion.Parse(set0.Read(rig.BattleXap), decodeTracks: true);
                    Require(skel.Joints.Count == 30 && fmot.Clips.Length > 0 && fmot.Clips[0].Tracks.Length == 30 && bmot.Clips.Length > 0 && bmot.Clips[0].Tracks.Length == 30,
                        $"Rig mismatch for '{charName}': joints={skel.Joints.Count}, fieldClips={fmot.Clips.Length}, battleClips={bmot.Clips.Length}.");

                    if (charName != "Canaan")
                    {
                        var rests = skel.ToPortableBoneRests(1.0f);
                        var jPos = new System.Numerics.Vector3[rests.Length];
                        for (int j = 0; j < rests.Length; j++)
                            jPos[j] = System.Numerics.Matrix4x4.Invert(rests[j].InverseBind, out var inv) ? inv.Translation : System.Numerics.Vector3.Zero;
                        var pcModel = RetailModel.Parse(set0.Read(rig.Pxy));
                        int badSkin = 0;
                        foreach (var surf in pcModel.Surfaces)
                            foreach (var v in surf.Vertices)
                                if (v.HasSkin && (v.Bone0 < 0 || v.Bone0 >= jPos.Length || System.Numerics.Vector3.Distance(v.Position, jPos[v.Bone0]) > 0.5f))
                                    badSkin++;
                        Require(badSkin == 0, $"Expected 0 out-of-range skinned vertices on '{charName}', got {badSkin}.");
                    }
                }

                // Sweep all 314 retail field places across Disc 1 & Disc 2 through FieldMapState with 0 failures
                int sweptPlaces = 0, sweptWalkmeshes = 0;
                foreach (var kv in installedCatalog.Places)
                {
                    probeField.Show(installedCatalog, kv.Value.Id, entrance: 0, presentation: null, overlay: null, graphicsLayout: null, audio: null, playAudio: false);
                    probeField.Process(0.05, active: true);
                    sweptPlaces++;
                    if (probeField.Walkmesh != null && probeField.Walkmesh.Triangles.Count > 0) sweptWalkmeshes++;
                }
                Require(sweptPlaces == 314 && sweptWalkmeshes >= 280,
                    $"Expected 314 swept places with >=280 walkmeshes, got places={sweptPlaces} walkmeshes={sweptWalkmeshes}.");

                // Verify live retail cfe.* cutscene execution on Place 8050 (sc8050.main — Elsa bridge S-06-03-00)
                probeField.Show(installedCatalog, 8050, entrance: 1, presentation: null, overlay: null, graphicsLayout: null, audio: null, playAudio: false);
                Require(probeField.CutsceneStage.SubtitleCueCount >= 10,
                    $"Expected Place 8050 (sc8050) to queue >=10 timed cfe.setMes subtitle cues, got {probeField.CutsceneStage.SubtitleCueCount}.");
                Require(probeField.CutsceneStage.LoadedCutsceneMotions >= 4,
                    $"Expected Place 8050 (sc8050) to load >=4 retail motion/cfevent/*.xap cutscene motion packs, got {probeField.CutsceneStage.LoadedCutsceneMotions}.");
                probeField.Process(2.0, active: true); // frame 60 -> "Hurry, Captain!" (frames 45..85)
                Require(probeField.CutsceneStage.ActiveSubtitle.Contains("Hurry, Captain!", StringComparison.Ordinal),
                    $"Expected frame-60 cutscene subtitle 'Hurry, Captain!', got '{probeField.CutsceneStage.ActiveSubtitle}'.");

                // Verify mixed-species enemy formation staging & Class E-H Skill Grid passives in BattleSession
                bossState.UnlockedSkills.Add("Medica All");
                bossState.UnlockedSkills.Add("Inner Peace");
                bossState.UnlockedSkills.Add("Rebound");
                var mixedBattle = new BattleSession();
                mixedBattle.Start(new BattleEncounter("Mixed Squad", 2, 2, AttackZone.B, AttackZone.C, EnemyNames: new[] { "Margulis", "Albedo" }), bossState, batData);
                Require(mixedBattle.Enemies.Count == 2 && mixedBattle.Enemies[0].Name == "Margulis" && mixedBattle.Enemies[1].Name == "Albedo",
                    "Expected mixed-species formation to preserve distinct retail enemy names and stats.");
                mixedBattle.Party[0].Hp = 100;
                mixedBattle.Party[1].Hp = 100;
                mixedBattle.Execute("ether");
                Require(mixedBattle.Party[0].Hp > 100 && mixedBattle.Party[1].Hp > 100,
                    "Expected Medica All passive to heal multiple injured party members.");
            }
        }

        Require(unboundSyscalls.Count == 0, $"Found {unboundSyscalls.Count} unbound retail syscalls: {string.Join(", ", unboundSyscalls)}");
        Console.WriteLine($"GAMEPLAY_CONTRACTS_OK: set0={set0.Count} set1={set1.Count} set2={set2.Count} fields={fieldCount} scripts={scriptCount} flows={totalFlows} maps={mapModelCount} chars={charModelCount} enemies={enemyModelCount} robos={roboModelCount} skeletons={skeletonCount} motions={motionPackCount} txys={txyCount} walkmeshes={walkmeshCount} sfds={sfdCount} subs={subScriptCount} totalMapTris={totalMapTriangles}");
        return 0;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
