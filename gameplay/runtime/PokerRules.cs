// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Wol.Games.Saga.Runtime;

public enum PokerSuit { Spades, Hearts, Diamonds, Clubs, Joker }

public enum PokerHandRank
{
    None = 0,
    JacksOrBetter = 1,
    TwoPair = 2,
    ThreeOfAKind = 3,
    Straight = 4,
    Flush = 5,
    FullHouse = 6,
    FourOfAKind = 7,
    StraightFlush = 8,
    RoyalFlush = 9,
    FiveOfAKind = 10,
}

public enum PokerPhase { Betting, Holding, DoubleUp }

public readonly record struct PokerCard(PokerSuit Suit, int Rank)
{
    public bool IsJoker => Suit == PokerSuit.Joker;

    public string Label()
    {
        if (IsJoker) return "JOKER";
        string r = Rank switch
        {
            11 => "J",
            12 => "Q",
            13 => "K",
            14 => "A",
            _ => Rank.ToString(),
        };
        string s = Suit switch
        {
            PokerSuit.Spades => "S",
            PokerSuit.Hearts => "H",
            PokerSuit.Diamonds => "D",
            PokerSuit.Clubs => "C",
            _ => "?",
        };
        return r + s;
    }
}

/// <summary>
/// Pure Durandal Casino 5-Card Draw Poker rules (52-card deck + Wild Joker, hand evaluation, and retail OV11.OVL payout table).
/// </summary>
public static class PokerRules
{
    /// <summary>Retail Durandal Casino poker coin rates (<c>OV11.OVL</c> <c>PokerCoinRate</c> at <c>0x00a0b0e8</c>).</summary>
    public static readonly int[] CoinRates = { 5, 10, 30, 100 };

    /// <summary>Retail Durandal Casino poker payout multipliers (<c>OV11.OVL</c> <c>PokerRate</c> at <c>0x00a0b0f8</c>).</summary>
    public static int PayoutMultiplier(PokerHandRank rank) => rank switch
    {
        PokerHandRank.FiveOfAKind => 100,
        PokerHandRank.RoyalFlush => 100,
        PokerHandRank.StraightFlush => 50,
        PokerHandRank.FourOfAKind => 20,
        PokerHandRank.FullHouse => 10,
        PokerHandRank.Flush => 7,
        PokerHandRank.Straight => 5,
        PokerHandRank.ThreeOfAKind => 3,
        PokerHandRank.TwoPair => 2,
        PokerHandRank.JacksOrBetter => 1,
        _ => 0,
    };

    /// <summary>Evaluates a 5-card poker hand, supporting Wild Joker(s).</summary>
    public static PokerHandRank EvaluateHand(ReadOnlySpan<PokerCard> cards)
    {
        if (cards.Length != 5) return PokerHandRank.None;
        int jokers = 0;
        var normals = new List<PokerCard>(5);
        for (int i = 0; i < 5; i++)
        {
            if (cards[i].IsJoker) jokers++;
            else normals.Add(cards[i]);
        }

        if (jokers == 0) return EvaluateNoJoker(normals);

        PokerHandRank best = PokerHandRank.None;
        foreach (PokerSuit s in new[] { PokerSuit.Spades, PokerSuit.Hearts, PokerSuit.Diamonds, PokerSuit.Clubs })
        {
            for (int r = 2; r <= 14; r++)
            {
                var candidate = new List<PokerCard>(normals) { new PokerCard(s, r) };
                while (candidate.Count < 5) candidate.Add(new PokerCard(s, r));
                var rank = EvaluateNoJoker(candidate);
                if (rank > best) best = rank;
            }
        }
        return best;
    }

    public static void RefillShuffledDeck(List<PokerCard> deck, Random rng)
    {
        deck.Clear();
        foreach (PokerSuit s in new[] { PokerSuit.Spades, PokerSuit.Hearts, PokerSuit.Diamonds, PokerSuit.Clubs })
            for (int r = 2; r <= 14; r++)
                deck.Add(new PokerCard(s, r));
        deck.Add(new PokerCard(PokerSuit.Joker, 15));
        for (int i = deck.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (deck[i], deck[j]) = (deck[j], deck[i]);
        }
    }

    private static PokerHandRank EvaluateNoJoker(List<PokerCard> cards)
    {
        var groups = cards.GroupBy(c => c.Rank).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).ToList();
        if (groups[0].Count() == 5) return PokerHandRank.FiveOfAKind;
        bool flush = cards.All(c => c.Suit == cards[0].Suit);
        var ranks = cards.Select(c => c.Rank).OrderBy(r => r).ToArray();
        bool straight = IsStraight(ranks);
        bool royal = straight && ranks[0] == 10 && ranks[4] == 14;
        if (flush && royal) return PokerHandRank.RoyalFlush;
        if (flush && straight) return PokerHandRank.StraightFlush;
        if (groups[0].Count() == 4) return PokerHandRank.FourOfAKind;
        if (groups[0].Count() == 3 && groups.Count > 1 && groups[1].Count() == 2) return PokerHandRank.FullHouse;
        if (flush) return PokerHandRank.Flush;
        if (straight) return PokerHandRank.Straight;
        if (groups[0].Count() == 3) return PokerHandRank.ThreeOfAKind;
        if (groups[0].Count() == 2 && groups.Count > 1 && groups[1].Count() == 2) return PokerHandRank.TwoPair;
        if (groups[0].Count() == 2 && groups[0].Key >= 11) return PokerHandRank.JacksOrBetter;
        return PokerHandRank.None;
    }

    private static bool IsStraight(int[] sorted)
    {
        if (sorted[0] == 2 && sorted[1] == 3 && sorted[2] == 4 && sorted[3] == 5 && sorted[4] == 14) return true;
        for (int i = 1; i < sorted.Length; i++)
            if (sorted[i] != sorted[i - 1] + 1) return false;
        return true;
    }
}
