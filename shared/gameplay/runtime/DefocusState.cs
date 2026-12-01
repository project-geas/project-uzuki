// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Display;
using Wol.Engine.Imaging;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// One resolved retail screen effect for a frame: covered picture area (512x448), look-canvas UV window, and RGBA tint.
/// </summary>
public readonly record struct DefocusEffect(float AreaX, float AreaY, float AreaWidth, float AreaHeight, Vector4 Window, Rgba32 Tint, int Kind = 0);

/// <summary>
/// Pure retail 16-slot screen-effect state machine (depth of field, colour washes, fading washes, and sprites over the
/// 512 x 448 PS2 look canvas), completely independent of any rendering backend.
/// </summary>
public sealed class DefocusState
{
    public const int SlotCount = 16;
    public const int NumberCount = 16;
    public const float PictureWidth = 512f, PictureHeight = 448f;
    private const int LookWidth = 0x2000, LookHeight = 0x1c00;
    private const int LookLeft = 0x6ff8, LookTop = 0x71f7;

    /// <summary>One slot of the retail's effects: its kind, its flag and its sixteen numbers.</summary>
    public sealed class Slot
    {
        public int Kind { get; set; }
        public bool Drawn { get; set; }
        public uint[] Numbers { get; } = new uint[NumberCount];
    }

    private readonly Slot[] _slots = new Slot[SlotCount];
    private readonly List<DefocusEffect> _frameEffects = new(SlotCount);
    private readonly List<OverlayQuad> _frameQuads = new(SlotCount);

    public DefocusState()
    {
        for (int i = 0; i < SlotCount; i++) _slots[i] = new Slot();
    }

    public IReadOnlyList<Slot> Slots => _slots;

    public bool Active
    {
        get
        {
            foreach (var slot in _slots) if (slot.Kind != 0) return true;
            return false;
        }
    }

    public void Set(int slot, int kind, int[]? numbers)
    {
        if (slot >= SlotCount) return;
        if (slot < 0)
        {
            for (int i = 0; i < SlotCount; i++) Finalize(i);
            return;
        }
        Finalize(slot);
        if (kind > 0) _slots[slot].Kind = kind;
        for (int i = 0; i < NumberCount; i++) _slots[slot].Numbers[i] = numbers is { } given && i < given.Length ? unchecked((uint)given[i]) : 0u;
    }

    public void Quick(int group, int preset, int p, int q)
    {
        if (group >= 4) return;
        int first = group * 4;
        for (int i = 0; i < 4; i++) Finalize(first + i);
        switch (preset)
        {
            case 1:
                _slots[first].Kind = 1;
                _slots[first + 1].Kind = 1;
                Write(first, 0, new uint[] { 0, 1, unchecked((uint)p), 0x40808080, unchecked((uint)q), 0, 0, 0 });
                Write(first, 8, new uint[8]);
                Write(first + 1, 0, new uint[] { 0, 1, unchecked((uint)p), 0x40808080, 0, unchecked((uint)q), 0 });
                break;
            case 2:
                _slots[first].Kind = 2;
                _slots[first + 1].Kind = 3;
                _slots[first + 2].Kind = 3;
                _slots[first + 3].Kind = 3;
                Write(first, 0, new uint[] { 0, unchecked((uint)p) });
                Write(first + 1, 0, new uint[] { 1, 0x40808080, unchecked((uint)q) });
                Write(first + 2, 0, new uint[] { 1, 0x40808080, 0, unchecked((uint)q) });
                Write(first + 3, 0, new uint[] { 1, 0x40808080, unchecked((uint)q), 0, unchecked((uint)q), unchecked((uint)q) });
                break;
            case 4:
                _slots[first].Kind = 1;
                Write(first, 0, new uint[] { 1, 1, unchecked((uint)p), 0x80808080 | (unchecked((uint)q) << 24) });
                break;
            case 5:
                _slots[first].Kind = 5;
                Write(first, 0, new uint[] { unchecked((uint)p), 0x80808080, 0, 0, (uint)PictureWidth, (uint)PictureHeight, 0, unchecked((uint)q) });
                break;
            case 6:
                _slots[first].Kind = 6;
                Write(first, 0, new uint[] { unchecked((uint)p), 0x80ffffff, 0, 0, (uint)PictureWidth, (uint)PictureHeight });
                break;
            case 9:
                _slots[first].Kind = 9;
                break;
            case 10:
                _slots[first].Kind = 10;
                Write(first, 0, new uint[] { unchecked((uint)q) << 24 });
                break;
        }
    }

    public void Number(int slot, int index, int value)
    {
        if (slot < 0 || slot >= SlotCount || index < 0 || index >= NumberCount) return;
        _slots[slot].Numbers[index] = unchecked((uint)value);
    }

    /// <summary>Advances fading washes by one frame and submits screen washes to a portable <see cref="IScreenOverlay"/>.</summary>
    public void Present(IScreenOverlay overlay)
    {
        Advance(_frameEffects);
        _frameQuads.Clear();
        for (int i = 0; i < _frameEffects.Count; i++)
        {
            var e = _frameEffects[i];
            // Skip PS2 Z-buffered backbuffer-offset DoF passes (Kind 1/3/4) while IScreenOverlay draws flat tinted quads;
            // keep full-screen colour washes and fades (Kind 5/6/10).
            if (e.Kind is 1 or 3 or 4) continue;
            _frameQuads.Add(new OverlayQuad(e.AreaX, e.AreaY, e.AreaWidth, e.AreaHeight, e.Window, e.Tint));
        }
        if (_frameQuads.Count == 0)
        {
            overlay.ClearDefocusQuads();
            return;
        }
        overlay.SetDefocusQuads(PictureWidth, PictureHeight, _frameQuads);
    }

    /// <summary>Advances fading washes by one frame and writes every active visual effect into <paramref name="results"/>.</summary>
    public void Advance(List<DefocusEffect> results)
    {
        results.Clear();
        for (int i = 0; i < SlotCount; i++)
        {
            var slot = _slots[i];
            if (slot.Kind == 0) continue;
            if (slot.Kind == 10 && !Fade(slot)) continue;
            if (EffectOf(slot, out var effect)) results.Add(effect);
        }
    }

    private static bool Fade(Slot slot)
    {
        uint[] numbers = slot.Numbers;
        if (!slot.Drawn)
        {
            numbers[5] = 0x80808080;
            slot.Drawn = true;
        }
        uint target = numbers[0], current = numbers[5];
        uint[] next = new uint[4];
        for (int i = 0; i < 4; i++)
        {
            byte want = (byte)(target >> (i * 8)), have = (byte)(current >> (i * 8));
            next[i] = have >= want ? (uint)(have - want) : 0u;
        }
        numbers[5] = next[0] | (next[1] << 8) | (next[2] << 16) | (next[3] << 24);
        unchecked
        {
            numbers[6] = (uint)((int)numbers[6] + (int)numbers[1]);
            numbers[7] = (uint)((int)numbers[7] + (int)numbers[2]);
            numbers[8] = (uint)((int)numbers[8] + (int)numbers[3]);
            numbers[9] = (uint)((int)numbers[9] + (int)numbers[4]);
        }
        if (next[3] != 0) return true;
        slot.Kind = 0;
        slot.Drawn = false;
        return false;
    }

    private static bool EffectOf(Slot slot, out DefocusEffect effect)
    {
        effect = default;
        uint[] numbers = slot.Numbers;
        switch (slot.Kind)
        {
            case 1:
            case 4:
                effect = new DefocusEffect(0, 0, PictureWidth, PictureHeight,
                    Window((int)numbers[4], (int)numbers[5], (int)numbers[6], (int)numbers[7], true),
                    Colour(numbers[3]), slot.Kind);
                return true;
            case 3:
            case 6:
                effect = new DefocusEffect(0, 0, PictureWidth, PictureHeight,
                    Window((int)numbers[2], (int)numbers[3], (int)numbers[4], (int)numbers[5], true),
                    Colour(numbers[1]), slot.Kind);
                return true;
            case 5:
                effect = new DefocusEffect(numbers[2], numbers[3], numbers[4], numbers[5],
                    Window((int)numbers[2], (int)numbers[3], (int)numbers[4], (int)numbers[5], false),
                    Colour(numbers[1]), slot.Kind);
                return true;
            case 10:
                effect = new DefocusEffect(0, 0, PictureWidth, PictureHeight,
                    Window((int)numbers[6], (int)numbers[8], (int)numbers[7], (int)numbers[9], true),
                    Colour(numbers[5]), slot.Kind);
                return true;
        }
        return false;
    }

    private static Vector4 Window(int left, int top, int width, int height, bool whole)
    {
        int u0 = LookLeft + left * 16;
        int v0 = LookTop + top * 16;
        int u1 = whole ? LookLeft + LookWidth + (left + width) * 16 : u0 + width * 16;
        int v1 = whole ? LookTop + LookHeight + (top + height) * 16 : v0 + height * 16;
        return new Vector4((u0 - LookLeft) / (float)LookWidth, (v0 - LookTop) / (float)LookHeight,
            (u1 - LookLeft) / (float)LookWidth, (v1 - LookTop) / (float)LookHeight);
    }

    private static Rgba32 Colour(uint value) => new((byte)(value & 0xff), (byte)((value >> 8) & 0xff),
        (byte)((value >> 16) & 0xff), (byte)((value >> 24) & 0xff));

    private void Finalize(int slot)
    {
        _slots[slot].Kind = 0;
        _slots[slot].Drawn = false;
    }

    private void Write(int slot, int first, uint[] numbers)
    {
        for (int i = 0; i < numbers.Length; i++) _slots[slot].Numbers[first + i] = numbers[i];
    }
}
