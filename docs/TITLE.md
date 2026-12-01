# Boot and title

## Installation

`installation/RetailDisc.cs` is Xenosaga's catalog for the engine's `PS2Disc`: the US boot line and the SHA-256 of every file on both layers. `RetailArchive` reads members of the three archive sets (see [DISC.md](DISC.md)) by the names the game uses under `data\`; each part is verified whole before any of it is read.

`RetailInstallation` writes a complete `content/<generation>/` and only then atomically replaces `manifest.json`, so a rejected or failed install keeps the previous installation. `RetailContent` re-verifies each asset's digest when it first loads it.

| Asset | From | Conversion |
|---|---|---|
| `logo_publisher` | `namco.ipu` (121 pictures) | Theora, 512×448, 30 per second |
| `logo_developer` | `logo_msi.ipu` (228 pictures) | Theora, 512×448, 30 per second |
| `title_background` | `title.jpg` (512×448) | PNG |
| `title_words` | `yajima/title_obj.xtx`, `font1.tex` | PNG: 120×72 RGBA32, one 18-line row per menu item: New Game, Continue, then the added Settings lettered from the game's font into the first of the two rows the US disc leaves blank for the hard disk |
| `title_particle` | `SLUS_204.69` at 0xa0f8f0 | PNG: the 8×8 particle disc the overlay uploads (packet 0xa0f8e0) |
| `sound_confirm`, `sound_move`, `sound_pause` | `IOP/LIBSD.IRX`, `IOP/SSD.IRX`, `sound/sed/REGIST.SWD` and `.SED` | WAV, 48 kHz stereo: system sounds 1, 3 and 4, played by the game's own sound driver |

The XTX holds one RGBA32 image: `XTX\0`, file size, image count, an entry table at 0x10 (width u16 at +0, height u32 at +4), GS registers, then texels at 0x50. GS alpha 0x80 is opaque; it is doubled into 8-bit alpha.

Settings is lettered in the retail words' style: grey 62 on white, capitals 10 lines tall from line 4 of the row, centred on column 60. Its letters are the font's full-width ones (EUC 0xa3 with the ASCII code's high bit set), set by their inked columns one column apart, with face and edge both inked (the retail words' heavier stroke), and scaled by area from the font's 14-line capitals.

### The game's font

`font1.tex` is the font `xglFontLoad` loads at boot (`font0.tex` is the alternative it can load instead). It is a VIF packet: two GS image transfers of 0x3c000 bytes (VIF `DIRECTHL`, then a GIF `IMAGE` tag), each 320×192 32-bit pixels, followed by the 512-byte proportional width table at `0x78040` read by `xglFontGetProportionalSize` (`0x21ac78`). The game uploads the pixels as PSMCT32 into a 5-page-wide buffer and samples the buffer as PSMT4, 640×768 texels per transfer, so the installer rearranges them through the engine's native `NativePs2GraphicsLayout` (the GS page, block and column layouts): the upload is packed as PSMCT32 and read back as PSMT4. Each texel holds two glyph layers of two bits (low bits first: 0 clear, 1 the letter's edge, 3 its face); a palette picks the layer.

`xglFontGetKanjiClutUV` (0x218ab0) maps a two-byte EUC code to a glyph number *g* = first byte × 94 + second byte − 0xa1, plus 0xc4e2 below row 0xad, 0xc30c below 0xb0 and 0xc250 from there (16-bit). The glyph is the 20×24 cell at column *g* mod 32, row (*g* / 32) mod 32 of layer *g* / 1024. Layer 0 (the first transfer's low bits) holds the symbols, digits, Latin letters, kana and the first kanji; layer 3 (the second transfer's high bits) holds the 256 proportional glyphs (see [SCRIPTS.md](SCRIPTS.md)).

### The system sounds

Xenosaga's sound runs on the I/O processor: Sony's sound library (`LIBSD.IRX`) and Square's SSD driver ("PS2_SuzukiSoundDriver" 2.5, `SSD.IRX`), reached from the game through a remote-procedure server (`RSSD.IRX`). A sound is a sequence (`.SED`) playing samples from a bank (`.SWD`). The boot loads the resident set `REGIST` into bank slot 0; the title's sounds are its system sounds 1 (confirm, and the logo skip), 3 (a move) and 5 (the buzzer for an unavailable hard-disk item, which this title has none of).

The installer renders them in the engine's PS2 IOP audio sandbox, booting the driver as RSSD does for the game: `sceSdInit(0)`, `SsdInit(work, 0x20000, 0)`, the bank through `SsdAddWaveData` and `SsdNextWaveData` in 64 KiB pieces, the sequences through `SsdAddEffectData`, then `SsdPlayEffectNormal(handle << 16 | n, parameter)`. The driver's tick comes from the hard timer it sets up. The title passes a random parameter for these sounds; it does not change them, so each renders the same every time. A rendering ends 50 ms after the sound falls below 16 (of 32767).

IPU is the PS2's intra-only MPEG-2 picture stream. FFmpeg decodes it, on one thread (threaded IPU decoding drops pictures nondeterministically). Each picture becomes one frame: the game advances movies one picture per game frame, and its frames are two vertical blanks (`xglRenderSyncMove` waits until `xglRenderVSyncCallback` has counted two), so 30 per second. Theora stores a repeated picture as an empty packet, so the installer checks the frame count as packets.

## Retail flow

The boot overlay (loaded at 0xa00000) runs:

- `LogoFirst`: clears to black, checks the hard disk and memory card, then `Logo`.
- `Logo`: `ipuplay("data\namco.ipu")`, then `ipuplay("data\logo_msi.ipu")` unless the first was skipped. `ipuplay` shows one picture per frame and stops when the pad's Start bit (0x800) is held, playing system sound 1; a skip ends both logos.
- `Title`: loads `data\yajima\title_obj.xtx` and decodes `data\title.jpg`, then runs the title with its particle layer (`particle_reset`, `build_mipmap`), memory card and hard disk checks, and hands over to `MenuFileMain` (Continue, the loading menu), `TitleHddInstall` (the hard-disk item) or a new game (`PartyDataInit`).

## The title (`Title`, 0xa00e18)

One title frame is one game frame (two vertical blanks). Each frame draws, on the 512×448 screen:

1. **The picture**, full screen.
2. **256 particles**, additive (GS `ALPHA` 0x48: Cs·As + Cd), each an 8×8-texel sprite of the particle disc, 1 to 4.9 pixels wide. Each frame a particle is drawn where it is with a new alpha of 1–16 (of 0x80), then moved; leaving the screen (x outside 0–512, y outside 0–448) resets it. `particle_reset` (0xa00d18), in sixteenths of a pixel:
   - odd particles start at x 0x1a00 + rand & 0x7ff and move right at 8 + rand & 0x7f; even ones at x 0xfe00 + rand & 0x7ff (16-bit, so partly off the left edge) and move left at the same range;
   - y is rand & 0x1fff, and the vertical speed is trunc(trunc((y − 0xe00) / 512) × speed / 16), so particles spread from line 224;
   - the size is 0x10 + rand & 0x3f.
   The random numbers are the game's own: a 64-bit state × 0x41c64e6d + 0x3039, giving bits 16–30. The state at the title depends on how long the logos ran, so the exact particles differ between boots; the conversion uses the same generator from a fixed state.
3. **The menu words**, opaque with linear filtering (`ALPHA` FIX 0x80; the words' white boxes sit on the picture's white centre). The selected item is drawn 180×18 at x 166, the others 140×12 at x 186; item *i* is at line 288 + 18*i* (selected) or 291 + 18*i*. Both sizes centre on x 256.
4. **The fade**: a full-screen sprite blended with FIX starting at 0x80 and falling by 4 a frame, so it clears in 32 frames. Retail crossfades from the frame the logos left, which is black at the developer logo's end; the conversion fades from black.

The menu, per frame:

- 600 frames without a move return to the logos (the routine returns to the boot overlay).
- Up and Down (pad bits 0x1000, 0x4000) move the selection at any time, within the items present (New Game and Continue; the hard-disk rows appear only with a hard disk), with system sound 3. A move resets the idle count and holds off confirming for at least 4 frames.
- Confirming (Start or Circle, pad bits 0x800 or 0x20) waits for that hold-off and for the fade to clear. It plays system sound 1. New Game starts the game (`TitleGameInit`, then the new-game entry); Continue opens the load menu (`MenuFileMain`).
- The selection starts on Continue when a save exists, otherwise on New Game.

The retail's title has four items: New Game, Continue, and the two the US disc leaves blank for the hard disk. New Game runs `TitleGameInit` and writes the scene number 0x100003e8 — event scene 1000 — into the game state, and the game starts there (see [OPENING.md](OPENING.md)). Continue runs `TitleGameInit` as well and opens the loading menu. The third item installs the game on the hard disk (`TitleHddInstall`), and the fourth writes the scene number 0 and starts the game.

## Presentation

`TitleSequence` plays the two logos and then runs the title as above, fitted to 4:3 (the console's 512×448 picture on a 4:3 screen), with the title's logic on every second 60 Hz tick. Start during a logo goes straight to the title. New Game plays the opening — the prologue and the opening movies, then the opening's scripts — and Continue shows a notice and returns to the title.

The added Settings item follows Continue, drawn and moved like the retail items. Confirming it opens the settings window (the engine's graphics panel, with 30 frames a second as the original rate, and its controls panel); the title waits while the window is open, idle count included, and resumes on Settings when it closes.

System sound 1 plays when Start skips the logos and on every confirm (Settings included); 3 plays on each move.

Not yet presented: save detection (the selection always starts on New Game, as retail does without a save; saga has no saves yet).

## Checks

```sh
godot-dotnet --headless --path . -- --install-disc=/path/to/disc.iso --install-root=/tmp/xs-install
godot-dotnet --headless --fixed-fps 60 --path . res://tests/title_sequence_contracts.tscn -- --install-root=/tmp/xs-install
gamescope --backend headless -w 1280 -h 720 -W 1280 -H 720 -- godot-dotnet --fixed-fps 60 --display-driver x11 --audio-driver Dummy --path . res://tests/title_sequence_contracts.tscn -- --install-root=/tmp/xs-install --capture=/tmp/xs-captures
```
