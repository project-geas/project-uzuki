<!-- SPDX-License-Identifier: AGPL-3.0-only -->
# Contributing to Project Uzuki

Thank you for your interest in Project Uzuki! Please follow these guidelines when contributing.

## Core Principles

1. **Zero retail assets**: Never commit, bundle, link to, or download any copyrighted assets, disc images, scripts, fonts, audio, or movies from Xenosaga Episode I. Players must supply their own verified US disc (`SLUS-20469`).
2. **Independent implementation**: This is not a decompilation project. Write clean-room C# implementations from observed formats and behaviour.
3. **100% Godot-free gameplay**: All game code belongs in `gameplay/Saga.Gameplay.csproj` and must reference only `WolEngine.Core` and `WolEngine.PS2` (zero `GodotSharp` references). Reusable engine behaviour belongs in `wol-engine`.
4. **Translated scripts, single-threaded mutable state**: Scene scripts are translated at install time into `wol-engine` flows; runtime state is authoritative, strongly typed C# updated in place on the game thread.
5. **License**: All new files must carry `SPDX-License-Identifier: AGPL-3.0-only`.

## Local Verification

Before opening a pull request, verify:

```sh
# 1. Build Debug, Release, and ExportRelease with zero warnings
dotnet build Saga.csproj --no-incremental
dotnet build Saga.csproj -c Release --no-incremental
dotnet build Saga.csproj -c ExportRelease --no-incremental

# 2. Pure .NET Godot-free gameplay contracts
dotnet run --project tests/gameplay/GameplayContracts.csproj -c Release

# 3. Release pipeline & provenance unit tests
python3 -m unittest discover -s tests/release -v

# 4. Headless Godot contract suites (with a local verified install)
godot-dotnet --headless --fixed-fps 60 --path . res://tests/title_sequence_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/field_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/scene_contracts.tscn -- --install-root=/path/to/install
godot-dotnet --headless --path . res://tests/playthrough_contracts.tscn -- --install-root=/path/to/install
```

Rendering checks (`*_render.tscn`) must run on an isolated headless display (`gamescope --backend headless ...`), never on an interactive desktop.
