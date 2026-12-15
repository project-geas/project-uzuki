// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Engine.Install;
using Wol.Games.Saga3.Installation;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Tests;

/// <summary>
/// Isolated-display 3D render contract: loads Field Place 1010 (<c>mdl/map/cf/E3_UMD01.map</c>) from the verified
/// Disc 1, decodes its <c>pxy</c> geometry into Godot 3D meshes via <see cref="FieldMap"/>, and renders frames.
/// </summary>
public partial class ModelRenderContracts : Node3D
{
    private int _frames;
    private int _surfaces;
    private int _triangles;

    public override void _Ready()
    {
        try
        {
            string disc1Path = "disc1.iso";
            foreach (string arg in OS.GetCmdlineUserArgs())
                if (arg.StartsWith("--disc1=", StringComparison.Ordinal)) disc1Path = arg["--disc1=".Length..];

            using var disc1 = RetailDisc.OpenDisc1(disc1Path);
            var set0 = new RetailArchive(disc1, 0);
            var pack = XpPack.Unpack(set0.Read("mdl/map/cf/E3_UMD01.map"));
            var model = RetailModel.Parse(pack.Get("pxy"));

            _surfaces = model.Surfaces.Count;
            _triangles = model.TotalTriangles;

            var mapNode = FieldMap.BuildNode(model, pack.Get("txy"), GodotInstallHost.Instance.Graphics);
            AddChild(mapNode);

            var light = new DirectionalLight3D { RotationDegrees = new Vector3(-45, 35, 0) };
            AddChild(light);

            var center = new Vector3(
                (model.BoundsMin.X + model.BoundsMax.X) * 0.005f,
                (model.BoundsMin.Y + model.BoundsMax.Y) * 0.005f,
                (model.BoundsMin.Z + model.BoundsMax.Z) * 0.005f);
            var cam = new Camera3D { Position = center + new Vector3(0, 6, 12), Far = 5000f };
            AddChild(cam);
            cam.LookAt(center, Vector3.Up);
            cam.Current = true;
        }
        catch (Exception error)
        {
            GD.PrintErr("MODEL_RENDER_FAILED: " + error);
            GetTree().Quit(1);
        }
    }

    public override void _Process(double delta)
    {
        _frames++;
        if (_frames >= 5)
        {
            GD.Print($"MODEL_RENDER_OK: map=E3_UMD01 surfaces={_surfaces} triangles={_triangles} frames={_frames}");
            GetTree().Quit(0);
        }
    }
}
