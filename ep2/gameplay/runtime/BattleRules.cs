// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

public enum BattleOutcome : byte { Victory, Defeat, Escaped }
public enum AttackZone : byte { A, B, C }
public enum BreakStatus : byte { Normal, Broken, Air, Down }
public enum EventSlotBonus : byte { None, Critical, BoostUp, SkillUp, Recovery }

public readonly record struct BattleEncounter(
    string Name,
    int EnemyCount,
    int EnemyLevel,
    AttackZone WeakZone1 = AttackZone.B,
    AttackZone WeakZone2 = AttackZone.C,
    bool Forced = false,
    bool IsEsBattle = false,
    string? EnemyModelPath = null,
    string[]? EnemyNames = null);

public sealed class BattleCombatant
{
    public string Name { get; init; } = "";
    public bool IsParty { get; init; }
    public int Hp { get; set; }
    public int MaxHp { get; init; }
    public int Ep { get; set; }
    public int MaxEp { get; init; }
    public int Attack { get; init; }
    public int Defense { get; init; }
    public int Stock { get; set; } // 0..3
    public AttackZone WeakZone1 { get; init; } = AttackZone.B;
    public AttackZone WeakZone2 { get; init; } = AttackZone.C;
    public AttackZone[] BreakChain { get; init; } = Array.Empty<AttackZone>();
    public int BreakStep { get; set; }
    public BreakStatus Status { get; set; } = BreakStatus.Normal;
    public bool Guarding { get; set; }
    public bool Analyzed { get; set; }
    public bool AuraSword { get; set; }
    public string ActiveElement { get; set; } = "";
    public float FireMult { get; init; } = 1.0f;
    public float IceMult { get; init; } = 1.0f;
    public float ThunderMult { get; init; } = 1.0f;
    public float AuraMult { get; init; } = 1.0f;
    public bool Poisoned { get; set; }
    public bool Alive => Hp > 0;
}

/// <summary>
/// Pure Xenosaga Episode II combat math: Stock (0..3), Zone Break (B/C weakness chain → Break → Air/Down),
/// Event Slot turn bonuses, Double Tech / E.S. Anima Awakening multipliers, and Elemental Ether Sword buffs.
/// </summary>
public static class BattleRules
{
    public static readonly BattleEncounter[] StoryBosses =
    {
        new("Margulis", EnemyCount: 1, EnemyLevel: 3, AttackZone.B, AttackZone.C, Forced: true),
        new("Orgulla", EnemyCount: 1, EnemyLevel: 5, AttackZone.C, AttackZone.B, Forced: true),
        new("Proto Omega", EnemyCount: 1, EnemyLevel: 6, AttackZone.B, AttackZone.C, Forced: true, IsEsBattle: true),
        new("Patriarch", EnemyCount: 1, EnemyLevel: 7, AttackZone.C, AttackZone.C, Forced: true),
        new("Albedo", EnemyCount: 1, EnemyLevel: 8, AttackZone.B, AttackZone.C, Forced: true),
    };

    private static readonly EventSlotBonus[] EventSlotCycle =
    {
        EventSlotBonus.None,
        EventSlotBonus.Critical,
        EventSlotBonus.BoostUp,
        EventSlotBonus.SkillUp,
        EventSlotBonus.Recovery,
    };

    public static EventSlotBonus EventSlotAt(int turnNumber) =>
        EventSlotCycle[Math.Abs(turnNumber) % EventSlotCycle.Length];

    public static BattleCombatant FromParty(PartyVitals member) => new()
    {
        Name = member.Name,
        IsParty = true,
        Hp = Math.Max(1, member.Hp),
        MaxHp = member.MaxHp,
        Ep = member.Ep,
        MaxEp = member.MaxEp,
        Attack = member.Attack,
        Defense = member.Defense,
        Stock = Math.Clamp(member.Stock, 0, 3),
    };

    public static BattleCombatant MakeEnemy(BattleEncounter encounter, int index, RetailBattleData? retailData = null)
    {
        int lv = Math.Max(1, encounter.EnemyLevel);
        int scale = encounter.IsEsBattle ? 4 : 1;
        int hp = (150 + lv * 38 + index * 18) * scale;
        int ep = 20 * scale;
        int atk = (18 + lv * 4) * scale;
        int def = (9 + lv * 2) * scale;
        var weak1 = encounter.WeakZone1;
        var weak2 = encounter.WeakZone2;
        var chain = new[] { weak1, weak2 };
        float fireMult = 1f, iceMult = 1f, thunderMult = 1f, auraMult = 1f;
        if (retailData != null && retailData.Enemies.Count > 0)
        {
            RetailCombatantStats best;
            if (retailData.FindEnemy(encounter.Name) is { } exact && exact.Hp > 0)
            {
                best = exact;
            }
            else
            {
                int targetHp = hp;
                best = retailData.Enemies[0];
                int bestDiff = int.MaxValue;
                foreach (var candidate in retailData.Enemies)
                {
                    if (candidate.Hp <= 0) continue;
                    int diff = Math.Abs(candidate.Hp - targetHp);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        best = candidate;
                    }
                }
            }
            hp = best.Hp;
            if (best.Ep > 0) ep = best.Ep;
            if (best.Str > 0) atk = best.Str;
            if (best.Vit > 0) def = best.Vit;
            if (best.BreakZone0 is 1 or 2 or 4) weak1 = DecodeBreakZone(best.BreakZone0);
            if (best.BreakZone1 is 1 or 2 or 4) weak2 = DecodeBreakZone(best.BreakZone1);
            var parsedChain = new System.Collections.Generic.List<AttackZone>(4);
            if (best.BreakZone0 is 1 or 2 or 4) parsedChain.Add(DecodeBreakZone(best.BreakZone0));
            if (best.BreakZone1 is 1 or 2 or 4) parsedChain.Add(DecodeBreakZone(best.BreakZone1));
            if (best.BreakZone2 is 1 or 2 or 4) parsedChain.Add(DecodeBreakZone(best.BreakZone2));
            if (best.BreakZone3 is 1 or 2 or 4) parsedChain.Add(DecodeBreakZone(best.BreakZone3));
            if (parsedChain.Count >= 2) chain = parsedChain.ToArray();
            fireMult = Math.Clamp(best.FireAffinity / 20f, 0.25f, 2.0f);
            iceMult = Math.Clamp(best.IceAffinity / 20f, 0.25f, 2.0f);
            thunderMult = Math.Clamp(best.ThunderAffinity / 20f, 0.25f, 2.0f);
            auraMult = Math.Clamp(best.AuraAffinity / 20f, 0.25f, 2.0f);
        }
        return new BattleCombatant
        {
            Name = (index == 0 || encounter.EnemyNames != null) ? encounter.Name : $"{encounter.Name} {index + 1}",
            IsParty = false,
            Hp = hp,
            MaxHp = hp,
            Ep = ep,
            MaxEp = ep,
            Attack = atk,
            Defense = def,
            WeakZone1 = weak1,
            WeakZone2 = weak2,
            BreakChain = chain,
            FireMult = fireMult,
            IceMult = iceMult,
            ThunderMult = thunderMult,
            AuraMult = auraMult,
        };
    }

    private static AttackZone DecodeBreakZone(byte raw) => raw switch
    {
        1 => AttackZone.A,
        2 => AttackZone.B,
        _ => AttackZone.C,
    };

    public static int ComputeDamage(
        BattleCombatant attacker,
        BattleCombatant target,
        float powerMultiplier = 1f,
        EventSlotBonus eventSlot = EventSlotBonus.None)
    {
        float raw = Math.Max(6f, attacker.Attack * 2.15f * powerMultiplier - target.Defense * 0.7f);
        if (attacker.AuraSword) raw *= 1.25f;
        raw *= attacker.ActiveElement switch
        {
            "Fire" => target.FireMult,
            "Ice" => target.IceMult,
            "Thunder" => target.ThunderMult,
            "Aura" => target.AuraMult,
            _ => 1.0f,
        };
        if (eventSlot == EventSlotBonus.Critical) raw *= 1.5f;
        raw *= target.Status switch
        {
            BreakStatus.Broken => 1.5f,
            BreakStatus.Air => 1.75f,
            BreakStatus.Down => 1.75f,
            _ => 1.0f,
        };
        if (target.Guarding) raw *= 0.5f;
        return Math.Max(1, (int)MathF.Round(raw));
    }

    /// <summary>Advances the target's Episode II 2-to-4-hit zone break sequence and returns true when Break triggers.</summary>
    public static bool ApplyZoneHit(BattleCombatant target, AttackZone zone)
    {
        if (target.Status != BreakStatus.Normal) return false;
        var chain = target.BreakChain.Length >= 2 ? target.BreakChain : new[] { target.WeakZone1, target.WeakZone2 };
        if (target.BreakStep < chain.Length && zone == chain[target.BreakStep])
        {
            target.BreakStep++;
            if (target.BreakStep >= chain.Length)
            {
                target.Status = BreakStatus.Broken;
                return true;
            }
            return false;
        }
        target.BreakStep = zone == chain[0] ? 1 : 0;
        return false;
    }
}
