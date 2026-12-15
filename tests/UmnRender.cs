// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Threading.Tasks;
using Godot;
using Wol.Games.Saga.Runtime;
using Wol.Engine.Host;

namespace Wol.Games.Saga.Tests;

/// <summary>
/// Draws the U.M.N.'s mail screen and the Procurator's talk over it, the way the game draws them: the mail the
/// script delivered, the cube behind it, the folder's list and the two close-ups of the talk. Arguments:
/// <c>--install-root=</c> an installation, <c>--out-dir=</c> where the pictures are written, <c>--place=N</c> the
/// place the U.M.N. opens over and <c>--mail=N</c> the mail it opens.
/// </summary>
public partial class UmnRender : Node
{
    public override async void _Ready()
    {
        string outDir = "/tmp";
        int place = 210, mail = 0;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument.StartsWith("--out-dir=", StringComparison.Ordinal)) outDir = argument["--out-dir=".Length..];
            if (argument.StartsWith("--place=", StringComparison.Ordinal)) place = int.Parse(argument["--place=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            if (argument.StartsWith("--mail=", StringComparison.Ordinal)) mail = int.Parse(argument["--mail=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        }
        try
        {
            var content = RetailContent.OpenFromArgs();
            if (!content.Installed) throw new InvalidOperationException(content.Failure);

            var host = GD.Load<PackedScene>("res://scenes/startup/startup.tscn").Instantiate<GodotGameHost>();
            AddChild(host);
            var title = (SagaApp)host.App;

            // The logos, then the title, as the game opens.
            await Frames(3);
            Press("ps_start");
            await Frames(3);
            Press("ps_start");
            await Frames(65);

            // Into the field, as the game enters a place: the save carries the party and the place.
            title.Field.State.Reset();
            title.Field.State.AddItem(1, 3);
            title.Field.State.PartyMembers[0].Character = 1;
            title.Field.State.PartyMembers[1].Character = 2;
            title.Field.State.PartyMembers[2].Character = 3;
            title.Field.State.SaveTo(title.Session.SaveSlotPath(1), place, 1);
            if (!title.Session.LoadGame(1)) throw new InvalidOperationException($"Failed to load Place {place}.");
            for (int frame = 0; frame < 240 && !title.Field.HasControl; frame++) await Frames(1);

            // The field as it stands under the U.M.N., for the picture the U.M.N. covers.
            await Capture(Path(outDir, $"umn-0-field-{place}.png"), "Field");

            // The mail the script delivered, and the U.M.N. the script asks for (Runtime.mailExec).
            title.Field.State.MailFlag((4 << 24) | mail);
            title.Field.MailRequested = true;
            for (int frame = 0; frame < 240 && !title.Session.FieldMenu.MailOpen; frame++) await Frames(1);
            if (!title.Session.FieldMenu.MailOpen) throw new InvalidOperationException("The U.M.N.'s mail screen did not open.");
            // The cube turns into its place and the windows slide in as the retail's tasks bring them. The mail
            // is written out every ten frames, so a frame of the longplay's can be matched against the same moment.
            for (int frame = 10; frame <= 150; frame += 10)
            {
                await Frames(10);
                await Capture(Path(outDir, $"umn-mail-{place}-f{frame}.png"), $"Mail {frame}");
            }
            GD.Print("UMN_DIAG mail: " + title.Field.UmnDiagnostic() + " camera=" + title.Field.Presentation?.CameraEye + " target=" + title.Field.Presentation?.CameraTarget
                + " umn_eye=" + title.Session.FieldMenu.UmnEye + " umn_turn=" + title.Session.FieldMenu.UmnTurn
                + " rabbit_at=" + title.Session.FieldMenu.RabbitAt + " rabbit_size=" + title.Session.FieldMenu.RabbitSize + " rabbit_turn=" + title.Session.FieldMenu.RabbitTurn);

            // The folder's list, as the cross on the mail opens it.
            Press("ps_cross");
            for (int frame = 0; frame < 120 && !title.Session.FieldMenu.Talking; frame++) await Frames(1);
            if (!title.Session.FieldMenu.Talking) throw new InvalidOperationException("The Procurator's talk did not start.");
            // The talk's close-ups open from nothing, sliding out to their own size; the frames are written out
            // every ten frames from the talk's start, so a frame of the longplay's can be matched against the same moment.
            for (int frame = 10; frame <= 220; frame += 10)
            {
                await Frames(10);
                await Capture(Path(outDir, $"umn-talk-{place}-f{frame}.png"), $"Talk {frame}");
            }
            GD.Print("UMN_DIAG talk: " + title.Field.UmnDiagnostic());
            GD.Print($"UMN_PANELS: rabbit={title.Session.FieldMenu.RabbitPanel} shion={title.Session.FieldMenu.ShionPanel} " +
                $"rabbit_at={title.Session.FieldMenu.RabbitAt} rabbit_size={title.Session.FieldMenu.RabbitSize} " +
                $"rabbit_turn={title.Session.FieldMenu.RabbitTurn} shion_shown={title.Session.FieldMenu.ShionShown}");

            GD.Print($"UMN_RENDER_OK: mail={mail} place={place} talking={title.Session.FieldMenu.Talking} " +
                $"panels={title.Session.FieldMenu.PanelsShown} out={outDir}");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PrintErr("UMN_RENDER_FAILED: " + error.ToString());
            GetTree().Quit(1);
        }
    }

    private static string Path(string directory, string name) => System.IO.Path.Combine(directory, name);

    private async Task Frames(int count)
    {
        for (int i = 0; i < count; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
    }

    private static void Press(string action)
    {
        Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = true });
        Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = false });
    }

    private async Task Capture(string path, string label)
    {
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using var image = GetViewport().GetTexture().GetImage();
        // An HDR 2D canvas holds linear light; the screen receives it sRGB-encoded, so the picture is read encoded.
        if (GetViewport().UseHdr2D)
            for (int y = 0; y < image.GetHeight(); y++)
                for (int x = 0; x < image.GetWidth(); x++)
                    image.SetPixel(x, y, image.GetPixel(x, y).LinearToSrgb());
        int lit = 0;
        for (int y = 0; y < image.GetHeight(); y += 4)
            for (int x = 0; x < image.GetWidth(); x += 4)
            {
                var colour = image.GetPixel(x, y);
                if (colour.R > 0.02f || colour.G > 0.02f || colour.B > 0.02f) lit++;
            }
        image.SavePng(path);
        GD.Print($"UMN_CAPTURE [{label}]: {image.GetWidth()}x{image.GetHeight()} sampled_lit={lit} file={path}");
        if (lit == 0) throw new InvalidOperationException($"{label} capture was completely black.");
    }
}
