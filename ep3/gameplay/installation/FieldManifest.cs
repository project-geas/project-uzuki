// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Parses a retail field manifest (<c>cf/NNNN.t</c>): declares the map model, enemy slots, extra models,
/// effect packs, and sound banks loaded for a field place.
/// </summary>
public sealed class FieldManifest
{
    public int Id { get; }
    public string Map { get; }
    public string MapFlags { get; }
    public IReadOnlyList<string> Enemies { get; }
    public IReadOnlyList<string> Models { get; }
    public IReadOnlyList<string> Effects { get; }
    public IReadOnlyList<string> MapSounds { get; }

    private FieldManifest(int id, string map, string mapFlags, List<string> enemies, List<string> models, List<string> effects, List<string> mapSounds)
    {
        Id = id;
        Map = map;
        MapFlags = mapFlags;
        Enemies = enemies;
        Models = models;
        Effects = effects;
        MapSounds = mapSounds;
    }

    public static FieldManifest Parse(int id, byte[] raw)
    {
        string text = Encoding.Latin1.GetString(raw);
        string map = "";
        string mapFlags = "";
        var enemies = new List<string>();
        var models = new List<string>();
        var effects = new List<string>();
        var mapSounds = new List<string>();

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            int comment = line.IndexOf(';');
            if (comment >= 0) line = line[..comment];
            line = line.Trim();
            if (line.Length == 0 || line == "$") continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            switch (parts[0].ToLowerInvariant())
            {
                case "map":
                    if (parts.Length >= 3)
                    {
                        mapFlags = parts[1];
                        map = parts[2];
                    }
                    else
                    {
                        map = parts[1];
                    }
                    break;
                case "ene":
                    if (!string.Equals(parts[1], "NULL", StringComparison.OrdinalIgnoreCase))
                        enemies.Add(parts[1]);
                    break;
                case "mdl":
                    if (!string.Equals(parts[1], "NULL", StringComparison.OrdinalIgnoreCase))
                        models.Add(parts[1]);
                    break;
                case "effect":
                    if (!string.Equals(parts[1], "NULL", StringComparison.OrdinalIgnoreCase))
                        effects.Add(parts[1]);
                    break;
                case "mapse":
                    mapSounds.Add(string.Join(' ', parts, 1, parts.Length - 1));
                    break;
            }
        }

        return new FieldManifest(id, map, mapFlags, enemies, models, effects, mapSounds);
    }

    public static bool TryParsePlaceId(string archivePath, out int id)
    {
        id = 0;
        if (!archivePath.StartsWith("cf/", StringComparison.OrdinalIgnoreCase) ||
            !archivePath.EndsWith(".t", StringComparison.OrdinalIgnoreCase))
            return false;
        string stem = archivePath[3..^2];
        if (stem.Contains('/')) return false;
        return int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
}
