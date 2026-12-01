// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the retail's skeletons and motions: the skeleton of a character is read as the retail writes it, its rest
/// pose is the one the retail's own model was made for, and the motion pack of the field is read and sampled as the
/// retail plays it. Argument: <c>--disc=ISO</c>.
/// </summary>
public partial class MotionContracts : Node
{
    public override void _Ready()
    {
        string disc = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--disc=", StringComparison.Ordinal)) disc = argument["--disc=".Length..];
        try
        {
            if (disc.Length == 0) throw new InvalidOperationException("pass --disc=");
            using var image = RetailDisc.Open(disc);
            var archive = new RetailArchive(image, 0);
            var normals = RetailModel.Normals(new RetailExecutable(image.ReadFile("SLUS_204.69")));

            // The skeleton's own bytes: the header counts the joints and splits them into the four ranges the retail
            // keeps them in, and the attribute block names the skeleton.
            byte[] skeletonBytes = ArxArchive.Extract(archive.Read("char/pc/kosmos.jnt"));
            if (skeletonBytes.Length != 11_136) throw new InvalidOperationException($"The skeleton should hold 11136 bytes, not {skeletonBytes.Length}.");
            var skeleton = new RetailJoint(skeletonBytes);
            if (skeleton.Name != "KOSMOS") throw new InvalidOperationException($"The skeleton should be KOSMOS, not {skeleton.Name}.");
            if (skeleton.Version != 3) throw new InvalidOperationException($"The skeleton should be written in version 3, not {skeleton.Version}.");
            if (skeleton.Channels.Count != 170) throw new InvalidOperationException($"The skeleton should hold 170 joints, not {skeleton.Channels.Count}.");
            if (skeleton.Body != 74 || skeleton.Hair != 46 || skeleton.Third != 32 || skeleton.Fourth != 18)
                throw new InvalidOperationException($"The skeleton's ranges should be 74, 46, 32 and 18, not {skeleton.Body}, {skeleton.Hair}, {skeleton.Third} and {skeleton.Fourth}.");
            // The hair's tag says how many of the hair joints a motion pack drives.
            if (skeleton.HairDriven != 21) throw new InvalidOperationException($"The skeleton should drive 21 hair joints, not {skeleton.HairDriven}.");
            // The first joint is the ordinary one every other joint hangs from, and the thirteenth is the first link of
            // a chain, turned a quarter turn about x and about z.
            var first = skeleton.Channels[0];
            if (first.Kind != RetailJoint.Kind.Ordinary || first.Parent != 0)
                throw new InvalidOperationException($"The first joint should be an ordinary one under itself, not {first.Kind} under {first.Parent}.");
            var link = skeleton.Channels[13];
            if (link.Kind != RetailJoint.Kind.Link || link.Parent != 12)
                throw new InvalidOperationException($"The thirteenth joint should be a chain link under the twelfth, not {link.Kind} under {link.Parent}.");
            if (Math.Abs(link.Rotation.Z + MathF.PI / 2) > 0.001f || Math.Abs(link.Rotation.X + MathF.PI / 2) > 0.001f)
                throw new InvalidOperationException($"The thirteenth joint should be turned a quarter turn about x and z, not {link.Rotation}.");
            // Every joint's parent comes before it, so the skeleton can be built in one pass. The first joint hangs
            // from itself and is the root of the skeleton, and a marker hangs from nothing at all.
            foreach (var channel in skeleton.Channels)
                if (channel.Parent != 0xffff && (channel.Parent > channel.Index || channel.Parent == channel.Index && channel.Index != 0))
                    throw new InvalidOperationException($"The joint {channel.Index} hangs from {channel.Parent}, which comes after it.");

            // The model's own bind poses: one for each of the skin joints, the chains' links.
            byte[] modelBytes = ArxArchive.Extract(archive.Read("char/pc/kosmos.lex"));
            var model = RetailModel.Convert(modelBytes, normals, apart: true);
            if (model.Samples != 46) throw new InvalidOperationException($"The model should hold 46 skin joints, not {model.Samples}.");
            if (model.Bindings.Count != model.Samples) throw new InvalidOperationException("The model's bind poses do not match its skin joints.");

            // The rest pose of the skeleton is the one the retail's model was made for: the bind pose of a skin joint
            // is the inverse of the joint's own rest pose.
            var chains = new System.Collections.Generic.List<int>();
            foreach (var channel in skeleton.Channels)
                if (channel.Kind == RetailJoint.Kind.Link) chains.Add(channel.Index);
            if (chains.Count != model.Samples) throw new InvalidOperationException($"The skeleton should hold {model.Samples} chain links, not {chains.Count}.");
            float worst = 0f;
            for (int index = 0; index < chains.Count; index++)
            {
                var rest = skeleton.Rest[chains[index]].Inverse();
                var binding = model.Bindings[index];
                worst = Math.Max(worst, System.Numerics.Vector3.Distance(rest.Origin, binding.Origin));
                worst = Math.Max(worst, System.Numerics.Vector3.Distance(rest.Basis.X, binding.Basis.X));
                worst = Math.Max(worst, System.Numerics.Vector3.Distance(rest.Basis.Y, binding.Basis.Y));
                worst = Math.Max(worst, System.Numerics.Vector3.Distance(rest.Basis.Z, binding.Basis.Z));
            }
            // A few of the retail's chain links are held a fraction of a degree off the pose the model was made for,
            // because the retail's own chain solver straightens them; the rest match it exactly.
            if (worst > 0.001f) throw new InvalidOperationException($"The skeleton's rest pose does not match the model's bind poses, by {worst}.");

            // The motion pack of the field: thirty-two motions, each naming the skeleton it moves.
            byte[] packBytes = ArxArchive.Extract(archive.Read("motion/kosmos_cf.fpk"));
            var pack = new RetailMotion.Pack(packBytes);
            if (pack.Format != 3) throw new InvalidOperationException($"The motion pack should be written in format 3, not {pack.Format}.");
            if (pack.Count != 32) throw new InvalidOperationException($"The motion pack should hold 32 motions, not {pack.Count}.");
            if (pack.Slots.Count != 32) throw new InvalidOperationException($"The motion pack should hold 32 attribute slots, not {pack.Slots.Count}.");
            foreach (var motion in pack.Motions)
            {
                if (motion == null) throw new InvalidOperationException("The motion pack holds an empty motion.");
                if (motion.Name != "KOSMOS") throw new InvalidOperationException($"The motion should move KOSMOS, not {motion.Name}.");
                if (motion.Joints.Count == 0) throw new InvalidOperationException("A motion of the pack moves no joint.");
                if (motion.Joints.Count > skeleton.Channels.Count)
                    throw new InvalidOperationException($"A motion of the pack moves {motion.Joints.Count} joints, more than the {skeleton.Channels.Count} the skeleton has.");
            }

            // The sampler: a curve holds the value of its key at the key's own time, and a joint that the motion does
            // not reach keeps the value the skeleton holds.
            var curve = pack.Motions[0] ?? throw new InvalidOperationException("The pack's first motion is missing.");
            int sampled = 0;
            foreach (var joint in curve.Joints)
                for (int bit = 0; bit < 10; bit++)
                {
                    var component = joint.Curves[bit];
                    if (component == null || component.Shape != RetailMotion.Shape.Spline) continue;
                    foreach (var key in component.Keys)
                    {
                        double time = key.Frame * curve.Frames / 65535.0 * RetailMotion.FrameTime;
                        float value = component.Value(time, curve.Frames);
                        if (Math.Abs(value - key.Value) > 0.001f)
                            throw new InvalidOperationException($"A key of the motion holds {key.Value}, but the curve holds {value} there.");
                        sampled++;
                    }
                }
            if (sampled < 100) throw new InvalidOperationException($"The motion should hold many keys, not {sampled}.");

            // A pose: the joints the motion reaches take the motion's values, and the others keep the skeleton's.
            var pose = curve.Sample(skeleton, 0.0);
            if (pose.Translation.Length != skeleton.Channels.Count) throw new InvalidOperationException("The pose does not hold every joint of the skeleton.");
            for (int index = 0; index < curve.Joints.Count; index++)
            {
                var joint = curve.Joints[index];
                // A joint that takes its movement from another joint holds that joint's values, not its own.
                if ((joint.Flags & (RetailMotion.LinkTranslation | RetailMotion.LinkRotation)) != 0) continue;
                for (int bit = 0; bit < 3; bit++)
                {
                    var component = joint.Curves[bit];
                    if (component == null) continue;
                    float value = component.Value(curve.Offset * RetailMotion.FrameTime, curve.Frames);
                    float got = bit == 0 ? pose.Translation[index].X : bit == 1 ? pose.Translation[index].Y : pose.Translation[index].Z;
                    if (Math.Abs(value - got) > 0.001f)
                        throw new InvalidOperationException($"The pose holds {got} where the motion holds {value}.");
                }
            }
            // The joints the motion does not reach keep the values the skeleton holds.
            for (int index = curve.Joints.Count; index < skeleton.Channels.Count; index++)
                if (pose.Translation[index] != skeleton.RestValues.Translation[index])
                    throw new InvalidOperationException($"The joint {index} does not keep the skeleton's own translation.");

            // The pose of the joints is turned into the transform of every joint, down the skeleton.
            var posed = skeleton.Compose(pose);
            if (posed.Length != skeleton.Channels.Count) throw new InvalidOperationException("The posed skeleton does not hold every joint.");
            for (int index = 0; index < posed.Length; index++)
                if (!float.IsFinite(posed[index].Origin.X) || !float.IsFinite(posed[index].Origin.Y) || !float.IsFinite(posed[index].Origin.Z)) throw new InvalidOperationException($"The joint {index} has no place.");

            GD.Print("MOTION_CONTRACTS_OK: the character's skeleton is read as the retail writes it, with 170 joints in four ranges");
            GD.Print("MOTION_CONTRACTS_OK: the skeleton's rest pose is the pose the retail's own model was made for");
            GD.Print("MOTION_CONTRACTS_OK: the field's motion pack holds 32 motions, and the sampler reads their curves");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("MOTION_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
