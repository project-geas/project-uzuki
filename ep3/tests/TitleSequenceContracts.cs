// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Wol.Engine.Host;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Tests;

/// <summary>
/// Drives the episode 3 title at a fixed 60 frames a second: the title fades in to the menu, the menu moves and wraps
/// over its four items, Settings opens and closes its window, and New Game plays the opening movie, which Start skips
/// into the field at the game's first place. Arguments: <c>--install-root=</c> an installation, and optionally
/// <c>--capture=DIR</c> (on a display) to save a frame of each screen. Run with <c>--fixed-fps 60</c>.
/// </summary>
public partial class TitleSequenceContracts : Node
{
    private string _capture = "";

    public override async void _Ready()
    {
        foreach (string argument in OS.GetCmdlineUserArgs())
            if (argument.StartsWith("--capture=", StringComparison.Ordinal)) _capture = argument["--capture=".Length..];
        try
        {
            var (host, app) = await Start();
            if (app.CurrentPhase != Saga3App.Phase.FadeIn) throw new InvalidOperationException($"The title starts faded in; the phase is {app.CurrentPhase}.");
            await Frames(2 * 45);
            if (app.CurrentPhase != Saga3App.Phase.Menu) throw new InvalidOperationException($"The fade clears to the menu; the phase is {app.CurrentPhase}.");
            await Expect(app, "Menu", 0, "the title menu once the fade has cleared");
            if (app.SelectedIndex != 0) throw new InvalidOperationException("The menu starts on New Game.");
            app.MoveSelection(1);
            if (app.SelectedIndex != 1) throw new InvalidOperationException("Down selects Continue.");
            app.MoveSelection(1);
            if (app.SelectedIndex != 2) throw new InvalidOperationException("Down selects Extra.");
            app.MoveSelection(1);
            if (app.SelectedIndex != 3) throw new InvalidOperationException("Down selects Settings.");
            app.MoveSelection(1);
            if (app.SelectedIndex != 0) throw new InvalidOperationException("The menu wraps from Settings to New Game.");
            app.MoveSelection(-1);
            if (app.SelectedIndex != 3) throw new InvalidOperationException("Up wraps from New Game to Settings.");
            app.ConfirmSelection();
            if (!app.SettingsVisible) throw new InvalidOperationException("Confirming Settings opens the settings window.");
            await Expect(app, "Menu", 1, "the title beneath the settings window");
            host.SettingsDialog.GetOkButton().EmitSignal(BaseButton.SignalName.Pressed);
            await Frames(2);
            if (app.SettingsVisible) throw new InvalidOperationException("Close closes the settings window.");
            app.MoveSelection(-1);
            if (app.SelectedIndex != 2) throw new InvalidOperationException("Up from Settings selects Extra.");
            app.ConfirmSelection();
            if (!app.ExtraVisible) throw new InvalidOperationException("Confirming Extra opens the extra menu.");
            app.HandleInputAction("ps_cross");
            await Frames(2);
            if (app.ExtraVisible) throw new InvalidOperationException("Cross closes the extra menu.");
            app.MoveSelection(-1);
            if (app.SelectedIndex != 1) throw new InvalidOperationException("Up from Extra selects Continue.");
            app.MoveSelection(-1);
            if (app.SelectedIndex != 0) throw new InvalidOperationException("Up from Continue selects New Game.");
            app.ConfirmSelection();
            if (app.CurrentPhase != Saga3App.Phase.OpeningMovie && app.CurrentPhase != Saga3App.Phase.RunningScene)
                throw new InvalidOperationException($"New Game plays the opening; the phase is {app.CurrentPhase}.");
            if (app.CurrentPhase == Saga3App.Phase.OpeningMovie)
            {
                await Expect(app, "Movie", 2, "the opening movie");
                app.HandleInputAction("ps_start");
                await Frames(2);
            }
            if (app.CurrentPhase != Saga3App.Phase.RunningScene) throw new InvalidOperationException($"Skipping the opening runs the field; the phase is {app.CurrentPhase}.");
            await Frames(30);
            if (app.State.CurrentPlaceId != 1010) throw new InvalidOperationException($"The field should show the place 1010, not {app.State.CurrentPlaceId}.");
            await Expect(app, "Field", 3, "the field at the game's first place");
            host.QueueFree();
            GD.Print("TITLE_SEQUENCE_CONTRACTS_OK: the title fades in to a four-item menu that moves and wraps, Settings opens and closes its window, and New Game plays the opening movie which Start skips into the field at place 1010");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("TITLE_SEQUENCE_CONTRACTS_FAILED: " + error.Message);
            GetTree().Quit(1);
        }
    }

    private async Task<(GodotGameHost Host, Saga3App App)> Start()
    {
        var host = GD.Load<PackedScene>("res://scenes/startup/startup.tscn").Instantiate<GodotGameHost>();
        AddChild(host);
        await Frames(1);
        return (host, (Saga3App)host.App);
    }

    private async Task Frames(int count)
    {
        for (int i = 0; i < count; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task Expect(Saga3App app, string screen, int capture, string what)
    {
        if (_capture.Length == 0 || capture < 0) return;
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Directory.CreateDirectory(_capture);
        using var shown = GetViewport().GetTexture().GetImage();
        // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is saved encoded.
        if (GetViewport().UseHdr2D)
            for (int y = 0; y < shown.GetHeight(); y++)
                for (int x = 0; x < shown.GetWidth(); x++)
                    shown.SetPixel(x, y, shown.GetPixel(x, y).LinearToSrgb());
        shown.SavePng(Path.Combine(_capture, $"{capture}-{screen.ToLowerInvariant()}.png"));
    }
}