// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>Portable 7-character Equipment management session over <see cref="IUIOverlay"/>.</summary>
public sealed class EquipmentSession
{
    private static readonly Rgba32 Backdrop = new(12, 16, 36, 195);

    private readonly IUIOverlay? _overlay;
    private GameState? _state;
    private int _memberIndex;
    private bool _open;
    private string _status = "";

    public bool IsOpen => _open;
    public event Action? Closed;

    public EquipmentSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open(GameState state, int memberIndex = 0)
    {
        _state = state;
        _memberIndex = Math.Clamp(memberIndex, 0, Math.Max(0, state.Party.Count - 1));
        _open = true;
        _status = "Equip weapons, armor, and accessories across the 7-member roster.";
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
        if (actionId == "next_char")
        {
            _memberIndex = (_memberIndex + 1) % _state.Party.Count;
            _status = $"Viewing {_state.Party[_memberIndex].Name}'s equipment.";
            Refresh();
            return;
        }
        if (actionId == "close") { Close(); return; }
        if (actionId.StartsWith("equip_", StringComparison.Ordinal) &&
            int.TryParse(actionId["equip_".Length..], out int idx) &&
            idx >= 0 && idx < GameState.EquipmentCatalog.Length)
        {
            var item = GameState.EquipmentCatalog[idx];
            if (_state.Equip(_memberIndex, item))
                _status = $"Equipped {item.Name} on {_state.Party[_memberIndex].Name}.";
            Refresh();
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        var m = _state.Party[_memberIndex];
        string body =
            $"{m.Name} (Lv.{m.Level})  •  ATK {m.EffectiveAttack}  DEF {m.EffectiveDefense}  MaxHP {m.EffectiveMaxHp}\n"
            + $"Weapon:    {m.Weapon} (+{m.WeaponAtk} ATK)\n"
            + $"Armor:     {m.Armor} (+{m.ArmorDef} DEF)\n"
            + $"Accessory: {m.Accessory} (+{m.AccessoryHp} HP)";

        var buttons = new List<UIPanelButton>();
        for (int i = 0; i < GameState.EquipmentCatalog.Length; i++)
        {
            var item = GameState.EquipmentCatalog[i];
            buttons.Add(new UIPanelButton($"equip_{i}", $"Equip {item.Name} [{item.Slot}]"));
        }
        buttons.Add(new UIPanelButton("next_char", "Next Character"));
        buttons.Add(new UIPanelButton("close", "Back", false, true));

        _overlay.Present(new UIPanelDocument($"Equipment — {m.Name}", body, _status, buttons.ToArray(), Backdrop, 640f));
    }
}
