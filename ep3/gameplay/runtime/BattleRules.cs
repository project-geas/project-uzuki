// SPDX-License-Identifier: AGPL-3.0-only
using System;

namespace Wol.Games.Saga3.Runtime;

public enum BattleOutcome : byte { Victory, Defeat, Escaped }
public enum ElementType : byte { None, Fire, Ice, Lightning, Beam, Pierce, Slash }

public readonly record struct BattleEncounter(
    string Name,
    int EnemyCount,
    int EnemyLevel,
    bool Forced = false,
    bool EsMechBattle = false,
    ElementType Weakness = ElementType.Beam);

public sealed class BattleCombatant
{
    public string Name { get; init; } = "";
    public int PartyIndex { get; init; } = -1;
    public bool IsParty { get; init; }
    public bool IsEsMech { get; init; }
    public ElementType Weakness { get; init; } = ElementType.None;
    public int Hp { get; set; }
    public int MaxHp { get; init; }
    public int Ep { get; set; }
    public int MaxEp { get; init; }
    public int Attack { get; init; }
    public int Defense { get; init; }
    public int BreakGauge { get; set; }
    public int AnimaGauge { get; set; }
    public bool AnimaAwakened { get; set; }
    public bool Broken { get; set; }
    public bool Guarding { get; set; }
    public bool Poisoned { get; set; }
    public bool HasSpellRay { get; init; }
    public bool HasMedicaAll { get; init; }
    public bool Alive => Hp > 0;
}

/// <summary>Pure Episode III combat math (damage, weakness, Break gauge, Special Attack &amp; Anima Awakening).</summary>
public static class BattleRules
{
    public static readonly BattleEncounter[] StoryBosses =
    {
        new("Macrophage Interceptor", 2, 1, Forced: false, EsMechBattle: false, Weakness: ElementType.Beam),
        new("E.S. Levi", 1, 2, Forced: true, EsMechBattle: true, Weakness: ElementType.Beam),
        new("T-elos", 1, 4, Forced: true, EsMechBattle: false, Weakness: ElementType.Lightning),
        new("Voyager", 1, 5, Forced: true, EsMechBattle: false, Weakness: ElementType.Fire),
        new("Margulis", 1, 6, Forced: true, EsMechBattle: false, Weakness: ElementType.Ice),
        new("Zarathustra", 1, 8, Forced: true, EsMechBattle: false, Weakness: ElementType.Beam),
    };

    public static BattleCombatant FromParty(PartyVitals member, int partyIndex, bool esMech = false)
    {
        if (!esMech)
        {
            return new BattleCombatant
            {
                Name = member.Name,
                PartyIndex = partyIndex,
                IsParty = true,
                Hp = Math.Max(1, member.Hp),
                MaxHp = member.EffectiveMaxHp,
                Ep = member.Ep,
                MaxEp = member.EffectiveMaxEp,
                Attack = member.EffectiveAttack,
                Defense = member.EffectiveDefense,
                HasSpellRay = member.UnlockedSkills.Contains("spell_ray"),
                HasMedicaAll = member.UnlockedSkills.Contains("medica_all"),
            };
        }
        string mechName = member.Name switch
        {
            "Shion" or "KOS-MOS" => "E.S. Dinah",
            "chaos" or "Jr." => "E.S. Asher",
            "Ziggy" or "MOMO" => "E.S. Zebulun",
            _ => "E.S. Reuben",
        };
        return new BattleCombatant
        {
            Name = mechName,
            PartyIndex = partyIndex,
            IsParty = true,
            IsEsMech = true,
            Hp = Math.Max(1, member.EffectiveMaxHp * 6),
            MaxHp = member.EffectiveMaxHp * 6,
            Ep = 100,
            MaxEp = 100,
            Attack = member.EffectiveAttack * 4,
            Defense = member.EffectiveDefense * 3,
        };
    }

    public static BattleCombatant MakeEnemy(string name, int level, int index, bool esMech = false, ElementType weakness = ElementType.Beam)
    {
        int lv = Math.Max(1, level);
        int scale = esMech ? 5 : 1;
        int hp = (140 + lv * 35 + index * 15) * scale;
        return new BattleCombatant
        {
            Name = index == 0 ? name : $"{name} {index + 1}",
            IsParty = false,
            IsEsMech = esMech,
            Weakness = weakness,
            Hp = hp,
            MaxHp = hp,
            Ep = 20 * scale,
            MaxEp = 20 * scale,
            Attack = (18 + lv * 4) * (esMech ? 3 : 1),
            Defense = (8 + lv * 2) * (esMech ? 2 : 1),
        };
    }

    public static int ComputeDamage(BattleCombatant attacker, BattleCombatant target, float powerMultiplier = 1f, ElementType element = ElementType.None)
    {
        float raw = Math.Max(6f, attacker.Attack * 2.1f * powerMultiplier - target.Defense * 0.7f);
        if (element != ElementType.None && element == target.Weakness) raw *= 1.5f;
        if (target.Broken) raw *= 1.5f;
        if (target.Guarding) raw *= 0.5f;
        return Math.Max(1, (int)MathF.Round(raw));
    }

    public static bool ApplyBreak(BattleCombatant target, int amount)
    {
        if (target.Broken) return false;
        target.BreakGauge = Math.Min(100, target.BreakGauge + Math.Max(0, amount));
        if (target.BreakGauge >= 100)
        {
            target.Broken = true;
            return true;
        }
        return false;
    }
}
