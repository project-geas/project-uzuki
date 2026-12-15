// SPDX-License-Identifier: AGPL-3.0-only
using System;

namespace Wol.Games.Saga2.Runtime;

/// <summary>An installed field place indexed from <c>cf/cfNNNN.txt</c> and paired with its translated <c>cf/scNNNN.sb</c> flow.</summary>
public sealed class FieldPlace
{
    public int Id { get; init; }
    public string Map { get; init; } = "";
    public string Bgm { get; init; } = "";
    public string ScriptAsset { get; init; } = "";
    public string[] Actors { get; init; } = Array.Empty<string>();
    public string[] Objects { get; init; } = Array.Empty<string>();
    public string[] Effects { get; init; } = Array.Empty<string>();
    public string[] MapSounds { get; init; } = Array.Empty<string>();
}
