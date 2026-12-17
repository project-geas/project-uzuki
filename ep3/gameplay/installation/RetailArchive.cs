// SPDX-License-Identifier: AGPL-3.0-only
using Wol.Engine.Install.PS2;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// One of Xenosaga Episode III's archive sets (<c>X3.0x</c> common on both discs, <c>X3.1x</c> on Disc 1,
/// <c>X3.2x</c> on Disc 2).
/// </summary>
public sealed class RetailArchive : SplitRetailArchive
{
    private static readonly string[][] SetParts =
    {
        new[] { "X3.00", "X3.01", "X3.02" },
        new[] { "X3.10", "X3.11", "X3.12", "X3.13" },
        new[] { "X3.20", "X3.21", "X3.22", "X3.23" },
    };

    public RetailArchive(IPS2Disc disc, int set) : base(disc, set, SetParts) { }
}
