// SPDX-License-Identifier: AGPL-3.0-only
using System.Collections.Generic;

namespace Wol.Games.Saga3.Runtime;

/// <summary>A field place installed from <c>cf/NNNN.t</c> and its translated <c>cf/us/NNNN.sb</c> stage script.</summary>
public sealed class FieldPlace
{
    public int Id { get; init; }
    public string Map { get; init; } = "";
    public string MapFlags { get; init; } = "";
    public string ScriptAsset { get; init; } = "";
    public IReadOnlyList<string> Enemies { get; init; } = System.Array.Empty<string>();
    public IReadOnlyList<string> Models { get; init; } = System.Array.Empty<string>();
    public IReadOnlyList<string> Effects { get; init; } = System.Array.Empty<string>();
    public IReadOnlyList<string> MapSounds { get; init; } = System.Array.Empty<string>();
}
