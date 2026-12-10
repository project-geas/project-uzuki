// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Engine.Audio;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga.Sound;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks that the game's own sound driver plays a place's music as the retail plays it: the sequence the place's
/// file names, played with the sound sets the place loads, looping as the driver loops it and fading out as the
/// driver fades it. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class MusicContracts : Node
{
    public override void _Ready()
    {
        string disc = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
        try
        {
            if (disc.Length == 0) throw new InvalidOperationException("pass --disc=");
            using var image = RetailDisc.Open(disc);
            var archive = new RetailArchive(image, 0);
            var place = RetailScene.Parse(RetailScene.IdOf("scene/cf0520.txt"), archive.Read("scene/cf0520.txt"));
            if (place.Music.Count != 1 || place.Music[0].Name != "ENV_ELS02" || !place.Music[0].Plays)
                throw new InvalidOperationException("The place does not name the music the retail's file names.");
            if (place.SoundSets.Count != 2 || place.SoundSets[0] != "SO_VOK05" || place.SoundSets[1] != "ENV_ELS01")
                throw new InvalidOperationException("The place does not load the sound sets the retail's file names.");

            byte[] sequence = archive.Read(PlaceMusic.Sequences + place.Music[0].Name + ".SMD");
            // The music names the sample bank it plays from by the id that bank carries, so one of the place's sets
            // is the one the driver will play the music from.
            int bank = BitConverter.ToUInt16(sequence, 28);
            string plays = "";
            foreach (string set in place.SoundSets)
                if (BitConverter.ToUInt16(archive.Read(PlaceMusic.Banks + set + ".SWD"), 18) == bank) plays = set;
            if (plays.Length == 0) throw new InvalidOperationException("The music names no sample bank of the place's.");

            // The driver finds the bank by its id, so the order the sets are given in does not matter.
            var orders = new List<IReadOnlyList<string>> { place.SoundSets, new[] { place.SoundSets[1], place.SoundSets[0] } };
            foreach (IReadOnlyList<string> order in orders)
            {
                using var sound = new RetailSound(new GodotPs2IopAudioSandbox(), image.ReadFile("IOP/LIBSD.IRX"), image.ReadFile("IOP/SSD.IRX"));
                foreach (string set in order) sound.AddBank(archive.Read(PlaceMusic.Banks + set + ".SWD"));
                int handle = sound.AddSequence(sequence);
                sound.StartSequence(handle, 127);

                double first = Level(sound.Render(RetailMusic.Rate * 5));
                if (first < 100) throw new InvalidOperationException($"The music is silent (level {first:F0}).");
                // The driver loops the sequence itself, so the music is still playing long after it began.
                double later = Level(sound.Render(RetailMusic.Rate * 60));
                if (later < 100) throw new InvalidOperationException($"The music stopped instead of looping (level {later:F0}).");
                GD.Print($"  {place.Music[0].Name} with {string.Join(", ", order)}: level {first:F0}, still playing at {later:F0} after a minute");

                // The retail fades a sequence out over the time the game asks for (a fade of 1000).
                sound.PauseSequence(handle, 1000);
                double seconds = 0, level = first;
                while (seconds < 60)
                {
                    level = Level(sound.Render(RetailMusic.Rate / 2));
                    seconds += 0.5;
                    if (level < first / 100) break;
                }
                if (seconds >= 60) throw new InvalidOperationException($"The music did not fade out (level {level:F0} after a minute).");
                GD.Print($"  the fade of 1000: silent after {seconds:F1} seconds");
            }

            // Battle BGM (BATTLE1/2/3), Victory/Defeat jingles (JINGLE1/2), U.M.N. mode BGM (Umnmode), and place .SED SFX.
            byte[] libsd = image.ReadFile("IOP/LIBSD.IRX"), ssd = image.ReadFile("IOP/SSD.IRX");
            foreach (string track in PlaceMusic.BattleTracks)
            {
                byte[] bSeq = archive.Read(PlaceMusic.BattleSequences + track + ".SMD");
                byte[] bBank = archive.Read(PlaceMusic.BattleSequences + track + ".SWD");
                int wantBank = BitConverter.ToUInt16(bSeq, 28);
                int gotBank = BitConverter.ToUInt16(bBank, 18);
                if (wantBank != gotBank)
                    throw new InvalidOperationException($"{track}.SMD wants bank {wantBank} but {track}.SWD has {gotBank}.");
                using var sound = new RetailSound(new GodotPs2IopAudioSandbox(), libsd, ssd);
                sound.AddBank(bBank);
                int h = sound.AddSequence(bSeq);
                sound.StartSequence(h, 127);
                double lvl = Level(sound.Render(RetailMusic.Rate * 3));
                if (lvl < 100) throw new InvalidOperationException($"{track} is silent (level {lvl:F0}).");
                GD.Print($"  {track} (bank {gotBank}): level {lvl:F0}");
            }
            foreach (string jingle in PlaceMusic.BattleJingles)
            {
                byte[] jSeq = archive.Read(PlaceMusic.BattleSequences + jingle + ".SMD");
                int wantBank = BitConverter.ToUInt16(jSeq, 28);
                string matchBank = "";
                foreach (string track in PlaceMusic.BattleTracks)
                    if (BitConverter.ToUInt16(archive.Read(PlaceMusic.BattleSequences + track + ".SWD"), 18) == wantBank) { matchBank = track; break; }
                if (matchBank.Length == 0)
                    throw new InvalidOperationException($"{jingle}.SMD wants bank {wantBank} not found in BATTLE1..3.SWD.");
                using var sound = new RetailSound(new GodotPs2IopAudioSandbox(), libsd, ssd);
                sound.AddBank(archive.Read(PlaceMusic.BattleSequences + matchBank + ".SWD"));
                int h = sound.AddSequence(jSeq);
                sound.StartSequence(h, 127);
                double lvl = Level(sound.Render(RetailMusic.Rate * 3));
                if (lvl < 100) throw new InvalidOperationException($"{jingle} is silent (level {lvl:F0}).");
                GD.Print($"  {jingle} (bank {wantBank} via {matchBank}.SWD): level {lvl:F0}");
            }
            {
                byte[] uSeq = archive.Read(PlaceMusic.Sequences + PlaceMusic.UmnTrack + ".SMD");
                byte[] uBank = archive.Read(PlaceMusic.Sequences + PlaceMusic.UmnTrack + ".SWD");
                using var sound = new RetailSound(new GodotPs2IopAudioSandbox(), libsd, ssd);
                sound.AddBank(uBank);
                int h = sound.AddSequence(uSeq);
                sound.StartSequence(h, 127);
                double lvl = Level(sound.Render(RetailMusic.Rate * 3));
                if (lvl < 100) throw new InvalidOperationException($"Umnmode is silent (level {lvl:F0}).");
                GD.Print($"  Umnmode (bank {BitConverter.ToUInt16(uBank, 18)}): level {lvl:F0}");
            }
            {
                byte[] envBank = archive.Read(PlaceMusic.Banks + "ENV_ELS01.SWD");
                byte[] envSed = archive.Read(PlaceMusic.Banks + "ENV_ELS01.SED");
                using var sound = new RetailSound(new GodotPs2IopAudioSandbox(), libsd, ssd);
                sound.AddBank(envBank);
                int eh = sound.AddEffects(envSed);
                double maxLvl = 0;
                foreach (int num in SystemSounds.Numbers(envSed))
                {
                    sound.PlayEffect(eh, num);
                    maxLvl = Math.Max(maxLvl, Level(sound.Render(RetailMusic.Rate)));
                    if (maxLvl >= 100) break;
                }
                if (maxLvl < 100) throw new InvalidOperationException($"ENV_ELS01.SED is silent (level {maxLvl:F0}).");
                GD.Print($"  ENV_ELS01.SED field SFX: level {maxLvl:F0}");
            }

            GD.Print("MUSIC_CONTRACTS_OK: the game's own sound driver plays place, battle, jingle, U.M.N. music and field .SED SFX");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("MUSIC_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    /// <summary>How loud a stretch of the driver's sound is, the root of the mean of its squares.</summary>
    private static double Level(byte[] pcm)
    {
        double energy = 0;
        int frames = pcm.Length / 4;
        for (int frame = 0; frame < frames; frame++)
        {
            double left = BitConverter.ToInt16(pcm, frame * 4);
            energy += left * left;
        }
        return frames == 0 ? 0 : Math.Sqrt(energy / frames);
    }
}
