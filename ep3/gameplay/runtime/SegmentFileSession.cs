// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>Portable Episode III Segment File (Decoders 1–18) tracker over <see cref="IUIOverlay"/>.</summary>
public sealed class SegmentFileSession
{
    private static readonly Rgba32 Backdrop = new(14, 12, 32, 195);

    private static readonly (int Id, string Location, string Reward)[] Segments =
    {
        (1, "Floating Landmass (Place 1010)", "Med Kit M x2 + 250 G"),
        (2, "Fifth Jerusalem — Vector HQ", "Ether Pack S x2 + 300 G"),
        (3, "Rennes-le-Chateau", "Revive DX x1 + 400 G"),
        (4, "Durandal Residential Area", "Vitality Ring"),
        (5, "Miltia — Old City", "F-GSHOT Type-B"),
        (6, "Abel's Ark", "Vector Plate"),
    };

    private readonly IUIOverlay? _overlay;
    private GameState? _state;
    private bool _open;
    private string _status = "";

    public bool IsOpen => _open;
    public event Action? Closed;

    public SegmentFileSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open(GameState state)
    {
        _state = state;
        _open = true;
        _status = $"Decoded Segments: {state.UnlockedSegments.Count} / {Segments.Length}";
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
        if (actionId.StartsWith("decode_", StringComparison.Ordinal) &&
            int.TryParse(actionId["decode_".Length..], out int segId))
        {
            if (!_state.UnlockedSegments.Contains(segId))
            {
                _state.UnlockSegment(segId);
                _state.Gold += 250;
                _state.AddItem("Med Kit M", 1);
                _status = $"Decoded Segment Address #{segId:D2}! Received 250 G & Med Kit M.";
            }
            else
            {
                _status = $"Segment Address #{segId:D2} is already unlocked.";
            }
            Refresh();
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        var lines = new List<string>();
        var buttons = new List<UIPanelButton>();
        foreach (var (id, loc, reward) in Segments)
        {
            bool unlocked = _state.UnlockedSegments.Contains(id);
            lines.Add($"#{id:D2}  [{(unlocked ? "OPEN" : "LOCK")}]  {loc} — {reward}");
            buttons.Add(new UIPanelButton($"decode_{id}", $"Decode #{id:D2}", unlocked));
        }
        buttons.Add(new UIPanelButton("close", "Back", false, true));

        _overlay.Present(new UIPanelDocument("Segment File", string.Join("\n", lines), _status, buttons.ToArray(), Backdrop, 660f));
    }
}
