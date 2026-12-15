// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Games.Saga3.Installation;

namespace Wol.Games.Saga3.Tests;

/// <summary>Godot headless contract: verifies both retail US Xenosaga Episode III discs and their archive sets.</summary>
public partial class DiscContracts : Node
{
    public override void _Ready()
    {
        string disc1Path = "";
        string disc2Path = "";
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--disc1=", StringComparison.Ordinal)) disc1Path = arg["--disc1=".Length..];
            else if (arg.StartsWith("--disc2=", StringComparison.Ordinal)) disc2Path = arg["--disc2=".Length..];
            else if (arg.StartsWith("--disc=", StringComparison.Ordinal)) disc1Path = arg["--disc=".Length..];
        }

        try
        {
            using var disc1 = RetailDisc.OpenDisc1(disc1Path);
            using var disc2 = RetailDisc.OpenDisc2(disc2Path);
            var set0 = new RetailArchive(disc1, 0);
            var set1 = new RetailArchive(disc1, 1);
            var set2 = new RetailArchive(disc2, 2);
            GD.Print($"DISC_CONTRACTS_OK: set0={set0.Count} set1={set1.Count} set2={set2.Count}");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("DISC_CONTRACTS_FAILED: " + error);
            GetTree().Quit(1);
        }
    }
}
