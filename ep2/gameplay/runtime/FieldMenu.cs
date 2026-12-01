// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Godot-free Xenosaga Episode II field pause menu over <see cref="IUIOverlay"/>:
/// displays party vitals, SP/CP, unlocked skills, G.S. Campaigns, multi-slot Save (Slots 1–3),
/// character battle and E.S. mech battle triggers, and Return to Title.
/// </summary>
public sealed class FieldMenu
{
    private static readonly Rgba32 Backdrop = new(10, 14, 30, 185);

    private readonly IUIOverlay? _overlay;
    private GameState? _state;
    private RetailBattleData? _retailData;
    private string _saveRoot = "";
    private string _status = "";
    private string _activeTab = "main";
    private int _pageIndex;
    private bool _open;
    private Action<int>? _scriptChoiceCallback;

    public bool IsOpen => _open || _scriptChoiceCallback != null;
    public string ActiveTab => _activeTab;
    public int PageIndex => _pageIndex;
    public event Action? BattleRequested;
    public event Action? EsBattleRequested;
    public event Action? LeaderChanged;
    public event Action<string, int>? TabChanged;
    public event Action<int>? SynopsisRequested;
    public event Action? ReturnToTitleRequested;
    public event Action? Closed;

    public FieldMenu(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open(GameState state, string saveRoot, RetailBattleData? retailData = null)
    {
        _state = state;
        _retailData = retailData;
        _saveRoot = saveRoot;
        _activeTab = "main";
        _open = true;
        _status = $"Place {state.CurrentPlaceId} • Disc {state.ActiveDisc} • G.S. Campaigns: {state.CompletedGsCampaigns.Count}/36";
        Refresh();
    }

    public void Close()
    {
        _open = false;
        TabChanged?.Invoke("", 0);
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void Execute(string actionId) => OnAction(actionId);

    public void ShowScriptChoices(string prompt, System.Collections.Generic.IReadOnlyList<string> choices, Action<int> onSelected)
    {
        if (_overlay == null || choices.Count == 0) return;
        _scriptChoiceCallback = onSelected;
        var buttons = new UIPanelButton[choices.Count];
        for (int i = 0; i < choices.Count; i++)
            buttons[i] = new UIPanelButton($"script_choice_{i}", choices[i], false, i == 0);
        _overlay.Present(new UIPanelDocument("Select Option", prompt, "", buttons, Backdrop, 520f));
    }

    private void OnAction(string actionId)
    {
        if (_scriptChoiceCallback != null && actionId.StartsWith("script_choice_", StringComparison.Ordinal) &&
            int.TryParse(actionId["script_choice_".Length..], out int choiceIdx))
        {
            var cb = _scriptChoiceCallback;
            _scriptChoiceCallback = null;
            _overlay?.Hide();
            cb(choiceIdx);
            return;
        }
        if (!_open || _state == null) return;
        switch (actionId)
        {
            case "save_1":
            case "save_2":
            case "save_3":
            {
                int slot = actionId[^1] - '0';
                _state.SaveToFile(Path.Combine(_saveRoot, "saves", $"slot{slot}.json"));
                _status = $"Saved to Slot {slot} (Place {_state.CurrentPlaceId}).";
                Refresh();
                break;
            }
            case "heal":
            {
                if (_state.ConsumeItem("Med Kit S", 1))
                {
                    foreach (var p in _state.Party) p.Hp = Math.Min(p.MaxHp, p.Hp + 90);
                    _status = "Used Med Kit S on party.";
                }
                else _status = "No Med Kit S available.";
                Refresh();
                break;
            }
            case "skill_analyze":
                _status = _state.UnlockSkill("Analyze", spCost: 10, cpCost: 5)
                    ? "Unlocked Skill: Analyze!"
                    : "Already unlocked or need 10 SP & 5 CP.";
                Refresh();
                break;
            case "skill_next":
            {
                bool unlocked = false;
                foreach (var skill in GameState.SkillCatalog)
                {
                    if (_state.UnlockedSkills.Contains(skill.Name)) continue;
                    if (_state.UnlockSkill(skill.Name, skill.SpCost, skill.CpCost))
                    {
                        _status = $"Unlocked {skill.ClassTier} Skill: {skill.Name}!";
                        unlocked = true;
                    }
                    else
                    {
                        _status = $"Next skill {skill.Name} requires {skill.SpCost} SP & {skill.CpCost} CP.";
                    }
                    break;
                }
                if (!unlocked && _status.Length == 0) _status = "All Class A-D skills unlocked!";
                Refresh();
                break;
            }
            case "gs_campaign":
            {
                int nextId = 1;
                while (nextId <= 36 && _state.CompletedGsCampaigns.Contains(nextId)) nextId++;
                if (_state.CompleteGsCampaign(nextId))
                {
                    string qName = _retailData != null && nextId - 1 < _retailData.Quests.Count
                        ? $" \"{_retailData.Quests[nextId - 1].Subject}\""
                        : "";
                    _status = $"Completed G.S. Campaign #{nextId:D2}{qName} (+50 SP, +30 CP)!";
                }
                else _status = "All 36 G.S. Campaigns completed!";
                Refresh();
                break;
            }
            case "segment":
            {
                int nextSeg = 1;
                while (nextSeg <= 18 && _state.OpenedSegments.Contains(nextSeg)) nextSeg++;
                if (_state.OpenSegmentAddress(nextSeg))
                {
                    string segItem = _retailData != null && nextSeg - 1 < _retailData.SegmentAddresses.Count
                        ? $" ({_retailData.SegmentAddresses[nextSeg - 1].Item})"
                        : "";
                    _status = $"Opened Segment Address #{nextSeg:D2}{segItem} (+40 SP, +25 CP)!";
                }
                else _status = "All 18 Segment Addresses opened!";
                Refresh();
                break;
            }
            case "tab_main":
            case "tab_gs":
            case "tab_segments":
            case "tab_citizens":
            case "tab_es":
            case "tab_tutorials":
            case "tab_skills":
            case "tab_shop":
                _activeTab = actionId["tab_".Length..];
                _pageIndex = 0;
                TabChanged?.Invoke(_activeTab, _pageIndex);
                Refresh();
                break;
            case "page_prev":
                _pageIndex = Math.Max(0, _pageIndex - 1);
                TabChanged?.Invoke(_activeTab, _pageIndex);
                Refresh();
                break;
            case "page_next":
                _pageIndex = Math.Min(7, _pageIndex + 1);
                TabChanged?.Invoke(_activeTab, _pageIndex);
                Refresh();
                break;
            case "buy_med_s":
                BuyItem("Med Kit S", 120);
                break;
            case "buy_med_m":
                BuyItem("Med Kit M", 350);
                break;
            case "buy_ether":
                BuyItem("Ether Pack S", 250);
                break;
            case "buy_revive":
                BuyItem("Revive", 500);
                break;
            case "swap_leader":
                if (_state.Party.Count >= 2)
                {
                    var first = _state.Party[0];
                    _state.Party.RemoveAt(0);
                    _state.Party.Add(first);
                    _status = $"Field Leader switched to {_state.Party[0].Name}.";
                    LeaderChanged?.Invoke();
                    Refresh();
                }
                break;
            case "cycle_copilot":
                if (_state.EsUnits.Count > 0 && _state.Party.Count > 0)
                {
                    string esName = _state.EsUnits[0].Name;
                    string cur = _state.EsCoPilots.TryGetValue(esName, out var existing) ? existing : "";
                    int idx = _state.Party.FindIndex(p => string.Equals(p.Name, cur, StringComparison.Ordinal));
                    string nextPilot = _state.Party[(idx + 1) % _state.Party.Count].Name;
                    _state.EsCoPilots[esName] = nextPilot;
                    _status = $"{esName} Co-Pilot assigned to {nextPilot}.";
                    Refresh();
                }
                break;
            case "cycle_es_weapon":
                if (_state.EsUnits.Count > 0 && _retailData != null && _retailData.EsWeapons.Count > 0)
                {
                    string esName = _state.EsUnits[0].Name;
                    var valid = _retailData.EsWeapons.Where(w => w.Name.Length >= 3).ToList();
                    if (valid.Count > 0)
                    {
                        string cur = _state.EsEquippedWeapons.TryGetValue(esName, out var w) ? w : "";
                        int idx = valid.FindIndex(x => string.Equals(x.Name, cur, StringComparison.Ordinal));
                        string nextWeapon = valid[(idx + 1) % valid.Count].Name;
                        _state.EsEquippedWeapons[esName] = nextWeapon;
                        _status = $"{esName} equipped {nextWeapon}.";
                        Refresh();
                    }
                }
                break;
            case "cycle_es_armor":
                if (_state.EsUnits.Count > 0 && _retailData != null && _retailData.EsArmor.Count > 0)
                {
                    string esName = _state.EsUnits[0].Name;
                    var valid = _retailData.EsArmor.Where(a => a.Name.Length >= 3).ToList();
                    if (valid.Count > 0)
                    {
                        string cur = _state.EsEquippedArmor.TryGetValue(esName, out var a) ? a : "";
                        int idx = valid.FindIndex(x => string.Equals(x.Name, cur, StringComparison.Ordinal));
                        string nextArmor = valid[(idx + 1) % valid.Count].Name;
                        _state.EsEquippedArmor[esName] = nextArmor;
                        _status = $"{esName} equipped armor {nextArmor}.";
                        Refresh();
                    }
                }
                break;
            case "battle":
                Close();
                BattleRequested?.Invoke();
                break;
            case "es_battle":
                Close();
                EsBattleRequested?.Invoke();
                break;
            case "synopsis":
                Close();
                SynopsisRequested?.Invoke(1);
                break;
            case "title":
                Close();
                ReturnToTitleRequested?.Invoke();
                break;
            case "close":
                Close();
                break;
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        string body;
        if (_activeTab == "gs")
        {
            var quests = _retailData?.Quests ?? Array.Empty<RetailQuestEntry>();
            int skip = _pageIndex * 8;
            body = quests.Count > 0
                ? $"G.S. Campaigns (Page {_pageIndex + 1}):\n" + string.Join("\n", quests.Skip(skip).Take(8).Select(q =>
                    $"[{( _state.CompletedGsCampaigns.Contains(q.Number) ? "DONE" : "OPEN" )}] #{q.Number:D2} {q.Subject} — {q.Client} ({q.Location})"))
                : $"Completed G.S. Campaigns: {_state.CompletedGsCampaigns.Count}/36";
        }
        else if (_activeTab == "segments")
        {
            var segs = _retailData?.SegmentAddresses ?? Array.Empty<RetailSegmentAddress>();
            int skip = _pageIndex * 8;
            body = segs.Count > 0
                ? $"Segment Addresses (Page {_pageIndex + 1}):\n" + string.Join("\n", segs.Skip(skip).Take(8).Select(s =>
                    $"[{( _state.OpenedSegments.Contains(s.Number) ? "OPEN" : "LOCK" )}] No.{s.Number:D2} {s.Item} — {s.Location}"))
                : $"Opened Segment Addresses: {_state.OpenedSegments.Count}/18";
        }
        else if (_activeTab == "citizens")
        {
            var citizens = _retailData?.Citizens ?? Array.Empty<RetailCitizenEntry>();
            int skip = _pageIndex * 8;
            body = citizens.Count > 0
                ? $"Second Miltia Citizen Directory (Page {_pageIndex + 1}):\n" + string.Join("\n", citizens.Skip(skip).Take(8).Select(c =>
                    $"#{c.Number:D2} {c.Name} ({c.Sex}, {c.Age}) — {c.Hobby}"))
                : "No Citizen Directory records loaded.";
        }
        else if (_activeTab == "es")
        {
            string esRoster = string.Join("\n", _state.EsUnits.Select(u =>
            {
                string copilot = _state.EsCoPilots.TryGetValue(u.Name, out var cp) ? cp : "—";
                string weapon = _state.EsEquippedWeapons.TryGetValue(u.Name, out var wp) ? wp : "Standard";
                return $"{u.Name,-13} HP {u.Hp}/{u.MaxHp}  ATK {u.Attack}  Co-Pilot: {copilot}  Weapon: {weapon}";
            }));
            var weapons = _retailData?.EsWeapons ?? Array.Empty<RetailNamedEntry>();
            var armor = _retailData?.EsArmor ?? Array.Empty<RetailNamedEntry>();
            string wText = weapons.Count > 0 ? string.Join(", ", weapons.Take(5).Select(w => w.Name)) : "";
            string aText = armor.Count > 0 ? string.Join(", ", armor.Take(4).Select(a => a.Name)) : "";
            body = $"{esRoster}\n\nE.S. Weapons ({weapons.Count}): {wText}\nE.S. Armor ({armor.Count}): {aText}";
        }
        else if (_activeTab == "tutorials")
        {
            var tuts = _retailData?.Tutorials ?? Array.Empty<string>();
            body = tuts.Count > 0
                ? string.Join("\n", tuts.Where(t => t.Length >= 4).Take(8).Select((t, idx) => $"[{idx + 1}] {t.Replace("\n", " ")}"))
                : "No Tutorial records loaded.";
        }
        else if (_activeTab == "skills")
        {
            string unlocked = _state.UnlockedSkills.Count > 0 ? string.Join(", ", _state.UnlockedSkills) : "(none)";
            var retailSkills = _retailData?.Skills ?? Array.Empty<RetailNamedEntry>();
            var doubleTechs = _retailData?.DoubleTechs ?? Array.Empty<RetailNamedEntry>();
            var secretKeys = _retailData?.SecretKeys ?? Array.Empty<RetailNamedEntry>();
            string sampleSkills = retailSkills.Count > 0
                ? string.Join(", ", retailSkills.Take(6).Select(s => s.Name))
                : "";
            string sampleTechs = doubleTechs.Count > 0
                ? string.Join(", ", doubleTechs.Where(d => d.Name.Length >= 3).Take(6).Select(d => d.Name))
                : "";
            string sampleKeys = secretKeys.Count > 0
                ? string.Join(", ", secretKeys.Take(4).Select(k => k.Name))
                : "";
            body = $"Unlocked Skills: {unlocked}\n\nRetail Skills ({retailSkills.Count}): {sampleSkills}\nDouble Techs ({doubleTechs.Count}): {sampleTechs}\nSecret Keys ({secretKeys.Count}): {sampleKeys}";
        }
        else if (_activeTab == "shop")
        {
            body = $"U.M.N. Terminal Shop — Balance: {_state.Gold} G\n\n"
                 + $"• Med Kit S (120 G)     — Owned: {_state.ItemCount("Med Kit S")}\n"
                 + $"• Med Kit M (350 G)     — Owned: {_state.ItemCount("Med Kit M")}\n"
                 + $"• Ether Pack S (250 G)  — Owned: {_state.ItemCount("Ether Pack S")}\n"
                 + $"• Revive (500 G)        — Owned: {_state.ItemCount("Revive")}";
        }
        else
        {
            string partyText = string.Join("\n", _state.Party.Select(p =>
                $"{p.Name,-8} Lv.{p.Level,-2}  HP {p.Hp}/{p.MaxHp}  EP {p.Ep}/{p.MaxEp}  SP {p.SkillPoints}  CP {p.ClassPoints}"));
            string skillsText = _state.UnlockedSkills.Count > 0 ? string.Join(", ", _state.UnlockedSkills) : "(none)";
            body = $"{partyText}\n\nSkills: {skillsText}\nGold: {_state.Gold} G  •  Med Kit S: {_state.ItemCount("Med Kit S")}  •  Boost: {_state.BoostGauge}/300";
        }

        var buttons = new UIPanelButton[]
        {
            new("tab_main", "Party", false, _activeTab == "main"),
            new("tab_gs", $"G.S. List ({_state.CompletedGsCampaigns.Count}/36)", false, _activeTab == "gs"),
            new("tab_segments", $"Segments ({_state.OpenedSegments.Count}/18)", false, _activeTab == "segments"),
            new("tab_citizens", "Citizens", false, _activeTab == "citizens"),
            new("tab_es", "E.S. Units", false, _activeTab == "es"),
            new("tab_tutorials", "Tutorials", false, _activeTab == "tutorials"),
            new("tab_skills", "Skills", false, _activeTab == "skills"),
            new("tab_shop", $"Shop ({_state.Gold} G)", false, _activeTab == "shop"),
            new("page_prev", "Prev Page", _pageIndex <= 0),
            new("page_next", "Next Page", _pageIndex >= 7),
            new("swap_leader", "Swap Leader", _state.Party.Count < 2),
            new("cycle_copilot", "Assign E.S. Co-Pilot", _state.EsUnits.Count == 0),
            new("cycle_es_weapon", "Equip E.S. Weapon", _state.EsUnits.Count == 0),
            new("cycle_es_armor", "Equip E.S. Armor", _state.EsUnits.Count == 0),
            new("heal", "Use Med Kit S", _state.ItemCount("Med Kit S") <= 0),
            new("buy_med_s", "Buy Med Kit S (120G)", _state.Gold < 120),
            new("buy_revive", "Buy Revive (500G)", _state.Gold < 500),
            new("skill_next", "Unlock Next Skill"),
            new("gs_campaign", "Complete Next G.S."),
            new("segment", "Open Next Segment"),
            new("save_1", "Save Slot 1"),
            new("save_2", "Save Slot 2"),
            new("save_3", "Save Slot 3"),
            new("battle", "Character Battle"),
            new("es_battle", "E.S. Mech Battle"),
            new("synopsis", "Story Synopsis"),
            new("title", "Return to Title"),
            new("close", "Resume", false, false),
        };
        _overlay.Present(new UIPanelDocument("Xenosaga Episode II — Menu", body, _status, buttons, Backdrop, 680f));
    }

    private void BuyItem(string itemName, int cost)
    {
        if (_state == null) return;
        if (_state.Gold < cost)
        {
            _status = $"Not enough Gold for {itemName} (need {cost} G).";
        }
        else
        {
            _state.Gold -= cost;
            _state.AddItem(itemName, 1);
            _status = $"Purchased {itemName} for {cost} G (Balance: {_state.Gold} G).";
        }
        Refresh();
    }
}
