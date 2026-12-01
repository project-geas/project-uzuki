// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using Godot;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Headless validation contracts for Xenosaga Episode I minigames:
/// 1. Durandal Casino Poker (52 cards + Wild Joker hand evaluator, Deal/Hold/Draw, High/Low Double-Up, Gold payouts)
/// 2. Xenocard collectible card duel (Battle/Event/Situation cards, 3-lane combat, CPU AI, Victory Gold reward)
/// 3. Woglinde Driller Game (<c>Place 160</c> / <c>ST0160</c> crane controller, container smashing, mission clear)
/// </summary>
public partial class MinigameContracts : Node
{
    public override async void _Ready()
    {
        try
        {
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);

            VerifyPokerHands();
            await VerifyPokerSession();
            await VerifyXenocardDuel();
            await VerifyAgwsArena();
            await VerifySlots();
            await VerifyDrillerGame(content);

            GD.Print("MINIGAME_CONTRACTS_OK: Poker (all 10 ranks + Joker + Double-Up), Xenocard (full duel + CPU + reward), AGWS Arena (3-tier ladder), Casino Slots, and Driller Game (Place 160/140 crane) validated");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("MINIGAME_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    private static void VerifyPokerHands()
    {
        static PokerCard C(PokerSuit s, int r) => new(s, r);
        var joker = new PokerCard(PokerSuit.Joker, 15);

        AssertRank("FiveOfAKind (with Joker)", PokerHandRank.FiveOfAKind,
            C(PokerSuit.Spades, 14), C(PokerSuit.Hearts, 14), C(PokerSuit.Diamonds, 14), C(PokerSuit.Clubs, 14), joker);
        AssertRank("RoyalFlush", PokerHandRank.RoyalFlush,
            C(PokerSuit.Spades, 10), C(PokerSuit.Spades, 11), C(PokerSuit.Spades, 12), C(PokerSuit.Spades, 13), C(PokerSuit.Spades, 14));
        AssertRank("RoyalFlush (with Joker)", PokerHandRank.RoyalFlush,
            C(PokerSuit.Hearts, 10), C(PokerSuit.Hearts, 11), joker, C(PokerSuit.Hearts, 13), C(PokerSuit.Hearts, 14));
        AssertRank("StraightFlush", PokerHandRank.StraightFlush,
            C(PokerSuit.Clubs, 5), C(PokerSuit.Clubs, 6), C(PokerSuit.Clubs, 7), C(PokerSuit.Clubs, 8), C(PokerSuit.Clubs, 9));
        AssertRank("FourOfAKind", PokerHandRank.FourOfAKind,
            C(PokerSuit.Spades, 8), C(PokerSuit.Hearts, 8), C(PokerSuit.Diamonds, 8), C(PokerSuit.Clubs, 8), C(PokerSuit.Spades, 2));
        AssertRank("FullHouse", PokerHandRank.FullHouse,
            C(PokerSuit.Spades, 9), C(PokerSuit.Hearts, 9), C(PokerSuit.Diamonds, 9), C(PokerSuit.Clubs, 4), C(PokerSuit.Spades, 4));
        AssertRank("Flush", PokerHandRank.Flush,
            C(PokerSuit.Diamonds, 2), C(PokerSuit.Diamonds, 5), C(PokerSuit.Diamonds, 8), C(PokerSuit.Diamonds, 11), C(PokerSuit.Diamonds, 14));
        AssertRank("Straight (A-2-3-4-5)", PokerHandRank.Straight,
            C(PokerSuit.Spades, 14), C(PokerSuit.Hearts, 2), C(PokerSuit.Diamonds, 3), C(PokerSuit.Clubs, 4), C(PokerSuit.Spades, 5));
        AssertRank("ThreeOfAKind", PokerHandRank.ThreeOfAKind,
            C(PokerSuit.Spades, 7), C(PokerSuit.Hearts, 7), C(PokerSuit.Diamonds, 7), C(PokerSuit.Clubs, 3), C(PokerSuit.Spades, 11));
        AssertRank("TwoPair", PokerHandRank.TwoPair,
            C(PokerSuit.Spades, 6), C(PokerSuit.Hearts, 6), C(PokerSuit.Diamonds, 10), C(PokerSuit.Clubs, 10), C(PokerSuit.Spades, 2));
        AssertRank("JacksOrBetter", PokerHandRank.JacksOrBetter,
            C(PokerSuit.Spades, 11), C(PokerSuit.Hearts, 11), C(PokerSuit.Diamonds, 3), C(PokerSuit.Clubs, 7), C(PokerSuit.Spades, 9));
        AssertRank("None (low pair)", PokerHandRank.None,
            C(PokerSuit.Spades, 10), C(PokerSuit.Hearts, 10), C(PokerSuit.Diamonds, 3), C(PokerSuit.Clubs, 7), C(PokerSuit.Spades, 9));
        GD.Print("MINIGAME_OK: Poker evaluator verified for all 10 hand ranks + Wild Joker");
    }

    private static void AssertRank(string label, PokerHandRank expected, params PokerCard[] cards)
    {
        var got = PokerRules.EvaluateHand(cards);
        if (got != expected) throw new InvalidOperationException($"Poker {label}: expected {expected}, got {got}.");
    }

    private async System.Threading.Tasks.Task VerifyPokerSession()
    {
        var state = new GameState();
        state.AddGold(500);
        var poker = new PokerSession();

        poker.Open(state, new Random(42));
        int wins = 0, doubleUps = 0;
        for (int round = 0; round < 30 && state.Gold >= 10; round++)
        {
            if (!poker.Deal(10)) throw new InvalidOperationException("Poker Deal(10) failed with sufficient Gold.");
            // Hold any Joker or pair/high card.
            for (int i = 0; i < 5; i++)
                if (poker.Hand[i].IsJoker || poker.Hand[i].Rank >= 11) poker.ToggleHold(i);
            var rank = poker.Draw();
            if (rank != PokerHandRank.None)
            {
                wins++;
                if (poker.CurrentPhase == PokerPhase.DoubleUp)
                {
                    int beforeDouble = poker.PendingPayout;
                    bool guessHigh = poker.DealerCard.Rank < 8;
                    if (poker.GuessDoubleUp(guessHigh) && poker.PendingPayout >= beforeDouble) doubleUps++;
                    if (poker.PendingPayout > 0)
                    {
                        int goldBefore = state.Gold;
                        int expected = poker.PendingPayout;
                        poker.Collect();
                        if (state.Gold != goldBefore + expected)
                            throw new InvalidOperationException($"Poker Collect did not pay {expected} G.");
                    }
                }
            }
        }
        poker.Close();
                if (wins == 0) throw new InvalidOperationException("Poker session produced 0 winning hands in 30 rounds.");
        GD.Print($"MINIGAME_OK: Poker session played 30 rounds (wins={wins}, doubleUpSuccesses={doubleUps}, finalGold={state.Gold})");
    }

    private async System.Threading.Tasks.Task VerifyXenocardDuel()
    {
        var state = new GameState();
        var card = new XenocardSession();

        int victories = 0;
        for (int seed = 1; seed <= 10 && victories == 0; seed++)
        {
            card.Open(state, new Random(seed));
            int safety = 0;
            while (card.Result == XenocardOutcome.Ongoing && safety++ < 40)
            {
                // Play a Battle card and any Event/Situation cards in hand.
                for (int i = card.PlayerHand.Count - 1; i >= 0; i--)
                    card.PlayHandCard(i);
                card.ResolveTurn();
            }
            if (card.Result == XenocardOutcome.Ongoing)
                throw new InvalidOperationException($"Xenocard duel (seed={seed}) did not finish within 40 turns.");
            if (card.Result == XenocardOutcome.Victory) victories++;
        }
        card.Close();
                if (victories == 0 || state.Gold < 150)
            throw new InvalidOperationException($"Expected at least one Xenocard victory awarding 150 G (victories={victories}, gold={state.Gold}).");
        GD.Print($"MINIGAME_OK: Xenocard duel completed (victories={victories}, rewardGold={state.Gold})");
    }

    private async System.Threading.Tasks.Task VerifyAgwsArena()
    {
        var state = new GameState();
        var arena = new AgwsArenaSession();

        // Fight and clear all 3 Arena tiers (AG-01 Scout, AG-03 Striker, AG-05 Champion) using AG-02 Heavy.
        arena.Open(state, frameIndex: 1, tier: 0, rng: new Random(7));
        for (int tier = 0; tier < AgwsArenaRules.ArenaOpponents.Length; tier++)
        {
            if (tier > 0) arena.StartMatch(tier);
            int turn = 0;
            while (arena.Result == AgwsOutcome.Ongoing && turn < 40)
            {
                var p = arena.PlayerMech!;
                var action = p.En >= 60 ? AgwsActionKind.Special
                    : p.En >= 30 ? AgwsActionKind.Weapon
                    : turn % 3 == 0 ? AgwsActionKind.Guard
                    : AgwsActionKind.Strike;
                arena.ExecuteAction(action);
                turn++;
            }
            if (arena.Result != AgwsOutcome.Victory)
                throw new InvalidOperationException($"AGWS Arena Tier {tier + 1} did not end in Victory (result={arena.Result} after {turn} turns).");
        }
        arena.Close();
                if (arena.Wins != 3 || state.Gold != 1400)
            throw new InvalidOperationException($"Expected 3 Arena wins and 1400 G reward, got wins={arena.Wins} gold={state.Gold}.");
        GD.Print($"MINIGAME_OK: AGWS Battling Arena cleared all 3 tiers (wins={arena.Wins}, rewardGold={state.Gold})");
    }

    private async System.Threading.Tasks.Task VerifySlots()
    {
        if (SlotsRules.EvaluateMultiplier(SlotsSymbol.Seven, SlotsSymbol.Seven, SlotsSymbol.Seven) != 100
            || SlotsRules.EvaluateMultiplier(SlotsSymbol.Bar, SlotsSymbol.Bar, SlotsSymbol.Bar) != 50
            || SlotsRules.EvaluateMultiplier(SlotsSymbol.Bell, SlotsSymbol.Bell, SlotsSymbol.Bell) != 20
            || SlotsRules.EvaluateMultiplier(SlotsSymbol.Cherry, SlotsSymbol.Cherry, SlotsSymbol.Blank) != 2
            || SlotsRules.EvaluateMultiplier(SlotsSymbol.Cherry, SlotsSymbol.Blank, SlotsSymbol.Blank) != 1
            || SlotsRules.EvaluateMultiplier(SlotsSymbol.Blank, SlotsSymbol.Blank, SlotsSymbol.Blank) != 0)
            throw new InvalidOperationException("Slots payout table check failed.");

        var state = new GameState();
        state.AddGold(500);
        var slots = new SlotsSession();

        slots.Open(state, new Random(13));
        int wins = 0;
        for (int spin = 0; spin < 50 && state.Gold >= 10; spin++)
        {
            if (!slots.Spin(10)) throw new InvalidOperationException("Slots Spin(10) failed.");
            if (slots.LastPayout > 0) wins++;
        }
        slots.Close();
                if (wins == 0) throw new InvalidOperationException("Slots produced 0 wins in 50 spins.");
        GD.Print($"MINIGAME_OK: Casino Slots verified (payout table + 50 spins, wins={wins}, finalGold={state.Gold})");
    }

    private async System.Threading.Tasks.Task VerifyDrillerGame(RetailContent content)
    {
        var field = new FieldMap { Presentations = static name => new FieldScene { Name = name }, Name = "TestDrillField" };
        AddChild(field);

        // Verify Place 160 (Driller Game room) spawns the DrillActor (PartsSlot=20) and containers.
        field.Show(content, 160, 1);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var drill160 = field.DrillActor ?? throw new InvalidOperationException("Place 160 (MC_VOK16) did not spawn a DrillActor.");
        if (field.BreakableActors.Count == 0)
            throw new InvalidOperationException("Place 160 (MC_VOK16) has no breakable containers.");

        // Verify Place 140 (Woglinde Hangar Driller) live crane movement + container smash!
        field.Show(content, 140, 1);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var drill = field.DrillActor ?? drill160;
        var crates = field.BreakableActors.Where(a => a.Visible && !a.Gone && a.GetArgument(0, 2) is 2 or 3).ToList();
        if (crates.Count == 0) throw new InvalidOperationException("Place 140 (MC_VOK14) has no visible breakable crates.");

        // Start the Driller crane (DrillCommand(1)) with 10 moves.
        drill.SetArgument(50, 1, 1);
        drill.SetArgument(64, 4, 10);
        if (!field.DrillActive) throw new InvalidOperationException("FieldMap.DrillActive did not become true after DrillCommand(1).");

        // Move the crane over the first crate and drop the drill!
        var target = crates[0];
        var delta = target.Position - drill.Position;
        if (!field.MoveDrill(delta)) throw new InvalidOperationException("FieldMap.MoveDrill failed.");
        int smashed = field.DropDrill();
        for (int f = 0; f < 6; f++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (smashed < 1 || !target.Broken)
            throw new InvalidOperationException($"DropDrill did not smash target crate (smashed={smashed}, broken={target.Broken}).");

        field.QueueFree();
        GD.Print($"MINIGAME_OK: Driller Game verified (Place 160 DrillActor + Place 140 crane smashed {smashed} crate(s), broken={target.Broken}, gone={target.Gone}, movesLeft={drill.GetArgument(64, 4)})");
    }
}
