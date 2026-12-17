// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Godot;
using Wol.Engine.Host;
using Wol.Engine.World;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Tests;

/// <summary>
/// Starts an episode 3 battle, stages it in 3D on the arena map the way the game stages it, and writes the picture out.
/// Arguments: <c>--install-root=</c> an installation, <c>--out=PNG</c>. Run with <c>--fixed-fps 60</c> on a display.
/// </summary>
public partial class BattleRender : Node
{
    public override async void _Ready()
    {
        string output = "";
        string install = ".work/ep3/install";
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) install = argument["--install-root=".Length..];
        }
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            var host = GD.Load<PackedScene>("res://scenes/startup/startup.tscn").Instantiate<GodotGameHost>();
            AddChild(host);
            for (int i = 0; i < 1; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var app = (Saga3App)host.App;
            var field = new FieldScene { Name = "Field" };
            AddChild(field);
            var portable = new GodotPortableFieldPresentation(field);
            var session = app.Session.Battle;
            session.Start(new BattleEncounter("Macrophage Interceptor", 2, 1), app.State);
            session.Stage3D(app.Catalog, portable, host.InstallHost.Graphics, "BSP_B01");
            for (int frame = 0; frame < 30; frame++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            for (int frame = 0; frame < 6; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            }
            using var drawn = GetViewport().GetTexture().GetImage();
            if (GetViewport().UseHdr2D)
                for (int y = 0; y < drawn.GetHeight(); y++)
                    for (int x = 0; x < drawn.GetWidth(); x++)
                        drawn.SetPixel(x, y, drawn.GetPixel(x, y).LinearToSrgb());
            int lit = 0;
            for (int y = 0; y < drawn.GetHeight(); y++)
                for (int x = 0; x < drawn.GetWidth(); x++)
                    if (drawn.GetPixel(x, y).R > 0.01f) lit++;
            drawn.SavePng(output);
            GD.Print($"BATTLE_RENDER_OK: {drawn.GetWidth()}x{drawn.GetHeight()} lit_pixels={lit} party={session.Party.Count} enemies={session.Enemies.Count} file={output}");
            GetTree().Quit(lit > 0 ? 0 : 1);
        }
        catch (Exception error)
        {
            GD.PrintErr("BATTLE_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }
}