// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Engine-agnostic presentation port for translated Episode II and Episode III scene and field scripts
/// (<see cref="SceneScript"/>). Any host engine (Godot or a headless plain .NET test host) implements this
/// contract without exposing engine-specific types to the gameplay assembly.
/// </summary>
public interface ISceneHost
{
    /// <summary>Registers host-specific native handlers on the scene script before its flows start.</summary>
    void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives);

    /// <summary>Called when the script prints or clears a subtitle/message window.</summary>
    void OnMessageChanged(string message, int windowX, int windowY, int windowLines);

    /// <summary>Called when the script starts playing a pre-rendered movie.</summary>
    void OnMovieRequested(string movieName);

    /// <summary>Called when the script starts a streamed voice clip.</summary>
    void OnVoiceRequested(SceneStream stream);

    /// <summary>Called when the script finishes and requests a transition to another event or field place.</summary>
    void OnExitRequested(SceneExit exit);

    /// <summary>Reads a numeric game flag for conditional flow transitions.</summary>
    int ReadFlag(int flagId) => 0;
}
