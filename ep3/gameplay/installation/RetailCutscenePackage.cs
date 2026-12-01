// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;

namespace Wol.Games.Saga3.Installation;

/// <summary>One embedded 3D actor/prop asset extracted from a retail <c>evt/*.xep</c> realtime cutscene package.</summary>
public sealed class CutsceneAssetEntry
{
    public int Offset { get; init; }
    public string Kind { get; init; } = "";
    public byte[] Data { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Unpacks a Xenosaga Episode III <c>evt/*.xep</c> realtime cutscene package (after <see cref="XcArchive.Decompress"/>),
/// indexing all embedded <c>pxy\0</c> 3D models, <c>txy\0</c> texture banks, and <c>XHR </c> skeletons.
/// </summary>
public sealed class RetailCutscenePackage
{
    public IReadOnlyList<CutsceneAssetEntry> Models { get; }
    public IReadOnlyList<CutsceneAssetEntry> Textures { get; }
    public IReadOnlyList<CutsceneAssetEntry> Skeletons { get; }

    private RetailCutscenePackage(
        List<CutsceneAssetEntry> models,
        List<CutsceneAssetEntry> textures,
        List<CutsceneAssetEntry> skeletons)
    {
        Models = models;
        Textures = textures;
        Skeletons = skeletons;
    }

    public static RetailCutscenePackage Parse(byte[] xepData)
    {
        if (xepData.Length < 0x40)
            throw new InvalidDataException("Cutscene .xep payload is too small.");

        var boundaries = new List<(int Offset, string Kind)>();
        for (int i = 0; i <= xepData.Length - 4; i += 4)
        {
            byte b0 = xepData[i], b1 = xepData[i + 1], b2 = xepData[i + 2], b3 = xepData[i + 3];
            if (b0 == 'p' && b1 == 'x' && b2 == 'y' && b3 == 0 && i + 0x80 <= xepData.Length)
            {
                int meshCount = BitConverter.ToInt32(xepData, i + 0x34);
                int meshTable = BitConverter.ToInt32(xepData, i + 0x3c);
                if (meshCount is >= 1 and <= 512 && meshTable is >= 0x60 and < 0x400000)
                    boundaries.Add((i, "pxy"));
            }
            else if (b0 == 't' && b1 == 'x' && b2 == 'y' && b3 == 0 && i + 0x20 <= xepData.Length)
            {
                int bankCount = BitConverter.ToInt32(xepData, i + 4);
                if (bankCount is >= 1 and <= 16)
                    boundaries.Add((i, "txy"));
            }
            else if (b0 == 'X' && b1 == 'H' && b2 == 'R' && b3 == ' ' && i + 0x40 <= xepData.Length)
            {
                float ver = BitConverter.ToSingle(xepData, i + 4);
                if (ver is >= 1.0f and <= 10.0f)
                    boundaries.Add((i, "xhr"));
            }
            else if (b0 == 'E' && b1 == 'P' && b2 == 'F' && b3 == ' ')
                boundaries.Add((i, "epf"));
        }

        var models = new List<CutsceneAssetEntry>();
        var textures = new List<CutsceneAssetEntry>();
        var skeletons = new List<CutsceneAssetEntry>();

        for (int i = 0; i < boundaries.Count; i++)
        {
            int start = boundaries[i].Offset;
            int end = i + 1 < boundaries.Count ? boundaries[i + 1].Offset : xepData.Length;
            int len = end - start;
            if (len < 0x20) continue;

            string kind = boundaries[i].Kind;
            var slice = new byte[len];
            Buffer.BlockCopy(xepData, start, slice, 0, len);
            var entry = new CutsceneAssetEntry { Offset = start, Kind = kind, Data = slice };

            if (kind == "pxy" && len >= 0x80) models.Add(entry);
            else if (kind == "txy" && len >= 0x20) textures.Add(entry);
            else if (kind == "xhr" && len >= 0x40) skeletons.Add(entry);
        }

        return new RetailCutscenePackage(models, textures, skeletons);
    }
}
