// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Wol.Games.Saga3.Installation;

/// <summary>One walkable floor triangle in a retail field <c>.id</c> walkmesh.</summary>
public readonly record struct WalkmeshTriangle(int V0, int V1, int V2, int Adj0, int Adj1, int Adj2, int Flags);

/// <summary>A door or event trigger zone parsed from <c>.id</c> sections (<c>type 0x02</c> door, <c>0x04</c> event).</summary>
public readonly record struct FieldTriggerZone(int SectionType, int ZoneIndex, Vector3 Center, float Radius);

/// <summary>A point locator parsed from <c>.id</c> section (<c>type 0x03</c>) used for props, NPCs, or save points.</summary>
public readonly record struct FieldPointLocator(int Index, Vector3 Position);

/// <summary>A camera trigger volume parsed from <c>.id</c> section (<c>type 0x06</c> / <c>0x07</c>).</summary>
public readonly record struct FieldCameraZone(int SectionType, int ZoneIndex, Vector3 Center, float Radius);

/// <summary>
/// Parses a retail field <c>.id</c> container (<c>XpPack.Get("id")</c>): header table, walkmesh vertices,
/// triangle adjacency records, trigger zones, point locators, camera zones, and barycentric floor-height sampling
/// (<see cref="SampleFloorY"/>).
/// </summary>
public sealed class RetailWalkmesh
{
    public int Flags { get; }
    public int[] SectionOffsets { get; }
    public int TotalBytes { get; }
    public Vector3[] Vertices { get; }
    public WalkmeshTriangle[] Triangles { get; }
    public FieldTriggerZone[] Triggers { get; }
    public FieldPointLocator[] Locators { get; }
    public FieldCameraZone[] CameraZones { get; }

    private RetailWalkmesh(
        int flags,
        int[] sectionOffsets,
        int totalBytes,
        Vector3[] vertices,
        WalkmeshTriangle[] triangles,
        FieldTriggerZone[] triggers,
        FieldPointLocator[] locators,
        FieldCameraZone[] cameraZones)
    {
        Flags = flags;
        SectionOffsets = sectionOffsets;
        TotalBytes = totalBytes;
        Vertices = vertices;
        Triangles = triangles;
        Triggers = triggers;
        Locators = locators;
        CameraZones = cameraZones;
    }

    public static RetailWalkmesh Parse(byte[] data)
    {
        if (data.Length < 44)
            throw new InvalidDataException("Field '.id' container is truncated.");

        int flags = BitConverter.ToInt32(data, 0);
        var offsets = new int[10];
        for (int i = 0; i < offsets.Length; i++)
            offsets[i] = BitConverter.ToInt32(data, 4 + i * 4);

        var vertices = Array.Empty<Vector3>();
        var triangles = Array.Empty<WalkmeshTriangle>();

        int s0 = offsets[0];
        if (s0 >= 44 && s0 + 0x24 <= data.Length)
        {
            int triCount = BitConverter.ToUInt16(data, s0 + 0x14);
            int vertRel = BitConverter.ToInt32(data, s0 + 0x18);
            int vertEndRel = BitConverter.ToInt32(data, s0 + 0x1c);

            int vertStart = s0 + vertRel;
            int vertEnd = s0 + vertEndRel;
            if (vertRel > 0x24 && vertEnd > vertStart && vertEnd <= data.Length)
            {
                int vertCount = (vertEnd - vertStart) / 16;
                vertices = new Vector3[vertCount];
                for (int i = 0; i < vertCount; i++)
                {
                    int off = vertStart + i * 16;
                    vertices[i] = new Vector3(
                        BitConverter.ToSingle(data, off + 4),
                        BitConverter.ToSingle(data, off + 8),
                        BitConverter.ToSingle(data, off + 12));
                }

                int triStart = s0 + 0x24;
                if (triCount > 0 && triStart + triCount * 16 <= vertStart)
                {
                    triangles = new WalkmeshTriangle[triCount];
                    for (int i = 0; i < triCount; i++)
                    {
                        int off = triStart + i * 16;
                        triangles[i] = new WalkmeshTriangle(
                            BitConverter.ToUInt16(data, off + 8),
                            BitConverter.ToUInt16(data, off + 10),
                            BitConverter.ToUInt16(data, off + 12),
                            BitConverter.ToUInt16(data, off + 2),
                            BitConverter.ToUInt16(data, off + 4),
                            BitConverter.ToUInt16(data, off + 6),
                            BitConverter.ToUInt16(data, off));
                    }
                }
            }
        }

        // Parse door (0x02), point locators (0x03), event triggers (0x04), and camera zones (0x06/0x07)
        var triggers = new List<FieldTriggerZone>();
        var locators = new List<FieldPointLocator>();
        var cameraZones = new List<FieldCameraZone>();
        for (int s = 1; s < offsets.Length; s++)
        {
            int secOff = offsets[s];
            if (secOff < 44 || secOff + 16 > data.Length) continue;
            byte secType = data[secOff + 1];
            byte subCount = data[secOff + 2];
            if (subCount == 0) continue;

            if (secType == 0x03)
            {
                for (int z = 0; z < subCount; z++)
                {
                    int entryOff = secOff + 16 + z * 16;
                    if (entryOff + 16 > data.Length) break;
                    float px = BitConverter.ToSingle(data, entryOff + 4);
                    float py = BitConverter.ToSingle(data, entryOff + 8);
                    float pz = BitConverter.ToSingle(data, entryOff + 12);
                    if (float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz) &&
                        MathF.Abs(px) < 10000f && MathF.Abs(py) < 10000f && MathF.Abs(pz) < 10000f)
                    {
                        locators.Add(new FieldPointLocator(z, new Vector3(px, py, pz)));
                    }
                }
                continue;
            }

            if (secType is not (0x02 or 0x04 or 0x06 or 0x07)) continue;

            for (int z = 0; z < subCount; z++)
            {
                int ptrOff = secOff + 4 + z * 4;
                if (ptrOff + 4 > data.Length) break;
                int subOff = BitConverter.ToInt32(data, ptrOff);
                if (subOff < secOff || subOff + 16 > data.Length) continue;

                int vStart = BitConverter.ToInt32(data, subOff + 4);
                int vEnd = BitConverter.ToInt32(data, subOff + 8);
                if (vStart <= subOff || vEnd <= vStart || vEnd > data.Length) continue;

                int vCount = (vEnd - vStart) / 16;
                if (vCount <= 0) continue;

                var sum = Vector3.Zero;
                var pts = new Vector3[vCount];
                for (int i = 0; i < vCount; i++)
                {
                    int off = vStart + i * 16;
                    pts[i] = new Vector3(
                        BitConverter.ToSingle(data, off + 4),
                        BitConverter.ToSingle(data, off + 8),
                        BitConverter.ToSingle(data, off + 12));
                    sum += pts[i];
                }
                var center = sum / vCount;
                float radius = 1.5f;
                foreach (var p in pts)
                    radius = MathF.Max(radius, Vector2.Distance(new Vector2(p.X, p.Z), new Vector2(center.X, center.Z)));

                if (secType is 0x02 or 0x04)
                    triggers.Add(new FieldTriggerZone(secType, z, center, radius));
                else
                    cameraZones.Add(new FieldCameraZone(secType, z, center, radius));
            }
        }

        return new RetailWalkmesh(flags, offsets, data.Length, vertices, triangles, triggers.ToArray(), locators.ToArray(), cameraZones.ToArray());
    }

    public Vector3 SpawnPoint()
    {
        if (Triangles.Length == 0 || Vertices.Length == 0) return Vector3.Zero;
        var t = Triangles[0];
        if (t.V0 >= Vertices.Length || t.V1 >= Vertices.Length || t.V2 >= Vertices.Length) return Vector3.Zero;
        return (Vertices[t.V0] + Vertices[t.V1] + Vertices[t.V2]) / 3f;
    }

    public FieldTriggerZone? FindTriggerAt(float x, float z)
    {
        for (int i = 0; i < Triggers.Length; i++)
        {
            var zone = Triggers[i];
            float dx = x - zone.Center.X;
            float dz = z - zone.Center.Z;
            if (dx * dx + dz * dz <= zone.Radius * zone.Radius)
                return zone;
        }
        return null;
    }

    public bool SampleFloorY(float x, float z, out float y)
    {
        y = 0f;
        for (int i = 0; i < Triangles.Length; i++)
        {
            var t = Triangles[i];
            if (t.V0 >= Vertices.Length || t.V1 >= Vertices.Length || t.V2 >= Vertices.Length) continue;
            var a = Vertices[t.V0];
            var b = Vertices[t.V1];
            var c = Vertices[t.V2];

            float denom = (b.Z - c.Z) * (a.X - c.X) + (c.X - b.X) * (a.Z - c.Z);
            if (MathF.Abs(denom) < 1e-6f) continue;

            float w0 = ((b.Z - c.Z) * (x - c.X) + (c.X - b.X) * (z - c.Z)) / denom;
            float w1 = ((c.Z - a.Z) * (x - c.X) + (a.X - c.X) * (z - c.Z)) / denom;
            float w2 = 1f - w0 - w1;

            if (w0 >= -1e-4f && w1 >= -1e-4f && w2 >= -1e-4f)
            {
                y = w0 * a.Y + w1 * b.Y + w2 * c.Y;
                return true;
            }
        }
        return false;
    }
}
