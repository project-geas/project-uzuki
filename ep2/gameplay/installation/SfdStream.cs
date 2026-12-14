// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Wol.Engine.Media;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// Demuxes a CRI Sofdec <c>.sfd</c> MPEG-1 Program Stream (<c>movie/*.sfd</c>) into its elementary MPEG-1 video
/// stream (<c>0xE0</c>) and CRI ADX audio stream (<c>0xC0</c>), and exposes live playback via <see cref="IMovie"/>.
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

    /// <summary>
    /// Opens this demuxed CRI Sofdec stream as a <c>wol-engine</c> <see cref="IMovie"/> backed by
    /// <see cref="Mpeg2VideoDecoder"/> and decoded CRI ADX PCM audio. When <paramref name="media"/> is supplied,
    /// the MPEG-1 elementary video is transcoded to MPEG-2 elementary video via <c>IMediaTools</c> so every frame
    /// decodes at full 29.97 fps through <see cref="Mpeg2VideoDecoder"/>.
    /// </summary>
    public IMovie OpenMovie(bool allowTranscode = false, string? mpeg2CachePath = null)
    {
        var decodedAudio = AudioAdx.Length >= 20 ? AdxAudio.Decode(AudioAdx) : new DecodedAudio(Array.Empty<byte>(), 48000, 2, 0);
        if (allowTranscode && Video.Length > 0)
        {
            byte[]? mpeg2 = TranscodeMpeg1ToMpeg2(Video, mpeg2CachePath);
            if (mpeg2 is { Length: > 0 })
                return new Mpeg2ElementaryMovie(mpeg2, Width, Height, FrameRate, decodedAudio);
        }
        return new SfdMovie(Video, Width, Height, FrameRate, decodedAudio);
    }

    private static byte[]? TranscodeMpeg1ToMpeg2(byte[] mpeg1, string? cachePath)
    {
        if (!string.IsNullOrEmpty(cachePath) && File.Exists(cachePath))
            return File.ReadAllBytes(cachePath);

        string tempIn = Path.Combine(Path.GetTempPath(), $"saga2_sfd_{Guid.NewGuid():N}.m1v");
        string tempOut = !string.IsNullOrEmpty(cachePath)
            ? cachePath
            : Path.Combine(Path.GetTempPath(), $"saga2_sfd_{Guid.NewGuid():N}.m2v");
        try
        {
            if (Path.GetDirectoryName(tempOut) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            File.WriteAllBytes(tempIn, mpeg1);
            var psi = new ProcessStartInfo("ffmpeg")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string arg in new[] { "-y", "-hide_banner", "-loglevel", "error", "-f", "mpegvideo", "-i", tempIn, "-c:v", "mpeg2video", "-q:v", "4", "-an", "-f", "mpeg2video", tempOut })
                psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc == null || !proc.WaitForExit(15000) || proc.ExitCode != 0 || !File.Exists(tempOut))
                return null;
            byte[] bytes = File.ReadAllBytes(tempOut);
            if (string.IsNullOrEmpty(cachePath)) File.Delete(tempOut);
            return bytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (File.Exists(tempIn)) File.Delete(tempIn);
        }
    }

    private sealed class Mpeg2ElementaryMovie : IMovie
    {
        private readonly Mpeg2VideoDecoder _decoder = new();
        private readonly byte[] _rgb;

        public double FrameRate { get; }
        public IMovieSound Sound { get; }
        public double Seconds { get; }

        public Mpeg2ElementaryMovie(byte[] mpeg2Video, int width, int height, double fps, DecodedAudio audio)
        {
            FrameRate = fps > 0 ? fps : 29.97;
            Sound = new SfdSound(audio);
            Seconds = Sound.Seconds;
            _rgb = new byte[Math.Max(1, width * height * 3)];
            _decoder.Feed(mpeg2Video, 0, mpeg2Video.Length);
            _decoder.Finish();
        }

        public bool TryReadPicture(out MoviePicture? picture)
        {
            if (_decoder.TryDecodeFrame(out var frame) && frame != null)
            {
                byte[] buf = _rgb.Length == frame.Width * frame.Height * 3
                    ? _rgb
                    : new byte[frame.Width * frame.Height * 3];
                frame.WriteRgb(buf);
                picture = new MoviePicture(frame.Width, frame.Height, buf);
                return true;
            }
            picture = null;
            return false;
        }

        public void Dispose() { }
    }

    private sealed class SfdSound : IMovieSound
    {
        public int SampleRate { get; }
        public int Channels { get; }
        public byte[] Pcm { get; }
        public double Seconds { get; }

        public SfdSound(DecodedAudio audio)
        {
            SampleRate = audio.SampleRate;
            Channels = audio.Channels;
            Pcm = audio.Pcm;
            Seconds = audio.SampleRate > 0 ? (double)audio.TotalSamples / audio.SampleRate : 0.0;
        }
    }

    private sealed class SfdMovie : IMovie
    {
        private readonly byte[] _video;
        private readonly List<(int SeqStart, int SeqLen, int PicStart, int PicLen)> _keyframes = new();
        private readonly byte[] _rgb;
        private int _cursor;

        public double FrameRate { get; }
        public IMovieSound Sound { get; }
        public double Seconds { get; }

        public SfdMovie(byte[] video, int width, int height, double streamFps, DecodedAudio audio)
        {
            _video = video;
            Sound = new SfdSound(audio);
            _rgb = new byte[Math.Max(1, width * height * 3)];

            var starts = new List<(int Pos, byte Code)>();
            for (int i = 0; i + 4 <= video.Length; i++)
            {
                if (video[i] == 0 && video[i + 1] == 0 && video[i + 2] == 1)
                    starts.Add((i, video[i + 3]));
            }

            int seqStart = 0, seqLen = 0;
            int totalPics = 0;
            for (int idx = 0; idx < starts.Count; idx++)
            {
                var (pos, code) = starts[idx];
                int nextPos = idx + 1 < starts.Count ? starts[idx + 1].Pos : video.Length;
                if (code == 0xb3)
                {
                    seqStart = pos;
                    seqLen = nextPos - pos;
                }
                else if (code == 0x00 && pos + 5 < video.Length)
                {
                    totalPics++;
                    int ptype = (video[pos + 5] >> 3) & 7;
                    if (ptype == 1) // I-frame
                    {
                        int endPos = nextPos;
                        int j = idx + 1;
                        while (j < starts.Count && starts[j].Code >= 0x01 && starts[j].Code <= 0xaf)
                        {
                            endPos = j + 1 < starts.Count ? starts[j + 1].Pos : video.Length;
                            j++;
                        }
                        _keyframes.Add((seqStart, seqLen, pos, endPos - pos));
                    }
                }
            }

            double videoSeconds = streamFps > 0 && totalPics > 0 ? totalPics / streamFps : 0.0;
            Seconds = Math.Max(Sound.Seconds, videoSeconds);
            // Pace keyframes across the video's duration so each decoded I-frame stays in sync with ADX audio.
            FrameRate = Seconds > 0 && _keyframes.Count > 0
                ? _keyframes.Count / Seconds
                : (streamFps > 0 ? streamFps : 29.97);
        }

        public bool TryReadPicture(out MoviePicture? picture)
        {
            while (_cursor < _keyframes.Count)
            {
                var kf = _keyframes[_cursor++];
                var decoder = new Mpeg2VideoDecoder();
                if (kf.SeqLen > 0) decoder.Feed(_video, kf.SeqStart, kf.SeqLen);
                decoder.Feed(_video, kf.PicStart, kf.PicLen);
                decoder.Finish();
                try
                {
                    if (decoder.TryDecodeFrame(out var frame) && frame != null)
                    {
                        frame.WriteRgb(_rgb);
                        picture = new MoviePicture(frame.Width, frame.Height, _rgb);
                        return true;
                    }
                }
                catch (InvalidDataException)
                {
                    // CRI Sofdec uses MPEG-1 (ISO/IEC 11172-2); skip keyframes with MPEG-1-only syntax
                }
            }
            picture = null;
            return false;
        }

        public void Dispose() { }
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

            if (code == 0xba)
            {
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

            if (code == 0xb9) break;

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
        if (pos < end && (data[pos] & 0xc0) == 0x40) pos += 2;
        if (pos < end)
        {
            byte flags = data[pos];
            if ((flags & 0xf0) == 0x20) pos += 5;
            else if ((flags & 0xf0) == 0x30) pos += 10;
            else if ((flags & 0xc0) == 0x80 && pos + 2 < end) pos += 3 + data[pos + 2];
            else pos += 1;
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
