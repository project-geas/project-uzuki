// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A place of the retail game, as its own text file names it: <c>scene\cfNNNN.txt</c> for a place of the field and
/// <c>scene\evNNNN.txt</c> for a cutscene. The file says what the place holds: the map it shows, the actors in it,
/// the stage script it runs.
/// </summary>
/// <remarks>
/// The file opens with <c>#scn</c> and closes with <c>#end</c>. Between them every line names one of the commands of
/// the retail's own table, either on its own or with the number of the buffer it fills in front of it. A comment runs
/// from a semicolon to the end of the line, and the text after <c>#end</c> is the file's own history, which the retail
/// never reads. The retail ignores a command it does not know.
/// </remarks>
public sealed class RetailScene
{
    /// <summary>The commands the retail's own table of scene commands names.</summary>
    public static readonly string[] CommandNames =
    {
        "reset", "loadmap", "loadact", "loadface", "loadmot", "loadtex", "loadmovie", "loadeffect", "loadene",
        "script", "player", "dummy", "loadse", "loadsmd", "mpeg2", "mpeg2_btl", "mpeg2_nofade", "enese", "npcse",
        "event_btl", "disk", "save", "player_lock",
    };

    /// <summary>The place's number, which the retail names the file after.</summary>
    public int Id { get; }
    /// <summary>The commands of the place, in the order the file names them.</summary>
    public IReadOnlyList<Command> Commands { get; }

    /// <summary>The map the place shows, the name the <c>loadmap</c> command gives; empty when it shows none.</summary>
    public string Map { get; }

    /// <summary>The stage script the place runs, the name the <c>script</c> command gives; empty when it runs none.</summary>
    public string Stage { get; }

    /// <summary>
    /// The set of enemy presets the place loads (its <c>loadene</c> command: <c>matumoto/NAME.dat</c>, Enemy_LoadPreset);
    /// empty when it loads none.
    /// </summary>
    public string Enemies { get; }

    /// <summary>The ids of the actors the place holds, the names its <c>loadact</c> commands give.</summary>
    public IReadOnlyList<string> Actors { get; }

    /// <summary>The ids of the faces the place loads, the names its <c>loadface</c> commands give.</summary>
    public IReadOnlyList<string> Faces { get; }

    /// <summary>
    /// The motion packs the place loads, by the buffer its <c>loadmot</c> command fills: a script's
    /// <c>Toolkit.loadResource</c> names an actor's motions by that buffer (ACT_loadMotion's id 0x03000000 and up).
    /// </summary>
    public IReadOnlyDictionary<int, string> Motions { get; }

    /// <summary>
    /// The movies the place plays before its script runs, in the order the file names them: the names its
    /// <c>mpeg2</c>, <c>mpeg2_btl</c> and <c>mpeg2_nofade</c> commands give. Each plays
    /// <c>data\movie\mpeg2\NAME.pss</c> (command_mpeg2_core, 0x24bff8) the same way: GameMpeg2Play (0x2507c8) reads
    /// the mode they pass only when the movie is skipped (movie_skip), and <c>mpeg2_btl</c> also sets the script's fade
    /// state to 2 first (SCRIPT_fade). ev1032 plays 1003B2, the Hilbert effect's movie, before SCE01003B2.
    /// </summary>
    public IReadOnlyList<string> Movies { get; }

    /// <summary>
    /// The music the place loads (its <c>loadsmd</c> command), in the order the file names them: the slot a script's
    /// <c>Sound.sequencePlay</c> names is the number of the music in this list. A name the retail's file gives a plus
    /// sign plays as the place is loaded, a minus sign keeps the place from loading it at all.
    /// </summary>
    public IReadOnlyList<Track> Music { get; }

    /// <summary>
    /// The place's own sound sets (the names its <c>loadse</c> command gives), among which the one its music plays
    /// from: the music names the bank it plays from by its id, and the place's sets carry those ids. A set the file
    /// skips is not loaded, and is left out.
    /// </summary>
    public IReadOnlyList<string> SoundSets { get; }

    /// <summary>
    /// The sound sets the place loads for its enemies, by the actor id each <c>enese</c> command names them for
    /// (command_enenpcse: the id, then the set <c>sound\sed\NAME</c>, kept in the 8-entry table RES_GetEnemySeBank reads,
    /// with byte 2 clear: an enemy's walk and run sounds play as it starts to walk or run, not from its motions' cues).
    /// </summary>
    public IReadOnlyDictionary<string, string> EnemySounds { get; }

    private RetailScene(int id, List<Command> commands)
    {
        Id = id;
        Commands = commands;
        Map = Argument("loadmap");
        Stage = Argument("script");
        Enemies = Argument("loadene");
        var actors = new List<string>();
        var faces = new List<string>();
        foreach (var command in commands)
            if (command.Name == "loadact")
                foreach (string argument in command.Arguments)
                {
                    string name = argument.TrimEnd(',');
                    if (name.Length > 0) actors.Add(name);
                }
            else if (command.Name == "loadface")
                foreach (string argument in command.Arguments)
                {
                    string name = argument.TrimEnd(',');
                    if (name.Length > 0) faces.Add(name);
                }
        Actors = actors;
        Faces = faces;
        var motions = new Dictionary<int, string>();
        foreach (var command in commands)
            if (command.Name == "loadmot" && command.Buffer >= 0 && command.Arguments.Count > 0 && command.Arguments[0].TrimEnd(',') is { Length: > 0 } pack)
                motions[command.Buffer] = pack;
        Motions = motions;
        var movies = new List<string>();
        foreach (var command in commands)
            if (command.Name is "mpeg2" or "mpeg2_btl" or "mpeg2_nofade" && command.Arguments.Count > 0 && command.Arguments[0].TrimEnd(',') is { Length: > 0 } movie)
                movies.Add(movie);
        Movies = movies;
        var music = new List<Track>();
        var sets = new List<string>();
        foreach (var command in commands)
            if (command.Name == "loadsmd")
                foreach (string name in Names(command.Arguments))
                {
                    string plain = name.Trim('+', '-');
                    if (plain.Length > 0) music.Add(new Track(plain, name.Contains('+'), name.Contains('-')));
                }
            else if (command.Name == "loadse")
                foreach (string name in Names(command.Arguments))
                {
                    string plain = name.Trim('+', '-');
                    if (plain.Length > 0 && !name.Contains('-')) sets.Add(plain);
                }
        Music = music;
        SoundSets = sets;
        var enemySounds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var command in commands)
            if (command.Name == "enese" && command.Arguments.Count > 1 && command.Arguments[0].TrimEnd(',') is { Length: > 0 } actor
                && command.Arguments[1].TrimEnd(',') is { Length: > 0 } set)
                enemySounds[actor] = set;
        EnemySounds = enemySounds;
    }

    /// <summary>
    /// The file the retail reads a place from: <c>cfNNNN.txt</c> for a place of the field and <c>evNNNN.txt</c> for a
    /// cutscene, with the place's number in four digits. The retail's own rule is the number of the scene: a number
    /// above 0xffff names a cutscene, and the four digits are the number's low sixteen bits
    /// (<c>RES_getScenePath</c>, 0x24a3c0).
    /// </summary>
    /// <param name="id">The place's number.</param>
    public static string FileName(int id) => (id > 0xffff ? "ev" : "cf") + (id & 0xffff).ToString("D4", CultureInfo.InvariantCulture) + ".txt";

    /// <summary>
    /// The number a place's file names: the number of a cutscene has the retail's bit 28 set, so that it never names
    /// a place of the field.
    /// </summary>
    /// <param name="fileName">The file's name, with or without its directory.</param>
    public static int IdOf(string fileName)
    {
        string name = fileName;
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name.Substring(slash + 1);
        if (name.EndsWith(".txt", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 4);
        if (name.StartsWith("cf", StringComparison.Ordinal))
            return int.TryParse(name.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : -1;
        if (name.StartsWith("ev", StringComparison.Ordinal))
            return int.TryParse(name.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id | 0x10000000 : -1;
        return -1;
    }

    /// <summary>
    /// Reads a place from the retail's own text file.
    /// </summary>
    /// <param name="id">The place's number.</param>
    /// <param name="data">The file's bytes. Its comments are in the retail's own encoding, which the commands do not use.</param>
    public static RetailScene Parse(int id, byte[] data)
    {
        var commands = new List<Command>();
        foreach (string raw in Lines(data))
        {
            // A comment runs from a semicolon to the end of the line, whether it follows a word or stands on its own.
            int comment = raw.IndexOf(';');
            string line = comment >= 0 ? raw[..comment] : raw;
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0) continue;
            int at = 0;
            int buffer = -1;
            // A command may name the buffer it fills, in front of it.
            if (char.IsDigit(fields[0][0]))
            {
                if (!int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out buffer)) continue;
                at = 1;
                if (at >= fields.Length) continue;
            }
            // The retail looks the first word up in its own table and ignores a line that names no command it knows,
            // which is what a comment or a mistyped line is.
            string name = fields[at];
            if (Array.IndexOf(CommandNames, name) < 0) continue;
            at++;
            var arguments = new List<string>();
            for (; at < fields.Length; at++) arguments.Add(fields[at]);
            commands.Add(new Command(buffer, name, arguments));
        }
        return new RetailScene(id, commands);
    }

    /// <summary>The file's lines, up to the <c>#end</c> that closes it.</summary>
    private static IEnumerable<string> Lines(byte[] data)
    {
        int start = 0;
        for (int at = 0; at <= data.Length; at++)
        {
            if (at != data.Length && data[at] != '\n') continue;
            int end = at;
            if (end > start && data[end - 1] == '\r') end--;
            string line = System.Text.Encoding.Latin1.GetString(data, start, end - start);
            yield return line;
            if (line.Trim().Equals("#end", StringComparison.Ordinal)) yield break;
            start = at + 1;
        }
    }

    /// <summary>The first argument of the command the place gives, without the comma the retail's own files end it with.</summary>
    private string Argument(string command)
    {
        foreach (var entry in Commands)
        {
            if (entry.Name != command || entry.Arguments.Count == 0) continue;
            string value = entry.Arguments[0].TrimEnd(',');
            return value.Length == 0 ? "" : value;
        }
        return "";
    }

    /// <summary>The names a command gives, the ones the retail's own files write with a comma between them.</summary>
    private static IEnumerable<string> Names(IReadOnlyList<string> arguments)
    {
        foreach (string argument in arguments)
            foreach (string name in argument.Split(','))
            {
                string trimmed = name.Trim();
                if (trimmed.Length > 0) yield return trimmed;
            }
    }

    /// <summary>One of the place's music sequences: its name and the flags the retail's file gives it.</summary>
    public sealed record Track(string Name, bool Plays, bool Skipped);

    /// <summary>One command of a place: the buffer it fills, its name and its arguments.</summary>
    public sealed class Command
    {
        /// <summary>The number of the buffer the command fills, or -1 when the command names none.</summary>
        public int Buffer { get; }

        /// <summary>The command's name, as the retail's own table spells it.</summary>
        public string Name { get; }

        /// <summary>The command's arguments, as the file gives them.</summary>
        public IReadOnlyList<string> Arguments { get; }

        public Command(int buffer, string name, IReadOnlyList<string> arguments)
        {
            Buffer = buffer;
            Name = name;
            Arguments = arguments;
        }
    }
}
