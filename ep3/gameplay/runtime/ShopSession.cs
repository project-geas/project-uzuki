// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>Portable U.M.N. / Elsa Shop session over <see cref="IUIOverlay"/> (items &amp; equipment).</summary>
public sealed class ShopSession
{
    private static readonly Rgba32 Backdrop = new(10, 18, 34, 190);

    private readonly IUIOverlay? _overlay;
    private GameState? _state;
    private bool _open;
    private string _status = "";

    public bool IsOpen => _open;
    public event Action? Closed;

    public ShopSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open(GameState state)
    {
        _state = state;
        _open = true;
        _status = $"Welcome to Vector / Elsa Supply • Gold: {state.Gold} G";
        Refresh();
    }

    public void Close()
    {
        _open = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void Execute(string actionId) => OnAction(actionId);

    private void OnAction(string actionId)
    {
        if (!_open || _state == null) return;
        switch (actionId)
        {
            case "buy_med": BuyItem("Med Kit S", 50); break;
            case "buy_med_m": BuyItem("Med Kit M", 120); break;
            case "buy_ether": BuyItem("Ether Pack S", 80); break;
            case "buy_revive": BuyItem("Revive DX", 150); break;
            case "buy_weapon": BuyEquip(GameState.EquipmentCatalog[0]); break;
            case "buy_armor": BuyEquip(GameState.EquipmentCatalog[2]); break;
            case "close": Close(); return;
        }
        Refresh();
    }

    private void BuyItem(string name, int price)
    {
        if (_state == null) return;
        if (_state.Gold < price) { _status = $"Not enough Gold for {name} ({price} G)."; return; }
        _state.Gold -= price;
        _state.AddItem(name, 1);
        _status = $"Purchased {name} (-{price} G). Owned: {_state.ItemCount(name)}.";
    }

    private void BuyEquip(EquipmentItem item)
    {
        if (_state == null) return;
        if (_state.Gold < item.Price) { _status = $"Not enough Gold for {item.Name} ({item.Price} G)."; return; }
        _state.Gold -= item.Price;
        int leader = _state.ActiveFormation[0];
        _state.Equip(leader, item);
        _status = $"Equipped {item.Name} on {_state.Party[leader].Name} (-{item.Price} G)!";
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        var leader = _state.Party[_state.ActiveFormation[0]];
        string body =
            $"Gold: {_state.Gold} G\n"
            + $"Leader ({leader.Name}): {leader.Weapon} (+{leader.WeaponAtk} ATK) / {leader.Armor} (+{leader.ArmorDef} DEF)\n"
            + "Inventory: " + string.Join(", ", _state.Items.Select(kv => $"{kv.Key} x{kv.Value}"));

        var buttons = new UIPanelButton[]
        {
            new("buy_med", "Med Kit S (50 G)", _state.Gold < 50),
            new("buy_med_m", "Med Kit M (120 G)", _state.Gold < 120),
            new("buy_ether", "Ether Pack S (80 G)", _state.Gold < 80),
            new("buy_revive", "Revive DX (150 G)", _state.Gold < 150),
            new("buy_weapon", "M.W.S. Mk.II (280 G)", _state.Gold < 280),
            new("buy_armor", "Aegis Coat (300 G)", _state.Gold < 300),
            new("close", "Leave Shop", false, true),
        };
        _overlay.Present(new UIPanelDocument("Vector / Elsa Supply Shop", body, _status, buttons, Backdrop, 620f));
    }
}
