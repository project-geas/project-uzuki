// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.UI;
using Wol.Engine.World;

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
    private bool _optionsView;
    private int _cursor;
    private int _frame;
    private RetailMenuBackdrop? _backdrop;
    private IPortableFieldPresentation? _screenField;
    private readonly List<PortableScreenQuad> _quads = new();
    private readonly Dictionary<string, RasterImage> _pictures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _given = new(StringComparer.Ordinal);

    /// <summary>The retail main menu's entries and help lines (the installer's menu_entries), or empty to draw the plain panel.</summary>
    public (string Name, string Help)[] Entries { get; set; } = Array.Empty<(string, string)>();

    /// <summary>What each of the retail main menu's entries does here, by its place; null for one that cannot be chosen.</summary>
    private static readonly string?[] EntryActions = { "heal", "medica", "train", "train", "equip", null, "leader", "umn", "options" };
    private static readonly (string Name, string Action)[] OptionEntries =
        { ("Settings", "settings"), ("Save", "save"), ("Load", "load"), ("Mini-games", "minigames"), ("Title", "title") };
    private static readonly (string Name, string Action)[] GameEntries =
        { ("Casino Poker", "poker"), ("Xenocard", "xenocard"), ("A.G.W.S. Arena", "arena"), ("Casino Slots", "slots") };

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
        _optionsView = false;
        _cursor = 0;
        _frame = 0;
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
        int targetId = _state.LeaderMember;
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
        int current = _state.Leader > 0 ? _state.LeaderMember : members[0];
        int nextIndex = (members.IndexOf(current) + 1) % members.Count;
        _state.Leader = GameState.LeaderNumber(members[nextIndex]);
        ConfirmSoundRequested?.Invoke();
        _status = $"Leader: {_state.Vitals(members[nextIndex]).Name}";
        RefreshMenu();
        return true;
    }

    /// <summary>
    /// The leader casts its first learnt ether that restores HP on itself, as the Ether screen's Use does
    /// (calcUseEtherMenu): it takes the technique's EP (calcTakeEpGet) and restores ether attack × power (calcDmg's kind 1).
    /// </summary>
    public bool CastMedica()
    {
        if (_state?.Units is not { } table) return false;
        int leader = _state.LeaderMember;
        var v = _state.Vitals(leader);
        int ether = v.Ethers.FirstOrDefault(e => table.Restores(table.EtherTechnique(e)));
        if (ether == 0) { _status = $"{v.Name} has no ether that restores HP."; RefreshMenu(); return false; }
        int technique = table.EtherTechnique(ether), cost = table.EpCost(technique);
        string name = _state.EtherTexts is { } texts && ether <= texts.Length ? texts[ether - 1].Name : "Medica";
        if (v.Hp >= v.MaxHp) { _status = $"{v.Name} is already at full HP."; RefreshMenu(); return false; }
        if (v.Ep < cost) { _status = $"Need {cost} EP to cast {name} (have {v.Ep} EP)."; RefreshMenu(); return false; }
        v.Ep -= cost;
        int before = v.Hp;
        v.Hp = Math.Min(v.MaxHp, v.Hp + v.EtherAttack * table.Power(technique));
        ConfirmSoundRequested?.Invoke();
        _status = $"{v.Name} cast {name} (+{v.Hp - before} HP).";
        RefreshMenu();
        return true;
    }

    public bool SpendUpgradePoints()
    {
        if (_state == null) return false;
        int leader = _state.LeaderMember;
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
        int leader = _state.LeaderMember;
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
                _cursor = 0;
                RefreshMenu();
                break;
            case "options":
                ConfirmSoundRequested?.Invoke();
                _optionsView = true;
                _cursor = 0;
                _status = "";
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

    /// <summary>The list the cursor stands in: the main menu's entries, the game options or the mini-games.</summary>
    private (string Name, string? Action)[] CurrentList()
    {
        if (_minigamesView) return Array.ConvertAll(GameEntries, entry => (entry.Name, (string?)entry.Action));
        if (_optionsView) return Array.ConvertAll(OptionEntries, entry => (entry.Name, (string?)entry.Action));
        var list = new (string, string?)[Entries.Length];
        for (int index = 0; index < list.Length; index++) list[index] = (Entries[index].Name, index < EntryActions.Length ? EntryActions[index] : null);
        return list;
    }

    /// <summary>Moves the cursor <paramref name="step"/> entries, round the list.</summary>
    public void MoveCursor(int step)
    {
        int count = CurrentList().Length;
        if (!MenuOpen || count == 0) return;
        _cursor = ((_cursor + step) % count + count) % count;
        _status = "";
    }

    /// <summary>Chooses the entry under the cursor.</summary>
    public void Choose()
    {
        var list = CurrentList();
        if (!MenuOpen || _cursor >= list.Length || list[_cursor].Action is not { } action) return;
        OnAction(action);
    }

    /// <summary>Steps back out of a list: the mini-games to the options, the options to the main menu, which closes.</summary>
    public void Back()
    {
        if (_minigamesView) { _minigamesView = false; _cursor = 3; _status = ""; }
        else if (_optionsView) { _optionsView = false; _cursor = 8; _status = ""; }
        else CloseMenu();
    }

    /// <summary>
    /// Draws the open menu on <paramref name="field"/>'s screen as the retail's main menu stands (longplay 2228 s): the
    /// menus' background over the field, each member's window down the left, the list of entries on the right with
    /// the play time and the purse under it, and the help line along the bottom. Before the pictures are installed the
    /// plain panel stays.
    /// </summary>
    public void Present(IPortableFieldPresentation field, Func<string, RasterImage> loadImage, Func<string, bool> installed, RetailFontMetrics font, float near)
    {
        if (!MenuOpen || _state == null || Entries.Length == 0) { Withdraw(); return; }
        if (!ReferenceEquals(field, _screenField))
        {
            _pictures.Clear();
            _given.Clear();
            foreach (string name in RetailMenuScreen.Pictures())
            {
                if (!installed(name)) return;
                _pictures[name] = loadImage(name);
            }
            _screenField = field;
            _overlay?.Hide();
        }
        _quads.Clear();
        var screen = new RetailMenuScreen(_quads, _pictures, font);
        // The background's bars sweep in over the field as it goes dark, then the windows slide in over them: the
        // longplay's bars start 0.2 s after the press, the field is gone 0.3 s later and the windows come 0.75 s after
        // the bars (2226.6 to 2227.4 s).
        int frame = _frame++;
        _backdrop ??= new RetailMenuBackdrop(Random.Shared);
        _backdrop.Show(field, frame, near, Math.Min(1f, frame / (float)DarkFrames));
        if (frame >= WindowsAt) MenuWindows(screen, (frame - WindowsAt) / 2);
        Dictionary<string, RasterImage>? fresh = null;
        foreach (var quad in _quads)
            if (quad.TextureName.Length > 0 && !_given.Contains(quad.TextureName) && _pictures.TryGetValue(quad.TextureName, out var image))
                (fresh ??= new Dictionary<string, RasterImage>(StringComparer.Ordinal))[quad.TextureName] = image;
        field.ShowScreenQuads("field_menu", _quads, fresh, Vector2.Zero);
        if (fresh != null) _given.UnionWith(fresh.Keys);
    }

    /// <summary>Takes the menu's screen away once it has closed.</summary>
    public void Withdraw()
    {
        if (_screenField is not { } field) return;
        field.HideScreenQuads("field_menu");
        if (_backdrop != null) RetailMenuBackdrop.Hide(field);
        _backdrop = null;
        _screenField = null;
    }

    /// <summary>
    /// The menu's timing in frames from the press, and where its windows slide in from: the field is dark after
    /// <see cref="DarkFrames"/> and the windows start at <see cref="WindowsAt"/>, three steps before the longplay's
    /// first sight of them (2227.4 s, the members' 193 to the left).
    /// </summary>
    /// <summary>How far the play time's and the purse's large figures lean right over their height, as the longplay's.</summary>
    private const float FigureSlant = 1.5f;

    private const int DarkFrames = 18, WindowsAt = 44, SlideFrom = 672, HelpFrom = 224;

    /// <summary>The windows' fills, measured from the longplay (2228 s): the members' light grey, the list's blue-grey and its lighter column.</summary>
    private static readonly Vector4 MemberFill = new(0.86f, 0.86f, 0.86f, 1f), ListFill = new(0.57f, 0.62f, 0.68f, 1f), ListColumn = new(0.8f, 0.77f, 0.75f, 1f);

    /// <summary>The main menu's windows in the 512-by-448 frame, placed as the longplay's (2228 s).</summary>
    private void MenuWindows(RetailMenuScreen screen, int steps)
    {
        if (_state == null) return;
        var white = Vector4.One;
        // The windows slide in at 30 steps a second as the result screen's do: the members' from the left, the list's
        // from the right and the help line from below.
        screen.Offset = new Vector2(RetailMenuScreen.Slid(-SlideFrom, steps), 0f);
        int member = 0;
        foreach (var slot in _state.PartyMembers)
        {
            if (slot.Character <= 0 || member >= 3) continue;
            var v = _state.Vitals(slot.Character);
            float y = 29 + 121 * member++;
            screen.Quad("", 64, y - 16, 190, 16, RetailMenuScreen.TitleColour);
            screen.Letters("Combatant", 24, y - 15);
            screen.Fill(false, 16, y, 238, 96, MemberFill);
            screen.Fill(true, 17, y + 2, 15, 22); screen.Fill(true, 17, y + 26, 15, 32); screen.Fill(true, 17, y + 60, 15, 34);
            screen.Fill(true, 96, y + 2, 157, 22);
            screen.Fill(true, 96, y + 60, 62, 34);
            screen.Edge(16, y, 238, 96);
            int face = RetailMenuScreen.Face(slot.Character);
            if (face >= 0) screen.Quad($"result_face_{face}", 32, y + 2, 64, 93, white);
            screen.Text(v.Name, 97, y + 1);
            screen.Letters("Lv", 203, y + 5);
            screen.Figures(RetailMenuScreen.Pad(v.Level, 2), 228, y + 5, large: true);
            // The leading member's mark, left of the HP.
            if (slot.Character == _state.LeaderMember) screen.Quad("menu_leader", 100, y + 32, 36, 23, white);
            screen.Letters("Hp", 136, y + 31);
            screen.Figures($"{RetailMenuScreen.Pad(v.Hp, 4)}/{RetailMenuScreen.Pad(v.MaxHp, 4)}", 162, y + 33);
            screen.Letters("Ep", 136, y + 45);
            screen.Figures($"{RetailMenuScreen.Pad(v.Ep, 2)}/{RetailMenuScreen.Pad(v.MaxEp, 2)}", 181, y + 47);
            screen.Letters("Nextlv", 103, y + 62);
            screen.Figures(RetailMenuScreen.Pad(v.ToNextLevel(_state.Units), 6), 162, y + 64);
            screen.Letters("Exp", 128, y + 77);
            screen.Figures(RetailMenuScreen.Pad(v.Exp, 7), 162, y + 79);
        }

        // The list, its window running off the screen's right edge.
        screen.Offset = new Vector2(RetailMenuScreen.Slid(SlideFrom, steps), 0f);
        var list = CurrentList();
        screen.Quad("", 365, 13, 147, 15, RetailMenuScreen.TitleColour);
        screen.Letters(_minigamesView ? "Games" : _optionsView ? "Options" : "Menu", 325, 13);
        float height = 4 + 24 * Math.Max(list.Length, 1) - 1;
        screen.Fill(false, 317, 28, 195, height, ListFill);
        screen.Fill(false, 318, 30, 15, height - 4, ListColumn);
        screen.Edge(317, 28, 200, height);
        for (int index = 0; index < list.Length; index++)
        {
            float top = 31 + 24 * index;
            screen.Text(list[index].Name, 336, top, list[index].Action == null ? new Vector4(0.45f, 0.45f, 0.45f, 1f) : null, edged: true);
            if (index != _cursor) continue;
            // The cursor: the orange point aimed at the entry, turning through its eight frames at 15 a second.
            screen.Quad($"menu_arrow_{_frame / 4 % 8}", 318, top + 2, 16, 16, white);
        }

        // The play time and the purse, in violet bands lightest at the top.
        void Band(float y)
        {
            for (int row = 0; row < 26; row += 2)
            {
                float share = row / 26f;
                screen.Quad("", 312, y + row, 200, 2, new Vector4((50 - 20 * share) / 255f, (42 - 11 * share) / 255f, (60 - 21 * share) / 255f, 1f));
            }
        }
        Band(255);
        screen.Letters("Time", 348, 259);
        long seconds = (long)_state.PlaySeconds;
        screen.Figures($"{RetailMenuScreen.Pad((int)Math.Min(99, seconds / 3600), 2)}:{RetailMenuScreen.Pad((int)(seconds / 60 % 60), 2)}:{RetailMenuScreen.Pad((int)(seconds % 60), 2)}", 386, 259, large: true, slant: FigureSlant);
        Band(288);
        screen.Letters("Money", 334, 292);
        float end = screen.Figures(RetailMenuScreen.Pad(_state.Gold, 9), 386, 292, large: true, slant: FigureSlant);
        screen.Letters("G", end, 292);

        // The help line: what the entry under the cursor does, or what choosing it did.
        screen.Offset = new Vector2(0f, RetailMenuScreen.Slid(HelpFrom, steps));
        for (int row = 0; row < 68; row += 4)
        {
            float share = row / 68f;
            screen.Quad("", 8, 380 + row, 504, 4, new Vector4((70 - 36 * share) / 255f, (56 - 24 * share) / 255f, (57 - 22 * share) / 255f, 1f));
        }
        screen.Quad("", 8, 379, 504, 2, new Vector4(120 / 255f, 62 / 255f, 60 / 255f, 1f));
        screen.Quad("", 8, 381, 7, 67, new Vector4(118 / 255f, 66 / 255f, 61 / 255f, 1f));
        string help = _status.Length > 0 ? _status
            : !_optionsView && !_minigamesView && _cursor < Entries.Length ? Entries[_cursor].Help
            : _cursor < list.Length ? list[_cursor].Name : "";
        screen.Text(help, 19, 386, edged: true, width: 480, pitch: 25);
    }

    private void RefreshMenu()
    {
        if (_overlay == null || !MenuOpen || _state == null || _screenField != null) return;
        int leaderId = _state.LeaderMember;
        var v = _state.Vitals(leaderId);
        string body =
            $"Place {_placeId} ({_mapName})  |  Gold: {_state.Gold} G\n" +
            $"{v.Name} Lv.{v.Level}  HP {v.Hp}/{v.MaxHp}  EP {v.Ep}/{v.MaxEp}  ATK {v.EffectiveAttack}  DEF {v.EffectiveDefense}\n" +
            $"EXP {v.Exp}  Next {v.ToNextLevel(_state.Units)}  |  T.Pts {v.TechPoints}  E.Pts {v.EtherPoints}  S.Pts {v.SkillPoints}";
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
