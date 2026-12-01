// SPDX-License-Identifier: AGPL-3.0-only

namespace Wol.Games.Saga.Runtime;

public enum SlotsSymbol { Blank, Cherry, Melon, Star, Bell, Bar, Seven }

/// <summary>
/// Pure Durandal Casino 3-reel Slot Machine rules, reel strip, and payout table.
/// </summary>
public static class SlotsRules
{
    public static readonly SlotsSymbol[] ReelStrip =
    {
        SlotsSymbol.Seven, SlotsSymbol.Bar, SlotsSymbol.Bell, SlotsSymbol.Star, SlotsSymbol.Melon, SlotsSymbol.Cherry, SlotsSymbol.Blank,
        SlotsSymbol.Cherry, SlotsSymbol.Melon, SlotsSymbol.Star, SlotsSymbol.Bell, SlotsSymbol.Blank, SlotsSymbol.Cherry, SlotsSymbol.Melon,
    };

    public static int EvaluateMultiplier(SlotsSymbol a, SlotsSymbol b, SlotsSymbol c)
    {
        if (a == b && b == c)
        {
            return a switch
            {
                SlotsSymbol.Seven => 100,
                SlotsSymbol.Bar => 50,
                SlotsSymbol.Bell => 20,
                SlotsSymbol.Star => 15,
                SlotsSymbol.Melon => 10,
                SlotsSymbol.Cherry => 5,
                _ => 0,
            };
        }
        int cherries = (a == SlotsSymbol.Cherry ? 1 : 0) + (b == SlotsSymbol.Cherry ? 1 : 0) + (c == SlotsSymbol.Cherry ? 1 : 0);
        return cherries switch
        {
            2 => 2,
            1 => 1,
            _ => 0,
        };
    }
}
