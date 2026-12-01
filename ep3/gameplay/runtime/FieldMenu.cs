// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Godot-free Xenosaga Episode III field pause menu over <see cref="IUIOverlay"/>:
/// party status, formation cycling, Skill Line, Shop, Save Slots 1–3, Battle / E.S. Battle, and HaKox (mg1).
/// </summary>
public sealed class FieldMenu
{
    private static readonly Rgba32 Backdrop = new(10, 14, 30, 185);

    private readonly IUIOverlay? _overlay;
    private readonly string[] _menuStrings;
    private GameState? _state;
    private string _saveRoot = "";
    private string _status = "";
    private bool _open;

    public bool IsOpen => _open;
    public event Action? BattleRequested;
    public event Action? EsBattleRequested;
    public event Action? ShopRequested;
    public event Action? SkillLineRequested;
    public event Action? EquipmentRequested;
    public event Action? DatabaseRequested;
    public event Action? SegmentFileRequested;
    public event Action? AreaTravelRequested;
    public event Action? HakoxRequested;
    public event Action? Closed;

    public FieldMenu(IUIOverlay? overlay = null, string[]? menuStrings = null)
    {
        _overlay = overlay;
        _menuStrings = menuStrings ?? Array.Empty<string>();
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    private string Label(int index, string fallback) =>
        index >= 0 && index < _menuStrings.Length && !string.IsNullOrWhiteSpace(_menuStrings[index])
            ? _menuStrings[index]
            : fallback;

    public void Open(GameState state, string saveRoot)
    {
        _state = state;
        _saveRoot = saveRoot;
        _open = true;
        _status = $"Place {state.CurrentPlaceId} • Disc {state.ActiveDisc} • {state.Gold} G • DB {state.UnlockedDatabase.Count}";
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
            case "save_1":
            case "save_2":
            case "save_3":
            {
                int slot = actionId[^1] - '0';
                _state.SaveSlot(_saveRoot, slot);
                _status = $"Saved to Slot {slot} (Place {_state.CurrentPlaceId}).";
                Refresh();
                break;
            }
            case "heal":
            {
                if (_state.ConsumeItem("Med Kit S", 1))
                {
                    foreach (var p in _state.ActiveParty()) p.Hp = Math.Min(p.EffectiveMaxHp, p.Hp + 90);
                    _status = "Used Med Kit S on active party.";
                }
                else _status = "No Med Kit S available.";
                Refresh();
                break;
            }
            case "formation":
            {
                int nextIdx = (_state.ActiveFormation[2] + 1) % _state.Party.Count;
                _state.SwapFormation(2, nextIdx);
                _status = $"Swapped 3rd active member to {_state.Party[_state.ActiveFormation[2]].Name}.";
                Refresh();
                break;
            }
            case "skills":
                Close();
                SkillLineRequested?.Invoke();
                break;
            case "equipment":
                Close();
                EquipmentRequested?.Invoke();
                break;
            case "database":
                Close();
                DatabaseRequested?.Invoke();
                break;
            case "segments":
                Close();
                SegmentFileRequested?.Invoke();
                break;
            case "travel_next":
                Close();
                AreaTravelRequested?.Invoke();
                break;
            case "disc_swap":
                _state.ActiveDisc = _state.ActiveDisc == 1 ? 2 : 1;
                _status = $"Switched active disc to Disc {_state.ActiveDisc}.";
                Refresh();
                break;
            case "shop":
                Close();
                ShopRequested?.Invoke();
                break;
            case "battle":
                Close();
                BattleRequested?.Invoke();
                break;
            case "es_battle":
                Close();
                EsBattleRequested?.Invoke();
                break;
            case "hakox":
                Close();
                HakoxRequested?.Invoke();
                break;
            case "close":
                Close();
                break;
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        string partyText = string.Join("\n", _state.ActiveParty().Select(p =>
            $"{p.Name,-8} Lv.{p.Level,-2}  HP {p.Hp}/{p.EffectiveMaxHp}  EP {p.Ep}/{p.EffectiveMaxEp}  SP {p.SkillPoints}  [{p.Weapon}]"));
        string itemsText = _state.Items.Count > 0
            ? string.Join(", ", _state.Items.Select(kv => $"{kv.Key} x{kv.Value}"))
            : "(none)";
        string body = $"{partyText}\n\nItems: {itemsText}\nGold: {_state.Gold} G  •  Boost: {_state.BoostGauge}/300  •  Roster: {_state.Party.Count}";

        var buttons = new UIPanelButton[]
        {
            new("heal", $"{Label(0, "Items")}: Med Kit S", _state.ItemCount("Med Kit S") <= 0),
            new("skills", Label(2, "Skill Line")),
            new("equipment", Label(3, "Equip")),
            new("formation", Label(5, "Formation")),
            new("shop", "Supply Shop"),
            new("database", Label(7, "Database")),
            new("segments", Label(6, "Segment File")),
            new("travel_next", $"{Label(9, "U.M.N.")} Travel / EVS"),
            new("disc_swap", $"Switch Disc (Now D{_state.ActiveDisc})"),
            new("save_1", "Save Slot 1"),
            new("save_2", "Save Slot 2"),
            new("save_3", "Save Slot 3"),
            new("battle", "Engage Encounter"),
            new("es_battle", "E.S. Mech Battle"),
            new("hakox", "Play HaKox (mg1)"),
            new("close", Label(32, "Close"), false, true),
        };
        _overlay.Present(new UIPanelDocument("Xenosaga Episode III — Menu", body, _status, buttons, Backdrop, 660f));
    }
}
