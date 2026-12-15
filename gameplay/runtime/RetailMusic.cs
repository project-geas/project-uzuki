// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;

using Wol.Engine.Audio;
using Wol.Games.Saga.Sound;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The music of the place the field shows, as the retail plays it: the place's own music sequences, played with the
/// place's own sound sets by the game's own sound driver in the engine's PS2 IOP audio sandbox, and heard through the
/// host's PCM output. The driver loops a sequence itself, so the music repeats for as long as the place is shown.
/// </summary>
/// <remarks>
/// The driver keys each sample bank by the id its file carries and a music sequence plays from the bank whose id it
/// names, so the driver finds the place's music bank among the sets the place loads without being told which one it
/// is.
/// </remarks>
public sealed class RetailMusic : IDisposable
{
    /// <summary>The rate the driver's sound plays at.</summary>
    public const int Rate = 48000;

    private readonly RetailSound _sound;
    private readonly IPcmAudioOutput _output;
    private readonly int[] _handles;
    private readonly int[] _effects;
    private bool _paused;

    /// <summary>
    /// Boots the driver's modules, gives it the place's sound sets and its music, and plays the music the place plays
    /// as it is shown.
    /// </summary>
    /// <param name="sandbox">The engine's PS2 IOP audio sandbox, which runs the driver's modules.</param>
    /// <param name="catalog">The installation, which holds the driver's modules and the place's music.</param>
    /// <param name="music">The place's music, in the order the retail's file names it.</param>
    /// <param name="sets">The place's sound sets, among which the driver finds the one its music plays from.</param>
    /// <param name="audio">The host's audio, which the music is heard through.</param>
    public RetailMusic(IPs2IopAudioSandbox sandbox, RetailCatalog catalog, IReadOnlyList<PlaceMusicTrack> music, IReadOnlyList<string> sets, IAudioHost audio)
    {
        _sound = new RetailSound(sandbox, catalog.Libsd(), catalog.Ssd());
        _effects = new int[sets.Count];
        for (int index = 0; index < sets.Count; index++)
        {
            _effects[index] = -1;
            byte[] bank = catalog.SoundSet(sets[index]);
            if (bank.Length > 0) _sound.AddBank(bank);
            byte[] sed = catalog.SoundEffects(sets[index]);
            if (sed.Length > 0) _effects[index] = _sound.AddEffects(sed);
        }
        _handles = new int[music.Count];
        for (int slot = 0; slot < music.Count; slot++)
        {
            _handles[slot] = -1;
            byte[] sequence = catalog.MusicSequence(music[slot].Name);
            if (sequence.Length == 0) continue;
            _handles[slot] = _sound.AddSequence(sequence);
        }
        _output = audio.CreatePcmOutput(Rate, 0.5f);
        for (int slot = 0; slot < music.Count; slot++)
            if (music[slot].Plays) Play(slot, 127);
    }

    /// <summary>Pauses or resumes pushing driver output without disposing the loaded banks and sequences.</summary>
    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    /// <summary>When false, folds rendered stereo 16-bit PCM to mono in place (<c>Configuration -> Sound Output</c>).</summary>
    public bool Stereo { get; set; } = true;

    /// <summary>Folds interleaved stereo 16-bit LE PCM to centered mono in place.</summary>
    public static void FoldToMono(byte[] stereoPcm16)
    {
        for (int i = 0; i + 3 < stereoPcm16.Length; i += 4)
        {
            short left = BitConverter.ToInt16(stereoPcm16, i);
            short right = BitConverter.ToInt16(stereoPcm16, i + 2);
            short avg = (short)((left + right) >> 1);
            BitConverter.TryWriteBytes(stereoPcm16.AsSpan(i), avg);
            BitConverter.TryWriteBytes(stereoPcm16.AsSpan(i + 2), avg);
        }
    }

    /// <summary>Plays a sound effect from loaded sound set slot <paramref name="setSlot"/>.</summary>
    public bool PlayEffect(int setSlot, int number)
    {
        if ((uint)setSlot >= (uint)_effects.Length || _effects[setSlot] < 0) return false;
        _sound.PlayEffect(_effects[setSlot], number);
        return true;
    }

    /// <summary>Plays a slot's music at the volume the game asks for, 127 being the loudest.</summary>
    public void Play(int slot, int volume)
    {
        if ((uint)slot >= (uint)_handles.Length || _handles[slot] < 0) return;
        _sound.StartSequence(_handles[slot], volume);
    }

    /// <summary>Fades a slot's music out over the time the game asks for.</summary>
    public void Stop(int slot, int fade)
    {
        if ((uint)slot >= (uint)_handles.Length || _handles[slot] < 0) return;
        _sound.PauseSequence(_handles[slot], fade);
    }

    /// <summary>Stops a slot's music immediately.</summary>
    public void StopNow(int slot)
    {
        if ((uint)slot >= (uint)_handles.Length || _handles[slot] < 0) return;
        _sound.StopSequence(_handles[slot]);
    }

    /// <summary>
    /// Plays the sound the driver has made, as much of it as the time that has passed. The driver only moves on when
    /// it is played, so the music keeps its own time.
    /// </summary>
    public void Update(double delta)
    {
        if (_paused || !_output.HasDevice) return;
        int frames = (int)(Rate * delta);
        if (frames <= 0 || !_output.CanPushFrames(frames)) return;
        byte[] pcm = _sound.Render(frames);
        if (pcm.Length > 0)
        {
            if (!Stereo) FoldToMono(pcm);
            _output.PushFrames(pcm);
        }
    }

    public void Dispose()
    {
        _output.Dispose();
        _sound.Dispose();
    }
}
