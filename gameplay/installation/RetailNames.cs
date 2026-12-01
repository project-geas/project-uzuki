// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// The retail's own table of the models of the disc: the id a place names an actor by, and the files that id may name.
/// </summary>
/// <remarks>
/// The table lives in the retail executable and is a tree of prefixes and directories. The id's prefix picks the family
/// the model is in ("char", "enemy", "robo", "weapon" or "obj"), that family's own prefix picks the directory inside it,
/// and the name that is left picks the file. A name that begins with a plus lists the spellings the id may have, comma
/// separated, and the disc tells which of them is there.
/// </remarks>
public sealed class RetailNames
{
    /// <summary>The symbol the retail's table of the models is named by.</summary>
    private const string ModelTable = "model";

    /// <summary>
    /// The address of the retail's table of the faces, in its executable: a group of characters, and for each of them
    /// the model of its face.
    /// </summary>
    private const uint FaceTable = 0x3663e8;

    /// <summary>The number of models a group of the retail's table of the faces holds.</summary>
    private const int FaceModels = 256;

    /// <summary>The size of one entry of a table: a prefix, the table below it and a directory.</summary>
    private const int EntrySize = 12;

    /// <summary>How much of the executable is read at a time to walk a table or a list of names.</summary>
    private const int Chunk = 0x1000;

    /// <summary>The extension of a model of the disc.</summary>
    public const string ModelExtension = ".lex";

    private readonly RetailExecutable _executable;
    private readonly (string Prefix, uint Table, string Directory)[] _models;
    /// <summary>The retail's table of the faces: a group of characters, and the model of the face of each of them.</summary>
    private readonly (int Group, int[] Faces)[] _faces;

    private RetailNames(RetailExecutable executable, (string Prefix, uint Table, string Directory)[] models, (int Group, int[] Faces)[] faces)
    {
        _executable = executable;
        _models = models;
        _faces = faces;
    }

    /// <summary>Reads the retail's table of the models from its executable.</summary>
    /// <param name="executable">The retail executable, which holds the table.</param>
    public static RetailNames Read(RetailExecutable executable)
    {
        var (address, size) = executable.Symbol(ModelTable);
        var data = executable.Data(address, (int)size);
        var models = new List<(string, uint, string)>();
        for (int at = 0; at + EntrySize <= data.Length; at += EntrySize)
        {
            uint prefix = BitConverter.ToUInt32(data, at);
            uint table = BitConverter.ToUInt32(data, at + 4);
            uint directory = BitConverter.ToUInt32(data, at + 8);
            if (prefix == 0 && table == 0 && directory == 0) break;
            models.Add((executable.String(prefix), table, executable.String(directory)));
        }
        if (models.Count == 0) throw new InvalidDataException("The retail's table of the models is empty.");
        return new RetailNames(executable, models.ToArray(), ReadFaces(executable));
    }

    /// <summary>
    /// Reads the retail's table of the faces from its executable: each group of characters holds the model of the face
    /// of each of them, and a group ends where the table's count falls to nothing.
    /// </summary>
    /// <param name="executable">The retail executable, which holds the table.</param>
    private static (int Group, int[] Faces)[] ReadFaces(RetailExecutable executable)
    {
        var groups = new List<(int Group, int[] Faces)>();
        for (uint at = FaceTable; ; at += 8)
        {
            byte[] entry = executable.Data(at, 8);
            int pointer = BitConverter.ToInt32(entry, 0);
            int count = BitConverter.ToUInt16(entry, 4);
            int group = BitConverter.ToUInt16(entry, 6);
            if (count == 0) break;
            byte[] table = executable.Data((uint)pointer, FaceModels * 2);
            var faces = new int[FaceModels];
            for (int model = 0; model < FaceModels; model++) faces[model] = BitConverter.ToUInt16(table, model * 2);
            groups.Add((group, faces));
        }
        return groups.ToArray();
    }

    /// <summary>
    /// The model of a character's face, as the retail's own table gives it: the face of a character is a model of its
    /// own, and the table holds it by the group the character is in and the character's place in that group.
    /// </summary>
    /// <param name="model">The id of the character the face belongs to.</param>
    /// <returns>The id of the model of the face, or zero when the character has no face.</returns>
    public int Face(int model)
    {
        foreach (var (group, faces) in _faces)
            if (group == (model & 0x7f00)) return faces[model & 0xff];
        return 0;
    }

    /// <summary>
    /// The files an actor id may name, the spelling the id uses first. The disc tells which of them is there.
    /// </summary>
    /// <param name="id">The id a place names the actor by ("CID_KOSMOS1").</param>
    public IReadOnlyList<string> Models(string id)
    {
        string lower = id.ToLowerInvariant();
        foreach (var model in _models)
        {
            if (!lower.StartsWith(model.Prefix, StringComparison.Ordinal)) continue;
            string rest = lower[model.Prefix.Length..];
            foreach (var family in Entries(model.Table))
            {
                if (!rest.StartsWith(family.Prefix, StringComparison.Ordinal)) continue;
                string name = rest[family.Prefix.Length..];
                foreach (string listed in Names(family.Table))
                {
                    var spellings = Spellings(listed);
                    if (!spellings.Contains(name, StringComparer.Ordinal)) continue;
                    var files = new List<string>();
                    foreach (string spelling in spellings)
                        files.Add((model.Directory + family.Directory + spelling).Replace('\\', '/') + ModelExtension);
                    // The spelling the id uses comes first: the disc holds that file when it holds one at all.
                    int own = files.FindIndex(file => file.EndsWith("/" + name + ModelExtension, StringComparison.Ordinal));
                    if (own > 0) files.Insert(0, files[own]);
                    return files;
                }
            }
        }
        return Array.Empty<string>();
    }

    /// <summary>
    /// The id a place names a model by, as the retail's own table gives it: the family of models in the top three
    /// bits, the directory within that family in the four bits above, and the place of the model in the family in the
    /// low byte. Zero when the name names no model.
    /// </summary>
    /// <param name="name">The name a place names the model by ("CID_KOSMOS").</param>
    public int Id(string name)
    {
        string lower = name.ToLowerInvariant();
        for (int family = 0; family < _models.Length; family++)
        {
            var model = _models[family];
            if (!lower.StartsWith(model.Prefix, StringComparison.Ordinal)) continue;
            string rest = lower[model.Prefix.Length..];
            var directories = Entries(model.Table);
            for (int directory = 0; directory < directories.Length; directory++)
            {
                var sub = directories[directory];
                if (!rest.StartsWith(sub.Prefix, StringComparison.Ordinal)) continue;
                string wanted = rest[sub.Prefix.Length..];
                var names = Names(sub.Table);
                for (int place = 0; place < names.Length; place++)
                    if (Spellings(names[place]).Contains(wanted, StringComparer.Ordinal))
                        return family << 12 | directory << 8 | place + 1;
            }
        }
        return 0;
    }

    /// <summary>
    /// The spellings a name of the retail's table may have: a name that begins with a plus lists them, comma separated.
    /// </summary>
    /// <param name="listed">The name, as the table holds it.</param>
    private static string[] Spellings(string listed) => listed.StartsWith('+') ? listed[1..].Split(',') : new[] { listed };

    /// <summary>
    /// The files a model id names. The retail packs the id: the family of models in the top three bits, the
    /// directory within that family in the four bits above, and the place of the model in the family in the low byte.
    /// A name that begins with a plus lists the spellings the model may have, comma separated, and the disc tells
    /// which of them is there.
    /// </summary>
    /// <param name="id">The id a script names a model by (14 for <c>char/pc/kosmos1</c>).</param>
    public IReadOnlyList<string> Model(int id)
    {
        int family = (id >> 12) & 7, directory = (id >> 8) & 0xf, place = id & 0xff;
        if (family >= _models.Length) return Array.Empty<string>();
        var model = _models[family];
        var directories = Entries(model.Table);
        if (directory >= directories.Length) return Array.Empty<string>();
        var sub = directories[directory];
        var names = Names(sub.Table);
        if (place < 1 || place > names.Length) return Array.Empty<string>();
        var spellings = names[place - 1].StartsWith('+') ? names[place - 1][1..].Split(',') : new[] { names[place - 1] };
        var files = new List<string>();
        foreach (string spelling in spellings)
            files.Add((model.Directory + sub.Directory + spelling).Replace('\\', '/') + ModelExtension);
        return files;
    }

    /// <summary>
    /// Every model the retail's table names, by the id a script names it by: the id and the files it may name.
    /// </summary>
    public IEnumerable<(int Id, IReadOnlyList<string> Files)> Ids()
    {
        for (int family = 0; family < _models.Length; family++)
        {
            var model = _models[family];
            var directories = Entries(model.Table);
            for (int directory = 0; directory < directories.Length; directory++)
            {
                var sub = directories[directory];
                var names = Names(sub.Table);
                for (int place = 0; place < names.Length; place++)
                    yield return (family << 12 | directory << 8 | place + 1, Model(family << 12 | directory << 8 | place + 1));
            }
        }
    }

    /// <summary>The entries of a table of the retail's: a prefix, the list of names below it and a directory.</summary>
    private (string Prefix, uint Table, string Directory)[] Entries(uint address)
    {
        var data = _executable.Data(address, Chunk);
        var entries = new List<(string, uint, string)>();
        for (int at = 0; at + EntrySize <= data.Length; at += EntrySize)
        {
            uint prefix = BitConverter.ToUInt32(data, at);
            uint table = BitConverter.ToUInt32(data, at + 4);
            uint directory = BitConverter.ToUInt32(data, at + 8);
            if (prefix == 0 && table == 0 && directory == 0) break;
            entries.Add((_executable.String(prefix), table, _executable.String(directory)));
        }
        return entries.ToArray();
    }

    /// <summary>The names a table holds, which are the models of one directory.</summary>
    private string[] Names(uint address)
    {
        var data = _executable.Data(address, Chunk);
        var names = new List<string>();
        for (int at = 0; at + 4 <= data.Length; at += 4)
        {
            uint pointer = BitConverter.ToUInt32(data, at);
            if (pointer == 0) break;
            string name = _executable.String(pointer);
            if (name.Length > 0) names.Add(name);
        }
        return names.ToArray();
    }
}
