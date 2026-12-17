// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Installation;

namespace Wol.Games.Saga2.Runtime;

/// <summary>Specification for a realtime cutscene actor spawned onto <see cref="SceneStageState"/>.</summary>
public readonly record struct CutsceneActorSpec(
    string ActorId,
    string ModelPath,
    string? TexturePath,
    string? SkeletonPath,
    string? MotionPath,
    Vector3 Position,
    float YawRad = 0f,
    int ClipIndex = 0);

/// <summary>Camera keyframe registered by <c>cfe.stKyCm</c> on <see cref="SceneStageState"/>.</summary>
public readonly record struct CutsceneCameraKey(int Frame, Vector3 Eye, Vector3 Target, float FovDeg);

/// <summary>Actor transform keyframe registered by <c>cfe.stKyAt</c> on <see cref="SceneStageState"/>.</summary>
public readonly record struct CutsceneActorKey(string ActorId, int Frame, Vector3 Position, float YawRad);

/// <summary>Ambient light keyframe registered by <c>cfe.stKyLgt</c> on <see cref="SceneStageState"/>.</summary>
public readonly record struct CutsceneLightKey(int Frame, Rgba32 Ambient);

/// <summary>Timed subtitle cue registered by <c>cfe.setMes</c> on <see cref="SceneStageState"/>.</summary>
public readonly record struct CutsceneSubtitleCue(int StartFrame, int EndFrame, string Text);

/// <summary>
/// Godot-free realtime cutscene stage modeled on Saga's <c>SceneStageState</c>:
/// presents an Episode II map (<c>pxy\0</c> + <c>txy\0</c>) and skinned cutscene actors
/// (<c>pxy\0</c> + <c>XHR </c> + <c>motion/cfevent/*.xap</c>) through <see cref="IPortableFieldPresentation"/>,
/// interpolates <c>cfe.*</c> camera/actor/light keyframe timelines,
/// streams localized cutscene voices (<c>sound/adx/cfevent/**/*.adx</c>) through <see cref="IAudioHost"/>,
/// and drives <see cref="DefocusState"/> over <see cref="IScreenOverlay"/>.
/// </summary>
public sealed class SceneStageState
{
    private sealed class StageActorRig
    {
        public required string ActorId;
        public required RetailSkeleton Skeleton;
        public required RetailMotion Motion;
        public required PortableBonePose[] PoseBuffer;
        public int ClipIndex;
        public Vector3 Position;
        public float YawRad;
    }

    private readonly DefocusState _defocus = new();
    private readonly List<DefocusEffect> _defocusBuffer = new();
    private readonly List<StageActorRig> _actors = new();
    private readonly List<CutsceneCameraKey> _cameraKeys = new();
    private readonly List<CutsceneActorKey> _actorKeys = new();
    private readonly List<CutsceneLightKey> _lightKeys = new();
    private readonly List<CutsceneSubtitleCue> _subtitleCues = new();
    private readonly Dictionary<int, RetailMotion> _cutsceneMotions = new();
    private IPortableFieldPresentation? _field;
    private IScreenOverlay? _overlay;
    private IAudioHost? _audio;
    private RetailCatalog? _catalog;
    private float _animTime;
    private int _startFrame;
    private int _endFrame;
    private Vector3? _cameraEye;
    private Vector3? _cameraTarget;
    private float _cameraFov = 50f;

    public string Map { get; private set; } = "";
    public string ActiveVoicePath { get; private set; } = "";
    public string ActiveSubtitle { get; private set; } = "";
    public int SubtitleCueCount => _subtitleCues.Count;
    public int LoadedCutsceneMotions => _cutsceneMotions.Count;
    public int LoadedActors => _actors.Count;
    public float CurrentFrame => _startFrame + _animTime * 30f;
    public bool TimelineFinished => _endFrame > _startFrame && CurrentFrame >= _endFrame;
    public bool TimelineActive => _cameraKeys.Count > 0 || _actorKeys.Count > 0 || _lightKeys.Count > 0 || _subtitleCues.Count > 0 || (_endFrame > _startFrame && !TimelineFinished);
    public Vector3? CurrentCameraEye => _cameraEye;
    public Vector3? CurrentCameraTarget => _cameraTarget;
    public DefocusState Defocus => _defocus;

    public void AttachPresentation(IPortableFieldPresentation? presentation, RetailCatalog? catalog, IAudioHost? audio)
    {
        _field = presentation;
        _catalog = catalog;
        _audio = audio;
    }

    /// <summary>
    /// Displays a standalone 3D retail model (such as the 3D Skill Grid <c>yosikawa/skillmdl/skil.pxy</c>
    /// or 3D Camp Menu <c>yosikawa/model/back.pxy</c>) framed automatically by its geometry bounds.
    /// </summary>
    public bool ShowStandaloneModel(
        RetailCatalog catalog,
        string pxyPath,
        string txyPath,
        IPortableFieldPresentation? presentation,
        IPs2GraphicsLayout? graphicsLayout)
    {
        if (presentation == null) return false;
        byte[]? pxyBytes = catalog.ReadSet0(pxyPath);
        if (pxyBytes == null) return false;
        byte[]? txyBytes = catalog.ReadSet0(txyPath);

        _field = presentation;
        _catalog = catalog;
        _actors.Clear();
        ResetTimeline();

        var parsed = RetailModel.Parse(pxyBytes);
        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        string tag = System.IO.Path.GetFileNameWithoutExtension(pxyPath);
        var portableModel = parsed.ToPortableModel(tag, txyBytes, graphicsLayout, textures, includeSkinning: false);

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var s in portableModel.Surfaces)
        {
            foreach (var p in s.Positions)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }
        var center = min.X < max.X ? (min + max) * 0.5f : Vector3.Zero;
        float radius = min.X < max.X ? MathF.Max(1.0f, Vector3.Distance(min, max) * 0.5f) : 5.0f;

        var doc = new PortableFieldDocument
        {
            Models = new[] { portableModel },
            Objects = new[] { new PortableSceneObject(tag, 0, Vector3.Zero, Vector3.Zero, Vector3.One, true) },
        };
        presentation.LoadField(doc, textures);
        presentation.PrepareEnvironment();
        presentation.SetAmbientLight(new Rgba32(200, 215, 245, 255), true);
        presentation.PrepareDirectionalLight("Sun");
        presentation.SetDirectionalLight("Sun", new Rgba32(255, 250, 245, 255), Vector3.Normalize(new Vector3(0.35f, -0.75f, 0.55f)), true);
        presentation.CameraScriptMode = true;
        SetCamera(center + new Vector3(0f, radius * 0.55f, radius * 1.45f), center, 45f);
        return true;
    }

    public void ResetTimeline(int startFrame = 0, int endFrame = 0)
    {
        _cameraKeys.Clear();
        _actorKeys.Clear();
        _lightKeys.Clear();
        _subtitleCues.Clear();
        _cutsceneMotions.Clear();
        ActiveSubtitle = "";
        _startFrame = Math.Max(0, startFrame);
        _endFrame = Math.Max(0, endFrame);
        _animTime = 0f;
    }

    public void AddSubtitleCue(int startFrame, int endFrame, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _subtitleCues.Add(new CutsceneSubtitleCue(startFrame, endFrame, text.Replace("\\n", "\n")));
        if (endFrame > _endFrame) _endFrame = endFrame;
    }

    public bool LoadCutsceneMotion(int actorSlot, string xapPath)
    {
        if (_catalog == null || string.IsNullOrWhiteSpace(xapPath)) return false;
        byte[]? raw = _catalog.ReadAnySet(xapPath);
        if (raw == null) return false;
        var motion = RetailMotion.Parse(raw, decodeTracks: true);
        _cutsceneMotions[actorSlot] = motion;
        if (actorSlot >= 0 && actorSlot < _actors.Count)
        {
            _actors[actorSlot].Motion = motion;
            _actors[actorSlot].ClipIndex = 0;
        }
        return true;
    }

    public void SetFrameRange(int startFrame, int endFrame)
    {
        if (startFrame >= 0) _startFrame = startFrame;
        if (endFrame > 0) _endFrame = endFrame;
    }

    public void AddCameraKey(int frame, Vector3 eye, Vector3 target, float fovDeg = 50f)
    {
        _cameraKeys.Add(new CutsceneCameraKey(frame, eye, target, Math.Clamp(fovDeg, 15f, 110f)));
        _cameraKeys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
    }

    public void AddActorKey(string actorId, int frame, Vector3 position, float yawRad)
    {
        _actorKeys.Add(new CutsceneActorKey(actorId, frame, position, yawRad));
        _actorKeys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
    }

    public void AddLightKey(int frame, Rgba32 ambient)
    {
        _lightKeys.Add(new CutsceneLightKey(frame, ambient));
        _lightKeys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
    }

    public void Show(
        RetailCatalog catalog,
        FieldPlace? place,
        IPortableFieldPresentation? presentation,
        IScreenOverlay? overlay,
        IPs2GraphicsLayout? graphicsLayout,
        IReadOnlyList<CutsceneActorSpec>? actors = null,
        IAudioHost? audio = null,
        string? voiceEventId = null)
    {
        _catalog = catalog;
        _field = presentation;
        _overlay = overlay;
        _audio = audio;
        _actors.Clear();
        _animTime = 0f;
        ActiveVoicePath = "";
        Map = place?.Map ?? "";
        if (_field == null || string.IsNullOrWhiteSpace(Map)) return;

        byte[]? pxy = catalog.ReadSet0($"model/map/{Map}.pxy");
        if (pxy == null) return;
        byte[]? txy = catalog.ReadSet0($"model/map/{Map}.txy");

        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        var models = new List<PortableModel>
        {
            RetailModel.Parse(pxy).ToPortableModel(Map, txy, graphicsLayout, textures),
        };

        var actorModelIndices = new List<(CutsceneActorSpec Spec, int ModelIndex)>();
        if (actors != null)
        {
            foreach (var spec in actors)
            {
                if (catalog.ReadSet0(spec.ModelPath) is not { } actorPxy) continue;
                byte[]? actorTxy = !string.IsNullOrWhiteSpace(spec.TexturePath) ? catalog.ReadSet0(spec.TexturePath) : null;
                int idx = models.Count;
                bool hasRig = !string.IsNullOrWhiteSpace(spec.SkeletonPath);
                models.Add(RetailModel.Parse(actorPxy).ToPortableModel(spec.ActorId, actorTxy, graphicsLayout, textures, includeSkinning: hasRig));
                actorModelIndices.Add((spec, idx));
            }
        }

        var doc = new PortableFieldDocument
        {
            Models = models,
            Objects = new[] { new PortableSceneObject("stage", 0, Vector3.Zero, Vector3.Zero, Vector3.One, true) },
        };
        if (!_field.LoadField(doc, textures)) return;

        _field.PrepareEnvironment();
        _field.SetAmbientLight(new Rgba32(190, 200, 224, 255), true);
        _field.PrepareDirectionalLight("Sun");
        _field.SetDirectionalLight("Sun", new Rgba32(255, 250, 240, 255), Vector3.Normalize(new Vector3(0.4f, -0.8f, 0.45f)), true);
        _field.CameraScriptMode = true;
        _field.SetCameraPerspective(50f, 0.1f, 5000f);

        foreach (var (spec, modelIndex) in actorModelIndices)
        {
            _field.AddActor(spec.ActorId, modelIndex, spec.Position, null);
            _field.SetActorTransform(spec.ActorId, spec.Position, new Vector3(0f, spec.YawRad, 0f), Vector3.One);
            if (!string.IsNullOrWhiteSpace(spec.SkeletonPath) && catalog.ReadSet0(spec.SkeletonPath) is { } xhrBytes)
            {
                var skel = RetailSkeleton.Parse(xhrBytes);
                var rests = skel.ToPortableBoneRests(1.0f);
                _field.BindActorRig(spec.ActorId, rests);
                if (!string.IsNullOrWhiteSpace(spec.MotionPath) && catalog.ReadAnySet(spec.MotionPath) is { } xapBytes)
                {
                    var motion = RetailMotion.Parse(xapBytes, decodeTracks: true);
                    _actors.Add(new StageActorRig
                    {
                        ActorId = spec.ActorId,
                        Skeleton = skel,
                        Motion = motion,
                        PoseBuffer = new PortableBonePose[rests.Length],
                        ClipIndex = spec.ClipIndex,
                        Position = spec.Position,
                        YawRad = spec.YawRad,
                    });
                }
            }
        }
        if (actorModelIndices.Count > 0)
        {
            _field.FollowCamera(actorModelIndices[0].Spec.ActorId, 50f);
            _field.CameraScriptMode = true;
            _field.SetCameraPerspective(50f, 0.1f, 5000f);
        }

        if (!string.IsNullOrWhiteSpace(voiceEventId) && _audio != null)
            PlayVoice(voiceEventId, _audio);
    }

    public bool PlayVoice(string eventIdOrPath, IAudioHost? audio = null)
    {
        var targetAudio = audio ?? _audio;
        if (_catalog == null || targetAudio == null || string.IsNullOrWhiteSpace(eventIdOrPath)) return false;
        string? path = eventIdOrPath.EndsWith(".adx", StringComparison.OrdinalIgnoreCase)
            ? eventIdOrPath
            : _catalog.FindCutsceneVoice(eventIdOrPath);
        if (path == null) return false;
        if (!_catalog.PlayArchiveAdx(targetAudio, "voice", path, volumeDb: -2f)) return false;
        ActiveVoicePath = path;
        return true;
    }

    public void SetCamera(Vector3 eye, Vector3 target, float fovDeg = 50f)
    {
        _cameraEye = eye;
        _cameraTarget = target;
        _cameraFov = Math.Clamp(fovDeg, 15f, 110f);
        if (_field == null) return;
        _field.CameraScriptMode = true;
        _field.SetCameraPerspective(_cameraFov, 0.1f, 5000f);
        _field.SetCameraTransform(eye, target, Vector3.UnitY);
    }

    public void MoveActor(string actorId, Vector3 position, float yawRad)
    {
        _field?.SetActorTransform(actorId, position, new Vector3(0f, yawRad, 0f), Vector3.One);
        foreach (var rig in _actors)
            if (string.Equals(rig.ActorId, actorId, StringComparison.Ordinal))
            {
                rig.Position = position;
                rig.YawRad = yawRad;
                break;
            }
    }

    public void SetActorClip(string actorId, int clipIndex)
    {
        foreach (var rig in _actors)
            if (string.Equals(rig.ActorId, actorId, StringComparison.Ordinal))
            {
                rig.ClipIndex = Math.Clamp(clipIndex, 0, Math.Max(0, rig.Motion.Clips.Length - 1));
                break;
            }
    }

    public void Step(float dt)
    {
        _animTime += dt;
        EvaluateTimeline(CurrentFrame);
        if (_field != null)
        {
            foreach (var rig in _actors)
            {
                int clipIdx = Math.Clamp(rig.ClipIndex, 0, Math.Max(0, rig.Motion.Clips.Length - 1));
                if (rig.Motion.Clips.Length == 0) continue;
                var clip = rig.Motion.Clips[clipIdx];
                if (clip.Tracks.Length == 0) continue;
                int count = Math.Min(rig.PoseBuffer.Length, Math.Min(clip.Tracks.Length, rig.Skeleton.Joints.Count));
                for (int j = 0; j < count; j++)
                {
                    var joint = rig.Skeleton.Joints[j];
                    var track = clip.Tracks[j];
                    var (ap, ar, ascl) = clip.SampleJoint(j, _animTime);
                    var pos = new Vector3(
                        track.Channels[0] != null ? ap.X : joint.Translation.X,
                        track.Channels[1] != null ? ap.Y : joint.Translation.Y,
                        track.Channels[2] != null ? ap.Z : joint.Translation.Z);
                    float rx = track.Channels[3] != null ? ar.X : joint.Rotation.X;
                    float ry = track.Channels[4] != null ? ar.Y : joint.Rotation.Y;
                    float rz = track.Channels[5] != null ? ar.Z : joint.Rotation.Z;
                    var rMat = Matrix4x4.CreateRotationX(rx) * Matrix4x4.CreateRotationY(ry) * Matrix4x4.CreateRotationZ(rz);
                    var oMat = Matrix4x4.CreateRotationX(joint.JointOrient.X) * Matrix4x4.CreateRotationY(joint.JointOrient.Y) * Matrix4x4.CreateRotationZ(joint.JointOrient.Z);
                    rig.PoseBuffer[j] = new PortableBonePose(pos, Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rMat * oMat)), ascl);
                }
                _field.SetActorRigPose(rig.ActorId, rig.PoseBuffer);
            }
            if (_cameraEye.HasValue && _cameraTarget.HasValue)
                _field.SetCameraTransform(_cameraEye.Value, _cameraTarget.Value, Vector3.UnitY);
        }
        StepEffects();
    }

    private void EvaluateTimeline(float frame)
    {
        if (_cameraKeys.Count > 0)
        {
            var prev = _cameraKeys[0];
            var next = _cameraKeys[^1];
            for (int i = 0; i < _cameraKeys.Count; i++)
            {
                if (_cameraKeys[i].Frame <= frame) prev = _cameraKeys[i];
                if (_cameraKeys[i].Frame >= frame) { next = _cameraKeys[i]; break; }
            }
            float t = next.Frame > prev.Frame ? Math.Clamp((frame - prev.Frame) / (next.Frame - prev.Frame), 0f, 1f) : 0f;
            SetCamera(Vector3.Lerp(prev.Eye, next.Eye, t), Vector3.Lerp(prev.Target, next.Target, t), prev.FovDeg + (next.FovDeg - prev.FovDeg) * t);
        }

        if (_actorKeys.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in _actorKeys)
            {
                if (!seen.Add(k.ActorId)) continue;
                CutsceneActorKey prev = k, next = k;
                bool hasNext = false;
                foreach (var candidate in _actorKeys)
                {
                    if (!string.Equals(candidate.ActorId, k.ActorId, StringComparison.Ordinal)) continue;
                    if (candidate.Frame <= frame) prev = candidate;
                    if (!hasNext && candidate.Frame >= frame) { next = candidate; hasNext = true; }
                }
                if (!hasNext) next = prev;
                float t = next.Frame > prev.Frame ? Math.Clamp((frame - prev.Frame) / (next.Frame - prev.Frame), 0f, 1f) : 0f;
                MoveActor(k.ActorId, Vector3.Lerp(prev.Position, next.Position, t), prev.YawRad + (next.YawRad - prev.YawRad) * t);
            }
        }

        if (_lightKeys.Count > 0 && _field != null)
        {
            var active = _lightKeys[0];
            foreach (var l in _lightKeys)
                if (l.Frame <= frame) active = l;
            _field.SetAmbientLight(active.Ambient, true);
        }

        if (_subtitleCues.Count > 0)
        {
            string activeText = "";
            foreach (var cue in _subtitleCues)
                if (frame >= cue.StartFrame && frame <= cue.EndFrame) { activeText = cue.Text; break; }
            ActiveSubtitle = activeText;
        }
    }

    public void StepEffects()
    {
        if (_overlay == null) return;
        _defocusBuffer.Clear();
        _defocus.Advance(_defocusBuffer);
        if (_defocusBuffer.Count == 0)
        {
            _overlay.ClearDefocusQuads();
            return;
        }
        var quads = new List<OverlayQuad>(_defocusBuffer.Count);
        foreach (var fx in _defocusBuffer)
            quads.Add(new OverlayQuad(fx.AreaX, fx.AreaY, fx.AreaWidth, fx.AreaHeight, fx.Window, fx.Tint));
        _overlay.SetDefocusQuads(DefocusState.PictureWidth, DefocusState.PictureHeight, quads);
    }
}
