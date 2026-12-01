// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Portable U.M.N. Area Travel / EVS Jump selector over <see cref="IUIOverlay"/> allowing players to travel
/// between verified installed retail 3D field places and trigger Story Boss encounters.
/// </summary>
public sealed class AreaTravelSession
{
    private static readonly Rgba32 Backdrop = new(8, 18, 38, 195);

    private static readonly (int PlaceId, string Label)[] Destinations =
    {
        (1010, "Place 1010 — Floating Landmass (E3_UMD01)"),
        (1020, "Place 1020 — U.M.N. Corridor (E3_UMD02)"),
        (1030, "Place 1030 — Simulation Sector (E3_UMD03)"),
        (2010, "Place 2010 — Fifth Jerusalem (E3_FIF01)"),
        (2020, "Place 2020 — Vector Industries (E3_FIF02)"),
        (3010, "Place 3010 — Durandal Deck (E3_DUR01)"),
    };

    private readonly IUIOverlay? _overlay;
    private RetailCatalog? _catalog;
    private GameState? _state;
    private bool _open;
    private string _status = "";

    public bool IsOpen => _open;
    public event Action<int>? DestinationSelected;
    public event Action<BattleEncounter>? BossSelected;
    public event Action? Closed;

    public AreaTravelSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open(GameState state, RetailCatalog? catalog = null)
    {
        _state = state;
        _catalog = catalog;
        _open = true;
        _status = $"Current Location: Place {state.CurrentPlaceId} • Disc {state.ActiveDisc}";
        Refresh();
    }

    public void Close()
    {
        _open = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void Execute(string actionId) => OnAction(actionId);

    private void OnAction(string actionId)
    {
        if (!_open || _state == null) return;
        if (actionId == "close") { Close(); return; }
        if (actionId.StartsWith("goto_", StringComparison.Ordinal) &&
            int.TryParse(actionId["goto_".Length..], out int placeId))
        {
            Close();
            DestinationSelected?.Invoke(placeId);
            return;
        }
        if (actionId.StartsWith("boss_", StringComparison.Ordinal) &&
            int.TryParse(actionId["boss_".Length..], out int bossIdx) &&
            bossIdx >= 0 && bossIdx < BattleRules.StoryBosses.Length)
        {
            Close();
            BossSelected?.Invoke(BattleRules.StoryBosses[bossIdx]);
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        var buttons = new List<UIPanelButton>();
        var lines = new List<string> { "U.M.N. EVS Destinations:" };
        foreach (var (placeId, label) in Destinations)
        {
            if (_catalog != null && _catalog.Place(placeId) is { } place)
            {
                string title = $"Place {place.Id} ({place.Map})";
                lines.Add($"  • {title}");
                buttons.Add(new UIPanelButton($"goto_{place.Id}", title, place.Id == _state.CurrentPlaceId));
            }
            else if (_catalog == null)
            {
                lines.Add($"  • {label}");
                buttons.Add(new UIPanelButton($"goto_{placeId}", $"Place {placeId}", placeId == _state.CurrentPlaceId));
            }
        }
        lines.Add("");
        lines.Add("Story Boss Encounters:");
        for (int i = 1; i < BattleRules.StoryBosses.Length; i++)
        {
            var b = BattleRules.StoryBosses[i];
            buttons.Add(new UIPanelButton($"boss_{i}", $"Boss: {b.Name}"));
        }
        buttons.Add(new UIPanelButton("close", "Back", false, true));

        _overlay.Present(new UIPanelDocument("U.M.N. Area Travel & EVS", string.Join("\n", lines), _status, buttons.ToArray(), Backdrop, 680f));
    }
}
