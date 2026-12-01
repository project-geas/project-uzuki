// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga3.Installation;

/// <summary>One PS2 GS 32-bit texture upload rectangle inside a <c>txy\0</c> bank.</summary>
public readonly record struct TxyUpload(int DataOffset, int VramBlock, int Width, int Height, int QwordCount);

/// <summary>One texture bank inside a <c>txy\0</c> container.</summary>
public sealed class TxyBank
{
    public int CanvasWidth { get; init; }
    public int CanvasHeight { get; init; }
    public int ClutCount { get; init; }
    public TxyUpload[] Uploads { get; init; } = Array.Empty<TxyUpload>();
}

/// <summary>
/// Parses Xenosaga Episode III <c>txy\0</c> texture banks (<c>XpPack.Get("txy")</c>) and uploads/decodes their
/// 32-bit GS pixel rectangles via <see cref="IPs2GraphicsLayout"/>.
/// </summary>
public sealed class RetailTxy
{
    private const int TransferHeader = 32;

    public TxyBank[] Banks { get; }
    public int TotalUploads { get; }

    private RetailTxy(TxyBank[] banks)
    {
        Banks = banks;
        int total = 0;
        foreach (var b in banks) total += b.Uploads.Length;
        TotalUploads = total;
    }

    public static RetailTxy Parse(byte[] data)
    {
        if (data.Length < 0x20 || data[0] != 't' || data[1] != 'x' || data[2] != 'y' || data[3] != 0)
            throw new InvalidDataException("Not a valid retail 'txy\\0' texture container.");

        int bankCount = BitConverter.ToInt32(data, 4);
        if (bankCount < 0 || 0x10 + bankCount * 4 > data.Length)
            throw new InvalidDataException($"Invalid txy bank count {bankCount}.");

        var banks = new TxyBank[bankCount];
        for (int b = 0; b < bankCount; b++)
        {
            int bankOff = BitConverter.ToInt32(data, 0x10 + b * 4);
            if (bankOff < 0x10 || bankOff + 32 > data.Length)
                throw new InvalidDataException($"txy bank {b} offset 0x{bankOff:x} is out of bounds.");

            int canvasW = BitConverter.ToInt32(data, bankOff + 8);
            int canvasH = BitConverter.ToInt32(data, bankOff + 12);
            int uploadCount = BitConverter.ToInt32(data, bankOff + 20);
            int clutCount = BitConverter.ToInt32(data, bankOff + 24);

            var uploads = new List<TxyUpload>(Math.Max(0, uploadCount));
            for (int u = 0; u < uploadCount; u++)
            {
                int uOff = bankOff + 32 + u * 32;
                if (uOff + 32 > data.Length) break;
                int dataOffset = BitConverter.ToInt32(data, uOff);
                int vramBlock = BitConverter.ToInt32(data, uOff + 4);
                int width = BitConverter.ToInt32(data, uOff + 8);
                int height = BitConverter.ToInt32(data, uOff + 12);
                int qwords = BitConverter.ToInt32(data, uOff + 20);
                if (width > 0 && height > 0 && dataOffset >= 0 && dataOffset + TransferHeader + width * height * 4 <= data.Length)
                    uploads.Add(new TxyUpload(dataOffset, vramBlock, width, height, qwords));
            }

            banks[b] = new TxyBank
            {
                CanvasWidth = canvasW,
                CanvasHeight = canvasH,
                ClutCount = clutCount,
                Uploads = uploads.ToArray(),
            };
        }

        return new RetailTxy(banks);
    }

    /// <summary>Decodes upload <paramref name="uploadIndex"/> of <paramref name="bankIndex"/> as an RGBA8 <see cref="RasterImage"/>.</summary>
    public RasterImage DecodeUploadRgba(byte[] txyData, int bankIndex, int uploadIndex)
    {
        var upload = Banks[bankIndex].Uploads[uploadIndex];
        int src = upload.DataOffset + TransferHeader;
        var rgba = new byte[upload.Width * upload.Height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = txyData[src + i];
            rgba[i + 1] = txyData[src + i + 1];
            rgba[i + 2] = txyData[src + i + 2];
            rgba[i + 3] = PS2Gs.ExpandAlpha(txyData[src + i + 3]);
        }
        return new RasterImage(upload.Width, upload.Height, RasterFormat.Rgba8, rgba);
    }

    /// <summary>
    /// Uploads all rectangles of <paramref name="bankIndex"/> into PS2 GS VRAM via <see cref="IPs2GraphicsLayout"/>,
    /// optionally overlaying onto <paramref name="baseVram"/> so partial bank uploads preserve untouched Bank 0 CLUTs.
    /// </summary>
    public byte[] UploadBankToGs(byte[] txyData, int bankIndex, IPs2GraphicsLayout layout, byte[]? baseVram = null)
    {
        var bank = Banks[bankIndex];
        var memory = baseVram != null && baseVram.Length > 0 ? (byte[])baseVram.Clone() : Array.Empty<byte>();
        foreach (var upload in bank.Uploads)
        {
            // PS2 GS TXY uploads step VRAM blocks by 0x100 (8 pages = 512px CT32 stride) even when upload.Width < 512
            int bw = Math.Max(8, (upload.Width + 63) / 64);
            int src = upload.DataOffset + TransferHeader;
            int len = upload.Width * upload.Height * 4;
            int byteOffset = upload.VramBlock * 256;
            var next = layout.Upload(layout.FormatCt32, bw, upload.Width, upload.Height, txyData[src..(src + len)], memory, byteOffset);
            if (next.Length > 0) memory = next;
        }
        return memory;
    }

    /// <summary>Uploads all texture banks in order into a combined PS2 GS VRAM buffer.</summary>
    public byte[] UploadAllBanksToGs(byte[] txyData, IPs2GraphicsLayout layout)
    {
        var memory = Array.Empty<byte>();
        for (int b = 0; b < Banks.Length; b++)
        {
            foreach (var upload in Banks[b].Uploads)
            {
                int bw = Math.Max(8, (upload.Width + 63) / 64);
                int src = upload.DataOffset + TransferHeader;
                int len = upload.Width * upload.Height * 4;
                int byteOffset = upload.VramBlock * 256;
                var next = layout.Upload(layout.FormatCt32, bw, upload.Width, upload.Height, txyData[src..(src + len)], memory, byteOffset);
                if (next.Length > 0) memory = next;
            }
        }
        return memory;
    }

    /// <summary>
    /// Decodes a GS texture described by <c>TEX0</c> (<paramref name="tex0"/>) from uploaded bank VRAM using
    /// <see cref="IPs2GraphicsLayout.Unpack"/> and CSM1 CLUT lookup. Returns null if the texture lies outside the bank.
    /// </summary>
    public static RasterImage? DecodeTex0(byte[] vram, IPs2GraphicsLayout layout, ulong tex0)
    {
        int tbp = (int)(tex0 & 0x3fff);
        int tbw = (int)((tex0 >> 14) & 0x3f);
        int psm = (int)((tex0 >> 20) & 0x3f);
        int tw = 1 << (int)((tex0 >> 26) & 0xf);
        int th = 1 << (int)((tex0 >> 30) & 0xf);
        int cbp = (int)((tex0 >> 37) & 0x3fff);

        if (tbp >= 0x3800) tbp -= 0x3800;
        if (cbp >= 0x3800) cbp -= 0x3800;
        if (tbw <= 0 || tw <= 0 || th <= 0 || tw > 1024 || th > 1024) return null;

        int ct32 = layout.FormatCt32, t8 = layout.FormatT8, t4 = layout.FormatT4;
        if (psm != ct32 && psm != t8 && psm != t4) return null;

        int texByteOffset = tbp * 256;
        if (texByteOffset < 0 || vram.Length == 0) return null;
        texByteOffset %= vram.Length;

        int minNeeded = psm == ct32 ? tw * th * 4 : (psm == t8 ? tw * th : (tw * th + 1) / 2);
        int sliceLen = Math.Max(vram.Length - texByteOffset, minNeeded + 65536);
        var slice = new byte[sliceLen];
        int firstCopy = Math.Min(sliceLen, vram.Length - texByteOffset);
        Buffer.BlockCopy(vram, texByteOffset, slice, 0, firstCopy);
        if (firstCopy < sliceLen)
        {
            int rem = Math.Min(sliceLen - firstCopy, vram.Length);
            Buffer.BlockCopy(vram, 0, slice, firstCopy, rem);
        }
        byte[] indices = layout.Unpack(psm, tbw, tw, th, slice);
        if (indices.Length == 0) return null;

        var rgba = new byte[tw * th * 4];
        if (psm == ct32)
        {
            for (int i = 0; i < rgba.Length && i + 3 < indices.Length; i += 4)
            {
                rgba[i] = indices[i];
                rgba[i + 1] = indices[i + 1];
                rgba[i + 2] = indices[i + 2];
                rgba[i + 3] = PS2Gs.ExpandAlpha(indices[i + 3]);
            }
            return new RasterImage(tw, th, RasterFormat.Rgba8, rgba);
        }

        // Decode CLUT via wol-engine's native PS2 GS CSM1 Palette() helper (matching ../saga RetailSheet)
        int clutBlock = cbp % Math.Max(1, vram.Length / 256);
        byte[] palette = layout.Palette(clutBlock, vram);
        if (palette.Length < 16 * 4)
        {
            int clutByteOffset = clutBlock * 256;
            int clutW = psm == t8 ? 16 : 8;
            int clutH = psm == t8 ? 16 : 2;
            int clutNeed = Math.Max(vram.Length - clutByteOffset, clutW * clutH * 4 + 4096);
            var clutSlice = new byte[clutNeed];
            int clutFirst = Math.Min(clutNeed, vram.Length - clutByteOffset);
            Buffer.BlockCopy(vram, clutByteOffset, clutSlice, 0, clutFirst);
            if (clutFirst < clutNeed)
                Buffer.BlockCopy(vram, 0, clutSlice, clutFirst, Math.Min(clutNeed - clutFirst, vram.Length));
            palette = layout.Unpack(ct32, 1, clutW, clutH, clutSlice);
            if (palette.Length < clutW * clutH * 4) return null;
        }

        int pixelCount = tw * th;
        int maxPixels = psm == t4 ? Math.Min(pixelCount, indices.Length * 2) : Math.Min(pixelCount, indices.Length);
        for (int i = 0; i < maxPixels; i++)
        {
            // FormatT4 packs 2 4-bit texels per byte (low nibble first), matching ../saga/gameplay/installation/RetailSheet.cs
            int idx = psm == t4 ? ((indices[i >> 1] >> ((i & 1) * 4)) & 0x0f) : indices[i];
            int pOff = idx * 4;
            int dst = i * 4;
            if (pOff + 3 < palette.Length)
            {
                rgba[dst] = palette[pOff];
                rgba[dst + 1] = palette[pOff + 1];
                rgba[dst + 2] = palette[pOff + 2];
                rgba[dst + 3] = PS2Gs.ExpandAlpha(palette[pOff + 3]);
            }
        }

        return new RasterImage(tw, th, RasterFormat.Rgba8, rgba);
    }
}
