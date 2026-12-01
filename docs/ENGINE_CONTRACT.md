<!-- SPDX-License-Identifier: AGPL-3.0-only -->
# Engine Contract Boundary (`Saga.Gameplay` ↔ `wol-engine`)

Saga owns Xenosaga Episode I's rules, retail disc installation pipeline, format decoders, translated scene/field scripts, and authoritative game state. `wol-engine` (vendored from `RakuenSoftware/wol-engine-release` at `addons/wol_engine`, commit `2e79872`) owns the reusable game engine, portable host contracts, and Godot 4.7.2 integration.

---

## Explicit Interface Surface

All communication between backend-free `Saga.Gameplay` and Godot crosses explicit C# interfaces owned by `WolEngine.Core` / `WolEngine.PS2` and `Saga.Gameplay`:

| Direction | Interface | Owner | Key Capabilities | Godot Host Implementation |
| --- | --- | --- | --- | --- |
| Install pipeline → Engine | `Wol.Engine.Install.IInstallHost` | `WolEngine.Core` | PNG writing, installation host services | `GodotInstallHost` (`WolEngine`) |
| Texture/font decoders → Engine | `Wol.Engine.Install.IPs2GraphicsLayout` | `WolEngine.Core` | PS2 GS pixel/CLUT unswizzling & palette layout | `GodotInstallHost` (`WolEngine`) |
| Sound driver renderer → Engine | `Wol.Engine.Audio.IPs2IopAudioSandbox` | `WolEngine.Core` | Retail IOP sound driver execution -> PCM/WAV | `GodotPs2IopAudioSandbox` (`WolEngine`) |
| Disc & movie decoding | `IPS2Disc`, `IMovie`, `IPS2MovieAudio` | `WolEngine.PS2` | Dual-layer ISO 9660 verified reads, `.pss` MPEG-2 & ADPCM audio | `PS2Disc`, `PS2Movie` (`WolEngine.PS2`) |
| Portable 3D field presentation | `Wol.Engine.World.IPortableFieldPresentation` | `WolEngine.Core` | `LoadField`/`LoadModels` (`PortableSurface.FloatColours`), `WalkmeshLayerCount`, `AttachPlayer`, `SurfacePosition`, `BindActorRig`/`SetActorRigPose`, `SetEffectBillboards`/`ClearEffectBillboards`, `SetCameraPerspective`/`SetCameraTransform`, `SetDialogueBox`/`CloseDialogue`, lights & depth fog | `GodotPortableFieldPresentation` (`WolEngine`) |
| Portable 2D screen overlays | `Wol.Engine.Display.IScreenOverlay` | `WolEngine.Core` | `SetDefocusQuads`, `SetBitmapGlyphs`, `SetFade`/`ClearFade`, `SetCircles`/`ClearCircles` | `GodotScreenOverlay` (`WolEngine`) |
| Portable modal UI overlays | `Wol.Engine.UI.IUIOverlay` | `WolEngine.Core` | `Present(UIPanelDocument)`, `Hide()`, `ActionPressed` | `GodotUIOverlay` (`WolEngine`) |
| Portable audio playback | `Wol.Engine.Audio.IAudioHost` | `WolEngine.Core` | `PlayWav`, `PlayOgg`, `PlayPcm` (mono/stereo), `Stop`, `StopAll`, `IsPlaying`, `SetPaused` | `GodotAudioHost` (`WolEngine`) |
| Translated script runtime → Host | `ISceneHost` (`gameplay/runtime/ISceneHost.cs`) | `Saga.Gameplay` | Native binding, movie/voice/message/exit callbacks | `SceneStage`, `FieldMap`, headless test host |

---

## Portable Gameplay Library (`gameplay/Saga.Gameplay.csproj`)

`Saga.Gameplay` is a plain .NET 10 library with **50 Godot-free files** (`20` in `gameplay/installation/`, `30` in `gameplay/runtime/` — 100% of Saga's runtime & game logic). It references only `WolEngine.Core` and `WolEngine.PS2`.

- **Install pipeline & format decoders (20 files)**: `RetailInstallation`, `SystemSounds`, `RetailDisc`, `RetailArchive`, `ArxArchive`, `JavaClass`, `ScriptPackage`, `SceneTranslation`, `RetailExecutable`, `RetailNames`, `RetailScene`, `RetailUndu`, `RetailEffect`, `RetailJoint`, `RetailMotion`, `RetailModel` (including `ToPortableModel` with `FloatColours`), `RetailAsset`, `RetailSheet`, `SystemFont`, and `TitleConversion`.
- **Runtime state, presentation solvers & script host (13 files)**: `RetailCatalog`, `SceneScript`, `ISceneHost`, `GameState`, `FieldPlace`, `FieldActor`, `FieldWindow`, `FieldMenu`, `Gaze`, `RetailRigState`, `EffectDefinition`, `EffectSimulation`, `DefocusState`, and `MessageLayout`.
- **Combat & minigame rules + interactive sessions (10 files)**: `BattleRules`, `BattleSession`, `PokerRules`, `PokerSession`, `SlotsRules`, `SlotsSession`, `XenocardRules`, `XenocardSession`, `AgwsArenaRules`, and `AgwsArenaSession`.

---

## Remaining Godot Composition Layer (7 files across `runtime/` and `scenes/`; 0 in `installation/`)

- **`installation/` (0 files)**: 100% extracted into `gameplay/installation/`.
- **`EngineBootstrap.cs` (19 lines, zero `using Godot;`)**: Registers `[assembly: WolGameApp(typeof(SagaApp))]` and invokes `EngineRuntime.Initialize()` via `[ModuleInitializer]`.
- **`scenes/startup/startup.tscn` (0 `.cs` files)**: Attaches `wol-engine`'s reusable `GodotGameHost` directly; all 7 former Godot shells have been extracted into `wol-engine` and deleted from Saga.

---

## Automated Enforcement

The boundary is enforced automatically in two places:

1. **CI & local pure-.NET check (`tests/gameplay/GameplayContracts.csproj`)**:
   ```sh
   dotnet run --project tests/gameplay/GameplayContracts.csproj -c Release
   ```
   Asserts that `Saga.Gameplay.dll` references zero `GodotSharp` assemblies, runs with only `WolEngine.Core`/`WolEngine.PS2`, and exercises `SceneScript`, `GameState`, `BattleSession`, minigame sessions, `DefocusState`, `MessageLayout`, `EffectSimulation`, and `RetailRigState` without Godot.
2. **Exported player self-check (`Startup.cs --verify-package`)**:
   Runs on every exported desktop package in `tools/release.py` and CI, verifying assembly separation, allowed references, absence of test types, and absence of source/retail files in `res://`.
