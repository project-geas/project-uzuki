// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Xenosaga Episode I's retail US disc (SLUS-20469): the identity and per-file digests the shared engine's
/// PlayStation 2 disc verifies, so only a genuine, unmodified retail disc can be installed.
/// <para>
/// The disc is reached through the console's own contract; the engine's reader is named here and nowhere else in the
/// game, so the game depends on the PlayStation 2's surface and not on the engine that offers it.
/// </para>
/// </summary>
public static class RetailDisc
{
    /// <summary>The retail disc records no volume identifier; it is identified by its boot line and digests.</summary>
    public const string VolumeIdentifier = "";

    /// <summary>SHA-256 of every file on both layers of the retail US disc (embedded from gameplay/installation/retail_digests.json).</summary>
    private static readonly Dictionary<string, string> RetailFileDigests = LoadDigests();

    private static Dictionary<string, string> LoadDigests()
    {
        using var stream = typeof(RetailDisc).Assembly.GetManifestResourceStream("Wol.Games.Saga.Installation.RetailDigests")
            ?? throw new InvalidOperationException("The embedded retail digest catalog is missing.");
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parsed != null)
            foreach (var (path, digest) in parsed) digests[path] = digest;
        if (digests.Count == 0) throw new InvalidOperationException("The retail digest catalog is empty.");
        return digests;
    }

    /// <summary>The US disc as the shared engine verifies it: identity, boot line and the digests above.</summary>
    public static readonly PS2Catalog Catalog = new("Xenosaga Episode I (US, SLUS-20469)", VolumeIdentifier, "BOOT2 = cdrom0:\\SLUS_204.69;1", RetailFileDigests);

    /// <summary>Opens the player's own copy of the disc and verifies that it is the retail one.</summary>
    /// <param name="path">The disc image the player chose.</param>
    /// <returns>The disc, through the PlayStation 2's own contract.</returns>
    public static IPS2Disc Open(string path) => PS2Disc.Open(path, Catalog);
}
