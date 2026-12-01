// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Parses a Monolith Soft <c>SB  </c> v1.1 script binary (<c>cf/us/*.sb</c>, <c>bat/us/*.sb</c>):
/// bytecode, 32-bit constant table, string pool, function table, <c>class.method</c> syscall table, and module name.
/// </summary>
public sealed class ScriptBinary
{
    public readonly record struct FunctionEntry(string Name, int CodeOffset);
    public readonly record struct SyscallEntry(string ClassName, string MethodName)
    {
        public string FullName => $"{ClassName}.{MethodName}";
    }

    public string ModuleName { get; }
    public int EntryPc { get; }
    public byte[] Code { get; }
    public uint[] Constants { get; }
    public string[] Strings { get; }
    public FunctionEntry[] Functions { get; }
    public SyscallEntry[] Syscalls { get; }

    private ScriptBinary(string moduleName, int entryPc, byte[] code, uint[] constants, string[] strings, FunctionEntry[] functions, SyscallEntry[] syscalls)
    {
        ModuleName = moduleName;
        EntryPc = entryPc;
        Code = code;
        Constants = constants;
        Strings = strings;
        Functions = functions;
        Syscalls = syscalls;
    }

    public static ScriptBinary Parse(byte[] data)
    {
        if (data.Length < 0x40 || data[0] != 'S' || data[1] != 'B' || data[2] != ' ' || data[3] != ' ')
            throw new InvalidDataException("Not a retail 'SB  ' script binary.");

        int offCode = BitConverter.ToInt32(data, 0x08);
        int offInt = BitConverter.ToInt32(data, 0x0c);
        int offStr = BitConverter.ToInt32(data, 0x10);
        int offFn = BitConverter.ToInt32(data, 0x14);
        int offSys = BitConverter.ToInt32(data, 0x18);
        int offMod = BitConverter.ToInt32(data, 0x1c);

        // Code section
        if (offCode < 0x40 || offCode + 12 > data.Length)
            throw new InvalidDataException("SB code section header is out of bounds.");
        int codeHeaderLen = BitConverter.ToInt32(data, offCode);
        int entryPc = BitConverter.ToInt32(data, offCode + 4);
        int codeLen = BitConverter.ToInt32(data, offCode + 8);
        int codeStart = offCode + codeHeaderLen;
        if (codeLen < 0 || codeStart + codeLen > data.Length)
            throw new InvalidDataException("SB code payload is out of bounds.");
        var code = new byte[codeLen];
        Buffer.BlockCopy(data, codeStart, code, 0, codeLen);

        // 32-bit constants
        if (offInt < 0x40 || offInt + 8 > data.Length)
            throw new InvalidDataException("SB constant section header is out of bounds.");
        int intHeaderLen = BitConverter.ToInt32(data, offInt);
        int intCount = BitConverter.ToInt32(data, offInt + 4);
        int intStart = offInt + intHeaderLen;
        if (intCount < 0 || intStart + intCount * 4 > data.Length)
            throw new InvalidDataException("SB constant table is out of bounds.");
        var constants = new uint[intCount];
        for (int i = 0; i < intCount; i++)
            constants[i] = BitConverter.ToUInt32(data, intStart + i * 4);

        // String pool
        if (offStr < 0x40 || offStr + 8 > data.Length)
            throw new InvalidDataException("SB string section header is out of bounds.");
        int strHeaderLen = BitConverter.ToInt32(data, offStr);
        int strCount = BitConverter.ToInt32(data, offStr + 4);
        int strTableStart = offStr + strHeaderLen;
        int strPoolBase = strTableStart + strCount * 4;
        if (strCount < 0 || strPoolBase > data.Length)
            throw new InvalidDataException("SB string table is out of bounds.");
        var strings = new string[strCount];
        for (int i = 0; i < strCount; i++)
        {
            int rel = BitConverter.ToInt32(data, strTableStart + i * 4);
            strings[i] = ReadCString(data, strPoolBase + rel);
        }

        // Functions table
        if (offFn < 0x40 || offFn + 8 > data.Length)
            throw new InvalidDataException("SB function section header is out of bounds.");
        int fnHeaderLen = BitConverter.ToInt32(data, offFn);
        int fnCount = BitConverter.ToInt32(data, offFn + 4);
        int fnBase = offFn + fnHeaderLen;
        if (fnCount < 0 || fnBase + fnCount * 8 > data.Length)
            throw new InvalidDataException("SB function table is out of bounds.");
        var functions = new FunctionEntry[fnCount];
        for (int i = 0; i < fnCount; i++)
        {
            int nameRel = BitConverter.ToInt32(data, fnBase + i * 8);
            int fnCodeOffset = BitConverter.ToInt32(data, fnBase + i * 8 + 4);
            string name = ReadCString(data, fnBase + nameRel);
            functions[i] = new FunctionEntry(name, fnCodeOffset);
        }

        // Syscalls table
        if (offSys < 0x40 || offSys + 8 > data.Length)
            throw new InvalidDataException("SB syscall section header is out of bounds.");
        int sysHeaderLen = BitConverter.ToInt32(data, offSys);
        int sysCount = BitConverter.ToInt32(data, offSys + 4);
        int sysTableStart = offSys + sysHeaderLen;
        int sysStrBase = sysTableStart + sysCount * 4;
        if (sysCount < 0 || sysStrBase > data.Length)
            throw new InvalidDataException("SB syscall table is out of bounds.");
        var syscalls = new SyscallEntry[sysCount];
        for (int i = 0; i < sysCount; i++)
        {
            int methodRel = BitConverter.ToUInt16(data, sysTableStart + i * 4);
            int classRel = BitConverter.ToUInt16(data, sysTableStart + i * 4 + 2);
            syscalls[i] = new SyscallEntry(ReadCString(data, sysStrBase + classRel), ReadCString(data, sysStrBase + methodRel));
        }

        // Module name
        string moduleName = "";
        if (offMod >= 0x40 && offMod + 8 <= data.Length)
        {
            int modNameOffset = BitConverter.ToInt32(data, offMod + 4);
            if (offMod + modNameOffset < data.Length)
                moduleName = ReadCString(data, offMod + modNameOffset);
        }

        return new ScriptBinary(moduleName, entryPc, code, constants, strings, functions, syscalls);
    }

    private static string ReadCString(byte[] data, int offset)
    {
        if (offset < 0 || offset >= data.Length) return "";
        int end = Array.IndexOf<byte>(data, 0, offset);
        if (end < 0) end = data.Length;
        return Encoding.Latin1.GetString(data, offset, end - offset);
    }
}
