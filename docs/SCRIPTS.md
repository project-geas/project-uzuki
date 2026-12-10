# Scene scripts

Xenosaga's scenes are Java programs. Each scene is an `FL00` package (`scene\NAME.evt`) of class files that the retail VM runs against the `xeno/*` API. The library is `base.evt` (`xeno/*`) and `system.evt` (`java/lang`), in the first archive set. Most library methods are native: they are code in the executable that drives characters, cameras, lights, effects, windows and sound. The rest are small Java methods over those natives.

Saga translates the scripts at install time (`installation/SceneTranslation.cs`) and runs them as engine flows (`runtime/SceneScript.cs`). Nothing interprets bytecode at run time.

## Packages and classes

- `FL00` header: group count (u16 at 6). From 0x0c, each group gives its name (offset u32, length u16) and file count (u16), then per file its name (offset, length) and data (offset, size), all u32.
- Classes are standard big-endian class files. Script text is the game's own bytes (ASCII in the US scenes, EUC-JP elsewhere). It is kept one byte to one Latin-1 code unit.
- A scene's class is the package's one subclass of `xeno/Scene`. A placeholder scene's class is not named after the scene: `SCE010OP` is `SCEDummy`.

## Translation

- **The scene flow.** The scene object is constructed; then `init`, `play` and `cleanup` run in turn, each one the scene declares. The scene runner looks these names up (the executable's strings for `init`, `play` and `cleanup`, 0x25a210–0x25a778). The order is inferred, not yet traced.
- **Threads.** `Thread.create(object, "method")` is `Thread.create()` plus `setTarget`. Each target method, named by a constant, becomes a flow of its own. `start` and `stop` start and cancel that flow. Its first reference slot holds the object the thread runs on.
- **Calls.** Calls to the scene's own methods and to the library's Java methods are expanded at each call site, so a flow has no call stack. A virtual call that a subclass overrides tests the receiver's class and branches to each expansion. Recursion is rejected.
- **Natives.** Calls to natives and to `java/lang` strings stay calls. The runtime binds each one by its signature to typed game behaviour.
- **The operand stack.** The stack is resolved at translation time into expressions over typed slots: each local, and each stack value held across a block boundary or a call, gets an int, float or reference slot in its flow. A store to a local first holds any stack value that reads it, so `x++` used as a value keeps Java's order.
- **Transitions.** Each run of bytecode up to a branch, a call into Java code or a wait becomes one transition, carrying its effects in order. Branches and switches become tests. A pass then folds away nodes that only pass control on.
- **Waits.**
  - `System.sleep(n)` is a wait of *n* ticks of the VM's clock. The VM counts a sleeping thread's ticks up to *n* (0x305730). The clock runs at 30 ticks a second, as measured from `SCE01001`'s voice stream below.
  - `waitFor(thread)` is a loop of one-tick sleeps until that thread's flow has ended. `waitSignal` is library Java code that does the same over a signal, so it is translated as written.
  - `Runtime.mpeg2(name)` is a movie that the presentation plays and the flow awaits.
- **Not supported.** `long` and `double` values, exceptions and `jsr`. The scenes translated so far use none of them.

The installed translation holds:
- each class's slot layout (instance and static fields by kind, inherited fields first);
- the flows, the scene flow first;
- the natives called, with their call counts;
- the methods expanded.

## Running

`SceneScript` compiles each flow with the engine's `FlowProgram.Compile`. Effects, conditions and delays are bound once to delegates over the flow's slots and the scene's objects, and the shared `FlowRuntime` runs them.

**An event's movies.** An event is run by its list, `scene/evNNNN.txt`, in order. Its `mpeg2`, `mpeg2_btl` and `mpeg2_nofade` commands each play `data\movie\mpeg2\NAME.pss` (`command_mpeg2_core`, 0x24bff8), and all three play it the same way: `GameMpeg2Play` (0x2507c8) reads the mode they pass only when the movie is skipped, and `mpeg2_btl` also sets the script's fade state to 2 first. The US disc has no `.cap` caption files, which `GameMpeg2Play` would draw over the movie, so the subtitles are in the pictures, and its `script` command then starts the scene's script. 60 of the 181 events play a movie this way. Event 1032 plays 1003B2, the Hilbert effect's 107 s movie that the longplay shows from 2423 s to 2531 s, before SCE01003B2. The installer keeps each event's movies with its place, and `GameSession` plays them before it starts the script.

Natives with behaviour so far:
- `println` (no effect);
- `Runtime.jumpCF` and `jumpEvent` (the scene's exit);
- the message window's `create`, `print`, `clear`, `close`, `setLocation` and `setSize`;
- `Sound.streamPlay(id, rate, volume, pan)`, which starts a voice stream (`streamPlay(id)` defaults to 44.1 kHz, full volume, centre);
- the factories for input, cameras and splines.

Every other native does nothing yet and returns its kind's default. It is counted as unpresented.

The natives of a scene's *stage* are bound by the stage that presents it (`runtime/SceneStage.cs`), and the natives of the game's own state by the state (`runtime/GameState.cs`):

| Native | What it does |
|---|---|
| `Toolkit.loadResource`, `getPeer`, `Chr.setPeer`, `Chr.childGetPeer` | The model a character is drawn with, and the peer that holds it. |
| `Chr.setTranslate`, `setRotate`, `setScale`, `setVisible`, `Unit.setTranslate`, `setRotate`, `setScale`, `setVisible` | Where a character or a unit stands, which way it faces, how big it is and whether it is shown. |
| `Chr.mtn`, `Unit.mtn`, `Chr.start`, `Unit.start`, `Chr.signal` | The motion a character plays, the way it is carried forward, and the signal it is given. |
| `Chr.look_*`, `Chr.getRotate`, `Unit.getRotate`, `Unit.getTranslate` | Where a character looks, and the turn and the place it is read back in. |
| `Chr.setEdgeFall`, `Chr.setElevatorMode` | The retail's own flags of the character: the edge fall (bit 0x8) and the elevator mode (bit 0x20) of the character's own word of flags, the halfword at 0x4d0 of the character. |
| `Chr.setFilter`, `Chr.setFilterParam`, `Chr.hairStop`, `Chr.setSortOffset`, `Unit.setSortOffset` | The retail's own words of a character: the filter it is drawn with and the filter's four numbers (the filter clears the character's bit 0x800 of its own word of flags), the two numbers its hair is stopped with, and the offset its place in the drawing order is moved by (the unit's is cut to a whole number first). The two filters are the retail's own: its Gunosys one (the number 2, `ACT_filterGuno` at 0x30b8c0) and its Stealth one (the number 3, `ACT_filterStealth` at 0x30b918). A character of a *scene* is drawn by the transparency the first of the four numbers is: the retail's model draws each of its materials by that number (`nmlPacketAddBlockMaterial` multiplies the material's own alpha by it), so the ghosts of the tutorial cutscene (SCE010B00's two soldiers and the kani), which are given a transparency that grows by 0.01 a pass, fade in as the longplay shows: they materialise one after another, the soldiers first and the kani last, each of them a thin sliver that widens as it fades in (the longplay's 14:23.6 s to 14:26 s). |
| `Chr.setSymmetryY`, `Chr.ignoreShape`, `Chr.shadow_clip_scale`, `Chr.setHand`, `Chr.setRotCNSParam` | The retail's own words of a character: the flags of its shape (the symmetry about its middle, the bit 0x10, and the ignored shape, 0x400, of the word at 0x9a0 of the character's own block), the scale its shadow is cut by (0x670 of it), the hand it holds its weapon with (which the retail's own actor writes into the model, ACT_setHand at 0x30b830), and the parameters of the rotation about a CNS — which the retail's own native does nothing with but look its class field up. |
| `Camera.setTranslate`, `setRotate`, `setFov`, `transSPL`, `rotateSPL` | The camera of the scene: where it stands, which way it looks, how much it sees, and the smooth moves it makes along the points the script gives it. |
| `Camera.change`, `start` | The retail's eight-camera studio: `Camera.create(id)` creates a studio camera, `change` makes it the active camera the scene is drawn with, and `start(mode, target)` records its mode and follow target. |
| `Light.setColor`, `Light.setDirection2`, `Stage.setColor` | The light of the scene and the colour the stage tints it by. |
| `Stage.setEffectRender` | Called with 0 by the opening before its realtime scene; it does not hide the scene's effects. |
| `Stage.renderCommand`, `Chr.renderCommand`, `Unit.renderCommand` | The level the map and the characters are shaded with. The number is carried; the engine's materials know no such word. |
| `Effect.disp`, `setTranslate`, `setTransOffset`, `setRotate`, `setScale`, `setClip`, `setForceLoop`, `setMotion`, `noAttach`, `clearEffect` | The effects of the scene: where they stand, which way they face, how big they are and the retail's own flags of them. |
| `Runtime.setDefocus`, `setDefocusQuick`, `setDefocusParam` | The screen's own effects: the depth of field and the washes (`runtime/Defocus.cs`). |
| `Runtime.getFlags`, `setFlags`, `setPartyData`, `setRegister`, `setLocation`, `CaptureEnd` | The game's own state: the flags, the party, the register and the place. |

## The camera of the scene

`Camera.setTranslate` and `Camera.setRotate` write the place of the camera and its three angles — the tilt, the heading and the roll — into it as the script gives them, and the retail turns the camera with them.

The retail's heading counts from +Z towards +X, so that a heading of zero looks towards +Z, and its tilt is positive when the camera looks **up**: the retail's own `TCAMERA_setView` (0x308bf8) turns a point of the world into the angles of the camera, and the tilt it writes is the elevation of that point above the camera. The camera looks along the -Z of its own frame, as Godot's does, so the heading is the same in both, and the tilt is drawn as the retail writes it. The tutorial's scene shows it: the camera looks up into the simulator's dome as the ghosts come in (the longplay's 14:23.4 s) and comes down to them as they fade in (14:25 s), and the port's picture of that moment is the longplay's frame. The field of view the script gives is the vertical one, as Godot's is.

The retail's own code says so: `TCAMERA_setTranslate` writes the place as it is, and `TCAMERA_setView` turns a point of the world into the angles of the camera. The opening's script confirms it: over the 1269 ticks of its realtime scene the camera's sight is within ten degrees of a character's head on 722 of them and within twenty degrees on 1178 of them, where with the heading turned the other way it is never within sixty degrees of one. Read as a horizontal field of view instead, the character would be outside the frame on a tenth of the shots.

The retail's studio holds eight cameras (`0x465e10`, created by `Camera.create(id)` at `0x2fb790`), and `Camera.change` makes one of them the camera the scene is drawn with: `camera_change` (`0x2fb598`) switches to the camera the script names and writes its number into the game state at + 0xc8. `Camera.start(mode, target)` (`0x2fbea0`) sets the camera's mode and, when `mode == 3`, its follow target. The stage keeps each camera's own position, rotation, field of view, splines and mode independently, advances all active splines on the script clock, and draws with the active camera.

A spline the scripts build is an array of (time, x, y, z) records, the same layout a camera's move takes (`Camera.transSPL`, `rotateSPL`, `viewSPL`), and `Spline.setCtrlVertex(points, a, b, c)` hands the whole array over at once. Camera moves and character splines (`Chr.move`, `rotate`, `scale`) run to their last record, whatever tick the call's last number names: SCE010B00's last shot pulls the camera back over 100 frames under a call that names 30, and its soldiers grow from nothing along records that end at frame 90 under a `setCtrlVertex` that names 60, and the longplay shows the camera pulled back and the soldiers whole. The number after the spline in `Chr.move`, `rotate` and `scale` is constant for each (16, 56 and 7 across the disc), so it is not a length.

The tutorial's scene (SCE010B00) is the one the longplay shows at 14:06.8 s to 14:27 s, and the port draws its shots at the same moments: the camera pulls back from the two of them, shows the room's wall, looks down on the whole of the simulator's floor, and then comes down from the dome as the three ghosts materialise in front of them (14:23.4 s to 14:26 s) before it comes close to the two of them again. Its clock is the script's own, thirty ticks a second, and its first tick is the longplay's 14:06.8 s: at its tick 540 the port draws the longplay's 14:24.8 s frame, the right-hand soldier nearly whole and the other still a sliver.

`Stage.setFade(1, frames, r, g, b)` brings the stage in from the colour and `setFade(0, …)` takes it out to it: the disc's only two calls, `setFade(1, 0, black)` at the head of the tutorial battles SCE010B00 and SCE010B01, show the stage at once, and the longplay shows SCE010B00 on the simulator's floor.

`Chr.setParent(holder, bone, …)` hangs a character on a bone of another: the low byte names the bone of the holder's rig (SCE010B00 hangs Shion's weapon box on her bone 0x18 with 0x8018), and the held character stands in that bone's space for as long as the holder moves. Only scenes call it; the field's scripts never do.

## The effects of the scene

The script calls `Stage.setEffectRender(0)` once, before the realtime scene begins, and never again; the retail goes on drawing the scene's effects after it (the longplay shows the fire of effect 1402 at (7.751, 0, 6.093) burning behind Shion and under the fallen barrel throughout the scene), so the call does not hide them and the port draws them.

## The light of the scene

The script's light object carries the number of the light it names in its `id` field, and `Light.setColor` and `Light.setDirection2` set that light. The retail's own class says so: `xeno/Light.setColor(IFFF)` and `setDirection2(IFFF)` write the `id` and then call the native of one argument less.

The number is the retail's own: the light zero is the ambient light and the lights one to three are the three that shine on the scene. The native `Java_xeno_Light_setColor__FFF` (0x2fc980) asks the studio for its light and then, with the number it read, calls `xglLightIntensityAmbient` for the light zero and `xglLightIntensityParallel(light, number - 1, …)` for the others; `Java_xeno_Light_setDirection2__FFF` (0x2fcb78) calls `xglLightDirection(light, number - 1, …)`, which normalises the vector it is given. The ambient light has no direction, and the retail refuses one for it.

The colours are the script's own numbers, and the direction is the way the light shines *from*: a surface whose own normal follows the vector is lit by it, which is the way the engine's `SetDirectionalLight` takes a direction too. The stage's colour (`Stage.setColor`) tints every light of the scene.

## The render level of the scene

The script says how the scene is shaded with a number: `Stage.renderCommand(n)` for the stage, `Chr.renderCommand(n)` for a character and `Unit.renderCommand(n)` for a unit. The retail's word is a set of flags of its model library, and the retail keeps the word where it draws the thing it names.

- `Stage.renderCommand` (`Java_xeno_Stage_renderCommand__I`, 0x305310) writes the number into the game state at + 0xb0. `MapDraw` (0x2467f8) reads that word when it draws the map and hands it to `nmlModelSetRenderLevel` (0x22e970), which ORs it into the library's own word of render flags (0x4af9490). The stage's number is therefore the level the map is drawn with.
- `Chr.renderCommand` (0x300e78) writes the number into the actor it draws, at + 0x9a4, and `ACT_modelDrawSub` (0x3074b8) reads it back when the actor is drawn and hands it to the same call.
- `Unit.renderCommand` (0x3048c8) writes the number into the unit, at + 0x2e4.

The bits of the word are the library's own shading flags:

| Bit | What it does |
|---|---|
| 0x2 | The specular is off (`nmlModelSetSpecularOff`, 0x22f578; `nmlModelCalcSpecularClip` sets it when the highlight is too small to be seen). |
| 0x4 | The packet carries an extra shading program (`nmlPacketAddExecProg`, 0x238ba8). |
| 0x10 | That program is a further one of the library's (`add_exec_prog`, 0x2386c8). |
| 0x200 | The parts of the model that stand behind another are clipped (`nmlModelCalcEntryPartsClip`, 0x2328e0). |

Two more bits belong to a character: 0x80 asks the library for a non-linear camera (`nmlModelAskNonLinearCamera`, 0x22f1f0), and 0x100 is set while the actor stands nearer the camera than the threshold the actor keeps at + 0x9d0.

The opening's script asks for the level 4 for the stage, and 534, 0 and 22 for its characters. 534 is 0x216 and 22 is 0x16: both ask for the specular to be off and for the shading programs to be added, and the level is only ever added to the library's word, so a level of 0 changes nothing. The port carries the numbers the script asks for — the level of the stage and the level of each character — and does not act on them: the engine's materials know no such word, so the picture is lit as the engine's own materials light it.

## The characters of the scene

**The cast the runtime makes.** Many scenes never create their characters: SCE01003B1's `allen`, `shion`, `kosmos`, `op_a` and `target_b1` are fields the script only reads. The retail makes them itself. Once the scene is constructed, and before its `init`, `SCENE_instance` (0x25a210) goes through the scene class's own instance fields. Each field whose class is a `xeno/Chr` or `xeno/Unit` declaring `init()V` gets a new object of that class, constructed with the scene (its `(Lscene;)V` constructor), its `init()` run (which calls `Chr.init` with the character's number) and the field set to it. A place's script gets the same from `STAGE_instance` (0x25ae30), for `xeno/Chr` fields only and with `init()` alone. A place's `Player.init()` calls `Chr.setPlayer`, which makes that character the player. The translator emits this step after the scene's constructor (`SceneTranslation.Cast`).

A character is drawn through its skeleton: the joints its motion moves, and the vertices of its model bound to them. The bones of the rig are the links of the skeleton's chains, and the model's own bone numbers are the bones' numbers. A joint may take its place or its turn from another joint, which the motion reaches before it, and the rig follows that link.

The check in `tests/RigContracts.cs` holds the rig to that: at the ninetieth frame of the opening's motion the joints of the posed character stand where an independent composition of the disc's own files puts them.

### The parts of a character

The retail draws a character's model in the groups of the retail's own model file, and a script shows or hides a group of its own: `Chr.setVisible(group, visible)` names the group and whether it is shown. The retail keeps the groups in a mask of thirty-two bits for each thirty-two groups of the model (`MDL_setVisible` at 0x317f68 sets the bit of the group in the mask of its own thirty-two), and the groups of a character are the groups of its 'lex' file: the front hair of a character is a group, and so is the ornament that stands in its place.

The opening's script uses it for exactly that. It swaps Shion's front hair (group 16) for the ornament beside it (group 18) and back, and at the end it hides the groups 0 to 19 of her body one after another, so that only her hair is left standing (`SCE01001$allCHARA.act6_shionM`, which loops while the group is under 20).

The game's installation therefore keeps a character's groups apart when it converts the model, and names the group of each surface in the installed model; a map is drawn as one model of merged pictures, as the retail draws it, for a mesh holds far fewer surfaces than a map has groups (the opening's map has 329 groups and a mesh holds 256). The stage hides a group through the engine's own contract (`IFieldPresentation.SetActorSurfaceVisible`).

A mesh holds two hundred and fifty-six surfaces, and a model that needs more is drawn in fewer: the windows of a group are packed side by side into one picture, and the group is drawn in one surface, so every group of the model can still be shown or hidden on its own. Two actors are that way — the boss of the KOSMOS fight and one of the robo enemies — and one map is: the map has a picture more than a mesh holds surfaces, and two of its pictures are packed into one. The packing is the installation's own work, and the engine refuses a model that does not fit rather than drawing it short.

## The engine the scene is drawn with

The scene's script is the game's own; the scene it is drawn in is the engine's. The game holds the engine's *contract* for that scene (`Wol.Engine.World.IFieldPresentation`), not the engine's own type, so the scene can be drawn by another engine that answers the same contract. The contract is what a game needs of a realtime scene: the models it loads, the actors it places, the camera it moves, the light and the fog it sets, the windows of dialogue it opens, and the material a picture is drawn with.

The engine's own type is named in one place: the game's composition root (`scenes/title/TitleSequence.cs`) hands the scenes the factory that makes them. `runtime/Presentation.cs` is that factory's type. Nothing else in the game names the engine's scene.

## The game's flags and the party

The retail keeps the flags and the party in its save data, so a game that is saved and loaded keeps both. Saga keeps them in one state (`runtime/GameState.cs`), which the field and the title share.

**The flags.** `Runtime.getFlags(number, width)` and `Runtime.setFlags(number, width, value)` name a flag by the *bit* it has, not by a field: the number is the bit, and the width says how many bits the flag holds (the scripts always ask for one). The retail's `xglFlagsGet` and `xglFlagsSet` (0x222a50 and 0x222878) read and write those bits in the field at 0x491824, 1015 bytes of it; the scripts name bits 1 to 8117.

**The registers.** `Runtime.setRegister(number, value)` writes one of thirty-two registers and `Runtime.getRegister(number)` reads it back. The retail masks the number to five bits and keeps the registers in a block of its own (0x99fd450). No script on the disc reads one back and no code of the engine reads them, so what the scripts write — 3,488 times over the disc's 567 scripts — has no effect on the game.

**The party.** `Runtime.getPartyData(number)` and `Runtime.setPartyData(number, value)` name a field of the party by a number that packs the width of the field (the top byte), the part of the party (the second byte) and the field's place in that part (the low halfword). The retail's `getPartyDataOfs` (0x2f7be0) adds the part's start to the place:

| Part | Start | What it holds |
|---|---|---|
| 0 | +0x00 | the party's own data |
| 1 | +0x30 | the three members that fight with the player |
| 2 | +0x3c | the table the game keeps for the party |
| 3 | +0x140 | the second table the game keeps |

The width says how many bytes the field holds: 0 a byte, 1 a halfword, 2 a word, 3 a doubleword (the retail reads a word there).

The party's own data holds the leader at +0x2c (a halfword, which `Runtime.getLeader` reads), the four words at +0x24 (the characters the party has locked), +0x26 (the characters that have left the party), +0x28 (the player's friends) and +0x2a (the characters whose weapon the party has taken), and the table of the characters the party knows in its first sixteen bytes, one bit each (`PartyCharNumGet` counts them).

The three members are records of four bytes at +0x30, each a halfword with the character and a byte with the place it stands in (`PartyAttackerSet`, `PartyAttackPosGet`).

The scripts name ten of these fields: the leader (0x0100002c), the members' characters (0x01010000, 0x01010004, 0x01010008), three fields beside the members (0x010002, 0x010006, 0x01000a), one more (0x0100000c) and three bytes of the character's table (1, 2, 3). The scripts set each member's character and then the field beside it, with values of 1, 2 and 3 in most places and other numbers in a few; what those fields hold is not yet known.

**The leader and the player.** The leader is the character the player is drawn with. The retail's `Chr.setPlayer` (0x2fcd48) reads the leader from the party and creates the player's actor with its model, and `Runtime.setPartyData` reloads the player's resources whenever the leader changes (0x2f7d60). The leader is numbered as the models are: one is Shion, two KOS-MOS, three Chaos, four Momo, five Jr and six Ziggy; the retail's `RES_GetLeaderSeName` (0x24b828) names the leader by the same numbers. The stage scripts set the leader as the game goes on (Ziggy leads from place 701 on), so the field draws the player with the character that leads the party.

## The message window of the scene

The script shows its text in a window: `Window.create(id)` makes one, `Window.print(text)` writes in it and `Window.clear()` empties it. The retail's window is a structure of its own (`TWIN_create2`, 0x25dc68) with a queue of messages at +0xac and a tree of drawing parts at +0xd0; the scene's window and the field's window are the same tree, drawn by two functions.

The two differ in their size and in their look:

| | The scene's window | The field's window |
|---|---|---|
| Size | 480 × 86 | 460 × 80 |
| Lines | 3 | 3 |
| Line spacing | 26 | 24 |
| The colour of the letters | white (0xffffff) | white (0xffffff) |
| The colour behind | 0xff00fff1 | 0xff00fff0 |

`WIN_initScene` (0x25db00) and `WIN_initCF` (0x25dad0) set those numbers, and the script's own `Window.setSize` and `Window.setLocation` change them: the size is the number of lines and the number of columns (0x2f8948), and the place is a pair of numbers the window keeps as floats at +0x20 and +0x24 (0x2f8978). The window is drawn sixteen pixels right of and below the place the script gives it, and its text four pixels lower still: the text part is 480 wide and 86 high, of three lines 26 apart (`TWIN_drawScene2`, 0x25eb4c).

The field's windows are placed in the retail's own screen of 640 by 448. A window the script gives no place stands at 36, 350 and reaches to 36 short of the right edge and eight lines short of the foot: the longplay's tutorial windows in place 210, which `ST0210` never places, span 36 to 616 across and 350 to 432 down.

The window is translucent slate and unedged: over the tutorial room's white floor the longplay's window reads (72, 90, 118). The screen blends in linear light, where a translucent box over white comes out much lighter than the PS2's blend, so the field gives the box a nearly opaque fill of (39, 68, 105) that lands on the same colour.

The field's following camera watches a point 1.4 units above the player's feet and lifts its eye by the same amount, so the script's pitch (28 degrees in the tutorial room) holds about that point. No script names that height: the third number of all 2,018 `setCFAnglePers` calls is zero. It is measured from where the party's feet and heads stand in the longplay's tutorial room.

`Runtime.setDefocusQuick` gives the scene its depth of field. Preset 1 draws the picture again, offset by a pixel or more at half strength, as a sprite at a value of the 24-bit depth buffer under the depth test that passes where the scene lies farther (the retail's own test is GREATER, nearer being larger), so what lies beyond softens. Preset 2 marks what lies farther than its value and draws three offset copies over the rest, so what lies nearer softens: the rubble in the foreground of the opening's shot at 710 s is blurred in the longplay and the street behind it is sharp. A value stands for a distance under the retail's projection, the near clip at 0xffffff and the far clip at zero, with the retail's default clip range of 0.01 to 99000 until a script sets another; the opening's 116880 is 1.44 units and its 16264 is 10.3. A copy's window shift is the blur's size; a window number no shift reaches is a colour an earlier preset left in the slot.

The text is drawn through the game's own font. `xglFontLoad` (0x21b5b0) reads `data\font0.tex` for the font zero and `data\font1.tex` for the font one, and the game loads font one at boot (`xglFontInitial`, 0x21b620): the two files are the same size and the same layout, and only the font one is loaded by the game itself. Its 256 proportional glyphs live in layer 3 (the second image transfer's high two bits, rows 28–29 and 27 down to 22), mapped from ASCII 0x20–0x7f through `0x21ad60` (table at `0x490890` in `SLUS_204.69`) and `0x21ab78` (with `0x490a70` for row `0xa3`). Their left and right bounds are the 512-byte table at offset `0x78040` of `font1.tex`, which `xglFontGetProportionalSize` (0x21ac78) reads and `0x21b4ec` advances by `right - left + 1` pixels (with space width 4 from `xglFontInitial`, advancing 5 pixels).

The letters carry a style. The scene's window draws its text with `0d 03 0e 02 02 18 18 18 0f 00 00 80` — an outline two pixels wide in the colour 0x181818 — and the field's window with `0d 02 0e 02 03 18 18 18 0f 00 00 80`, a shadow three pixels wide.

The script's text is not the text that is drawn. `MSG_convert` (0x25c8f0) turns it into the game's own font bytes: a tag in slashes — `/[wait(...)]`, `/[color(r,g,b)]`, `/[font(...)]` and the rest — is read and turned into control codes, a two-byte character is kept as it is, and the rest is copied. The converted text is put in the window's queue (`MSG_queuePush`, 0x25be40) and taken out a line at a time (`MSG_queuePop`, 0x25b688), which is where the letters are measured: at each space (`0x25b898`), the next word is measured with `xglFontGetProportionalSize` (`0x21b328`), and a line that would reach or pass the window's width is broken there.

The installer exports the 256 proportional glyphs (`system_font.png`) and their retail metrics (`system_font.json`) from `font1.tex` and `SLUS_204.69`. `runtime/SceneWindow.cs` parses `/[...]` tags (applying `/[color(...)]` and stripping control tags), wraps lines to 480 pixels with the retail proportional widths, and draws the scene's message window at `(WindowX + 16, WindowY + 20)` on the 512 × 448 screen with white letters and a two-pixel `0x181818` outline.

The opening's script names no place for its window, so the window stands where the retail's own does: at the top of the screen, sixteen pixels from the left and sixteen from the top, its text four pixels below that.

Not presented yet:
- the frame of the window: the retail's tree has a frame part, but the scene's window does not draw it, and the code that draws the scene's own border was not found.

## The opening's scripts

| Scene | Script | Flows | Result headless |
|---|---|---|---|
| Event 1000 | `SCE010OP` (`SCEDummy`) | 1 | Its cleanup jumps to event 1010 at tick 0. |
| Event 1010 | `SCE01001` | 5: the scene, `msg_clear_thread`, `lightSPL_main`, `Timechk_main`, `Timerchk_srv_main` | Movie `1001_1`, then the realtime scene: voice stream 1191000, 46 window messages; after 5380 ticks its cleanup jumps to field scene 210, entrance 1. |

`SCE01001`'s main path:
- `play` turns off the effect renderer, starts its timing thread and sets up the first camera cut, then loads four face sets.
- It runs `playSCENE2` to `playSCENE5`. `playSCENE2` plays the movie, then starts the voice stream (`Sound.streamPlay(1191000, 48000)`), then the characters' motions.
- Its 43 other natives are the characters, cameras, lights, depth of field and effects that the realtime scene renders. They are bound now: the stage that presents the scene carries out the characters, the camera, the light and the effects, the screen's own effects carry out the depth of field, and the game's own state carries out the flags and the register.

## Voice streams

A voice stream *id* is `sound\vda\s(id − 1000000).vds`: headerless stereo PS ADPCM in 0x400-byte channel blocks, each channel's last frame flagged as its end. Stream 1191000 (`s191000.vds`) lasts 179.2 s at the 48 kHz the script gives, and has sound throughout. `SCE01001`'s realtime part is 5380 ticks. At 30 ticks a second that is 179.3 s, so the stream spans the realtime scene; at 60 it would be 89.7 s. This sets the script clock at 30 ticks a second, one per two vertical blanks like the title.

Not yet known:
- Whether `start` runs as well as `play`. `SCE01001`'s `start` repeats the start of `play`, which suggests only one of them runs.
