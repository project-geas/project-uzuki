// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Threading.Tasks;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.Host;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Drives the boot logos and title at a fixed 60 frames a second: the publisher logo hands over to the developer logo
/// after its 121 frames at 30 per second, the developer logo to the title after its 228, and Start during a logo goes
/// straight to the title. Arguments: <c>--install-root=</c> an installation, and optionally <c>--capture=DIR</c> (on a
/// display) to save a frame of each screen. Run with <c>--fixed-fps 60</c>.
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
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);
            var words = content.TitleWords.GetImage();
            int inked = 0;
            for (int y = 2 * 18; y < 3 * 18; y++)
                for (int x = 0; x < words.GetWidth(); x++)
                    if (words.GetPixel(x, y).R < 0.5f) inked++;
            if (inked < 60) throw new InvalidOperationException($"The Settings row must be lettered; {inked} pixels are inked.");

            var (host, title) = await Start();
            await Expect(title, "Publisher", 0, "the publisher logo first");
            await Frames(2 * 121 - 6);
            await Expect(title, "Publisher", 1, "the publisher logo for its 121 frames");
            await Frames(12);
            await Expect(title, "Developer", 2, "the developer logo after the publisher logo");
            await Frames(2 * 228 - 12);
            await Expect(title, "Developer", 3, "the developer logo for its 228 frames");
            await Frames(12);
            await Expect(title, "Title", -1, "the title after both logos");
            if (title.Session.Selected != 0 || title.Session.Fade == 0) throw new InvalidOperationException("The title starts faded, with New Game selected.");
            await Press("ps_start");
            await Expect(title, "Title", -1, "confirming to wait until the fade has cleared");
            await Frames(2 * 32);
            if (title.Session.Fade != 0) throw new InvalidOperationException($"The fade clears in 32 frames; {title.Session.Fade} remains.");
            await Expect(title, "Title", 4, "the title once the fade has cleared");
            await Press("ps_down");
            if (title.Session.Selected != 1) throw new InvalidOperationException("Down selects Continue.");
            if (title.Session.LastSound != "move") throw new InvalidOperationException("A move plays system sound 3.");
            await Expect(title, "Title", 5, "Continue selected");
            await Press("ps_down");
            if (title.Session.Selected != 2) throw new InvalidOperationException("Down selects the added Settings item after Continue.");
            await Expect(title, "Title", 6, "Settings selected");
            await Press("ps_down");
            if (title.Session.Selected != 2) throw new InvalidOperationException("Settings is the last item.");
            await Frames(2 * 4);
            await Press("ps_start");
            if (!host.SettingsDialog.Visible) throw new InvalidOperationException("Confirming Settings opens the settings window.");
            if (title.Session.LastSound != "confirm") throw new InvalidOperationException("Confirming plays system sound 1.");
            await Expect(title, "Title", 7, "the title beneath the settings window");
            await Frames(2 * 600);
            if (!host.SettingsDialog.Visible) throw new InvalidOperationException("The settings window stays open until it is closed.");
            await Expect(title, "Title", -1, "the title to wait while the settings window is open");
            host.SettingsDialog.GetOkButton().EmitSignal(BaseButton.SignalName.Pressed);
            await Frames(2);
            if (host.SettingsDialog.Visible) throw new InvalidOperationException("Close closes the settings window.");
            if (title.Session.Selected != 2) throw new InvalidOperationException("Closing the settings window returns to Settings on the title menu.");
            await Press("ps_up");
            await Press("ps_up");
            if (title.Session.Selected != 0) throw new InvalidOperationException("Up selects New Game.");
            await Press("ps_start");
            await Expect(title, "Title", -1, "confirming to wait four frames after a move");
            await Frames(2 * 4);
            await Press("ps_start");
            await Expect(title, "Prologue", 8, "Start to confirm New Game and play the prologue");
            await Frames(30);
            await Press("ps_start");
            if (!title.Session.Paused || title.Session.LastSound != "pause") throw new InvalidOperationException("Start pauses a movie with system sound 4.");
            await Press("ps_triangle");
            await Expect(title, "Prologue", -1, "Triangle to wait until the movie has been paused for 32 frames");
            await Frames(2 * 32);
            await Press("ps_triangle");
            await Expect(title, "Opening", 9, "Triangle on a paused prologue to skip to the opening movie");
            await Frames(60);
            if (title.Session.Paused || title.MoviePosition < 0.5) throw new InvalidOperationException($"The movie after a skipped paused one plays; it has played {title.MoviePosition:0.00} seconds.");
            await Press("ps_start");
            await Frames(2 * 32);
            await Press("ps_start");
            if (title.Session.Paused) throw new InvalidOperationException("Start resumes a paused movie.");
            await Press("ps_start");
            await Frames(2 * 32);
            await Press("ps_triangle");
            await Expect(title, "Scene", -1, "skipping the opening to run its scene scripts, SCE010OP handing over to SCE01001's movie");
            await Frames(2 * 150);
            await Expect(title, "Scene", 10, "SCE01001's movie playing");
            if (title.MoviePosition < 4.5) throw new InvalidOperationException($"After 5 seconds the scene's movie has played {title.MoviePosition:0.00} seconds.");
            if (title.Session.Script?.Scene != "SCE01001" || title.Session.Script.Movie?.Name != "1001_1") throw new InvalidOperationException("Event 1010's script waits on movie 1001_1.");
            await Press("ps_start");
            await Frames(2 * 32);
            await Press("ps_triangle");
            await Expect(title, "Scene", -1, "skipping the scene's movie to continue its script");
            await Frames(2);
            if (title.Session.Script.Movie != null || !title.Session.Voicing) throw new InvalidOperationException("After its movie SCE01001 starts its voice stream.");
            long started = title.Session.Script.Tick;
            int frames = 0;
            while (title.Session.Subtitle.Length == 0 && frames++ < 2 * 200) await Frames(1);
            if (title.Session.Subtitle.Length == 0) throw new InvalidOperationException("SCE01001 shows its first message within 200 ticks.");
            await Expect(title, "Scene", 11, "SCE01001's first message");
            while (title.Session.Current == "Scene" && frames++ < 2 * 6000) await Frames(1);
            await Expect(title, "Field", 12, "SCE01001 to jump to field scene 210, the end of what New Game presents");
            await Frames(60);
            await Expect(title, "Field", 13, "the field a second later");
            GD.Print($"TITLE_SEQUENCE_FIELD: place={title.Field.Place?.Id} player={title.Field.Player?.Position}");
            // The field shows the place the jump named, with the player at the entrance it jumped to.
            if (title.Field.Place?.Id != 210)
                throw new InvalidOperationException($"The field should show the place 210, not {title.Field.Place?.Id}.");
            var player = title.Field.Player ?? throw new InvalidOperationException("The field holds no player.");
            // ST0210 places the player nowhere, so the player stands at the map's origin (the longplay's Shion stands
            // there, beside the soldier, at 811 s).
            if (player.Position.Length() > 0.001f)
                throw new InvalidOperationException($"The player should stand at the map's origin, not at {player.Position}.");
            // The game's flags and the party: the opening's script set the first flag, and the place's stage script
            // the party and the flag it sets.
            if (title.Field.State.Flag(1, 1) != 1)
                throw new InvalidOperationException($"SCE01001 should have set the flag 1, not {title.Field.State.Flag(1, 1)}.");
            if (title.Field.State.Flag(1012, 1) != 1)
                throw new InvalidOperationException($"The place 210 should have set the flag 1012, not {title.Field.State.Flag(1012, 1)}.");
            if (title.Field.State.PartyMembers[0].Character != 3 || title.Field.State.PartyMembers[1].Character != 2)
                throw new InvalidOperationException("The place 210 should have set the party's members.");
            if (Math.Abs(frames - 2 * (5380 - started)) > 8) throw new InvalidOperationException($"SCE01001's realtime part lasts {5380 - started} ticks at 30 a second; it took {frames} frames.");
            await Press("ps_cross");
            await Expect(title, "Field", -1, "Cross in the field must not accidentally exit to Title");
            title.Session.ReturnToTitle();
            await Expect(title, "Title", -1, "Return to Title from the field returns to the title");
            await Frames(2 * 600);
            await Expect(title, "Publisher", -1, "600 frames without a move to return to the logos");
            host.QueueFree();

            (host, title) = await Start();
            await Frames(30);
            await Press("ps_start");
            await Expect(title, "Title", -1, "Start during the publisher logo skips both logos");
            if (title.Session.LastSound != "confirm") throw new InvalidOperationException("Skipping the logos plays system sound 1.");
            host.QueueFree();

            (host, title) = await Start();
            await Frames(2 * 121 + 30);
            await Press("ps_start");
            await Expect(title, "Title", -1, "Start during the developer logo goes to the title");
            host.QueueFree();

            GD.Print("TITLE_SEQUENCE_CONTRACTS_OK: logos at 30 frames a second in order, Start skips to the title; the title fades in, the menu moves and confirms with retail timing, Settings opens the settings window while the title waits, the confirm and move sounds play, New Game plays the opening movies with retail pause and skip, then runs the opening's scene scripts with their movie, voice and messages on the 30-a-second script clock, and idling returns to the logos");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("TITLE_SEQUENCE_CONTRACTS_FAILED: " + error.Message);
            GetTree().Quit(1);
        }
    }

    private async Task<(GodotGameHost Host, SagaApp App)> Start()
    {
        var host = GD.Load<PackedScene>("res://scenes/startup/startup.tscn").Instantiate<GodotGameHost>();
        AddChild(host);
        await Frames(1);
        return (host, (SagaApp)host.App);
    }

    private async Task Frames(int count)
    {
        for (int i = 0; i < count; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task Press(string action)
    {
        Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = true });
        await Frames(2);
        Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = false });
        await Frames(2);
    }

    private async Task Expect(SagaApp app, string screen, int capture, string what)
    {
        if (app.Session.Current != screen) throw new InvalidOperationException($"Expected {what}; the screen is {app.Session.Current}.");
        if (_capture.Length == 0 || capture < 0) return;
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        System.IO.Directory.CreateDirectory(_capture);
        using var shown = GetViewport().GetTexture().GetImage();
        // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is saved encoded.
        if (GetViewport().UseHdr2D)
            for (int y = 0; y < shown.GetHeight(); y++)
                for (int x = 0; x < shown.GetWidth(); x++)
                    shown.SetPixel(x, y, shown.GetPixel(x, y).LinearToSrgb());
        shown.SavePng(System.IO.Path.Combine(_capture, $"{capture}-{screen.ToLowerInvariant()}.png"));
    }
}
