// SPDX-License-Identifier: AGPL-3.0-only
using System.Runtime.CompilerServices;
using Wol.Engine;
using Wol.Engine.Host;
using Wol.Games.Saga.Runtime;

[assembly: WolGameApp(typeof(SagaApp))]

namespace Wol.Games.Saga;

/// <summary>
/// Minimal module-initializer anchor loaded first by the host so the engine's compiled scripts register
/// before engine autoloads and <c>startup.tscn</c> instantiate. Zero Godot references.
/// </summary>
public partial class EngineBootstrap : SceneManager
{
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init() => EngineRuntime.Initialize();
}
