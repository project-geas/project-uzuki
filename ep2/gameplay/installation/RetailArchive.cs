// SPDX-License-Identifier: AGPL-3.0-only
using Wol.Engine.Install.PS2;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// One of Xenosaga Episode II's archive sets (<c>XENOSAGA.0x</c> common on both discs, <c>XENOSAGA.1x</c> on Disc 1,
/// <c>XENOSAGA.2x</c> on Disc 2).
/// </summary>
public sealed class RetailArchive : SplitRetailArchive
{
    private static readonly string[][] SetParts =
    {
        new[] { "XENOSAGA.00", "XENOSAGA.01", "XENOSAGA.02" },
        new[] { "XENOSAGA.10", "XENOSAGA.11", "XENOSAGA.12", "XENOSAGA.13", "XENOSAGA.14" },
        new[] { "XENOSAGA.20", "XENOSAGA.21", "XENOSAGA.22", "XENOSAGA.23", "XENOSAGA.24" },
    };

    public RetailArchive(IPS2Disc disc, int set) : base(disc, set, SetParts) { }
}
