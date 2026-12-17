// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.World;
using Wol.Games.Saga.Installation;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Pure retail character skeleton and motion pose solver in <see cref="System.Numerics"/> coordinates,
/// with zero rendering-backend dependencies.
/// </summary>
public sealed class RetailRigState
{
    private readonly RetailJoint _skeleton;
    private readonly int[] _joints;
    private readonly int[] _parents;
    private RetailJoint.JointTransform[] _global;
    private readonly RetailJoint.JointTransform[] _localPoses;
    private readonly RetailJoint.JointTransform[] _worldPoses;
    private readonly RetailJoint.JointBasis[] _turns;
    private readonly Vector3[] _pivots;
    private readonly RetailJoint.JointTransform?[] _put;
    private readonly int _head;
    private readonly int _face;
    private readonly int[] _eyes;
    private readonly int _holder = -1;
    private RetailMotion.CurveSet? _motion;
    private int _first, _last;
    private float _speed = 1f;
    private bool _loop;
    private bool _hold;
    private float _frame;
    private bool _played;

    /// <param name="held">
    /// Whether something else places the rig, as a unit places the weapon in its hand. The motion's own placing of the
    /// joint the bones hang from is taken out of the bones: the retail's holder writes its joint over the weapon's root
    /// (JC_setParent), so a weapon's motion moves its parts against the hand and never moves the whole of it.
    /// </param>
    public RetailRigState(RetailJoint skeleton, bool held = false)
    {
        _skeleton = skeleton;
        var links = new List<int>();
        for (int index = 0; index < skeleton.Channels.Count; index++)
            if (skeleton.Channels[index].Kind == RetailJoint.Kind.Link) links.Add(index);
        // After the links comes the joint the chains hang from, just under the skeleton's root: a rigid model's part
        // that no link holds (the body of Shion's case) follows it.
        if (links.Count > 0)
        {
            int top = links[0];
            while (skeleton.Channels[top].Parent is var above and > 0 && above < top) top = above;
            if (top != links[0] && skeleton.Channels[top].Kind != RetailJoint.Kind.Link)
            {
                links.Add(top);
                if (held) _holder = top;
            }
        }
        _joints = links.ToArray();
        _parents = new int[_joints.Length];
        // The links hang from one another alone: the joint after them is posed after them, so it is no link's parent.
        var bone = new Dictionary<int, int>();
        for (int index = 0; index < _joints.Length; index++)
            if (skeleton.Channels[_joints[index]].Kind == RetailJoint.Kind.Link) bone[_joints[index]] = index;
        for (int index = 0; index < _joints.Length; index++)
        {
            int parent = -1;
            int joint = _joints[index];
            int above = skeleton.Channels[joint].Parent;
            while (above >= 0 && above < joint)
            {
                if (bone.TryGetValue(above, out int found)) { parent = found; break; }
                int next = skeleton.Channels[above].Parent;
                if (next >= above) break;
                above = next;
            }
            _parents[index] = parent;
        }
        _global = new RetailJoint.JointTransform[skeleton.Channels.Count];
        Array.Copy(skeleton.Rest, _global, skeleton.Rest.Length);
        _localPoses = new RetailJoint.JointTransform[_joints.Length];
        _worldPoses = new RetailJoint.JointTransform[_joints.Length];
        _turns = new RetailJoint.JointBasis[_joints.Length];
        _pivots = new Vector3[_joints.Length];
        _put = new RetailJoint.JointTransform?[_joints.Length];
        for (int i = 0; i < _turns.Length; i++) _turns[i] = RetailJoint.JointBasis.Identity;

        _head = BoneOf(skeleton.Head);
        _face = BoneOf(skeleton.Face);
        var eyes = new List<int>();
        if (_face >= 0)
        {
            foreach (int joint in new[] { skeleton.EyeLeft, skeleton.EyeRight })
                if (joint >= 0) eyes.Add(BoneOf(joint));
        }
        _eyes = eyes.ToArray();
        Apply();
    }

    public string Skeleton => _skeleton.Name;
    /// <summary>The skeleton's body joints, the joints its motions move.</summary>
    public int Body => _skeleton.Body;
    public int Bones => _joints.Length;
    public int Head => _head;
    public int Face => _face;
    public IReadOnlyList<int> Eyes => _eyes;
    public int Joint(int bone) => _joints[bone];

    /// <summary>The frame the motion stands at, at 30 frames a second.</summary>
    public float Frame => _frame;

    /// <summary>
    /// Whether the motion has yet to play its frames through once: a script that waits on the motion (Chr.mtn with its
    /// last argument true) goes on when it has, a looping motion when it first comes round.
    /// </summary>
    public bool Playing => _motion != null && !_played;

    /// <summary>Where joint <paramref name="joint"/> of the skeleton stands in the model's space, as the motion poses it.</summary>
    public RetailJoint.JointTransform JointPose(int joint) => joint >= 0 && joint < _global.Length ? _global[joint] : RetailJoint.JointTransform.Identity;

    /// <summary>The joint accessory <paramref name="accessory"/> hangs on (JNT_getAccessories), or −1 when there is none.</summary>
    public int AccessoryJoint(int accessory) =>
        accessory >= 0 && accessory < _skeleton.Accessories.Count && _skeleton.Accessories[accessory] > 0 ? _skeleton.Accessories[accessory] : -1;
    public int Parent(int bone) => _parents[bone];
    public RetailJoint.JointTransform Rest(int bone) => _skeleton.Rest[_joints[bone]];
    public RetailJoint.JointTransform LocalRest(int bone) =>
        _parents[bone] >= 0 ? _skeleton.Rest[_joints[_parents[bone]]].Inverse() * _skeleton.Rest[_joints[bone]] : _skeleton.Rest[_joints[bone]];
    public RetailJoint.JointTransform LocalPose(int bone) => _localPoses[bone];
    public RetailJoint.JointTransform WorldPose(int bone) => _worldPoses[bone];

    /// <summary>Builds the portable rest-pose and inverse-bind table for <see cref="IPortableFieldPresentation.BindActorRig"/>.</summary>
    public PortableBoneRest[] BuildPortableRest()
    {
        var result = new PortableBoneRest[_joints.Length];
        for (int i = 0; i < _joints.Length; i++)
            result[i] = new PortableBoneRest("j" + _joints[i], _parents[i], LocalRest(i).ToColumnBasisMatrix4x4(), Rest(i).Inverse().ToColumnBasisMatrix4x4());
        return result;
    }

    /// <summary>Writes the current frame's portable local bone poses for <see cref="IPortableFieldPresentation.SetActorRigPose"/>.</summary>
    public void FillPortablePoses(Span<PortableBonePose> output)
    {
        int count = Math.Min(_joints.Length, output.Length);
        for (int i = 0; i < count; i++)
        {
            var local = _localPoses[i];
            output[i] = new PortableBonePose(local.Origin, local.Basis.ToQuaternion(), local.Basis.Scale);
        }
    }

    private int BoneOf(int joint)
    {
        if (joint < 0) return -1;
        for (int index = 0; index < _joints.Length; index++) if (_joints[index] == joint) return index;
        return -1;
    }

    public void Turn(int bone, RetailJoint.JointBasis turn, Vector3 pivot)
    {
        if (bone < 0 || bone >= _turns.Length) return;
        _turns[bone] = turn;
        _pivots[bone] = pivot;
        Apply();
    }

    public void Put(int bone, RetailJoint.JointTransform place)
    {
        if (bone < 0 || bone >= _put.Length) return;
        _put[bone] = place;
        Apply();
    }

    /// <param name="hold">Whether a held rig keeps the motion's last frame at its end, as a face does, rather than resting.</param>
    public void Play(RetailMotion.CurveSet motion, int start, int end, float speed, bool loop, bool hold = false)
    {
        _hold = hold;
        _motion = motion;
        _first = start < 0 ? motion.First : start;
        _last = end <= 0 ? motion.Last : end;
        if (_last < _first) _last = _first;
        _speed = speed;
        _loop = loop;
        // A motion played backwards runs from its last frame to its first.
        _frame = speed < 0f ? _last : _first;
        _played = false;
        Sample();
    }

    public void Stop()
    {
        _motion = null;
        if (_global.Length != _skeleton.Rest.Length) _global = new RetailJoint.JointTransform[_skeleton.Rest.Length];
        Array.Copy(_skeleton.Rest, _global, _skeleton.Rest.Length);
        Apply();
    }

    public void Advance()
    {
        if (_motion == null) return;
        _frame += _speed;
        if (_frame >= _last && _speed >= 0f || _frame <= _first && _speed < 0f) _played = true;
        if (_frame > _last)
        {
            // A held rig goes back to its holder's hand when its motion is done (Shion's case, closed at her side by
            // 882 s of the longplay); anything else holds the motion's last frame.
            if (!_loop && !_hold && _holder >= 0) { Stop(); return; }
            if (!_loop) { _frame = _last; Sample(); return; }
            float span = _last - _first + 1;
            _frame = _first + (_frame - _first) % span;
        }
        else if (_frame < _first && _speed < 0f)
        {
            // Played backwards, it holds its first frame, or comes round to its last.
            if (!_loop) { _frame = _first; Sample(); return; }
            float span = _last - _first + 1;
            _frame = _last - (_last - _frame) % span;
        }
        Sample();
    }

    private void Sample()
    {
        if (_motion == null) return;
        var pose = _motion.Sample(_skeleton, _frame / 30.0);
        _global = _skeleton.Compose(pose);
        if (_holder >= 0 && _holder < _global.Length)
        {
            var undo = (_global[_holder] * _skeleton.Rest[_holder].Inverse()).Inverse();
            for (int index = 0; index < _global.Length; index++) _global[index] = undo * _global[index];
        }
        Apply();
    }

    private void Apply()
    {
        for (int index = 0; index < _joints.Length; index++)
        {
            var transform = _global[_joints[index]];
            if (_parents[index] >= 0) transform = _global[_joints[_parents[index]]].Inverse() * transform;
            var parent = _parents[index] >= 0 ? _worldPoses[_parents[index]] : RetailJoint.JointTransform.Identity;
            var place = parent * transform;
            if (!_turns[index].IsEqualApprox(RetailJoint.JointBasis.Identity))
            {
                var around = new RetailJoint.JointTransform(RetailJoint.JointBasis.Identity, _pivots[index])
                           * new RetailJoint.JointTransform(_turns[index], Vector3.Zero)
                           * new RetailJoint.JointTransform(RetailJoint.JointBasis.Identity, -_pivots[index]);
                place = around * place;
                transform = parent.Inverse() * place;
            }
            if (_put[index] is { } own)
            {
                place = own;
                transform = parent.Inverse() * place;
            }
            _worldPoses[index] = place;
            _localPoses[index] = transform;
        }
    }
}
