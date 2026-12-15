// SPDX-License-Identifier: AGPL-3.0-only
using Wol.Engine.World;

namespace Wol.Games.Saga.Runtime;

/// <summary>
/// Makes the realtime scene the game presents. The game's composition root names the engine its scenes are drawn with;
/// the scenes themselves hold only the contract, so an engine that answers the same contract can take its place.
/// </summary>
/// <param name="name">The name the scene is given in the game's tree.</param>
public delegate IFieldPresentation PresentationFactory(string name);
