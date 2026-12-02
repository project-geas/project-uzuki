// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Godot-free Field Menu and Shop Menu session driving <see cref="IUIOverlay"/>.
/// Owns party healing, leader switching, Medica casting, T/E/S point upgrades,
/// equipment upgrades, U.M.N./EVS return, save/load slot cycling, and shop purchases.
/// </summary>
public sealed class FieldMenuSession
{
    private static readonly Rgba32 Backdrop = new(10, 15, 31, 235);

    public readonly record struct ShopItem(int Id, string Name, int Cost);

    public static readonly ShopItem[] DefaultShopStock =
    {
        new(1, "Med Kit S (40 G)", 40),
        new(2, "Med Kit M (120 G)", 120),
        new(6, "Med Kit L (300 G)", 300),
        new(3, "Ether Pack S (60 G)", 60),
        new(7, "Ether Pack M (180 G)", 180),
        new(5, "Antidote (50 G)", 50),
        new(4, "Revive (150 G)", 150),
    };

    private readonly IUIOverlay? _overlay;
    private GameState? _state;
    private Func<int, bool>? _hasPlace;
    private int _placeId;
    private string _mapName = "";
    private int _shopId;
    private int _activeSaveSlot = 1;
    private int _activeLoadSlot = 1;
    private string _status = "";
    private bool _minigamesView;

    public FieldMenuSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public bool MenuOpen { get; private set; }
    public bool ShopOpen { get; private set; }
    public bool AnyOpen => MenuOpen || ShopOpen;
    public string Status => _status;

    public event Action? Closed;
    public event Action? ConfirmSoundRequested;
    public event Func<int, bool>? SaveRequested;
    public event Func<int, bool>? LoadRequested;
    public event Action<string>? MinigameRequested;
    public event Action? SettingsRequested;
    public event Action? ReturnToTitleRequested;
    public event Action<int>? EvsReturnRequested;

    public void OpenMenu(GameState state, int placeId, string mapName = "", Func<int, bool>? hasPlace = null)
    {
        _state = state;
        _placeId = placeId;
        _mapName = mapName;
        _hasPlace = hasPlace;
        ShopOpen = false;
        MenuOpen = true;
        _minigamesView = false;
        _status = "";
        RefreshMenu();
    }

    public void CloseMenu()
    {
        if (!MenuOpen) return;
        MenuOpen = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void OpenShop(GameState state, int shopId)
    {
        _state = state;
        _shopId = shopId;
        MenuOpen = false;
        ShopOpen = true;
        _status = "";
        RefreshShop();
    }

    public void CloseShop()
    {
        if (!ShopOpen) return;
        ShopOpen = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void CloseAll()
    {
        bool wasOpen = AnyOpen;
        MenuOpen = false;
        ShopOpen = false;
        _overlay?.Hide();
        if (wasOpen) Closed?.Invoke();
    }

    public bool HealOrRestore()
    {
        if (_state == null) return false;
        int targetId = _state.Leader > 0 ? _state.Leader : 1;
        var v = _state.Vitals(targetId);
        if (v.Hp >= v.MaxHp)
        {
            foreach (var m in _state.PartyMembers)
                if (m.Character > 0 && _state.Vitals(m.Character).Hp < _state.Vitals(m.Character).MaxHp)
                { v = _state.Vitals(m.Character); break; }
        }
        if (v.Hp < v.MaxHp)
        {
            if (_state.RemoveItem(1, 1)) { v.Hp = Math.Min(v.MaxHp, v.Hp + 60); _status = $"Used Med Kit S on {v.Name}."; }
            else if (_state.RemoveItem(2, 1)) { v.Hp = Math.Min(v.MaxHp, v.Hp + 150); _status = $"Used Med Kit M on {v.Name}."; }
            else if (_state.RemoveItem(6, 1)) { v.Hp = Math.Min(v.MaxHp, v.Hp + 350); _status = $"Used Med Kit L on {v.Name}."; }
            else { _status = "No Med Kits in inventory."; RefreshMenu(); return false; }
        }
        else if (v.Ep < v.MaxEp)
        {
            if (_state.RemoveItem(3, 1)) { v.Ep = Math.Min(v.MaxEp, v.Ep + 30); _status = $"Used Ether Pack S on {v.Name}."; }
            else if (_state.RemoveItem(7, 1)) { v.Ep = Math.Min(v.MaxEp, v.Ep + 80); _status = $"Used Ether Pack M on {v.Name}."; }
            else { _status = "No Ether Packs in inventory."; RefreshMenu(); return false; }
        }
        else
        {
            _status = "Party is already at full HP and EP.";
            RefreshMenu();
            return false;
        }
        ConfirmSoundRequested?.Invoke();
        RefreshMenu();
        return true;
    }

    public bool SwitchLeader()
    {
        if (_state == null) return false;
        var members = new List<int>();
        foreach (var m in _state.PartyMembers)
            if (m.Character > 0 && !members.Contains(m.Character)) members.Add(m.Character);
        if (members.Count < 2)
        {
            _status = "No other party members available.";
            RefreshMenu();
            return false;
        }
        int current = _state.Leader > 0 ? _state.Leader : members[0];
        int nextIndex = (members.IndexOf(current) + 1) % members.Count;
        _state.Leader = members[nextIndex];
        ConfirmSoundRequested?.Invoke();
        _status = $"Leader: {_state.Vitals(_state.Leader).Name}";
        RefreshMenu();
        return true;
    }

    public bool CastMedica()
    {
        if (_state == null) return false;
        int leader = _state.Leader > 0 ? _state.Leader : 1;
        var v = _state.Vitals(leader);
        if (v.Hp >= v.MaxHp) { _status = $"{v.Name} is already at full HP."; RefreshMenu(); return false; }
        if (v.Ep < 6) { _status = $"Need 6 EP to cast Medica (have {v.Ep} EP)."; RefreshMenu(); return false; }
        v.Ep -= 6;
        v.Hp = Math.Min(v.MaxHp, v.Hp + 85);
        ConfirmSoundRequested?.Invoke();
        _status = $"{v.Name} cast Medica (+85 HP).";
        RefreshMenu();
        return true;
    }

    public bool SpendUpgradePoints()
    {
        if (_state == null) return false;
        int leader = _state.Leader > 0 ? _state.Leader : 1;
        var v = _state.Vitals(leader);
        if (v.SpendTechUpgrade()) { ConfirmSoundRequested?.Invoke(); _status = $"{v.Name} Tech Rank -> {v.TechRank} (ATK +2)!"; }
        else if (v.SpendEtherUpgrade()) { ConfirmSoundRequested?.Invoke(); _status = $"{v.Name} Max EP -> {v.MaxEp}!"; }
        else if (v.SpendSkillUpgrade()) { ConfirmSoundRequested?.Invoke(); _status = $"{v.Name} Max HP -> {v.MaxHp}, DEF +2!"; }
        else { _status = "Need 20 T.Pts, E.Pts, or S.Pts to upgrade."; RefreshMenu(); return false; }
        RefreshMenu();
        return true;
    }

    public bool EquipUpgrade()
    {
        if (_state == null) return false;
        int leader = _state.Leader > 0 ? _state.Leader : 1;
        var v = _state.Vitals(leader);
        if (!_state.RemoveGold(100)) { _status = "Need 100 G for equipment upgrade."; RefreshMenu(); return false; }
        v.WeaponBonus += 4;
        v.ArmorBonus += 3;
        v.Weapon = $"Mk.{v.WeaponBonus / 4 + 1} Frame";
        v.Armor = $"Mk.{v.ArmorBonus / 3 + 1} Vest";
        ConfirmSoundRequested?.Invoke();
        _status = $"Upgraded {v.Name}: {v.Weapon} (+{v.WeaponBonus} ATK), {v.Armor} (+{v.ArmorBonus} DEF).";
        RefreshMenu();
        return true;
    }

    public bool BuyShopItem(int index)
    {
        if (_state == null || index < 0 || index >= DefaultShopStock.Length) return false;
        var item = DefaultShopStock[index];
        if (_state.RemoveGold(item.Cost))
        {
            _state.AddItem(item.Id, 1);
            ConfirmSoundRequested?.Invoke();
            _status = $"Purchased {item.Name} (owned: {_state.ItemCount(item.Id)}).";
            RefreshShop();
            return true;
        }
        _status = "Not enough Gold.";
        RefreshShop();
        return false;
    }

    private void OnAction(string id)
    {
        if (ShopOpen)
        {
            if (id == "shop_close")
            {
                ConfirmSoundRequested?.Invoke();
                CloseShop();
            }
            else if (id.StartsWith("shop_", StringComparison.Ordinal) && int.TryParse(id[5..], out int index))
            {
                BuyShopItem(index);
            }
            return;
        }
        if (!MenuOpen || _state == null) return;
        switch (id)
        {
            case "resume":
                ConfirmSoundRequested?.Invoke();
                CloseMenu();
                break;
            case "heal": HealOrRestore(); break;
            case "leader": SwitchLeader(); break;
            case "medica": CastMedica(); break;
            case "train": SpendUpgradePoints(); break;
            case "equip": EquipUpgrade(); break;
            case "umn":
                ConfirmSoundRequested?.Invoke();
                if (_state.EvsReturn is { } ret && (_hasPlace?.Invoke(ret.Place) ?? true))
                {
                    CloseMenu();
                    EvsReturnRequested?.Invoke(ret.Place);
                    return;
                }
                _status = $"U.M.N.: {_state.MailIds.Count} E-Mails | {_state.EtherTecIds.Count} Ether Techs | EVS: None";
                RefreshMenu();
                break;
            case "save":
                if (_state.MenuLocked) { _status = "Saving is locked here."; RefreshMenu(); break; }
                ConfirmSoundRequested?.Invoke();
                SaveRequested?.Invoke(_activeSaveSlot);
                _status = $"Saved to Slot {_activeSaveSlot}.";
                _activeSaveSlot = _activeSaveSlot % 3 + 1;
                RefreshMenu();
                break;
            case "load":
                if (LoadRequested?.Invoke(_activeLoadSlot) == true)
                {
                    ConfirmSoundRequested?.Invoke();
                    CloseMenu();
                    return;
                }
                _status = $"Slot {_activeLoadSlot} is empty.";
                _activeLoadSlot = _activeLoadSlot % 3 + 1;
                RefreshMenu();
                break;
            case "minigames":
                ConfirmSoundRequested?.Invoke();
                _minigamesView = true;
                RefreshMenu();
                break;
            case "menu_back":
                ConfirmSoundRequested?.Invoke();
                _minigamesView = false;
                RefreshMenu();
                break;
            case "poker":
            case "xenocard":
            case "arena":
            case "slots":
                ConfirmSoundRequested?.Invoke();
                CloseMenu();
                MinigameRequested?.Invoke(id);
                break;
            case "settings":
                ConfirmSoundRequested?.Invoke();
                SettingsRequested?.Invoke();
                break;
            case "title":
                ConfirmSoundRequested?.Invoke();
                CloseMenu();
                ReturnToTitleRequested?.Invoke();
                break;
        }
    }

    private void RefreshMenu()
    {
        if (_overlay == null || !MenuOpen || _state == null) return;
        int leaderId = _state.Leader > 0 ? _state.Leader : 1;
        var v = _state.Vitals(leaderId);
        string body =
            $"Place {_placeId} ({_mapName})  |  Gold: {_state.Gold} G\n" +
            $"{v.Name} Lv.{v.Level}  HP {v.Hp}/{v.MaxHp}  EP {v.Ep}/{v.MaxEp}  ATK {v.EffectiveAttack}  DEF {v.EffectiveDefense}\n" +
            $"EXP {v.Exp}/{v.Level * 100}  |  T.Pts {v.TechPoints}  E.Pts {v.EtherPoints}  S.Pts {v.SkillPoints}";
        var buttons = _minigamesView
            ? new UIPanelButton[]
            {
                new("poker", "Casino Poker", false, true),
                new("xenocard", "Xenocard"),
                new("arena", "AGWS Arena"),
                new("slots", "Casino Slots"),
                new("menu_back", "Back"),
            }
            : new UIPanelButton[]
            {
                new("resume", "Resume", false, true),
                new("heal", "Heal"),
                new("leader", "Leader"),
                new("medica", "Medica"),
                new("train", "Train"),
                new("equip", "Equip"),
                new("umn", "U.M.N."),
                new("save", $"Save {_activeSaveSlot}"),
                new("load", $"Load {_activeLoadSlot}"),
                new("minigames", "Games"),
                new("settings", "Settings"),
                new("title", "Title"),
            };
        _overlay.Present(new UIPanelDocument(_minigamesView ? "MINIGAMES" : "FIELD MENU", body, _status, buttons, Backdrop, 960f));
    }

    private void RefreshShop()
    {
        if (_overlay == null || !ShopOpen || _state == null) return;
        var buttons = new UIPanelButton[DefaultShopStock.Length + 1];
        for (int i = 0; i < DefaultShopStock.Length; i++)
            buttons[i] = new($"shop_{i}", DefaultShopStock[i].Name, false, i == 0);
        buttons[DefaultShopStock.Length] = new("shop_close", "Leave Shop");
        _overlay.Present(new UIPanelDocument(
            $"SHOP #{_shopId}",
            $"Gold: {_state.Gold} G",
            _status,
            buttons,
            Backdrop,
            380f));
    }
}
