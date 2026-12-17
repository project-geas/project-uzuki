// SPDX-License-Identifier: AGPL-3.0-only
using System;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The Tech Attacks' tables, as the disc holds them (endou/tec): tecdata, 64 bytes a character, and tecinit, 32. A
/// character's eight Tech Attacks are the techniques its block of the technique table holds (BitToTecNo): 45 to 52 the
/// first character's, 53 to 59 the second's, 60 to 67 the third's, 68 to 75, 76 to 82, 83 to 90 and 91 to 98.
/// </summary>
/// <remarks>
/// tecdata (MenuTecDataGet): per Tech Attack, a byte at 8 + i that each level multiplies and a halfword at 0x10 + 2i
/// added to it for the next level's T.Pts (MenuTecNextTLevPointGet); the T.Pts that raise the speed to HI at 0x20 + 2i
/// (MenuTecNextSpeedPointGet) and that shorten the wait by one at 0x30 + 2i (MenuTecNextWaitPointGet). tecinit, the
/// state a character starts with: the levels at i, the speeds at 8 + i (1 HI, 2 LW), the waits at 0x10 + i and the
/// highest levels at 0x18 + i.
/// </remarks>
public sealed class RetailTechTable
{
    /// <summary>The first technique of each character's block, and one past the last block's end.</summary>
    private static readonly int[] Blocks = { 45, 53, 60, 68, 76, 83, 91, 99 };

    /// <summary>The Tech Attacks a character has, at most.</summary>
    public const int PerCharacter = 8;

    /// <summary>A speed of HI, the higher of the two.</summary>
    public const int High = 1;

    private readonly byte[] _data, _init;

    public RetailTechTable(byte[] data, byte[] init)
    {
        _data = data;
        _init = init;
    }

    /// <summary>The character whose Tech Attack technique <paramref name="technique"/> is (1 to 7), or 0 for none.</summary>
    public static int Character(int technique)
    {
        for (int block = 0; block + 1 < Blocks.Length; block++)
            if (technique >= Blocks[block] && technique < Blocks[block + 1]) return block + 1;
        return 0;
    }

    /// <summary>Where technique <paramref name="technique"/> stands among its character's Tech Attacks, or -1.</summary>
    public static int Index(int technique) => Character(technique) is var character and > 0 ? technique - Blocks[character - 1] : -1;

    /// <summary>The T.Pts the next level of Tech Attack <paramref name="technique"/> takes, from <paramref name="level"/>.</summary>
    public int LevelCost(int technique, int level) =>
        Block(technique) is var at and >= 0 ? (level + 1) * _data[at + 8 + Index(technique)] + BitConverter.ToUInt16(_data, at + 0x10 + 2 * Index(technique)) : 0;

    /// <summary>The T.Pts that raise Tech Attack <paramref name="technique"/>'s speed to HI.</summary>
    public int SpeedCost(int technique) => Block(technique) is var at and >= 0 ? BitConverter.ToUInt16(_data, at + 0x20 + 2 * Index(technique)) : 0;

    /// <summary>The T.Pts that shorten Tech Attack <paramref name="technique"/>'s wait by one.</summary>
    public int WaitCost(int technique) => Block(technique) is var at and >= 0 ? BitConverter.ToUInt16(_data, at + 0x30 + 2 * Index(technique)) : 0;

    /// <summary>What Tech Attack <paramref name="technique"/> starts at: its level, speed, wait and highest level.</summary>
    public (int Level, int Speed, int Wait, int Limit) Initial(int technique)
    {
        int character = Character(technique), index = Index(technique), at = (character - 1) * 32;
        if (character == 0 || at + 32 > _init.Length) return (1, 2, 2, 1);
        return (_init[at + index], _init[at + 8 + index], _init[at + 0x10 + index], _init[at + 0x18 + index]);
    }

    private int Block(int technique)
    {
        int character = Character(technique), at = (character - 1) * 64;
        return character == 0 || at + 64 > _data.Length ? -1 : at;
    }
}
