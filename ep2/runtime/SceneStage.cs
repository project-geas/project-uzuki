// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Install;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Thin Godot <see cref="Node3D"/> host shell for Godot-free <see cref="SceneStageState"/>,
/// modeled on Saga's <c>SceneStage</c>.
/// </summary>
public partial class SceneStage : Node3D
{
    public SceneStageState State { get; } = new();
    public PresentationFactory Presentations { get; set; } = static name => new FieldScene { Name = name };

    private IFieldPresentation? _field;
    private CanvasLayer? _effectsLayer;
    private GodotScreenOverlay? _defocusOverlay;

    public string Map => State.Map;
    public DefocusState Defocus => State.Defocus;

    public override void _Process(double delta) => State.Step((float)delta);

    public void Show(
        RetailContent content,
        FieldPlace? place,
        IReadOnlyList<CutsceneActorSpec>? actors = null,
        IAudioHost? audio = null,
        string? voiceEventId = null)
    {
        if (_field is { } previous && GodotObject.IsInstanceValid(previous.Node))
        {
            RemoveChild(previous.Node);
            previous.Node.QueueFree();
            _field = null;
        }

        IPortableFieldPresentation? portable = null;
        bool headless = DisplayServer.GetName() == "headless";
        if (!headless)
        {
            _field = Presentations("Scene");
            portable = new GodotPortableFieldPresentation(_field);
            AddChild(_field.Node);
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

        State.Show(content.Catalog, place, portable, _defocusOverlay, headless ? null : GodotInstallHost.Instance.Graphics, actors, audio, voiceEventId);
    }
}
