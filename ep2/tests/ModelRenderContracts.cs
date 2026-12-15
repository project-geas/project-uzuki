// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Godot;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.World;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga2.Installation;
using Wol.Games.Saga2.Runtime;
using NumVector3 = System.Numerics.Vector3;

namespace Wol.Games.Saga2.Tests;

/// <summary>
/// Isolated-display 3D render contract: loads Field Place 1010 (<c>model/map/E2_KML01.pxy</c> + <c>.txy</c>)
/// and playable character <c>chaos</c> (<c>model/char/pc/chaos00.pxy</c> + <c>.txy</c>) through
/// <c>wol-engine</c>'s <see cref="IPortableFieldPresentation"/> (<see cref="FieldScene"/>) and renders frames.
/// </summary>
public partial class ModelRenderContracts : Node3D
{
    private int _frames;
    private int _surfaces;
    private int _triangles;
    private int _charTriangles;

    public override void _Ready()
    {
        try
        {
            string disc1Path = "disc1.iso";
            foreach (string arg in OS.GetCmdlineUserArgs())
                if (arg.StartsWith("--disc1=", StringComparison.Ordinal)) disc1Path = arg["--disc1=".Length..];

            using var disc1 = RetailDisc.OpenDisc1(disc1Path);
            var set0 = new RetailArchive(disc1, 0);

            var mapModel = RetailModel.Parse(set0.Read("model/map/E2_KML01.pxy"));
            var mapTxy = set0.Read("model/map/E2_KML01.txy");
            _surfaces = mapModel.Surfaces.Count;
            _triangles = mapModel.TotalTriangles;

            var charModel = RetailModel.Parse(set0.Read("model/char/pc/chaos00.pxy"));
            var charTxy = set0.Read("model/char/pc/chaos00.txy");
            _charTriangles = charModel.TotalTriangles;

            var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
            var portableMap = mapModel.ToPortableModel("E2_KML01", mapTxy, GodotInstallHost.Instance.Graphics, textures, worldScale: 0.01f);
            var portableChar = charModel.ToPortableModel("chaos00", charTxy, GodotInstallHost.Instance.Graphics, textures, worldScale: 0.25f);

            PresentationFactory presentations = static name => new FieldScene { Name = name };
            var field = presentations("Field");
            var portable = new GodotPortableFieldPresentation(field);
            AddChild(field.Node);

            var doc = new PortableFieldDocument
            {
                Models = new[] { portableMap, portableChar },
                Objects = new[] { new PortableSceneObject("map", 0, NumVector3.Zero, NumVector3.Zero, NumVector3.One, true) },
            };
            portable.LoadField(doc, textures);
            portable.PrepareEnvironment();
            portable.SetAmbientLight(new Rgba32(215, 224, 242, 255), true);
            portable.PrepareDirectionalLight("Sun");
            portable.SetDirectionalLight("Sun", new Rgba32(255, 250, 240, 255), NumVector3.Normalize(new NumVector3(0.4f, -0.8f, 0.45f)), true);

            var center = new NumVector3(0f, 0.05f, 0f);
            portable.AddActor("chaos", 1, center, null);
            portable.SetCameraPerspective(50f, 0.02f, 5000f);
            portable.SetCameraTransform(center + new NumVector3(0.6f, 0.55f, 1.35f), center + new NumVector3(0f, 0.25f, 0f), NumVector3.UnitY);

            int texCount = 0;
            foreach (var s in portableMap.Surfaces) if (s.TextureName.Length > 0) texCount++;
            GD.Print($"MODEL_BOUNDS: surfaces={portableMap.Surfaces.Count} texturedSurfaces={texCount} textures={textures.Count}");

            // Verify PSMT8 palettized XTX decoding on retail UI & portrait sheets
            System.IO.Directory.CreateDirectory(".work");
            var gfx = GodotInstallHost.Instance.Graphics;
            var c01 = new RetailSheet(set0.Read("iwase/img/citizen/c01.xtx"), gfx).DecodePsmt8(gfx, 0, 16, 128, 128, 0x2000);
            var talk01 = new RetailSheet(set0.Read("omiya/talk01.xtx"), gfx).DecodePsmt8(gfx, 0, 16, 128, 192, 0x2000);
            var battle01 = new RetailSheet(set0.Read("yosikawa/battle01.xtx"), gfx).DecodePsmt8(gfx, 0, 16, 128, 208, 0x2000);
            if (c01 != null) GodotInstallHost.Instance.SavePng(c01, ".work/ui_c01_psmt8.png");
            if (talk01 != null) GodotInstallHost.Instance.SavePng(talk01, ".work/ui_talk01_psmt8.png");
            if (battle01 != null) GodotInstallHost.Instance.SavePng(battle01, ".work/ui_battle01_psmt8.png");
            GD.Print($"XTX_PSMT8: c01={c01 != null} talk01={talk01 != null} battle01={battle01 != null}");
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
            var img = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int ey = 0; ey < img.GetHeight(); ey++)
                    for (int ex = 0; ex < img.GetWidth(); ex++)
                        img.SetPixel(ex, ey, img.GetPixel(ex, ey).LinearToSrgb());
            int nonBlack = 0;
            int w = img.GetWidth(), h = img.GetHeight();
            for (int y = 0; y < h; y += 8)
            {
                for (int x = 0; x < w; x += 8)
                {
                    var c = img.GetPixel(x, y);
                    if (c.R > 0.02f || c.G > 0.02f || c.B > 0.02f) nonBlack++;
                }
            }
            System.IO.Directory.CreateDirectory(".work");
            img.SavePng(".work/render_kml01.png");
            if (nonBlack < 50)
            {
                GD.PrintErr($"MODEL_RENDER_FAILED: rendered frame appears blank (nonBlack={nonBlack})");
                GetTree().Quit(1);
                return;
            }
            GD.Print($"MODEL_RENDER_OK: map=E2_KML01 surfaces={_surfaces} triangles={_triangles} charTris={_charTriangles} nonBlack={nonBlack} frames={_frames}");
            GetTree().Quit(0);
        }
    }
}
