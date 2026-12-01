<!-- SPDX-License-Identifier: AGPL-3.0-only -->
# Distribution & Release Pipeline

Project Uzuki ships self-contained player archives for **5 platforms** (`linux-x64`, `windows-x64`, `macos-universal`, `android-arm64`, `ios-arm64`) built exclusively from audited binary engine SDKs (`wol-engine-release`) with zero retail game assets, zero engine source, and zero test code.

---

## Targets & Output Archives

| Target | Host OS | Export Preset | Output Archive |
| --- | --- | --- | --- |
| `linux-x64` | Linux | `Linux x86_64` | `dist/ProjectUzuki-<ver>-linux-x64.zip` |
| `windows-x64` | Windows | `Windows x86_64` | `dist/ProjectUzuki-<ver>-windows-x64.zip` |
| `macos-universal` | macOS | `macOS Universal` | `dist/ProjectUzuki-<ver>-macos-universal.zip` |
| `android-arm64` | Linux or macOS | `Android arm64` | `dist/ProjectUzuki-<ver>-android-arm64.zip` |
| `ios-arm64` | macOS (Xcode 16.4) | `iOS arm64` | `dist/ProjectUzuki-<ver>-ios-arm64.zip` |

Every `.zip` has an adjacent `.zip.sha256` checksum file and includes:
- Compiled game + `Saga.Gameplay.dll` + vendored `WolEngine.dll` / `WolEngine.Core.dll` / `WolEngine.PS2.dll` + native `libspatial.*`
- Self-contained Godot 4.7.2 + .NET 10 runtime
- `LICENSE`, `README.txt`, `BUILD.json` (revision/checksum provenance), and `licenses/` (Godot, .NET runtime, and `wol-engine` third-party notices)

---

## Building Locally (`tools/release.py`)

```sh
# Linux / Windows / macOS native host build
python3 tools/release.py linux-x64 --version v0.1.0-preview.local

# Android arm64 (requires .NET android workload, Java 17, Android SDK 35, and keystore)
python3 tools/release.py android-arm64 --version v0.1.0-preview.local \
  --keystore /path/to/release.keystore --keystore-user alias --keystore-password secret

# iOS arm64 (macOS + Xcode + .NET ios workload; omit --project-only when signing)
python3 tools/release.py ios-arm64 --version v0.1.0-preview.local --project-only
```

### What `tools/release.py` Enforces

1. **Preflight checks**: Verifies host OS, Python 3.12+, `.NET` SDK version against `global.json`, workloads/SDKs for mobile targets, and clean git revision metadata.
2. **Vendored SDK verification**: Checks every file in `addons/wol_engine/` against `addons/wol_engine/VENDOR.json` SHA-256 digests before touching the exporter.
3. **Isolated staging**: Copies only an explicit whitelist (`project.godot`, `Saga.csproj`, `Saga.sln`, `global.json`, `Directory.Build.props`, `export_presets.cfg`, `runtime`, `gameplay`, `scenes`, and the target platform slice of `addons/wol_engine`) into a temporary staging directory — local disc images, `.work/`, `tests/`, and captures can never enter the exporter.
4. **Package audit**: Inspects every exported file (and APK/IPA archive members) to reject `.cs` source, `.pdb`/`.mdb` symbols, `.cpp`/`.h`, retail disc formats/signatures/hashes, and verify pinned `GodotSharp.dll` and `WolEngine.dll` SHA-256 digests.
5. **Runtime self-verification (`--verify-package`)**: Launches the exported desktop binary headlessly with `--verify-package --install-root=<empty>` (`scenes/startup/Startup.cs`), verifying:
   - Non-editor exported runtime
   - User-data directory preserved at `.../app_userdata/Saga`
   - `NativePs2IopAudioSandbox` GDExtension class loaded
   - `WolEngine` and `Saga.Gameplay` are separate assemblies
   - `Saga.Gameplay` references only `System*`, `WolEngine.Core`, and `WolEngine.PS2`
   - `WolEngine.Core` references only `System*`
   - Zero `Wol.Games.Saga.Tests` types compiled into the player
   - Zero development/source/disc files in `res://`
   - Shared WoL launch splash and window icon configured
   - Game refuses to start without a verified disc

---

## GitHub Actions Workflow (`.github/workflows/players.yml`)

Triggered on pull requests to `main`, pushes to `main`, `v*` tags, and manual `workflow_dispatch`:

- **`build_tools`** (Linux, Windows, macOS): Runs `python -m unittest discover -s tests/release -v` (18 tests).
- **`gameplay`** (Linux, Windows, macOS): Runs `dotnet run --project tests/gameplay/GameplayContracts.csproj -c Release` with only `gameplay/`, `tests/gameplay/`, and `addons/wol_engine/platforms/*/portable/` checked out (no Godot backend).
- **`player`** (`linux-x64`, `windows-x64`, `macos-universal`), **`android`** (`android-arm64`), **`ios`** (`ios-arm64`): Builds, audits, verifies, and uploads artifacts.
- **`release`** (on `main` push or `v*` tag): Downloads all 5 artifacts, verifies `sha256sum -c *.zip.sha256`, and publishes a GitHub prerelease with `distribution/RELEASE-NOTES.txt`.

### Optional Mobile Signing Secrets / Variables

| Name | Type | Purpose |
| --- | --- | --- |
| `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_USER`, `ANDROID_KEYSTORE_PASSWORD` | Secrets | Signs the release Android APK (falls back to a throwaway build-check key when unset). |
| `IOS_TEAM_ID`, `IOS_SIGNING_IDENTITY` | Variables | Enables signed `.ipa` export instead of `--project-only` Xcode project archive. |
| `IOS_CERTIFICATE_P12_BASE64`, `IOS_CERTIFICATE_PASSWORD` | Secrets | Apple signing certificate imported into a temporary CI keychain when `IOS_TEAM_ID` is set. |

---

## Updating the Vendored `wol-engine` SDK

Download all 5 platform `.zip` and `.zip.sha256` files from a `wol-engine-release` tag (e.g. `runtime-2e798722d021b68851c22e5d57f8eb8e28d9b2f1`), move `addons/wol_engine` aside, and run:

```sh
python3 tools/release.py --vendor-runtime /path/to/wol-engine-*-*.zip
```

This verifies every archive checksum and file digest, strips `editor/` binaries, normalizes text line endings, splits shared vs. per-target files, and writes a fresh `addons/wol_engine/VENDOR.json`.
