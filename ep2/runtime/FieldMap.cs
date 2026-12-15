// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Install;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Installation;
using NumVector2 = System.Numerics.Vector2;
using NumVector3 = System.Numerics.Vector3;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Thin Godot <see cref="Node3D"/> host shell for Godot-free <see cref="FieldMapState"/>,
/// modeled on Saga's <c>FieldMap</c>. Owns only the Godot scene-tree nodes (<see cref="IFieldPresentation"/>,
/// <see cref="CanvasLayer"/>, <see cref="GodotScreenOverlay"/>, and <see cref="GodotAudioHost"/>).
/// </summary>
public partial class FieldMap : Node3D
{
    public FieldMapState Core { get; } = new();
    public IFieldPresentation? Field { get; private set; }
    public PresentationFactory Presentations { get; set; } = static name => new FieldScene { Name = name };

    private CanvasLayer? _effectsLayer;
    private GodotScreenOverlay? _defocusOverlay;
    private GodotAudioHost? _audio;
    private int _presentationSeq;

    public GameState State { get => Core.State; set => Core.State = value; }
    public FieldPlace? Place => Core.Place;
    public RetailWalkmesh? Walkmesh => Core.Walkmesh;
    public SceneScript? Script => Core.Script;
    public byte[]? BackdropJpegBytes => Core.BackdropJpegBytes;
    public FieldWindow Window => Core.Window;
    public DefocusState Defocus => Core.Defocus;
    public IReadOnlyList<FieldActor> Actors => Core.Actors;
    public Vector3 PlayerPosition => new(Core.PlayerPosition.X, Core.PlayerPosition.Y, Core.PlayerPosition.Z);
    public BattleEncounter? PendingBattle => Core.PendingBattle;
    public FieldMapState.FieldJump? PendingJump => Core.PendingJump;
    public string StatusMessage => Core.StatusMessage;
    public string SubtitleMessage => Core.SubtitleMessage;
    public bool OverlayOpen { get => Core.OverlayOpen; set => Core.OverlayOpen = value; }
    public int LoadedModels => Core.LoadedModels;

    public void ClearPendingBattle() => Core.ClearPendingBattle();
    public void ClearPendingJump() => Core.ClearPendingJump();
    public void MovePlayer(Vector2 input, float deltaSeconds) => Core.MovePlayer(new NumVector2(input.X, input.Y), deltaSeconds);
    public bool ConfirmDialogueOrInteract() => Core.ConfirmDialogueOrInteract();
    public bool InteractWithNearestActor() => Core.InteractWithNearestActor();

    /// <summary>Replaces the underlying <see cref="IFieldPresentation"/> cleanly (e.g. when entering a 3D battle stage).</summary>
    public IPortableFieldPresentation? ResetFieldPresentation(string name = "BattleStage")
    {
        if (DisplayServer.GetName() == "headless") return null;
        if (Field is { } previous && GodotObject.IsInstanceValid(previous.Node))
        {
            RemoveChild(previous.Node);
            previous.Node.Free();
            Field = null;
        }
        Field = Presentations($"{name}_{++_presentationSeq}");
        AddChild(Field.Node);
        return new GodotPortableFieldPresentation(Field);
    }

    public void Show(RetailContent content, int placeId, int entrance = 1, IAudioHost? sharedAudio = null)
    {
        if (Field is { } previous && GodotObject.IsInstanceValid(previous.Node))
        {
            RemoveChild(previous.Node);
            previous.Node.Free();
            Field = null;
        }

        IPortableFieldPresentation? portable = null;
        bool headless = DisplayServer.GetName() == "headless";
        if (!headless)
        {
            Field = Presentations($"Field_{++_presentationSeq}");
            portable = new GodotPortableFieldPresentation(Field);
            AddChild(Field.Node);
        }

        if (_effectsLayer != null && GodotObject.IsInstanceValid(_effectsLayer))
        {
            RemoveChild(_effectsLayer);
            _effectsLayer.QueueFree();
        }
        _effectsLayer = new CanvasLayer { Layer = 5, Name = "Effects" };
        AddChild(_effectsLayer);
        if (!headless)
            _effectsLayer.AddChild(new BackBufferCopy { CopyMode = BackBufferCopy.CopyModeEnum.Viewport });
        _defocusOverlay = new GodotScreenOverlay { Name = "Defocus" };
        _effectsLayer.AddChild(_defocusOverlay);

        IAudioHost audio = sharedAudio ?? EnsureAudio();
        Core.Show(
            content.Catalog,
            placeId,
            entrance,
            portable,
            _defocusOverlay,
            headless ? null : GodotInstallHost.Instance.Graphics,
            audio,
            playAudio: !headless);
    }

    public override void _Process(double delta) => Core.Process(delta, Visible);

    public override void _ExitTree() => Core.StopAudio();

    private IAudioHost EnsureAudio()
    {
        if (_audio == null || !GodotObject.IsInstanceValid(_audio))
        {
            _audio = new GodotAudioHost { Name = "FieldAudio" };
            AddChild(_audio);
        }
        return _audio;
    }
}
