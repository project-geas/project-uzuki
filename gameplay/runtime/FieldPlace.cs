// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// A place of the game, as the installation names it: the map a script's jump shows, the stage script it runs and the
/// actors it holds.
/// </summary>
public sealed class FieldPlace
{
    /// <summary>The place's number, which a script's jump names.</summary>
    public int Id { get; }

    /// <summary>The map the place shows, as the retail names it ("MC_VOK21"). Empty when it shows none.</summary>
    public string Map { get; }

    /// <summary>The stage script the place runs, as the retail names it ("ST0210"). Empty when it runs none.</summary>
    public string Stage { get; }

    /// <summary>The actors the place holds, by the name the installation holds their models under.</summary>
    public IReadOnlyList<string> Actors { get; }

    /// <summary>
    /// The faces the place loads: the model of the face of each character, by the name the installation holds the
    /// model of the character under.
    /// </summary>
    public IReadOnlyDictionary<string, string> Faces { get; }

    /// <summary>
    /// The motion packs the place loads, by the buffer its list fills: an actor plays the pack its script names by
    /// buffer, and stands in the pack's first motion until it is given another.
    /// </summary>
    public IReadOnlyDictionary<int, string> Motions { get; }

    /// <summary>The set of enemy presets the place loads ("MC_ENS"); empty when it loads none.</summary>
    public string Enemies { get; }

    /// <summary>
    /// The movies the place plays before its script runs, by the name its list gives (<c>movie/mpeg2/NAME.pss</c>);
    /// empty when it plays none.
    /// </summary>
    public IReadOnlyList<string> Movies { get; }

    /// <summary>The sound set each enemy of the place plays from (its <c>enese</c>), by the name the installation holds the enemy's model under.</summary>
    public IReadOnlyDictionary<string, string> EnemySounds { get; }

    /// <summary>
    /// The music the place loads (its <c>loadsmd</c>), in the order the file names them: the slot a script's
    /// <c>Sound.sequencePlay</c> names is the number of the music in this list. A music the file skips is not loaded.
    /// </summary>
    public IReadOnlyList<PlaceMusicTrack> Music { get; }

    /// <summary>The sound sets the place loads (its <c>loadse</c>), among which the one its music plays from.</summary>
    public IReadOnlyList<string> SoundSets { get; }

    public FieldPlace(int id, string map, string stage, IReadOnlyList<string> actors, IReadOnlyDictionary<string, string> faces, IReadOnlyDictionary<int, string> motions, string enemies, IReadOnlyList<string> movies,
        IReadOnlyDictionary<string, string>? enemySounds = null, IReadOnlyList<PlaceMusicTrack>? music = null, IReadOnlyList<string>? soundSets = null)
    {
        Music = music ?? Array.Empty<PlaceMusicTrack>();
        SoundSets = soundSets ?? Array.Empty<string>();
        EnemySounds = enemySounds ?? new Dictionary<string, string>();
        Movies = movies;
        Enemies = enemies;
        Motions = motions;
        Id = id;
        Map = map;
        Stage = stage;
        Actors = actors;
        Faces = faces;
    }
}

/// <summary>
/// One of the place's music sequences: the name the retail's file gives it, and whether it plays as the place is
/// shown (the file's plus sign).
/// </summary>
public sealed record PlaceMusicTrack(string Name, bool Plays);
