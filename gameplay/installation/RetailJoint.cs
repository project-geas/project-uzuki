// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// A skeleton of the retail game: the joints of one character, their parents, their rest pose and the kinds of joint
/// they are. Every animated model of the disc has one, stored beside its model (<c>char\pc\kosmos.lex</c>) and its
/// texture (<c>char\pc\kosmos.xtx</c>) with the same base name.
/// </summary>
/// <remarks>
/// <para>
/// The file has a sixteen byte header, an attribute block and the joint array. The header counts the joints and splits
/// them into four ranges: the body the motion pack drives, the hair the simulation takes over, a third range of markers
/// and model matrices, and a fourth range of the joints accessories attach to. The attribute block holds the records
/// that describe the skeleton as a whole: its name, the joints the accessories attach to, the hair's tag and the
/// rotation limits of some joints. The joint array is the last thing in the file, one sixty-four byte record per joint.
/// </para>
/// <para>
/// A joint's kind says what it is: 1 an ordinary joint, 2 a link of a chain, 3 the root of a chain, 4 the end of a
/// chain, 5 a joint a whole model hangs on, and 6 a marker the game only names. The chains are the limbs and the hair;
/// the motion pack drives the body, and the links of a chain follow their root.
/// </para>
/// <para>
/// The rest pose of a joint is its parent's pose with its own translation and rotation put on top: the retail copies
/// the parent's matrix, sets the translation and then sets the rotation. The rotation is held as three angles about z,
/// y and x, and is applied as that order, so a joint turns about its own x axis first. A point is a row vector in the
/// retail's matrices and the translation sits in the last row; Godot's transforms hold a point as a column vector with
/// the translation in the last column, which is the same thing written the other way round, so a joint's transform is
/// its parent's transform times its own.
/// </para>
/// </remarks>
public sealed class RetailJoint
{
    /// <summary>The file's magic, 'JNT\0'.</summary>
    public const uint Magic = 0x00544E4A;

    /// <summary>The size of the header, in bytes.</summary>
    private const int HeaderSize = 0x10;

    /// <summary>The size of one joint record, in bytes.</summary>
    private const int ChannelSize = 0x40;

    /// <summary>The kinds of joint the disc uses.</summary>
    public enum Kind : byte
    {
        /// <summary>An ordinary joint.</summary>
        Ordinary = 1,
        /// <summary>A link of a chain.</summary>
        Link = 2,
        /// <summary>The root of a chain.</summary>
        Root = 3,
        /// <summary>The end of a chain.</summary>
        End = 4,
        /// <summary>A joint a whole model hangs on.</summary>
        Model = 5,
        /// <summary>A marker: a joint the game only names.</summary>
        Marker = 6,
    }

    /// <summary>The skeleton's name, as the retail names it ("KOSMOS").</summary>
    public string Name { get; private set; } = "";

    /// <summary>
    /// Whether a motion curve set targeting <paramref name="motionSkeleton"/> can drive a rig with
    /// <paramref name="rigSkeleton"/> (matching exact names as well as numeric and <c>_H</c> high-poly variants
    /// that share the same body joint hierarchy).
    /// </summary>
    public static bool SkeletonMatches(string motionSkeleton, string rigSkeleton)
    {
        if (string.Equals(motionSkeleton, rigSkeleton, StringComparison.Ordinal)) return true;
        return string.Equals(SkeletonBase(motionSkeleton), SkeletonBase(rigSkeleton), StringComparison.Ordinal);
    }

    private static string SkeletonBase(string name)
    {
        ReadOnlySpan<char> span = name;
        while (true)
        {
            if (span.EndsWith("_H", StringComparison.Ordinal) && span.Length > 2)
            {
                span = span[..^2];
                continue;
            }
            int sep = span.LastIndexOf('_');
            if (sep > 0 && sep + 1 < span.Length)
            {
                bool digits = true;
                for (int i = sep + 1; i < span.Length; i++)
                    if (!char.IsAsciiDigit(span[i])) { digits = false; break; }
                if (digits) { span = span[..sep]; continue; }
            }
            break;
        }
        return span.Length == name.Length ? name : span.ToString();
    }

    /// <summary>The version of the format the file is written in.</summary>
    public int Version { get; }

    /// <summary>The joints of the skeleton, in the order the file holds them.</summary>
    public IReadOnlyList<Channel> Channels { get; } = Array.Empty<Channel>();

    /// <summary>The number of joints of the body range, which the motion pack drives.</summary>
    public int Body { get; }

    /// <summary>The number of joints of the hair range.</summary>
    public int Hair { get; }

    /// <summary>The number of joints of the third range: the markers and the model joints.</summary>
    public int Third { get; }

    /// <summary>The number of joints of the fourth range: the joints accessories attach to.</summary>
    public int Fourth { get; }

    /// <summary>
    /// The hair's tag, as the retail writes it: its low half is the number of hair joints the motion pack drives, so a
    /// pack drives the body joints and the first of the hair joints. Zero when the skeleton has no tag.
    /// </summary>
    public int HairTag { get; private set; }

    /// <summary>The number of hair joints the motion pack drives.</summary>
    public int HairDriven => HairTag & 0xffff;

    /// <summary>The number of joints a motion pack drives: the body joints and the hair joints it takes over.</summary>
    public int Driven => Body + HairDriven;

    /// <summary>The joints the accessories attach to, by accessory id; zero when the id attaches to none.</summary>
    public IReadOnlyList<int> Accessories { get; private set; } = Array.Empty<int>();

    /// <summary>
    /// The joint the face of a character hangs from. The retail's own act code parents the face to the joint numbered
    /// 0x30 of a skeleton, and every skeleton of the disc holds its head there.
    /// </summary>
    public const int HeadJoint = 0x30;

    /// <summary>The joint the face of the character hangs from; -1 when the skeleton holds no head.</summary>
    public int Head { get; private set; } = -1;

    /// <summary>
    /// The joint a face's own features hang from: the bone of the face, from which the eyes, the brows and the mouth
    /// hang. A skeleton of a body has no such joint.
    /// </summary>
    public int Face { get; private set; } = -1;

    /// <summary>The joint the left eye of a face hangs from; -1 when the skeleton holds no eyes.</summary>
    public int EyeLeft { get; private set; } = -1;

    /// <summary>The joint the right eye of a face hangs from; -1 when the skeleton holds no eyes.</summary>
    public int EyeRight { get; private set; } = -1;

    /// <summary>Column-vector 3×3 basis in portable <see cref="Vector3"/> coordinates.</summary>
    public readonly record struct JointBasis(Vector3 X, Vector3 Y, Vector3 Z)
    {
        public static readonly JointBasis Identity = new(Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);

        public Vector3 Transform(Vector3 v) => X * v.X + Y * v.Y + Z * v.Z;

        public bool IsEqualApprox(JointBasis other, float eps = 1e-5f) =>
            Vector3.DistanceSquared(X, other.X) <= eps * eps
            && Vector3.DistanceSquared(Y, other.Y) <= eps * eps
            && Vector3.DistanceSquared(Z, other.Z) <= eps * eps;

        public Vector3 Scale => new(X.Length(), Y.Length(), Z.Length());

        public JointBasis Inverse()
        {
            var m = new Matrix4x4(
                X.X, Y.X, Z.X, 0f,
                X.Y, Y.Y, Z.Y, 0f,
                X.Z, Y.Z, Z.Z, 0f,
                0f, 0f, 0f, 1f);
            if (!Matrix4x4.Invert(m, out var inv)) return Identity;
            return new JointBasis(
                new Vector3(inv.M11, inv.M21, inv.M31),
                new Vector3(inv.M12, inv.M22, inv.M32),
                new Vector3(inv.M13, inv.M23, inv.M33));
        }

        public Quaternion ToQuaternion()
        {
            var sx = X.Length(); var sy = Y.Length(); var sz = Z.Length();
            var nx = sx > 1e-6f ? X / sx : Vector3.UnitX;
            var ny = sy > 1e-6f ? Y / sy : Vector3.UnitY;
            var nz = sz > 1e-6f ? Z / sz : Vector3.UnitZ;
            // System.Numerics.Quaternion.CreateFromRotationMatrix expects row-major basis rows
            var m = new Matrix4x4(
                nx.X, nx.Y, nx.Z, 0f,
                ny.X, ny.Y, ny.Z, 0f,
                nz.X, nz.Y, nz.Z, 0f,
                0f, 0f, 0f, 1f);
            return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
        }

        public static JointBasis operator *(JointBasis a, JointBasis b) =>
            new(a.Transform(b.X), a.Transform(b.Y), a.Transform(b.Z));

        public static JointBasis RotationY(float radians)
        {
            float c = MathF.Cos(radians), s = MathF.Sin(radians);
            return new(new Vector3(c, 0f, -s), Vector3.UnitY, new Vector3(s, 0f, c));
        }

        public static JointBasis RotationX(float radians)
        {
            float c = MathF.Cos(radians), s = MathF.Sin(radians);
            return new(Vector3.UnitX, new Vector3(0f, c, s), new Vector3(0f, -s, c));
        }
    }

    /// <summary>Rigid/scaled 3D transform (column-vector basis + origin) in portable <see cref="Vector3"/> coordinates.</summary>
    public readonly record struct JointTransform(JointBasis Basis, Vector3 Origin)
    {
        public static readonly JointTransform Identity = new(JointBasis.Identity, Vector3.Zero);

        public JointTransform Inverse()
        {
            var invBasis = Basis.Inverse();
            return new JointTransform(invBasis, -invBasis.Transform(Origin));
        }

        public Matrix4x4 ToColumnBasisMatrix4x4() => new(
            Basis.X.X, Basis.X.Y, Basis.X.Z, 0f,
            Basis.Y.X, Basis.Y.Y, Basis.Y.Z, 0f,
            Basis.Z.X, Basis.Z.Y, Basis.Z.Z, 0f,
            Origin.X, Origin.Y, Origin.Z, 1f);

        public static JointTransform operator *(JointTransform a, JointTransform b) =>
            new(a.Basis * b.Basis, a.Origin + a.Basis.Transform(b.Origin));
    }

    /// <summary>The rest pose of every joint: the transform it holds when the character stands still.</summary>
    public JointTransform[] Rest { get; } = Array.Empty<JointTransform>();

    /// <summary>The rest values of every joint: the translation and the rotation the skeleton holds.</summary>
    public Pose RestValues { get; } = new(0);

    /// <summary>
    /// Reads a skeleton of the disc.
    /// </summary>
    /// <param name="data">The skeleton file.</param>
    public RetailJoint(byte[] data)
    {
        if (data.Length < HeaderSize || Word(data, 0) != Magic) throw new InvalidDataException("The skeleton is not a retail 'JNT' file.");
        Version = Half(data, 0x04);
        int count = Half(data, 0x06);
        Body = Half(data, 0x08);
        Hair = Half(data, 0x0a);
        Third = Half(data, 0x0c);
        Fourth = Half(data, 0x0e);
        int attributes = (int)Word(data, 0x10);
        int end = HeaderSize + attributes;
        if (end < HeaderSize || end > data.Length) throw new InvalidDataException("The skeleton's attribute block lies outside the file.");
        int at = HeaderSize + 4;
        while (at < end)
        {
            int size = Half(data, at), type = Half(data, at + 2);
            // The block ends with a record of no size at all.
            if (type == 0) break;
            if (size < 4 || at + size > end) throw new InvalidDataException("The skeleton's attribute records are malformed.");
            Record(data, type, at + 4, size - 4);
            at += size;
        }
        if (end + count * ChannelSize > data.Length) throw new InvalidDataException("The skeleton's joints lie outside the file.");
        var channels = new List<Channel>(count);
        for (int index = 0; index < count; index++)
        {
            int record = end + index * ChannelSize;
            var kind = (Kind)Half(data, record);
            channels.Add(new Channel
            {
                Index = index,
                Kind = kind,
                Flags = Half(data, record + 0x02),
                Limits = (int)Word(data, record + 0x04),
                Parent = Half(data, record + 0x0e),
                Translation = new Vector3(Float(data, record + 0x10), Float(data, record + 0x14), Float(data, record + 0x18)),
                // The rest rotation is held as the angles about z, y and x.
                Rotation = new Vector3(Float(data, record + 0x28), Float(data, record + 0x24), Float(data, record + 0x20)),
                // The chain's direction, which says which way the chain bends. Only a link of a chain carries one.
                Direction = Float(data, record + 0x38),
                // A marker is named twice: by the group of parts it belongs to and by the part it holds.
                Group = kind == Kind.Marker ? Text(data, record + 0x30, 8) : "",
                Accessory = kind == Kind.Marker ? Text(data, record + 0x38, 8) : "",
            });
        }
        Channels = channels;
        var values = new Pose(count);
        for (int index = 0; index < count; index++)
        {
            values.Translation[index] = channels[index].Translation;
            values.Rotation[index] = channels[index].Rotation;
            values.Scale[index] = Vector3.One;
        }
        RestValues = values;
        Rest = Compose(values);
        Find();
    }

    /// <summary>
    /// Finds the joints the look of a character turns: the head the face hangs from, and, in a skeleton of a face, the
    /// bone of the face and the two eyes that hang from it.
    /// </summary>
    private void Find()
    {
        // The head: the joint the retail's own act code hangs the face from.
        if (Channels.Count > HeadJoint && Channels[HeadJoint].Kind == Kind.Link) Head = HeadJoint;
        // The bone of a face: the link of the chain that hangs off the root of the skeleton. A skeleton of a body has
        // no chain that hangs off its root, and so has no face.
        int root = -1;
        for (int index = 0; index < Channels.Count; index++)
            if (Channels[index].Kind == Kind.Root && Channels[index].Parent == 0) { root = index; break; }
        if (root < 0) return;
        for (int index = 0; index < Channels.Count; index++)
            if (Channels[index].Kind == Kind.Link && Channels[index].Parent == root) { Face = index; break; }
        if (Face < 0) return;
        // The eyes: the first two chains that hang off the bone of the face. The first of them holds the left eye, the
        // second the right one: the disc's face markers name the eyes the same way.
        int found = 0;
        for (int index = 0; index < Channels.Count && found < 2; index++)
        {
            if (Channels[index].Kind != Kind.Root || Channels[index].Parent != Face) continue;
            int chain = index;
            for (int link = 0; link < Channels.Count; link++)
                if (Channels[link].Kind == Kind.Link && Channels[link].Parent == chain)
                {
                    if (found == 0) EyeLeft = link; else EyeRight = link;
                    found++;
                    break;
                }
        }
    }

    /// <summary>Reads one attribute record of the skeleton.</summary>
    /// <param name="data">The skeleton file.</param>
    /// <param name="type">The record's type.</param>
    /// <param name="at">Where the record's payload starts.</param>
    /// <param name="size">The size of the record's payload.</param>
    private void Record(byte[] data, int type, int at, int size)
    {
        switch (type)
        {
            case 1:
            {
                // The skeleton's name: eight bytes, zero padded.
                int length = Math.Min(8, size);
                var text = new char[length];
                for (int index = 0; index < length; index++)
                {
                    byte value = data[at + index];
                    if (value == 0) break;
                    text[index] = (char)value;
                }
                Name = new string(text).TrimEnd('\0');
                break;
            }
            case 4:
            {
                // The accessory joints: thirty-two bytes the game does not use, then one joint id per accessory.
                var joints = new List<int>();
                for (int at2 = at + 32; at2 + 4 <= at + size; at2 += 4) joints.Add((int)Word(data, at2));
                Accessories = joints;
                break;
            }
            case 5:
            {
                // The hair's tag: the count of the hair joints a motion pack drives.
                if (size >= 8) HairTag = (int)Word(data, at + 4);
                break;
            }
        }
    }

    /// <summary>
    /// The transform of every joint, with the joints in the pose the motion gives them.
    /// </summary>
    /// <param name="pose">The values of the joints, one set per joint.</param>
    /// <returns>The transform of every joint, in the order of the skeleton's joints.</returns>
    public JointTransform[] Compose(Pose pose)
    {
        var joints = new JointTransform[Channels.Count];
        for (int index = 0; index < Channels.Count; index++)
        {
            var channel = Channels[index];
            var basis = Rotation(pose.Rotation[index]);
            var scale = pose.Scale[index];
            // The scale stretches the joint's own axes, so it scales the columns of the rotation.
            var local = new JointTransform(new JointBasis(basis.X * scale.X, basis.Y * scale.Y, basis.Z * scale.Z), pose.Translation[index]);
            // A joint's parent always comes before it, so one pass down the joints is enough.
            int parent = channel.Parent;
            int from = pose.TranslationFrom[index];
            // The end of a chain that takes its place from another joint is a goal the chain reaches for: its links
            // are turned to reach it, and the end then hangs from the last of them, where the reach puts it.
            bool reached = channel.Kind == Kind.End && from >= 0 && from < index && Reach(joints, pose, index, joints[from].Origin);
            var place = parent < index && parent >= 0 ? joints[parent] * local : local;
            // A joint may take its place or its turn from another joint, which the motion reaches before it.
            if (!reached && from >= 0 && from < index) place = place with { Origin = joints[from].Origin };
            int turn = pose.RotationFrom[index];
            if (turn >= 0 && turn < index) place = place with { Basis = joints[turn].Basis };
            joints[index] = place;
        }
        return joints;
    }

    /// <summary>
    /// Turns the links of the chain that ends at <paramref name="end"/> for the end to reach <paramref name="goal"/>, as
    /// the retail's chains reach (JNT_constructMatrix). A chain is a root, its links one after another, and the end;
    /// each link lies along its parent's x axis, as long as its own x offset. The first link points from the root
    /// at the goal, rolled about that line by its own x angle, or toward its pole when the motion names one; a
    /// single link stops there. With two, the first then turns about its z axis by the angle the two lengths and
    /// the distance to the goal make, against the way a link's own z angle turns, so the knee stands on the side its
    /// motion bends it to; the second points from the knee at the goal. Longer chains are left as the motion turns
    /// them.
    /// </summary>
    /// <returns>Whether the chain was turned.</returns>
    private bool Reach(JointTransform[] joints, Pose pose, int end, Vector3 goal)
    {
        int root = end - 1;
        while (root >= 0 && Channels[root].Kind == Kind.Link && Channels[root].Parent == root - 1) root--;
        int links = end - 1 - root;
        if (root < 0 || links is < 1 or > 2 || Channels[root].Kind != Kind.Root || Channels[end].Parent != end - 1) return false;
        var start = joints[root];
        var toward = start.Inverse() * new JointTransform(JointBasis.Identity, goal);
        float distance = toward.Origin.Length();
        if (!(distance > 1e-6f)) return false;
        int first = root + 1;
        var aim = Aim(toward.Origin);
        float roll = pose.Rotation[first].X;
        if (pose.PoleFrom[first] is int pole && pole >= 0 && pole < end)
        {
            var bent = (start * new JointTransform(aim, Vector3.Zero)).Inverse() * new JointTransform(JointBasis.Identity, joints[pole].Origin);
            roll = MathF.Atan2(bent.Origin.Z, bent.Origin.Y);
        }
        var scale = pose.Scale[first];
        var turned = aim * Rotation(new Vector3(roll, 0f, 0f)) * new JointBasis(Vector3.UnitX * scale.X, Vector3.UnitY * scale.Y, Vector3.UnitZ * scale.Z);
        if (links == 1)
        {
            joints[first] = start * new JointTransform(turned, Vector3.Zero);
            return true;
        }
        int second = root + 2;
        var reach = pose.Translation[second];
        float upper = MathF.Abs(reach.X), lower = pose.Translation[end].X;
        float cosine = Math.Clamp((distance * distance + upper * upper - lower * lower) / (2f * upper * distance), -1f, 1f);
        if (!float.IsFinite(cosine)) return false;
        float sine = MathF.Sqrt(1f - cosine * cosine);
        joints[first] = start * new JointTransform(turned * Rotation(new Vector3(0f, 0f, -MathF.Atan2(sine, cosine))), Vector3.Zero);
        var knee = joints[first] * new JointTransform(JointBasis.Identity, reach with { X = upper });
        joints[second] = knee * new JointTransform(Aim((knee.Inverse() * new JointTransform(JointBasis.Identity, goal)).Origin), Vector3.Zero);
        return true;
    }

    /// <summary>
    /// The turn that points the x axis along <paramref name="direction"/> without rolling it (alignXAxis): a turn about
    /// y, then about z, so the z axis stays level.
    /// </summary>
    private static JointBasis Aim(Vector3 direction) =>
        Rotation(new Vector3(0f, MathF.Atan2(-direction.Z, direction.X), 0f))
        * Rotation(new Vector3(0f, 0f, MathF.Atan2(direction.Y, MathF.Sqrt(direction.X * direction.X + direction.Z * direction.Z))));

    /// <summary>
    /// The basis of a joint's rest rotation: the angles about x, y and z, turned about the x axis first.
    /// </summary>
    /// <param name="rotation">The angles about x, y and z.</param>
    public static JointBasis Rotation(Vector3 rotation)
    {
        float cx = MathF.Cos(rotation.X), sx = MathF.Sin(rotation.X);
        float cy = MathF.Cos(rotation.Y), sy = MathF.Sin(rotation.Y);
        float cz = MathF.Cos(rotation.Z), sz = MathF.Sin(rotation.Z);
        var x = new JointBasis(new Vector3(1, 0, 0), new Vector3(0, cx, sx), new Vector3(0, -sx, cx));
        var y = new JointBasis(new Vector3(cy, 0, -sy), new Vector3(0, 1, 0), new Vector3(sy, 0, cy));
        var z = new JointBasis(new Vector3(cz, sz, 0), new Vector3(-sz, cz, 0), new Vector3(0, 0, 1));
        return z * y * x;
    }

    /// <summary>One joint of a skeleton.</summary>
    public sealed class Channel
    {
        /// <summary>The joint's number, which is its index in the skeleton's joint array.</summary>
        public int Index { get; init; }

        /// <summary>What kind of joint it is.</summary>
        public Kind Kind { get; init; }

        /// <summary>The flags the joint carries; the retail reads them only for the end of a chain.</summary>
        public int Flags { get; init; }

        /// <summary>The offset of the joint's rotation limits in the attribute block; zero when it has none.</summary>
        public int Limits { get; init; }

        /// <summary>The joint's parent, which is always a smaller number than the joint's own.</summary>
        public int Parent { get; init; }

        /// <summary>The joint's rest translation, relative to its parent.</summary>
        public Vector3 Translation { get; init; }

        /// <summary>The joint's rest rotation, as the angles about x, y and z.</summary>
        public Vector3 Rotation { get; init; }

        /// <summary>The direction the chain this joint belongs to bends in.</summary>
        public float Direction { get; init; }

        /// <summary>
        /// The group of parts the joint names, as the disc writes it ("BODY", "FACE"). Only a marker is named.
        /// </summary>
        public string Group { get; init; } = "";

        /// <summary>
        /// The part the joint holds, as the disc writes it ("EYE_L", "HAIRB"). Only a marker is named.
        /// </summary>
        public string Accessory { get; init; } = "";
    }

    /// <summary>
    /// The values of every joint of a skeleton at one moment: the translation, the rotation, the scale and the flag of
    /// each joint.
    /// </summary>
    public sealed class Pose
    {
        /// <summary>The translation of each joint, relative to its parent.</summary>
        public Vector3[] Translation { get; }

        /// <summary>The rotation of each joint, as the angles about x, y and z.</summary>
        public Vector3[] Rotation { get; }

        /// <summary>The scale of each joint.</summary>
        public Vector3[] Scale { get; }

        /// <summary>The flag of each joint.</summary>
        public float[] Flag { get; }

        /// <summary>
        /// The joint each joint takes its place from, or -1 when it stands on its own. A joint that takes its place from
        /// another stands where that joint stands, wherever the motion has moved it to.
        /// </summary>
        public int[] TranslationFrom { get; }

        /// <summary>
        /// The joint each joint takes its turn from, or -1 when it turns on its own. A joint that takes its turn from
        /// another turns as that joint turns.
        /// </summary>
        public int[] RotationFrom { get; }

        /// <summary>
        /// The joint each chain's first link bends toward, or -1 when it bends by its own roll.
        /// </summary>
        public int[] PoleFrom { get; }

        /// <summary>
        /// Makes a pose of the given number of joints.
        /// </summary>
        /// <param name="joints">The number of joints the pose holds.</param>
        public Pose(int joints)
        {
            Translation = new Vector3[joints];
            Rotation = new Vector3[joints];
            Scale = new Vector3[joints];
            Flag = new float[joints];
            TranslationFrom = new int[joints];
            RotationFrom = new int[joints];
            PoleFrom = new int[joints];
            for (int index = 0; index < joints; index++)
            {
                Scale[index] = Vector3.One;
                TranslationFrom[index] = -1;
                RotationFrom[index] = -1;
                PoleFrom[index] = -1;
            }
        }
    }

    private static int Half(byte[] data, int at) => data[at] | data[at + 1] << 8;

    /// <summary>Reads a name of the disc: eight bytes, zero padded.</summary>
    /// <param name="data">The skeleton file.</param>
    /// <param name="at">Where the name starts.</param>
    /// <param name="length">The number of bytes the name holds.</param>
    private static string Text(byte[] data, int at, int length)
    {
        var text = new char[length];
        int used = 0;
        for (int index = 0; index < length; index++)
        {
            byte value = data[at + index];
            if (value == 0) break;
            text[used++] = (char)value;
        }
        return new string(text, 0, used);
    }

    private static uint Word(byte[] data, int at) => (uint)(data[at] | data[at + 1] << 8 | data[at + 2] << 16 | data[at + 3] << 24);

    private static float Float(byte[] data, int at) => BitConverter.ToSingle(data, at);
}
