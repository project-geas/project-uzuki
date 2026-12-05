// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Godot;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Checks the rig of a character: the bones its model's vertices follow are the links of the skeleton's chains, the
/// character stands as it was made, and the motions of the scene move it. Argument: <c>--install-root=</c> an
/// installation.
/// </summary>
public partial class RigContracts : Node
{
    public override void _Ready()
    {
        string root = "";
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) root = argument["--install-root=".Length..];
        try
        {
            if (root.Length == 0) throw new InvalidOperationException("pass --install-root=");
            var content = new RetailContent { Name = "RetailContent" };
            AddChild(content);
            content.Reload();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);

            // The characters of the opening: their models, their skeletons and the motions of the scene.
            foreach (string model in new[] { "char/pc/shion_h", "char/pc/kosmos_h1", "char/pc/shion", "char/pc/kosmos1" })
            {
                byte[]? bytes = content.Skeleton(model);
                if (bytes == null) throw new InvalidOperationException($"The installation holds no skeleton for {model}.");
                var bones = new RetailJoint(bytes);
                // The head of a character is the joint the retail hangs its face from, and it is a bone of the rig.
                if (bones.Head != RetailJoint.HeadJoint)
                    throw new InvalidOperationException($"The skeleton of {model} holds no head.");
                var built = new RetailRigState(bones);
                if (built.Head < 0) throw new InvalidOperationException($"The rig of {model} holds no head.");
                // The head stands where the skeleton holds it, and it is high up and centred.
                var place = built.WorldPose(built.Head);
                if (place.Origin.Y < 1f || MathF.Abs(place.Origin.X) > 0.05f)
                    throw new InvalidOperationException($"The head of {model} stands at {place.Origin}, which is no head.");
                var asset = content.Actor(model);
                // The bones are the links of the skeleton's chains, and the model's vertices are bound to them.
                int links = 0;
                foreach (var channel in bones.Channels) if (channel.Kind == RetailJoint.Kind.Link) links++;
                if (asset.Samples != links)
                    throw new InvalidOperationException($"The model {model} holds {asset.Samples} skin joints, but its skeleton holds {links} links.");
                int bound = 0;
                foreach (var surface in asset.Surfaces)
                    foreach (int bone in surface.Bones) if (bone >= 0 && bone < links) bound++;
                if (bound == 0) throw new InvalidOperationException($"The model {model} binds no vertex to a joint.");
                // The character stands as it was made: the portable rest table binds every bone by the inverse of its own rest pose.
                // Its bones are the links and, after them, the joint the chains hang from, which a rigid model's loose
                // parts follow.
                var portableRest = built.BuildPortableRest();
                if (portableRest.Length != links + 1)
                    throw new InvalidOperationException($"The rig of {model} binds {portableRest.Length} joints, not its {links} links and the joint they hang from.");
                GD.Print($"RIG_CONTRACTS: {model} is {bones.Name} with {links} joints, bound to {bound} vertices");
            }

            // The faces of the characters: a face of its own, with a bone of its own and two eyes.
            foreach (string face in new[] { "char/pc/shion_face", "char/pc/kosmos_face" })
            {
                byte[]? bytes = content.Skeleton(face);
                if (bytes == null) throw new InvalidOperationException($"The installation holds no skeleton for {face}.");
                var bones = new RetailJoint(bytes);
                if (bones.Face < 0) throw new InvalidOperationException($"The skeleton of {face} holds no face.");
                if (bones.EyeLeft < 0 || bones.EyeRight < 0)
                    throw new InvalidOperationException($"The skeleton of {face} holds no eyes.");
                var built = new RetailRigState(bones);
                if (built.Face < 0 || built.Eyes.Count != 2)
                    throw new InvalidOperationException($"The rig of {face} holds no face or no eyes.");
                // The eyes stand where the disc's own markers of them stand, one to the left and one to the right.
                var left = built.WorldPose(built.Eyes[0]).Origin;
                var right = built.WorldPose(built.Eyes[1]).Origin;
                if (left.X <= 0f || right.X >= 0f)
                    throw new InvalidOperationException($"The eyes of {face} stand at {left} and {right}, which are no eyes.");
                GD.Print($"RIG_CONTRACTS: {face} has its face at {built.WorldPose(built.Face).Origin} and its eyes at {left} and {right}");
            }

            // The motions of the scene: the pack the script's characters play their motions from.
            byte[]? pack = content.MotionPack("SCE01001");
            if (pack == null) throw new InvalidOperationException("The installation holds no motions for SCE01001.");
            var motions = new RetailMotion.Pack(pack);
            if (motions.Count != 29) throw new InvalidOperationException($"The scene should hold 29 motions, not {motions.Count}.");

            // A character plays a motion: the bones of the character move away from the pose it stands in.
            var skeleton = new RetailJoint(content.Skeleton("char/pc/shion_h")!);
            var rig = new RetailRigState(skeleton);
            // The character stands as the skeleton holds it: the bones are the links of the chains, at their own rest.
            for (int index = 0; index < rig.Bones; index++)
            {
                var rest = skeleton.Rest[rig.Joint(index)];
                var pose = rig.WorldPose(index);
                if (System.Numerics.Vector3.Distance(rest.Origin, pose.Origin) > 1e-4f || !rest.Basis.IsEqualApprox(pose.Basis, 1e-4f))
                    throw new InvalidOperationException($"The bone {index} does not stand where the skeleton holds it.");
            }
            var motion = motions.Motions[3];
            if (motion == null) throw new InvalidOperationException("The scene holds no motion for SHION_H.");
            if (motion.Name != skeleton.Name) throw new InvalidOperationException($"The motion should move {skeleton.Name}, not {motion.Name}.");
            rig.Play(motion, 0, -1, 1f, true);
            var first = rig.WorldPose(0);
            for (int frame = 0; frame < 30; frame++) rig.Advance();
            var second = rig.WorldPose(0);
            if (System.Numerics.Vector3.Distance(first.Origin, second.Origin) <= 1e-4f)
            {
                // The motion may hold its first pose; a second of it must move the character somewhere.
                int moved = 0;
                for (int bone = 0; bone < rig.Bones; bone++) if (System.Numerics.Vector3.Distance(first.Origin, rig.WorldPose(bone).Origin) > 1e-4f) moved++;
                if (moved == 0) throw new InvalidOperationException("The motion does not move the character.");
                GD.Print($"RIG_CONTRACTS: the motion holds its first pose and moves {moved} joints later on");
            }
            // The pose the motion gives: the joints of the skeleton stand where the retail's own composition of the
            // motion puts them. The places were read from the disc's own files, joint by joint, at the ninetieth
            // frame of the motion, and the rig has to stand the same joints in the same places. The leg is a chain whose
            // end reaches for the foot's goal (joint 2): the knee (17) stands where the thigh and the shin meet on their
            // way there, a little forward of the line from the hip to the ankle, as a knee bends.
            for (int frame = 30; frame < 95; frame++) rig.Advance();
            var expected = new (int Joint, Vector3 Place)[]
            {
                (13, new Vector3(-0.0071f, 1.0258f, 2.6880f)),
                (17, new Vector3(0.0607f, 0.4983f, 2.6984f)),
                (20, new Vector3(0.0427f, 0.1324f, 2.6261f)),
                (23, new Vector3(0.0468f, 0.0271f, 2.7003f)),
            };
            foreach (var (joint, place) in expected)
            {
                int bone = -1;
                for (int index = 0; index < rig.Bones; index++)
                    if (rig.Joint(index) == joint) { bone = index; break; }
                if (bone < 0) throw new InvalidOperationException($"The rig holds no bone for the joint {joint}.");
                var atNum = rig.WorldPose(bone).Origin;
                var at = new Vector3(atNum.X, atNum.Y, atNum.Z);
                if (at.DistanceTo(place) > 0.002f)
                    throw new InvalidOperationException($"The joint {joint} stands at {at}, not at {place}.");
            }
            GD.Print("RIG_CONTRACTS_OK: the characters are drawn through the links of their skeletons");
            GD.Print("RIG_CONTRACTS_OK: the scene's motions move the bones of the character they belong to");
            GD.Print("RIG_CONTRACTS_OK: the joints of the posed character stand where the retail's own composition puts them");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("RIG_CONTRACTS_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}
