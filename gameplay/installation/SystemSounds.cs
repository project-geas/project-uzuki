// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;

using Wol.Engine.Audio;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Renders the game's system sounds with its own sound driver, in the engine's PS2 IOP audio sandbox: Sony's
/// <c>IOP\LIBSD.IRX</c> and Square's SSD driver (<c>IOP\SSD.IRX</c>) from the disc, booted as the game boots them, with
/// the resident set <c>sound\sed\REGIST</c> (sample bank <c>.SWD</c>, sequences <c>.SED</c>) in bank slot 0.
/// </summary>
public static class SystemSounds
{
    /// <summary>
    /// The resident system set every part of the game plays by its numbers (the battle's sndSysSePlay, the field's ids
    /// under 0x10000): 1 a choice made, 2 one taken back, 3 the cursor moving, 4 the pause, 5 a choice refused, 0xa the
    /// battle's target cursor, 0x1d a boosted unit's turn, 0x1e a special's charge, 0x21 to 0x23 a unit falling and
    /// 0x25 the battle starting.
    /// </summary>
    public const string SystemSet = "sound/sed/REGIST";

    /// <summary>
    /// The system's second sample bank, which the game adds to the driver after the set's own at boot (xglSoundLoadSwd
    /// of <c>sed\REGIST2</c>, then SsdAddWaveData); sounds of the set that change their bank (sequence command 0xab)
    /// play from it, such as 33, an enemy's fall.
    /// </summary>
    public const string SystemSecondBank = "sound/sed/REGIST2.SWD";

    /// <summary>The installed name of the system set's sound <paramref name="number"/>.</summary>
    public static string SystemAsset(int number) => $"system_sound_{number}";

    /// <summary>The system sounds the title needs (a choice, the cursor, the pause): the install fails without them.</summary>
    public static readonly int[] Title = { 1, 3, 4 };

    /// <summary>
    /// The field's resident set, which the game loads as its set 1 (GameCFSoundReload): the sounds its units play by the
    /// ids 0x10000 and up (the aim 0x10001, the shot 0x10002, a breaking object 0x10003).
    /// </summary>
    public const string FieldSet = "sound/sed/REGISTCF";

    /// <summary>The installed name of the field set's sound <paramref name="number"/>.</summary>
    public static string FieldAsset(int number) => $"field_sound_{number}";

    /// <summary>
    /// Where an enemy's sound set lies (<c>sound\sed\NAME.SED</c> and <c>.SWD</c>, the name a place's <c>enese</c> gives):
    /// the sounds an enemy plays as it changes what it does (EnemySound: 1 standing, 2 walking, 4 running, 6 seeing the
    /// player, 7 threatening).
    /// </summary>
    public const string EnemySets = "sound/sed/";

    /// <summary>The installed name of sound <paramref name="number"/> of enemy set <paramref name="set"/>.</summary>
    public static string EnemyAsset(string set, int number) => $"enemy_sound_{set.ToLowerInvariant()}_{number}";

    /// <summary>
    /// The battle's sound banks (<c>yamamoto\snd\sed\NAME.bin</c>): a unit's own sounds, each file a table of parts
    /// (word 0 its count, word 1 its size, then each part's offset), the parts in pairs of sequences (<c>seds</c>) and
    /// samples (<c>swdm</c>). A unit's base file (its base name alone) holds the banks its kinds 1 to 4 and 23 play
    /// from (sndConvRegNo: 1 its moves, 2 its damage, 3 and 4 its first attacks, 5 and 23 its voice, in pairs 0 to 4);
    /// its other kinds load the files its name and the kind's suffix name (dataSndSeNameGet).
    /// </summary>
    public const string BattleBanks = "yamamoto/snd/sed/";

    /// <summary>The installed name of sound <paramref name="number"/> of pair <paramref name="part"/> of battle bank <paramref name="file"/>.</summary>
    public static string BattleAsset(string file, int part, int number) => $"battle_sound_{file.ToLowerInvariant()}_{part}_{number}";

    /// <summary>The pairs of a battle bank file: each one's sequences and samples.</summary>
    public static IEnumerable<(int Part, byte[] Sequences, byte[] Bank)> BattleParts(byte[] file)
    {
        int count = BitConverter.ToInt32(file, 0);
        if (count <= 0 || 8 + count * 4 > file.Length) yield break;
        var offsets = new int[count + 1];
        for (int index = 0; index < count; index++) offsets[index] = BitConverter.ToInt32(file, 8 + index * 4);
        offsets[count] = file.Length;
        for (int pair = 0; pair + 1 < count; pair += 2)
        {
            int sequences = offsets[pair], bank = offsets[pair + 1], end = offsets[pair + 2];
            if (sequences < 0 || bank <= sequences || end > file.Length || end <= bank) continue;
            if (BitConverter.ToUInt32(file, sequences) != 0x73646573 || BitConverter.ToUInt32(file, bank) != 0x6d647773) continue;
            yield return (pair / 2, file[sequences..bank], file[bank..end]);
        }
    }

    /// <summary>
    /// The numbers of the sounds a set's sequences hold: the header's count (byte 0x1a) of halfword offsets from 0x34,
    /// the first of them empty.
    /// </summary>
    public static IEnumerable<int> Numbers(byte[] sequences)
    {
        for (int number = 1; number < sequences[0x1a]; number++)
            if (BitConverter.ToUInt16(sequences, 0x34 + number * 2) != 0) yield return number;
    }

    private const int SdInit = 4, Init = 5, AddWaveData = 21, NextWaveData = 22, AddEffectData = 45, PlayEffectNormal = 54;
    private const int Work = 0x20000, Chunk = 0x10000, Budget = 50_000_000;
    private const int Rate = 48000, Longest = Rate * 4, Audible = 16, Tail = Rate / 20;

    /// <summary>
    /// Renders sound <paramref name="number"/> of a set as a 48 kHz stereo WAV, ending once it has fallen silent; empty
    /// when the sound makes no sound in its first four seconds. The sample banks are added to the driver in order.
    /// </summary>
    public static byte[] Render(IPs2IopAudioSandbox sandbox, byte[] libsd, byte[] ssd, IReadOnlyList<byte[]> banks, byte[] sequences, int number)
    {
        using (sandbox)
        {
            long Call(string library, int index, params int[] arguments)
            {
                long result = sandbox.Call(sandbox.ExportAddress(library, index), arguments, Budget);
                string error = sandbox.GetLastError();
                if (error.Length > 0) throw new InvalidDataException($"The game's sound driver failed ({library} {index}): {error}");
                return result;
            }
            foreach (var (name, module) in new[] { ("LIBSD", libsd), ("SSD", ssd) })
                if (sandbox.LoadModule(module, Array.Empty<string>()) < 0)
                    throw new InvalidDataException($"The game's {name} sound module did not start: {sandbox.GetLastError()}");
            Call("libsd", SdInit, 0);
            Call("ssd", Init, (int)sandbox.Allocate(Work), Work, 0);
            int buffer = (int)sandbox.Allocate(Chunk);
            foreach (byte[] bank in banks)
                for (int at = 0; at < bank.Length; at += Chunk)
                {
                    int size = Math.Min(Chunk, bank.Length - at);
                    sandbox.WriteMemory(buffer, bank[at..(at + size)]);
                    if (Call("ssd", at == 0 ? AddWaveData : NextWaveData, buffer, size, 0) < 0) throw new InvalidDataException("The game's sound driver rejected its sample bank.");
                }
            int effects = (int)sandbox.Allocate(sequences.Length);
            sandbox.WriteMemory(effects, sequences);
            long handle = Call("ssd", AddEffectData, effects);
            if (handle < 0) throw new InvalidDataException("The game's sound driver rejected its system sounds.");
            Call("ssd", PlayEffectNormal, (int)(handle << 16 | (uint)number), 0);
            var pcm = sandbox.Render(Longest);
            if (sandbox.GetLastError() is { Length: > 0 } failure) throw new InvalidDataException("The game's sound driver failed while playing: " + failure);
            int last = -1;
            for (int frame = 0; frame < Longest; frame++)
                if (Math.Abs((int)BitConverter.ToInt16(pcm, frame * 4)) > Audible || Math.Abs((int)BitConverter.ToInt16(pcm, frame * 4 + 2)) > Audible) last = frame;
            if (last < 0) return Array.Empty<byte>();
            int frames = Math.Min(Longest, last + Tail);
            return Wav(pcm.AsSpan(0, frames * 4));
        }
    }

    private static byte[] Wav(ReadOnlySpan<byte> pcm)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(Rate);
        writer.Write(Rate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();
        return stream.ToArray();
    }
}
