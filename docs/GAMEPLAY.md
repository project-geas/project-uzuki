<!-- SPDX-License-Identifier: AGPL-3.0-only -->
# Gameplay Systems Reference

This document summarizes the live gameplay systems implemented in `gameplay/runtime/` and presented through `runtime/FieldMap.cs`, `runtime/SceneStage.cs`, and `scenes/title/TitleSequence.cs`.

---

## 1. Cutscene Staging (`SceneStage`)

- **Coverage**: All 181 retail cutscenes (`SCE*`), verified with 0 unbound natives.
- **Models & Skeletal Rigs**: Converted to `PortableModel` via `RetailModel.ToPortableModel` (preserving PS2 GS overbright `0..255/128` float vertex colours in `PortableSurface.FloatColours`) and loaded through `IPortableFieldPresentation.LoadField` / `LoadModels`. Character and face skeletons run in Godot-free `RetailRigState` and push per-frame `PortableBonePose` spans via `BindActorRig` / `SetActorRigPose`.
- **Gaze & Face Tracking**: `Gaze` drives head yaw/pitch clamping (`±85°` side, `70%` reach) and eye convergence toward camera, world point, character, or unit targets in `System.Numerics` coordinates.
- **Particle Effects**: `EffectDefinition` and `EffectSimulation` step retail scheduler slots, keyframed tracks, gravity, and worn picture sequences, submitting world-space `PortableBillboard` lists to `IPortableFieldPresentation.SetEffectBillboards`.
- **Screen Effects & Subtitles**: `DefocusState` drives the retail 16-slot look-canvas defocus/wash; screen fades use `IScreenOverlay.SetFade`; proportional bitmap subtitles use `MessageLayout.Present(IScreenOverlay, ...)`.
- **Pause & Skip**: `Start` pauses realtime cutscenes and voice streams (`IAudioHost.SetPaused`); `Triangle` while paused fast-forwards the script so all story flags and party updates apply cleanly before transitioning.

---

## 2. Field Exploration (`FieldMap`)

- **Coverage**: All 387 field places (`FieldContracts` verifies all 387 stage scripts placing 2,805 actors with 0 unpresented natives).
- **Walkmesh & Movement**: Multi-layer `PortableWalkLayer` walkmeshes loaded through `IPortableFieldPresentation.LoadField` and `AttachPlayer`.
- **Player Character**: The player is a character of its own (`FieldMapState.PlayerCharacter`), as the retail's `Chr.setPlayer` creates it, so the scripts' calls on the player reach it. That includes the retail's own flags of the character: the edge fall (`Chr.setEdgeFall`) in five places and the elevator mode (`Chr.setElevatorMode`) in thirty-six.
- **The Character's Own Words**: The retail keeps a character's own words in its own block, and the game carries them: the filter the character is drawn with and the filter's four numbers (`Chr.setFilter`, `Chr.setFilterParam`; the filter clears the character's bit 0x800 of its own word of flags), the two numbers its hair is stopped with (`Chr.hairStop`), and the offset its place in the drawing order is moved by (`Chr.setSortOffset`, `Unit.setSortOffset`, which cuts the number it is given to a whole number first, so the 1e10 the scripts give keeps 1410065408). The place 1802 stops the hair of one of its own characters, and the places 1712 and 1713 move one of theirs in the drawing order. The engine draws the field with a depth buffer, so the order it keeps makes no picture of its own, and the field's characters are drawn whole, their hair with the model and their filter with them. A character of a *scene* is drawn by the transparency its filter carries, for the retail's model draws each of its materials by that number (`nmlPacketAddBlockMaterial` multiplies the material's own alpha by it): the ghosts of the tutorial cutscene (SCE010B00's two soldiers and the kani) are given a transparency that grows by 0.01 a pass, so they fade in as the longplay shows: they materialise one after another, the soldiers first and the kani last, each of them a thin sliver that widens as it fades in (the longplay's 14:23.6 s to 14:26 s), and the scene's contracts check that each of them is given the retail's filter, grows its transparency by 0.01 a pass and is drawn by it.
- **Cameras & Splines**: Map camera presets, camera limit bounds, and 64-point scripted camera/actor splines.
- **Interactions**:
  - `Chr.talkto` / `Chr.touchto` NPC and trigger handlers.
  - `FieldWindow` (multi-page dialogue with speaker labels and wait-key markers) and `FieldMenu` (cursor choice boxes) rendered through `IPortableFieldPresentation.SetDialogueBox`. The message window is the retail's: its box is mixed with the scene under it, so the colour it shows is the fill (23, 43, 73) and the lighter lines (37, 56, 90) four fifths opaque over whatever lies behind — (63, 81, 106) and (74, 91, 119) over the tutorial room's white floor, (43, 55, 76) over the Elsa's cabin (the longplay, 815 s and 22800 s).
  - Breakable crates (`parts == 2`) and traps (`parts == 3`) broken by vaporizer shots or cranes, firing retail object-broken events.
  - Elevators, floor-group transitions, and door jumps (`FieldJump`) to other field places or event cutscenes.
- **Field Enemies & Radar**: Field enemies chase the player when in range and trigger `PendingBattle` encounters on contact. The live minimap radar renders enemy, NPC, breakable, and player blips through `IScreenOverlay.SetCircles`.
- **Field Effects**: The retail's particle effects (`EffectSimulation`, a port of `sefExecScheduler`) are stepped thirty times a second, and a script's `progressEffect(n)` runs the scheduler the `n` frames it names, so the lights a place shows stand whole at once: place 230's balcony shows eight of them and asks for 150 frames.

---

## 3. Combat & RPG Progression (`BattleRules`, `BattleSession`, `GameState`)

- **Encounters**: Covers both field enemy encounters and all 16 forced story boss battles (`9001..9026`), driven by Godot-free `BattleSession` over `IUIOverlay`.
- **Battle Window**: The battle's message window is the retail's `WindowDX` box, mixed with the scene under it: its fill (6, 33, 72) and its lighter lines (28, 55, 93) two thirds opaque over whatever lies behind, so the longplay's window reads (44, 64, 95) over the simulation room's wall (900 s) and (10, 28, 54) over the hangar's dark wall (1680 s).
- **Acting Member's Marker**: The retail's `menuActCurPut` marker stands over the acting member's head, 1.3 m above it, while the member's commands are up (the longplay's 884.5 s); the battle's message window is drawn over it while it shows its text, so the marker reads dimmed under the box (the longplay's 900 s frame).
- **Turn-Based Mechanics**:
  - **Event Slot**: Cycles retail bonuses (`Critical`, `Boost`, `Skill`, `PointsX2`).
  - **Boost**: Spend boost gauge to insert extra immediate turns.
  - **Tech Attacks, Ether Spells & Items**: Physical attacks, Techs, Ether spells (`Medica`, `Spell Ray`, etc.), battle items, and multi-enemy targeting.
  - **AGWS Boarding**: Board/exit AGWS frames during combat with distinct HP/damage scaling.
  - **Status Effects**: Applied and ticked per turn.
- **Party & Persistence (`GameState`)**:
  - Persistent party HP/EP, EXP & Level-Up growth, spendable `T.Pts` / `E.Pts` / `S.Pts`, equipment upgrades, and gold.
  - Interactive shops (`PendingShop`) and U.M.N. EVS return.
  - **Save / Load**: 3 save slots (Slots 1–3) persisted under `user://xenosaga/saves/`, automatically resumed by **Continue** on the title screen, plus ending Clear Data save.

---

## 4. Minigames

All 4 UI-driven minigames run in Godot-free `Saga.Gameplay` sessions over `IUIOverlay`, plus the live field Driller crane:

| Minigame | Portable Modules | Highlights |
| --- | --- | --- |
| **Durandal Casino Poker** | `PokerRules.cs`, `PokerSession.cs` | 52-card deck + Wild Joker, all 10 hand ranks, Hold/Draw, High/Low Double-Up, gold wager/payout. |
| **Xenocard** | `XenocardRules.cs`, `XenocardSession.cs` | 3-lane Battle/Event/Situation card duel against CPU opponent with victory rewards. |
| **AGWS Battling Arena** | `AgwsArenaRules.cs`, `AgwsArenaSession.cs` | 3-tier mech combat ladder with progressive rewards. |
| **Casino Slots** | `SlotsRules.cs`, `SlotsSession.cs` | 3-reel payout table and spin state machine. |
| **Woglinde Driller Game** | `FieldMap.cs` (`Place 140` / `160`) | Live crane controller (`DrillActor`) smashing breakable crates with move counter. |
