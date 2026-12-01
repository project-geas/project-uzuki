// SPDX-License-Identifier: AGPL-3.0-only

namespace Wol.Games.Saga.Runtime;

public enum XenocardKind { Battle, Event, Situation }
public enum XenocardOutcome { Ongoing, Victory, Defeat }

public sealed record XenocardDef(string Name, XenocardKind Kind, int Attack, int Hp, int EffectValue, string Description);

public sealed class XenocardFieldCard
{
    public XenocardDef Def { get; }
    public int Attack { get; set; }
    public int Hp { get; set; }
    public bool Alive => Hp > 0;

    public XenocardFieldCard(XenocardDef def)
    {
        Def = def;
        Attack = def.Attack;
        Hp = def.Hp;
    }
}

/// <summary>
/// Pure Xenocard collectible card duel data definitions and starter catalog.
/// </summary>
public static class XenocardRules
{
    public static readonly XenocardDef[] StarterCatalog =
    {
        new("Shion", XenocardKind.Battle, 3, 4, 0, "Vector chief engineer."),
        new("KOS-MOS", XenocardKind.Battle, 5, 5, 0, "Anti-Gnosis battle android."),
        new("chaos", XenocardKind.Battle, 3, 5, 0, "Mysterious support fighter."),
        new("MOMO", XenocardKind.Battle, 2, 4, 0, "Realian Ether specialist."),
        new("Jr.", XenocardKind.Battle, 4, 4, 0, "Durandal commander."),
        new("Ziggy", XenocardKind.Battle, 4, 6, 0, "Cyborg vanguard."),
        new("AGWS VX-10000", XenocardKind.Battle, 5, 6, 0, "Heavy assault frame."),
        new("Gnosis Cyclops", XenocardKind.Battle, 4, 4, 0, "Aggressive Gnosis unit."),
        new("Ether Boost", XenocardKind.Event, 0, 0, 2, "Boosts all friendly Battle cards by +2 ATK."),
        new("Med Kit", XenocardKind.Event, 0, 0, 3, "Restores +3 Player Life."),
        new("Beam Barrage", XenocardKind.Event, 0, 0, 2, "Deals 2 direct damage to opponent Life."),
        new("Encephalon Link", XenocardKind.Situation, 0, 0, 1, "Situation: all friendly cards gain +1 ATK."),
    };
}
