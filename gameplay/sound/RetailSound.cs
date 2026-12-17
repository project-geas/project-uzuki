// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;

using Wol.Engine.Audio;

namespace Wol.Games.Saga.Sound;

/// <summary>
/// The game's own sound driver, as the retail boots it: Sony's <c>IOP\LIBSD.IRX</c> and Square's <c>SSD.IRX</c>
/// from the disc, in the engine's PS2 IOP audio sandbox, with the sample banks, the sound effects and the music
/// sequences the game plays through it.
/// </summary>
/// <remarks>
/// The driver keys each sample bank by the id its own file carries (the halfword at 18 of a <c>.SWD</c>), and a music
/// sequence plays from the bank whose id it names (the halfword at 28 of a <c>.SMD</c>): the driver's own
/// <c>SsdGetWSPtrBank</c> looks the bank up by that id when the sequence starts. So a bank is added with
/// <c>SsdAddWaveData</c> and the rest of its data with <c>SsdNextWaveData</c>, whichever order the banks are given in.
/// The music of a place is a sequence (the disc's <c>sound\smd\NAME.SMD</c>), which the driver loops itself; a
/// sound effect is a set of sequences (the disc's <c>sound\sed\NAME.SED</c>), which it plays once.
/// </remarks>
public sealed class RetailSound : IDisposable
{
    private const int SdInit = 4, Init = 5, AddWaveData = 21, NextWaveData = 22, AddEffectData = 45, PlayEffectNormal = 54;
    private const int AddSequenceData = 37, StartSequenceCall = 41, StopSequenceCall = 43, PauseSequenceCall = 44;
    private const int Work = 0x20000, Chunk = 0x10000, Budget = 50_000_000;

    private readonly IPs2IopAudioSandbox _sandbox;

    /// <summary>Boots the driver's modules in the sandbox and starts it.</summary>
    /// <param name="sandbox">The engine's PS2 IOP audio sandbox, which runs the driver's modules.</param>
    /// <param name="libsd">Sony's <c>LIBSD.IRX</c> from the disc.</param>
    /// <param name="ssd">Square's <c>SSD.IRX</c> from the disc.</param>
    public RetailSound(IPs2IopAudioSandbox sandbox, byte[] libsd, byte[] ssd)
    {
        _sandbox = sandbox;
        foreach (var (name, module) in new[] { ("LIBSD", libsd), ("SSD", ssd) })
            if (sandbox.LoadModule(module, Array.Empty<string>()) < 0)
                throw new InvalidDataException($"The game's {name} sound module did not start: {sandbox.GetLastError()}");
        Call("libsd", SdInit, 0);
        Call("ssd", Init, (int)sandbox.Allocate(Work), Work, 0);
    }

    /// <summary>
    /// Adds a sample bank to the driver, as a bank of its own: the driver keys it by the id its file carries, so a
    /// bank that was added as the rest of another one would never be found.
    /// </summary>
    public void AddBank(byte[] bank)
    {
        int buffer = (int)_sandbox.Allocate(Chunk);
        for (int at = 0; at < bank.Length; at += Chunk)
        {
            int size = Math.Min(Chunk, bank.Length - at);
            _sandbox.WriteMemory(buffer, bank[at..(at + size)]);
            if (Call("ssd", at == 0 ? AddWaveData : NextWaveData, buffer, size, 0) < 0)
                throw new InvalidDataException("The game's sound driver rejected a sample bank.");
        }
    }

    /// <summary>Adds the driver's sound effects, a set of sequences the game plays one sound at a time.</summary>
    /// <returns>The handle the driver gives the set.</returns>
    public int AddEffects(byte[] effects)
    {
        int memory = (int)_sandbox.Allocate(effects.Length);
        _sandbox.WriteMemory(memory, effects);
        long handle = Call("ssd", AddEffectData, memory);
        if (handle < 0) throw new InvalidDataException("The game's sound driver rejected its sound effects.");
        return (int)handle;
    }

    /// <summary>Plays one of the driver's sound effects.</summary>
    /// <param name="handle">The handle the set of effects was given.</param>
    /// <param name="number">The sound of the set.</param>
    public void PlayEffect(int handle, int number) => Call("ssd", PlayEffectNormal, (int)((uint)handle << 16 | (uint)number), 0);

    /// <summary>Adds a music sequence, which the driver loops while it plays.</summary>
    /// <returns>The handle the driver gives the sequence.</returns>
    public int AddSequence(byte[] sequence)
    {
        int memory = (int)_sandbox.Allocate(sequence.Length);
        _sandbox.WriteMemory(memory, sequence);
        long handle = Call("ssd", AddSequenceData, memory);
        if (handle < 0) throw new InvalidDataException("The game's sound driver rejected a music sequence.");
        return (int)handle;
    }

    /// <summary>
    /// Plays a music sequence at the volume the game asks for, 127 being the loudest.
    /// </summary>
    /// <remarks>
    /// The retail starts a sequence through <c>SsdStartSequence(handle, volume, fade)</c>, holding the volume to the
    /// loudest the driver takes (127) and letting the music start at once: the retail's own wrapper leaves the fade
    /// empty, so the driver's volume is set outright and the sequence begins at full strength.
    /// </remarks>
    public void StartSequence(int handle, int volume) => Call("ssd", StartSequenceCall, handle, Math.Min(volume, 127), 0);

    /// <summary>
    /// Fades a music sequence out over the time the game asks for.
    /// </summary>
    /// <remarks>
    /// The retail fades a sequence through <c>SsdPauseSequence(handle, fade)</c> with the fade it is given halved
    /// (<c>xglSoundSequenceFadeOut2</c> divides it by two before it hands it over), so a fade of 1000 reaches the
    /// driver as 500.
    /// </remarks>
    public void PauseSequence(int handle, int fade) => Call("ssd", PauseSequenceCall, handle, fade / 2);

    /// <summary>Stops a music sequence at once.</summary>
    public void StopSequence(int handle) => Call("ssd", StopSequenceCall, handle);

    /// <summary>The sound the driver plays, as the game's own hardware plays it.</summary>
    public byte[] Render(int frames) => _sandbox.Render(frames);

    private long Call(string library, int index, params int[] arguments)
    {
        long result = _sandbox.Call(_sandbox.ExportAddress(library, index), arguments, Budget);
        string error = _sandbox.GetLastError();
        if (error.Length > 0) throw new InvalidDataException($"The game's sound driver failed ({library} {index}): {error}");
        return result;
    }

    public void Dispose() => _sandbox.Dispose();
}
