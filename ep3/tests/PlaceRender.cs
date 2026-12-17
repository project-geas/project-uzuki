// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Wol.Engine.Host;
using Wol.Games.Saga3.Installation;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Tests;

/// <summary>
/// Draws a place of the episode 3 field the way the game draws it, from the installed content, and writes the picture
/// out: the app is started, driven into the place, run for a few frames, and the frame is saved. Arguments:
/// <c>--install-root=</c> an installation, <c>--place=N</c> for the place to draw, and <c>--out=PNG</c>. Run with
/// <c>--fixed-fps 60</c> on a display.
/// </summary>
public partial class PlaceRender : Node
{
    public override async void _Ready()
    {
        string output = "", place = "1010", installRoot = ".work/ep3/install";
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument.StartsWith("--place=", StringComparison.Ordinal)) place = argument["--place=".Length..];
            if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) installRoot = argument["--install-root=".Length..];
        }
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            var host = GD.Load<PackedScene>("res://scenes/startup/startup.tscn").Instantiate<GodotGameHost>();
            AddChild(host);
            await Frames(1);
            var app = (Saga3App)host.App;
            int id = int.Parse(place, System.Globalization.CultureInfo.InvariantCulture);
            using (var probe = new RetailCatalog())
            {
                probe.Load(Path.GetFullPath(installRoot), null, null);
                var p = probe.Place(id);
                GD.Print($"DBG place={id} map={p?.Map ?? "<null>"} hasMapScript={probe.HasAsset($"script/field/{id}")}");
            }
            app.EnterFieldPlace(id);
            await Frames(120);
            int meshes = CountMeshes(GetTree().Root);
            var cam = GetViewport().GetCamera3D();
            var mapRaw = app.Catalog.ReadSet0($"mdl/{app.Catalog.Place(id)?.Map}.map");
            bool isXc = mapRaw != null && XcArchive.IsXc(mapRaw);
            byte xp14 = mapRaw != null && mapRaw.Length > 14 ? mapRaw[14] : (byte)0;
            byte xp15 = mapRaw != null && mapRaw.Length > 15 ? mapRaw[15] : (byte)0;
            int surfaces = 0;
            if (mapRaw != null && isXc)
            {
                var pack = XpPack.Unpack(mapRaw);
                surfaces = pack.Contains("pxy") ? RetailModel.Parse(pack.Get("pxy")).Surfaces.Count : -1;
            }
            GD.Print($"DBG meshes={meshes} cam={cam} mapLen={mapRaw?.Length ?? -1} isXc={isXc} xp={xp14}{xp15} surfaces={surfaces}");
            for (int frame = 0; frame < 6; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            }
            using var drawn = GetViewport().GetTexture().GetImage();
            // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
            if (GetViewport().UseHdr2D)
                for (int y = 0; y < drawn.GetHeight(); y++)
                    for (int x = 0; x < drawn.GetWidth(); x++)
                        drawn.SetPixel(x, y, drawn.GetPixel(x, y).LinearToSrgb());
            if (drawn.GetWidth() < 8 || drawn.GetHeight() < 8) throw new InvalidOperationException("The picture has no size.");
            int lit = 0;
            float brightest = 0;
            for (int y = 0; y < drawn.GetHeight(); y++)
                for (int x = 0; x < drawn.GetWidth(); x++)
                {
                    float value = drawn.GetPixel(x, y).R;
                    if (value > brightest) brightest = value;
                    if (value > 0.01f) lit++;
                }
            drawn.SavePng(output);
            GD.Print($"PLACE_RENDER_OK: {drawn.GetWidth()}x{drawn.GetHeight()} lit_pixels={lit} brightest={brightest} place={id} file={output}");
            GetTree().Quit(lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("PLACE_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    private static int CountMeshes(Node node)
    {
        int count = node is MeshInstance3D ? 1 : 0;
        foreach (var child in node.GetChildren()) count += CountMeshes(child);
        return count;
    }

    private async Task Frames(int count)
    {
        for (int i = 0; i < count; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }
}