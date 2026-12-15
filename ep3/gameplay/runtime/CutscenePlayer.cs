// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Numerics;
using Wol.Engine.Audio;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Saga.Installation;
using Wol.Games.Saga3.Installation;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Godot-free realtime cutscene timeline player for retail <c>evt/sNNNNNN.xev</c> events:
/// tracks frame progression at 30 fps, drives cinematic letterbox bars via <see cref="IScreenOverlay"/>,
/// updates synchronized <see cref="SubtitleScript"/> captions, and manages voice audio.
/// </summary>
public sealed class CutscenePlayer
{
    public const double FrameRate = 30.0;

    private static readonly OverlayQuad[] LetterboxQuads =
    {
        new(0, 0, 512, 42, Vector4.Zero, new Rgba32(0, 0, 0, 220)),
        new(0, 406, 512, 42, Vector4.Zero, new Rgba32(0, 0, 0, 220)),
    };

    private readonly RetailCatalog _catalog;
    private readonly IAudioHost? _audio;
    private readonly IScreenOverlay? _screen;
    private SubtitleScript? _subtitles;
    private double _elapsed;

    public bool Active { get; private set; }
    public CutsceneInfo Current { get; private set; }
    public RetailCutscenePackage? CurrentPackage { get; private set; }
    public int CurrentFrame => (int)(_elapsed * FrameRate);
    public string ActiveSubtitle => _subtitles?.TextAt(_elapsed) ?? "";
    public event Action<string>? Started;
    public event Action<string>? Finished;

    public CutscenePlayer(RetailCatalog catalog, IAudioHost? audio = null, IScreenOverlay? screen = null)
    {
        _catalog = catalog;
        _audio = audio;
        _screen = screen;
    }

    public bool Start(string cutsceneName)
    {
        if (!_catalog.Cutscenes.TryGetValue(cutsceneName, out var info))
            return false;
        Current = info;
        CurrentPackage = info.HasXep ? _catalog.ReadCutscenePackage(cutsceneName) : null;
        _subtitles = _catalog.Subtitles(cutsceneName);
        _elapsed = 0;
        Active = true;
        _screen?.SetDefocusQuads(512f, 448f, LetterboxQuads);
        Started?.Invoke(cutsceneName);
        return true;
    }

    public void Advance(double deltaSeconds)
    {
        if (!Active) return;
        _elapsed += Math.Max(0, deltaSeconds);
        if (CurrentFrame >= Current.Frames)
            Stop();
    }

    public void Skip() => Stop();

    public void Stop()
    {
        if (!Active) return;
        string finishedName = Current.Name;
        Active = false;
        CurrentPackage = null;
        _subtitles = null;
        _audio?.Stop("cutscene_voice");
        _screen?.ClearDefocusQuads();
        Finished?.Invoke(finishedName);
    }
}
