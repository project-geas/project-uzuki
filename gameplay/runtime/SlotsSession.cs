// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga.Runtime;

/// <summary>Godot-free Durandal Casino 3-reel Slot Machine session driving <see cref="IUIOverlay"/>.</summary>
public sealed class SlotsSession
{
    private static readonly Rgba32 Backdrop = new(23, 15, 5, 235);

    private readonly IUIOverlay? _overlay;
    private readonly SlotsSymbol[] _reels = new SlotsSymbol[3];
    private Random _rng = Random.Shared;
    private GameState? _state;
    private string _status = "";
    private bool _active;

    public SlotsSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public int Bet { get; private set; } = 10;
    public int LastPayout { get; private set; }
    public SlotsSymbol[] Reels => _reels;
    public bool Active => _active;

    public event Action? Closed;

    public void Open(GameState state, Random? rng = null)
    {
        _state = state;
        _rng = rng ?? Random.Shared;
        LastPayout = 0;
        _active = true;
        _status = "Pull the lever to spin!";
        Refresh();
    }

    public void Close()
    {
        _active = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public bool Spin(int bet = 10)
    {
        if (_state == null || bet <= 0) return false;
        if (!_state.RemoveGold(bet)) { _status = $"Need {bet} G to spin (have {_state.Gold} G)."; Refresh(); return false; }
        Bet = bet;
        for (int i = 0; i < 3; i++) _reels[i] = SlotsRules.ReelStrip[_rng.Next(SlotsRules.ReelStrip.Length)];
        int mult = SlotsRules.EvaluateMultiplier(_reels[0], _reels[1], _reels[2]);
        LastPayout = bet * mult;
        if (LastPayout > 0)
        {
            _state.AddGold(LastPayout);
            _status = $"WIN! {mult}x -> +{LastPayout} G (Gold: {_state.Gold} G)";
        }
        else
        {
            _status = $"No match. Gold: {_state.Gold} G";
        }
        Refresh();
        return true;
    }

    private void OnAction(string id)
    {
        if (id == "spin") Spin(Bet);
        else if (id == "leave") Close();
    }

    private void Refresh()
    {
        if (_overlay == null || !_active) return;
        var buttons = new UIPanelButton[] { new("spin", $"Spin ({Bet} G)", false, true), new("leave", "Leave") };
        _overlay.Present(new UIPanelDocument(
            $"DURANDAL CASINO — SLOTS  |  Gold: {_state?.Gold ?? 0} G",
            $"[ {_reels[0]} ]   [ {_reels[1]} ]   [ {_reels[2]} ]",
            _status, buttons, Backdrop, 460f));
    }
}
