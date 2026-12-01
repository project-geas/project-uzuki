// SPDX-License-Identifier: AGPL-3.0-only
using Wol.Engine;
using Wol.Engine.Host;
using Wol.Games.Saga2.Runtime;

[assembly: WolGameApp(typeof(Saga2App))]

namespace Wol.Games.Saga2;

/// <summary>
/// Minimal bootstrap autoload loaded first by the host so the engine's compiled scripts register
/// via its static constructor before subsequent engine autoloads and <c>startup.tscn</c> instantiate. Zero Godot references.
/// </summary>
public partial class EngineBootstrap : SceneManager
{
    static EngineBootstrap() => EngineRuntime.Initialize();
}
