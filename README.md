<!-- SPDX-License-Identifier: AGPL-3.0-only -->
# Project Uzuki

An independent, unofficial C# runtime for **Xenosaga Episode I: Der Wille zur Macht** built on the shared [wol-engine](https://github.com/RakuenSoftware/wol-engine), consuming its vendored binary SDK from [wol-engine-release](https://github.com/RakuenSoftware/wol-engine-release) at `addons/wol_engine`.

> **You must supply your own US copy of Xenosaga Episode I (`SLUS-20469`).**
> Project Uzuki contains no retail game assets, disc images, BIOS, fonts, audio, movies, or scripts. On first launch, the installer reads your dual-layer DVD image (`.iso`), SHA-256 verifies every consumed file against the retail US disc digests, converts assets locally, and translates the original scene bytecode into `wol-engine` flows. Without a verified disc, the game does not start.

---

## Features

- **Boot, Title & Settings**: Retail-timed publisher/developer logos (Start skips), title screen fade-in, additive particle field, New Game / Continue menu, install-time rendered system SFX (via the retail IOP sound driver), and a **Settings** menu item lettered from the game's own proportional font for graphics and controller configuration.
- **Opening & 181 Cutscenes**: Native `.pss` MPEG-2 movie playback (`PS2Movie` with pause overlay and skip), all 181 translated cutscenes (`SCE*`) with 0 unbound natives, skeletal animation (`RetailRigState`), head/eye gaze tracking, particle effects (`EffectSimulation`), retail 16-slot defocus/wash (`DefocusState`), screen fades, voice streams, and proportional bitmap subtitles (`MessageLayout`).
- **387 Field Places**: Walkmesh navigation, camera zones & scripted splines, `Chr.talkto` / `Chr.touchto` interactions, breakable crates/traps, elevators, enemy chase AI, live radar overlay, shadows, point/directional lights, and field dialogue/choice windows.
- **Combat & RPG Progression**: Turn-based encounters (`BattleRules` + `BattleSession` over `IUIOverlay`) covering field enemies and all 16 forced story battles (`9001..9026`) with Event Slot bonuses (`Critical`, `Boost`, `Skill`, `PointsX2`), Boost extra turns, Ether spells, AGWS boarding, multi-enemy targeting, status effects, battle items, persistent party HP/EP, EXP/Level-Up growth, spendable `T.Pts` / `E.Pts` / `S.Pts`, equipment upgrades, shops, U.M.N. EVS return, multi-slot Save/Load (Slots 1–3, auto-resumed by Continue), and ending Clear Data save.
- **5 Minigames**: Durandal Casino Poker (52 cards + Wild Joker, Hold/Draw, High/Low Double-Up), Xenocard (3-lane Battle/Event/Situation duel vs CPU), AGWS Battling Arena (3-tier mech ladder), Casino Slots, and Woglinde Driller Game (`Place 140` / `160` crane controller).

---

## Downloads & Supported Platforms

Automated preview builds are published to [GitHub Releases](https://github.com/project-geas/project-uzuki/releases) for all 5 targets:

| Platform | Archive | Notes |
| --- | --- | --- |
| **Linux x86_64** | `ProjectUzuki-<ver>-linux-x64.zip` | Self-contained executable + `.pck` + runtime |
| **Windows x86_64** | `ProjectUzuki-<ver>-windows-x64.zip` | Self-contained `.exe` + `.pck` + runtime |
| **macOS Universal** | `ProjectUzuki-<ver>-macos-universal.zip` | Universal Intel/Apple Silicon `.app` (ad-hoc signed) |
| **Android arm64** | `ProjectUzuki-<ver>-android-arm64.zip` | `arm64-v8a` APK |
| **iOS arm64** | `ProjectUzuki-<ver>-ios-arm64.zip` | Xcode project archive (or signed `.ipa` when configured) |

Each archive is accompanied by a `.zip.sha256` checksum and carries full third-party notices under `licenses/`.

### Installing Your Disc

- **GUI (first launch)**: Extract the archive, launch `ProjectUzuki`, and select your US `SLUS-20469` `.iso`.
- **Headless CLI**:
  ```sh
  godot-dotnet --headless --path . -- --install-disc=/path/to/disc.iso
  ```
  Pass `--install-root=/path/to/dir` to override the default installation directory (`user://xenosaga`).

---

## Architecture

Project Uzuki separates portable game logic from the Godot host across two C# assemblies:

- **`gameplay/Saga.Gameplay.csproj` (50 files, 100% Godot-free)**: References only `WolEngine.Core` and `WolEngine.PS2` (enforced by `GameplayContracts` and `--verify-package`). Owns the entire game: `SagaApp` (`IGameApp`), retail disc installer, format decoders, `RetailCatalog`, translated script runtime (`SceneScript` / `ISceneHost`), `GameSession`, `SceneStageState`, `FieldMapState`, `FieldMenuSession`, `TitleAttractState`, authoritative `GameState`, `RetailRigState`, `EffectSimulation`, `DefocusState`, `MessageLayout`, combat, and all minigame sessions.
- **`Saga.csproj` (0 Godot C# files in production)**: Contains only the 19-line `EngineBootstrap.cs` (`[assembly: WolGameApp(typeof(SagaApp))]` + `[ModuleInitializer]` calling `EngineRuntime.Initialize()`, zero `using Godot;`). `scenes/startup/startup.tscn` attaches `wol-engine`'s reusable `GodotGameHost` directly.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [docs/ENGINE_CONTRACT.md](docs/ENGINE_CONTRACT.md) for full details.

---

## Building From Source

### Prerequisites

- **Godot 4.7.2 .NET** (`godot-dotnet`)
- **.NET 10 SDK** (pinned by [global.json](global.json))
- **Python 3.12+** (for `tools/release.py` packaging and release unit tests)
- The prebuilt `wol-engine` binary SDK is already vendored in `addons/wol_engine` (verified by `addons/wol_engine/VENDOR.json`).

### Build Commands

```sh
# Build Debug (includes contract tests)
dotnet build Saga.csproj

# Build Release / ExportRelease (excludes tests, treats warnings as errors)
dotnet build Saga.csproj -c Release
dotnet build Saga.csproj -c ExportRelease

# Import Godot project resources headlessly
godot-dotnet --headless --editor --import --path . --quit
```

### Building a Local Release Package

```sh
# Build, audit, self-verify (--verify-package), and archive for the current host
python3 tools/release.py linux-x64 --version v0.1.0-preview.local
```

See [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md) for all 5 platform targets, signing options, and SDK vendoring.

---

## Verification & Contract Suites

Logic and architecture contracts run completely headless (no desktop display required):

```sh
# 1. Pure .NET backend-isolation check (no Godot required)
dotnet run --project tests/gameplay/GameplayContracts.csproj -c Release

# 2. Release tool preflight, provenance, and packaging audit unit tests
python3 -m unittest discover -s tests/release -v

# 3. Retail dual-layer ISO verification (requires US SLUS-20469 ISO)
godot-dotnet --headless --path . res://tests/disc_contracts.tscn -- --disc=/path/to/disc.iso

# 4. Models, skeletons, motions, gazes, effects, and defocus
godot-dotnet --headless --path . res://tests/model_contracts.tscn -- --disc=/path/to/disc.iso
godot-dotnet --headless --path . res://tests/motion_contracts.tscn -- --disc=/path/to/disc.iso
godot-dotnet --headless --path . res://tests/place_contracts.tscn -- --disc=/path/to/disc.iso
godot-dotnet --headless --path . res://tests/rig_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/gaze_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/effect_contracts.tscn -- --install-root=/path/to/install --disc=/path/to/disc.iso
godot-dotnet --headless --path . res://tests/defocus_contracts.tscn -- --install-root=/path/to/install

# 5. Title, opening scripts, cutscenes, all 387 field places, minigames, and full playthrough
godot-dotnet --headless --fixed-fps 60 --path . res://tests/title_sequence_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/scene_script_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/scene_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/field_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/minigame_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/playthrough_contracts.tscn -- --install-root=/path/to/install

# 6. The places' music, played by the retail's own sound driver
godot-dotnet --headless --fixed-fps 60 --path . res://tests/music_contracts.tscn -- --disc=/path/to/disc.iso
```

Rendering checks (`*_render.tscn`) run on an isolated headless compositor (`gamescope --backend headless ...`), never on the desktop:

```sh
gamescope --backend headless -w 1280 -h 960 -W 1280 -H 960 -- godot-dotnet --fixed-fps 60 --display-driver x11 --audio-driver Dummy --path . res://tests/umn_render.tscn -- --install-root=/path/to/install --out-dir=/path/to/captures --place=1823
```

The U.M.N. check writes the field as it stands under the U.M.N., then the mail screen and the talk, a frame every
ten frames of each, so that a frame of the longplay's can be matched against the same moment of ours.

The place check draws one place of the field as the game draws it; `--frames=N` runs the place's own script on for N
frames before the shot, so the picture can be taken at the moment the longplay's is:

```sh
gamescope --backend headless -w 1280 -h 960 -W 1280 -H 960 -- godot-dotnet --fixed-fps 60 --display-driver x11 --audio-driver Dummy --path . res://tests/place_render.tscn -- --install-root=/path/to/install --out=/path/to/capture.png --place=210 --camera=game --frames=600
```

The scene check draws a cutscene as the game draws it; `--ticks=N` runs the scene's own clock for N ticks (30 a second)
and `--shots=A,B,C` writes a picture at each of those ticks of the same run, so that a whole scene can be compared with
the longplay's shot by shot:

```sh
gamescope --backend headless -w 1280 -h 960 -W 1280 -H 960 -- godot-dotnet --fixed-fps 60 --display-driver x11 --audio-driver Dummy --path . res://tests/scene_render.tscn -- --install-root=/path/to/install --scene=SCE01001 --ticks=5380 --out=/path/to/open.png --shots=59,299,1139
```

The gameplay check drives the game itself and writes what it sees: the title, place 210's tutorial window, the field
menu's screens, the tutorial battle (stage 9001) with its messages, the attack, the victory and the result screen, and
the poker table, so that each of them can be matched against the longplay's own:

```sh
gamescope --backend headless -w 1280 -h 960 -W 1280 -H 960 -- godot-dotnet --fixed-fps 60 --display-driver x11 --audio-driver Dummy --path . res://tests/gameplay_render.tscn -- --install-root=/path/to/install --out-dir=/path/to/captures
```

---

## Documentation Index

| Document | Contents |
| --- | --- |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Repository layout, assembly boundaries, module map, threading/state invariants, and data flow diagrams |
| [docs/ENGINE_CONTRACT.md](docs/ENGINE_CONTRACT.md) | Explicit `Saga.Gameplay` ↔ `wol-engine` interface boundary and enforcement checks |
| [docs/GAMEPLAY.md](docs/GAMEPLAY.md) | Field runtime, cutscene staging, combat rules, progression, save/load, and all 5 minigames |
| [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md) | 5-platform release pipeline, `tools/release.py`, `--verify-package`, CI secrets, and SDK vendoring |
| [docs/DISC.md](docs/DISC.md) | Dual-layer PS2 ISO 9660 layout, `xenosaga.00/10/20` archives, ARX/XTX/LEX/JNT/MOT formats |
| [docs/SCRIPTS.md](docs/SCRIPTS.md) | Retail Java bytecode translation into `wol-engine` flows and the `xeno/*` native API |
| [docs/TITLE.md](docs/TITLE.md) | Boot logos, title fade/particles, menu timing, system SFX rendering, and Settings item |
| [docs/OPENING.md](docs/OPENING.md) | Opening `.pss` movies, `SCE010OP` & `SCE01001` playback, voice streams, and bitmap subtitles |

---

## License

Project Uzuki is licensed under **AGPL-3.0-only** — see [LICENSE](LICENSE), [CONTRIBUTING.md](CONTRIBUTING.md), and [SECURITY.md](SECURITY.md).
Third-party software (Godot Engine, .NET runtime, `wol-engine` dependencies) retains its own licenses under `distribution/` and `addons/wol_engine/licenses/`.
Xenosaga Episode I is © Bandai Namco Entertainment / Monolith Soft; this project is an independent, unofficial runtime and contains none of its data.
