// SPDX-License-Identifier: AGPL-3.0-only

namespace Wol.Games.Saga.Runtime;

public enum AgwsActionKind { Strike, Weapon, Guard, Special }
public enum AgwsOutcome { Ongoing, Victory, Defeat }

public sealed record AgwsFrameSpec(string Name, int MaxHp, int MaxEn, int Attack, int Defense, int RewardGold);

public sealed class AgwsMech
{
    public AgwsFrameSpec Spec { get; }
    public int Hp { get; set; }
    public int En { get; set; }
    public bool Guarding { get; set; }
    public bool Alive => Hp > 0;

    public AgwsMech(AgwsFrameSpec spec)
    {
        Spec = spec;
        Hp = spec.MaxHp;
        En = spec.MaxEn;
    }
}

/// <summary>
/// Pure AGWS Battling Arena frame specs and ladder definitions.
/// </summary>
public static class AgwsArenaRules
{
    public static readonly AgwsFrameSpec[] PlayerFrames =
    {
        new("VX-10000", 400, 100, 48, 18, 0),
        new("AG-02 Heavy", 480, 90, 56, 22, 0),
        new("VX-4000", 360, 120, 44, 15, 0),
    };

    public static readonly AgwsFrameSpec[] ArenaOpponents =
    {
        new("AG-01 Scout", 280, 80, 32, 12, 200),
        new("AG-03 Striker", 380, 100, 42, 16, 400),
        new("AG-05 Champion", 500, 120, 52, 20, 800),
    };
}
