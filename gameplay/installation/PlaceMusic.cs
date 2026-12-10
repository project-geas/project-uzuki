// SPDX-License-Identifier: AGPL-3.0-only
namespace Wol.Games.Saga.Installation;

/// <summary>
/// The music of the retail's places: the sequences a place's file names (its <c>loadsmd</c> command, the disc's
/// <c>sound\smd\NAME.SMD</c>) played with the place's own sample bank (the <c>sound\sed\NAME.SWD</c> its
/// <c>loadse</c> command names), as the retail plays them: the game's own sound driver (the disc's
/// <c>IOP\LIBSD.IRX</c> and <c>IOP\SSD.IRX</c>) reads the notes and the samples and plays them.
/// </summary>
public static class PlaceMusic
{
    /// <summary>The disc's directory of the places' music sequences.</summary>
    public const string Sequences = "sound/smd/";

    /// <summary>The disc's directory of the places' sample banks and sound effects.</summary>
    public const string Banks = "sound/sed/";

    /// <summary>The disc's directory of the battle music sequences and sample banks.</summary>
    public const string BattleSequences = "yamamoto/snd/smd/";

    /// <summary>The retail battle music tracks (normal, final boss, boss) and battle jingles.</summary>
    public static readonly string[] BattleTracks = { "BATTLE1", "BATTLE2", "BATTLE3" };

    /// <summary>The retail battle jingles (victory and defeat), played with <c>BATTLE1.SWD</c>.</summary>
    public static readonly string[] BattleJingles = { "JINGLE1", "JINGLE2" };

    /// <summary>The retail U.M.N. mode music sequence and sample bank (<c>sound/smd/Umnmode.{SMD,SWD}</c>).</summary>
    public const string UmnTrack = "Umnmode";

    /// <summary>The installed name of the music sequence <paramref name="name"/>.</summary>
    public static string SequenceAsset(string name) => "music_" + name.ToLowerInvariant();

    /// <summary>The installed name of the sample bank <paramref name="name"/>.</summary>
    public static string BankAsset(string name) => "soundset_" + name.ToLowerInvariant();

    /// <summary>The installed name of the sound effect sequences <paramref name="name"/>.</summary>
    public static string EffectAsset(string name) => "soundeffect_" + name.ToLowerInvariant();

    /// <summary>The installed name of the driver's own sound module, Sony's <c>LIBSD.IRX</c>.</summary>
    public const string LibsdAsset = "sound_libsd";

    /// <summary>The installed name of the driver's own sequence driver, Square's <c>SSD.IRX</c>.</summary>
    public const string SsdAsset = "sound_ssd";
}
