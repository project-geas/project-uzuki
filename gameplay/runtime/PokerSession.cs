// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga.Runtime;

/// <summary>Godot-free Durandal Casino 5-Card Draw Poker session driving <see cref="IUIOverlay"/>.</summary>
public sealed class PokerSession
{
    private static readonly Rgba32 Backdrop = new(8, 20, 15, 235);

    private readonly IUIOverlay? _overlay;
    private readonly List<PokerCard> _deck = new();
    private readonly PokerCard[] _hand = new PokerCard[5];
    private readonly bool[] _held = new bool[5];
    private Random _rng = Random.Shared;
    private GameState? _state;
    private string _status = "";
    private bool _active;

    public PokerSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public PokerPhase CurrentPhase { get; private set; } = PokerPhase.Betting;
    public int Bet { get; private set; } = PokerRules.CoinRates[1];
    public int PendingPayout { get; private set; }
    public PokerHandRank LastRank { get; private set; }
    public PokerCard DealerCard { get; private set; }
    public PokerCard ChallengerCard { get; private set; }
    public IReadOnlyList<PokerCard> Hand => _hand;
    public IReadOnlyList<bool> Held => _held;
    public bool Active => _active;

    public event Action? Closed;

    public void Open(GameState state, Random? rng = null)
    {
        _state = state;
        _rng = rng ?? Random.Shared;
        CurrentPhase = PokerPhase.Betting;
        PendingPayout = 0;
        LastRank = PokerHandRank.None;
        _active = true;
        _status = "Place your bet and Deal!";
        Refresh();
    }

    public void Close()
    {
        if (PendingPayout > 0) Collect();
        _active = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public bool Deal(int bet = 10)
    {
        if (_state == null || CurrentPhase != PokerPhase.Betting || bet <= 0) return false;
        if (!_state.RemoveGold(bet)) { _status = $"Need {bet} G to deal (have {_state.Gold} G)."; Refresh(); return false; }
        Bet = bet;
        PendingPayout = 0;
        LastRank = PokerHandRank.None;
        PokerRules.RefillShuffledDeck(_deck, _rng);
        for (int i = 0; i < 5; i++) { _hand[i] = DrawCard(); _held[i] = false; }
        CurrentPhase = PokerPhase.Holding;
        _status = "Select cards to HOLD, then press Draw.";
        Refresh();
        return true;
    }

    public void ToggleHold(int index)
    {
        if (CurrentPhase != PokerPhase.Holding || (uint)index >= 5) return;
        _held[index] = !_held[index];
        Refresh();
    }

    public PokerHandRank Draw()
    {
        if (CurrentPhase != PokerPhase.Holding) return PokerHandRank.None;
        for (int i = 0; i < 5; i++) if (!_held[i]) _hand[i] = DrawCard();
        LastRank = PokerRules.EvaluateHand(_hand);
        PendingPayout = Bet * PokerRules.PayoutMultiplier(LastRank);
        if (PendingPayout > 0)
        {
            CurrentPhase = PokerPhase.DoubleUp;
            DealerCard = DrawCard();
            ChallengerCard = default;
            _status = $"{LastRank}! Won {PendingPayout} G — Double Up (High/Low vs {DealerCard.Label()}) or Collect?";
        }
        else
        {
            CurrentPhase = PokerPhase.Betting;
            _status = "No winning hand. Try again!";
        }
        Refresh();
        return LastRank;
    }

    public bool GuessDoubleUp(bool higher)
    {
        if (CurrentPhase != PokerPhase.DoubleUp || PendingPayout <= 0) return false;
        if (_deck.Count < 2) PokerRules.RefillShuffledDeck(_deck, _rng);
        ChallengerCard = DrawCard();
        int dealerVal = DealerCard.IsJoker ? 15 : DealerCard.Rank;
        int chalVal = ChallengerCard.IsJoker ? 15 : ChallengerCard.Rank;
        if (chalVal == dealerVal)
        {
            _status = $"Push ({ChallengerCard.Label()} ties {DealerCard.Label()}). Payout stays {PendingPayout} G.";
            DealerCard = DrawCard();
            Refresh();
            return true;
        }
        bool won = higher ? chalVal > dealerVal : chalVal < dealerVal;
        if (won)
        {
            PendingPayout *= 2;
            _status = $"Double Up WIN! {ChallengerCard.Label()} vs {DealerCard.Label()} -> {PendingPayout} G!";
            DealerCard = DrawCard();
            Refresh();
            return true;
        }
        PendingPayout = 0;
        CurrentPhase = PokerPhase.Betting;
        _status = $"Double Up LOST ({ChallengerCard.Label()} vs {DealerCard.Label()}).";
        Refresh();
        return false;
    }

    public void Collect()
    {
        if (PendingPayout > 0 && _state != null)
        {
            _state.AddGold(PendingPayout);
            _status = $"Collected {PendingPayout} G! Total Gold: {_state.Gold} G.";
            PendingPayout = 0;
        }
        CurrentPhase = PokerPhase.Betting;
        Refresh();
    }

    private PokerCard DrawCard()
    {
        if (_deck.Count == 0) PokerRules.RefillShuffledDeck(_deck, _rng);
        var card = _deck[^1];
        _deck.RemoveAt(_deck.Count - 1);
        return card;
    }

    private void OnAction(string id)
    {
        if (id.StartsWith("hold_", StringComparison.Ordinal) && int.TryParse(id[5..], out int idx)) { ToggleHold(idx); return; }
        switch (id)
        {
            case "bet":
                if (CurrentPhase == PokerPhase.Betting)
                {
                    int rateIdx = Array.IndexOf(PokerRules.CoinRates, Bet);
                    Bet = PokerRules.CoinRates[(rateIdx + 1) % PokerRules.CoinRates.Length];
                    Refresh();
                }
                break;
            case "deal_draw":
                if (CurrentPhase == PokerPhase.Betting) Deal(Bet);
                else if (CurrentPhase == PokerPhase.Holding) Draw();
                break;
            case "high": GuessDoubleUp(true); break;
            case "low": GuessDoubleUp(false); break;
            case "collect": Collect(); break;
            case "leave": Close(); break;
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_active) return;
        string cards = string.Join("   ", System.Linq.Enumerable.Range(0, 5).Select(i =>
        {
            string face = CurrentPhase == PokerPhase.Betting && _hand[i].Rank == 0 ? "--" : _hand[i].Label();
            return _held[i] && CurrentPhase == PokerPhase.Holding ? $"[HOLD {face}]" : $"[ {face} ]";
        }));
        string dbl = CurrentPhase == PokerPhase.DoubleUp ? $"\nDouble-Up: Dealer shows {DealerCard.Label()}  |  Stake: {PendingPayout} G" : "";
        var buttons = new List<UIPanelButton>();
        if (CurrentPhase == PokerPhase.Holding)
            for (int i = 0; i < 5; i++) buttons.Add(new($"hold_{i}", _held[i] ? $"Unhold #{i + 1}" : $"Hold #{i + 1}"));
        if (CurrentPhase == PokerPhase.Betting)
            buttons.Add(new("bet", $"Bet: {Bet} G"));
        buttons.Add(new("deal_draw", CurrentPhase == PokerPhase.Holding ? "Draw" : $"Deal ({Bet} G)", CurrentPhase == PokerPhase.DoubleUp, true));
        buttons.Add(new("high", "Double: High", CurrentPhase != PokerPhase.DoubleUp));
        buttons.Add(new("low", "Double: Low", CurrentPhase != PokerPhase.DoubleUp));
        buttons.Add(new("collect", "Collect", PendingPayout <= 0));
        buttons.Add(new("leave", "Leave"));
        _overlay.Present(new UIPanelDocument($"DURANDAL CASINO — POKER  |  Gold: {_state?.Gold ?? 0} G  |  Bet: {Bet} G", cards + dbl, _status, buttons, Backdrop, 560f));
    }
}
