// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;

namespace Wol.Games.Saga2.Runtime;

/// <summary>
/// Engine-agnostic presentation port for Saga2's translated scene and field scripts (<see cref="SceneScript"/>).
/// Maintains the exact same interface contract as Saga's and Saga3's <c>ISceneHost</c>, so any host engine
/// (Godot or a headless plain .NET test host) implements this contract without exposing engine-specific types to
/// <c>Saga2.Gameplay</c>.
/// </summary>
public interface ISceneHost
{
    /// <summary>Registers host-specific native bindings (stage, camera, lighting, effects, audio) on the script.</summary>
    void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives);

    /// <summary>Called when the script starts a movie.</summary>
    void OnMovieRequested(string movieName);

    /// <summary>Called when the script starts a streamed voice track.</summary>
    void OnVoiceRequested(SceneStream stream);

    /// <summary>Called when the script prints or clears subtitle/dialogue text.</summary>
    void OnMessageChanged(string message, int windowX, int windowY, int windowLines);

    /// <summary>Called when the script finishes and requests a transition to another event or field place.</summary>
    void OnExitRequested(SceneExit exit);
    int ReadFlag(int flagId) => 0;
}
