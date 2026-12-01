// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Godot-free Xenosaga Episode III turn-based CTB battle session driving <see cref="IUIOverlay"/>:
/// supports active 3-member formation, Break Gauge, shared Party Boost Gauge (0..300), Special Attacks,
/// E.S. Anima Awakening, Elemental Weaknesses, Skill Line Ethers (Spell Ray / Medica All), Items, Guard, Target,
/// Escape, and persistent party vitals / EXP / SP / Gold rewards.
/// </summary>
public sealed class BattleSession
{
    private static readonly Rgba32 Backdrop = new(8, 13, 28, 165);

    private readonly IUIOverlay? _overlay;
    private readonly List<BattleCombatant> _party = new();
    private readonly List<BattleCombatant> _enemies = new();
    private BattleEncounter _encounter;
    private GameState? _state;
    private int _turnIndex;
    private int _targetIndex;
    private int _turnNumber;
    private bool _active;
    private string _log = "";

    private static readonly string[] EventSlots = { "NORMAL", "CRIT+", "BOOST+", "SKILL+" };

    public bool Active => _active;
    public string ActiveEventSlot => EventSlots[_turnNumber % EventSlots.Length];
    public IReadOnlyList<BattleCombatant> Party => _party;
    public IReadOnlyList<BattleCombatant> Enemies => _enemies;
    public BattleOutcome? LastOutcome { get; private set; }
    public event Action<BattleOutcome>? Finished;

    public string TurnOrderPreview()
    {
        var order = new List<string>(5);
        var aliveParty = _party.Where(p => p.Alive).ToList();
        var aliveEnemies = _enemies.Where(e => e.Alive).ToList();
        if (aliveParty.Count == 0) return "";
        int pStart = aliveParty.FindIndex(p => ReferenceEquals(p, ActivePartyMember()));
        if (pStart < 0) pStart = 0;
        for (int i = 0; i < 5; i++)
        {
            if (i % 2 == 0 || aliveEnemies.Count == 0)
                order.Add(aliveParty[(pStart + i / 2) % aliveParty.Count].Name);
            else
                order.Add(aliveEnemies[(i / 2) % aliveEnemies.Count].Name);
        }
        return string.Join(" → ", order);
    }

    public BattleSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Start(BattleEncounter encounter, GameState state)
    {
        _encounter = encounter;
        _state = state;
        _party.Clear();
        _enemies.Clear();
        _turnIndex = 0;
        _targetIndex = 0;
        _turnNumber = 0;
        LastOutcome = null;

        foreach (int idx in state.ActiveFormation)
            if (idx >= 0 && idx < state.Party.Count)
                _party.Add(BattleRules.FromParty(state.Party[idx], idx, encounter.EsMechBattle));

        int count = Math.Clamp(encounter.EnemyCount, 1, 4);
        for (int i = 0; i < count; i++)
            _enemies.Add(BattleRules.MakeEnemy(encounter.Name, encounter.EnemyLevel, i, encounter.EsMechBattle, encounter.Weakness));

        _active = true;
        _log = $"Encountered {encounter.Name}{(encounter.EsMechBattle ? " [E.S. Battle]" : "")}!";
        Refresh();
    }

    public void Execute(string actionId) => OnAction(actionId);

    private void OnAction(string actionId)
    {
        if (!_active || _state == null) return;
        var actor = ActivePartyMember();
        var target = CurrentTarget();
        if (actor == null || target == null) return;

        actor.Guarding = false;
        bool advanceTurn = true;

        switch (actionId)
        {
            case "attack":
            {
                float slotMult = ActiveEventSlot == "CRIT+" ? 1.35f : 1.0f;
                float mult = (actor.AnimaAwakened ? 1.6f : 1.0f) * slotMult;
                int dmg = BattleRules.ComputeDamage(actor, target, mult);
                target.Hp = Math.Max(0, target.Hp - dmg);
                bool broke = BattleRules.ApplyBreak(target, 35);
                if (actor.IsEsMech) actor.AnimaGauge = Math.Min(100, actor.AnimaGauge + 35);
                int boostGain = ActiveEventSlot == "BOOST+" ? 50 : 25;
                _state.BoostGauge = Math.Min(300, _state.BoostGauge + boostGain);
                _log = $"{actor.Name} attacks {target.Name} for {dmg} dmg{(slotMult > 1f ? " [CRIT!]" : "")}{(broke ? " [BREAK!]" : "")}.";
                break;
            }
            case "anima":
            {
                if (!actor.IsEsMech || actor.AnimaGauge < 100) { _log = "Need 100% Anima Gauge."; advanceTurn = false; break; }
                actor.AnimaGauge = 0;
                actor.AnimaAwakened = true;
                int dmg = BattleRules.ComputeDamage(actor, target, 2.8f, ElementType.Beam);
                target.Hp = Math.Max(0, target.Hp - dmg);
                BattleRules.ApplyBreak(target, 100);
                _log = $"{actor.Name} activates Anima Awakening! Deals {dmg} dmg to {target.Name}!";
                break;
            }
            case "special":
            {
                if (_state.BoostGauge < 100) { _log = "Need 100 Boost for Special Attack."; advanceTurn = false; break; }
                _state.BoostGauge -= 100;
                int dmg = BattleRules.ComputeDamage(actor, target, 2.2f, ElementType.Beam);
                target.Hp = Math.Max(0, target.Hp - dmg);
                bool broke = BattleRules.ApplyBreak(target, 60);
                _log = $"{actor.Name} unleashes Special Attack on {target.Name} for {dmg} dmg{(broke ? " [BREAK!]" : "")}!";
                break;
            }
            case "spell_ray":
            {
                if (actor.Ep < 10) { _log = "Not enough EP for Spell Ray."; advanceTurn = false; break; }
                actor.Ep -= 10;
                int dmg = BattleRules.ComputeDamage(actor, target, 1.75f, ElementType.Beam);
                target.Hp = Math.Max(0, target.Hp - dmg);
                bool broke = BattleRules.ApplyBreak(target, 50);
                _log = $"{actor.Name} casts Spell Ray (Beam) on {target.Name} for {dmg} dmg{(broke ? " [BREAK!]" : "")}!";
                break;
            }
            case "ether":
            {
                if (actor.Ep < 8) { _log = "Not enough EP."; advanceTurn = false; break; }
                actor.Ep -= 8;
                if (actor.HasMedicaAll)
                {
                    foreach (var p in _party.Where(m => m.Alive))
                        p.Hp = Math.Min(p.MaxHp, p.Hp + 120);
                    _log = $"{actor.Name} casts Medica All (+120 HP to party).";
                }
                else
                {
                    var injured = _party.Where(p => p.Alive).OrderBy(p => (float)p.Hp / p.MaxHp).First();
                    injured.Hp = Math.Min(injured.MaxHp, injured.Hp + 110);
                    _log = $"{actor.Name} casts Medica on {injured.Name} (+110 HP).";
                }
                break;
            }
            case "boost":
            {
                if (_state.BoostGauge < 100) { _log = "Need 100 Boost."; advanceTurn = false; break; }
                _state.BoostGauge -= 100;
                int dmg = BattleRules.ComputeDamage(actor, target, 1.3f);
                target.Hp = Math.Max(0, target.Hp - dmg);
                BattleRules.ApplyBreak(target, 45);
                _log = $"{actor.Name} Boosts! Bonus strike on {target.Name} for {dmg} dmg.";
                advanceTurn = false;
                break;
            }
            case "guard":
                actor.Guarding = true;
                actor.BreakGauge = Math.Max(0, actor.BreakGauge - 30);
                _state.BoostGauge = Math.Min(300, _state.BoostGauge + 20);
                _log = $"{actor.Name} guards (Break reduced, +20 Boost).";
                break;
            case "item":
                if (_party.Any(p => !p.Alive) && _state.ConsumeItem("Revive DX", 1))
                {
                    var fallen = _party.First(p => !p.Alive);
                    fallen.Hp = fallen.MaxHp / 2;
                    _log = $"{actor.Name} uses Revive DX on {fallen.Name}!";
                }
                else if (_state.ConsumeItem("Med Kit S", 1))
                {
                    var patient = _party.Where(p => p.Alive).OrderBy(p => (float)p.Hp / p.MaxHp).First();
                    patient.Hp = Math.Min(patient.MaxHp, patient.Hp + 90);
                    _log = $"{actor.Name} uses Med Kit S on {patient.Name} (+90 HP).";
                }
                else { _log = "No usable healing items left."; advanceTurn = false; }
                break;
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
            int exp = _enemies.Count * (35 + _encounter.EnemyLevel * 15);
            int sp = _enemies.Count * (ActiveEventSlot == "SKILL+" ? 23 : 15);
            int gold = _enemies.Count * (45 + _encounter.EnemyLevel * 20);
            _state.GrantRewards(exp, sp, gold);
            _state.UnlockDatabaseEntry(_encounter.Name);
            End(BattleOutcome.Victory);
            return;
        }

        if (advanceTurn)
        {
            _turnNumber++;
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
        foreach (var enemy in _enemies)
        {
            if (!enemy.Alive) continue;
            if (enemy.Broken)
            {
                enemy.Broken = false;
                enemy.BreakGauge = 0;
                continue;
            }
            var victim = _party.FirstOrDefault(p => p.Alive);
            if (victim == null) break;
            int dmg = BattleRules.ComputeDamage(enemy, victim, 0.85f);
            victim.Hp = Math.Max(0, victim.Hp - dmg);
            BattleRules.ApplyBreak(victim, 20);
            if (_state != null) _state.BoostGauge = Math.Min(300, _state.BoostGauge + 10);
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
        if (_state != null && outcome != BattleOutcome.Defeat && !_encounter.EsMechBattle)
        {
            foreach (var member in _party)
            {
                if (member.PartyIndex < 0 || member.PartyIndex >= _state.Party.Count) continue;
                _state.Party[member.PartyIndex].Hp = Math.Max(1, member.Hp);
                _state.Party[member.PartyIndex].Ep = member.Ep;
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
        string body =
            $"CTB: {TurnOrderPreview()}  |  Slot: [{ActiveEventSlot}]  |  Boost: {_state.BoostGauge}/300 ({_state.BoostGauge / 100})\n"
            + string.Join("\n", _enemies.Select(e => $"{(ReferenceEquals(e, target) ? "* " : "  ")}{e.Name} [Weak:{e.Weakness}]  HP {e.Hp}/{e.MaxHp}  BRK {e.BreakGauge}%{(e.Broken ? " [BREAK]" : "")}{(e.Alive ? "" : " [KO]")}"))
            + "\n"
            + string.Join("\n", _party.Select(p => $"{(ReferenceEquals(p, active) ? "> " : "  ")}{p.Name}  HP {p.Hp}/{p.MaxHp}  {(p.IsEsMech ? $"EN {p.Ep} ANIMA {p.AnimaGauge}%" : $"EP {p.Ep}/{p.MaxEp} BRK {p.BreakGauge}%")}"));

        var buttons = new List<UIPanelButton>
        {
            new("attack", "Attack", false, true),
            new("special", "Special (100 BST)", _state.BoostGauge < 100),
            new("ether", active?.HasMedicaAll == true ? "Medica All (8 EP)" : "Medica (8 EP)", active == null || active.Ep < 8),
        };
        if (active?.IsEsMech == true)
            buttons.Add(new UIPanelButton("anima", "Anima Awakening", active.AnimaGauge < 100));
        else if (active?.HasSpellRay == true)
            buttons.Add(new UIPanelButton("spell_ray", "Spell Ray (10 EP)", active.Ep < 10));
        buttons.Add(new UIPanelButton("boost", "Boost (100 BST)", _state.BoostGauge < 100));
        buttons.Add(new UIPanelButton("guard", "Guard"));
        buttons.Add(new UIPanelButton("item", "Item", _state.ItemCount("Med Kit S") <= 0 && _state.ItemCount("Revive DX") <= 0));
        buttons.Add(new UIPanelButton("target", "Target", _enemies.Count(e => e.Alive) <= 1));
        buttons.Add(new UIPanelButton("escape", "Escape", _encounter.Forced));

        _overlay.Present(new UIPanelDocument($"Battle — {_encounter.Name}", body, _log, buttons.ToArray(), Backdrop, 660f));
    }
}
