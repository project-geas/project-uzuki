# The opening

## How New Game reaches it

- `Title` (boot overlay 0xa00e18) returns the next routine for the boot thread. New Game (the first item) runs `TitleGameInit`, which clears the game state at 0x33f8680 and initialises flags and the party and loads the font. The title then writes the scene number 0x100003e8 into the state at + 0x18 and clears the state at + 0xe, and returns 0x01245c58: overlay 1, `Game` (0x245c58).
- `Game` prepares rendering, the map, scripts and actors, then jumps to the scene number with `Runtime.jump_sub` (`Java_xeno_util_Runtime_jump_sub`, 0x2f7530). A new game has the state at + 0xe clear, so the branch over the saved game's path is taken — and the PS2 runs the delay slot of a likely branch only when the branch is taken, so the scene number is read in that delay slot.
- A scene number *N* names a resource list. `RES_getScenePath` (0x24a3c0) writes "ev" for a number above 0xffff and "cf" for one at or below it, then the number's low sixteen bits as four digits and ".txt", under the rotating path table's `data\scene\`. A cutscene is named with a number above 0xffff — `Runtime.jumpEvent(n)` jumps to 0x10000000 + *n* — and a place of the field with its own number.
- The hand-over is traced, and scene 0 is not part of it. The title writes scene 0 for the fourth item (0xa01750, the row the US disc leaves blank for the hard disk), and the disc holds no `cf0000.txt`. New Game goes straight to event scene 1000, whose list is `ev1000.txt`.

## Event scene 1000

`scene\ev1000.txt` (archive set 2) plays two MPEG-2 movies, then runs the script `SCE010OP`, whose cleanup jumps to event 1010:

| Movie | Size | Picture | Sound |
|---|---|---|---|
| `movie\mpeg2\prologue.pss` | 103 MiB | 512×448, 29.97 per second, 270.9 s | PS ADPCM, 48 kHz stereo, 270.0 s |
| `movie\mpeg2\10OP.pss` | 105 MiB | 512×448, 29.97 per second, 274.9 s | PS ADPCM, 48 kHz stereo, 274.9 s |

A PSS is an MPEG-2 program stream whose sound is in private stream 1 (`SShd`/`SSbd`, PS ADPCM interleaved per channel), which general decoders do not see. The installer verifies each `.pss` movie with the engine's `PS2Movie` (checking the 512 × 448 picture, 29.97 frame rate and sound track) and installs the verified `.pss` directly (`movie_prologue`, `movie_opening`, `movie_1001_1`); the runtime decodes its MPEG-2 video and PS ADPCM sound directly through `IMovie`.

## Playing a movie (`GameMpeg2Play`, 0x2507c8)

- Start pauses (system sound 4) and draws the pause overlay (`0x246398`): a half-black dim quad (`0x3626b0`, GS alpha `0x40`) and three centred lines from `SLUS_204.69` in the game's font with a two-pixel `0x181818` outline — `PAUSE` at `y = 200` (`0x362720`), the green Triangle skip prompt at `y = 256` (`0x362730`, EUC `0xa2a4`), and the Start resume prompt at `y = 288` (`0x362760`). While paused, input waits 32 frames; then Triangle skips the movie (the script is signalled, `movie_skip`) and Start resumes (sound 4).
- A disc read error shows a message; Circle retries and Triangle skips.
- `GameMpeg2Play` checks for a `.cap` caption file beside each `.pss` movie (`caption_convert`, `caption_nextline`), but the US disc (SLUS-20469) carries no `.cap` files.

## Presentation

New Game plays the prologue, then the opening, with the retail pause overlay and skip above; skipping a paused movie starts the next one playing. The scene scripts follow (below) and transition into field place 210 (`MC_VOK21`).

The scene's subtitles are set in the system font a quarter wider than the font holds its letters, a column apart, each inked twice a column over: the longplay's lines stand 1.4 times as wide as the font's own widths at the same height, with the heavier stroke.

## The scripts after the movies

The installer translates `SCE010OP` and event 1010's `SCE01001` into flows (see [SCRIPTS.md](SCRIPTS.md)). It verifies and installs `movie\mpeg2\1001_1.pss` (49.8 s) directly for `PS2Movie` playback and converts its voice stream (`sound\vda\s191000.vds`, 179.2 s, to Vorbis).

New Game runs the scripts after the opening movies on the 30-a-second script clock:
- `SCE010OP` hands over to event 1010 at once.
- `SCE01001` plays `1001_1`, with the same pause and skip as the opening movies.
- Its realtime part then plays the voice stream and shows the message window's English text in the retail proportional font (white letters with a two-pixel `0x181818` outline, 480 × 86 at (16, 20), three lines 26 pixels apart).
- After its 5380 ticks the script jumps to field place 210, entering playable field gameplay.

The realtime part is drawn in the place the script names (`MC_VOK23`), with the characters it places, the camera it moves and the light it sets. The camera's angles are the retail's own — its heading counts from +Z towards +X, and its tilt is positive when it looks up (see [SCRIPTS.md](SCRIPTS.md)) — and the characters are drawn through their skeletons, posed by the motions the script plays.

The characters' models are drawn in the retail's own groups, and the script shows and hides the groups it names. It swaps Shion's front hair for the ornament beside it and back, and at the end it hides the groups of her body one after another, so that only her hair is left standing.

## The opening scene in the longplay

The longplay holds the retail's own copy of the scene after the opening movies: its realtime part runs from 10:26.0 to 13:25.3, and the tutorial battle that follows it begins at 13:28. The script's clock is 30 ticks a second, so tick 0 of the realtime part is 10:26.0 of the longplay and tick 5380 is 13:25.3. The dialogue fixes the two ends of it: the first line, "Morning, KOS-MOS. / How do you feel?", stands at tick 59 (10:28.0) and the last, "Affirmative.", at tick 5254 (13:13.5).

| Tick | Longplay | The retail's shot |
|---|---|---|
| 59 | 10:28.0 | the close-up: KOS-MOS's helmet in front, Shion's face behind it — "Morning, KOS-MOS. / How do you feel?" |
| 299 | 10:36.0 | KOS-MOS's back in the foreground, Shion facing the camera, the fire behind her — "Well, how about / introducing yourself?" |
| 1139 | 11:04.0 | the wide shot of the yard, the burnt car between the two — "All right, that's good enough." |
| 1269 | 11:08.3 | Shion's back — "All I have for you today are the usual startup tests..." |
| 1664 | 11:21.5 | Shion's face, close — "Do you feel sad...or anything?" |
| 2709 | 11:56.3 | KOS-MOS facing the camera, Shion's back at the right — "I guess you're right." |
| 3229 | 12:13.6 | Shion close, three-quarters — "Of course, I'm happy that you're / awake...But the fact that" |
| 4554 | 12:41.8 | the two of them by the fence — "All right, KOS-MOS, / shall we get started?" |
| 5254 | 13:13.5 | KOS-MOS's face, close — "Affirmative." |
| 5380 | 13:25.3 | the scene ends, and the script jumps to field place 210 |

The port's clock is the script's own: its 46 messages stand at the ticks the retail's dialogue stands at, and the camera and the characters follow the script's numbers. The camera's first move is the retail's own spline — the place (-1.16, 1.4, 13.2) at its tick 1, (-1.15, 1.4, 13.14) at its tick 600, and the turn from -40.81 to -18.6 degrees — and the acts of the characters follow it: act 5 at tick 0, act 6 at 295, act 7 at 1270, act 8 at 1510, act 9 at 1645, act 10 at 1755, act 11 at 2645, act 12 at 3165, act 13 at 3225, act 14 at 3470, act 15 at 3855, act 16 at 3930, act 17 at 4020, act 18 at 4255, act 19 at 4810, act 20 at 5025 and act 21 at 5235.

The port's picture is the retail's picture at 10:28 and at 11:21, and at 10:36, 11:04, 11:56 and 12:13 it is the same shot with the characters' own poses different: the arm of Shion at 10:36, and the way she stands at 11:04, 11:56 and 12:13. She turns while she plays a motion — the retail's Shion faces the camera at 11:04, has her back to it at 11:08 and stands in profile at 11:10, while the rotation her act gives her is fixed at -170 degrees for the whole of act 6 — and the port draws a character at the rotation its act gives it, without the turn the motion carries.

The scene check photographs the scene at the ticks it is given, so that a whole scene can be compared with the longplay in one run:

```sh
gamescope --backend headless -w 1280 -h 960 -W 1280 -H 960 -- godot-dotnet --fixed-fps 60 --display-driver x11 --audio-driver Dummy --path . res://tests/scene_render.tscn -- --install-root=/path/to/install --scene=SCE01001 --ticks=5380 --out=/path/to/open.png --shots=59,299,1139
```

## The effects of the scene

The scene's effects are the retail's own SEF library: the `simajiri\esd\*.esd` files, named by the `simajiri\seffect.esp` table (sixteen bytes a name, the number a script names an effect with). The installer reads the table, and for every effect the scripts name (232 numbers over 567 scripts) translates the file: the slots it starts, the lines they make, the tracks that drive them and the pictures the particles wear, into `effect\NAME.json` and `effect\NAME\*.png`. The number-to-name table is installed as `effect_names.json`.

The runtime turns that into particles: the scheduler runs the slots, the lines make their particles when the counter of the retail reaches the number of frames between two emissions, and each particle wears the picture its line gives it until the picture's time is spent. A particle's values are read with its age, the tracks are mixed in a straight line, and the gravity and the speed are the retail's own (gravity 0.001, the speed in hundredths of a unit a frame). The frames and the values of a key are read as the retail reads them, as signed sixteen-bit words, so a value of 65508 is minus twenty-eight.

A picture is drawn through the engine's own picture pipeline: a sprite of the picture's size, with the material the scene holds for the picture and the blend of the line. The blend is named by the first word of the track of the alpha, and the retail looks it up in its own table of the ways of blending a picture into the frame (`alphaTbl`, 0x4CBE78, four entries of eight bytes; the particle's own byte at +0x162 is the index). The game names three of them — 0, 1 and 2 — and the installer translates them into the engine's own words, "mix", "add" and "subtract". The order is the engine's own, and the pictures of the game agree with it: the 923 lines that name the second draw the glows, the sparks and the fires, which are added to the frame; the 38 lines that name the third draw the dark dust, which is taken from it; and the 26 that name the first draw plain pictures, among them the red flash, which is not a glow. The GS's own register behind the table could not be read, so the order of the three is an interpretation, though a well supported one.

The size of a picture is its own size: the retail counts the pictures of an effect in hundredths of a unit of the place, a hundredth for every pixel of the picture, so a puff of sixty-four pixels is 0.64 units across, and the scale of the line (the track of the initial vector, in sixty-fourths) scales it on each axis. The track of the size says where the picture is put rather than how big it is: the retail multiplies it by 0.01 and keeps it in the particle at +0x240, which is the middle of the picture when the picture is drawn (the corners of the sprite are that middle plus and minus the picture's own size), and its values are one axis at a time — (0, −28, 0) for the effect of the dust, (0, 62, 0) for the effect of the spark — which a size could not be. The lines that have no track of it (923 of the 987 the installer holds) draw their picture where the particle is.

The effect stands where the retail puts it: the retail makes the effect's own peer with the place the script's object holds (`getPeer_Effect`, 0x2f9978 — the position and the turn about the way up), and the effect moves only when the script says so (`setTranslate`, `setRotate`, `setScale`; `setTransOffset` adds to the place). The opening's script makes seven effects and never translates them, so they stand where it wrote them: 1515 at (10.443, 0, -4.684), 1402 at (7.751, 0, 6.093), 1518 at (-13.145, 0, -14.699), 1402 at (-7.005, 0, -5.338) and the three 1571 at (-5.5, 8.2, -17.5), (0.5, 8.2, -17.5) and (9, 7, -16.4).

Not settled yet: the GS's own register behind the table of the blends, and whether the pictures of an effect are drawn in the screen's own space or in the place's — the retail draws them as sprites of the GS, and the port draws them in the place of the scene, at the size the hundredths of a place unit give them.

The script calls `Stage.setEffectRender(0)` before the realtime scene begins, and the retail still draws the scene's seven effects: the longplay shows the fire of effect 1402 burning behind Shion and under the fallen barrel, so the port draws them.

A particle whose line's direction names a mode from 5 up (the opening's fire `eve003` uses `0x800` on all three of its lines) is aimed at its target (`sefGetSpeed`): the line's direction, bent toward z by the line's value track in 512ths (`MMathSpecialVectorSub`), is turned so that z points from the particle to its target (`sefGetVecMatrix`, `sefGetDirMatrix`, `sefGetDirVector`). `eve003` aims at a point 5 m straight above the fire, so its flames climb from where effect 1402 stands, spread by their keyed direction (1,1,1), as the longplay shows above the rubble in front of the burning doorway.

## The map of the scene

`MC_VOK23` draws its faces from both sides: the opening's camera looks at buildings whose walls it sees from within, and the longplay shows those walls, not the sky behind them. The characters are drawn from the front only.

The map's sky (the groups whose pictures are named `sky*`) is a unit of its own. The script's `MAPUnit` holds it, and `allMAP.act7_sky` turns it by −60 degrees about the way up while the ground stays where it lies; the port draws the sky in an actor of its own and gives that actor to the `MAPUnit`.

Not presented yet:
- the message window's retail frame (its font, proportional widths, tags and layout are presented; see [SCRIPTS.md](SCRIPTS.md));
- the retail's render level, the word of shading flags the script sets (see [SCRIPTS.md](SCRIPTS.md)).
