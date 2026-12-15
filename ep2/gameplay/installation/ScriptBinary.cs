// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Text;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// Parses a Monolith Soft <c>SB  </c> v1.0 script binary (<c>cf/sc*.sb</c>) paired with its localized
/// <c>SBL </c> v1.0 string pool (<c>cf/en/sc*.sbl</c>): 16-bit bytecode words, 32-bit constants, string pool,
/// function table, <c>class.method</c> syscall table, and module name.
/// </summary>
public sealed class ScriptBinary
{
    public readonly record struct FunctionEntry(string Name, int CodeOffset);
    public readonly record struct SyscallEntry(string ClassName, string MethodName)
    {
        public string FullName => $"{ClassName}.{MethodName}";
    }

    public string ModuleName { get; }
    public byte[] Code { get; }
    public uint[] Constants { get; }
    public string[] Strings { get; }
    public FunctionEntry[] Functions { get; }
    public SyscallEntry[] Syscalls { get; }

    private ScriptBinary(string moduleName, byte[] code, uint[] constants, string[] strings, FunctionEntry[] functions, SyscallEntry[] syscalls)
    {
        ModuleName = moduleName;
        Code = code;
        Constants = constants;
        Strings = strings;
        Functions = functions;
        Syscalls = syscalls;
    }

    public static ScriptBinary Parse(byte[] data, byte[]? localizedSbl = null)
    {
        if (data.Length < 0x40 || data[0] != 'S' || data[1] != 'B' || data[2] != ' ' || data[3] != ' ')
            throw new InvalidDataException("Not a retail 'SB  ' script binary.");

        int inlineStrCount = BitConverter.ToInt32(data, 0x08);
        int fnCount = BitConverter.ToInt32(data, 0x0c);
        int sysCount = BitConverter.ToInt32(data, 0x10);
        int offCode = BitConverter.ToInt32(data, 0x14);
        int offConst = BitConverter.ToInt32(data, 0x18);
        int offStr = BitConverter.ToInt32(data, 0x1c);
        int offFn = BitConverter.ToInt32(data, 0x20);
        int offSys = BitConverter.ToInt32(data, 0x24);
        int offMod = BitConverter.ToInt32(data, 0x28);

        if (offCode < 0x40 || offConst < offCode || offConst > data.Length)
            throw new InvalidDataException("SB code section bounds are invalid.");

        int codeLen = offConst - offCode;
        var code = new byte[codeLen];
        Buffer.BlockCopy(data, offCode, code, 0, codeLen);

        int constEnd = Math.Min(offStr > offConst ? offStr : offFn, data.Length);
        int constCount = Math.Max(0, (constEnd - offConst) / 4);
        var constants = new uint[constCount];
        for (int i = 0; i < constCount; i++)
            constants[i] = BitConverter.ToUInt32(data, offConst + i * 4);

        string[] strings;
        if (localizedSbl != null)
        {
            strings = ParseSbl(localizedSbl);
        }
        else if (inlineStrCount > 0 && offStr >= 0x40 && offStr + inlineStrCount * 4 <= data.Length)
        {
            int poolBase = offStr + inlineStrCount * 4;
            strings = new string[inlineStrCount];
            for (int i = 0; i < inlineStrCount; i++)
            {
                int rel = BitConverter.ToInt32(data, offStr + i * 4);
                strings[i] = ReadCString(data, poolBase + rel);
            }
        }
        else
        {
            strings = Array.Empty<string>();
        }

        if (fnCount < 0 || offFn < 0x40 || offFn + fnCount * 8 > data.Length)
            throw new InvalidDataException("SB function table is out of bounds.");
        var functions = new FunctionEntry[fnCount];
        for (int i = 0; i < fnCount; i++)
        {
            int nameRel = BitConverter.ToInt32(data, offFn + i * 8);
            int fnCodeOffset = BitConverter.ToInt32(data, offFn + i * 8 + 4);
            string name = ReadCString(data, offFn + nameRel);
            functions[i] = new FunctionEntry(name, fnCodeOffset);
        }

        if (sysCount < 0 || offSys < 0x40 || offSys + sysCount * 4 > data.Length)
            throw new InvalidDataException("SB syscall table is out of bounds.");
        int sysStrBase = offSys + sysCount * 4;
        var syscalls = new SyscallEntry[sysCount];
        for (int i = 0; i < sysCount; i++)
        {
            int methodRel = BitConverter.ToUInt16(data, offSys + i * 4);
            int classRel = BitConverter.ToUInt16(data, offSys + i * 4 + 2);
            syscalls[i] = new SyscallEntry(ReadCString(data, sysStrBase + classRel), ReadCString(data, sysStrBase + methodRel));
        }

        string moduleName = offMod >= 0x40 && offMod < data.Length ? ReadCString(data, offMod) : "";
        return new ScriptBinary(moduleName, code, constants, strings, functions, syscalls);
    }

    public static string[] ParseSbl(byte[] data)
    {
        if (data.Length < 0x20 || data[0] != 'S' || data[1] != 'B' || data[2] != 'L' || data[3] != ' ')
            throw new InvalidDataException("Not a retail 'SBL ' string binary.");

        int count = BitConverter.ToInt32(data, 0x08);
        int offTable = BitConverter.ToInt32(data, 0x14);
        int offPool = BitConverter.ToInt32(data, 0x18);
        if (count < 0 || offTable + count * 4 > data.Length || offPool > data.Length)
            throw new InvalidDataException("SBL string table is out of bounds.");

        var strings = new string[count];
        for (int i = 0; i < count; i++)
        {
            int rel = BitConverter.ToInt32(data, offTable + i * 4);
            strings[i] = ReadCString(data, offPool + rel);
        }
        return strings;
    }

    private static string ReadCString(byte[] data, int offset)
    {
        if (offset < 0 || offset >= data.Length) return "";
        int end = Array.IndexOf<byte>(data, 0, offset);
        if (end < 0) end = data.Length;
        return Encoding.Latin1.GetString(data, offset, end - offset);
    }
}
