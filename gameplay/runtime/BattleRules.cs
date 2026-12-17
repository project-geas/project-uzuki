// SPDX-License-Identifier: AGPL-3.0-only
using System;

namespace Wol.Games.Saga.Runtime;

public enum BattleActionKind { Attack, Tech, Ether, Boost, Agws, Guard, Item, Escape, Move, Weapon, DoubleAct }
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
    public int Attack { get; }
    public int Defense { get; }
    public int EffectiveAttack => Attack;
    public int EffectiveDefense => Defense;
    /// <summary>Whether the unit is an A.G.W.S. (its record's 0x40, calcUP's 0x1c).</summary>
    public bool IsAgws => ((Record?.Flags ?? 0) & 0x40) != 0;
    public bool Guarding { get; set; }
    /// <summary>
    /// The rounds left in each of the unit's three weapons (calcUP's 0x70): a weapon that takes rounds (calcAttWpnChk)
    /// starts with its record's byte 0x10 when the unit is made (unitParaInit), loses one a shot (calcWpnUse) and holds
    /// 255 for ever; 16 for the VX's SMG99AG, 12 for KOS-MOS's back-pack gun.
    /// </summary>
    public int[] Ammo { get; } = new int[3];
    /// <summary>
    /// The statuses the unit holds for a number of turns, a mask for each of the battle's eight groups (calcUP's 0xac):
    /// group 0 holds Poison as 0x800, Slow as 0x1000 and Stop as 0x2000, group 1 Sleep as 0x2000 (the installed
    /// statuses name each one).
    /// </summary>
    public int[] Statuses { get; } = new int[8];

    /// <summary>The statuses the unit holds for the whole battle, a mask for each group (calcUP's 0xbc).</summary>
    public int[] LastingStatuses { get; } = new int[8];

    /// <summary>
    /// The turns each timed status has left, group g's bit i at 16g + i, 255 for one that lasts until cured (calcUP's
    /// 0xcc). A mask with no bit names slot 16 of its group, which is the next group's first, as the retail's
    /// calcStatBit2Idx does; the last byte is group 7's.
    /// </summary>
    public byte[] StatusTurns { get; } = new byte[8 * 16 + 1];

    /// <summary>Whether the unit itself holds any of <paramref name="mask"/>'s statuses of group <paramref name="group"/>, timed or lasting.</summary>
    /// <summary>
    /// The ether slots the unit may cast no more this battle, bit n for slot n (calcUP's 0x14c): casting an ether whose
    /// record holds 0x2000 sets every slot holding it (unitCmdEther, calcEtherDisableSet).
    /// </summary>
    public int EthersSpent { get; set; }

    /// <summary>
    /// The unit's own copy of its 52-byte record (calcUP's, which unitParaInit fills from the table), made the first
    /// time the battle reads it: its parameters, weaknesses (0x18), resistances (0x1a) and kind (0x1c), which a set's
    /// code may change for this unit alone (UNITPARA_SET).
    /// </summary>
    public byte[]? UnitRecord { get; set; }

    public bool Holds(int group, int mask) => ((Statuses[group] | LastingStatuses[group]) & mask) != 0;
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

    /// <summary>The member an A.G.W.S. carries (the unit's 0x50, unitCmdUnitChange), whose portrait and EP it shows; null for any other unit.</summary>
    public BattleCombatant? Pilot { get; init; }

    /// <summary>What the unit's equipment adds to its attack, defence and ether defence (nothing for an enemy).</summary>
    public (int Attack, int Defence, int EtherDefence) Equipment { get; set; }

    /// <summary>The unit's agility (its record's byte 0x0e): the quicker, the shorter its wait between turns.</summary>
    public int Agility { get; set; } = 5;

    /// <summary>The wait count left before the unit joins the battle's action stock (calcUP's 0x40).</summary>
    public int Wait { get; set; }

    /// <summary>Whether the unit holds a turn in the action stock it has not taken yet (flag 0x10).</summary>
    public bool Stocked { get; set; }

    /// <summary>
    /// Whether the unit has boosted and not yet ended the turn it boosted into (its flag 0x400, set by calcBoost and
    /// cleared by calcTurnEnd). The enemies' code asks after it (STATCHK).
    /// </summary>
    public bool Boosted { get; set; }

    /// <summary>The unit whose command last reached this one (calcUP's 0x150), or null after a status's damage.</summary>
    public BattleCombatant? StruckBy { get; set; }

    /// <summary>The chance, of a hundred, that an enemy boosts as a turn starts (its record's byte 0x20).</summary>
    public int BoostChance { get; set; }

    /// <summary>Whether the unit has struck critically this turn (its flag 0x2000), which raises its next chance.</summary>
    public bool CriticalStreak { get; set; }

    /// <summary>What the techniques of the unit's turn add to its next wait, in agility steps (calcUP's 0x3e).</summary>
    public int Delay { get; set; }

    /// <summary>
    /// The wait the unit starts with and takes again after each turn (calcWct): 9 × (delay − agility) + 180, half as long
    /// again under Slow (group 0's 0x1000, or group 4's 0x800 for a frame), a quarter shorter under Speed 25 (group 2's
    /// 0x100, group 6's 0x4000) and half shorter under Speed 50 (group 2's 0x80, group 6's 0x2000).
    /// </summary>
    public int FullWait
    {
        get
        {
            int wait = 9 * (Delay - Agility) + 180, more = 0;
            if (Holds(0, 0x1000) || Holds(4, 0x800)) more = wait / 2;
            if (Holds(2, 0x100) || Holds(6, 0x4000)) more -= wait / 4;
            if (Holds(2, 0x80) || Holds(6, 0x2000)) more -= wait / 2;
            return wait + more;
        }
    }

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

/// <summary>How a strike meets its target (calcHit): struck, missed (the target evades: unitCmdEva) or guarded (calcHit's 0x200: unitCmdDef).</summary>
public enum StrikeHit
{
    Struck,
    Missed,
    Guarded,
}
