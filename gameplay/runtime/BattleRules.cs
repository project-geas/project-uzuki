// SPDX-License-Identifier: AGPL-3.0-only
using System;

namespace Wol.Games.Saga.Runtime;

public enum BattleActionKind { Attack, Tech, Ether, Boost, Agws, Guard, Item, Escape }
public enum BattleEventSlotKind { None, Critical, Boost, Skill, PointsX2 }
public enum BattleOutcome { Victory, Escaped, Defeat }

/// <summary>
/// An initiated encounter or forced <c>JumpBattle</c> trigger, and the bonus the enemy's state gives the battle
/// (Check_Encount's byte, which the battle reads as cfEncountGet): 2 for a burnt enemy, 1 a stunned one, 4 a sealed one.
/// </summary>
/// <param name="Forced">
/// Whether the battle was forced on the stage (JumpBattle: a hidden enemy with mode bit 8) rather than met by touch. Only
/// a forced battle goes on to the story after it; an enemy met by touch falls with it, whatever its mode.
/// </param>
public readonly record struct BattleTrigger(int Group, int Mode, FieldActor Source, int Bonus = 0, bool Forced = false);

/// <summary>
/// Authoritative combatant state for field encounters (<c>xeno/Enepc</c>) and forced <c>JumpBattle</c> story fights.
/// </summary>
public sealed class BattleCombatant
{
    public int CharacterId { get; }
    public string Name { get; }
    public int MaxHp { get; }
    public int Hp { get; set; }
    public int MaxEp { get; }
    public int Ep { get; set; }
    public int Ap { get; set; }
    public int BoostGauge { get; set; }
    /// <summary>The points toward the next boost (the unit's byte 0x3d): 50 make one.</summary>
    public int BoostPoints { get; set; }
    public bool InAgws { get; set; }
    public int Attack { get; }
    public int Defense { get; }
    public int EffectiveAttack => InAgws ? Attack + 20 : Attack;
    public int EffectiveDefense => InAgws ? Defense + 10 : Defense;
    public bool Guarding { get; set; }
    public bool Poisoned { get; set; }
    public bool Alive => Hp > 0;
    /// <summary>
    /// The row of the battle's place table the combatant stands at: an enemy's from its monster set, a party member's
    /// from the formation, negative because the party stands at the row mirrored.
    /// </summary>
    public int Place { get; set; }

    /// <summary>
    /// The enemy's kind as the battle's map shows it beside its portrait and HP: 0 mechanical (M), 1 Gnosis (G),
    /// 2 biological (B), from its unit record's flags.
    /// </summary>
    public int Kind { get; set; }

    /// <summary>The enemy's place in its monster set's member list, whose think code (set{n}.member{m}) decides its turns.</summary>
    public int Member { get; set; } = -1;

    /// <summary>The unit's record in the battle's table, which the retail damage reads, or null for a made-up unit.</summary>
    public RetailUnitTable.Unit? Record { get; set; }

    /// <summary>What the unit's equipment adds to its attack, defence and ether defence (nothing for an enemy).</summary>
    public (int Attack, int Defence, int EtherDefence) Equipment { get; set; }

    /// <summary>The unit's agility (its record's byte 0x0e): the quicker, the shorter its wait between turns.</summary>
    public int Agility { get; set; } = 5;

    /// <summary>The wait count left before the unit joins the battle's action stock (calcUP's 0x40).</summary>
    public int Wait { get; set; }

    /// <summary>Whether the unit holds a turn in the action stock it has not taken yet (flag 0x10).</summary>
    public bool Stocked { get; set; }

    /// <summary>Whether the unit has struck critically this turn (its flag 0x2000), which raises its next chance.</summary>
    public bool CriticalStreak { get; set; }

    /// <summary>What the techniques of the unit's turn add to its next wait, in agility steps (calcUP's 0x3e).</summary>
    public int Delay { get; set; }

    /// <summary>The wait the unit starts with and takes again after each turn (calcWct): 9 × (delay − agility) + 180.</summary>
    public int FullWait => 9 * (Delay - Agility) + 180;

    public BattleCombatant(string name, int hp, int ep, int attack, int defense, int characterId = 0, int? currentHp = null, int? currentEp = null)
    {
        CharacterId = characterId;
        Name = name;
        MaxHp = hp;
        Hp = Math.Clamp(currentHp ?? hp, 0, hp);
        MaxEp = ep;
        Ep = Math.Clamp(currentEp ?? ep, 0, ep);
        // A unit gains its AP as each of its turns starts (calcTurnStart); the longplay's party enters with none.
        Ap = 0;
        // A battle starts with no boosts, as the longplay's battles do.
        BoostGauge = 0;
        Attack = attack;
        Defense = defense;
    }
}

/// <summary>
/// Pure retail battle rules and forced <c>JumpBattle</c> post-battle story progression (<c>ST9001..ST9026</c>).
/// </summary>
public static class BattleRules
{
    /// <summary>Post-battle story event id for forced <c>JumpBattle</c> places (<c>ST9001..ST9026</c>), or 0 when none.</summary>
    public static int PostBattleEvent(int placeId) => placeId switch
    {
        9001 => 1020, // SCE01002
        9002 => 1030, // SCE01003
        9003 => 1032, // SCE01003B2
        9004 => 1390, // SCE01039
        9005 => 1391, // SCE01039B
        9011 => 2041, // SCE02004B
        9012 => 2071, // SCE02007B
        9013 => 2331, // SCE02033B
        9014 => 2560, // SCE02056A
        9015 => 2070, // SCE02007
        9021 => 3270, // SCE03027
        9022 => 3480, // SCE03048
        9023 => 3504, // SCE03050C2
        9024 => 3561, // SCE03056B
        9025 => 3562, // SCE03056C
        9026 => 3160, // SCE03016
        _ => 0,
    };

    public static BattleCombatant MakePartyMember(GameState state, int id)
    {
        var v = state.Vitals(id);
        int hp = v.Hp > 0 ? v.Hp : 1;
        return new BattleCombatant(v.Name, v.MaxHp, v.MaxEp, v.EffectiveAttack, v.EffectiveDefense, id, hp, v.Ep);
    }

    public static string FormatEnemyName(string model, int group)
    {
        if (string.IsNullOrEmpty(model)) return $"Hostile #{group}";
        int slash = model.LastIndexOf('/');
        string leaf = slash >= 0 ? model[(slash + 1)..] : model;
        return leaf.Replace('_', ' ').ToUpperInvariant();
    }
}
