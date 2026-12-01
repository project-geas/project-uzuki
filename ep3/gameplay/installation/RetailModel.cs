// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace Wol.Games.Saga3.Installation;

/// <summary>A decoded vertex from a retail <c>.pxy</c> VIF1 strip, including optional 4-bone skinning data.</summary>
public readonly record struct RetailVertex(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Uv,
    uint ColorRgba,
    Vector4 BoneWeights = default,
    uint BoneIndices = 0xffffffffu);

/// <summary>One decoded triangle-list surface belonging to a material slot of a <see cref="RetailModel"/>.</summary>
public sealed class RetailSurface
{
    public int MeshIndex { get; init; }
    public int MaterialIndex { get; init; }
    public int TextureBank { get; init; }
    public string MaterialName { get; init; } = "";
    public ulong Tex0 { get; init; }
    public RetailVertex[] Vertices { get; init; } = Array.Empty<RetailVertex>();
    public int[] Indices { get; init; } = Array.Empty<int>();
}

/// <summary>
/// Parses a Xenosaga Episode III <c>pxy\0</c> 3D model (<c>mdl/map/**/*.map</c>, <c>mdl/chr/**/*.chr</c>,
/// <c>mdl/wpn/**/*.wpn</c>) into backend-free triangle-list surfaces (<see cref="RetailSurface"/>).
/// </summary>
public sealed class RetailModel
{
    public string Name { get; }
    public float Version { get; }
    public IReadOnlyList<string> Materials { get; }
    public IReadOnlyList<RetailSurface> Surfaces { get; }
    public int TotalVertices { get; }
    public int TotalTriangles { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }

    private RetailModel(string name, float version, List<string> materials, List<RetailSurface> surfaces)
    {
        Name = name;
        Version = version;
        Materials = materials;
        Surfaces = surfaces;

        int verts = 0, tris = 0;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var s in surfaces)
        {
            verts += s.Vertices.Length;
            tris += s.Indices.Length / 3;
            foreach (var v in s.Vertices)
            {
                min = Vector3.Min(min, v.Position);
                max = Vector3.Max(max, v.Position);
            }
        }
        TotalVertices = verts;
        TotalTriangles = tris;
        BoundsMin = verts > 0 ? min : Vector3.Zero;
        BoundsMax = verts > 0 ? max : Vector3.Zero;
    }

    public static RetailModel Parse(byte[] pxy)
    {
        if (pxy.Length < 0x80 || pxy[0] != 'p' || pxy[1] != 'x' || pxy[2] != 'y' || pxy[3] != 0)
            throw new InvalidDataException("Not a valid retail 'pxy\\0' model.");

        float version = BitConverter.ToSingle(pxy, 0x04);
        string name = ReadCString(pxy, 0x10, 32);

        int meshCount = BitConverter.ToInt32(pxy, 0x34);
        int meshTableOffset = BitConverter.ToInt32(pxy, 0x3c);
        int materialCount = BitConverter.ToInt32(pxy, 0x50);
        int materialTableOffset = BitConverter.ToInt32(pxy, 0x58);
        int tableEnd = BitConverter.ToInt32(pxy, 0x40);
        if (BitConverter.ToInt32(pxy, 0x30) == 1 && tableEnd > meshTableOffset)
        {
            int totalEntries = (tableEnd - meshTableOffset) / 32;
            if (totalEntries > meshCount && totalEntries <= 256)
                meshCount = totalEntries;
        }

        var materials = new List<string>(Math.Max(0, materialCount));
        var materialBanks = new List<int>(Math.Max(0, materialCount));
        if (materialTableOffset > 0 && materialCount > 0)
        {
            for (int i = 0; i < materialCount; i++)
            {
                int off = materialTableOffset + i * 96;
                if (off + 40 > pxy.Length) break;
                materials.Add(ReadCString(pxy, off, 32));
                int bank = BitConverter.ToInt32(pxy, off + 36);
                materialBanks.Add(bank >= 0 && bank < 16 ? bank : 0);
            }
        }

        var surfaces = new List<RetailSurface>();
        if (meshTableOffset > 0 && meshCount > 0)
        {
            for (int m = 0; m < meshCount; m++)
            {
                int entryOff = meshTableOffset + m * 32;
                if (entryOff + 32 > pxy.Length) break;

                int vifOffset = BitConverter.ToInt32(pxy, entryOff);
                int qwords = BitConverter.ToInt32(pxy, entryOff + 4);
                int matIndex = BitConverter.ToInt32(pxy, entryOff + 12);
                int vifBytes = qwords * 16;

                if (vifOffset <= 0 || vifBytes <= 0 || vifOffset + vifBytes > pxy.Length) continue;

                var chunks = DecodeVifMesh(pxy, vifOffset, vifBytes);
                if (chunks.Count == 0) continue;

                string matName = matIndex >= 0 && matIndex < materials.Count ? materials[matIndex] : $"mat_{matIndex}";
                int texBank = matIndex >= 0 && matIndex < materialBanks.Count ? materialBanks[matIndex] : 0;
                foreach (var (verts, indices, tex0) in chunks)
                {
                    if (indices.Count == 0) continue;
                    surfaces.Add(new RetailSurface
                    {
                        MeshIndex = m,
                        MaterialIndex = matIndex,
                        TextureBank = texBank,
                        MaterialName = matName,
                        Tex0 = tex0,
                        Vertices = verts.ToArray(),
                        Indices = indices.ToArray(),
                    });
                }
            }
        }

        return new RetailModel(name, version, materials, surfaces);
    }

    private static List<(List<RetailVertex> Verts, List<int> Indices, ulong Tex0)> DecodeVifMesh(byte[] data, int start, int length)
    {
        var results = new List<(List<RetailVertex>, List<int>, ulong)>();
        var allVerts = new List<RetailVertex>();
        var allIndices = new List<int>();
        ulong activeTex0 = 0;

        // Active VU1 batch buffers
        Vector4[]? posU = null;
        Vector4[]? normV = null;
        float[]? vCoords = null;
        uint[]? colors = null;
        Vector4[]? boneWeights = null;
        uint[]? boneIndices = null;
        int batchVertexCount = 0;
        bool batchIsMaterial = false;

        int pos = start;
        int end = start + length;

        while (pos + 4 <= end)
        {
            uint word = BitConverter.ToUInt32(data, pos);
            int cmd = (int)((word >> 24) & 0x7f);
            int num = (int)((word >> 16) & 0xff);
            int imm = (int)(word & 0xffff);
            pos += 4;

            if (cmd == 0x00 || cmd == 0x01 || cmd == 0x10 || cmd == 0x11 || cmd == 0x13 || cmd == 0x14 || cmd == 0x15)
                continue;

            if (cmd == 0x20) // STMASK
            {
                pos += 4;
                continue;
            }

            if (cmd == 0x17) // MSCNT: flush current vertex strip
            {
                if (!batchIsMaterial && batchVertexCount >= 3 && posU != null)
                {
                    int baseVertex = allVerts.Count;
                    for (int i = 0; i < batchVertexCount; i++)
                    {
                        var p = posU[i];
                        var n = (normV != null && i < normV.Length)
                            ? new Vector3(normV[i].X, normV[i].Y, normV[i].Z)
                            : Vector3.UnitY;
                        float vCoord = (normV != null && i < normV.Length)
                            ? normV[i].W
                            : (vCoords != null && i < vCoords.Length ? vCoords[i] : 0f);
                        uint col = (colors != null && colors.Length > 0)
                            ? colors[Math.Min(i, colors.Length - 1)]
                            : 0x80808080u;
                        Vector4 bw = (boneWeights != null && i < boneWeights.Length) ? boneWeights[i] : Vector4.UnitX;
                        uint bi = (boneIndices != null && i < boneIndices.Length) ? boneIndices[i] : 0xffffffffu;
                        allVerts.Add(new RetailVertex(new Vector3(p.X, p.Y, p.Z), n, new Vector2(p.W, vCoord), col, bw, bi));
                    }

                    for (int i = 0; i + 2 < batchVertexCount; i++)
                    {
                        if ((i & 1) == 0)
                        {
                            allIndices.Add(baseVertex + i);
                            allIndices.Add(baseVertex + i + 1);
                            allIndices.Add(baseVertex + i + 2);
                        }
                        else
                        {
                            allIndices.Add(baseVertex + i + 2);
                            allIndices.Add(baseVertex + i + 1);
                            allIndices.Add(baseVertex + i);
                        }
                    }
                }

                posU = null;
                normV = null;
                vCoords = null;
                colors = null;
                boneWeights = null;
                boneIndices = null;
                batchVertexCount = 0;
                batchIsMaterial = false;
                continue;
            }

            if ((cmd & 0x60) == 0x60) // UNPACK
            {
                int vn = (cmd >> 2) & 3;
                int vl = cmd & 3;
                int comps = vn + 1;
                int bits = 32 >> vl;
                int rowBytes = (comps * bits + 7) / 8;
                int payloadBytes = ((num * rowBytes) + 3) & ~3;
                int addr = imm & 0x3ff;

                if (pos + payloadBytes > end) break;

                if (addr == 0 && comps == 4 && bits == 32 && num >= 1)
                {
                    uint h0 = BitConverter.ToUInt32(data, pos);
                    uint h1 = BitConverter.ToUInt32(data, pos + 4);
                    if ((h0 & 0x8000) != 0 && h1 != 0x4000)
                    {
                        int vCount = (int)(h0 & 0x7fff);
                        if (vCount >= 3)
                        {
                            batchIsMaterial = false;
                            batchVertexCount = vCount;
                            if (num >= vCount + 1)
                            {
                                posU = new Vector4[vCount];
                                for (int i = 0; i < vCount; i++)
                                    posU[i] = ReadVec4(data, pos + (1 + i) * 16);

                                if (num >= 2 * vCount + 1)
                                {
                                    normV = new Vector4[vCount];
                                    for (int i = 0; i < vCount; i++)
                                        normV[i] = ReadVec4(data, pos + (1 + vCount + i) * 16);
                                }
                            }
                        }
                    }
                    else
                    {
                        batchIsMaterial = true;
                        if (num >= 3)
                        {
                            ulong nextTex0 = BitConverter.ToUInt64(data, pos + 32);
                            if (nextTex0 != 0 && nextTex0 != activeTex0)
                            {
                                if (allIndices.Count > 0)
                                {
                                    results.Add((allVerts, allIndices, activeTex0));
                                    allVerts = new List<RetailVertex>();
                                    allIndices = new List<int>();
                                }
                                activeTex0 = nextTex0;
                            }
                        }
                    }
                }
                else if (!batchIsMaterial && batchVertexCount > 0)
                {
                    if (comps == 4 && bits == 16 && posU == null && num >= batchVertexCount)
                    {
                        // Skinned character V4_16 fixed-point positions (Q2.14 -> /16384f) & normals/UVs (Q4.12 -> /4096f, PS2 V flipped)
                        const float posScale = 1f / 16384f;
                        const float normScale = 1f / 4096f;
                        const float uvScale = 1f / 4096f;
                        posU = new Vector4[batchVertexCount];
                        for (int i = 0; i < batchVertexCount; i++)
                        {
                            int off = pos + i * 8;
                            posU[i] = new Vector4(
                                BitConverter.ToInt16(data, off) * posScale,
                                BitConverter.ToInt16(data, off + 2) * posScale,
                                BitConverter.ToInt16(data, off + 4) * posScale,
                                BitConverter.ToInt16(data, off + 6) * uvScale);
                        }
                        if (num >= 2 * batchVertexCount)
                        {
                            normV = new Vector4[batchVertexCount];
                            for (int i = 0; i < batchVertexCount; i++)
                            {
                                int off = pos + (batchVertexCount + i) * 8;
                                normV[i] = new Vector4(
                                    BitConverter.ToInt16(data, off) * normScale,
                                    BitConverter.ToInt16(data, off + 2) * normScale,
                                    BitConverter.ToInt16(data, off + 4) * normScale,
                                    -BitConverter.ToInt16(data, off + 6) * uvScale);
                            }
                        }
                    }
                    else if (comps == 1 && bits == 32 && num == batchVertexCount)
                    {
                        vCoords = new float[num];
                        for (int i = 0; i < num; i++)
                            vCoords[i] = BitConverter.ToSingle(data, pos + i * 4);
                    }
                    else if (comps == 4 && bits == 8 && num > 0 && colors == null)
                    {
                        colors = new uint[num];
                        for (int i = 0; i < num; i++)
                            colors[i] = BitConverter.ToUInt32(data, pos + i * 4);
                    }
                    else if (comps == 4 && bits == 8 && num == batchVertexCount && colors != null && boneIndices == null)
                    {
                        boneIndices = new uint[num];
                        for (int i = 0; i < num; i++)
                            boneIndices[i] = BitConverter.ToUInt32(data, pos + i * 4);
                    }
                    else if (comps == 4 && bits == 32 && num == batchVertexCount && normV == null)
                    {
                        normV = new Vector4[num];
                        for (int i = 0; i < num; i++)
                            normV[i] = ReadVec4(data, pos + i * 16);
                    }
                    else if (comps == 4 && bits == 32 && num == batchVertexCount && normV != null && boneWeights == null)
                    {
                        boneWeights = new Vector4[num];
                        for (int i = 0; i < num; i++)
                            boneWeights[i] = ReadVec4(data, pos + i * 16);
                    }
                    else if (comps == 2 && bits == 32 && num == batchVertexCount && normV != null && boneWeights == null)
                    {
                        boneWeights = new Vector4[num];
                        for (int i = 0; i < num; i++)
                            boneWeights[i] = new Vector4(BitConverter.ToSingle(data, pos + i * 8), BitConverter.ToSingle(data, pos + i * 8 + 4), 0f, 0f);
                    }
                }

                pos += payloadBytes;
            }
        }

        if (allIndices.Count > 0)
            results.Add((allVerts, allIndices, activeTex0));
        return results;
    }

    private static Vector4 ReadVec4(byte[] data, int offset) =>
        new(
            BitConverter.ToSingle(data, offset),
            BitConverter.ToSingle(data, offset + 4),
            BitConverter.ToSingle(data, offset + 8),
            BitConverter.ToSingle(data, offset + 12));

    private static string ReadCString(byte[] data, int offset, int maxLen)
    {
        int len = 0;
        while (len < maxLen && offset + len < data.Length && data[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(data, offset, len);
    }
}
