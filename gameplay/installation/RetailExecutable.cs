// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// The retail executable (<c>SLUS_204.69</c>): the data it holds and the addresses it holds it at. The game's own
/// tables are read through it, by the name the executable's symbol table gives them, backed by <see cref="PS2Elf"/>.
/// </summary>
public sealed class RetailExecutable
{
    private readonly byte[] _elf;
    private readonly PS2Elf _parsed;

    /// <summary>The retail executable's bytes.</summary>
    /// <param name="elf">The executable, as the disc holds it.</param>
    public RetailExecutable(byte[] elf)
    {
        _parsed = PS2Elf.Parse(elf);
        _elf = elf;
    }

    /// <summary>The address and the size of a symbol the executable's symbol table names.</summary>
    /// <param name="name">The symbol's name, as the executable names it.</param>
    public (uint Address, uint Size) Symbol(string name)
    {
        uint headers = BitConverter.ToUInt32(_elf, 0x20);
        int entrySize = BitConverter.ToUInt16(_elf, 0x2e), count = BitConverter.ToUInt16(_elf, 0x30);
        uint symbols = 0, strings = 0, symbolSize = 0;
        for (int index = 0; index < count; index++)
        {
            int header = (int)headers + index * entrySize;
            if (BitConverter.ToUInt32(_elf, header + 4) != 2) continue;
            symbols = BitConverter.ToUInt32(_elf, header + 0x10);
            symbolSize = BitConverter.ToUInt32(_elf, header + 0x14);
            int link = BitConverter.ToUInt16(_elf, header + 0x18);
            int stringHeader = (int)headers + link * entrySize;
            strings = BitConverter.ToUInt32(_elf, stringHeader + 0x10);
        }
        if (symbols == 0) throw new InvalidDataException("The executable has no symbol table.");
        for (uint at = symbols; at < symbols + symbolSize; at += 16)
        {
            uint nameAt = BitConverter.ToUInt32(_elf, (int)at);
            if (Text(strings + nameAt) != name) continue;
            return (BitConverter.ToUInt32(_elf, (int)at + 4), BitConverter.ToUInt32(_elf, (int)at + 8));
        }
        throw new InvalidDataException($"The executable has no symbol named {name}.");
    }

    /// <summary>The bytes the executable holds at an address.</summary>
    /// <param name="address">The address in the executable's own memory.</param>
    /// <param name="length">The length of the data wanted.</param>
    public byte[] Data(uint address, int length) => _parsed.ReadVirtual(address, length).ToArray();

    /// <summary>A string the executable holds at an address, which ends at its first zero byte.</summary>
    /// <param name="address">The address of the string, in the executable's own memory.</param>
    public string String(uint address) => _parsed.ReadNullTerminatedAscii(address, 0x1000);

    /// <summary>A string of the executable's own symbol table, which ends at its first zero byte.</summary>
    private string Text(uint at)
    {
        int end = (int)at;
        while (end < _elf.Length && _elf[end] != 0) end++;
        return System.Text.Encoding.ASCII.GetString(_elf, (int)at, end - (int)at);
    }
}
