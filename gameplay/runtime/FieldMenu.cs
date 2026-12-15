// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// The field's menu: the choices it offers, the one the cursor is on and the one the player made.
/// </summary>
/// <remarks>
/// The retail's menu takes an item as a piece of text and makes a choice of every line of it, so a piece of text
/// with a line break in it offers two choices. The player browses the choices and makes one, and the menu ends when
/// the player has made one. The script reads the choice with <c>Menu.getSelected</c>, which gives the choice under
/// the cursor while the menu is open and the choice the player made once it has ended.
/// </remarks>
public sealed class FieldMenu
{
    /// <summary>The retail's menu opens where the retail's own window system puts it (TMENU_create: 48, 64).</summary>
    public const float DefaultX = 48f, DefaultY = 64f;

    private readonly List<string> _items = new();

    /// <summary>The choices the menu offers.</summary>
    public IReadOnlyList<string> Items => _items;

    /// <summary>The choice the cursor is on, counted from zero; minus one when the menu has ended.</summary>
    public int Cursor { get; private set; } = -1;

    /// <summary>The choice the player made, counted from zero; minus one when they have made none.</summary>
    public int Selected { get; private set; } = -1;

    /// <summary>Whether the player has made a choice and the menu has ended.</summary>
    public bool Ended { get; private set; }

    /// <summary>Whether the menu is visible (<c>Menu.setVisible</c>).</summary>
    public bool Visible { get; set; } = true;

    /// <summary>
    /// Whether the menu stands beside the character the player is talking to (TMENU_init's flag 0x40, which
    /// TW_setPos follows); a place the script gives it (<c>Menu.setLocation</c>) holds it there instead.
    /// </summary>
    public bool Follows { get; set; } = true;

    /// <summary>Where the menu draws its choices, as the retail's menu names the place.</summary>
    public float X { get; set; } = DefaultX;

    /// <summary>Where the menu draws its choices, as the retail's menu names the place.</summary>
    public float Y { get; set; } = DefaultY;

    /// <summary>
    /// Adds a choice: the retail takes a piece of text and makes a choice of every line of it.
    /// </summary>
    /// <param name="text">The text of the item.</param>
    public void Add(string text)
    {
        foreach (string line in text.Split('\n')) _items.Add(line);
        if (Cursor < 0) Cursor = 0;
    }

    /// <summary>
    /// Moves the cursor: the player browses the choices. The cursor stays among the choices the menu offers.
    /// </summary>
    /// <param name="delta">How far the cursor moves.</param>
    public void Move(int delta)
    {
        if (_items.Count == 0 || Ended) return;
        int cursor = Cursor < 0 ? 0 : Cursor + delta;
        // The cursor stays among the choices: it does not run off either end.
        if (cursor < 0) cursor = 0;
        if (cursor >= _items.Count) cursor = _items.Count - 1;
        Cursor = cursor;
    }

    /// <summary>The player makes the choice the cursor is on, and the menu ends.</summary>
    public void Choose()
    {
        if (_items.Count == 0 || Ended) return;
        Selected = Cursor < 0 ? 0 : Cursor;
        Cursor = -1;
        Ended = true;
    }

    /// <summary>
    /// The choice the menu holds, as the retail's own getter gives it: the choice under the cursor while the menu
    /// is open and the choice the player made once it has ended.
    /// </summary>
    public int GetSelected() => Cursor >= 0 ? Cursor : Selected;

    /// <summary>The cursor the script sets, as the retail's own setter sets it.</summary>
    /// <param name="cursor">The choice the cursor is on.</param>
    public void SetCursor(int cursor)
    {
        if (_items.Count == 0) return;
        if (cursor < 0) cursor = 0;
        if (cursor >= _items.Count) cursor = _items.Count - 1;
        Cursor = cursor;
    }
}
