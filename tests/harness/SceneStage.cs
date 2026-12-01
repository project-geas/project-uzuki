// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Engine.Display;
using Wol.Engine.World;
using NumVector3 = System.Numerics.Vector3;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Thin Godot <see cref="Node3D"/> host shell for Godot-free <see cref="SceneStageState"/>.
/// Owns only the Godot scene-tree nodes (<see cref="IFieldPresentation"/>, <see cref="CanvasLayer"/>,
/// and <see cref="GodotScreenOverlay"/>).
/// </summary>
public partial class SceneStage : Node3D
{
    public SceneStageState State { get; } = new();
    public PresentationFactory Presentations { get; set; } = null!;

    private IFieldPresentation? _field;
    private CanvasLayer? _effectsLayer;
    private GodotScreenOverlay? _defocusOverlay;

    public string Map => State.Map;
    public int ActiveCameraId => State.ActiveCameraId;
    public int RenderLevel => State.RenderLevel;
    public int LastSoundEffect => State.LastSoundEffect;
    public DefocusState? Defocus => State.Defocus;
    public IReadOnlyList<SceneStageState.Character> Characters => State.Characters;
    public IEnumerable<SceneStageState.Effect> Effects => State.Effects;

    public SceneStageState.StudioCamera? CameraOf(object? script) => State.CameraOf(script);
    public RetailRigState? RigOf(string actor) => State.RigOf(actor);
    public SceneStageState.Behaviour? BehaviourOf(object? script) => State.BehaviourOf(script);
    public int SignalOf(object? script) => State.SignalOf(script);
    public Gaze? GazeOfCharacter(object? script) => State.GazeOfCharacter(script);
    public SceneStageState.Effect? EffectOfScript(object? script) => State.EffectOfScript(script);
    public string ActorOf(object? script) => State.ActorOf(script);
    public void Facing(string actor, Vector3 angles) => State.Facing(actor, FromGodot(angles));
    public void Resize(string actor, Vector3 size) => State.Resize(actor, FromGodot(size));
    public void Show(string actor, bool visible) => State.Show(actor, visible);
    public void Bind(Dictionary<string, Action<SceneScript, NativeCall>?> natives) => State.Bind(natives);
    public void Advance(long tick) => State.Advance(tick);
    public override void _Process(double delta) => State.StepEffects();

    public void Show(RetailContent content, FieldPlace? place)
    {
        if (_field is { } previous && GodotObject.IsInstanceValid(previous.Node))
        {
            RemoveChild(previous.Node);
            previous.Node.QueueFree();
        }
        if (Presentations == null) throw new InvalidOperationException("The stage has no engine to present its scenes with.");
        _field = Presentations("Scene");
        var portable = new GodotPortableFieldPresentation(_field);
        AddChild(_field.Node);

        if (_effectsLayer != null && GodotObject.IsInstanceValid(_effectsLayer))
        {
            RemoveChild(_effectsLayer);
            _effectsLayer.QueueFree();
        }
        _effectsLayer = new CanvasLayer { Layer = 5, Name = "Effects" };
        AddChild(_effectsLayer);
        _effectsLayer.AddChild(new BackBufferCopy { CopyMode = BackBufferCopy.CopyModeEnum.Viewport });
        _defocusOverlay = new GodotScreenOverlay { Name = "Defocus" };
        _effectsLayer.AddChild(_defocusOverlay);

        State.Show(content.Catalog, place, portable, _defocusOverlay, content.LoadRasterImage);
    }

    private static NumVector3 FromGodot(Vector3 v) => new(v.X, v.Y, v.Z);
}
