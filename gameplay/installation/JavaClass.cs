// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// One Java class file as the game's script packages hold them: the standard big-endian format (constant pool, fields,
/// methods with their <c>Code</c> attribute), read without a JVM. Strings in the pool are the game's EUC-JP text.
/// </summary>
public sealed class JavaClass
{
    public const int Static = 0x0008, Native = 0x0100, Abstract = 0x0400;

    public sealed record Member(int Flags, string Name, string Descriptor, byte[]? Code, int MaxLocals)
    {
        public bool IsStatic => (Flags & Static) != 0;
        public bool IsNative => (Flags & Native) != 0;
    }

    /// <summary>A field or method reference: the class it names, and the member's name and descriptor.</summary>
    public readonly record struct Reference(string Class, string Name, string Descriptor);

    private readonly object?[] _pool;
    private readonly byte[] _tags;

    public string Name { get; }
    public string? Super { get; }
    public IReadOnlyList<Member> Fields { get; }
    public IReadOnlyList<Member> Methods { get; }

    public JavaClass(byte[] data)
    {
        var reader = new Reader(data);
        if (reader.U32() != 0xcafebabe) throw new InvalidDataException("A script class has no class-file signature.");
        reader.Skip(4);
        int count = reader.U16();
        _pool = new object?[count];
        _tags = new byte[count];
        for (int index = 1; index < count; index++)
        {
            byte tag = reader.U8();
            _tags[index] = tag;
            switch (tag)
            {
                case 1: _pool[index] = Text(reader.Bytes(reader.U16())); break;
                case 3: _pool[index] = (int)reader.U32(); break;
                case 4: _pool[index] = BitConverter.Int32BitsToSingle((int)reader.U32()); break;
                // A double is kept as the float the game works in; a long is not used by the game's scripts.
                case 5: reader.Skip(8); index++; break;
                case 6: _pool[index] = (float)BitConverter.Int64BitsToDouble((long)reader.U64()); index++; break;
                case 7: case 8: _pool[index] = reader.U16(); break;
                case 9: case 10: case 11: case 12: _pool[index] = (reader.U16(), reader.U16()); break;
                default: throw new InvalidDataException($"A script class has an unknown constant (tag {tag}).");
            }
        }
        reader.Skip(2);
        Name = ClassName(reader.U16());
        int super = reader.U16();
        Super = super == 0 ? null : ClassName(super);
        reader.Skip(2 * reader.U16());
        Fields = Members(reader);
        Methods = Members(reader);
    }

    /// <summary>The method <paramref name="name"/> with <paramref name="descriptor"/>, declared by this class.</summary>
    public Member? Method(string name, string descriptor)
    {
        foreach (var method in Methods) if (method.Name == name && method.Descriptor == descriptor) return method;
        return null;
    }

    public int Tag(int index) => (uint)index < _tags.Length ? _tags[index] : 0;
    public string Utf8(int index) => _pool[index] as string ?? throw new InvalidDataException($"Constant {index} is not text.");
    public string ClassName(int index) => Utf8((int)_pool[index]!);
    public string String(int index) => Utf8((int)_pool[index]!);
    public int Integer(int index) => (int)_pool[index]!;
    public float Float(int index) => (float)_pool[index]!;

    public Reference MemberReference(int index)
    {
        var (owner, nameAndType) = ((int, int))_pool[index]!;
        var (name, descriptor) = ((int, int))_pool[nameAndType]!;
        return new(ClassName(owner), Utf8(name), Utf8(descriptor));
    }

    private List<Member> Members(Reader reader)
    {
        var members = new List<Member>();
        int count = reader.U16();
        for (int i = 0; i < count; i++)
        {
            int flags = reader.U16();
            string name = Utf8(reader.U16()), descriptor = Utf8(reader.U16());
            byte[]? code = null;
            int locals = 0;
            int attributes = reader.U16();
            for (int a = 0; a < attributes; a++)
            {
                string attribute = Utf8(reader.U16());
                var body = reader.Bytes((int)reader.U32());
                if (attribute != "Code") continue;
                var inner = new Reader(body);
                inner.Skip(2);
                locals = inner.U16();
                code = inner.Bytes((int)inner.U32());
            }
            members.Add(new(flags, name, descriptor, code, locals));
        }
        return members;
    }

    /// <summary>The pool's text: modified UTF-8 for names, the game's EUC-JP bytes for its messages (kept as Latin-1 code units, one per byte).</summary>
    private static string Text(byte[] bytes)
    {
        int length = bytes.Length;
        while (length > 0 && bytes[length - 1] == 0) length--;
        return Encoding.Latin1.GetString(bytes, 0, length);
    }

    private sealed class Reader(byte[] data)
    {
        private int _at;
        public byte U8() => data[_at++];
        public int U16() { int value = data[_at] << 8 | data[_at + 1]; _at += 2; return value; }
        public uint U32() { uint value = (uint)(data[_at] << 24 | data[_at + 1] << 16 | data[_at + 2] << 8 | data[_at + 3]); _at += 4; return value; }
        public ulong U64() { ulong value = (ulong)U32() << 32 | U32(); return value; }
        public void Skip(int count) => _at += count;
        public byte[] Bytes(int count) { var bytes = data[_at..(_at + count)]; _at += count; return bytes; }
    }
}
