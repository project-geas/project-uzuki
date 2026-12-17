// SPDX-License-Identifier: AGPL-3.0-only
using System.Collections.Generic;
using System.Numerics;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// An actor of the field: the model it is drawn with, where it stands, how it is turned, how big it is and how it is
/// seen.
/// </summary>
/// <remarks>
/// The retail keeps this state in the character it draws and in the arguments the character and its peer share: the
/// arguments are a block of words the scripts write to and read back, and they are addressed by the byte offset of
/// the field they belong to.
/// </remarks>
public sealed class FieldActor
{
    /// <summary>
    /// The bytes of the retail's argument block the game reads: Chr.setArgs writes into the actor from 0xc0 unbounded,
    /// and an enemy's command list runs to 512 (six arrays of sixteen words from 128).
    /// </summary>
    private const int ArgumentBytes = 512;

    /// <summary>The model's name, as the retail names it ("char/pc/kosmos1").</summary>
    public string Model { get; set; } = "";

    /// <summary>Where the actor stands.</summary>
    public Vector3 Position { get; set; }

    /// <summary>How the actor is turned, in degrees: the retail's own three angles.</summary>
    public Vector3 Turn { get; set; }

    /// <summary>How big the actor is.</summary>
    public Vector3 Scale { get; set; } = Vector3.One;

    /// <summary>Whether the actor is seen.</summary>
    public bool Visible { get; set; } = true;

    /// <summary>Model surface groups hidden by <c>Chr.setVisible(group, false)</c> or <c>Unit.setVisible(group, false)</c>.</summary>
    public HashSet<int> HiddenGroups { get; } = new();

    /// <summary>The signal the actor was given.</summary>
    public int Signal { get; set; }

    /// <summary>The flags the script gave the actor.</summary>
    public int Flags { get; set; }

    /// <summary>
    /// The filter the character is drawn with (<c>Chr.setFilter</c>, 0x300250): the retail's two filters are the two
    /// functions its own drawing calls (ACT_filterGuno at 0x30b8c0 for the number 2 and ACT_filterStealth at
    /// 0x30b918 for the number 3), and the number the script gives names one of them; zero when the character is
    /// drawn whole.
    /// </summary>
    public int Filter { get; set; }

    /// <summary>
    /// The filter's four numbers (<c>Chr.setFilterParam</c>, 0x300368): the retail writes the first four numbers of
    /// the array the script gives into the character, at 0x9c0 to 0x9cc of its own block.
    /// </summary>
    public Vector4 FilterParams { get; set; }

    /// <summary>
    /// The two numbers the script stops the character's hair with (<c>Chr.hairStop</c>, 0x301010): the retail writes
    /// them into the character's own hair words, at 0x754 and 0x758 of its block.
    /// </summary>
    public (int First, int Second) HairStop { get; set; }

    /// <summary>
    /// The offset the character's place in the drawing order is moved by (<c>Chr.setSortOffset</c>, 0x3004e8, and
    /// <c>Unit.setSortOffset</c>, 0x304bf8): the retail keeps it in the character's own block, at 0x9e0 for a
    /// character and at 0x2ec for a unit.
    /// </summary>
    public float SortOffset { get; set; }

    /// <summary>
    /// The actor that holds the model the character is drawn with (<c>Chr.setPeer</c>, 0x3008f0): the retail writes
    /// the peer into the character's own peer field and the character into the peer's own field at 0x4c0. The
    /// field's characters are the map's own units, and each of them holds its own model.
    /// </summary>
    public FieldActor? Peer { get; set; }

    /// <summary>The motion flags set or cleared by <c>Chr.setMotionFlags</c> (0x3001d0).</summary>
    public int MotionFlags { get; set; }

    /// <summary>
    /// Whether the character may fall off the edge of the ground it walks on (<c>Chr.setEdgeFall</c>): the retail
    /// sets its own bit 0x8 in the character's own word of flags, the halfword at 0x4d0 of the character
    /// (<c>Java_xeno_Chr_setEdgeFall__I</c>, 0x2ffdf8).
    /// </summary>
    public bool EdgeFall { get; set; }

    /// <summary>
    /// Whether the character rides the elevator (<c>Chr.setElevatorMode</c>): the retail sets its own bit 0x20 in
    /// the same word (<c>Java_xeno_Chr_setElevatorMode__I</c>, 0x3000a8).
    /// </summary>
    public bool ElevatorMode { get; set; }

    /// <summary>
    /// The render level the actor is drawn with, as the retail's own word. The retail keeps the word in the actor and
    /// hands it to its model library, which shades the actor with it; the engine's materials know no such word, so the
    /// level is carried and not acted on.
    /// </summary>
    public int RenderLevel { get; set; }

    /// <summary>The method name the script bound to talking to this actor (<c>Chr.talkto</c>, 0x300768).</summary>
    public string TalkHandler { get; set; } = "";

    /// <summary>The method name the script bound to touching this actor (<c>Chr.touchto</c>, 0x3007d0).</summary>
    public string TouchHandler { get; set; } = "";

    /// <summary>The id assigned by <c>Chr.setID</c>.</summary>
    public int Id { get; set; }

    /// <summary>Whether collision is enabled (<c>Chr.setCollision</c>).</summary>
    public bool Collision { get; set; } = true;

    /// <summary>The pivot offset assigned by <c>Unit.setPivot</c>.</summary>
    public Vector3 Pivot { get; set; }

    /// <summary>The parent actor attached by <c>Chr.setParent</c> or <c>Unit.setParent</c>.</summary>
    public FieldActor? Parent { get; set; }

    /// <summary>The path the script started the actor by, as the retail's own paths number them.</summary>
    public int Started { get; set; } = -1;

    /// <summary>
    /// Where the actor looks. The field's actors are drawn whole, so the retail's own look has no bone to turn here;
    /// the game keeps what the script says of it.
    /// </summary>
    public Gaze Gaze { get; } = new();

    /// <summary>The number the retail knows the actor by, which it hands out in order.</summary>
    public int Serial { get; set; }

    /// <summary>The motion the actor is playing, and whether it loops.</summary>
    public int Motion { get; set; } = -1;

    /// <summary>The motion pack the actor's script loaded for it (the place's <c>loadmot</c> buffer it names); empty when none.</summary>
    public string MotionPack { get; set; } = "";

    /// <summary>Whether the motion loops.</summary>
    public bool Loops { get; set; }

    /// <summary>The bytes the character and its peer share, addressed by the byte offset of the field.</summary>
    private readonly byte[] _arguments = new byte[ArgumentBytes];

    /// <summary>
    /// Starts the actor's arguments as the retail's own actor starts them: the numbers the retail keeps at one are the
    /// ones the actor has not been given, and the number of the call the broken event carries is one of them.
    /// </summary>
    public FieldActor()
    {
        SetArgument(2, -1, 2);
        SetArgument(5, -1, 1);
        SetArgument(44, -1, 1);
        SetArgument(45, -1, 1);
        SetArgument(46, -1, 1);
        SetArgument(48, -1, 2);
        SetArgument(52, -1, 4);
        SetArgument(56, -1, 4);
        SetArgument(64, -1, 4);
        SetArgument(68, -1, 4);
        SetArgument(72, -1, 4);
        SetArgument(80, -1, 2);
    }

    /// <summary>Whether the actor is an object the player can break.</summary>
    public bool Breakable { get; set; }

    /// <summary>Whether the actor is a field enemy/NPC (<c>xeno/Enepc</c>) that can trigger a battle encounter.</summary>
    public bool Enemy { get; set; }

    /// <summary>Whether the actor is an elevator platform (<c>Unit.initElevatorFunc</c>).</summary>
    public bool Elevator { get; set; }

    /// <summary>Whether the actor casts a ground shadow (<c>Chr.setShadow</c>/<c>Unit.setShadow</c>).</summary>
    public bool ShadowEnabled { get; set; }

    /// <summary>Shadow clip scale (<c>Chr.shadow_clip_scale</c>, 0x300ed8).</summary>
    public float ShadowClipScale { get; set; } = 1f;

    /// <summary>Weapon hand index (<c>Chr.setHand</c>, 0x2fef50).</summary>
    public int Hand { get; set; }

    /// <summary>Shape flags (<c>Chr.ignoreShape</c> bit 0x400, 0x301380).</summary>
    public int ShapeFlags { get; set; }

    /// <summary>Whether skeletal motion advancement is paused (<c>Chr.setMotNoUpdate</c>).</summary>
    public bool MotionPaused { get; set; }

    /// <summary>Whether the actor is mirrored horizontally (<c>Chr.setSymmetryY</c>).</summary>
    public bool SymmetryY { get; set; }

    /// <summary>Home position recorded for enemy patrol/chase AI, and previous position for elevator carrying.</summary>
    public Vector3? HomePosition { get; set; }
    public Vector3? PreviousPosition { get; set; }

    /// <summary>
    /// The number the retail knows the model of the object by (28690 for the trigger the retail takes away without a
    /// word). The script names the model of the object it makes, and the retail keeps that number in the object.
    /// </summary>
    public int ModelId { get; set; }

    /// <summary>Whether the object has been broken.</summary>
    public bool Broken { get; set; }

    /// <summary>Whether the object has been taken away.</summary>
    public bool Gone { get; set; }

    /// <summary>
    /// The crate or trap the object is hidden in until it breaks (SetHideObject: the container's byte at 5 names the
    /// object), or null.
    /// </summary>
    public FieldActor? HiddenIn { get; set; }

    /// <summary>
    /// The frames the broken object is still drawn for, as the retail's own broken object is; a negative number for an
    /// object the engine leaves where it is, for the script to take away itself.
    /// </summary>
    public int Frames { get; set; }

    /// <summary>
    /// The step the retail's own object's update has reached (the unit's byte at 0xa2): the item box's 0 shut, 1
    /// asked to open, 2 its lid turning and 3 open.
    /// </summary>
    public int Step { get; set; }

    /// <summary>
    /// The hits a trap gives the enemies its burst reaches (its unit's flags 0x400000 to 0x4000000, which the trap set-up
    /// gives it by its kind), or the hits an enemy has taken (the enemy's flags 0x800000 to 0x8000000).
    /// </summary>
    public int Hits { get; set; }

    /// <summary>
    /// The thirty-a-second frames a hit enemy still stands where it is: the hit's own state (Enemy_Damage_Explosion, 30
    /// frames), then for a burnt one the stun its burn gave it (Enemy_Stiff, the enemy's +0x4e, 300 a burn).
    /// </summary>
    public int Held { get; set; }

    /// <summary>What a field enemy is doing (the retail's state, ext+0x48).</summary>
    public EnemyState EnemyState { get; set; }

    /// <summary>The thirty-a-second frames the enemy has been in its state (ext+0x44).</summary>
    public int StateFrames { get; set; }

    /// <summary>Where a wandering enemy is walking to.</summary>
    public Vector3 RouteTarget { get; set; }

    /// <summary>The frames the enemy has chased for (ext+0x6e).</summary>
    public int ChaseFrames { get; set; }

    /// <summary>
    /// The thirty-a-second steps an electric hit still slows this enemy for, and a seal still holds it (+0x50, +0x52):
    /// while they last its hit's flag stays, which slows its chase and gives the battle its bonus.
    /// </summary>
    /// <summary>The way, in degrees, an enemy turns toward a share at a time (unit +0x9e4); none until it is given one.</summary>
    public float? AimTurn { get; set; }

    /// <summary>How far a reaching enemy reaches this step (Enemy_Tentacle); 0 when it does not reach.</summary>
    public float TentacleReach { get; set; }

    public int ElectricFrames { get; set; }
    public int SealFrames { get; set; }

    /// <summary>The frames the retail's own object has counted (the unit's halfword at 0xa8): how far the item box's lid has turned.</summary>
    public int Count { get; set; }

    /// <summary>
    /// Writes the bytes of the argument block, as the retail's own setter does: the offset is the byte offset of the
    /// field the bytes belong to and the width is the width of the field.
    /// </summary>
    /// <param name="offset">The byte offset of the field.</param>
    /// <param name="value">The value to write.</param>
    /// <param name="width">The width of the field: one for a byte, two for a halfword and four for a word.</param>
    public void SetArgument(int offset, int value, int width)
    {
        for (int i = 0; i < width; i++)
        {
            int at = offset + i;
            if (at < 0 || at >= ArgumentBytes) continue;
            _arguments[at] = (byte)(value >> (i * 8));
        }
    }

    /// <summary>
    /// Reads the bytes of the argument block, as the retail's own getter does.
    /// </summary>
    /// <param name="offset">The byte offset of the field.</param>
    /// <param name="width">The width of the field: one for a byte, two for a halfword and four for a word.</param>
    public int GetArgument(int offset, int width)
    {
        int value = 0;
        for (int i = 0; i < width; i++)
        {
            int at = offset + i;
            if (at < 0 || at >= ArgumentBytes) continue;
            value |= _arguments[at] << (i * 8);
        }
        return width == 2 ? (short)value : value;
    }
}

/// <summary>
/// What a field enemy is doing, by the retail's own numbers (ACT_updateEnemy's states): it stands, it has just seen the
/// player, it chases them, or it has given up and goes back to where it stood.
/// </summary>
public enum EnemyState { Pause = 1, Threat = 2, Route = 4, Found = 5, Chase = 6, Tentacle = 10 }
