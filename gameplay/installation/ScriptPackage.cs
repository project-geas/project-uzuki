// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// An <c>FL00</c> script package (<c>.evt</c>): named groups (Java packages) of named files. A scene's package holds its
/// classes and its pack lists; <c>base.evt</c> and <c>system.evt</c> hold the <c>xeno/*</c> and <c>java/lang</c> library.
/// Header: signature, group count (u16 at 6); from 0x0c each group is its name (offset u32, length u16) and file count
/// (u16), then per file its name (offset, length) and data (offset, size), all u32.
/// </summary>
public sealed class ScriptPackage
{
    public IReadOnlyList<(string Group, string Name, byte[] Data)> Files { get; }
    public IReadOnlyList<JavaClass> Classes { get; }

    public ScriptPackage(byte[] data)
    {
        if (data.Length < 0x0c || data[0] != 'F' || data[1] != 'L' || data[2] != '0' || data[3] != '0') throw new InvalidDataException("A script package has no FL00 signature.");
        var files = new List<(string, string, byte[])>();
        var classes = new List<JavaClass>();
        int groups = BitConverter.ToUInt16(data, 6), at = 0x0c;
        for (int g = 0; g < groups; g++)
        {
            string group = Encoding.Latin1.GetString(data, BitConverter.ToInt32(data, at), BitConverter.ToUInt16(data, at + 4));
            int count = BitConverter.ToUInt16(data, at + 6);
            at += 8;
            for (int f = 0; f < count; f++, at += 16)
            {
                string name = Encoding.Latin1.GetString(data, BitConverter.ToInt32(data, at), BitConverter.ToInt32(data, at + 4)).TrimEnd('\0');
                int offset = BitConverter.ToInt32(data, at + 8), size = BitConverter.ToInt32(data, at + 12);
                var file = data[offset..(offset + size)];
                files.Add((group, name, file));
                if (name.EndsWith(".class", StringComparison.Ordinal) && file.Length > 10 && (file[8] | file[9]) != 0) classes.Add(new JavaClass(file));
            }
        }
        Files = files;
        Classes = classes;
    }
}
