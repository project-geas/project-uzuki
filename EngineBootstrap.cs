// SPDX-License-Identifier: AGPL-3.0-only
using Wol.Engine;
using Wol.Engine.Host;
using Wol.Games.Saga.Runtime;

[assembly: WolGameApp(typeof(SagaApp))]

namespace Wol.Games.Saga;

/// <summary>
/// Minimal bootstrap autoload loaded first by the host so the engine's compiled scripts register
/// via its static constructor (after Godot's native bindings are initialized) before subsequent
/// engine autoloads and <c>startup.tscn</c> instantiate. Zero Godot references.
/// </summary>
public partial class EngineBootstrap : SceneManager
{
    static EngineBootstrap() => EngineRuntime.Initialize();
}
