// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Portable Xenosaga Episode III Title "Extra" menu over <see cref="IUIOverlay"/>:
/// HaKox (mg1) minigame, U.M.N. Database, Movie Theater (FMVs), and Realtime Cutscene Viewer.
/// </summary>
public sealed class ExtraMenuSession
{
    private static readonly Rgba32 Backdrop = new(8, 14, 30, 200);

    private readonly IUIOverlay? _overlay;
    private readonly RetailCatalog? _catalog;
    private bool _open;
    private string _status = "Select an Episode III Extra mode.";

    public bool IsOpen => _open;
    public event Action? HakoxRequested;
    public event Action? DatabaseRequested;
    public event Action<string>? MovieRequested;
    public event Action<string>? CutsceneRequested;
    public event Action? Closed;

    public ExtraMenuSession(IUIOverlay? overlay = null, RetailCatalog? catalog = null)
    {
        _overlay = overlay;
        _catalog = catalog;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open()
    {
        _open = true;
        _status = "Xenosaga Episode III — Extra Content";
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
        if (!_open) return;
        switch (actionId)
        {
            case "hakox": Close(); HakoxRequested?.Invoke(); break;
            case "database": Close(); DatabaseRequested?.Invoke(); break;
            case "movie_open": Close(); MovieRequested?.Invoke("s000300"); break;
            case "cutscene_open": Close(); CutsceneRequested?.Invoke("s000100"); break;
            case "close": Close(); break;
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_open) return;
        int mvCount = _catalog?.MovieViewerTitles().Length ?? 0;
        int dbCount = _catalog?.DatabaseEntries().Length ?? 0;
        string body =
            "HaKox (mg1): Retail puzzle minigame from Disc 1.\n"
            + $"U.M.N. Database: Browse {(dbCount > 0 ? $"{dbCount} retail" : "unlocked")} encyclopedia & Story Synopsis entries.\n"
            + $"Movie Theater: Replay CRI Sofdec FMVs ({(mvCount > 0 ? $"{mvCount} retail chapters" : "with synchronized subtitles")}).\n"
            + "Cutscene Viewer: Replay realtime 3D XEV / XEP events.";

        var buttons = new UIPanelButton[]
        {
            new("hakox", "HaKox (mg1)"),
            new("database", "U.M.N. Database"),
            new("movie_open", "Movie Theater (s000300)"),
            new("cutscene_open", "Cutscene Viewer (s000100)"),
            new("close", "Return to Title", false, true),
        };
        _overlay.Present(new UIPanelDocument("Xenosaga Episode III — Extra", body, _status, buttons, Backdrop, 620f));
    }
}
