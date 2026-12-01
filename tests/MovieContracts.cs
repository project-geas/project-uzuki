// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Godot;
using Wol.Engine.Install.PS2;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks that <c>wol-engine</c>'s <see cref="PS2Movie"/> decodes Xenosaga's retail <c>.pss</c> movies directly from
/// the player's verified disc: picture size (512 × 448), frame rate (~29.97), sound duration and decoded RGB frames.
/// Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class MovieContracts : Node
{
    public override void _Ready()
    {
        string disc = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
        try
        {
            if (disc.Length == 0) throw new InvalidOperationException("pass --disc=");
            using var image = RetailDisc.Open(disc);
            var set1 = new RetailArchive(image, 1);
            var set2 = new RetailArchive(image, 2);
            var movies = new (RetailArchive Archive, string Member, double ExpectedSeconds)[]
            {
                (set2, "movie/mpeg2/prologue.pss", 270.0),
                (set2, "movie/mpeg2/10OP.pss", 274.9),
                (set1, "movie/mpeg2/1001_1.pss", 49.8),
            };
            foreach (var (archive, member, expected) in movies)
            {
                using var stream = new MemoryStream(archive.Read(member), writable: false);
                using var movie = new PS2Movie(stream);
                if (Math.Abs(movie.FrameRate - 30000.0 / 1001.0) > 0.1)
                    throw new InvalidOperationException($"{member} frame rate is {movie.FrameRate:F3}, expected ~29.97.");
                if (Math.Abs(movie.Seconds - expected) > 2.0)
                    throw new InvalidOperationException($"{member} audio lasts {movie.Seconds:F1}s, expected ~{expected:F1}s.");
                int decoded = 0;
                while (decoded < 5 && movie.TryReadPicture(out var picture) && picture is { } frame)
                {
                    if (frame.Width != RetailInstallation.MovieWidth || frame.Height != RetailInstallation.MovieHeight)
                        throw new InvalidOperationException($"{member} frame {decoded} is {frame.Width}x{frame.Height}, expected 512x448.");
                    decoded++;
                }
                if (decoded != 5) throw new InvalidOperationException($"{member} decoded only {decoded} frames.");
                GD.Print($"  {member}: 512x448 @ {movie.FrameRate:F2} fps, {movie.Seconds:F1}s ({movie.Sound.SampleRate} Hz {movie.Sound.Channels}ch), {decoded} frames decoded");
            }
            GD.Print("MOVIE_CONTRACTS_OK: wol-engine PS2Movie decodes all opening .pss movies directly from the retail disc");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("MOVIE_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
