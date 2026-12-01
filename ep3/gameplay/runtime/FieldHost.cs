// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Wol.Engine.Audio;
using Wol.Games.Saga.Runtime;
using Wol.Games.Saga3.Installation;

namespace Wol.Games.Saga3.Runtime;

/// <summary>
/// Portable <see cref="ISceneHost"/> implementation for Episode III field scripts (<c>cf/us/*.sb</c>):
/// binds common <c>runtime.*</c>, <c>sound.*</c>, <c>talk.*</c>, <c>fade.*</c>, <c>cam.*</c>, <c>seg.*</c>,
/// <c>objx.*</c>, and <c>database.*</c> syscalls onto <see cref="GameState"/>, <see cref="RetailCatalog"/>, and
/// <see cref="IAudioHost"/> with zero Godot dependencies.
/// </summary>
public sealed class FieldHost : ISceneHost
{
    private readonly GameState _state;
    private readonly RetailCatalog _catalog;
    private readonly IAudioHost? _audio;
    private readonly Action<string>? _onMessage;
    private readonly Action<SceneExit>? _onExit;

    public string CurrentBgm { get; private set; } = "";
    public int FadeAlpha { get; private set; }
    public FieldWindow Window { get; } = new();
    public DefocusState Defocus { get; } = new();
    public Dictionary<int, FieldActor> Actors { get; } = new();
    public List<string> BoundCalls { get; } = new();

    public FieldHost(
        GameState state,
        RetailCatalog catalog,
        IAudioHost? audio = null,
        Action<string>? onMessage = null,
        Action<SceneExit>? onExit = null)
    {
        _state = state;
        _catalog = catalog;
        _audio = audio;
        _onMessage = onMessage;
        _onExit = onExit;
    }

    public void BindNatives(IDictionary<string, Action<SceneScript, NativeCall>> natives)
    {
        natives["xeno/util/Runtime.setDefocus(II[I)V"] = (_, call) => Defocus.Set(call.Ints[0], call.Ints[1], call.References[0] as int[]);
        natives["xeno/util/Runtime.setDefocusQuick(IIII)V"] = (_, call) => Defocus.Quick(call.Ints[0], call.Ints[1], call.Ints[2], call.Ints[3]);
        natives["xeno/util/Runtime.setDefocusParam(III)V"] = (_, call) => Defocus.Number(call.Ints[0], call.Ints[1], call.Ints[2]);
        natives["runtime.getNumber"] = (_, call) => call.Int = _state.GetFlag(call.Ints[0]);
        natives["runtime.setNumber"] = (_, call) =>
        {
            _state.SetFlag(call.Ints[0], call.Ints[1]);
            BoundCalls.Add($"runtime.setNumber({call.Ints[0]},{call.Ints[1]})");
        };
        natives["runtime.getFlag"] = (_, call) => call.Int = _state.GetFlag(call.Ints[0]);
        natives["runtime.setFlag"] = (_, call) =>
        {
            _state.SetFlag(call.Ints[0], call.Ints[1]);
            BoundCalls.Add($"runtime.setFlag({call.Ints[0]},{call.Ints[1]})");
        };
        natives["runtime.getSceneFlag"] = (_, call) => call.Int = _state.GetFlag(10000 + call.Ints[0]);
        natives["runtime.getSysParam"] = (_, call) => call.Int = call.Ints[0] == 2 ? _state.ActiveDisc : 0;
        natives["runtime.setPos"] = (_, call) => BoundCalls.Add($"runtime.setPos({call.Ints[0]})");
        natives["runtime.setPcSpeed"] = (_, call) => BoundCalls.Add($"runtime.setPcSpeed({call.Ints[0]})");
        natives["runtime.setIntermis"] = (_, call) => BoundCalls.Add($"runtime.setIntermis({call.Ints[0]})");
        natives["runtime.kisekae"] = (_, call) => BoundCalls.Add($"runtime.kisekae({call.Ints[0]})");
        natives["runtime.setDoorParam"] = (_, call) => BoundCalls.Add($"runtime.setDoorParam({call.Ints[0]})");
        natives["runtime.setDoorAttr"] = (_, call) => BoundCalls.Add($"runtime.setDoorAttr({call.Ints[0]})");
        natives["sound.bgm"] = (_, call) =>
        {
            string track = call.References[0] as string ?? "";
            CurrentBgm = track;
            BoundCalls.Add($"sound.bgm({track})");
            if (_audio != null && track.Length > 0)
                _catalog.PlaySet0Audio(_audio, "bgm", $"snd/adx/{track}.adx", volumeDb: -6f);
        };
        natives["bat.bgm"] = (_, call) =>
        {
            string track = call.References[0] as string ?? "";
            CurrentBgm = track;
            BoundCalls.Add($"bat.bgm({track})");
            if (_audio != null && track.Length > 0)
                _catalog.PlaySet0Audio(_audio, "bgm_battle", $"snd/adx/{track}.adx", volumeDb: -6f);
        };
        natives["bat.mapAngle"] = (_, call) => BoundCalls.Add($"bat.mapAngle({call.Ints[0]},{call.Ints[1]})");
        natives["sound.se"] = (_, call) =>
        {
            BoundCalls.Add($"sound.se({call.Ints[0]})");
            if (_audio != null) _catalog.PlayInstalledAudio(_audio, "field_se", "se_confirm");
        };
        natives["fade.in"] = (_, call) => { FadeAlpha = 0; BoundCalls.Add($"fade.in({call.Ints[0]})"); };
        natives["fade.out"] = (_, call) => { FadeAlpha = 255; BoundCalls.Add($"fade.out({call.Ints[0]})"); };
        natives["seg.getAddrOn"] = (_, call) => call.Int = _state.UnlockedSegments.Contains(call.Ints[0]) ? 1 : _state.GetFlag(call.Ints[0]);
        natives["seg.setAddrOn"] = (_, call) =>
        {
            _state.UnlockSegment(call.Ints[0]);
            BoundCalls.Add($"seg.setAddrOn({call.Ints[0]})");
        };
        natives["item.add"] = (_, call) =>
        {
            string itemName = call.References[0] as string ?? $"Item #{call.Ints[0]}";
            _state.AddItem(itemName, Math.Max(1, call.Ints[1]));
            BoundCalls.Add($"item.add({itemName})");
        };
        natives["money.add"] = (_, call) =>
        {
            _state.Gold = Math.Max(0, _state.Gold + call.Ints[0]);
            BoundCalls.Add($"money.add({call.Ints[0]})");
        };
        natives["mm.ptIn"] = (_, call) => BoundCalls.Add($"mm.ptIn({call.Ints[0]})");
        natives["mm.ptOut"] = (_, call) => BoundCalls.Add($"mm.ptOut({call.Ints[0]})");
        natives["mm.ptInTo"] = (_, call) => BoundCalls.Add($"mm.ptInTo({call.Ints[0]})");
        natives["mm.ptSetGuest"] = (_, call) => BoundCalls.Add($"mm.ptSetGuest({call.Ints[0]})");
        natives["mm.ptChangeMode"] = (_, call) => BoundCalls.Add($"mm.ptChangeMode({call.Ints[0]})");
        natives["objx.setAttr"] = (_, call) =>
        {
            if (!Actors.TryGetValue(call.Ints[0], out var actor))
                Actors[call.Ints[0]] = actor = new FieldActor { Id = call.Ints[0] };
            actor.Flags = call.Ints[1];
            BoundCalls.Add($"objx.setAttr({call.Ints[0]})");
        };
        natives["objx.getParam"] = (_, call) => call.Int = Actors.TryGetValue(call.Ints[0], out var actor) ? actor.Flags : 0;
        natives["objx.setParam"] = (_, call) => BoundCalls.Add($"objx.setParam({call.Ints[0]})");
        natives["objx.delete"] = (_, call) => { Actors.Remove(call.Ints[0]); BoundCalls.Add($"objx.delete({call.Ints[0]})"); };
        natives["objx.move"] = (_, call) => BoundCalls.Add($"objx.move({call.Ints[0]})");
        natives["objx.scale"] = (_, call) => BoundCalls.Add($"objx.scale({call.Ints[0]})");
        natives["objx.transparent"] = (_, call) => BoundCalls.Add($"objx.transparent({call.Ints[0]})");
        natives["objx.setPos"] = (_, call) =>
        {
            if (!Actors.TryGetValue(call.Ints[0], out var actor))
                Actors[call.Ints[0]] = actor = new FieldActor { Id = call.Ints[0] };
            actor.Position = new System.Numerics.Vector3(call.Ints[1] * 0.01f, call.Ints[2] * 0.01f, call.Ints[3] * 0.01f);
            BoundCalls.Add($"objx.setPos({call.Ints[0]})");
        };
        natives["talk.Msg"] = (_, call) =>
        {
            string raw = call.References[0] as string ?? $"Message #{call.Ints[0]}";
            string formatted = FormatRetailMessage(raw);
            Window.Clear();
            OnMessageChanged(formatted, 16, 320, 3);
            BoundCalls.Add($"talk.Msg({call.Ints[0]})");
        };
        natives["cam.set"] = (_, call) => BoundCalls.Add($"cam.set({call.Ints[0]})");
        natives["cam.Start"] = (_, call) => BoundCalls.Add($"cam.Start({call.Ints[0]})");
        natives["cam.Pers"] = (_, call) => BoundCalls.Add($"cam.Pers({call.Ints[0]})");
        natives["cam.Front"] = (_, call) => BoundCalls.Add($"cam.Front({call.Ints[0]})");
        natives["cam.Exit"] = (_, call) => BoundCalls.Add($"cam.Exit({call.Ints[0]})");
        natives["cam.Act"] = (_, call) => BoundCalls.Add($"cam.Act({call.Ints[0]})");
        natives["cfmap.setAnimSpeed"] = (_, call) => BoundCalls.Add($"cfmap.setAnimSpeed({call.Ints[0]})");
        natives["cfmap.setAnimFrame"] = (_, call) => BoundCalls.Add($"cfmap.setAnimFrame({call.Ints[0]})");
        natives["cfmap.setLight"] = (_, call) => BoundCalls.Add($"cfmap.setLight({call.Ints[0]})");
        natives["enepc.setParams"] = (_, call) => BoundCalls.Add($"enepc.setParams({call.Ints[0]})");
        natives["id.elvMove"] = (_, call) => BoundCalls.Add($"id.elvMove({call.Ints[0]})");
        natives["database.add"] = (_, call) =>
        {
            string key = call.References[0] as string ?? $"Database #{call.Ints[0]}";
            _state.UnlockDatabaseEntry(key);
            BoundCalls.Add($"database.add({key})");
        };
        natives["database.setFlag"] = (_, call) =>
        {
            _state.UnlockDatabaseEntry($"DB #{call.Ints[0]}");
            BoundCalls.Add($"database.setFlag({call.Ints[0]})");
        };
    }

    public void OnMovieRequested(string movieName) => _onMessage?.Invoke($"Movie: {movieName}");
    public void OnVoiceRequested(SceneStream stream) => _onMessage?.Invoke($"Voice: {stream.Id}");
    public void OnMessageChanged(string message, int windowX, int windowY, int windowLines)
    {
        Window.X = windowX;
        Window.Y = windowY;
        if (string.IsNullOrEmpty(message)) Window.Clear();
        else Window.Print(message.Split('\n'));
        _onMessage?.Invoke(Window.Text);
    }
    public void OnExitRequested(SceneExit exit)
    {
        _state.CurrentPlaceId = exit.Scene;
        _onExit?.Invoke(exit);
    }

    /// <summary>Formats Episode III <c>talk.Msg</c> inline control tags (<c>\n</c>, <c>&lt;f&gt;</c>, PS2 button glyphs).</summary>
    public static string FormatRetailMessage(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = raw
            .Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("<f>", "", StringComparison.Ordinal)
            .Replace("<¢¢>", "[□]", StringComparison.Ordinal)
            .Replace("<¡û>", "[△]", StringComparison.Ordinal);
        if (s.StartsWith('[') && s.IndexOf(']') is > 1 and int end)
            s = $"{s[1..end]}: {s[(end + 1)..].TrimStart()}";
        return s.Trim();
    }
}
