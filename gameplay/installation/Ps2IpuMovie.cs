// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Wol.Engine.Media;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Native pure-C# PS2 IPU (<c>ipum</c>) intra-only movie decoder implementing <see cref="IMovie"/> over
/// <see cref="Mpeg2VideoDecoder"/> with zero external tools (no FFmpeg required).
/// </summary>
public sealed class Ps2IpuMovie : IMovie
{
    private sealed class SilentSound : IMovieSound
    {
        public byte[] Pcm => Array.Empty<byte>();
        public int SampleRate => 48000;
        public int Channels => 2;
        public double Seconds { get; }
        public SilentSound(double seconds) => Seconds = seconds;
    }

    private readonly Mpeg2VideoDecoder _decoder = new();
    private readonly byte[] _ipu;
    private readonly List<(int Start, int End)> _frames = new();
    private readonly byte[] _rgbBuffer;
    private int _nextFeedIndex;
    private bool _finished;

    public int Width { get; }
    public int Height { get; }
    public int FrameCount => _frames.Count;
    public double FrameRate => 30.0;
    public double Seconds => _frames.Count / FrameRate;
    public IMovieSound Sound { get; }

    public Ps2IpuMovie(byte[] ipuData)
    {
        if (ipuData.Length < 16 || ipuData[0] != 'i' || ipuData[1] != 'p' || ipuData[2] != 'u' || ipuData[3] != 'm')
            throw new InvalidDataException("Not a valid PS2 IPU ('ipum') movie.");

        _ipu = ipuData;
        Width = BitConverter.ToUInt16(ipuData, 8);
        Height = BitConverter.ToUInt16(ipuData, 10);
        int declaredFrames = BitConverter.ToInt32(ipuData, 12);
        if (Width <= 0 || Height <= 0 || (Width & 15) != 0 || (Height & 15) != 0)
            throw new InvalidDataException($"Invalid PS2 IPU dimensions {Width}x{Height}.");

        int pos = 16;
        while (pos + 4 <= ipuData.Length)
        {
            int end = -1;
            for (int i = pos; i + 4 <= ipuData.Length; i++)
            {
                if (ipuData[i] == 0 && ipuData[i + 1] == 0 && ipuData[i + 2] == 1
                    && (ipuData[i + 3] == 0xB0 || ipuData[i + 3] == 0xB1))
                {
                    end = i;
                    break;
                }
            }
            if (end <= pos) break;
            _frames.Add((pos, end));
            bool movieEnd = ipuData[end + 3] == 0xB1;
            pos = end + 4;
            if (movieEnd || (declaredFrames > 0 && _frames.Count >= declaredFrames)) break;
        }

        if (_frames.Count == 0)
            throw new InvalidDataException("PS2 IPU movie contains no frames.");

        _rgbBuffer = new byte[Width * Height * 3];
        Sound = new SilentSound(Seconds);

        // Feed MPEG-2 sequence header + sequence extension once
        byte[] seq =
        {
            0x00, 0x00, 0x01, 0xB3,
            (byte)(Width >> 4),
            (byte)(((Width & 0xF) << 4) | (Height >> 8)),
            (byte)(Height & 0xFF),
            0x25, // 4:3, 30 fps
            0xFF, 0xFF, 0xE0, 0x20,
            0x00, 0x00, 0x01, 0xB5, 0x14, 0x8A, 0x00, 0x01, 0x00, 0x00,
        };
        _decoder.Feed(seq, 0, seq.Length);
    }

    public static Ps2IpuMovie Open(string path) => new(File.ReadAllBytes(path));

    public bool TryReadPicture(out MoviePicture? picture)
    {
        while (true)
        {
            if (_decoder.TryDecodeFrame(out var frame) && frame != null)
            {
                frame.WriteRgb(_rgbBuffer);
                var copy = new byte[_rgbBuffer.Length];
                Buffer.BlockCopy(_rgbBuffer, 0, copy, 0, copy.Length);
                picture = new MoviePicture(Width, Height, copy);
                return true;
            }
            if (_nextFeedIndex < _frames.Count)
            {
                FeedFrame(_frames[_nextFeedIndex++]);
                continue;
            }
            if (!_finished)
            {
                _finished = true;
                byte[] seqEnd = { 0x00, 0x00, 0x01, 0xB7 };
                _decoder.Feed(seqEnd, 0, seqEnd.Length);
                _decoder.Finish();
                continue;
            }
            picture = null;
            return false;
        }
    }

    private void FeedFrame((int Start, int End) range)
    {
        byte hdr = _ipu[range.Start];
        int dcPrec = hdr & 0x03;
        if (dcPrec > 2) dcPrec = 2;
        int fpd = ((hdr >> 2) & 1) == 0 ? 1 : 0;
        int altScan = (hdr >> 4) & 1;
        int intraVlc = (hdr >> 5) & 1;
        int qScaleType = (hdr >> 6) & 1;

        byte[] picHeader =
        {
            0x00, 0x00, 0x01, 0x00, 0x00, 0x0F, 0xFF, 0xF8,
            0x00, 0x00, 0x01, 0xB5,
            0x8F, 0xFF,
            (byte)(0xF0 | (dcPrec << 2) | 3),
            (byte)((fpd << 6) | (qScaleType << 4) | (intraVlc << 3) | (altScan << 2) | 1),
            0x80,
            0x00, 0x00, 0x01, 0x01,
        };
        _decoder.Feed(picHeader, 0, picHeader.Length);

        // Prepend 7-bit MPEG-2 slice prefix: qsc=1 (00001), extra_bit_slice=0, mb_addr_inc=1 (1)
        int payloadStart = range.Start + 1;
        int payloadLen = range.End - payloadStart;
        var shifted = new byte[payloadLen + 1];
        int carry = 0b0000101; // 7 bits waiting to be placed at MSB
        for (int i = 0; i < payloadLen; i++)
        {
            byte b = _ipu[payloadStart + i];
            shifted[i] = (byte)((carry << 1) | (b >> 7));
            carry = b & 0x7F;
        }
        shifted[payloadLen] = (byte)(carry << 1);
        _decoder.Feed(shifted, 0, shifted.Length);
    }

    public void Dispose() { }
}
