// SPDX-License-Identifier: AGPL-3.0-only
using System.Numerics;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Where a character looks. The retail keeps the point it looks at, what it looks at, the angle of its own eyes
/// and how fast each of them turns.
/// </summary>
/// <remarks>
/// <para>
/// The retail's look controller turns the head of a character seven tenths of the way to what it looks at and lets the
/// eyes make up the rest. The head may turn eighty five degrees to the side and sixty degrees up and down, and it
/// moves ten degrees a second to the side and five up and down, for every unit of the speed the script gives it. The
/// eyes move eight degrees a second, and their two angles cross a little, so that they meet on what they look at.
/// </para>
/// </remarks>
public sealed class Gaze
{
    /// <summary>Where it looks, as the script names the point.</summary>
    public Vector3 Point { get; set; }
    /// <summary>What it looks at: as it stands, the camera, the point, a character or a unit.</summary>
    public GazeTarget Target { get; set; } = GazeTarget.Default;
    /// <summary>The character or the unit it looks at, when it looks at one.</summary>
    public object? Object { get; set; }
    /// <summary>The angle of its own eyes, in radians.</summary>
    public Vector3 Eyes { get; set; }
    /// <summary>How fast its eyes turn, in radians a second.</summary>
    public float EyeSpeed { get; set; } = 1f;
    /// <summary>How fast its head turns, in radians a second.</summary>
    public float LookSpeed { get; set; } = 1f;
    /// <summary>How the retail's look controller moves its eyes: fourteen is the angle the script names.</summary>
    public int EyeMode { get; set; }

    /// <summary>
    /// The angle the head has turned to: the turn to the side and the turn up and down, in radians. The retail keeps
    /// these two numbers for the head and moves them towards what the character looks at.
    /// </summary>
    public Vector2 Head { get; set; }

    /// <summary>
    /// The angle the eyes have turned to: the turn to the side and the turn up and down, in radians.
    /// </summary>
    public Vector2 EyeTurn { get; set; }
}

/// <summary>What a character looks at, as the retail numbers it.</summary>
public enum GazeTarget { Default = 1, Camera = 2, Point = 3, Character = 4, Unit = 5 }
