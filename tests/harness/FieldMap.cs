// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga.Installation;
using NumVector3 = System.Numerics.Vector3;
using NumVector4 = System.Numerics.Vector4;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Thin Godot <see cref="Node3D"/> host shell for Godot-free <see cref="FieldMapState"/>.
/// Owns only the Godot scene-tree nodes (<see cref="IFieldPresentation"/>, <see cref="CanvasLayer"/>,
/// <see cref="GodotScreenOverlay"/>, <see cref="GodotAudioHost"/>, and Godot input forwarding).
/// </summary>
public partial class FieldMap : Node3D
{
    public FieldMapState Core { get; } = new();
    public IFieldPresentation Field { get; private set; } = null!;
    public PresentationFactory Presentations { get; set; } = null!;

    private CanvasLayer? _effectsLayer;
    private GodotScreenOverlay? _defocusOverlay;
    private GodotAudioHost? _audio;

    public IReadOnlyDictionary<int, FieldMapState.PointLight> PointLights => Core.PointLights;
    public FieldMapState.MoveParameters? PlayerMove => Core.PlayerMove;
    public RetailRigState? RigOf(string actor) => Core.RigOf(actor);
    public int RigCount => Core.RigCount;
    public DefocusState Defocus => Core.Defocus;
    public FieldMapState.FieldJump? Jump => Core.Jump;
    public BattleTrigger? PendingBattle => Core.PendingBattle;
    public void ClearPendingBattle() => Core.ClearPendingBattle();
    public int PendingShop => Core.PendingShop;
    public void ClearPendingShop() => Core.ClearPendingShop();
    public FieldPlace? Place => Core.Place;
    public SceneScript? Script => Core.Script;
    public IReadOnlyList<FieldMapState.Actor> Actors => Core.Actors;
    public int RenderLevel => Core.RenderLevel;
    public IReadOnlyList<int> Missing => Core.Missing;
    public IReadOnlyDictionary<int, FieldMapState.LightSet> Lights => Core.Lights;
    public IReadOnlyDictionary<int, RetailFog> Fogs => Core.Fogs;
    public IReadOnlyDictionary<int, FieldMapState.CameraPreset> Cameras => Core.Cameras;
    public int Camera => Core.Camera;
    public bool HasControl => Core.HasControl;
    public GameState State => Core.State;
    public string Unfinished => Core.Unfinished;
    public FieldWindow? Window => Core.Window;
    public FieldMenu? Menu => Core.Menu;
    public string Message => Core.Message;
    public string Speaker => Core.Speaker;
    public bool Waiting => Core.Waiting;
    public int Signal => Core.Signal;
    public void Press(int key) => Core.Press(key);
    public void Choose() => Core.Choose();
    public FieldMapState.Point? PlayerPosition => Core.PlayerPosition;
    public FieldMapState.Actor? Player => Core.Player;
    public FieldActor PlayerCharacter => Core.PlayerCharacter;
    public int LastSoundEffect => Core.LastSoundEffect;
    public FieldActor? DrillActor => Core.DrillActor;
    public bool DrillActive => Core.DrillActive;
    public bool MoveDrill(NumVector3 delta) => Core.MoveDrill(delta);
    public int DropDrill() => Core.DropDrill();
    public IReadOnlyList<FieldActor> BreakableActors => Core.BreakableActors;
    public IReadOnlyList<FieldActor> ScriptActors => Core.ScriptActors;
    public IReadOnlyList<FieldActor> ItemBoxes => Core.ItemBoxes;
    public FieldActor? AimTarget => Core.AimTarget;
    public string PlayerNode => Core.PlayerNode;
    public bool OverlayOpen { get => Core.OverlayOpen; set => Core.OverlayOpen = value; }
    public bool Shoot(NumVector3? from = null) => Core.Shoot(from);
    public const float TalkDistance = FieldMapState.TalkDistance, TouchDistance = FieldMapState.TouchDistance;
    public IReadOnlyList<FieldActor> TalkActors => Core.TalkActors;
    public IReadOnlyList<FieldActor> TouchActors => Core.TouchActors;
    public bool Talk(NumVector3? from = null) => Core.Talk(from);
    public void CheckTouch(NumVector3? from = null) => Core.CheckTouch(from);
    public void EnterGroup() => Core.EnterGroup();
    public int CameraAt(Vector3 position) => Core.CameraAt(FromGodot(position));
    public void CheckEncounters(Vector3? from = null) => Core.CheckEncounters(from is { } f ? FromGodot(f) : null);
    public void RunPlace(RetailContent content, int place, int entrance = 1) => Core.RunPlace(content.Catalog, place, entrance);

    public const int KeyCancel = FieldMapState.KeyCancel, KeyUp = FieldMapState.KeyUp, KeyDown = FieldMapState.KeyDown,
        KeyLeft = FieldMapState.KeyLeft, KeyRight = FieldMapState.KeyRight, KeyShoot = FieldMapState.KeyShoot;

    public void Show(RetailContent content, int place, int entrance = 1)
    {
        if (Field is { } previous && GodotObject.IsInstanceValid(previous.Node))
        {
            RemoveChild(previous.Node);
            previous.Node.QueueFree();
        }
        if (Presentations == null) throw new InvalidOperationException("The field has no engine to present its scenes with.");
        Field = Presentations("Field");
        var portable = new GodotPortableFieldPresentation(Field);
        AddChild(Field.Node);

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

        Core.Show(content.Catalog, place, entrance, portable, _defocusOverlay, content.LoadRasterImage, EnsureAudio);
    }

    public override void _Process(double delta) => Core.Process(delta, Visible);

    public override void _PhysicsProcess(double delta) => Core.PhysicsProcess(delta, Visible);

    public override void _UnhandledInput(InputEvent @event)
    {
        int key = KeyOf(@event);
        if (key != 0 && Core.HandleKey(key))
            GetViewport().SetInputAsHandled();
    }

    public override void _ExitTree() => Core.StopAudio();

    private IAudioHost EnsureAudio()
    {
        if (_audio != null && GodotObject.IsInstanceValid(_audio)) return _audio;
        _audio = new GodotAudioHost { Name = "FieldAudio" };
        AddChild(_audio);
        return _audio;
    }

    private static int KeyOf(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventKey { Pressed: true, Echo: false } key:
                return key.Keycode switch
                {
                    Key.Enter or Key.KpEnter or Key.Space or Key.X => FieldWindow.ConfirmKey,
                    Key.Escape or Key.Backspace => KeyCancel,
                    Key.C or Key.F => KeyShoot,
                    Key.Up => KeyUp,
                    Key.Down => KeyDown,
                    Key.Left => KeyLeft,
                    Key.Right => KeyRight,
                    _ => 0,
                };
            case InputEventJoypadButton { Pressed: true } button:
                return button.ButtonIndex switch
                {
                    JoyButton.A => FieldWindow.ConfirmKey,
                    JoyButton.B => KeyCancel,
                    JoyButton.X => KeyShoot,
                    JoyButton.DpadUp => KeyUp,
                    JoyButton.DpadDown => KeyDown,
                    JoyButton.DpadLeft => KeyLeft,
                    JoyButton.DpadRight => KeyRight,
                    _ => 0,
                };
            default:
                return 0;
        }
    }

    private static NumVector3 FromGodot(Vector3 v) => new(v.X, v.Y, v.Z);
}
