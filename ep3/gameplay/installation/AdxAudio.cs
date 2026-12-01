// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;

namespace Wol.Games.Saga3.Installation;

/// <summary>Decoded 16-bit little-endian interleaved PCM audio from a retail CRI ADX stream.</summary>
public readonly record struct DecodedAudio(byte[] Pcm, int SampleRate, int Channels, int TotalSamples);

/// <summary>
/// Pure C# decoder for unencrypted CRI ADX v3/v4 4-bit ADPCM audio (<c>snd/adx/**/*.adx</c> and <c>.sfd</c> audio).
/// </summary>
public static class AdxAudio
{
    public static DecodedAudio Decode(byte[] data)
    {
        if (data.Length < 20 || data[0] != 0x80 || data[1] != 0x00)
            throw new InvalidDataException("Not a valid CRI ADX stream.");

        int dataOffset = ReadU16BE(data, 2) + 4;
        byte encoding = data[4];
        byte blockSize = data[5];
        byte bitsPerSample = data[6];
        byte channels = data[7];
        int sampleRate = ReadI32BE(data, 8);
        int totalSamples = ReadI32BE(data, 12);
        int highpassFrequency = ReadU16BE(data, 16);

        if (encoding != 3 || blockSize != 18 || bitsPerSample != 4 || channels is < 1 or > 2 || sampleRate <= 0)
            throw new InvalidDataException($"Unsupported ADX header (enc={encoding}, blk={blockSize}, bps={bitsPerSample}, ch={channels}, rate={sampleRate}).");
        if (dataOffset < 20 || dataOffset > data.Length)
            throw new InvalidDataException("ADX data offset is out of bounds.");

        // Standard CRI ADX 2-tap IIR filter coefficients from highpass cutoff frequency
        double a = Math.Sqrt(2.0) - Math.Cos(2.0 * Math.PI * highpassFrequency / sampleRate);
        double b = Math.Sqrt(2.0) - 1.0;
        double c = (a - Math.Sqrt((a + b) * (a - b))) / b;
        int coef1 = (int)Math.Floor(c * 8192.0);
        int coef2 = (int)Math.Floor(-(c * c) * 4096.0);

        int samplesPerFrame = (blockSize - 2) * 2; // 32 samples per 18-byte frame
        int bytesPerChannelGroup = blockSize * channels;
        int availableFrames = (data.Length - dataOffset) / bytesPerChannelGroup;
        int maxSamples = availableFrames * samplesPerFrame;
        int outSamples = totalSamples > 0 ? Math.Min(totalSamples, maxSamples) : maxSamples;

        var pcm = new byte[outSamples * channels * 2];
        var hist1 = new int[channels];
        var hist2 = new int[channels];
        var frameBuf = new short[channels, samplesPerFrame];

        int sampleCursor = 0;
        int src = dataOffset;

        for (int frame = 0; frame < availableFrames && sampleCursor < outSamples; frame++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                int scale = ReadU16BE(data, src) + 1;
                int s1 = hist1[ch];
                int s2 = hist2[ch];
                int pos = src + 2;

                for (int i = 0; i < samplesPerFrame; i += 2)
                {
                    byte packed = data[pos++];
                    int hi = (packed >> 4) & 0x0f;
                    if (hi >= 8) hi -= 16;
                    int sample0 = hi * scale + ((coef1 * s1 + coef2 * s2) >> 12);
                    sample0 = Math.Clamp(sample0, short.MinValue, short.MaxValue);
                    s2 = s1;
                    s1 = sample0;
                    frameBuf[ch, i] = (short)sample0;

                    int lo = packed & 0x0f;
                    if (lo >= 8) lo -= 16;
                    int sample1 = lo * scale + ((coef1 * s1 + coef2 * s2) >> 12);
                    sample1 = Math.Clamp(sample1, short.MinValue, short.MaxValue);
                    s2 = s1;
                    s1 = sample1;
                    frameBuf[ch, i + 1] = (short)sample1;
                }

                hist1[ch] = s1;
                hist2[ch] = s2;
                src += blockSize;
            }

            int take = Math.Min(samplesPerFrame, outSamples - sampleCursor);
            for (int i = 0; i < take; i++)
            {
                int dst = (sampleCursor + i) * channels * 2;
                for (int ch = 0; ch < channels; ch++)
                {
                    short val = frameBuf[ch, i];
                    pcm[dst + ch * 2] = (byte)(val & 0xff);
                    pcm[dst + ch * 2 + 1] = (byte)((val >> 8) & 0xff);
                }
            }
            sampleCursor += take;
        }

        return new DecodedAudio(pcm, sampleRate, channels, outSamples);
    }

    private static int ReadU16BE(byte[] data, int at) => (data[at] << 8) | data[at + 1];
    private static int ReadI32BE(byte[] data, int at) => (data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];
}
