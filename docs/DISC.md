# The retail disc

US Xenosaga Episode I (SLUS-20469): a dual-layer DVD image of 4,134,912 2048-byte sectors (8,468,299,776 bytes). `SYSTEM.CNF` boots `cdrom0:\SLUS_204.69;1` (NTSC). The system identifier is `PLAYSTATION`; the volume identifier is empty.

The game reads the disc through the PlayStation 2's own contract (`Wol.Engine.Install.PS2.IPS2Disc`), which the shared engine offers in an assembly of its own: a game that is not for that console never references it, and a game that is never sees the engine's own reader except where it opens the disc (`installation/RetailDisc.cs`).

Each layer is its own ISO 9660 volume. Layer 0 spans sectors 0–2,077,327 (its descriptor at 16). Layer 1 starts at sector 2,077,312, with its descriptor at 2,077,328 (layer-relative 16), and its directory's sector numbers count from that start. Tools that read only the first descriptor (7z, bsdtar) do not see layer 1's files.

## Files

| File | Contents |
|---|---|
| `SLUS_204.69` | The main executable; it carries the native implementations of the script API. |
| `OV01.OVL`, `OV02.OVL`, `OV10.OVL`–`OV12.OVL` | Code overlays. |
| `XENOSAGA.00` + `.01` + `.02` | Archive set 0: index, then data. |
| `XENOSAGA.10` + `.11`–`.13` | Archive set 1: index, then data. |
| `IOP/` | IOP modules. |
| Layer 1: `XENOSAGA.20` + `.21`–`.24` | Archive set 2: index, then data. |

## Archive sets

Each set is read as one byte stream: its parts concatenated in order (`.x0`, `.x1`, …). The `.x0` part opens with the set's index; file data follows.

Index layout (all integers little-endian):

- Byte 0: the index's length in 2048-byte sectors (83, 4 and 3 for sets 0, 1 and 2).
- Then a sequence of entries, ending at a zero byte:
  - **Directory** — first byte `0x80 | (name length + 2)`, then the number of levels to leave before entering (0 = child of the current directory), then the name. The directory stays current until the next directory entry.
  - **File** — first byte `name length + 1`, optionally with `0x40` set; then the name, a 3-byte start sector (from the start of the set's stream) and a 4-byte size. With `0x40`, three more bytes follow (seen on packed `.fpk` entries; larger than the stored size, so probably the unpacked size — unconfirmed).

Each index's last file ends exactly at its set's length: set 0 holds 8,573 files (697,652 sectors), set 1 349 files (1,376,609) and set 2 266 files (2,057,319). Set 0 carries scenes, maps, characters, objects, motion, sound and UI; sets 1 and 2 carry MPEG-2 movies, voice (`sound/vda`), further scenes and `mtnpack`.

## Models and textures

The models are `char\pc\NAME.lex` and `map\MC_NAME.lex`; the pictures they draw come from `NAME.xtx`. Both are wrapped in the retail's ARX container (`ARX\0`, the unpacked size, the container size, a flag word, then thirty seed words and a compressed stream), except the map's `.xtx` and `.id`, which the disc keeps as they are.

### The model file (`lex\0`)

The header holds the model's name at 0x10 and the artist's at 0x30; 0x44 is the number of blocks (groups) and 0xb0 the table of their offsets. A block is a 0x190-byte structure: its name at +0x00, the offset and size of its payload at +0x24 and +0x28, its material flags at +0xc0, six texture registers at +0x120, the name of its texture at +0x150 and the name of its shader at +0x170.

The six registers are GS register values: `TEX0` (low word, high word), `TEX1` twice, then `CLAMP_1` (low word, high word). `TEX0` carries the format (bits 20–24), the buffer width in 64-pixel units (14–18), the texture size (26–29 and 30–33), the palette base (37–50) and the texture base (0–13). The block's own registers are relative to the texture area, which starts at block 0x3800.

The payload is a VIF1 command stream: `STCYCL 0x0101`, then UNPACK commands, then `MSCNT 0x17000000`. An UNPACK's four-byte header is the address, the marker (0x80, or 0xc0 when the byte records are unsigned), the record count and the record format (0x6c four floats, 0x60 one float, 0x6e four bytes, 0x72 one byte, 0x68 three floats, 0x7c the quadword a material batch patches with). The vector unit takes its data in words, so a transfer of whole bytes is padded out to a word.

Only five VIF commands occur: UNPACK, `STCYCL`, `MSCNT`, `STMASK` and `NOP`. `STMASK` (0x20000000 and the mask that follows it) sets the mask the transfers under it are written with; the map's blocks set 0xc0c0c0c0, which keeps the texture coordinate's lane when they write their normal index into the other three. `NOP` pads the stream between the batches.

Two vertex layouts exist, told apart by the material flags (0x80 float, 0x10 map):

| Address | Float layout | Map layout |
| --- | --- | --- |
| 0 | header, then the V positions (x, y, z) with the texture coordinate s in the fourth lane | the same |
| V+1 | the V normals (nx, ny, nz) with the texture coordinate t in the fourth lane | the t coordinate alone, as V1-32 |
| 2V+1 | the V colours as floats | the V colours as four bytes |

The float layout uploads the header, the positions and the normals in **one** UNPACK of 2V+1 records; the map layout uploads the header and the positions alone (V+1 records) and the t coordinates and the colours separately. A block with flag 0x10000 also carries a byte index into the retail's 114-entry normal table at V+1, under the mask 0xc0c0c0c0: the index lands in the other three lanes and the t coordinate stays in the fourth, so the block is lit by the point lights of the map rather than drawn plain. 128 of the disc's 248 maps carry such blocks, and every one of their blocks does.

The oldest files (`MC_UMN01`, `MC_UMN02`, the weapons and a few others) upload a whole batch in one UNPACK of 4V+1 or 5V+1 records and leave the batch header's second word empty, where the later files name the length of the header in it. The arrays sit at the same multiples of V, so the same programs read them: the header, the positions, the normals, the colours and the face normals follow one another in the upload.

Each vertex batch is an independent triangle strip of V vertices: triangle *i* is (i, i+1, i+2) for even *i* and (i+2, i+1, i) for odd *i*, which is the winding the retail's own normals follow (mean dot product +0.959 over the character model). Expanding the strip the other way round collapses every other triangle.

A batch whose header word 1 is 0x4000 is a **material batch**: it carries no geometry but reloads the GS registers, so the strips that follow are drawn with another texture or another palette. Its nine quadwords are the batch header, the GIF A+D tag, `CLAMP_1` (the 64-bit value in the first two words, the register number 8 in the third), `TEX0_1` (the value in the first two words, the register number 6 in the third), a second `TEX0_1` with both bases lowered by 0xe00 blocks (the flip buffer), the material colour, zero, the second colour and the material tag. A material's registers are absolute: they carry the texture area base in both the texture base and the palette base, while the block's own registers do not.

The oldest material batches hold five quadwords instead of nine and leave the header's third word empty; they send the same texture registers and then patch the material's own colours into the vector unit's memory with three masked UNPACKs of one quadword each.

So a block is drawn in several runs, one per material: the character model has 37 blocks and 10 material batches (47 runs), the map has 329 blocks and 79 material batches (408 runs). Within one model a texture name always names one picture — the window, the palette, the format and the buffer width — so a run whose material draws a different picture needs a name of its own.

All 1317 models of the disc convert to the engine's format, the 248 maps of the game among them.

### The texture sheet (`XTX\0`)

The sheet is a container of rectangles: `XTX\0`, the file size, the rectangle count, then a 20-byte entry per rectangle (width, buffer width, height, the word offset it lands at in the texture area, the packet length and the packet offset). Each rectangle's pixels are uploaded to the Graphics Synthesizer's local memory as 32-bit values, but most of a model's textures are read back as 8-bit texels through a palette, so the same pages hold a different picture in each format: a 512 × 128 rectangle uploaded as 32-bit with a buffer width of 8 fills 32 pages, which read as 8-bit with a buffer width of 16 are a 1024 × 256 image.

The palettes sit in the same sheet, as 16 × 16 rectangles of 32-bit colours at the block the texture's `TEX0` names, in the CSM1 arrangement, where palette index *i* is found at position *i* with bits 3 and 4 swapped. The map's sheet holds a 512 × 128 and a 128 × 128 rectangle, which together fill the whole 2048-block texture area, so it reads back as one 1024 × 512 picture whose last rows are the seven palettes.

The texture registers' clamp folds the model's texture coordinates into the window the block draws, and the models name their windows in two ways, told apart by the low bound:

- a low bound that is a mask (a run of low bits, 2^k − 1) keeps a power-of-two window at the high bound and folds the coordinate into it with that mask: u = (u & MINU) | MAXU, the window being MAXU … MAXU + MINU;
- any other low bound names the rectangle the two bounds give: MINU … MAXU, the coordinate folding around it.

Six blocks on the disc name their bounds the other way round (a low bound of 47, 71 or 95 under a high bound of zero). Their window then starts at the high bound and is as wide as the low bound says, as a window of a mask would be.

The texture coordinate is absolute over the whole texture — texel u = s · TW, texel v = t · TH — and folds into the window; it is not relative to the window. The map's mode bits and this rule agree on every one of its 408 runs, and every window so named lands on real content of the sheet.

A mask folds every coordinate back into its window, however far the coordinate runs, so a triangle whose coordinates run across several windows' widths shows the window's picture repeated across it: the opening's chain-link fence (`fence1` of `MC_VOK23`, a 64 × 64 window under the mask 63) runs some 219 texels, three and a half repeats, over each panel. The installer marks the surface's axes as repeating (bits 1 and 2 of the installed surface's flags) and, since a picture the engine draws does not repeat, cuts each such triangle along the lines where its coordinates cross from one copy of the window into the next: each piece lies within one copy and is drawn from the window itself, and the corners a cut makes take the position, normal, colour and weights between the corners they lie between. The fence's panels draw their three and a half diamonds across as the longplay shows them, whether the surface keeps its own picture or is packed with others. Every texture the installer reads holds one picture, and the PS2 draws from it at every distance, so the retail's surfaces are drawn without mipmaps: the fence's wires stay drawn far off instead of fading into a smaller level.

## Field places

A place of the field is a text file of its own, `scene\cfNNNN.txt` (`scene\evNNNN.txt` for a cutscene), and the file is named after the place's number. It opens with `#scn` and closes with `#end`; between them every line names one of the retail's 23 scene commands, either on its own or with the number of the buffer it fills in front of it. A comment runs from a semicolon to the end of the line, and the retail ignores a command it does not know.

The commands are `reset`, `loadmap`, `loadact`, `loadface`, `loadmot`, `loadtex`, `loadmovie`, `loadeffect`, `loadene`, `script`, `player`, `dummy`, `loadse`, `loadsmd`, `mpeg2`, `mpeg2_btl`, `mpeg2_nofade`, `enese`, `npcse`, `event_btl`, `disk`, `save` and `player_lock`.

`loadmap` names the map the place shows and `script` names the stage script it runs: the place 210 shows `MC_VOK21` on stage `ST0210`, the place 10 shows `MC_VOK01` on stage `ST0010`. The disc holds 387 places of the field and 181 cutscenes, and they show 196 maps between them.

### The stage script

The stage script a place runs is `scene\STnnnn.evt` (386 of them) — the same `FL00` container the cutscene scripts use, and so the same translation. Its main class extends `xeno/Stage`, where a cutscene's extends `xeno/Scene`; the rest are inner classes: the place's player (`$Player`, over `xeno/Chr`), its NPC (`$NPC_NORMAL`, over `xeno/Enepc`) and its map units (`$Mapunits`, over `xeno/MAPUnit`).

All 567 stage scripts the places name translate. Together they call 198 native signatures, and those are what the field's runtime has to present: the camera (`Camera.setCFAnglePers`, `setCFHokan`, `setFog`, `rotateSPL`, `transSPL`, …), the characters (`Chr.setArgs`, `getArgs`, `getFlags`, `childGetPeer`, …), the lights (`Light.setColor`, `Light.setDirection2`), the stage (`Stage.setColor`, `Stage.setVisible`) and the player's control (`Runtime.setPlayerControl`, `setPlayerMoveParam`, `setDefocusQuick`).

One stage script, `SCE01020`, starts a thread for a method `point_light` that no class of the disc has; the retail's VM looks the method up when the thread starts, so the thread has nothing to run and ends at once.

### Naming the actors

`loadact` names an actor by an id (`CID_KOSMOS1`, `EID_FESO_001`), and the retail's own table of the models — the `model` symbol in `SLUS_204.69` — turns the id into the file that holds it. The table is a tree of prefixes and directories: the id's prefix picks the family the model is in (`cid_` → `char\`, `eid_` → `enemy\`, `rid_` → `robo\`, `wid_` → `weapon\`, `mid_` and `aid_` → `obj\`), that family's own prefix picks the directory inside it (`pc\`, `npc\`, `ppl\`, `citi\`, `feso\feso_`, `aobj000\acc_`, …), and the name that is left picks the file. So `CID_KOSMOS1` is `char\pc\kosmos1.lex`, `EID_FESO_001` is `enemy\feso\feso_001.lex` and `AID_037` is `obj\aobj000\acc_037.lex`.

A name that begins with a plus lists the spellings the id may have, comma separated (`+andrew_h,andrew`), and the disc tells which of them it holds. The places name 393 actor ids between them, of which 389 name a model the disc holds: 385 different ones. The four that do not are the retail's own mistakes (`CID_ALEN`, `CID_ANDREW1_H` and two names that are not ids at all).

Each model has its pictures in a sheet of its own, `NAME.xtx` beside it. A few models carry their pictures inside the model file itself and have no sheet to read: `obj\aobj000\acc_037` and `acc_064`, `map\MC_GUN08` and the four matumoto markers.

## Scene scripts

Scripts are Java class files (`CAFEBABE`, version 45.3) packed in `FL00` containers:

- `system.evt` (set 0 root): `java/lang` (`Object`, `String`, `StringBuffer`) and the native API stubs in `xeno`, `xeno/util` and `xeno/vm`.
- `base.evt` (set 0 root): `xeno/plan` — the shared script library (`SEvent`, the scene/map/flag/character number tables, party data) — and `xeno` `Enepc`, `MAPUnit`, `Monitor` and `Uwamono`, which are plain Java over `Unit`.
- `scene/STnnnn.evt` (386 in set 0) and `scene/SCEnnnnn.evt` (92 in set 1, 89 in set 2): one scene each, in the default package (`STnnnn` and its inner classes). All 567 parse with the layout below (1,719, 808 and 628 classes).

`FL00` layout (little-endian):

- `0x00` magic `FL00`; `0x06` package count (u16); `0x08` total size.
- From `0x0c`, one group per package: package-name offset (u32), package-name length (u16), class count (u16), then one 16-byte entry per class: name offset, name length, data offset, data size. Names are NUL-terminated `Name.class` strings in a table after the groups.

The classes' own UTF-8 constants also end in a NUL byte. `xeno/XenoConstants` is a 24-byte class with an empty constant pool; its values are inlined into the scripts.

### The native API

The stubs declare 401 native methods across 21 classes (`Runtime` 68, `Chr` 99, `Unit` 70, `Camera` 39, `Effect` 20, `Stage` 17, `Window` 13, `PlayControl` 12, `Menu` 8, `Sound` 7, `Format` 7, `Light` 6, `Toolkit` 6, `vm/System` 6, `Input` 4, `Movie` 4, `vm/Math` 4, `vm/Thread` 4, `Spline` 3, `Layout` 2, `Scene` 2). The set 0 scenes use 144 of them; `Runtime`, `Chr`, `Camera`, `Window`, `vm/System`, `Effect`, `Menu`, `Stage` and `Unit` carry nearly every call.

`SLUS_204.69` keeps its symbol table (9,870 symbols). `JNI_loadNativeClass` (0x2f0300) loads each native class by name; `findNativeMethod`/`resolveNativeMethod` bind methods to their implementations, which carry JNI names — `Java_xeno_Camera_changeID__III` — so every native method's behaviour can be read at its own symbol (402 such symbols; names containing `_` are JNI-escaped as `_1`).

Translation therefore has two layers: JVM bytecode (a fixed, documented instruction set) is lowered into flow control and typed effects, and each native method maps to an engine flow construct or presentation command whose behaviour follows its `Java_xeno_*` implementation. Java-implemented library code (`xeno/plan`, `Uwamono`, `Enepc`, `MAPUnit`) is translated like scene code. Companion files `cfnnnn.txt` and `evnnnn.txt` are the places' own files (see above); `cfnnnn.a` beside them holds the place's compiled classes and is not yet read.

**The battle's units.** `data\yamamoto\batdat.bin` opens with a count of sections and their offsets; the second offset's section, up to the third, holds a 52-byte record for each unit the battle creates, starting with its hit points, ether points and four strengths as little-endian halfwords. The battle overlay (`OV01.OVL`) reads a character's record by the character's own number, the record before it (`dataUnitInitGet`), and numbers the characters as it names their files: 1 chaos, 2 KOS-MOS, 3 Shion, 5 Ziggy, 6 MOMO, 7 Jr. and 10 Virgil. The party's members are numbered the same way, so the tutorial's party (3 and 2) is Shion at 80 HP and 14 EP and KOS-MOS at 120 and 20, as the longplay shows them. The installer keeps the table as the disc holds it (`battle/batdat.bin`) and the game state starts each character from its record.

**The field radar.** `data\yajima\cf_rader00.xtx` uploads one 128-by-128 rectangle of 32-bit words that the retail reads back as 8-bit texels in a 1024-wide buffer: the 128-by-128 panel at the sheet's origin and the two 8-wide, 144-tall bars beside it (texels 128..136 and 136..144). GameRadarDraw (0x252fc8) draws the panel with the palette at byte 0x33800 (the 16-by-16 CT32 block at 96, 112) and the bars with the next palette (0x33c00), all at alpha 0x60 of 0x80, from the place the game gives it (352, 288): in the 512-by-448 frame the panel stands at 359.5, 295.4 and the bars run from 287.4 to 431.4 either side of it, which the longplay's radar (448..613 across, 302..419 down at 640 by 448) matches. DrawRadarInfo (0x253520) marks every actor within 56 across and 48 down of 425.5, 360, at 4 pixels to a unit: enemies in a red that pulses, the actors it singles out in yellow, the rest in green and the player in red. The installer saves the panel and the bars as pictures; the field draws them in its window layer. The ping that turns with the player (DrawRadarPing) is not drawn yet.

**The battle's status panels.** The battle overlay loads `data\yamamoto\stat\stat.xtx` at block 0x3800 and reads it as 8-bit texels in a 1024-wide buffer; its texture slots (`xtxAdr`) name where each kind of picture starts and which palette colours it. The labels, digits and gauges (menuStatEnvMake: slots 0 and 3) take the palette at the sheet's byte 0x2e400, the portraits and the active member's glow (menuFaceEnvMake: slots 8 and 9) start 256 texels in and take the palette at 0x2f000. menuPlStatPut draws member n's panel at 172·n across and 16 down of a 512-by-448 frame: the portrait (the character's number less one, six to a row of 40-by-80 portraits), the labels, HP and EP in 12-by-16 digits with the most in 10-by-13 digits after a slash, six AP arrows, the boost gauge with its pink fill and the boosts. menuNumPut draws the digits with the vertex colour 0xff, twice the texels' own brightness. The active member's glow is added at a strength that swings with the frame; saga's canvas adds in linear light, so the glow shows fainter than the retail's. The installer cuts each picture from the sheet and the battle draws them on the field's window layer.

**The battle's command list.** menuKeyGuideDisp draws the choosing member's commands from 8, 292 of the frame (where menuStatDispCreate places it), each row 4 further across and 28 further down: the button's plate (24 by 24 at row 192 of the status sheet, dim at 216), then menuGuideFrameDisp's bar 24 further across, a 56-by-11 quarter at 132, 196 drawn four times mirrored into 173 by 24, over a ground darkened to a quarter, tinted from the table at 0xa468f0 (blue for a technique, pink when the technique record's sixth byte is set, green for the menu). The name sits over it in menuFontPut's letters, 10 by 18 in a 25-wide grid from texel 512 of the sheet (palette at byte 0x2d000), centred on 17 letters; the overlay's character table (0xa46af8) gives each letter's cell. The square and the triangle hold the unit's first two techniques: the battle table's fourth section names six techniques for each unit, its third holds the 24-byte technique records, and the overlay's dataNrmNameGet and dataSpcNameGet tables (0xa41848 and 0xa41a58, 12 bytes an entry whose first word points to the name) name them. The installer reads `OV01.OVL` (an ELF; addresses map to the file through its program headers) for the names and the letters' order, and saves the names in `battle/techniques.txt`.

**The battle map.** The status sheet's second rectangle lands at block 0x38c0 (the overlay's texture slot 4, texel 768 of the 1024-wide buffer) and holds, besides the palettes, the battle map's art: its frame, the small portraits, the boost logo. menuMapDisp colours it with the palette at slot 5 (byte 0x2f400, translucent blue) and draws the frame from one quarter (texels 1..64) four times, mirrored across and down with a 12-pixel band between the halves, at the place menuStatDispCreate gives it (376 across, brought up to 300), and the markers over and under it (12-by-10 halves at 0, 64 and 0, 75), tinted blue or pink from 0xa46890 by the side being chosen. The map's contents (menuMapItemDisp: each combatant's portrait by its place on the field) are not drawn yet.

**The battle's enemies.** A field enemy (`xeno/Enepc`) carries up to eight monster sets in its halfwords from argument offset 80 (−1 where unused); the field engine's Check_Encount picks one at random, and the battle overlay reads that set from the battle map's AI file, `yamamoto/think/thinkNNN.bin`. thinkMapGet finds NNN as the index of the battle map in the overlay's table at 0xa3e8e8 (100 words); file 000 serves the rest. In an AI file the first halfword is the offset of the set table: ten bytes a set (the offset of its members, the map it is fought on, the offset of its own code, two spare halfwords), ended by a zero offset. A set's members are eight bytes each (unit number, place on the field, offset of its AI code, spare), ended by a zero unit. The units' statistics are the battle table's records and their names the overlay's pointers from 0xa41c54 (dataEnemyNameGet, units 33 on). The tutorial's drones are map 36's set 3 (Attack Drone at place 13 between Drone M and Drone F, units 115–117); the battle map is the game's location: `Runtime.setLocation(I)` (a library method that calls the native with −1 and 0) stores its number at 0x337ac0 whether or not a place goes with it, and SCE010B00 sets 36 before it jumps to stage 9001, whose enemy carries set 3. Maps the overlay's table does not name have no sets. The installer keeps the AI files (`battle/think/NNN.bin`, with the map table in `battle/think_maps.txt`) and the names (`battle/enemies.txt`).

**The target's name.** objDispEnCur draws the chosen target's name with monsNameDisp: a green bar 161 by 24 at 8, 92 (menuGuideFrameDisp at half-width 80) with the name centred on 16 letters, 2 across and 3 down.

**Battle places.** A set member's place is a row of the battle overlay's table at 0xa3dcf0 (dataPosTblGet; 32 bytes a row: x, y, z, w as floats, then the battle line as a halfword). Enemies stand at positive places, x toward them; a negative place is the same row mirrored for the party's side. The tutorial's drones stand at 13 (2, 0, 0), 16 (2, 0, 3) and 10 (2, 0, −3), all on line 1. The places are in the field's own units (the simulator floor spans ±7.2). A unit's model is its character id from cidChgTbl (0xa3e258, a halfword for each of 196 units), which the executable's model table names as a script's model id does: 0x4501 is enemy/fema/fema_001 (Attack Drone), 0x4701 and 0x4702 enemy/feso/feso_001 and 002 (Drone M and F), and 1, 2 and 3 are Shion, KOS-MOS and chaos. The party's places are the formation in the party data (0x30: three entries of a halfword unit and a byte place, 1 to 9). The retail fights on a battle map of its own, `yamamoto/map/mapNNN.bin` by location (three sections: a `lex` model, an `XTX` sheet and the battle's camera data at the offset in its fifth word); saga stands the units on the field instead, centred between the player and the enemy met, until it loads the battle map and its camera.

**Battle think code.** The battle's enemy AI, its tutorial messages and its cameras are programs for one small VM in the battle overlay (thinkExecSub 0xa1def0). A program is a stream of halfwords: an opcode below 99, dispatched through cmdTbl (0xa3edc8; the debug names are cmdStrTbl 0xa432a8 from entry 68: EXIT, GO, GOSUB, RETURN, BRA, ONGO, ONGOSUB, RSET, …, MSG, …, CAM_SET_POS, …, DEAD_TIME), then the operands the command reads. An operand with bit 15 set names a register, otherwise it is a 15-bit signed number. Registers are halfwords of the running context, numbered by the low 14 bits; with bit 14 set a register is indirect, holding a byte offset into the program's own image whose halfword is the value (the head of an image is its data area). Jump targets are byte offsets in the image. BRA a, test, b, target compares a with b (test 0 to 5: EQ, NE, GT, GE, LT, LE) and jumps when it holds; ONGO and ONGOSUB take a value, a count and that many targets; MSG carries its text inline, NUL-terminated and padded to a halfword, then one operand. A command that returns 2 waits and runs again on the next frame (WAIT_CNT n, WAIT_CAM_MOVE, WAIT_MSG, WAIT_EVENT). Camera coordinates are hundredths of a field unit.

A battle map's third section is its camera program: the halfword at its head is the offset of a zero-ended list of camera sets, each a zero-ended list of (camera event, code offset) pairs, and camEventExec runs the code the set names for each event. Map 36's set 0 answers events 1 to 25; event 4 aims at (−0.50, 0.88, 0.62) from (2.64, 2.86, 13.40) and moves the eye to (10.53, 4.98, 7.76) over 140 frames, behind the enemies looking back at the party, as the longplay's battle is seen. Like the scene scripts, this code is translated into the engine's flows at install time (ThinkTranslation), not interpreted: the installation holds each AI file's set and member code and each battle map's camera events as flows (`battle/think/NNN.json`, `battle/camera/NNN.json`). Control flow is the flows' own (GOSUB and ONGOSUB expanded in place, WAIT_* as awaited waits); every other command, and every register operand, is a call `think/NAME(I…)V` with the raw operand halfwords, which the battle binds to its own state. The operand counts were checked by decoding all 11,531 reachable instructions of the AI files; PRINT carries text like MSG, and the commands that take a unit (BOOST, ATKTBL, UNIT_CHANGE) read it from a fixed register, not an operand. The battle binds its map's camera program (BattleSession): CAM_REF_MODE and CAM_CAM_MODE make CAM_SET_POS set the target or the eye at once, CAM_REF_MOVE_MODE and CAM_CAM_MOVE_MODE make it set their destinations, and CAM_MOVE's third operand is the move's length in frames; the battle opens with camera event 4. Battle space is x toward the enemies, y up and z to the party's left as the camera behind the enemies sees it (the tutorial's Shion stands back right). The monster set's own code is the battle's script, which the battle starts with it: the tutorial's (think001 set 3) places the window with MSGPOS (20, 120), shows each message with MSG (a number of zero waits for the button, any other closes the message after that many frames), waits with WAIT_MSG and drives the tutorial's demonstration with VPAD_SET. The text is EUC-JP; the full-width space (0xa1 0xa1) opens each line. battleMsgPut hands the text to the executable's window (0x281c60), which spans 590 by 110 on the screen. The opening camera event picks one of three views at random (RRRND, then BRA at 75 and 50). The overlay reads the battle map's number from 0x362612, which no field code names; the encounter's set, first-strike grid and flags are the halfwords beside it (Check_Encount).
