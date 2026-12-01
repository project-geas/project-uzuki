// SPDX-License-Identifier: AGPL-3.0-only
using Godot;
using Wol.Engine.Controls;
using Wol.Engine.Display;

namespace Wol.Games.Saga3.Scenes;

/// <summary>
/// The settings window opened by the title's Settings item: the shared graphics panel and the shared controls panel
/// for the PlayStation 2 pad's buttons. Graphics are saved when it closes, controls as they change.
/// </summary>
public sealed partial class SettingsDialog : AcceptDialog
{
    private DisplaySettings _display = null!;
    private GraphicsSettings _graphics = null!;
    private TabContainer _tabs = null!;

    public override void _Ready()
    {
        _display = GetNode<DisplaySettings>("/root/DisplaySettings");
        Title = "Settings";
        OkButtonText = "Close";
        Exclusive = true;
        _tabs = new TabContainer { Name = "Tabs", CustomMinimumSize = new Vector2(780, 560) };
        AddChild(_tabs);

        var scroll = new ScrollContainer { Name = "General", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _tabs.AddChild(scroll);
        var options = new VBoxContainer { Name = "Options", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        options.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(options);
        options.AddChild(new Label { Text = "Display and graphics" });

        _graphics = GD.Load<PackedScene>("res://addons/wol_engine/runtime/display/graphics_settings.tscn").Instantiate<GraphicsSettings>();
        _graphics.Name = "Graphics";
        _graphics.OriginalFrameRate = 30;
        options.AddChild(_graphics);
        options.AddChild(new Label
        {
            Text = "Fullscreen uses the display's native resolution. The title and movies keep their 4:3.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        var controlsScroll = new ScrollContainer { Name = "Controls", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _tabs.AddChild(controlsScroll);
        controlsScroll.AddChild(new ControlsSettings
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Name = "Controls",
            Actions = new[] { "ps_up", "ps_down", "ps_left", "ps_right", "ps_circle", "ps_cross", "ps_triangle", "ps_square", "ps_l1", "ps_r1", "ps_l2", "ps_r2", "ps_r3", "ps_start", "ps_select" },
            Labels = new[] { "Up", "Down", "Left", "Right", "○ Circle", "× Cross", "△ Triangle", "□ Square", "L1", "R1", "L2", "R2", "R3", "Start", "Select" },
        });

        VisibilityChanged += () =>
        {
            if (!Visible) _display.SavePreferences();
        };
    }

    public void Open()
    {
        _graphics.Refresh();
        PopupCentered();
        _tabs.CurrentTab = 0;
        GetNode<Control>("Tabs/General/Options/Graphics/Fullscreen").GrabFocus();
    }
}
