// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the player's retail disc against the catalog: both layers are read and every file on the disc matches its
/// retail digest. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class DiscContracts : Node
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
            if (image.SecondLayerStart != 2_077_312) throw new InvalidOperationException($"Layer 1 should start at sector 2077312, not {image.SecondLayerStart}.");
            if (image.Sectors.Count != RetailDisc.Catalog.FileDigests.Count) throw new InvalidOperationException($"The disc lists {image.Sectors.Count} files; the catalog records {RetailDisc.Catalog.FileDigests.Count}.");
            foreach (string path in RetailDisc.Catalog.FileDigests.Keys) image.Verify(path);
            GD.Print($"DISC_CONTRACTS_OK: both layers read; all {image.VerifiedFiles.Count} files match the retail US disc");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("DISC_CONTRACTS_FAILED: " + error.Message);
            GetTree().Quit(1);
        }
    }
}
