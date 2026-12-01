<!-- SPDX-License-Identifier: AGPL-3.0-only -->
# Project Uzuki Architecture

Project Uzuki is a C# consumer of [`wol-engine`](https://github.com/RakuenSoftware/wol-engine) on Godot 4.7.2 .NET (no GDScript). All reusable engine services live in `wol-engine` (vendored as a binary SDK from [`wol-engine-release`](https://github.com/RakuenSoftware/wol-engine-release) at `addons/wol_engine`); all Xenosaga Episode I rules, disc format decoders, bytecode translation, and runtime state live in Saga.

---

## Assembly Boundary

```mermaid
flowchart LR
    subgraph Portable["Saga.Gameplay.csproj (50 files, 0 Godot refs)"]
        Inst["gameplay/installation/ (20 files)<br/>Disc reader, decoders, bytecode translator"]
        Run["gameplay/runtime/ (30 files)<br/>SagaApp · GameSession · FieldMapState · SceneStageState<br/>FieldMenuSession · TitleAttractState · RetailCatalog<br/>SceneScript · GameState · RetailRigState · EffectSimulation<br/>DefocusState · MessageLayout · Battle & Minigame sessions"]
    end

    subgraph Core["WolEngine.Core + WolEngine.PS2 (Portable)"]
        Contracts["IGameApp · IGameHost · WolGameAppAttribute<br/>IInstallHost · IPs2GraphicsLayout · IPs2IopAudioSandbox<br/>IPortableFieldPresentation · IScreenOverlay · IUIOverlay<br/>IAudioHost · IPS2Disc · IMovie · IPS2MovieAudio"]
    end

    subgraph Host["Saga.csproj (0 Godot C# files)"]
        App["EngineBootstrap.cs (19 lines)<br/>[assembly: WolGameApp(typeof(SagaApp))]<br/>scenes/startup/startup.tscn -> GodotGameHost"]
    end

    subgraph Engine["WolEngine.dll + libspatial (Godot 4.7.2)"]
        Impl["GodotGameHost · EngineRuntime · GodotInstallHost<br/>GodotPs2IopAudioSandbox · GodotPortableFieldPresentation<br/>GodotScreenOverlay · GodotUIOverlay · GodotAudioHost<br/>FieldScene · PS2Movie"]
    end

    Portable --> Contracts
    Host --> Portable
    Host --> Contracts
    Host --> Impl
    Impl --> Contracts
```

---

## Repository Layout

| Path | Ownership | Contents |
| --- | --- | --- |
| `gameplay/Saga.Gameplay.csproj` | Portable .NET 10 library | **50 Godot-free files** (100% of Saga's runtime & game logic) referencing only `WolEngine.Core` and `WolEngine.PS2`. |
| `gameplay/installation/` | Disc install & decoders (20 files) | `RetailDisc`, `RetailArchive`, `ArxArchive`, `RetailExecutable`, `RetailNames`, `RetailScene`, `RetailUndu`, `RetailEffect`, `RetailJoint`, `RetailMotion`, `RetailModel`, `RetailAsset`, `RetailSheet`, `JavaClass`, `ScriptPackage`, `SceneTranslation`, `SystemFont`, `SystemSounds`, `TitleConversion`, `RetailInstallation`, plus `retail_digests.json`. |
| `gameplay/runtime/` | Portable runtime & rules (30 files) | `SagaApp`, `GameSession`, `FieldMapState`, `SceneStageState`, `FieldMenuSession`, `TitleAttractState`, `RetailCatalog`, `SceneScript`, `ISceneHost`, `GameState`, `FieldPlace`, `FieldActor`, `FieldWindow`, `FieldMenu`, `Gaze`, `RetailRigState`, `EffectDefinition`, `EffectSimulation`, `DefocusState`, `MessageLayout`, `BattleRules`, `BattleSession`, `PokerRules`, `PokerSession`, `SlotsRules`, `SlotsSession`, `XenocardRules`, `XenocardSession`, `AgwsArenaRules`, `AgwsArenaSession`. |
| `EngineBootstrap.cs` | Entry registration (1 file, 19 lines, 0 `using Godot;`) | `[assembly: WolGameApp(typeof(SagaApp))]` + `[ModuleInitializer]` calling `EngineRuntime.Initialize()`. |
| `scenes/startup/startup.tscn` | Godot launch scene (0 `.cs` files) | Attaches `res://addons/wol_engine/runtime/host/GodotGameHost.cs` directly. |
| `addons/wol_engine/` | Vendored binary engine SDK | Prebuilt `WolEngine.Core.dll`, `WolEngine.PS2.dll`, `WolEngine.dll`, `GodotSharp.dll`, `libspatial.*`, licenses, and `VENDOR.json` across all 5 targets. |
| `tests/` | Contract & render checks | `tests/gameplay/GameplayContracts.csproj` (pure .NET), `tests/release/test_release.py` (Python unittest), and headless/gamescope Godot contract suites (`*_contracts.tscn`, `*_render.tscn`). |
| `tools/` | Release automation | `tools/release.py` (isolated export, audit, `--verify-package`, archive + SHA-256). |
| `distribution/` | Packaging notices | `README.txt`, `RELEASE-NOTES.txt`, `GODOT-LICENSE.txt`, `GODOT-COPYRIGHT.txt`. |

---

## Installation & Runtime Data Flow

### 1. Install-Time Conversion (`RetailInstallation`)

```mermaid
flowchart TD
    ISO["Player's US SLUS-20469 ISO"] --> Disc["RetailDisc (IPS2Disc)<br/>Dual-layer ISO 9660 + SHA-256 verify"]
    Disc --> Exec["RetailExecutable (SLUS_204.69)<br/>Names, font, particle, normal table, IOP sound driver"]
    Disc --> Arch["RetailArchive (xenosaga.00/10/20)<br/>ARX containers"]
    Exec --> Font["SystemFont + TitleConversion<br/>Proportional font atlas, pause & Settings lettering"]
    Exec --> Sfx["SystemSounds (IPs2IopAudioSandbox)<br/>Confirm, move, pause WAVs"]
    Arch --> Geo["RetailModel + RetailSheet + RetailJoint + RetailMotion<br/>Packed models, textures, skeletons, motion packs"]
    Arch --> Scr["JavaClass + ScriptPackage + SceneTranslation<br/>Retail Java bytecode -> wol-engine flow JSON"]
    Arch --> Fx["RetailEffect<br/>Particle slots, tracks, pictures"]
    Font & Sfx & Geo & Scr & Fx --> Out["Verified Local Installation<br/>manifest.json (SHA-256 per asset)"]
```

### 2. Runtime Lifecycle

```mermaid
flowchart LR
    Startup["GodotGameHost (wol-engine)<br/>Verify install or run installer<br/>(--install-disc / --verify-package)"] --> Title["SagaApp / GameSession<br/>Logos -> Title -> Settings -> New Game / Continue"]
    Title --> Movie["PS2Movie (IMovie)<br/>Prologue & Opening .pss"]
    Title --> Stage["SceneStageState<br/>181 Cutscenes (SceneScript + RetailRigState + EffectSimulation)"]
    Stage --> Field["FieldMapState<br/>387 Field Places (Walkmesh, NPCs, Breakables, Radar)"]
    Field --> Battle["BattleSession & Minigame Sessions<br/>Driven over IUIOverlay"]
    Field --> Stage
    Battle --> Field
```

---

## Core Design Invariants

1. **Verified disc required**: No retail assets are ever committed, shipped, or synthesized as fallback content. `RetailCatalog` verifies installed assets by SHA-256 on first access and caches verified paths/resources.
2. **Translated scripts, never interpreted**: Xenosaga's retail Java class files are translated at install time (`SceneTranslation.cs`) into `wol-engine` event flows executed by `SceneScript`. There is no runtime JVM or bytecode interpreter.
3. **Single authoritative mutable state**: `GameState`, field actors, cutscene staging, combat, and minigames mutate explicit C# types in place on the game thread — no dictionary/Variant property bags, no snapshot/rollback paths, and no gameplay worker threads.
4. **Backend-free gameplay library**: `Saga.Gameplay.csproj` compiles with zero `GodotSharp` references, verified on every CI run across Linux, Windows, and macOS by `GameplayContracts` and inside exported binaries by `--verify-package`.
