// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text.Json;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Xenosaga Episode III's retail US discs (Disc 1: SLUS-21389, Disc 2: SLUS-21417): the identities and per-file
/// digests the shared engine's PlayStation 2 disc verifies, so only genuine, unmodified retail discs can be installed.
/// <para>
/// Both discs are reached through the console's own contract (<see cref="IPS2Disc"/>); the engine's concrete reader
/// (<see cref="PS2Disc"/>) is named here and nowhere else in the game.
/// </para>
/// </summary>
public static class RetailDisc
{
    public const string VolumeIdentifier = "";

    private static readonly Dictionary<string, string> Disc1Digests = LoadDigests("Wol.Games.Saga3.Installation.RetailDigestsDisc1");
    private static readonly Dictionary<string, string> Disc2Digests = LoadDigests("Wol.Games.Saga3.Installation.RetailDigestsDisc2");

    private static Dictionary<string, string> LoadDigests(string resourceName)
    {
        using var stream = typeof(RetailDisc).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The embedded retail digest catalog {resourceName} is missing.");
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parsed != null)
            foreach (var (path, digest) in parsed) digests[path] = digest;
        if (digests.Count == 0) throw new InvalidOperationException($"The retail digest catalog {resourceName} is empty.");
        return digests;
    }

    /// <summary>US Disc 1 (SLUS-21389) as verified by the shared engine.</summary>
    public static readonly PS2Catalog Disc1Catalog = new(
        "Xenosaga Episode III Disc 1 (US, SLUS-21389)",
        VolumeIdentifier,
        "BOOT2 = cdrom0:\\SLUS_213.89;1",
        Disc1Digests);

    /// <summary>US Disc 2 (SLUS-21417) as verified by the shared engine.</summary>
    public static readonly PS2Catalog Disc2Catalog = new(
        "Xenosaga Episode III Disc 2 (US, SLUS-21417)",
        VolumeIdentifier,
        "BOOT2 = cdrom0:\\SLUS_214.17;1",
        Disc2Digests);

    /// <summary>Opens and verifies the player's US Disc 1 image (SLUS-21389).</summary>
    public static IPS2Disc OpenDisc1(string path) => PS2Disc.Open(path, Disc1Catalog);

    /// <summary>Opens and verifies the player's US Disc 2 image (SLUS-21417).</summary>
    public static IPS2Disc OpenDisc2(string path) => PS2Disc.Open(path, Disc2Catalog);
}
