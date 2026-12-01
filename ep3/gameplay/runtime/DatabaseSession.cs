// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>Portable Xenosaga Episode III U.M.N. Database viewer over <see cref="IUIOverlay"/>.</summary>
public sealed class DatabaseSession
{
    private static readonly Rgba32 Backdrop = new(8, 16, 34, 195);

    private static readonly (string Key, string Summary)[] LoreEntries =
    {
        ("Shion Uzuki", "Former Chief Engineer of Vector Industries KOS-MOS Project, now investigating Gnosis & U-TIC."),
        ("KOS-MOS", "Anti-Gnosis Battle Android developed by Vector Industries (Ver. 4 prototype)."),
        ("U.M.N.", "Unus Mundus Network — hyperspace information & transportation network spanning the Galaxy Federation."),
        ("Macrophage Interceptor", "Autonomous U.M.N. defense construct encountered inside the Floating Landmass simulation."),
        ("E.S. Levi", "Anti-Gnosis Vessel of Anima piloting frame deployed against hostile E.S. units."),
        ("T-elos", "Gynoid developed in secret as KOS-MOS's rival prototype."),
        ("Voyager", "Testament-aligned combatant hunting Ziggy across the U.M.N."),
        ("Margulis", "Supreme Commander of Ormus Knights and master of the blade."),
        ("Zarathustra", "Ancient eternal recurrence relic at the center of Michtam."),
    };

    private readonly IUIOverlay? _overlay;
    private readonly RetailCatalog? _catalog;
    private GameState? _state;
    private int _selectedIndex;
    private bool _synopsisMode;
    private bool _open;

    public bool IsOpen => _open;
    public int RetailEntryCount => _catalog?.DatabaseEntries().Length ?? 0;
    public int RetailSynopsisCount => _catalog?.SynopsisEntries().Length ?? 0;
    public event Action? Closed;

    public DatabaseSession(IUIOverlay? overlay = null, RetailCatalog? catalog = null)
    {
        _overlay = overlay;
        _catalog = catalog;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open(GameState state)
    {
        _state = state;
        _state.UnlockDatabaseEntry("Shion Uzuki");
        _state.UnlockDatabaseEntry("KOS-MOS");
        _state.UnlockDatabaseEntry("U.M.N.");
        _selectedIndex = 0;
        _synopsisMode = false;
        _open = true;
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
        int count = ActiveEntryCount();
        switch (actionId)
        {
            case "prev":
                if (count > 0) _selectedIndex = (_selectedIndex - 1 + count) % count;
                Refresh();
                break;
            case "next":
                if (count > 0) _selectedIndex = (_selectedIndex + 1) % count;
                Refresh();
                break;
            case "mode":
                _synopsisMode = !_synopsisMode;
                _selectedIndex = 0;
                Refresh();
                break;
            case "close":
                Close();
                break;
        }
    }

    private int ActiveEntryCount()
    {
        if (_synopsisMode)
            return _catalog?.SynopsisEntries().Length ?? 0;
        var retail = _catalog?.DatabaseEntries();
        if (retail is { Length: > 0 }) return retail.Length;
        return _state?.UnlockedDatabase.Count ?? 0;
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        string title = _synopsisMode ? "U.M.N. Story Synopsis" : "U.M.N. Database";
        string body;
        string status;
        int count = ActiveEntryCount();

        if (_synopsisMode)
        {
            var syn = _catalog?.SynopsisEntries() ?? Array.Empty<string>();
            status = $"Story Synopsis: {syn.Length} retail entries";
            if (syn.Length == 0) body = "No Story Synopsis entries available.";
            else
            {
                _selectedIndex = Math.Clamp(_selectedIndex, 0, syn.Length - 1);
                body = $"[{_selectedIndex + 1}/{syn.Length}]\n\n{syn[_selectedIndex]}";
            }
        }
        else
        {
            var retail = _catalog?.DatabaseEntries() ?? Array.Empty<string>();
            if (retail.Length > 0)
            {
                _selectedIndex = Math.Clamp(_selectedIndex, 0, retail.Length - 1);
                string entry = retail[_selectedIndex];
                if (entry.Length > 420) entry = entry[..420] + "...";
                body = $"[{_selectedIndex + 1}/{retail.Length}] Retail U.M.N. Archive\n\n{entry}";
                status = $"U.M.N. Archive: {retail.Length} retail entries  •  Field Unlocks: {_state.UnlockedDatabase.Count}";
            }
            else
            {
                var unlocked = _state.UnlockedDatabase.OrderBy(x => x, StringComparer.Ordinal).ToArray();
                status = $"Unlocked Entries: {unlocked.Length} / {LoreEntries.Length}";
                if (unlocked.Length == 0) body = "No U.M.N. Database entries unlocked yet.";
                else
                {
                    _selectedIndex = Math.Clamp(_selectedIndex, 0, unlocked.Length - 1);
                    string current = unlocked[_selectedIndex];
                    string desc = LoreEntries.FirstOrDefault(e => e.Key == current).Summary
                        ?? "Recorded combat / field intelligence entry in the U.M.N. archive.";
                    body = $"[{_selectedIndex + 1}/{unlocked.Length}] {current}\n\n{desc}\n\nAll Unlocked: "
                        + string.Join(", ", unlocked);
                }
            }
        }

        var buttons = new UIPanelButton[]
        {
            new("prev", "Previous Entry", count <= 1),
            new("next", "Next Entry", count <= 1),
            new("mode", _synopsisMode ? "Switch to Database" : "Story Synopsis", RetailSynopsisCount == 0),
            new("close", "Back", false, true),
        };
        _overlay.Present(new UIPanelDocument(title, body, status, buttons, Backdrop, 660f));
    }
}
