// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga2.Installation;

/// <summary>A decoded vertex from a retail <c>.pxy</c> VIF1 strip, including up to 4 bone influences.</summary>
public readonly record struct RetailVertex(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Uv,
    uint ColorRgba,
    int Bone0 = 0,
    int Bone1 = 0,
    int Bone2 = 0,
    int Bone3 = 0,
    float Weight0 = 1f,
    float Weight1 = 0f,
    float Weight2 = 0f,
    float Weight3 = 0f,
    bool HasSkin = false);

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
/// Parses a Xenosaga Episode II <c>pxy\0</c> 3D model (<c>model/map/*.pxy</c>, <c>model/chr/*.pxy</c>)
/// into backend-free triangle-list surfaces (<see cref="RetailSurface"/>).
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

        int objectCount = BitConverter.ToInt32(pxy, 0x34);
        int meshTableOffset = BitConverter.ToInt32(pxy, 0x3c);
        int drawTableOffset = BitConverter.ToInt32(pxy, 0x40);
        int materialCount = BitConverter.ToInt32(pxy, 0x50);
        int materialTableOffset = BitConverter.ToInt32(pxy, 0x58);
        int boneCount = BitConverter.ToInt32(pxy, 0x5c);
        int invBindOffset = BitConverter.ToInt32(pxy, 0x64);
        int paletteTableOffset = BitConverter.ToInt32(pxy, 0x6c);

        // 0x34 is the object/group count; the 32-byte mesh entry table between 0x3c and 0x40 holds all render meshes
        // (for multi-material maps, materialCount / (drawTableOffset - meshTableOffset) / 32 can be 3x-30x larger than objectCount).
        int meshCount = objectCount;
        if (drawTableOffset > meshTableOffset && meshTableOffset > 0 && drawTableOffset <= pxy.Length)
        {
            int tableEntries = (drawTableOffset - meshTableOffset) / 32;
            if (tableEntries > meshCount && tableEntries <= 4096)
                meshCount = tableEntries;
        }

        int[]? pxyToXhr = BuildPxyToXhrMap(pxy, boneCount, invBindOffset);

        var materials = new List<string>(Math.Max(0, materialCount));
        if (materialTableOffset > 0 && materialCount > 0)
        {
            for (int i = 0; i < materialCount; i++)
            {
                int off = materialTableOffset + i * 96;
                if (off + 32 > pxy.Length) break;
                materials.Add(ReadCString(pxy, off, 32));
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

                ReadOnlySpan<byte> meshPalette = default;
                // PS2 VIF1 stores bone indices as (index * 4) in a single byte (0..252, 0xFF = unused).
                // Models with <= 63 bones address pxyBone directly; models with >= 64 bones index the per-mesh palette at off6c.
                if (boneCount > 63 && paletteTableOffset > 0)
                {
                    int objIdx = Math.Min(m, Math.Max(0, objectCount - 1));
                    if (drawTableOffset > 0 && drawTableOffset + m * 96 + 20 <= pxy.Length)
                    {
                        int candidate = BitConverter.ToInt32(pxy, drawTableOffset + m * 96 + 16);
                        if (candidate >= 0 && candidate < objectCount) objIdx = candidate;
                    }
                    int palOff = paletteTableOffset + objIdx * 112 + 48;
                    if (palOff >= 0 && palOff + 64 <= pxy.Length)
                        meshPalette = pxy.AsSpan(palOff, 64);
                }

                int texBank = 0;
                if (drawTableOffset > 0 && drawTableOffset + m * 96 + 12 <= pxy.Length)
                {
                    int candidateBank = BitConverter.ToInt32(pxy, drawTableOffset + m * 96 + 8);
                    if (candidateBank >= 0 && candidateBank < 16) texBank = candidateBank;
                }

                var buckets = DecodeVifMesh(pxy, vifOffset, vifBytes, meshPalette, pxyToXhr);
                string matName = matIndex >= 0 && matIndex < materials.Count ? materials[matIndex] : $"mat_{matIndex}";
                foreach (var (tex0, bucket) in buckets)
                {
                    if (bucket.Indices.Count == 0) continue;
                    surfaces.Add(new RetailSurface
                    {
                        MeshIndex = m,
                        MaterialIndex = matIndex,
                        TextureBank = texBank,
                        MaterialName = matName,
                        Tex0 = tex0,
                        Vertices = bucket.Verts.ToArray(),
                        Indices = bucket.Indices.ToArray(),
                    });
                }
            }
        }

        return new RetailModel(name, version, materials, surfaces);
    }

    private static List<(ulong Tex0, (List<RetailVertex> Verts, List<int> Indices) Bucket)> DecodeVifMesh(
        byte[] data,
        int start,
        int length,
        ReadOnlySpan<byte> meshPalette,
        int[]? pxyToXhr)
    {
        var buckets = new Dictionary<ulong, (List<RetailVertex> Verts, List<int> Indices)>();
        var order = new List<ulong>();
        ulong activeTex0 = 0;

        (List<RetailVertex> Verts, List<int> Indices) GetBucket(ulong tex0)
        {
            if (!buckets.TryGetValue(tex0, out var b))
            {
                b = (new List<RetailVertex>(), new List<int>());
                buckets[tex0] = b;
                order.Add(tex0);
            }
            return b;
        }

        Vector4[]? posU = null;
        Vector4[]? normV = null;
        float[]? vCoords = null;
        uint[]? colors = null;
        Vector4[]? skinWeights = null;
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

            if (cmd == 0x20)
            {
                pos += 4;
                continue;
            }

            if (cmd == 0x17)
            {
                if (!batchIsMaterial && batchVertexCount >= 3 && posU != null)
                {
                    var (allVerts, allIndices) = GetBucket(activeTex0);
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
                        int b0 = 0, b1 = 0, b2 = 0, b3 = 0;
                        float w0 = 1f, w1 = 0f, w2 = 0f, w3 = 0f;
                        bool hasSkin = false;
                        if (skinWeights != null && boneIndices != null && i < skinWeights.Length && i < boneIndices.Length)
                        {
                            uint packed = boneIndices[i];
                            byte rb0 = (byte)(packed & 0xff);
                            byte rb1 = (byte)((packed >> 8) & 0xff);
                            byte rb2 = (byte)((packed >> 16) & 0xff);
                            byte rb3 = (byte)((packed >> 24) & 0xff);
                            var sw = skinWeights[i];
                            b0 = MapPxyBone(rb0, meshPalette, pxyToXhr);
                            b1 = MapPxyBone(rb1, meshPalette, pxyToXhr);
                            b2 = MapPxyBone(rb2, meshPalette, pxyToXhr);
                            b3 = MapPxyBone(rb3, meshPalette, pxyToXhr);
                            w0 = rb0 != 0xff ? sw.X : 0f;
                            w1 = rb1 != 0xff ? sw.Y : 0f;
                            w2 = rb2 != 0xff ? sw.Z : 0f;
                            w3 = rb3 != 0xff ? sw.W : 0f;
                            float sum = w0 + w1 + w2 + w3;
                            if (sum > 1e-4f) { w0 /= sum; w1 /= sum; w2 /= sum; w3 /= sum; }
                            else { w0 = 1f; w1 = w2 = w3 = 0f; }
                            hasSkin = true;
                        }
                        allVerts.Add(new RetailVertex(new Vector3(p.X, p.Y, p.Z), n, new Vector2(p.W, vCoord), col, b0, b1, b2, b3, w0, w1, w2, w3, hasSkin));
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
                skinWeights = null;
                boneIndices = null;
                batchVertexCount = 0;
                batchIsMaterial = false;
                continue;
            }

            if ((cmd & 0x60) == 0x60)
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
                        if (vCount >= 3 && num >= vCount + 1)
                        {
                            batchIsMaterial = false;
                            batchVertexCount = vCount;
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
                    else
                    {
                        batchIsMaterial = true;
                        if (num >= 3)
                            activeTex0 = BitConverter.ToUInt64(data, pos + 32);
                    }
                }
                else if (!batchIsMaterial && batchVertexCount > 0)
                {
                    if (comps == 1 && bits == 32 && num == batchVertexCount)
                    {
                        vCoords = new float[num];
                        for (int i = 0; i < num; i++)
                            vCoords[i] = BitConverter.ToSingle(data, pos + i * 4);
                    }
                    else if (comps is 2 or 3 or 4 && bits == 32 && num == batchVertexCount && normV != null && skinWeights == null)
                    {
                        skinWeights = new Vector4[num];
                        int stride = comps * 4;
                        for (int i = 0; i < num; i++)
                        {
                            int o = pos + i * stride;
                            float x = BitConverter.ToSingle(data, o);
                            float y = comps >= 2 ? BitConverter.ToSingle(data, o + 4) : 0f;
                            float z = comps >= 3 ? BitConverter.ToSingle(data, o + 8) : 0f;
                            float w = comps >= 4 ? BitConverter.ToSingle(data, o + 12) : 0f;
                            skinWeights[i] = new Vector4(x, y, z, w);
                        }
                    }
                    else if (comps == 4 && bits == 8 && num > 0)
                    {
                        if (skinWeights != null && num == batchVertexCount)
                        {
                            boneIndices = new uint[num];
                            for (int i = 0; i < num; i++)
                                boneIndices[i] = BitConverter.ToUInt32(data, pos + i * 4);
                        }
                        else if (colors == null)
                        {
                            colors = new uint[num];
                            for (int i = 0; i < num; i++)
                                colors[i] = BitConverter.ToUInt32(data, pos + i * 4);
                        }
                    }
                    else if (comps == 4 && bits == 32 && num == batchVertexCount && normV == null)
                    {
                        normV = new Vector4[num];
                        for (int i = 0; i < num; i++)
                            normV[i] = ReadVec4(data, pos + i * 16);
                    }
                }

                pos += payloadBytes;
            }
        }

        var result = new List<(ulong, (List<RetailVertex>, List<int>))>(order.Count);
        foreach (ulong key in order) result.Add((key, buckets[key]));
        return result;
    }

    private static int[]? BuildPxyToXhrMap(byte[] pxy, int boneCount, int invBindOffset)
    {
        if (boneCount <= 0 || boneCount > 256 || invBindOffset <= 0 || invBindOffset + boneCount * 64 > pxy.Length)
            return null;

        var positions = new Vector3[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            int o = invBindOffset + i * 64;
            var m = new Matrix4x4(
                BitConverter.ToSingle(pxy, o + 0), BitConverter.ToSingle(pxy, o + 4), BitConverter.ToSingle(pxy, o + 8), BitConverter.ToSingle(pxy, o + 12),
                BitConverter.ToSingle(pxy, o + 16), BitConverter.ToSingle(pxy, o + 20), BitConverter.ToSingle(pxy, o + 24), BitConverter.ToSingle(pxy, o + 28),
                BitConverter.ToSingle(pxy, o + 32), BitConverter.ToSingle(pxy, o + 36), BitConverter.ToSingle(pxy, o + 40), BitConverter.ToSingle(pxy, o + 44),
                BitConverter.ToSingle(pxy, o + 48), BitConverter.ToSingle(pxy, o + 52), BitConverter.ToSingle(pxy, o + 56), BitConverter.ToSingle(pxy, o + 60));
            positions[i] = Matrix4x4.Invert(m, out var inv) ? inv.Translation : Vector3.Zero;
        }

        int primaryCount = Math.Min(28, boneCount);
        var map = new int[boneCount];
        for (int pb = 0; pb < boneCount; pb++)
        {
            if (pb == 0) map[pb] = 1;
            else if (pb <= 27) map[pb] = pb + 2;
            else
            {
                int best = 29;
                float bestDistSq = float.MaxValue;
                for (int k = 0; k < primaryCount; k++)
                {
                    float d2 = Vector3.DistanceSquared(positions[pb], positions[k]);
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        best = k == 0 ? 1 : k + 2;
                    }
                }
                map[pb] = best;
            }
        }
        return map;
    }

    private static int MapPxyBone(byte rawBoneByte, ReadOnlySpan<byte> meshPalette, int[]? pxyToXhr)
    {
        if (rawBoneByte == 0xff) return 0;
        int localIdx = rawBoneByte / 4;
        int pxyBone = (!meshPalette.IsEmpty && localIdx < meshPalette.Length && meshPalette[localIdx] > 0)
            ? meshPalette[localIdx] - 1
            : localIdx;
        if (pxyToXhr != null && pxyBone >= 0 && pxyBone < pxyToXhr.Length)
            return pxyToXhr[pxyBone];
        if (pxyBone == 0) return 1;        // Pelvis -> XHR joint 1
        if (pxyBone <= 27) return pxyBone + 2; // Body/limb/neck/head -> XHR joints 3..29
        return 29;                     // Face/eye/jaw attachments -> XHR head (joint 29)
    }

    private static Vector4 ReadVec4(byte[] data, int offset) =>
        new(
            BitConverter.ToSingle(data, offset),
            BitConverter.ToSingle(data, offset + 4),
            BitConverter.ToSingle(data, offset + 8),
            BitConverter.ToSingle(data, offset + 12));

    /// <summary>
    /// Converts this decoded <c>pxy\0</c> model and optional <c>txy\0</c> texture bank into a Godot-free
    /// <c>wol-engine</c> <see cref="PortableModel"/> and populates <paramref name="textures"/> with decoded
    /// <see cref="RasterImage"/> entries keyed by <c>{texturePrefix}_{tex0:x16}</c>.
    /// </summary>
    public PortableModel ToPortableModel(
        string texturePrefix,
        byte[]? txyBytes,
        IPs2GraphicsLayout? layout,
        IDictionary<string, RasterImage> textures,
        float worldScale = 1.0f,
        bool includeSkinning = true)
    {
        byte[][]? bankVrams = null;
        if (txyBytes != null && txyBytes.Length >= 0x20 && layout != null &&
            txyBytes[0] == 't' && txyBytes[1] == 'x' && txyBytes[2] == 'y' && txyBytes[3] == 0)
        {
            var txy = RetailTxy.Parse(txyBytes);
            if (txy.Banks.Length > 0)
            {
                bankVrams = new byte[txy.Banks.Length][];
                for (int b = 0; b < txy.Banks.Length; b++)
                    bankVrams[b] = txy.UploadBankToGs(txyBytes, b, layout);
            }
        }

        string prefix = texturePrefix.Length > 0 ? texturePrefix + "_" : "";
        // Group surfaces by texture key so complex models (e.g. E2_EVE02 with 468 sub-meshes across 65 textures)
        // stay well under Godot's 256-surfaces-per-mesh limit while reducing draw calls.
        var groups = new Dictionary<string, (List<Vector3> Pos, List<Vector3> Norm, List<Vector2> Uv, List<Rgba32> Col, List<int> Bones, List<float> Weights, bool HasSkin)>(StringComparer.Ordinal);
        var groupOrder = new List<string>();

        foreach (var surface in Surfaces)
        {
            int idxCount = (surface.Indices.Length / 3) * 3;
            if (surface.Vertices.Length == 0 || idxCount == 0) continue;

            string texName = "";
            if (bankVrams != null && layout != null && surface.Tex0 != 0)
            {
                int bankIdx = surface.TextureBank >= 0 && surface.TextureBank < bankVrams.Length ? surface.TextureBank : 0;
                byte[] vram = bankVrams[bankIdx];
                string shortName = bankIdx == 0 ? $"{surface.Tex0:x16}" : $"b{bankIdx}_{surface.Tex0:x16}";
                string fullKey = prefix + shortName;
                if (!textures.ContainsKey(fullKey))
                {
                    if (RetailTxy.DecodeTex0(vram, layout, surface.Tex0) is { } raster)
                        textures[fullKey] = raster;
                }
                if (textures.ContainsKey(fullKey)) texName = shortName;
            }

            if (!groups.TryGetValue(texName, out var bucket))
            {
                bucket = (new List<Vector3>(idxCount), new List<Vector3>(idxCount), new List<Vector2>(idxCount), new List<Rgba32>(idxCount), new List<int>(idxCount * 4), new List<float>(idxCount * 4), false);
                groups[texName] = bucket;
                groupOrder.Add(texName);
            }

            bool surfSkin = bucket.HasSkin;
            for (int i = 0; i < idxCount; i++)
            {
                var v = surface.Vertices[surface.Indices[i]];
                bucket.Pos.Add(v.Position * worldScale);
                bucket.Norm.Add(v.Normal.LengthSquared() > 1e-6f ? Vector3.Normalize(v.Normal) : Vector3.UnitY);
                bucket.Uv.Add(v.Uv);
                byte r = (byte)Math.Min(255, ((int)(v.ColorRgba & 0xff)) * 2);
                byte g = (byte)Math.Min(255, ((int)((v.ColorRgba >> 8) & 0xff)) * 2);
                byte b = (byte)Math.Min(255, ((int)((v.ColorRgba >> 16) & 0xff)) * 2);
                byte a = (byte)Math.Min(255, ((int)((v.ColorRgba >> 24) & 0xff)) * 2);
                bucket.Col.Add(new Rgba32(r, g, b, a));
                float w0 = v.Weight0, w1 = v.Weight1, w2 = v.Weight2, w3 = v.Weight3;
                if (w0 + w1 + w2 + w3 <= 1e-6f) { w0 = 1f; w1 = w2 = w3 = 0f; }
                bucket.Bones.Add(v.Bone0); bucket.Bones.Add(v.Bone1); bucket.Bones.Add(v.Bone2); bucket.Bones.Add(v.Bone3);
                bucket.Weights.Add(w0); bucket.Weights.Add(w1); bucket.Weights.Add(w2); bucket.Weights.Add(w3);
                if (v.HasSkin) surfSkin = true;
            }
            if (surfSkin != bucket.HasSkin)
                groups[texName] = (bucket.Pos, bucket.Norm, bucket.Uv, bucket.Col, bucket.Bones, bucket.Weights, surfSkin);
        }

        bool anySkinned = false;
        if (includeSkinning)
        {
            foreach (string texName in groupOrder)
                if (groups[texName].HasSkin) { anySkinned = true; break; }
        }

        var portableSurfaces = new List<PortableSurface>(groupOrder.Count);
        foreach (string texName in groupOrder)
        {
            var bucket = groups[texName];
            portableSurfaces.Add(new PortableSurface
            {
                TextureName = texName,
                Blend = "opaque",
                DoubleSided = true,
                AlphaCutout = texName.Length > 0,
                WrapU = true,
                WrapV = true,
                Positions = bucket.Pos.ToArray(),
                Normals = bucket.Norm.ToArray(),
                Uvs = bucket.Uv.ToArray(),
                Colours = bucket.Col.ToArray(),
                Bones = anySkinned ? bucket.Bones.ToArray() : Array.Empty<int>(),
                Weights = anySkinned ? bucket.Weights.ToArray() : Array.Empty<float>(),
            });
        }

        return new PortableModel
        {
            TexturePrefix = prefix,
            Surfaces = portableSurfaces,
        };
    }

    private static string ReadCString(byte[] data, int offset, int maxLen)
    {
        int len = 0;
        while (len < maxLen && offset + len < data.Length && data[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(data, offset, len);
    }
}
