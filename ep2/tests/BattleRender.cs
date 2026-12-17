// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using Godot;
using Wol.Engine.World;
using Wol.Games.Saga2.Runtime;

namespace Wol.Games.Saga2.Tests;

/// <summary>
/// Starts an episode 2 battle from a retail encounter, stages it in 3D on the arena map the way the game stages it,
/// steps the battle's 3D clock, and writes the picture out. Arguments: <c>--install-root=</c> an installation,
/// <c>--out=PNG</c>, and <c>--es</c> for the E.S. Mech battle form instead of the party's.
/// </summary>
public partial class BattleRender : Node
{
    public override async void _Ready()
    {
        string output = "";
        bool es = false;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out=", StringComparison.Ordinal)) output = argument["--out=".Length..];
            if (argument == "--es") es = true;
        }
        try
        {
            if (output.Length == 0) throw new InvalidOperationException("pass --out=");
            using var catalog = new RetailCatalog();
            string? install = null;
            foreach (string argument in OS.GetCmdlineUserArgs())
                if (argument.StartsWith("--install-root=", StringComparison.Ordinal)) install = argument["--install-root=".Length..];
            if (!catalog.Load(Path.GetFullPath(install ?? ".work/ep2/install"), null, null))
                throw new InvalidOperationException("The installation did not load: " + catalog.Failure);

            var field = new FieldScene { Name = "Field" };
            AddChild(field);
            var portable = new GodotPortableFieldPresentation(field);

            var state = new GameState();
            var session = new BattleSession();
            var encounter = es
                ? new BattleEncounter("E.S. Mech", 1, 12, IsEsBattle: true, EnemyModelPath: "model/enemy/uma001.pxy")
                : new BattleEncounter("Uso", 2, 8, EnemyNames: new[] { "Uso", "Uso" });
            session.Start(encounter, state);
            if (!session.Active) throw new InvalidOperationException("The battle did not start.");
            if (session.Party.Count == 0 || session.Enemies.Count == 0)
                throw new InvalidOperationException("The battle holds no combatants.");
            session.Stage3D(catalog, portable, null, "E2_KML01");
            for (int frame = 0; frame < 30; frame++) session.Step3D(1f / 60f);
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