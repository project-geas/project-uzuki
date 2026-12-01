// SPDX-License-Identifier: AGPL-3.0-only
namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Shared PlayStation 2 controller bindings and virtual display defaults used by all three Xenosaga episodes.
/// </summary>
public static class SagaAppDefaults
{
    public const int VirtualWidth = 512;
    public const int VirtualHeight = 448;
    public const int OriginalFrameRate = 30;
    public const string FileFilter = "*.iso ; Disc image";
    public const string SettingsFooterNote = "Fullscreen uses the display's native resolution. The title and movies keep their 4:3.";

    public static readonly string[] ControlActions =
    {
        "ps_up", "ps_down", "ps_left", "ps_right",
        "ps_circle", "ps_cross", "ps_triangle", "ps_square",
        "ps_l1", "ps_r1", "ps_l2", "ps_r2", "ps_r3", "ps_start", "ps_select",
    };

    public static readonly string[] ControlLabels =
    {
        "Up", "Down", "Left", "Right",
        "○ Circle", "× Cross", "△ Triangle", "□ Square",
        "L1", "R1", "L2", "R2", "R3", "Start", "Select",
    };
}
