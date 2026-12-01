// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Wol.Games.Saga3.Installation;

/// <summary>One joint transform record decoded from a retail <c>XHR </c> skeleton.</summary>
public readonly record struct RetailJointRecord(int Index, int ParentIndex, Vector3 Position, Vector3 Rotation, Vector3 Scale);

/// <summary>
/// Parses a Xenosaga Episode III <c>XHR </c> character skeleton hierarchy (<c>XpPack.Get("xhr")</c>):
/// version, total node count, joint count, transform/name table offsets, and 96-byte joint transform records.
/// </summary>
public sealed class RetailSkeleton
{
    public float Version { get; }
    public int FileSize { get; }
    public int NodeCount { get; }
    public int JointCount { get; }
    public int ExtraNodeCount { get; }
    public int TransformTableOffset { get; }
    public int NameTableOffset { get; }
    public IReadOnlyList<RetailJointRecord> ExtraJoints { get; }

    private RetailSkeleton(
        float version,
        int fileSize,
        int nodeCount,
        int jointCount,
        int extraNodeCount,
        int transformOffset,
        int nameOffset,
        List<RetailJointRecord> extraJoints)
    {
        Version = version;
        FileSize = fileSize;
        NodeCount = nodeCount;
        JointCount = jointCount;
        ExtraNodeCount = extraNodeCount;
        TransformTableOffset = transformOffset;
        NameTableOffset = nameOffset;
        ExtraJoints = extraJoints;
    }

    public static RetailSkeleton Parse(byte[] data)
    {
        if (data.Length < 0x40 || data[0] != 'X' || data[1] != 'H' || data[2] != 'R' || data[3] != ' ')
            throw new InvalidDataException("Not a valid retail 'XHR ' skeleton.");

        float version = BitConverter.ToSingle(data, 0x04);
        int fileSize = BitConverter.ToInt32(data, 0x08);
        int nodeCount = BitConverter.ToInt32(data, 0x0c);
        int jointCount = BitConverter.ToInt32(data, 0x10);
        int extraCount = BitConverter.ToInt32(data, 0x1c);
        int transformOff = BitConverter.ToInt32(data, 0x28);
        int nameOff = BitConverter.ToInt32(data, 0x34);

        var extraJoints = new List<RetailJointRecord>(Math.Max(0, extraCount));
        if (transformOff > 0 && extraCount > 0)
        {
            for (int i = 0; i < extraCount; i++)
            {
                int off = transformOff + i * 96;
                if (off + 48 > data.Length) break;
                int parent = BitConverter.ToInt32(data, off);
                var pos = new Vector3(
                    BitConverter.ToSingle(data, off + 4),
                    BitConverter.ToSingle(data, off + 8),
                    BitConverter.ToSingle(data, off + 12));
                var rot = new Vector3(
                    BitConverter.ToSingle(data, off + 16),
                    BitConverter.ToSingle(data, off + 20),
                    BitConverter.ToSingle(data, off + 24));
                var scale = new Vector3(
                    BitConverter.ToSingle(data, off + 40),
                    BitConverter.ToSingle(data, off + 44),
                    BitConverter.ToSingle(data, off + 48));
                extraJoints.Add(new RetailJointRecord(i, parent, pos, rot, scale));
            }
        }

        return new RetailSkeleton(version, fileSize, nodeCount, jointCount, extraCount, transformOff, nameOff, extraJoints);
    }
}
