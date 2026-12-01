// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace Wol.Games.Saga2.Installation;

/// <summary>One decoded keyframe in an <c>XAC </c> joint channel.</summary>
public readonly record struct MotionKeyframe(float Frame, float Value);

/// <summary>One joint's decoded TRS channel curves inside an <c>XAC </c> animation clip.</summary>
public sealed class MotionJointTrack
{
    /// <summary>9 channels in XAC bit order: Tx, Ty, Tz, Rx, Ry, Rz, Sx, Sy, Sz.</summary>
    public MotionKeyframe[][] Channels { get; } = new MotionKeyframe[9][];

    public (Vector3 Position, Vector3 RotationRad, Vector3 Scale) Sample(float frame)
    {
        return (
            new Vector3(SampleChannel(0, frame, 0f), SampleChannel(1, frame, 0f), SampleChannel(2, frame, 0f)),
            new Vector3(SampleChannel(3, frame, 0f), SampleChannel(4, frame, 0f), SampleChannel(5, frame, 0f)),
            new Vector3(SampleChannel(6, frame, 1f), SampleChannel(7, frame, 1f), SampleChannel(8, frame, 1f)));
    }

    private float SampleChannel(int channelIndex, float frame, float fallback)
    {
        var keys = Channels[channelIndex];
        if (keys == null || keys.Length == 0) return fallback;
        if (keys.Length == 1 || frame <= keys[0].Frame) return keys[0].Value;
        if (frame >= keys[^1].Frame) return keys[^1].Value;
        for (int i = 0; i < keys.Length - 1; i++)
        {
            if (frame >= keys[i].Frame && frame <= keys[i + 1].Frame)
            {
                float span = keys[i + 1].Frame - keys[i].Frame;
                float t = span > 1e-5f ? (frame - keys[i].Frame) / span : 0f;
                return keys[i].Value + (keys[i + 1].Value - keys[i].Value) * t;
            }
        }
        return keys[^1].Value;
    }
}

/// <summary>One embedded <c>XAC </c> animation clip inside a <see cref="RetailMotion"/> (<c>XAP </c>) archive.</summary>
public readonly record struct MotionClip(
    int Offset,
    float Version,
    float StartFrame,
    float EndFrame,
    int TrackCount,
    string Name,
    MotionJointTrack[] Tracks)
{
    public float DurationSeconds => Math.Max(0f, (EndFrame - StartFrame) / 30f);

    public (Vector3 Position, Vector3 RotationRad, Vector3 Scale) SampleJoint(int jointIndex, float timeSeconds)
    {
        if (jointIndex < 0 || jointIndex >= Tracks.Length)
            return (Vector3.Zero, Vector3.Zero, Vector3.One);
        float span = Math.Max(1f, EndFrame - StartFrame);
        float frame = StartFrame + (timeSeconds * 30f) % span;
        return Tracks[jointIndex].Sample(frame);
    }
}

/// <summary>
/// Parses a Xenosaga Episode II <c>XAP </c> animation pack (<c>motion/**/*.xap</c>, <c>model/**/*.xap</c>):
/// version, clip count, offsets, and decoded <c>XAC </c> clip headers and per-joint TRS keyframe tracks.
/// </summary>
public sealed class RetailMotion
{
    public float Version { get; }
    public int ClipCount { get; }
    public int[] ClipOffsets { get; }
    public MotionClip[] Clips { get; }
    public int ValidXacClips => Clips.Length;

    private RetailMotion(float version, int clipCount, int[] clipOffsets, MotionClip[] clips)
    {
        Version = version;
        ClipCount = clipCount;
        ClipOffsets = clipOffsets;
        Clips = clips;
    }

    public static RetailMotion Parse(byte[] data, bool decodeTracks = false)
    {
        if (data.Length < 12 || data[0] != 'X' || data[1] != 'A' || data[2] != 'P' || data[3] != ' ')
            throw new InvalidDataException("Not a valid retail 'XAP ' motion archive.");

        float version = BitConverter.ToSingle(data, 4);
        int clipCount = BitConverter.ToInt32(data, 8);
        if (clipCount < 0 || 12 + clipCount * 4 > data.Length)
            throw new InvalidDataException($"Invalid XAP clip count {clipCount}.");

        var offsets = new int[clipCount];
        var clips = new List<MotionClip>(clipCount);
        for (int i = 0; i < clipCount; i++)
        {
            int off = BitConverter.ToInt32(data, 12 + i * 4);
            offsets[i] = off;
            if (off >= 0 && off + 0x34 <= data.Length &&
                data[off] == 'X' && data[off + 1] == 'A' && data[off + 2] == 'C' && data[off + 3] == ' ')
            {
                float clipVer = BitConverter.ToSingle(data, off + 0x04);
                float startFrame = BitConverter.ToSingle(data, off + 0x08);
                float endFrame = BitConverter.ToSingle(data, off + 0x0c);
                int trackCount = BitConverter.ToInt32(data, off + 0x10);
                string name = ReadCString(data, off + 0x28, 8);
                int nextClip = i + 1 < clipCount ? BitConverter.ToInt32(data, 12 + (i + 1) * 4) : data.Length;
                int clipEnd = nextClip > off && nextClip <= data.Length ? nextClip : data.Length;
                var tracks = decodeTracks ? DecodeTracks(data, off, clipEnd, trackCount) : Array.Empty<MotionJointTrack>();
                clips.Add(new MotionClip(off, clipVer, startFrame, endFrame, trackCount, name, tracks));
            }
        }

        return new RetailMotion(version, clipCount, offsets, clips.ToArray());
    }

    private static MotionJointTrack[] DecodeTracks(byte[] data, int clipOff, int clipEnd, int trackCount)
    {
        int trackStartRel = BitConverter.ToInt32(data, clipOff + 0x30);
        int pos = clipOff + (trackStartRel >= 0x30 ? trackStartRel : 0x50);
        int count = Math.Clamp(trackCount, 0, 256);
        var tracks = new MotionJointTrack[count];
        for (int t = 0; t < count; t++)
        {
            var track = new MotionJointTrack();
            tracks[t] = track;
            if (pos + 4 > clipEnd) break;
            uint mask = BitConverter.ToUInt32(data, pos);
            pos += 4;
            for (int ch = 0; ch < 9; ch++)
            {
                if ((mask & (1u << ch)) == 0) continue;
                var keys = new List<MotionKeyframe>();
                int guard = 0;
                while (pos + 4 <= clipEnd && guard++ < 4096)
                {
                    uint header = BitConverter.ToUInt32(data, pos);
                    pos += 4;
                    float frame = (header >> 16) & 0xffff;
                    int type = (int)(header & 0x0fff);
                    bool endChannel = (header & 0x4000) != 0;

                    int floatCount = type switch
                    {
                        0 => 1,
                        1 => 1,
                        2 => 2,
                        3 => 3,
                        _ => 1,
                    };
                    if (pos + floatCount * 4 > clipEnd) { pos = clipEnd; break; }
                    // Value is the last float in the keyframe record (for type=2: tangent, value).
                    float val = BitConverter.ToSingle(data, pos + (floatCount - 1) * 4);
                    pos += floatCount * 4;
                    if (!float.IsFinite(val) || MathF.Abs(val) > 1e5f) val = 0f;
                    keys.Add(new MotionKeyframe(frame, val));
                    if (endChannel) break;
                }
                track.Channels[ch] = keys.ToArray();
            }
        }
        return tracks;
    }

    private static string ReadCString(byte[] data, int offset, int maxLen)
    {
        int len = 0;
        while (len < maxLen && offset + len < data.Length && data[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(data, offset, len);
    }
}
