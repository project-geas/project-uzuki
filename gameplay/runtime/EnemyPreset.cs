// SPDX-License-Identifier: AGPL-3.0-only
namespace Wol.Games.Saga.Runtime;

/// <summary>
/// One record of a place's enemy presets (Enemy_LoadPreset's <c>matumoto/NAME.dat</c>, 0x50 bytes a record), which an
/// enemy's argument 0x2c picks and Enemy_Init gives it.
/// </summary>
/// <param name="Lose">How far the player may get before a chasing enemy gives up, in metres (+0x04).</param>
/// <param name="Speed">How far the enemy runs a thirty-a-second frame when it chases, in metres (+0x0c).</param>
/// <param name="Fan">How wide the enemy sees, in degrees about where it faces (+0x10).</param>
/// <param name="Sight">How far the enemy sees, in metres (+0x14).</param>
/// <param name="Radius">The enemy's radius, which the player touches it within (+0x1c).</param>
/// <param name="Kind">The enemy's kind of behaviour (+0x2e): 5 stands where it is until it sees the player.</param>
/// <param name="Pause">The frames the enemy stands still between its moves (+0x24).</param>
/// <param name="ChaseFrames">The most frames the enemy chases for (+0x30); 0 for no limit.</param>
/// <param name="Stride">How far each leg of the enemy's wandering goes, in metres (+0x00).</param>
/// <param name="Walk">How far the enemy walks a thirty-a-second frame when it wanders, in metres (+0x08).</param>
/// <param name="Flags">The enemy's flags (+0x3c, which Enemy_Init keeps at +0x37e0): 1 warns the player while it hunts
/// them, the screen's WARNING (effect 0x2d7).</param>
/// <param name="Threat">The frames the enemy stands threatening where it gave up its chase before it walks again (+0x28,
/// which Enemy_Init keeps as its argument 0x1c and Enemy_Threat counts).</param>
/// <param name="TentacleFrames">The frames a reaching enemy (kinds 2, 3, 4 and 7, which reach for the player they see
/// instead of chasing it) reaches for (+0x32).</param>
/// <param name="TentacleFrom">The frame of its reach that it starts to stretch (+0x38).</param>
/// <param name="TentacleTo">The frame it is stretched furthest (+0x3a).</param>
/// <param name="TentacleReach">How far it reaches at the furthest, in metres (+0x34).</param>
public readonly record struct EnemyPreset(float Lose, float Speed, float Fan, float Sight, float Radius, int Kind, int Pause, int ChaseFrames, float Stride, float Walk, int Flags = 0, int Threat = 0,
    int TentacleFrames = 30, int TentacleFrom = 5, int TentacleTo = 25, float TentacleReach = 0f);
