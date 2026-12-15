// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Demuxes a CRI Sofdec <c>.sfd</c> MPEG-1 Program Stream (<c>mov/*.sfd</c>) into its elementary MPEG-1 video
/// stream (<c>0xE0</c>) and CRI ADX audio stream (<c>0xC0</c>).
/// </summary>
public sealed class SfdStream
{
    public byte[] Video { get; }
    public byte[] AudioAdx { get; }
    public int Width { get; }
    public int Height { get; }
    public double FrameRate { get; }

    private SfdStream(byte[] video, byte[] audioAdx, int width, int height, double frameRate)
    {
        Video = video;
        AudioAdx = audioAdx;
        Width = width;
        Height = height;
        FrameRate = frameRate;
    }

    public static SfdStream Demux(byte[] data, int maxBytes = 0)
    {
        int limit = maxBytes > 0 ? Math.Min(data.Length, maxBytes) : data.Length;
        using var videoOut = new MemoryStream();
        using var audioOut = new MemoryStream();

        int pos = 0;
        while (pos + 4 <= limit)
        {
            if (data[pos] != 0 || data[pos + 1] != 0 || data[pos + 2] != 1)
            {
                pos++;
                continue;
            }

            byte code = data[pos + 3];
            pos += 4;

            if (code == 0xba) // Pack header
            {
                // MPEG-1 pack header is 8 bytes after start code; MPEG-2 is 10 + stuffing
                if (pos < limit && (data[pos] & 0xc0) == 0x40)
                {
                    if (pos + 10 > limit) break;
                    int stuff = data[pos + 9] & 7;
                    pos += 10 + stuff;
                }
                else
                {
                    pos += 8;
                }
                continue;
            }

            if (code == 0xb9) break; // Program end

            if (code is 0xbb or 0xbe or 0xbf or 0xc0 or 0xe0 or >= 0xc1 and <= 0xef)
            {
                if (pos + 2 > limit) break;
                int pesLen = (data[pos] << 8) | data[pos + 1];
                pos += 2;
                int payloadEnd = Math.Min(pos + pesLen, limit);

                if (code == 0xe0 || code == 0xc0)
                {
                    int p = SkipMpeg1PesHeader(data, pos, payloadEnd);
                    int count = payloadEnd - p;
                    if (count > 0)
                    {
                        if (code == 0xe0) videoOut.Write(data, p, count);
                        else audioOut.Write(data, p, count);
                    }
                }
                pos = payloadEnd;
            }
        }

        byte[] video = videoOut.ToArray();
        byte[] audio = audioOut.ToArray();
        ParseSequenceHeader(video, out int width, out int height, out double fps);
        return new SfdStream(video, audio, width, height, fps);
    }

    private static int SkipMpeg1PesHeader(byte[] data, int pos, int end)
    {
        while (pos < end && data[pos] == 0xff) pos++;
        if (pos < end && (data[pos] & 0xc0) == 0x40) pos += 2; // STD buffer scale/size
        if (pos < end)
        {
            byte flags = data[pos];
            if ((flags & 0xf0) == 0x20) pos += 5;      // PTS
            else if ((flags & 0xf0) == 0x30) pos += 10; // PTS + DTS
            else if ((flags & 0xc0) == 0x80 && pos + 2 < end) pos += 3 + data[pos + 2]; // MPEG-2 PES
            else pos += 1; // 0x0f marker
        }
        return Math.Min(pos, end);
    }

    private static void ParseSequenceHeader(byte[] video, out int width, out int height, out double fps)
    {
        width = 0;
        height = 0;
        fps = 29.97;
        for (int i = 0; i + 8 <= video.Length; i++)
        {
            if (video[i] == 0 && video[i + 1] == 0 && video[i + 2] == 1 && video[i + 3] == 0xb3)
            {
                width = (video[i + 4] << 4) | (video[i + 5] >> 4);
                height = ((video[i + 5] & 0x0f) << 8) | video[i + 6];
                int frCode = video[i + 7] & 0x0f;
                fps = frCode switch
                {
                    1 => 23.976,
                    2 => 24.0,
                    3 => 25.0,
                    4 => 29.97,
                    5 => 30.0,
                    6 => 50.0,
                    7 => 59.94,
                    8 => 60.0,
                    _ => 29.97,
                };
                return;
            }
        }
    }
}
