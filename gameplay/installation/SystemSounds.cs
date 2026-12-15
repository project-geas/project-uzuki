// SPDX-License-Identifier: AGPL-3.0-only
using System;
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
    public static readonly (int Number, string Asset)[] Title = { (1, "sound_confirm"), (3, "sound_move"), (4, "sound_pause") };

    private const int SdInit = 4, Init = 5, AddWaveData = 21, NextWaveData = 22, AddEffectData = 45, PlayEffectNormal = 54;
    private const int Work = 0x20000, Chunk = 0x10000, Budget = 50_000_000;
    private const int Rate = 48000, Longest = Rate * 4, Audible = 16, Tail = Rate / 20;

    /// <summary>Renders system sound <paramref name="number"/> as a 48 kHz stereo WAV, ending once it has fallen silent.</summary>
    public static byte[] Render(IPs2IopAudioSandbox sandbox, byte[] libsd, byte[] ssd, byte[] bank, byte[] sequences, int number)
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
            if (last < 0) throw new InvalidDataException($"System sound {number} is silent.");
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
