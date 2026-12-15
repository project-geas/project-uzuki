// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Wol.Engine.Install.PS2;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Resolves a dual-disc US Xenosaga Episode II or III pair from a single user-selected disc path
/// (or a <c>disc1;disc2</c> CLI pair) by verifying candidate <c>.iso</c> files in the same directory
/// against the retail Disc 1 and Disc 2 catalogs.
/// </summary>
public static class DualDiscLocator
{
    public static (string Disc1, string Disc2) Resolve(
        string discPath,
        Func<string, IPS2Disc> openDisc1,
        Func<string, IPS2Disc> openDisc2,
        string episodeName)
    {
        if (string.IsNullOrWhiteSpace(discPath))
            throw new InvalidDataException($"Choose your {episodeName} Disc 1 ISO (with Disc 2 ISO in the same folder).");

        if (discPath.Contains(';', StringComparison.Ordinal))
        {
            string[] parts = discPath.Split(';', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                return (parts[0], parts[1]);
        }

        string fullPath = Path.GetFullPath(discPath);
        string? dir = Path.GetDirectoryName(fullPath);
        string? disc1 = TryMatch(fullPath, openDisc1) ? fullPath : null;
        string? disc2 = disc1 == null && TryMatch(fullPath, openDisc2) ? fullPath : null;

        if (dir != null && Directory.Exists(dir))
        {
            foreach (string candidate in Directory.EnumerateFiles(dir, "*.iso"))
            {
                if (string.Equals(Path.GetFullPath(candidate), fullPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (disc1 == null && TryMatch(candidate, openDisc1)) disc1 = candidate;
                else if (disc2 == null && TryMatch(candidate, openDisc2)) disc2 = candidate;
                if (disc1 != null && disc2 != null) break;
            }
        }

        if (disc1 == null || disc2 == null)
        {
            throw new InvalidDataException(
                $"Both US {episodeName} disc images (Disc 1 and Disc 2) are required. " +
                "Place both retail ISO files in the same folder and choose either disc.");
        }

        return (disc1, disc2);
    }

    private static bool TryMatch(string path, Func<string, IPS2Disc> open)
    {
        try
        {
            using var disc = open(path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
