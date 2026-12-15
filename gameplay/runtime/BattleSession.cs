// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Godot-free turn-based battle session driving <see cref="IUIOverlay"/> for field encounters and forced
/// <c>JumpBattle</c> story fights (<c>ST9001..ST9026</c>).
/// </summary>
public sealed class BattleSession
{
    private static readonly Rgba32 Backdrop = new(8, 13, 28, 107);

    private readonly IUIOverlay? _overlay;
    private readonly List<BattleCombatant> _party = new();
    private readonly List<BattleCombatant> _enemies = new();
    private BattleTrigger _encounter;
    private GameState? _state;
    private int _placeId;
    private int _turnIndex;
    private int _targetIndex;
    private int _slotTick;
    private bool _active;
    private string _header = "";
    private string _log = "";

    public BattleSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public bool Active => _active;
    public int TargetIndex => _targetIndex;
    public BattleEventSlotKind CurrentEventSlot => (BattleEventSlotKind)(_slotTick % 5);
    public IReadOnlyList<BattleCombatant> Party => _party;
    public IReadOnlyList<BattleCombatant> Enemies => _enemies;
    public BattleTrigger CurrentEncounter => _encounter;
    public int PlaceId => _placeId;

    public event Action<BattleOutcome, BattleTrigger, int>? Finished;

    public void Start(BattleTrigger encounter, GameState state, int placeId)
    {
        _encounter = encounter;
        _state = state;
        _placeId = placeId;
        _party.Clear();
        _enemies.Clear();
        _turnIndex = 0;

        var added = new HashSet<int>();
        foreach (var member in state.PartyMembers)
            if (member.Character > 0 && added.Add(member.Character))
                _party.Add(BattleRules.MakePartyMember(state, member.Character));
        if (_party.Count == 0)
        {
            int leader = state.Leader > 0 ? state.Leader : 1;
            _party.Add(BattleRules.MakePartyMember(state, leader));
            if (leader != 2) _party.Add(BattleRules.MakePartyMember(state, 2));
        }

        string enemyName = BattleRules.FormatEnemyName(encounter.Source.Model, encounter.Group);
        bool forced = (encounter.Mode & 8) != 0;
        int enemyHp = forced ? 120 + encounter.Group * 20 : 80 + encounter.Group * 10;
        int enemyAtk = forced ? 18 : 14;
        if (!forced && encounter.Group >= 2)
        {
            _enemies.Add(new BattleCombatant($"{enemyName} A", enemyHp, 20, enemyAtk, 6));
            _enemies.Add(new BattleCombatant($"{enemyName} B", Math.Max(40, enemyHp * 3 / 4), 20, enemyAtk - 2, 5));
        }
        else
        {
            _enemies.Add(new BattleCombatant(enemyName, enemyHp, 20, enemyAtk, 6));
        }
        _targetIndex = 0;
        _active = true;
        _header = forced ? $"BATTLE — {enemyName}" : $"ENCOUNTER — {enemyName}";
        _log = $"{enemyName} engages the party!";
        Refresh();
    }

    public void Cancel()
    {
        _active = false;
        _overlay?.Hide();
    }

    public void CycleTarget()
    {
        if (_enemies.Count <= 1) return;
        for (int i = 1; i <= _enemies.Count; i++)
        {
            int next = (_targetIndex + i) % _enemies.Count;
            if (_enemies[next].Alive) { _targetIndex = next; Refresh(); return; }
        }
    }

    private BattleCombatant? CurrentTarget()
    {
        if (_targetIndex >= 0 && _targetIndex < _enemies.Count && _enemies[_targetIndex].Alive)
            return _enemies[_targetIndex];
        for (int i = 0; i < _enemies.Count; i++)
            if (_enemies[i].Alive) { _targetIndex = i; return _enemies[i]; }
        return null;
    }

    public void ExecuteAction(BattleActionKind action)
    {
        if (!_active) return;
        var actor = ActivePartyMember();
        if (actor == null) { End(BattleOutcome.Defeat); return; }
        var target = CurrentTarget();
        if (target == null) { End(BattleOutcome.Victory); return; }

        actor.Guarding = false;
        var slot = CurrentEventSlot;
        float critMult = slot == BattleEventSlotKind.Critical ? 1.5f : 1.0f;
        bool extraTurn = false;
        switch (action)
        {
            case BattleActionKind.Attack:
            {
                int damage = Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * 2 - target.EffectiveDefense) * critMult));
                target.Hp = Math.Max(0, target.Hp - damage);
                actor.Ap = Math.Min(6, actor.Ap + (slot == BattleEventSlotKind.Skill ? 4 : 2));
                if (slot == BattleEventSlotKind.Boost) actor.BoostGauge = Math.Min(3, actor.BoostGauge + 1);
                _log = $"{actor.Name} attacks {target.Name} for {damage} damage{(slot == BattleEventSlotKind.Critical ? " (CRITICAL!)" : "!")}";
                break;
            }
            case BattleActionKind.Tech:
            {
                if (actor.Ap < 4) { _log = $"{actor.Name} needs 4 AP to use a Tech Attack."; Refresh(); return; }
                actor.Ap -= 4;
                int techRank = _state != null && actor.CharacterId > 0 ? _state.Vitals(actor.CharacterId).TechRank : 1;
                float techMult = 3.0f + (techRank - 1) * 0.35f;
                int damage = Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * techMult - target.EffectiveDefense / 2f) * critMult));
                target.Hp = Math.Max(0, target.Hp - damage);
                actor.BoostGauge = Math.Min(3, actor.BoostGauge + 1);
                _log = $"{actor.Name} unleashes a Tech Attack on {target.Name} for {damage} damage{(slot == BattleEventSlotKind.Critical ? " (CRITICAL!)" : "!")}";
                break;
            }
            case BattleActionKind.Ether:
            {
                int cost = slot == BattleEventSlotKind.Skill ? 0 : 6;
                if (actor.Ep < cost) { _log = $"{actor.Name} needs {cost} EP to cast an Ether."; Refresh(); return; }
                actor.Ep -= cost;
                var hurt = _party.Where(p => p.Alive && (p.Poisoned || p.Hp * 10 < p.MaxHp * 7)).OrderBy(p => p.Hp).FirstOrDefault();
                if (hurt != null)
                {
                    int before = hurt.Hp;
                    hurt.Hp = Math.Min(hurt.MaxHp, hurt.Hp + 85);
                    bool cured = hurt.Poisoned;
                    hurt.Poisoned = false;
                    _log = $"{actor.Name} casts Medica on {hurt.Name} (+{hurt.Hp - before} HP{(cured ? ", cured Poison" : "")})!";
                }
                else
                {
                    int damage = Math.Max(1, (int)MathF.Round((actor.EffectiveAttack * 2.4f - target.EffectiveDefense / 4f) * critMult));
                    target.Hp = Math.Max(0, target.Hp - damage);
                    _log = $"{actor.Name} casts Spell Ray on {target.Name} for {damage} Ether damage!";
                }
                break;
            }
            case BattleActionKind.Boost:
            {
                if (actor.BoostGauge < 1) { _log = $"{actor.Name} has no Boost stock."; Refresh(); return; }
                actor.BoostGauge--;
                actor.Ap = Math.Min(6, actor.Ap + 2);
                extraTurn = true;
                _log = $"{actor.Name} activates BOOST! Immediate extra turn!";
                break;
            }
            case BattleActionKind.Agws:
                actor.InAgws = !actor.InAgws;
                _log = actor.InAgws ? $"{actor.Name} boards AGWS frame (ATK +20, DEF +10)!" : $"{actor.Name} exits AGWS frame.";
                break;
            case BattleActionKind.Guard:
                actor.Guarding = true;
                actor.Ap = Math.Min(6, actor.Ap + 4);
                actor.BoostGauge = Math.Min(3, actor.BoostGauge + 1);
                _log = $"{actor.Name} guards, stocks AP, and charges Boost.";
                break;
            case BattleActionKind.Item:
                if (!TryUseBestItem(actor)) { _log = "No usable healing items in inventory."; Refresh(); return; }
                break;
            case BattleActionKind.Escape:
                if ((_encounter.Mode & 8) != 0) { _log = "Cannot escape from this battle!"; Refresh(); return; }
                End(BattleOutcome.Escaped);
                return;
        }

        if (_enemies.All(e => !e.Alive))
        {
            int goldReward = 50 + _encounter.Group * 15;
            int ptsMult = slot == BattleEventSlotKind.PointsX2 ? 2 : 1;
            int expReward = (40 + _encounter.Group * 20) * ptsMult;
            int tPts = 12 * ptsMult, ePts = 10 * ptsMult, sPts = 8 * ptsMult;
            _state?.AddGold(goldReward);
            if (_state != null)
                foreach (var member in _party)
                    if (member.CharacterId > 0)
                        _state.Vitals(member.CharacterId).AwardProgress(expReward, tPts, ePts, sPts);
            End(BattleOutcome.Victory);
            return;
        }

        _slotTick++;
        if (!extraTurn)
        {
            _turnIndex++;
            while (_turnIndex < _party.Count && !_party[_turnIndex].Alive) _turnIndex++;
            if (_turnIndex >= _party.Count)
            {
                RunEnemyTurns();
                if (_party.All(p => !p.Alive)) { End(BattleOutcome.Defeat); return; }
                _turnIndex = 0;
                while (_turnIndex < _party.Count && !_party[_turnIndex].Alive) _turnIndex++;
            }
        }
        Refresh();
    }

    private void OnAction(string id)
    {
        switch (id)
        {
            case "attack": ExecuteAction(BattleActionKind.Attack); break;
            case "tech": ExecuteAction(BattleActionKind.Tech); break;
            case "ether": ExecuteAction(BattleActionKind.Ether); break;
            case "boost": ExecuteAction(BattleActionKind.Boost); break;
            case "agws": ExecuteAction(BattleActionKind.Agws); break;
            case "guard": ExecuteAction(BattleActionKind.Guard); break;
            case "item": ExecuteAction(BattleActionKind.Item); break;
            case "target": CycleTarget(); break;
            case "escape": ExecuteAction(BattleActionKind.Escape); break;
        }
    }

    private void RunEnemyTurns()
    {
        foreach (var enemy in _enemies)
        {
            if (!enemy.Alive) continue;
            var target = _party.FirstOrDefault(p => p.Alive);
            if (target == null) break;
            int raw = Math.Max(1, enemy.EffectiveAttack - target.EffectiveDefense / 2);
            int damage = target.Guarding ? Math.Max(1, raw / 2) : raw;
            target.Hp = Math.Max(0, target.Hp - damage);
            _log += $"\n{enemy.Name} strikes {target.Name} for {damage} damage.";
        }
        foreach (var member in _party)
        {
            if (member.Alive && member.Poisoned)
            {
                int tick = Math.Max(1, member.MaxHp / 20);
                member.Hp = Math.Max(0, member.Hp - tick);
                _log += $"\n{member.Name} suffers {tick} poison damage.";
            }
        }
    }

    private BattleCombatant? ActivePartyMember() =>
        _turnIndex >= 0 && _turnIndex < _party.Count && _party[_turnIndex].Alive
            ? _party[_turnIndex]
            : _party.FirstOrDefault(p => p.Alive);

    private bool HasUsableItem() =>
        _state != null && (_state.HasItem(1, 1) || _state.HasItem(2, 1) || _state.HasItem(3, 1) || _state.HasItem(4, 1)
            || _state.HasItem(5, 1) || _state.HasItem(6, 1) || _state.HasItem(7, 1));

    private bool TryUseBestItem(BattleCombatant actor)
    {
        if (_state == null) return false;
        var fallen = _party.FirstOrDefault(p => !p.Alive);
        if (fallen != null && _state.HasItem(4, 1))
        {
            _state.RemoveItem(4, 1);
            fallen.Hp = Math.Max(1, fallen.MaxHp / 2);
            _log = $"{actor.Name} uses Revive on {fallen.Name} ({fallen.Hp}/{fallen.MaxHp} HP).";
            return true;
        }
        var poisoned = _party.FirstOrDefault(p => p.Alive && p.Poisoned);
        if (poisoned != null && _state.HasItem(5, 1))
        {
            _state.RemoveItem(5, 1);
            poisoned.Poisoned = false;
            _log = $"{actor.Name} uses Antidote on {poisoned.Name} (cured Poison)!";
            return true;
        }
        var injured = _party.Where(p => p.Alive).OrderBy(p => (float)p.Hp / p.MaxHp).FirstOrDefault();
        if (injured != null && injured.Hp * 2 < injured.MaxHp && _state.HasItem(6, 1))
        {
            _state.RemoveItem(6, 1);
            int before = injured.Hp;
            injured.Hp = Math.Min(injured.MaxHp, injured.Hp + 350);
            _log = $"{actor.Name} uses Med Kit L on {injured.Name} (+{injured.Hp - before} HP).";
            return true;
        }
        if (injured != null && _state.HasItem(1, 1))
        {
            _state.RemoveItem(1, 1);
            int before = injured.Hp;
            injured.Hp = Math.Min(injured.MaxHp, injured.Hp + 60);
            _log = $"{actor.Name} uses Med Kit S on {injured.Name} (+{injured.Hp - before} HP).";
            return true;
        }
        if (injured != null && _state.HasItem(2, 1))
        {
            _state.RemoveItem(2, 1);
            int before = injured.Hp;
            injured.Hp = Math.Min(injured.MaxHp, injured.Hp + 150);
            _log = $"{actor.Name} uses Med Kit M on {injured.Name} (+{injured.Hp - before} HP).";
            return true;
        }
        if (_state.HasItem(3, 1))
        {
            _state.RemoveItem(3, 1);
            int before = actor.Ep;
            actor.Ep = Math.Min(actor.MaxEp, actor.Ep + 30);
            _log = $"{actor.Name} uses Ether Pack S (+{actor.Ep - before} EP).";
            return true;
        }
        return false;
    }

    private void End(BattleOutcome outcome)
    {
        if (_state != null && outcome != BattleOutcome.Defeat)
        {
            foreach (var member in _party)
            {
                if (member.CharacterId <= 0) continue;
                var v = _state.Vitals(member.CharacterId);
                v.Hp = Math.Max(1, member.Hp);
                v.Ep = member.Ep;
            }
        }
        _active = false;
        _overlay?.Hide();
        Finished?.Invoke(outcome, _encounter, _placeId);
    }

    private void Refresh()
    {
        if (_overlay == null || !_active) return;
        var active = ActivePartyMember();
        var currentTarget = CurrentTarget();
        bool forced = (_encounter.Mode & 8) != 0;
        string body =
            $"Event Slot: [ {CurrentEventSlot} ]\n"
            + string.Join("\n", _enemies.Select(e => $"{(ReferenceEquals(e, currentTarget) ? "* " : "  ")}Enemy: {e.Name}  HP {e.Hp}/{e.MaxHp}{(e.Alive ? "" : " [KO]")}"))
            + "\n"
            + string.Join("\n", _party.Select(p => $"{(ReferenceEquals(p, active) ? "> " : "  ")}{p.Name}{(p.InAgws ? " [AGWS]" : "")}{(p.Poisoned ? " [PSN]" : "")}  HP {p.Hp}/{p.MaxHp}  EP {p.Ep}/{p.MaxEp}  AP {p.Ap}/6  BST {p.BoostGauge}/3"));
        var buttons = new UIPanelButton[]
        {
            new("attack", "Attack", false, true),
            new("tech", "Tech (4 AP)", active == null || active.Ap < 4),
            new("ether", "Ether", active == null || (active.Ep < 6 && CurrentEventSlot != BattleEventSlotKind.Skill)),
            new("boost", "Boost", active == null || active.BoostGauge < 1),
            new("agws", "AGWS", active == null),
            new("guard", "Guard"),
            new("item", "Item", _state == null || !HasUsableItem()),
            new("target", "Target", _enemies.Count(e => e.Alive) <= 1),
            new("escape", "Escape", forced),
        };
        _overlay.Present(new UIPanelDocument(_header, body, _log, buttons, Backdrop, 640f));
    }
}
