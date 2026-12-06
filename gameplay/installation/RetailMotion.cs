// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A motion of the retail game: one curve set, which holds the movement of every joint of a skeleton over a stretch of
/// time. The motions of the field live in the motion packs (<c>motion\shion_cf.fpk</c>), each of which holds a set of
/// them; a pack names a skeleton in every curve set it holds, so that the movement of one character is not played on
/// another.
/// </summary>
/// <remarks>
/// <para>
/// A curve set starts with a sixteen byte header: the magic 'FCV\0', the format, the number of frames the curve runs
/// over, the first and last frame it plays by default and a shift of the sampling time. Then comes the attribute
/// stream, which holds the records that describe the curve set as a whole: the skeleton's name and any user data. Then
/// come the joints, one record each, in the order of the skeleton's joints.
/// </para>
/// <para>
/// A joint's record says which of its ten components carry movement: three translations, three rotations, three scales
/// and a flag. A component that carries none takes the joint's rest value, and one that carries a curve with no value
/// of its own is zero. Each component that does is followed by a key header, which says whether the component is
/// constant, always zero, or a run of spline keys.
/// </para>
/// <para>
/// A key holds its time as a sixteenth of the curve's length, where zero is the start and 65535 the end, and its
/// value. Some keys also hold the tangents of the curve there, in value units a second; the curve between two keys is
/// a Hermite curve over them, and a key with no tangent eases into and out of its neighbours.
/// </para>
/// </remarks>
public sealed class RetailMotion
{
    /// <summary>The magic of a motion pack, 'FPK\0'.</summary>
    public const uint PackMagic = 0x004B5046;

    /// <summary>The magic of a curve set, 'FCV\0'.</summary>
    public const uint CurveMagic = 0x00564346;

    /// <summary>The magic of a camera motion pack, 'CAM\0'.</summary>
    public const uint CameraMagic = 0x004D4143;

    /// <summary>The length of a frame, in seconds: the game counts motion time in frames of a thirtieth of a second.</summary>
    public const double FrameTime = 1.0 / 30.0;

    /// <summary>The key time that marks the end of a curve.</summary>
    private const int EndOfCurve = 0xffff;

    /// <summary>
    /// The channel flag that says the first link of a chain bends toward another joint, its pole (the joint's
    /// <see cref="Joint.Pivot"/>).
    /// </summary>
    public const int LinkPole = 0x0002;

    /// <summary>The channel flag that says the joint takes its translation from another joint.</summary>
    public const int LinkTranslation = 0x0004;

    /// <summary>The channel flag that says the joint takes its rotation from another joint.</summary>
    public const int LinkRotation = 0x0008;

    /// <summary>How a component's curve is written.</summary>
    public enum Shape : byte
    {
        /// <summary>The component is zero.</summary>
        Zero = 0,
        /// <summary>The component holds one value for the whole curve.</summary>
        Constant = 1,
        /// <summary>The component holds a run of keys.</summary>
        Spline = 3,
    }

    /// <summary>How the curve leaves a key.</summary>
    public enum Bend : byte
    {
        /// <summary>The value rises in a straight line to the next key.</summary>
        Linear = 0,
        /// <summary>The curve leaves the key with its own outgoing tangent.</summary>
        Hermite = 1,
        /// <summary>The curve eases in and out, with no tangent at either end.</summary>
        Ease = 2,
        /// <summary>The value holds until the next key.</summary>
        Step = 3,
        /// <summary>The curve leaves the key with the one tangent it carries.</summary>
        Tangent = 4,
    }

    /// <summary>
    /// A motion pack: the motions of one character, of one object or of one event script. A motion id names a pack
    /// (the bank, bits 8 to 10) and a motion in it (the entry, bits 0 to 7).
    /// </summary>
    public sealed class Pack
    {
        /// <summary>The pack's format: three holds the table of the entries' attributes, two the older layout.</summary>
        public int Format { get; }

        /// <summary>The number of motions the pack holds.</summary>
        public int Count { get; }

        /// <summary>The motions of the pack, by entry; an entry that is empty holds nothing.</summary>
        public IReadOnlyList<CurveSet?> Motions { get; } = Array.Empty<CurveSet?>();

        /// <summary>
        /// The attribute each motion is played with: the entry's own number in the pack, which picks the playback
        /// range of the curve set that serves it.
        /// </summary>
        public IReadOnlyList<int> Slots { get; } = Array.Empty<int>();

        /// <summary>
        /// Reads a motion pack of the disc.
        /// </summary>
        /// <param name="data">The pack file.</param>
        public Pack(byte[] data)
        {
            if (data.Length < 0x10 || Word(data, 0) != PackMagic) throw new InvalidDataException("The motion pack is not a retail 'FPK' file.");
            Format = Half(data, 0x04);
            Count = (int)Word(data, 0x08);
            int offset = Half(data, 0x0e);
            if (Count < 0 || 0x10 + 8 * Count > data.Length) throw new InvalidDataException("The motion pack's table lies outside the file.");
            var entries = new uint[Count];
            for (int index = 0; index < Count; index++) entries[index] = Word(data, 0x10 + index * 4);
            var slots = new int[Count];
            for (int index = 0; index < Count; index++) slots[index] = (int)(Word(data, 0x10 + 4 * Count + index * 4) & 0xffff);
            var motions = new CurveSet?[Count];
            for (int index = 0; index < Count; index++)
            {
                if (entries[index] == 0) continue;
                long at = entries[index] + (Format == 2 ? offset : 0);
                if (at < 0 || at + 0x10 > data.Length) throw new InvalidDataException("The motion pack names a motion outside the file.");
                motions[index] = new CurveSet(data, (int)at);
            }
            Motions = motions;
            Slots = slots;
        }
    }

    /// <summary>One motion: the movement of every joint of a skeleton over a stretch of time.</summary>
    public sealed class CurveSet
    {
        /// <summary>The skeleton the motion moves, as the retail names it ("SHION").</summary>
        public string Name { get; } = "";

        /// <summary>The format of the curve set.</summary>
        public int Format { get; }

        /// <summary>The number of frames the curve runs over, which sets the times of its keys.</summary>
        public int Frames { get; }

        /// <summary>The first frame the motion plays by default.</summary>
        public int First { get; }

        /// <summary>The last frame the motion plays by default.</summary>
        public int Last { get; }

        /// <summary>The shift of the sampling time, in frames.</summary>
        public int Offset { get; }

        /// <summary>The joints the motion moves, in the order of the skeleton's joints.</summary>
        public IReadOnlyList<Joint> Joints { get; } = Array.Empty<Joint>();

        /// <summary>
        /// Reads a curve set of the disc.
        /// </summary>
        /// <param name="data">The pack file.</param>
        /// <param name="at">Where the curve set starts.</param>
        public CurveSet(byte[] data, int at)
        {
            if (at < 0 || at + 0x10 > data.Length || Word(data, at) != CurveMagic) throw new InvalidDataException("The motion is not a retail 'FCV' curve set.");
            Format = Half(data, at + 0x04);
            Frames = Half(data, at + 0x06);
            First = Half(data, at + 0x08);
            Last = Half(data, at + 0x0a);
            Offset = (short)Half(data, at + 0x0c);
            int size = (int)Word(data, at + 0x10);
            int end = at + 0x10 + size;
            if (end < at + 0x10 || end > data.Length) throw new InvalidDataException("The motion's attribute stream lies outside the file.");
            int record = at + 0x14;
            while (record < end)
            {
                int length = Half(data, record), type = Half(data, record + 2);
                if (length < 4 || record + length > end) { record = end; break; }
                if (type == 1)
                {
                    var text = new char[Math.Min(8, length - 4)];
                    for (int index = 0; index < text.Length; index++)
                    {
                        byte value = data[record + 4 + index];
                        if (value == 0) break;
                        text[index] = (char)value;
                    }
                    Name = new string(text).TrimEnd('\0');
                }
                record += length;
                if (type == 0) break;
            }
            var joints = new List<Joint>();
            while (record + 4 <= data.Length)
            {
                int length = Half(data, record), type = Half(data, record + 2);
                if (type != 4) break;
                int flags = Half(data, record + 4), mask = Half(data, record + 6);
                int translation = 0, pivot = 0, rotation = 0;
                if (length == 12)
                {
                    translation = Half(data, record + 8);
                    pivot = Half(data, record + 10);
                    rotation = Half(data, record + 12);
                }
                record += 4 + length;
                if (flags == 0xffff) break;
                var curves = new Curve?[10];
                for (int bit = 0; bit < 10; bit++)
                {
                    if ((mask & 1 << bit) == 0) continue;
                    curves[bit] = ReadCurve(data, ref record);
                }
                joints.Add(new Joint { Flags = flags, Mask = mask, Translation = translation, Pivot = pivot, Rotation = rotation, Curves = curves });
            }
            Joints = joints;
        }

        internal static Curve ReadCurve(byte[] data, ref int record)
        {
            if (record + 4 > data.Length) throw new InvalidDataException("The motion's keys lie outside the file.");
            int count = Half(data, record), shape = Half(data, record + 2) & 0xf;
            if (shape == (int)Shape.Constant)
            {
                var curve = new Curve { Shape = Shape.Constant, Constant = Float(data, record + 4) };
                record += 8;
                return curve;
            }
            if (shape == (int)Shape.Spline)
            {
                var keys = new List<Key>(count);
                record += 4;
                for (int index = 0; index < count; index++)
                {
                    var bend = (Bend)Half(data, record);
                    var key = new Key { Bend = bend, Frame = Half(data, record + 2), Value = Float(data, record + 4) };
                    record += 8;
                    if (bend == Bend.Hermite)
                    {
                        key.In = Float(data, record);
                        key.Out = Float(data, record + 4);
                        record += 8;
                    }
                    else if (bend == Bend.Tangent)
                    {
                        key.Tangent = Float(data, record);
                        record += 4;
                    }
                    keys.Add(key);
                }
                return new Curve { Shape = Shape.Spline, Keys = keys };
            }
            record += 4;
            return new Curve { Shape = Shape.Zero };
        }

        /// <summary>
        /// The movement of every joint of a skeleton at a moment of the motion.
        /// </summary>
        /// <param name="skeleton">The skeleton the motion moves.</param>
        /// <param name="seconds">The time in seconds, counted from the start of the motion.</param>
        /// <returns>The values the motion gives the skeleton's joints.</returns>
        public RetailJoint.Pose Sample(RetailJoint skeleton, double seconds)
        {
            var pose = new RetailJoint.Pose(skeleton.Channels.Count);
            // The joints the motion does not reach keep the skeleton's own values.
            for (int index = 0; index < skeleton.Channels.Count; index++)
            {
                pose.Translation[index] = skeleton.RestValues.Translation[index];
                pose.Rotation[index] = skeleton.RestValues.Rotation[index];
                pose.Scale[index] = skeleton.RestValues.Scale[index];
                pose.Flag[index] = skeleton.RestValues.Flag[index];
            }
            // The sampling time is the motion's own clock, shifted by the curve set's offset.
            double time = seconds + Offset * FrameTime;
            for (int index = 0; index < Joints.Count && index < skeleton.Channels.Count; index++)
            {
                var joint = Joints[index];
                // A joint may take its place or its turn from another joint, which the motion reaches before it.
                if ((joint.Flags & LinkTranslation) != 0) pose.TranslationFrom[index] = joint.Translation;
                if ((joint.Flags & LinkRotation) != 0) pose.RotationFrom[index] = joint.Rotation;
                if ((joint.Flags & LinkPole) != 0) pose.PoleFrom[index] = joint.Pivot;
                for (int bit = 0; bit < 10; bit++)
                {
                    var curve = joint.Curves[bit];
                    // A component the motion does not carry keeps the joint's rest value.
                    if (curve == null) continue;
                    float value = curve.Value(time, Frames);
                    switch (bit)
                    {
                        case 0: pose.Translation[index].X = value; break;
                        case 1: pose.Translation[index].Y = value; break;
                        case 2: pose.Translation[index].Z = value; break;
                        case 3: pose.Rotation[index].Z = value; break;
                        case 4: pose.Rotation[index].Y = value; break;
                        case 5: pose.Rotation[index].X = value; break;
                        case 6: pose.Scale[index].X = value; break;
                        case 7: pose.Scale[index].Y = value; break;
                        case 8: pose.Scale[index].Z = value; break;
                        default: pose.Flag[index] = value; break;
                    }
                }
            }
            return pose;
        }
    }

        /// <summary>The movement of one camera cut: 8 FCV2 curves for position (x,y,z), look-at (x,y,z), roll (rad), and FOV (rad).</summary>
    public sealed class CameraMotion
    {
        public int StartFrame { get; }
        public int EndFrame { get; }
        private readonly Curve[] _curves = new Curve[8];

        public CameraMotion(byte[] data)
        {
            if (data.Length < 0x10 || Word(data, 0) != CameraMagic)
                throw new InvalidDataException("The camera motion is not a retail 'CAM' file.");
            StartFrame = Half(data, 0x08);
            EndFrame = Half(data, 0x0a);
            int record = 0x10;
            for (int i = 0; i < 8; i++)
                _curves[i] = CurveSet.ReadCurve(data, ref record);
        }

        public (System.Numerics.Vector3 Position, System.Numerics.Vector3 LookAt, float RollDegrees, float FovDegrees) Sample(float frame)
        {
            int span = Math.Max(1, EndFrame);
            double seconds = Math.Clamp(frame, StartFrame, EndFrame) * FrameTime;
            var pos = new System.Numerics.Vector3(
                _curves[0].Value(seconds, span),
                _curves[1].Value(seconds, span),
                _curves[2].Value(seconds, span));
            var look = new System.Numerics.Vector3(
                _curves[3].Value(seconds, span),
                _curves[4].Value(seconds, span),
                _curves[5].Value(seconds, span));
            float rollDeg = _curves[6].Value(seconds, span) * (180f / MathF.PI);
            float fovDeg = _curves[7].Value(seconds, span) * (180f / MathF.PI);
            if (!float.IsFinite(fovDeg) || fovDeg < 1f || fovDeg > 170f) fovDeg = 40f;
            return (pos, look, rollDeg, fovDeg);
        }
    }

    /// <summary>The movement of one joint of a motion.</summary>
    public sealed class Joint
    {
        /// <summary>The flags the joint's record carries.</summary>
        public int Flags { get; init; }

        /// <summary>Which of the ten components carry movement.</summary>
        public int Mask { get; init; }

        /// <summary>The joint the translation is copied from, when the joint's record says so.</summary>
        public int Translation { get; init; }

        /// <summary>The joint a chain's first link bends toward, when the joint's record says so.</summary>
        public int Pivot { get; init; }

        /// <summary>The joint the rotation is copied from, when the joint's record says so.</summary>
        public int Rotation { get; init; }

        /// <summary>The curve of each of the ten components; a null one means the component takes its rest value.</summary>
        public IReadOnlyList<Curve?> Curves { get; init; } = Array.Empty<Curve?>();
    }

    /// <summary>The curve of one component of one joint.</summary>
    public sealed class Curve
    {
        /// <summary>How the component's curve is written.</summary>
        public Shape Shape { get; init; }

        /// <summary>The value of a constant curve.</summary>
        public float Constant { get; init; }

        /// <summary>The keys of a spline curve, in the order the file holds them.</summary>
        public IReadOnlyList<Key> Keys { get; init; } = Array.Empty<Key>();

        /// <summary>
        /// The value of the curve at a moment of the motion's own time.
        /// </summary>
        /// <param name="time">The time in seconds.</param>
        /// <param name="frames">The number of frames the curve runs over, which sets the times of its keys.</param>
        public float Value(double time, int frames)
        {
            if (Shape == Shape.Constant) return Constant;
            if (Shape == Shape.Zero || Keys.Count == 0) return 0f;
            var keys = Keys;
            if (time <= Time(keys[0], frames)) return keys[0].Value;
            for (int index = 0; index + 1 < keys.Count; index++)
            {
                var from = keys[index];
                var to = keys[index + 1];
                double start = Time(from, frames), end = Time(to, frames);
                if (time > end) continue;
                // A step key holds its value until the next key.
                if (from.Bend == Bend.Step) return from.Value;
                double span = end - start;
                if (span <= 0) return to.Value;
                float t = (float)((time - start) / span);
                if (from.Bend == Bend.Linear) return from.Value + (to.Value - from.Value) * t;
                // The curve between two keys is a Hermite curve over them, with the tangents in value units a second.
                float value = to.Value, tangent = In(to);
                if (to.Bend == Bend.Step) { value = 0f; tangent = 0f; }
                float t2 = t * t, t3 = t2 * t;
                float h00 = 2 * t3 - 3 * t2 + 1, h10 = t3 - 2 * t2 + t, h01 = -2 * t3 + 3 * t2, h11 = t3 - t2;
                return h00 * from.Value + h10 * Out(from) * (float)span + h01 * value + h11 * tangent * (float)span;
            }
            return keys[^1].Value;
        }

        /// <summary>The time of a key, in seconds: its share of the curve's length, over the curve's frames.</summary>
        private static double Time(Key key, int frames) => key.Frame * frames / (double)EndOfCurve * FrameTime;

        /// <summary>The tangent the curve leaves a key with.</summary>
        private static float Out(Key key) => key.Bend switch
        {
            Bend.Hermite => key.Out,
            Bend.Tangent => key.Tangent,
            _ => 0f,
        };

        /// <summary>The tangent the curve arrives at a key with.</summary>
        private static float In(Key key) => key.Bend switch
        {
            Bend.Hermite => key.In,
            Bend.Tangent => key.Tangent,
            _ => 0f,
        };
    }

    /// <summary>One key of a spline curve.</summary>
    public sealed class Key
    {
        /// <summary>How the curve leaves the key.</summary>
        public Bend Bend { get; init; }

        /// <summary>The time of the key: its share of the curve's length, where 65535 is the end.</summary>
        public int Frame { get; init; }

        /// <summary>The value of the curve at the key.</summary>
        public float Value { get; init; }

        /// <summary>The tangent the curve arrives at the key with, in value units a second.</summary>
        public float In { get; set; }

        /// <summary>The tangent the curve leaves the key with, in value units a second.</summary>
        public float Out { get; set; }

        /// <summary>The tangent the curve leaves the key with, for the keys that carry only one.</summary>
        public float Tangent { get; set; }
    }

    private static int Half(byte[] data, int at) => data[at] | data[at + 1] << 8;

    private static uint Word(byte[] data, int at) => (uint)(data[at] | data[at + 1] << 8 | data[at + 2] << 16 | data[at + 3] << 24);

    private static float Float(byte[] data, int at) => BitConverter.ToSingle(data, at);
}
