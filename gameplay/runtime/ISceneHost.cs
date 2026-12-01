// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Engine-agnostic presentation port for Saga's translated scene and field scripts (<see cref="SceneScript"/>).
/// Any host engine (Godot or a headless plain .NET test host) implements this contract without exposing
/// engine-specific types to <c>Saga.Gameplay</c>.
/// </summary>
public interface ISceneHost
{
    /// <summary>Registers host-specific native bindings (stage, camera, lighting, effects, audio) on the script.</summary>
    void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives);

    /// <summary>Called when the script starts a movie (<c>Runtime.mpeg2</c>).</summary>
    void OnMovieRequested(string movieName);

    /// <summary>Called when the script starts a streamed voice track (<c>Sound.streamPlay</c>).</summary>
    void OnVoiceRequested(SceneStream stream);

    /// <summary>Called when the script prints or clears subtitle text (<c>Window.print</c> / <c>Window.clear</c>).</summary>
    void OnMessageChanged(string message, int windowX, int windowY, int windowLines);

    /// <summary>Called when the script finishes and requests a transition to another event or field place.</summary>
    void OnExitRequested(SceneExit exit);
}
