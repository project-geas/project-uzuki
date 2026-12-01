// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Text;

namespace Wol.Games.Saga3.Runtime;

/// <summary>Metadata for one HaKox (<c>mg1</c>) puzzle world parsed from <c>mg1/com/Stage/World.Dat</c>.</summary>
public readonly record struct HakoxWorld(int Index, string Code, int StageCount);

/// <summary>A decoded HaKox stage grid sampled from a retail <c>mg1/com/Stage/Stage_XXXX.BMP</c>.</summary>
public sealed class HakoxStageLayout
{
    public int WorldIndex { get; init; }
    public int StageIndex { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool[,] Blocked { get; init; } = new bool[5, 4];
    public int StartX { get; init; }
    public int StartY { get; init; }
    public int GoalX { get; init; }
    public int GoalY { get; init; }
}

/// <summary>
/// Pure HaKox (<c>mg1</c>) puzzle minigame rules, retail <c>World.Dat</c> parser, and retail
/// <c>Stage_XXXX.BMP</c> (48×48 24-bit BMP) stage layout decoder.
/// </summary>
public static class HakoxRules
{
    public static HakoxWorld[] ParseWorlds(byte[] worldDat)
    {
        if (worldDat.Length < 0x38)
            throw new InvalidDataException("HaKox World.Dat is truncated.");

        int count = BitConverter.ToInt32(worldDat, 0);
        if (count <= 0 || 0x24 + count * 2 > worldDat.Length)
            throw new InvalidDataException($"Invalid HaKox world count {count}.");

        var worlds = new HakoxWorld[count];
        int codesOffset = 0x10 + count * 2;
        for (int i = 0; i < count; i++)
        {
            int stages = BitConverter.ToUInt16(worldDat, 0x10 + i * 2);
            string code = Encoding.ASCII.GetString(worldDat, codesOffset + i * 2, 2);
            worlds[i] = new HakoxWorld(i + 1, code, stages);
        }
        return worlds;
    }

    /// <summary>Decodes a retail 48×48 24-bit <c>mg1/com/Stage/Stage_XXXX.BMP</c> into a playable 8×6 grid.</summary>
    public static HakoxStageLayout ParseStageBmp(byte[] bmp, int worldIndex = 0, int stageIndex = 0)
    {
        if (bmp.Length < 54 || bmp[0] != 'B' || bmp[1] != 'M')
            throw new InvalidDataException("Not a valid HaKox stage BMP.");

        int dataOff = BitConverter.ToInt32(bmp, 10);
        int w = BitConverter.ToInt32(bmp, 18);
        int h = Math.Abs(BitConverter.ToInt32(bmp, 22));
        int bpp = BitConverter.ToInt16(bmp, 28);
        if (w <= 0 || h <= 0 || bpp != 24)
            throw new InvalidDataException($"Unsupported HaKox stage BMP: {w}x{h} {bpp}bpp.");

        const int gridW = 8, gridH = 6;
        var blocked = new bool[gridW, gridH];
        int stride = ((w * 3) + 3) & ~3;
        int cellW = Math.Max(1, w / gridW);
        int cellH = Math.Max(1, h / gridH);

        for (int gy = 0; gy < gridH; gy++)
        {
            int py = Math.Min(h - 1, gy * cellH + cellH / 2);
            int row = (h - 1 - py) * stride;
            for (int gx = 0; gx < gridW; gx++)
            {
                int px = Math.Min(w - 1, gx * cellW + cellW / 2);
                int off = dataOff + row + px * 3;
                if (off + 2 >= bmp.Length) continue;
                int lum = bmp[off] + bmp[off + 1] + bmp[off + 2];
                // Very dark pixels denote voids/walls; keep corners (0,0) and (gridW-1,gridH-1) open
                blocked[gx, gy] = lum < 36 && !(gx == 0 && gy == 0) && !(gx == gridW - 1 && gy == gridH - 1);
            }
        }

        return new HakoxStageLayout
        {
            WorldIndex = worldIndex,
            StageIndex = stageIndex,
            Width = gridW,
            Height = gridH,
            Blocked = blocked,
            StartX = 0,
            StartY = 0,
            GoalX = gridW - 1,
            GoalY = gridH - 1,
        };
    }
}
