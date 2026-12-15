// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using Wol.Engine.World;

namespace Wol.Games.Saga2.Installation;

/// <summary>One bone/joint entry parsed from a retail <c>XHR </c> skeleton with exact parent index and bind pose.</summary>
public readonly record struct SkeletonJoint(
    int Index,
    int Parent,
    string Name,
    Vector3 Translation,
    Vector3 Rotation,
    Vector3 JointOrient,
    Vector3 Scale);

/// <summary>
/// Parses a Xenosaga Episode II <c>XHR </c> character skeleton hierarchy (<c>model/**/*.xhr</c>):
/// version, node/joint counts, exact parent hierarchy (64-byte root/pelvis transform nodes at <c>0x70</c>/<c>0xb0</c>
/// followed by 80-byte joint records with <c>jointOrient</c> at <c>0xf0 + (i-2)*0x50</c>), and world inverse-bind matrices.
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
    public IReadOnlyList<SkeletonJoint> Joints { get; }

    private RetailSkeleton(float version, int fileSize, int nodeCount, int jointCount, int extraCount, int transformOffset, int nameOffset, List<SkeletonJoint> joints)
    {
        Version = version;
        FileSize = fileSize;
        NodeCount = nodeCount;
        JointCount = jointCount;
        ExtraNodeCount = extraCount;
        TransformTableOffset = transformOffset;
        NameTableOffset = nameOffset;
        Joints = joints;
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

        var joints = new List<SkeletonJoint>(Math.Max(0, jointCount));
        int count = Math.Clamp(jointCount, 0, Math.Max(0, nodeCount));
        for (int i = 0; i < count; i++)
        {
            bool hasJointOrient = i >= 2;
            int recOff = hasJointOrient ? 0x0f0 + (i - 2) * 0x50 : 0x070 + i * 0x40;
            int recSize = hasJointOrient ? 0x50 : 0x40;
            if (recOff + recSize > data.Length) break;

            int rawParent = BitConverter.ToInt32(data, recOff);
            int parent = (i == 0 || rawParent < 0 || rawParent >= i) ? -1 : rawParent;

            var t = ReadVec3(data, recOff + 0x04, 0f);
            // In XHR joint records (i >= 2): +0x10 is permanent JointOrient, +0x1c is animated RestRotation.
            var jo = hasJointOrient ? ReadVec3(data, recOff + 0x10, 0f) : Vector3.Zero;
            var r = ReadVec3(data, recOff + (hasJointOrient ? 0x1c : 0x10), 0f);
            var s = ReadVec3(data, recOff + (hasJointOrient ? 0x28 : 0x1c), 1f);
            string name = ExtractAsciiToken(data, recOff + (hasJointOrient ? 0x34 : 0x28), 20);
            if (name.Length == 0) name = $"bone_{i}";

            joints.Add(new SkeletonJoint(i, parent, name, t, r, jo, s));
        }

        return new RetailSkeleton(version, fileSize, nodeCount, jointCount, extraCount, transformOff, nameOff, joints);
    }

    /// <summary>
    /// Converts this <c>XHR </c> skeleton into <c>wol-engine</c> <see cref="PortableBoneRest"/> entries with exact
    /// parent indices and hierarchical world inverse-bind matrices.
    /// </summary>
    public PortableBoneRest[] ToPortableBoneRests(float worldScale = 1.0f)
    {
        var rests = new PortableBoneRest[Joints.Count];
        var worldBinds = new Matrix4x4[Joints.Count];
        for (int i = 0; i < Joints.Count; i++)
        {
            var j = Joints[i];
            var s = new Vector3(
                MathF.Abs(j.Scale.X) < 1e-3f ? 1f : j.Scale.X,
                MathF.Abs(j.Scale.Y) < 1e-3f ? 1f : j.Scale.Y,
                MathF.Abs(j.Scale.Z) < 1e-3f ? 1f : j.Scale.Z);
            var rot = Matrix4x4.CreateRotationX(j.Rotation.X) * Matrix4x4.CreateRotationY(j.Rotation.Y) * Matrix4x4.CreateRotationZ(j.Rotation.Z);
            var orient = Matrix4x4.CreateRotationX(j.JointOrient.X) * Matrix4x4.CreateRotationY(j.JointOrient.Y) * Matrix4x4.CreateRotationZ(j.JointOrient.Z);
            var local = Matrix4x4.CreateScale(s) * rot * orient * Matrix4x4.CreateTranslation(j.Translation * worldScale);
            var world = j.Parent >= 0 && j.Parent < i ? local * worldBinds[j.Parent] : local;
            worldBinds[i] = world;
            if (!Matrix4x4.Invert(world, out var invBind)) invBind = Matrix4x4.Identity;
            rests[i] = new PortableBoneRest($"bone_{i}", j.Parent, local, invBind);
        }
        return rests;
    }

    private static Vector3 ReadVec3(byte[] data, int offset, float fallback) =>
        new(
            Sanitize(BitConverter.ToSingle(data, offset), fallback),
            Sanitize(BitConverter.ToSingle(data, offset + 4), fallback),
            Sanitize(BitConverter.ToSingle(data, offset + 8), fallback));

    private static float Sanitize(float v, float fallback = 0f) =>
        float.IsFinite(v) && MathF.Abs(v) < 1e4f ? v : fallback;

    private static string ExtractAsciiToken(byte[] data, int offset, int maxLen)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < maxLen && offset + i < data.Length; i++)
        {
            byte b = data[offset + i];
            if (b == 0) break;
            if (b >= 0x20 && b < 0x7f) sb.Append((char)b);
        }
        return sb.ToString();
    }
}
