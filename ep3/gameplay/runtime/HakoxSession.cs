// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Text;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Portable HaKox (<c>mg1</c>) puzzle minigame session over <see cref="IUIOverlay"/>:
/// supports both default training grids and decoded retail <c>mg1/com/Stage/Stage_XXXX.BMP</c> layouts.
/// </summary>
public sealed class HakoxSession
{
    private static readonly Rgba32 Backdrop = new(12, 20, 36, 190);

    private readonly IUIOverlay? _overlay;
    private int _width, _height;
    private bool[,] _blocked = new bool[5, 4];
    private int _playerX, _playerY;
    private int _goalX, _goalY;
    private int _moves;
    private bool _active;
    private bool _cleared;
    private string _status = "";

    public bool Active => _active;
    public bool Cleared => _cleared;
    public int Moves => _moves;
    public event Action<bool>? Finished;

    public HakoxSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Start(int stageNumber = 1)
    {
        _width = 5;
        _height = 4;
        _blocked = new bool[_width, _height];
        _playerX = 0;
        _playerY = 0;
        _goalX = Math.Clamp(2 + (stageNumber % 3), 2, _width - 1);
        _goalY = Math.Clamp(1 + (stageNumber % 2), 1, _height - 1);
        _moves = 0;
        _cleared = false;
        _active = true;
        _status = $"HaKox Stage {stageNumber} — Reach the Goal [G]!";
        Refresh();
    }

    public void StartRetailStage(HakoxStageLayout layout)
    {
        _width = layout.Width;
        _height = layout.Height;
        _blocked = layout.Blocked;
        _playerX = layout.StartX;
        _playerY = layout.StartY;
        _goalX = layout.GoalX;
        _goalY = layout.GoalY;
        _moves = 0;
        _cleared = false;
        _active = true;
        _status = $"HaKox World {layout.WorldIndex + 1} Stage {layout.StageIndex + 1} (Retail BMP) — Reach [G]!";
        Refresh();
    }

    public void Execute(string actionId) => OnAction(actionId);

    private void OnAction(string actionId)
    {
        if (!_active) return;
        int dx = 0, dy = 0;
        switch (actionId)
        {
            case "up": dy = -1; break;
            case "down": dy = 1; break;
            case "left": dx = -1; break;
            case "right": dx = 1; break;
            case "quit":
                _active = false;
                _overlay?.Hide();
                Finished?.Invoke(_cleared);
                return;
            default:
                return;
        }

        int nx = Math.Clamp(_playerX + dx, 0, _width - 1);
        int ny = Math.Clamp(_playerY + dy, 0, _height - 1);
        if ((nx != _playerX || ny != _playerY) && !_blocked[nx, ny])
        {
            _playerX = nx;
            _playerY = ny;
            _moves++;
            if (_playerX == _goalX && _playerY == _goalY)
            {
                _cleared = true;
                _active = false;
                _overlay?.Hide();
                Finished?.Invoke(true);
                return;
            }
        }
        _status = $"Moves: {_moves} • Position ({_playerX},{_playerY}) -> Goal ({_goalX},{_goalY})";
        Refresh();
    }

    private void Refresh()
    {
        if (_overlay == null || !_active) return;
        var sb = new StringBuilder();
        for (int y = 0; y < _height; y++)
        {
            for (int x = 0; x < _width; x++)
            {
                if (x == _playerX && y == _playerY) sb.Append("[P]");
                else if (x == _goalX && y == _goalY) sb.Append("[G]");
                else if (_blocked[x, y]) sb.Append("[#]");
                else sb.Append("[.]");
            }
            sb.AppendLine();
        }

        var buttons = new UIPanelButton[]
        {
            new("up", "Up"),
            new("down", "Down"),
            new("left", "Left"),
            new("right", "Right", false, true),
            new("quit", "Exit HaKox"),
        };
        _overlay.Present(new UIPanelDocument("HaKox Minigame (mg1)", sb.ToString(), _status, buttons, Backdrop, 540f));
    }
}
