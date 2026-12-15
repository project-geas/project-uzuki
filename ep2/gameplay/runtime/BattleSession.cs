// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.UI;
using Wol.Engine.World;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Godot-free Xenosaga Episode II turn-based battle session driving <see cref="IUIOverlay"/>:
/// supports Stock (0..3), Zone B / Zone C attacks, Zone Break + Air/Down launch, Double Techs / E.S. Anima Awakening,
/// Event Slot turn bonuses, Analyze, Ether (Medica / Aura Sword), Items, Boost extra turns, Target cycling,
/// and persistent EXP / Skill Points / Class Points rewards (scaled by Event Slot SkillUp).
/// </summary>
public sealed class BattleSession
{
    private static readonly Rgba32 Backdrop = new(8, 13, 28, 160);

    private readonly IUIOverlay? _overlay;
    private readonly List<BattleCombatant> _party = new();
    private readonly List<BattleCombatant> _enemies = new();
    private readonly SceneStageState _stage = new();
    private BattleEncounter _encounter;
    private GameState? _state;
    private RetailBattleData? _retailData;
    private int _turnIndex;
    private int _turnCounter;
    private int _targetIndex;
    private bool _active;
    private string _log = "";

    public bool Active => _active;
    public EventSlotBonus CurrentEventSlot => BattleRules.EventSlotAt(_turnCounter);
    public IReadOnlyList<BattleCombatant> Party => _party;
    public IReadOnlyList<BattleCombatant> Enemies => _enemies;
    public BattleOutcome? LastOutcome { get; private set; }
    public string LastLog => _log;
    public event Action<BattleOutcome>? Finished;
    public event Action<string>? SfxRequested;

    public BattleSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Start(BattleEncounter encounter, GameState state, RetailBattleData? retailData = null)
    {
        _encounter = encounter;
        _state = state;
        _retailData = retailData;
        _party.Clear();
        _enemies.Clear();
        _turnIndex = 0;
        _turnCounter = 0;
        _targetIndex = 0;
        LastOutcome = null;

        var roster = encounter.IsEsBattle && state.EsUnits.Count > 0 ? state.EsUnits : state.Party;
        foreach (var member in roster) _party.Add(BattleRules.FromParty(member));
        int count = encounter.EnemyNames is { Length: > 0 }
            ? Math.Clamp(encounter.EnemyNames.Length, 1, 4)
            : Math.Clamp(encounter.EnemyCount, 1, 4);
        for (int i = 0; i < count; i++)
        {
            var slotEncounter = encounter.EnemyNames is { Length: > 0 } && !string.IsNullOrWhiteSpace(encounter.EnemyNames[i])
                ? encounter with { Name = encounter.EnemyNames[i] }
                : encounter;
            _enemies.Add(BattleRules.MakeEnemy(slotEncounter, i, retailData));
        }

        _active = true;
        _log = $"Encountered {encounter.Name}!";
        Refresh();
    }

    /// <summary>
    /// Stages this battle in 3D via <see cref="SceneStageState"/> / <see cref="IPortableFieldPresentation"/>,
    /// spawning the active party rig (<c>chaos00.pxy</c> + <c>chaos00.xhr</c> + <c>yamamoto/mot/chao00.xap</c>)
    /// facing the enemy on the retail arena map.
    /// </summary>
    public void Stage3D(
        RetailCatalog catalog,
        IPortableFieldPresentation? presentation,
        IPs2GraphicsLayout? graphicsLayout,
        string mapName = "E2_KML01",
        Vector3? arenaOrigin = null)
    {
        if (presentation == null) return;
        presentation.CloseDialogue("field", true);
        var origin = arenaOrigin ?? Vector3.Zero;
        var arenaPlace = new FieldPlace { Map = mapName };
        string enemyModel = !string.IsNullOrWhiteSpace(_encounter.EnemyModelPath)
            ? _encounter.EnemyModelPath!
            : (_encounter.IsEsBattle ? "model/enemy/uma001.pxy" : "model/enemy/uso001.pxy");
        string enemyTxy = System.IO.Path.ChangeExtension(enemyModel, ".txy");
        var actors = new List<CutsceneActorSpec>();
        if (_encounter.IsEsBattle)
        {
            actors.Add(new("battle_pc_0", "model/robo/pc_robo/pcr02a.pxy", "model/robo/pc_robo/pcr02a.txy", "model/robo/pc_robo/pcr02a.xhr", "yamamoto/mot/pcr02.xap", origin + new Vector3(-5.0f, 0f, 0f), MathF.PI * 0.5f, 0));
            actors.Add(new("battle_pc_1", "model/robo/pc_robo/pcr01a.pxy", "model/robo/pc_robo/pcr01a.txy", null, null, origin + new Vector3(-8.0f, 0f, -3.5f), MathF.PI * 0.45f, 0));
            int enemyCount = Math.Max(1, _enemies.Count);
            for (int e = 0; e < enemyCount; e++)
            {
                float zOff = (e - (enemyCount - 1) * 0.5f) * 3.8f;
                actors.Add(new($"battle_enemy_{e}", enemyModel, enemyTxy, null, null, origin + new Vector3(6.5f + e * 0.9f, 0f, 0.5f + zOff), -MathF.PI * 0.5f, 0));
            }
        }
        else
        {
            var pcOffsets = new[] { new Vector3(-1.2f, 0f, 0f), new Vector3(-2.0f, 0f, -0.8f), new Vector3(-2.2f, 0f, 0.9f) };
            int pcCount = _state != null && _state.Party.Count > 0 ? Math.Min(3, _state.Party.Count) : 2;
            for (int i = 0; i < pcCount; i++)
            {
                string memberName = _state != null && i < _state.Party.Count ? _state.Party[i].Name : (i == 0 ? "chaos" : "Canaan");
                var rig = RetailCatalog.CharacterRigPaths(memberName);
                actors.Add(new($"battle_pc_{i}", rig.Pxy, rig.Txy, rig.Xhr, rig.BattleXap, origin + pcOffsets[i], MathF.PI * 0.48f, 0));
            }
            int enemyCount = Math.Max(1, _enemies.Count);
            for (int e = 0; e < enemyCount; e++)
            {
                float zOff = (e - (enemyCount - 1) * 0.5f) * 1.1f;
                actors.Add(new($"battle_enemy_{e}", enemyModel, enemyTxy, null, null, origin + new Vector3(1.6f + e * 0.45f, 0f, 0.2f + zOff), -MathF.PI * 0.5f, 0));
            }
        }
        _stage.Show(catalog, arenaPlace, presentation, null, graphicsLayout, actors);
        if (_encounter.IsEsBattle)
            _stage.SetCamera(origin + new Vector3(0.5f, 7.5f, 18.0f), origin + new Vector3(0.5f, 4.5f, 0f), 55f);
        else
            _stage.SetCamera(origin + new Vector3(-2.5f, 2.2f, 4.8f), origin + new Vector3(0.1f, 1.0f, 0f), 50f);
    }

    public void Step3D(float dt) => _stage.Step(dt);

    public void Execute(string actionId) => OnAction(actionId);

    private void OnAction(string actionId)
    {
        if (!_active || _state == null) return;
        var actor = ActivePartyMember();
        var target = CurrentTarget();
        if (actor == null || target == null) return;

        var slot = CurrentEventSlot;
        if (slot == EventSlotBonus.Recovery)
        {
            actor.Hp = Math.Min(actor.MaxHp, actor.Hp + actor.MaxHp / 10);
            actor.Ep = Math.Min(actor.MaxEp, actor.Ep + 4);
        }
        if (_state.UnlockedSkills.Contains("Inner Peace"))
            actor.Ep = Math.Min(actor.MaxEp, actor.Ep + 4);

        actor.Guarding = false;
        bool advanceTurn = true;
        int boostMult = (slot == EventSlotBonus.BoostUp ? 2 : 1) + (_state.UnlockedSkills.Contains("Boost +1") ? 1 : 0);
        int epCost = _state.UnlockedSkills.Contains("EP Half") ? 4 : 8;

        switch (actionId)
        {
            case "zone_a":
            case "zone_b":
            case "zone_c":
            {
                var zone = actionId == "zone_a" ? AttackZone.A : actionId == "zone_b" ? AttackZone.B : AttackZone.C;
                int hits = 1 + actor.Stock;
                float mult = 1.0f + actor.Stock * 0.65f
                    + (_state.UnlockedSkills.Contains("Combo Boost") ? 0.2f : 0f)
                    + (_state.UnlockedSkills.Contains("Focus II") ? 0.15f : 0f);
                int dmg = BattleRules.ComputeDamage(actor, target, mult, slot);
                target.Hp = Math.Max(0, target.Hp - dmg);
                bool broke = BattleRules.ApplyZoneHit(target, zone);
                if (!broke && target.Status == BreakStatus.Broken)
                    target.Status = zone == AttackZone.C ? BreakStatus.Down : BreakStatus.Air;
                actor.Stock = 0;
                _state.BoostGauge = Math.Min(300, _state.BoostGauge + 25 * hits * boostMult / 2 + 15);
                _stage.SetActorClip("battle_pc_0", zone == AttackZone.A ? 1 : zone == AttackZone.B ? 2 : 3);
                _log = $"{actor.Name} strikes Zone {zone} ({hits}x) on {target.Name} for {dmg} dmg{(broke ? " [BREAK!]" : target.Status != BreakStatus.Normal ? $" [{target.Status}!]" : "")}.";
                break;
            }
            case "double_tech":
            {
                if (_state.BoostGauge < 100 || actor.Stock < 1)
                {
                    _log = _encounter.IsEsBattle ? "Need 100 Boost & 1 Stock for Anima Awakening." : "Need 100 Boost & 1 Stock for Double Tech.";
                    advanceTurn = false;
                    break;
                }
                _state.BoostGauge -= 100;
                actor.Stock = Math.Max(0, actor.Stock - 1);
                float techMult = _encounter.IsEsBattle ? 3.5f : 3.2f;
                int dmg = BattleRules.ComputeDamage(actor, target, techMult, slot);
                target.Hp = Math.Max(0, target.Hp - dmg);
                if (target.Status == BreakStatus.Normal) { target.Status = BreakStatus.Broken; target.BreakStep = 2; }
                string techName = _encounter.IsEsBattle
                    ? (_retailData?.EsSpecials.FirstOrDefault(s => s.Name.Length >= 3).Name ?? "Anima Awakening")
                    : (_retailData?.DoubleTechs.FirstOrDefault(d => d.Name.Length >= 3).Name ?? "Double Tech");
                _stage.SetActorClip("battle_pc_0", 4);
                SfxRequested?.Invoke(_encounter.IsEsBattle ? "sound/adx/battle/pcr05_sp01.adx" : "sound/adx/battle/db01.adx");
                _log = $"{actor.Name} unleashes {techName} on {target.Name} for {dmg} dmg [BREAK!]";
                break;
            }
            case "stock":
            {
                int gain = _state.UnlockedSkills.Contains("ST Double") ? 2 : 1;
                actor.Stock = Math.Min(3, actor.Stock + gain);
                actor.Guarding = true;
                _state.BoostGauge = Math.Min(300, _state.BoostGauge + 20 * boostMult);
                _log = $"{actor.Name} Stocks ({actor.Stock}/3) and guards (+{20 * boostMult} Boost).";
                break;
            }
            case "boost":
            {
                if (_state.BoostGauge < 100) { _log = "Need 100 Boost."; advanceTurn = false; break; }
                _state.BoostGauge -= 100;
                int dmg = BattleRules.ComputeDamage(actor, target, 1.35f, slot);
                target.Hp = Math.Max(0, target.Hp - dmg);
                _log = $"{actor.Name} Boosts! Chain strike on {target.Name} for {dmg} dmg (extra turn!).";
                advanceTurn = false;
                break;
            }
            case "analyze":
            {
                target.Analyzed = true;
                string elemInfo = $"Fire {target.FireMult:0.##}x / Ice {target.IceMult:0.##}x / Thunder {target.ThunderMult:0.##}x";
                _log = $"Analyzed {target.Name}: HP {target.Hp}/{target.MaxHp}, Break {target.WeakZone1}->{target.WeakZone2}, {elemInfo}.";
                advanceTurn = false;
                break;
            }
            case "ether":
            {
                if (actor.Ep < epCost) { _log = $"Need {epCost} EP."; advanceTurn = false; break; }
                actor.Ep -= epCost;
                SfxRequested?.Invoke("sound/adx/battle/eth001.adx");
                var injured = _party.Where(p => p.Alive).OrderBy(p => (float)p.Hp / p.MaxHp).First();
                if (injured.Hp < injured.MaxHp * 0.85f)
                {
                    int heal = 115;
                    if (_state.UnlockedSkills.Contains("Medica All"))
                    {
                        foreach (var member in _party.Where(p => p.Alive))
                            member.Hp = Math.Min(member.MaxHp, member.Hp + heal);
                        _log = $"{actor.Name} casts Medica All (+{heal} HP to party).";
                    }
                    else
                    {
                        injured.Hp = Math.Min(injured.MaxHp, injured.Hp + heal);
                        _log = $"{actor.Name} casts Medica on {injured.Name} (+{heal} HP).";
                    }
                }
                else
                {
                    actor.AuraSword = true;
                    string bestElem = target.FireMult >= target.IceMult && target.FireMult >= target.ThunderMult ? "Fire"
                        : target.ThunderMult >= target.IceMult ? "Thunder" : "Ice";
                    actor.ActiveElement = bestElem;
                    string swordName = bestElem == "Fire" ? "Flame Sword" : bestElem == "Thunder" ? "Thunder Sword" : "Ice Sword";
                    _log = $"{actor.Name} casts {swordName}! Attacks imbued with {bestElem}.";
                }
                break;
            }
            case "item":
            {
                var fallen = _party.FirstOrDefault(p => !p.Alive);
                if (fallen != null && _state.ConsumeItem("Revive", 1))
                {
                    fallen.Hp = Math.Max(1, fallen.MaxHp / 2);
                    SfxRequested?.Invoke("sound/adx/battle/itm01.adx");
                    _log = $"{actor.Name} uses Revive on {fallen.Name} (revived with {fallen.Hp} HP)!";
                    break;
                }
                var patient = _party.Where(p => p.Alive).OrderBy(p => (float)p.Hp / p.MaxHp).First();
                if (patient.Hp < patient.MaxHp * 0.5f && _state.ConsumeItem("Med Kit L", 1))
                {
                    patient.Hp = patient.MaxHp;
                    SfxRequested?.Invoke("sound/adx/battle/itm01.adx");
                    _log = $"{actor.Name} uses Med Kit L on {patient.Name} (Full HP!).";
                    break;
                }
                if (patient.Hp < patient.MaxHp * 0.7f && _state.ConsumeItem("Med Kit M", 1))
                {
                    int heal = Math.Max(120, patient.MaxHp / 2);
                    patient.Hp = Math.Min(patient.MaxHp, patient.Hp + heal);
                    SfxRequested?.Invoke("sound/adx/battle/itm01.adx");
                    _log = $"{actor.Name} uses Med Kit M on {patient.Name} (+{heal} HP).";
                    break;
                }
                if (_state.ConsumeItem("Med Kit S", 1))
                {
                    int heal = Math.Max(90, patient.MaxHp / 4);
                    patient.Hp = Math.Min(patient.MaxHp, patient.Hp + heal);
                    SfxRequested?.Invoke("sound/adx/battle/itm01.adx");
                    _log = $"{actor.Name} uses Med Kit S on {patient.Name} (+{heal} HP).";
                    break;
                }
                if (_state.ConsumeItem("Ether Pack S", 1))
                {
                    int epGain = Math.Max(12, actor.MaxEp / 2);
                    actor.Ep = Math.Min(actor.MaxEp, actor.Ep + epGain);
                    SfxRequested?.Invoke("sound/adx/battle/itm01.adx");
                    _log = $"{actor.Name} uses Ether Pack S (+{epGain} EP).";
                    break;
                }
                _log = "No recovery items left.";
                advanceTurn = false;
                break;
            }
            case "target":
                CycleTarget();
                _log = $"Target: {CurrentTarget()?.Name}.";
                advanceTurn = false;
                break;
            case "escape":
                if (_encounter.Forced) { _log = "Cannot escape this battle!"; advanceTurn = false; break; }
                End(BattleOutcome.Escaped);
                return;
            default:
                advanceTurn = false;
                break;
        }

        if (_enemies.All(e => !e.Alive))
        {
            int rewardScale = slot == EventSlotBonus.SkillUp ? 2 : 1;
            int exp = _enemies.Count * (40 + _encounter.EnemyLevel * 18);
            int sp = _enemies.Count * 15 * rewardScale;
            int cp = _enemies.Count * 10 * rewardScale;
            int gold = _enemies.Count * (80 + _encounter.EnemyLevel * 40);
            _state.GrantRewards(exp, sp, cp);
            _state.Gold += gold;
            string drop = _encounter.EnemyLevel >= 4 ? "Med Kit M" : (_turnCounter % 2 == 0 ? "Med Kit S" : "Ether Pack S");
            _state.AddItem(drop, 1);
            _log = $"Victory! +{exp} EXP, +{sp} SP, +{cp} CP, +{gold} G, dropped {drop}.";
            End(BattleOutcome.Victory);
            return;
        }

        if (advanceTurn)
        {
            _turnCounter++;
            RunEnemyRound();
            if (_party.All(p => !p.Alive))
            {
                End(BattleOutcome.Defeat);
                return;
            }
            AdvancePartyTurn();
        }

        Refresh();
    }

    private void RunEnemyRound()
    {
        var aliveParty = _party.Where(p => p.Alive).ToList();
        for (int e = 0; e < _enemies.Count && aliveParty.Count > 0; e++)
        {
            var enemy = _enemies[e];
            if (!enemy.Alive) continue;
            if (enemy.Status != BreakStatus.Normal)
            {
                enemy.Status = BreakStatus.Normal;
                enemy.BreakStep = 0;
                continue;
            }
            bool bossEtherAoe = enemy.MaxHp >= 1000 && (_turnCounter + e) % 4 == 3;
            bool hasRebound = _state != null && _state.UnlockedSkills.Contains("Rebound");
            if (enemy.Name.Contains("Albedo", StringComparison.OrdinalIgnoreCase))
                SfxRequested?.Invoke("sound/adx/battle/albd_bat_c_02.adx");
            else if (enemy.Name.Contains("Margulis", StringComparison.OrdinalIgnoreCase))
                SfxRequested?.Invoke("sound/adx/battle/marg_bat2_06.adx");
            else if (enemy.Name.Contains("Orgulla", StringComparison.OrdinalIgnoreCase))
                SfxRequested?.Invoke("sound/adx/battle/org_test01.adx");
            if (bossEtherAoe)
            {
                foreach (var member in aliveParty)
                {
                    int aoeDmg = BattleRules.ComputeDamage(enemy, member, 0.65f);
                    int nextHp = Math.Max(0, member.Hp - aoeDmg);
                    member.Hp = (nextHp == 0 && hasRebound && member.Hp > 1) ? 1 : nextHp;
                }
                _log = $"{enemy.Name} unleashes Ether Wave across the party!";
            }
            else
            {
                var victim = aliveParty[(_turnCounter + e) % aliveParty.Count];
                float mult = (_turnCounter + e) % 3 == 2 ? 1.15f : 0.85f;
                int dmg = BattleRules.ComputeDamage(enemy, victim, mult);
                int nextHp = Math.Max(0, victim.Hp - dmg);
                victim.Hp = (nextHp == 0 && hasRebound && victim.Hp > 1) ? 1 : nextHp;
            }
            if (_state != null) _state.BoostGauge = Math.Min(300, _state.BoostGauge + 10);
            aliveParty = _party.Where(p => p.Alive).ToList();
        }
    }

    private void AdvancePartyTurn()
    {
        for (int i = 0; i < _party.Count; i++)
        {
            _turnIndex = (_turnIndex + 1) % _party.Count;
            if (_party[_turnIndex].Alive) return;
        }
    }

    private BattleCombatant? ActivePartyMember() =>
        _party.Count > 0 && _party[_turnIndex].Alive ? _party[_turnIndex] : _party.FirstOrDefault(p => p.Alive);

    private BattleCombatant? CurrentTarget()
    {
        if (_enemies.Count == 0) return null;
        if (_targetIndex < _enemies.Count && _enemies[_targetIndex].Alive) return _enemies[_targetIndex];
        for (int i = 0; i < _enemies.Count; i++)
            if (_enemies[i].Alive) { _targetIndex = i; return _enemies[i]; }
        return null;
    }

    private void CycleTarget()
    {
        for (int i = 1; i <= _enemies.Count; i++)
        {
            int next = (_targetIndex + i) % _enemies.Count;
            if (_enemies[next].Alive) { _targetIndex = next; return; }
        }
    }

    private void End(BattleOutcome outcome)
    {
        if (_state != null && outcome != BattleOutcome.Defeat)
        {
            var roster = _encounter.IsEsBattle && _state.EsUnits.Count > 0 ? _state.EsUnits : _state.Party;
            for (int i = 0; i < _party.Count && i < roster.Count; i++)
            {
                roster[i].Hp = Math.Max(1, _party[i].Hp);
                roster[i].Ep = _party[i].Ep;
                roster[i].Stock = _party[i].Stock;
            }
        }
        _active = false;
        LastOutcome = outcome;
        _overlay?.Hide();
        Finished?.Invoke(outcome);
    }

    private void Refresh()
    {
        if (_overlay == null || !_active || _state == null) return;
        var active = ActivePartyMember();
        var target = CurrentTarget();
        int epCost = _state.UnlockedSkills.Contains("EP Half") ? 4 : 8;
        string nextSlots = $"{BattleRules.EventSlotAt(_turnCounter)} -> {BattleRules.EventSlotAt(_turnCounter + 1)} -> {BattleRules.EventSlotAt(_turnCounter + 2)}";
        string body =
            $"Event Slot: [{nextSlots}]  •  Party Boost: {_state.BoostGauge}/300 ({_state.BoostGauge / 100} stock)\n"
            + string.Join("\n", _enemies.Select(e =>
                $"{(ReferenceEquals(e, target) ? "* " : "  ")}{e.Name}  HP {e.Hp}/{e.MaxHp}  [{e.Status}]"
                + (e.Analyzed ? $" (Weak: {e.WeakZone1}->{e.WeakZone2})" : "")
                + (e.Alive ? "" : " [KO]")))
            + "\n"
            + string.Join("\n", _party.Select(p => $"{(ReferenceEquals(p, active) ? "> " : "  ")}{p.Name}  HP {p.Hp}/{p.MaxHp}  EP {p.Ep}/{p.MaxEp}  STK {p.Stock}/3"));

        var buttons = new UIPanelButton[]
        {
            new("zone_a", "Zone A"),
            new("zone_b", "Zone B", false, true),
            new("zone_c", "Zone C"),
            new("stock", "Stock", active != null && active.Stock >= 3),
            new("double_tech", _encounter.IsEsBattle ? "Anima Awakening" : "Double Tech", _state.BoostGauge < 100 || (active?.Stock ?? 0) < 1),
            new("boost", "Boost (100 BST)", _state.BoostGauge < 100),
            new("ether", $"Ether ({epCost} EP)", active == null || active.Ep < epCost),
            new("analyze", "Analyze"),
            new("item", "Item", _state.ItemCount("Med Kit S") + _state.ItemCount("Med Kit M") + _state.ItemCount("Med Kit L") + _state.ItemCount("Revive") + _state.ItemCount("Ether Pack S") <= 0),
            new("target", "Target", _enemies.Count(e => e.Alive) <= 1),
            new("escape", "Escape", _encounter.Forced),
        };
        _overlay.Present(new UIPanelDocument($"Battle — {_encounter.Name}", body, _log, buttons, Backdrop, 680f));
    }
}
