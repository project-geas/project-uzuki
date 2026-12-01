// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Numerics;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Godot-free state machine and particle simulation for the Xenosaga Episode I title screen.
/// Preserves the retail 32-particle PRNG (<c>particle_reset</c>), fade curve, idle attract timer,
/// and 3-item title menu (New Game, Continue, Settings).
/// </summary>
public sealed class TitleAttractState
{
    public const int ParticleCount = 256;
    public const int ItemCount = 3;
    public const int SettingsItem = 2;
    public const int FadeStart = 0x80;
    public const int FadeStep = 4;
    public const int IdleFrames = 600;
    public const int MoveLockout = 4;

    public enum StepResult { None, AttractTimeout, ConfirmSettings, ConfirmNewGame, ConfirmContinue, Moved }

    private readonly ushort[] _x = new ushort[ParticleCount];
    private readonly short[] _y = new short[ParticleCount];
    private readonly ushort[] _dx = new ushort[ParticleCount];
    private readonly short[] _dy = new short[ParticleCount];
    private readonly ushort[] _size = new ushort[ParticleCount];
    private readonly int[] _alpha = new int[ParticleCount];
    private readonly Vector2[] _drawn = new Vector2[ParticleCount];
    private ulong _random;
    private int _idle;
    private int _lockout;
    private int _tick;
    private int _move;
    private bool _pressed;

    public int Selected { get; private set; }
    public int Fade { get; private set; }
    public ReadOnlySpan<Vector2> DrawnPositions => _drawn;
    public ReadOnlySpan<ushort> Sizes => _size;
    public ReadOnlySpan<int> Alphas => _alpha;

    public void Start()
    {
        Selected = 0;
        _idle = IdleFrames;
        _lockout = MoveLockout;
        Fade = FadeStart;
        _tick = 0;
        _move = 0;
        _pressed = false;
        for (int i = 0; i < ParticleCount; i++) ResetParticle(i);
    }

    public void QueueMove(int delta) => _move = delta;
    public void QueueConfirm() => _pressed = true;
    public void ResetIdleAndLockout() { _idle = IdleFrames; _lockout = MoveLockout; }

    public StepResult StepFrame()
    {
        // A retail frame is two vertical blanks.
        if (++_tick % 2 != 0) return StepResult.None;
        if (--_idle <= 0) return StepResult.AttractTimeout;

        bool confirm = false;
        if (_lockout > 0) _lockout--;
        else if (Fade == 0) confirm = _pressed;
        _pressed = false;

        if (confirm)
        {
            if (Selected == SettingsItem)
            {
                ResetIdleAndLockout();
                return StepResult.ConfirmSettings;
            }
            return Selected == 0 ? StepResult.ConfirmNewGame : StepResult.ConfirmContinue;
        }

        int move = _move;
        _move = 0;
        var result = StepResult.None;
        if ((move < 0 && Selected > 0) || (move > 0 && Selected < ItemCount - 1))
        {
            Selected += move;
            _idle = IdleFrames;
            _lockout = Math.Max(_lockout, MoveLockout);
            result = StepResult.Moved;
        }

        if (Fade > 0) Fade = Math.Max(0, Fade - FadeStep);
        for (int i = 0; i < ParticleCount; i++)
        {
            _alpha[i] = (Random() & 0xf) + 1;
            _drawn[i] = new Vector2(_x[i] / 16f, _y[i] / 16f);
            _x[i] = (ushort)(_x[i] + _dx[i]);
            _y[i] = (short)(_y[i] + _dy[i]);
            if (_x[i] >= 0x2001 || _y[i] < 0 || _y[i] > 0x1c00) ResetParticle(i);
        }
        return result;
    }

    private int Random()
    {
        _random = _random * 0x41c64e6d + 0x3039;
        return (int)(_random >> 16) & 0x7fff;
    }

    private void ResetParticle(int i)
    {
        int speed;
        if ((i & 1) != 0)
        {
            _x[i] = (ushort)(0x1a00 + (Random() & 0x7ff));
            speed = 8 + (Random() & 0x7f);
            _dx[i] = (ushort)speed;
        }
        else
        {
            _x[i] = (ushort)(0xfe00 + (Random() & 0x7ff));
            speed = 8 + (Random() & 0x7f);
            _dx[i] = (ushort)-speed;
        }
        int y = Random() & 0x1fff;
        _y[i] = (short)y;
        _dy[i] = (short)((y - 0xe00) / 512 * speed / 16);
        _size[i] = (ushort)(0x10 + (Random() & 0x3f));
    }
}
