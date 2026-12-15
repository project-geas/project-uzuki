// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Wol.Engine.World;

namespace Wol.Games.Saga2.Installation;

/// <summary>One walkable triangle parsed from a retail field <c>.id</c> walkmesh.</summary>
public readonly record struct WalkTriangle(
    Vector3 A,
    Vector3 B,
    Vector3 C,
    int Neighbor0,
    int Neighbor1,
    int Neighbor2,
    int NormalIndex);

/// <summary>One trigger or camera zone triangle parsed from a retail field <c>.id</c> section (<c>0x02</c>, <c>0x06</c>, <c>0x07</c>, <c>0x0a</c>).</summary>
public readonly record struct IdZoneTriangle(
    byte SectionType,
    int ZoneId,
    Vector3 A,
    Vector3 B,
    Vector3 C);

/// <summary>
/// Parses a retail Xenosaga Episode II field <c>.id</c> container (<c>model/map/*.id</c>):
/// section table, walkable 3D triangle mesh, trigger/camera zone meshes, locators, bounding box,
/// point-in-walkmesh height sampling, and boundary clamping for live player/NPC field movement.
/// </summary>
public sealed class RetailWalkmesh
{
    public int Flags { get; }
    public int[] SectionOffsets { get; }
    public int TotalBytes { get; }
    public IReadOnlyList<WalkTriangle> Triangles { get; }
    public IReadOnlyList<Vector3> Locators { get; }
    public IReadOnlyList<IdZoneTriangle> TriggerZones { get; }
    public IReadOnlyList<IdZoneTriangle> CameraZones { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public Vector3 SpawnPoint { get; }

    private RetailWalkmesh(
        int flags,
        int[] sectionOffsets,
        int totalBytes,
        List<WalkTriangle> triangles,
        List<Vector3> locators,
        List<IdZoneTriangle> triggerZones,
        List<IdZoneTriangle> cameraZones)
    {
        Flags = flags;
        SectionOffsets = sectionOffsets;
        TotalBytes = totalBytes;
        Triangles = triangles;
        Locators = locators;
        TriggerZones = triggerZones;
        CameraZones = cameraZones;

        if (triangles.Count > 0)
        {
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            foreach (var t in triangles)
            {
                min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C)));
                max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C)));
            }
            BoundsMin = min;
            BoundsMax = max;
            var first = triangles[0];
            SpawnPoint = (first.A + first.B + first.C) / 3f;
        }
        else
        {
            BoundsMin = Vector3.Zero;
            BoundsMax = Vector3.Zero;
            SpawnPoint = Vector3.Zero;
        }
    }

    public static RetailWalkmesh Parse(byte[] data)
    {
        if (data.Length < 44)
            throw new InvalidDataException("Field '.id' container is truncated.");

        int flags = BitConverter.ToInt32(data, 0);
        int sectionCount = Math.Clamp((flags >> 8) & 0xff, 1, 10);
        var offsets = new int[sectionCount];
        for (int i = 0; i < sectionCount; i++)
            offsets[i] = BitConverter.ToInt32(data, 4 + i * 4);

        var triangles = new List<WalkTriangle>();
        if (sectionCount > 0)
        {
            int sec0 = offsets[0];
            if (sec0 >= 8 && sec0 + 8 <= data.Length)
            {
                int sec0Header = BitConverter.ToInt32(data, sec0);
                int meshCount = Math.Clamp((sec0Header >> 16) & 0xff, 1, 16);
                for (int m = 0; m < meshCount; m++)
                {
                    int ptrOff = sec0 + 4 + m * 4;
                    if (ptrOff + 4 > data.Length) break;
                    int meshHeader = BitConverter.ToInt32(data, ptrOff);
                    if (meshHeader < 0x20 || meshHeader + 16 > data.Length) continue;

                    int triCount = BitConverter.ToUInt16(data, meshHeader);
                    int vertOff = BitConverter.ToInt32(data, meshHeader + 4);
                    int normOff = BitConverter.ToInt32(data, meshHeader + 8);
                    int triStart = meshHeader + 16;

                    if (triCount <= 0 || vertOff <= triStart || vertOff >= data.Length || triStart + triCount * 16 > vertOff)
                        continue;

                    int vertBytes = (normOff > vertOff && normOff <= data.Length ? normOff : data.Length) - vertOff;
                    int vertCount = vertBytes / 16;
                    var verts = new Vector3[vertCount];
                    for (int v = 0; v < vertCount; v++)
                    {
                        int o = vertOff + v * 16;
                        verts[v] = new Vector3(
                            BitConverter.ToSingle(data, o),
                            BitConverter.ToSingle(data, o + 4),
                            BitConverter.ToSingle(data, o + 8));
                    }

                    for (int i = 0; i < triCount; i++)
                    {
                        int o = triStart + i * 16;
                        // Offset +0 is the retail surface/footstep material ID (e.g. 1=pavement, 3=concrete, 4=metal deck).
                        int n0 = BitConverter.ToUInt16(data, o + 2);
                        int n1 = BitConverter.ToUInt16(data, o + 4);
                        int n2 = BitConverter.ToUInt16(data, o + 6);
                        int v0 = BitConverter.ToUInt16(data, o + 8);
                        int v1 = BitConverter.ToUInt16(data, o + 10);
                        int v2 = BitConverter.ToUInt16(data, o + 12);
                        int normIdx = BitConverter.ToUInt16(data, o + 14);
                        if (v0 < vertCount && v1 < vertCount && v2 < vertCount && v0 != v1 && v1 != v2 && v0 != v2)
                        {
                            triangles.Add(new WalkTriangle(
                                verts[v0], verts[v1], verts[v2],
                                n0 == 0xffff ? -1 : n0,
                                n1 == 0xffff ? -1 : n1,
                                n2 == 0xffff ? -1 : n2,
                                normIdx));
                        }
                    }
                }
            }
        }

        var locators = new List<Vector3>();
        var triggerZones = new List<IdZoneTriangle>();
        var cameraZones = new List<IdZoneTriangle>();
        for (int s = 1; s < sectionCount; s++)
        {
            int secOff = offsets[s];
            if (secOff < 8 || secOff + 0x20 > data.Length) continue;
            byte secType = (byte)((BitConverter.ToInt32(data, secOff) >> 8) & 0xff);
            int hdr = BitConverter.ToInt32(data, secOff + 4);
            if (hdr < 0x20 || hdr + 16 > data.Length) continue;

            if (secType == 0x03 && hdr + 0x20 <= data.Length)
            {
                int locCount = Math.Clamp(BitConverter.ToInt32(data, hdr), 0, 64);
                int vecBase = hdr + 0x20;
                for (int l = 0; l < locCount && vecBase + l * 16 + 12 <= data.Length; l++)
                {
                    float lx = BitConverter.ToSingle(data, vecBase + l * 16);
                    float ly = BitConverter.ToSingle(data, vecBase + l * 16 + 4);
                    float lz = BitConverter.ToSingle(data, vecBase + l * 16 + 8);
                    if (float.IsFinite(lx) && float.IsFinite(ly) && float.IsFinite(lz) &&
                        MathF.Abs(lx) < 1e4f && MathF.Abs(ly) < 1e4f && MathF.Abs(lz) < 1e4f)
                    {
                        var pt = new Vector3(lx, ly, lz);
                        if (pt.LengthSquared() > 1e-3f) locators.Add(pt);
                    }
                }
            }
            else if (secType is 0x02 or 0x06 or 0x07 or 0x0a)
            {
                var target = secType == 0x0a ? cameraZones : triggerZones;
                ParseZoneMesh(data, hdr, secType, target);
            }
        }

        return new RetailWalkmesh(flags, offsets, data.Length, triangles, locators, triggerZones, cameraZones);
    }

    private static void ParseZoneMesh(byte[] data, int meshHeader, byte secType, List<IdZoneTriangle> output)
    {
        int triCount = BitConverter.ToUInt16(data, meshHeader);
        int vertOff = BitConverter.ToInt32(data, meshHeader + 4);
        int normOff = BitConverter.ToInt32(data, meshHeader + 8);
        int triStart = meshHeader + 16;
        if (triCount <= 0 || vertOff <= triStart || vertOff >= data.Length || triStart + triCount * 16 > vertOff)
            return;

        int vertBytes = (normOff > vertOff && normOff <= data.Length ? normOff : data.Length) - vertOff;
        int vertCount = vertBytes / 16;
        if (vertCount <= 0) return;

        var verts = new Vector3[vertCount];
        for (int v = 0; v < vertCount; v++)
        {
            int o = vertOff + v * 16;
            verts[v] = new Vector3(
                BitConverter.ToSingle(data, o),
                BitConverter.ToSingle(data, o + 4),
                BitConverter.ToSingle(data, o + 8));
        }

        for (int i = 0; i < triCount; i++)
        {
            int o = triStart + i * 16;
            int zoneId = BitConverter.ToUInt16(data, o);
            int v0 = BitConverter.ToUInt16(data, o + 8);
            int v1 = BitConverter.ToUInt16(data, o + 10);
            int v2 = BitConverter.ToUInt16(data, o + 12);
            if (v0 < vertCount && v1 < vertCount && v2 < vertCount)
                output.Add(new IdZoneTriangle(secType, zoneId, verts[v0], verts[v1], verts[v2]));
        }
    }

    /// <summary>Tests whether horizontal position (x, z) lies inside a trigger or camera zone triangle.</summary>
    public static bool TrySampleZone(IReadOnlyList<IdZoneTriangle> zones, float x, float z, out byte sectionType, out int zoneId)
    {
        for (int i = 0; i < zones.Count; i++)
        {
            var t = zones[i];
            if (TryBarycentricXZ(x, z, t.A, t.B, t.C, out _, out _, out _))
            {
                sectionType = t.SectionType;
                zoneId = t.ZoneId;
                return true;
            }
        }
        sectionType = 0;
        zoneId = -1;
        return false;
    }

    /// <summary>Samples the walkmesh Y height at horizontal position (x, z), returning true if inside a walkable triangle.</summary>
    public bool TrySampleHeight(float x, float z, out float y)
    {
        for (int i = 0; i < Triangles.Count; i++)
        {
            var t = Triangles[i];
            if (TryBarycentricXZ(x, z, t.A, t.B, t.C, out float u, out float v, out float w))
            {
                y = u * t.A.Y + v * t.B.Y + w * t.C.Y;
                return true;
            }
        }
        y = 0f;
        return false;
    }

    /// <summary>
    /// Clamps a desired move from <paramref name="from"/> to <paramref name="desired"/> against the walkable surface,
    /// snapping Y to the triangle plane or sliding back to the closest point inside the walkmesh.
    /// </summary>
    public Vector3 ClampMove(Vector3 from, Vector3 desired)
    {
        if (Triangles.Count == 0) return desired;
        if (TrySampleHeight(desired.X, desired.Z, out float y))
            return new Vector3(desired.X, y, desired.Z);
        if (TrySampleHeight(desired.X, from.Z, out float yx))
            return new Vector3(desired.X, yx, from.Z);
        if (TrySampleHeight(from.X, desired.Z, out float yz))
            return new Vector3(from.X, yz, desired.Z);
        return from;
    }

    /// <summary>Converts this <c>.id</c> walkmesh into a <c>wol-engine</c> <see cref="PortableWalkLayer"/>.</summary>
    public PortableWalkLayer ToPortableWalkLayer(float worldScale = 1f)
    {
        var verts = new Vector3[Triangles.Count * 3];
        var tris = new PortableWalkTriangle[Triangles.Count];
        for (int i = 0; i < Triangles.Count; i++)
        {
            var t = Triangles[i];
            int b = i * 3;
            verts[b] = t.A * worldScale;
            verts[b + 1] = t.B * worldScale;
            verts[b + 2] = t.C * worldScale;
            tris[i] = new PortableWalkTriangle(b, b + 1, b + 2, t.Neighbor0, t.Neighbor1, t.Neighbor2, true, t.NormalIndex);
        }
        return new PortableWalkLayer { Vertices = verts, Triangles = tris };
    }

    private static bool TryBarycentricXZ(float px, float pz, Vector3 a, Vector3 b, Vector3 c, out float u, out float v, out float w)
    {
        float v0x = b.X - a.X, v0z = b.Z - a.Z;
        float v1x = c.X - a.X, v1z = c.Z - a.Z;
        float v2x = px - a.X, v2z = pz - a.Z;
        float denom = v0x * v1z - v1x * v0z;
        if (MathF.Abs(denom) < 1e-6f) { u = v = w = 0f; return false; }
        float inv = 1f / denom;
        v = (v2x * v1z - v1x * v2z) * inv;
        w = (v0x * v2z - v2x * v0z) * inv;
        u = 1f - v - w;
        const float Eps = -1e-4f;
        return u >= Eps && v >= Eps && w >= Eps;
    }
}
