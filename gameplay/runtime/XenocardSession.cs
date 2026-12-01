// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga.Runtime;

/// <summary>Godot-free Xenocard collectible card duel session driving <see cref="IUIOverlay"/>.</summary>
public sealed class XenocardSession
{
    private static readonly Rgba32 Backdrop = new(13, 10, 31, 235);

    private readonly IUIOverlay? _overlay;
    private readonly List<XenocardDef> _playerDeck = new();
    private readonly List<XenocardDef> _cpuDeck = new();
    private readonly List<XenocardDef> _playerHand = new();
    private readonly List<XenocardDef> _cpuHand = new();
    private readonly XenocardFieldCard?[] _playerField = new XenocardFieldCard?[3];
    private readonly XenocardFieldCard?[] _cpuField = new XenocardFieldCard?[3];
    private Random _rng = Random.Shared;
    private GameState? _state;
    private int _playerSituationBonus;
    private int _cpuSituationBonus;
    private bool _deployedThisTurn;
    private bool _active;
    private string _log = "";

    public XenocardSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public int PlayerLife { get; private set; }
    public int CpuLife { get; private set; }
    public int Turn { get; private set; }
    public XenocardOutcome Result { get; private set; }
    public IReadOnlyList<XenocardDef> PlayerHand => _playerHand;
    public IReadOnlyList<XenocardFieldCard?> PlayerField => _playerField;
    public IReadOnlyList<XenocardFieldCard?> CpuField => _cpuField;
    public bool Active => _active;

    public event Action? Closed;

    public void Open(GameState state, Random? rng = null)
    {
        _state = state;
        _rng = rng ?? Random.Shared;
        PlayerLife = 10;
        CpuLife = 10;
        Turn = 1;
        Result = XenocardOutcome.Ongoing;
        _playerSituationBonus = 0;
        _cpuSituationBonus = 0;
        _deployedThisTurn = false;
        Array.Clear(_playerField);
        Array.Clear(_cpuField);
        _playerHand.Clear();
        _cpuHand.Clear();
        BuildDeck(_playerDeck);
        BuildDeck(_cpuDeck);
        for (int i = 0; i < 4; i++) { DrawTo(_playerDeck, _playerHand); DrawTo(_cpuDeck, _cpuHand); }
        _active = true;
        _log = "Xenocard Duel started! Play a card from your hand, then start Battle Phase.";
        Refresh();
    }

    public void Close()
    {
        _active = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public bool PlayHandCard(int handIndex)
    {
        if (Result != XenocardOutcome.Ongoing || (uint)handIndex >= (uint)_playerHand.Count) return false;
        var card = _playerHand[handIndex];
        switch (card.Kind)
        {
            case XenocardKind.Battle:
            {
                if (_deployedThisTurn) { _log = "Already deployed a Battle card this turn."; Refresh(); return false; }
                int slot = Array.FindIndex(_playerField, c => c == null);
                if (slot < 0) { _log = "Battle field is full (3/3)."; Refresh(); return false; }
                _playerField[slot] = new XenocardFieldCard(card);
                _deployedThisTurn = true;
                _playerHand.RemoveAt(handIndex);
                _log = $"Deployed {card.Name} (ATK {card.Attack} / HP {card.Hp}) to lane {slot + 1}.";
                break;
            }
            case XenocardKind.Event:
                _playerHand.RemoveAt(handIndex);
                if (card.Name == "Ether Boost")
                {
                    foreach (var f in _playerField) if (f != null) f.Attack += card.EffectValue;
                    _log = $"Played {card.Name}: friendly cards +{card.EffectValue} ATK!";
                }
                else if (card.Name == "Med Kit")
                {
                    PlayerLife = Math.Min(15, PlayerLife + card.EffectValue);
                    _log = $"Played {card.Name}: restored +{card.EffectValue} Life!";
                }
                else
                {
                    CpuLife = Math.Max(0, CpuLife - card.EffectValue);
                    _log = $"Played {card.Name}: dealt {card.EffectValue} direct damage!";
                    CheckVictory();
                }
                break;
            case XenocardKind.Situation:
                _playerHand.RemoveAt(handIndex);
                _playerSituationBonus += card.EffectValue;
                _log = $"Activated Situation: {card.Name} (+{_playerSituationBonus} ATK)!";
                break;
        }
        Refresh();
        return true;
    }

    public XenocardOutcome ResolveTurn()
    {
        if (Result != XenocardOutcome.Ongoing) return Result;
        int directToCpu = 0;
        for (int lane = 0; lane < 3; lane++)
        {
            var attacker = _playerField[lane];
            if (attacker == null) continue;
            int power = attacker.Attack + _playerSituationBonus;
            var defender = _cpuField[lane];
            if (defender != null) { defender.Hp -= power; if (!defender.Alive) _cpuField[lane] = null; }
            else directToCpu += Math.Max(1, power / 2);
        }
        if (directToCpu > 0) CpuLife = Math.Max(0, CpuLife - directToCpu);
        if (CheckVictory()) { Refresh(); return Result; }

        DrawTo(_cpuDeck, _cpuHand);
        int cpuSlot = Array.FindIndex(_cpuField, c => c == null);
        if (cpuSlot >= 0)
        {
            int battleIdx = _cpuHand.FindIndex(c => c.Kind == XenocardKind.Battle);
            if (battleIdx >= 0) { _cpuField[cpuSlot] = new XenocardFieldCard(_cpuHand[battleIdx]); _cpuHand.RemoveAt(battleIdx); }
        }
        int directToPlayer = 0;
        for (int lane = 0; lane < 3; lane++)
        {
            var attacker = _cpuField[lane];
            if (attacker == null) continue;
            int power = attacker.Attack + _cpuSituationBonus;
            var defender = _playerField[lane];
            if (defender != null) { defender.Hp -= power; if (!defender.Alive) _playerField[lane] = null; }
            else directToPlayer += Math.Max(1, power / 2);
        }
        if (directToPlayer > 0) PlayerLife = Math.Max(0, PlayerLife - directToPlayer);
        if (CheckVictory()) { Refresh(); return Result; }

        Turn++;
        _deployedThisTurn = false;
        if (!DrawTo(_playerDeck, _playerHand) && _playerHand.Count == 0)
        {
            Result = XenocardOutcome.Defeat;
            _log = "Deck empty! CPU wins the Xenocard duel.";
        }
        else
        {
            _log = $"Turn {Turn}: dealt {directToCpu} direct, took {directToPlayer} direct.";
        }
        Refresh();
        return Result;
    }

    private bool CheckVictory()
    {
        if (CpuLife <= 0)
        {
            Result = XenocardOutcome.Victory;
            _state?.AddGold(150);
            _log = $"VICTORY! Won 150 G (Gold: {_state?.Gold ?? 0} G).";
            return true;
        }
        if (PlayerLife <= 0)
        {
            Result = XenocardOutcome.Defeat;
            _log = "DEFEAT! Your Life reached 0.";
            return true;
        }
        return false;
    }

    private void BuildDeck(List<XenocardDef> deck)
    {
        deck.Clear();
        for (int i = 0; i < 20; i++) deck.Add(XenocardRules.StarterCatalog[i % XenocardRules.StarterCatalog.Length]);
        for (int i = deck.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (deck[i], deck[j]) = (deck[j], deck[i]);
        }
    }

    private static bool DrawTo(List<XenocardDef> deck, List<XenocardDef> hand)
    {
        if (deck.Count == 0 || hand.Count >= 5) return false;
        hand.Add(deck[^1]);
        deck.RemoveAt(deck.Count - 1);
        return true;
    }

    private void OnAction(string id)
    {
        if (id.StartsWith("play_", StringComparison.Ordinal) && int.TryParse(id[5..], out int idx)) { PlayHandCard(idx); return; }
        if (id == "attack") ResolveTurn();
        else if (id == "leave") Close();
    }

    private void Refresh()
    {
        if (_overlay == null || !_active) return;
        string cpuLanes = string.Join(" | ", _cpuField.Select(c => c == null ? "[Empty]" : $"{c.Def.Name}({c.Attack}/{c.Hp})"));
        string plyLanes = string.Join(" | ", _playerField.Select(c => c == null ? "[Empty]" : $"{c.Def.Name}({c.Attack}/{c.Hp})"));
        var buttons = new List<UIPanelButton>();
        for (int i = 0; i < _playerHand.Count; i++)
            buttons.Add(new($"play_{i}", _playerHand[i].Name, Result != XenocardOutcome.Ongoing));
        buttons.Add(new("attack", "Battle Phase", Result != XenocardOutcome.Ongoing, true));
        buttons.Add(new("leave", "Leave"));
        _overlay.Present(new UIPanelDocument(
            $"XENOCARD DUEL — Turn {Turn}  |  Life {PlayerLife} vs CPU {CpuLife}",
            $"CPU: {cpuLanes}\nYOU: {plyLanes}",
            _log, buttons, Backdrop, 600f));
    }
}
