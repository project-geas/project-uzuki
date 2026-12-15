// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// Parses a retail field manifest (<c>cf/cfNNNN.txt</c>): declares the map model, BGM, sound banks, actors,
/// motion packs, and effect packs loaded for a field place.
/// </summary>
public sealed class FieldManifest
{
    public int Id { get; }
    public int Disc { get; }
    public string Map { get; }
    public string Bgm { get; }
    public IReadOnlyList<string> Actors { get; }
    public IReadOnlyList<string> Objects { get; }
    public IReadOnlyList<string> Effects { get; }
    public IReadOnlyList<string> MapSounds { get; }

    private FieldManifest(int id, int disc, string map, string bgm, List<string> actors, List<string> objects, List<string> effects, List<string> mapSounds)
    {
        Id = id;
        Disc = disc;
        Map = map;
        Bgm = bgm;
        Actors = actors;
        Objects = objects;
        Effects = effects;
        MapSounds = mapSounds;
    }

    public static FieldManifest Parse(int id, byte[] raw)
    {
        string text = Encoding.Latin1.GetString(raw);
        int disc = 1;
        string map = "";
        string bgm = "";
        var actors = new List<string>();
        var objects = new List<string>();
        var effects = new List<string>();
        var mapSounds = new List<string>();

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            int comment = line.IndexOf(';');
            if (comment >= 0) line = line[..comment];
            line = line.Trim();
            if (line.Length == 0) continue;
            if (string.Equals(line, "#end", StringComparison.OrdinalIgnoreCase)) break;
            if (line.StartsWith('#')) continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            switch (parts[0].ToLowerInvariant())
            {
                case "disk":
                    if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedDisc))
                        disc = parsedDisc;
                    break;
                case "map":
                    map = parts[1];
                    break;
                case "bgm":
                    bgm = parts[1];
                    break;
                case "act":
                    actors.Add(parts[1]);
                    break;
                case "mobj":
                    objects.Add(parts[1]);
                    break;
                case "effect":
                    effects.Add(parts[1]);
                    break;
                case "mapse":
                    mapSounds.Add(string.Join(' ', parts, 1, parts.Length - 1));
                    break;
            }
        }

        return new FieldManifest(id, disc, map, bgm, actors, objects, effects, mapSounds);
    }

    public static bool TryParsePlaceId(string archivePath, out int id)
    {
        id = 0;
        if (!archivePath.StartsWith("cf/cf", StringComparison.OrdinalIgnoreCase) ||
            !archivePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            return false;
        string stem = archivePath[5..^4];
        if (stem.Contains('/')) return false;
        return int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
}
