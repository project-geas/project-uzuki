// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Wol.Engine;
using Wol.Engine.Install;
using Wol.Games.Saga3.Installation;
using Wol.Games.Saga3.Runtime;

namespace Wol.Games.Saga3.Scenes.Startup;

/// <summary>
/// First run: the player installs from their own US Xenosaga Episode III Disc 1 (SLUS-21389) and Disc 2 (SLUS-21417).
/// Without a verified installation the game does not start.
/// <c>--install-disc=DISC1 --install-disc2=DISC2</c> installs headlessly and exits.
/// </summary>
public partial class Startup : Control
{
    public const string TitleScene = "res://scenes/title/title.tscn";

    private RetailContent _content = null!;
    private Label _message = null!;
    private LineEdit _disc1Path = null!, _disc2Path = null!;
    private Button _choose1 = null!, _choose2 = null!, _install = null!;
    private FileDialog _picker = null!;
    private int _pickingDisc = 1;
    private Task<string>? _worker;

    public override void _Ready()
    {
        _content = GetNode<RetailContent>("/root/RetailContent");

        string cliDisc1 = "";
        string cliDisc2 = "";
        bool verifyPackage = false;
        foreach (string argument in OS.GetCmdlineUserArgs())
        {
            if (argument == "--verify-package") verifyPackage = true;
            else if (argument.StartsWith("--install-disc=", StringComparison.Ordinal)) cliDisc1 = argument["--install-disc=".Length..];
            else if (argument.StartsWith("--install-disc1=", StringComparison.Ordinal)) cliDisc1 = argument["--install-disc1=".Length..];
            else if (argument.StartsWith("--install-disc2=", StringComparison.Ordinal)) cliDisc2 = argument["--install-disc2=".Length..];
        }

        if (verifyPackage)
        {
            try
            {
                var gameplayAsm = typeof(GameState).Assembly;
                foreach (var dep in gameplayAsm.GetReferencedAssemblies())
                {
                    if (dep.Name is { } name && name.Contains("Godot", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Saga3.Gameplay references Godot assembly: {name}");
                }
                if (_content.Installed)
                    throw new InvalidOperationException("Exported package must not ship pre-installed disc content.");
                GD.Print("PACKAGE_OK");
                GetTree().Quit(0);
            }
            catch (Exception failure)
            {
                GD.PrintErr("PACKAGE_VERIFY_FAILED: " + failure);
                GetTree().Quit(1);
            }
            return;
        }

        if (cliDisc1.Length != 0 || cliDisc2.Length != 0)
        {
            string error;
            try
            {
                error = Install(cliDisc1, cliDisc2, message => GD.Print(message));
            }
            catch (Exception failure)
            {
                GD.PrintErr("INSTALL_FAILED: " + failure);
                GetTree().Quit(1);
                return;
            }
            if (error.Length != 0) GD.PrintErr("INSTALL_REJECTED: " + error);
            else GD.Print("INSTALL_OK: " + _content.GlobalRoot);
            GetTree().Quit(error.Length == 0 ? 0 : 1);
            return;
        }

        if (_content.Installed)
        {
            CallDeferred(MethodName.StartTitle);
            return;
        }

        BuildInstaller();
    }

    private void StartTitle() => _ = GetNode<SceneManager>("/root/SceneManager").ChangeScene(TitleScene);

    private void BuildInstaller()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(new ColorRect { Color = Colors.Black, AnchorRight = 1, AnchorBottom = 1 });
        var centre = new CenterContainer { AnchorRight = 1, AnchorBottom = 1 };
        AddChild(centre);

        var column = new VBoxContainer { CustomMinimumSize = new Vector2(760, 0) };
        column.AddThemeConstantOverride("separation", 16);
        centre.AddChild(column);

        column.AddChild(new Label
        {
            Text = "Xenosaga Episode III: Also sprach Zarathustra",
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        column.AddChild(new Label
        {
            Text = "This game runs only from your own copies of Xenosaga Episode III (US, Disc 1: SLUS-21389 & Disc 2: SLUS-21417).\n"
                + "Choose both disc images (ISO). Every file is checked against the retail digests and converted on this computer. "
                + "Nothing from the discs is included with this game.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        var row1 = new HBoxContainer();
        column.AddChild(row1);
        _disc1Path = new LineEdit { PlaceholderText = "Disc 1 image (SLUS-21389 ISO)", SizeFlagsHorizontal = SizeFlags.ExpandFill, Editable = false };
        row1.AddChild(_disc1Path);
        _choose1 = new Button { Text = "Choose Disc 1…" };
        row1.AddChild(_choose1);

        var row2 = new HBoxContainer();
        column.AddChild(row2);
        _disc2Path = new LineEdit { PlaceholderText = "Disc 2 image (SLUS-21417 ISO)", SizeFlagsHorizontal = SizeFlags.ExpandFill, Editable = false };
        row2.AddChild(_disc2Path);
        _choose2 = new Button { Text = "Choose Disc 2…" };
        row2.AddChild(_choose2);

        _install = new Button { Text = "Install from discs", Disabled = true };
        column.AddChild(_install);

        _message = new Label { Text = _content.Failure, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        column.AddChild(_message);

        _picker = new FileDialog
        {
            FileMode = FileDialog.FileModeEnum.OpenFile,
            Access = FileDialog.AccessEnum.Filesystem,
            Filters = new[] { "*.iso ; Disc image" },
            Title = "Choose your Xenosaga Episode III disc",
            UseNativeDialog = true,
        };
        AddChild(_picker);

        _choose1.Pressed += () => { _pickingDisc = 1; _picker.Title = "Choose Disc 1 (SLUS-21389)"; _picker.PopupCenteredRatio(0.75f); };
        _choose2.Pressed += () => { _pickingDisc = 2; _picker.Title = "Choose Disc 2 (SLUS-21417)"; _picker.PopupCenteredRatio(0.75f); };
        _picker.FileSelected += path =>
        {
            if (_pickingDisc == 1) _disc1Path.Text = path;
            else _disc2Path.Text = path;
            _install.Disabled = string.IsNullOrWhiteSpace(_disc1Path.Text) || string.IsNullOrWhiteSpace(_disc2Path.Text);
        };
        _install.Pressed += BeginInstall;
        _choose1.GrabFocus();
    }

    private void BeginInstall()
    {
        _install.Disabled = true;
        _choose1.Disabled = true;
        _choose2.Disabled = true;
        _message.Text = "Installing from your discs. This takes a moment…";
        string disc1 = _disc1Path.Text;
        string disc2 = _disc2Path.Text;
        _worker = Task.Run(() => Install(disc1, disc2, message => Callable.From(() => _message.Text = message).CallDeferred()));
    }

    public override void _Process(double delta)
    {
        if (_worker == null || !_worker.IsCompleted) return;
        string error = _worker.Result;
        _worker = null;
        if (error.Length != 0)
        {
            _message.Text = "Installation was not completed.\n\n" + error;
            _install.Disabled = false;
            _choose1.Disabled = false;
            _choose2.Disabled = false;
            return;
        }
        _content.Reload();
        if (!_content.Installed)
        {
            _message.Text = _content.Failure;
            _install.Disabled = false;
            _choose1.Disabled = false;
            _choose2.Disabled = false;
            return;
        }
        StartTitle();
    }

    private string Install(string disc1, string disc2, Action<string> progress)
    {
        try
        {
            var installation = new RetailInstallation(_content.GlobalRoot, GodotInstallHost.Instance);
            var manifest = installation.Install(disc1, disc2, progress);
            installation.RemoveStaleGenerations((string)manifest["content_dir"]!);
            _content.CallDeferred(RetailContent.MethodName.Reload);
            return "";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return error.Message;
        }
    }
}
