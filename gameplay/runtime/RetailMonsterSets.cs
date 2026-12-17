// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// A battle map's monster sets, as the battle overlay's thinkInit reads them from its AI file
/// (<c>yamamoto/think/thinkNNN.bin</c>). The file's first halfword is the byte offset of the set table; each set is ten
/// bytes (the offset of its members, the map it is fought on when not the caller's, the offset of its own code and two
/// spare halfwords) and a zero offset ends the table. A set's members are eight bytes each (the unit's number, its
/// place on the field, the offset of its AI code and a spare halfword), ended by a zero unit.
/// </summary>
public sealed class RetailMonsterSets
{
    /// <summary>The AI file the battle overlay reads for battle maps it does not name, such as the story's battles.</summary>
    public const int DefaultFile = 0;

    /// <summary>One enemy of a set: the unit's number in the battle's table and the place it stands on.</summary>
    public readonly record struct Member(int Unit, int Place);

    private readonly byte[] _data;
    private readonly int _table, _count;

    public RetailMonsterSets(byte[] data)
    {
        if (data.Length < 12) throw new InvalidDataException("The battle's AI file is too short.");
        _table = BitConverter.ToUInt16(data, 0) & ~1;
        int count = 0;
        while (_table + count * 10 + 10 <= data.Length && BitConverter.ToInt16(data, _table + count * 10) != 0) count++;
        if (count == 0) throw new InvalidDataException("The battle's AI file holds no monster sets.");
        _count = count;
        _data = data;
    }

    /// <summary>How many sets the file holds.</summary>
    public int Count => _count;

    /// <summary>
    /// The battle map set <paramref name="set"/> is fought on (thinkInit gives it to mapNoSet), or
    /// <paramref name="caller"/>, the map the battle was called on, when the set does not name one.
    /// </summary>
    public int Map(int set, int caller) =>
        set >= 0 && set < _count && BitConverter.ToInt16(_data, _table + set * 10 + 2) is var map and not 0 ? map : caller;

    /// <summary>The enemies of set <paramref name="set"/>, in the order the file lists them; empty when it has none.</summary>
    public IReadOnlyList<Member> Members(int set)
    {
        var members = new List<Member>();
        if (set < 0 || set >= _count) return members;
        int at = BitConverter.ToUInt16(_data, _table + set * 10) & ~1;
        while (at + 8 <= _data.Length && BitConverter.ToInt16(_data, at) is var unit and > 0)
        {
            members.Add(new Member(unit, BitConverter.ToInt16(_data, at + 2)));
            at += 8;
        }
        return members;
    }
}
