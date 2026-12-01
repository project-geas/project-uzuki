// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Parses a retail <c>XEV </c> realtime cutscene timeline header (<c>evt/sNNNNNN.xev</c>): version, track count,
/// duration in 30fps frames, payload size, and named scene tracks (<c>CM_camera</c>, <c>PS2LightGroup</c>, etc.).
/// </summary>
public sealed class RetailCutscene
{
    public string Name { get; }
    public float Version { get; }
    public int TrackCount { get; }
    public int FrameCount { get; }
    public int PayloadBytes { get; }
    public IReadOnlyList<string> TrackNames { get; }

    private RetailCutscene(string name, float version, int trackCount, int frameCount, int payloadBytes, List<string> trackNames)
    {
        Name = name;
        Version = version;
        TrackCount = trackCount;
        FrameCount = frameCount;
        PayloadBytes = payloadBytes;
        TrackNames = trackNames;
    }

    public static RetailCutscene Parse(string name, byte[] data)
    {
        if (data.Length < 0x40 || data[0] != 'X' || data[1] != 'E' || data[2] != 'V' || data[3] != ' ')
            throw new InvalidDataException($"'{name}' is not a retail 'XEV ' cutscene file.");

        float version = BitConverter.ToSingle(data, 0x04);
        int trackCount = BitConverter.ToInt32(data, 0x08);
        int frameCount = BitConverter.ToInt32(data, 0x10);
        int payloadBytes = BitConverter.ToInt32(data, 0x14);

        // Scan named track headers starting at 0x60 (32-byte NUL-padded ASCII names preceded by 4-byte type/index)
        var trackNames = new List<string>();
        int scanLimit = Math.Min(data.Length, 0x4000);
        int pos = 0x60;
        while (pos + 32 <= scanLimit && trackNames.Count < Math.Max(trackCount, 0))
        {
            if (IsAsciiIdentifierStart(data[pos]))
            {
                int end = pos;
                while (end < pos + 32 && data[end] != 0 && data[end] >= 0x20 && data[end] < 0x7f) end++;
                if (end > pos + 2 && end < pos + 32 && data[end] == 0)
                {
                    string trackName = Encoding.ASCII.GetString(data, pos, end - pos);
                    if (!trackNames.Contains(trackName)) trackNames.Add(trackName);
                    pos += 36;
                    continue;
                }
            }
            pos += 4;
        }

        return new RetailCutscene(name, version, trackCount, frameCount, payloadBytes, trackNames);
    }

    private static bool IsAsciiIdentifierStart(byte b) =>
        (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || b == '_';
}
