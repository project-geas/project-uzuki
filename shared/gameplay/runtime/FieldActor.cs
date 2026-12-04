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

    /// <summary>The motion flags set or cleared by <c>Chr.setMotionFlags</c> (0x3001d0).</summary>
    public int MotionFlags { get; set; }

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
    /// The frames the broken object is still drawn for, as the retail's own broken object is; a negative number for an
    /// object the engine leaves where it is, for the script to take away itself.
    /// </summary>
    public int Frames { get; set; }

    /// <summary>
    /// The step the retail's own object's update has reached (the unit's byte at 0xa2): the item box's 0 shut, 1
    /// asked to open, 2 its lid turning and 3 open.
    /// </summary>
    public int Step { get; set; }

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

    /// <summary>
    /// Whether a field enemy meets the player by touch: the retail's enemy runs its command list every frame
    /// (Start_Enemy_Command: the count at 96, each command's kind from 128 and first operand from 192, a word each),
    /// and only a freeze command (kind 4) with an operand other than 0 lets ACT_updateEnemy test the touch;
    /// ACT_createEnemy starts the list empty. Place 210's tutorial enemy has none, and Shion stands on it.
    /// </summary>
    public bool Touchable
    {
        get
        {
            int state = 0, count = System.Math.Clamp(GetArgument(96, 4), 0, 16);
            for (int command = 0; command < count; command++)
                if (GetArgument(128 + command * 4, 4) == 4) state = GetArgument(192 + command * 4, 4);
            return state != 0;
        }
    }
}
