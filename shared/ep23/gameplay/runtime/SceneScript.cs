// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Wol.Engine.Flow;

namespace Wol.Games.Saga.Runtime;

/// <summary>A command a scene's flows hand to its presentation; a movie is awaited until it has played.</summary>
public readonly record struct SceneCommand(SceneCommandKind Kind, string Name);
public enum SceneCommandKind : byte { Movie }

/// <summary>A voice stream started by a scene script.</summary>
public readonly record struct SceneStream(int Id, int Rate, int Volume, int Pan);

/// <summary>Where a scene's script sends the game when it ends: a field place or an event scene.</summary>
public readonly record struct SceneExit(bool Event, int Scene, int Entrance);

/// <summary>One flow's typed slots.</summary>
public sealed class ScriptSlots(int ints, int floats, int references)
{
    public int[] Ints { get; } = new int[ints];
    public float[] Floats { get; } = new float[floats];
    public object?[] References { get; } = new object?[references];
}

/// <summary>The values a native syscall receives, by kind in parameter order, and its result.</summary>
public sealed class NativeCall
{
    public object? This;
    public readonly int[] Ints = new int[8];
    public readonly float[] Floats = new float[8];
    public readonly object?[] References = new object?[8];
    public int Int;
    public float Float;
    public object? Reference;
}

/// <summary>
/// A translated Xenosaga Episode II / III scene's live state and its flows: the installer's translation compiled once
/// into <c>wol-engine</c> <see cref="FlowProgram{TState, TCommand}"/> programs executed by
/// <see cref="FlowRuntime{TState, TCommand}"/>.
/// <para>
/// Syscalls the presentation does not handle yet are counted in <see cref="Unpresented"/>.
/// </para>
/// </summary>
public sealed class SceneScript : IFlowPresentation<SceneCommand>
{
    private readonly ScriptSlots[] _slots;
    private readonly FlowRuntime<SceneScript, SceneCommand> _runtime;
    private readonly List<(PresentationReceipt Receipt, SceneCommand Command)> _pending = new();
    private readonly SortedDictionary<string, int> _unpresented = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<SceneScript, NativeCall>?> _natives = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _flowIndexById = new(StringComparer.Ordinal);
    private readonly ISceneHost? _host;

    public string Scene { get; }
    public IReadOnlyList<string> Flows { get; }
    public SceneExit? Exit { get; private set; }
    public string Message { get; private set; } = "";
    public int WindowX { get; private set; }
    public int WindowY { get; private set; }
    public const int DefaultWindowLines = 3;
    public int WindowLines { get; private set; } = DefaultWindowLines;
    public SceneStream? Stream { get; private set; }
    public int StreamStarts { get; private set; }
    public SceneCommand? Movie => _pending.Count > 0 ? _pending[0].Command : null;
    public long Tick => _runtime.Tick;
    public bool Ended => _runtime.Status(0) is FlowStatus.Complete or FlowStatus.Cancelled or FlowStatus.Faulted;
    public IReadOnlyDictionary<string, int> Unpresented => _unpresented;
    public List<string> DebugLog { get; } = new();
    public List<string> RequestedMovies { get; } = new();

    public SceneScript(JsonElement document, ISceneHost host)
        : this(document, CollectHostNatives(host))
    {
        _host = host;
    }

    private static IReadOnlyDictionary<string, Action<SceneScript, NativeCall>?> CollectHostNatives(ISceneHost host)
    {
        var map = new Dictionary<string, Action<SceneScript, NativeCall>>(StringComparer.Ordinal);
        host.BindNatives(map);
        var result = new Dictionary<string, Action<SceneScript, NativeCall>?>(StringComparer.Ordinal);
        foreach (var (key, action) in map) result[key] = action;
        return result;
    }

    public SceneScript(JsonElement document, IReadOnlyDictionary<string, Action<SceneScript, NativeCall>?>? natives = null)
    {
        if (natives != null)
            foreach (var native in natives) _natives[native.Key] = native.Value;

        Scene = document.GetProperty("scene").GetString()!;
        var flows = document.GetProperty("flows");
        _slots = new ScriptSlots[flows.GetArrayLength()];
        var programs = new FlowProgram<SceneScript, SceneCommand>[_slots.Length];
        var ids = new string[_slots.Length];

        int index = 0;
        foreach (var flow in flows.EnumerateArray())
        {
            var slots = flow.GetProperty("slots");
            _slots[index] = new ScriptSlots(
                slots.GetProperty("ints").GetInt32(),
                slots.GetProperty("floats").GetInt32(),
                slots.GetProperty("references").GetInt32());
            ids[index] = flow.GetProperty("id").GetString()!;
            _flowIndexById[ids[index]] = index;
            programs[index] = FlowProgram<SceneScript, SceneCommand>.Compile(flow.GetProperty("flow"), new Binder(_slots[index]));
            index++;
        }

        Flows = ids;
        _runtime = new FlowRuntime<SceneScript, SceneCommand>(this, programs, this);
    }

    public int ReadFlag(int flagId) => _host?.ReadFlag(flagId) ?? 0;

    public void GoTo(SceneExit exit)
    {
        if (Exit != null) return;
        Exit = exit;
        _host?.OnExitRequested(exit);
    }

    public void Start()
    {
        if (!_runtime.Start(0)) throw new InvalidOperationException($"Scene {Scene} could not start.");
        Drain();
    }

    public bool StartFlow(string flowId)
    {
        if (!_flowIndexById.TryGetValue(flowId, out int program)) return false;
        if (_runtime.Status(program) is not (FlowStatus.Idle or FlowStatus.Complete or FlowStatus.Cancelled)) return false;
        return _runtime.Start(program);
    }

    public void Advance()
    {
        _runtime.AdvanceTick();
        Drain();
    }

    public void FinishMovie()
    {
        if (_pending.Count == 0) return;
        var (receipt, _) = _pending[0];
        _pending.RemoveAt(0);
        _runtime.Complete(receipt);
        Drain();
    }

    private void Drain() => _runtime.Drain();

    public void Present(in PresentationReceipt receipt, in SceneCommand command)
    {
        _pending.Add((receipt, command));
        if (command.Kind == SceneCommandKind.Movie)
            _host?.OnMovieRequested(command.Name);
    }

    public void Cancel(in PresentationReceipt receipt)
    {
        for (int i = _pending.Count - 1; i >= 0; i--)
            if (_pending[i].Receipt.Equals(receipt)) _pending.RemoveAt(i);
    }

    private int InvokeSyscall(string name, int[] ints, float[] floats, string?[] refs)
    {
        var call = new NativeCall();
        for (int i = 0; i < ints.Length && i < call.Ints.Length; i++) call.Ints[i] = ints[i];
        for (int i = 0; i < floats.Length && i < call.Floats.Length; i++) call.Floats[i] = floats[i];
        for (int i = 0; i < refs.Length && i < call.References.Length; i++) call.References[i] = refs[i];

        if (_natives.TryGetValue(name, out var handler))
        {
            handler?.Invoke(this, call);
            return call.Int;
        }

        if (BuiltInNative(name) is { } builtIn)
        {
            builtIn(this, call);
            return call.Int;
        }

        _unpresented[name] = _unpresented.TryGetValue(name, out int count) ? count + 1 : 1;
        return 0;
    }

    private static Action<SceneScript, NativeCall>? BuiltInNative(string name) => name switch
    {
        "deb.put" => static (scene, call) =>
        {
            if (call.References[0] is string msg) scene.DebugLog.Add(msg);
        },
        "runtime.mpeg2" => static (scene, call) =>
        {
            string movieName = call.References[0] as string ?? "";
            if (movieName.Length > 0)
            {
                scene.RequestedMovies.Add(movieName);
                scene._host?.OnMovieRequested(movieName);
            }
        },
        "cfe.setMes" or "runtime.message" or "talk.put" or "talk.smsg" or "talk.msgDtl" => static (scene, call) =>
        {
            scene.Message = call.References[0] as string ?? "";
            scene._host?.OnMessageChanged(scene.Message, scene.WindowX, scene.WindowY, scene.WindowLines);
        },
        "talk.clear" or "talk.close" => static (scene, _) =>
        {
            scene.Message = "";
            scene._host?.OnMessageChanged("", scene.WindowX, scene.WindowY, scene.WindowLines);
        },
        "sound.streamPlay" => static (scene, call) =>
        {
            var stream = new SceneStream(call.Ints[0], call.Ints[1], call.Ints[2], call.Ints[3]);
            scene.Stream = stream;
            scene.StreamStarts++;
            scene._host?.OnVoiceRequested(stream);
        },
        "runtime.mapChange" or "runtime.jumpCF" => static (scene, call) =>
            scene.GoTo(new SceneExit(false, call.Ints[0], call.Ints[1])),
        "runtime.jumpEvent" => static (scene, call) =>
            scene.GoTo(new SceneExit(true, call.Ints[0], call.Ints[1])),
        _ => null,
    };

    private sealed class Binder(ScriptSlots slots) : IFlowPresentationBindings<SceneScript, SceneCommand>, IFlowDelayBindings<SceneScript>
    {
        public Func<SceneScript, long> BindDelay(JsonElement command)
        {
            long ticks = command.GetProperty("args").GetProperty("ticks").GetInt64();
            return _ => Math.Max(0, ticks);
        }

        public Func<SceneScript, SceneCommand> BindPresentation(JsonElement command)
        {
            if (command.GetProperty("type").GetString() != "movie")
                throw new InvalidDataException("Unknown scene command " + command.GetProperty("type").GetString());
            string name = command.GetProperty("args").GetProperty("name").GetString() ?? "";
            return _ => new SceneCommand(SceneCommandKind.Movie, name);
        }

        public Predicate<SceneScript> BindCondition(JsonElement when)
        {
            if (when.ValueKind == JsonValueKind.Object)
            {
                if (when.TryGetProperty("flag", out var flagEl))
                {
                    int flagId = flagEl.GetInt32();
                    int expected = when.TryGetProperty("equals", out var eqEl) ? eqEl.GetInt32() : 0;
                    return world => world.ReadFlag(flagId) == expected;
                }
                if (when.TryGetProperty("cmp", out var cmpEl) && cmpEl.GetString() == "eq")
                {
                    int slot = when.GetProperty("slot").GetInt32();
                    int val = when.GetProperty("val").GetInt32();
                    return _ => slot >= 0 && slot < slots.Ints.Length && slots.Ints[slot] == val;
                }
            }
            return _ => true;
        }

        public Action<SceneScript> BindEffect(JsonElement effect)
        {
            if (effect.TryGetProperty("spawn", out var spawn))
            {
                string flowId = spawn.GetString()!;
                return world => world.StartFlow(flowId);
            }

            if (effect.TryGetProperty("setLocal", out var setLocal))
            {
                int slot = setLocal.GetInt32();
                int val = effect.GetProperty("val").GetInt32();
                return _ => { if (slot >= 0 && slot < slots.Ints.Length) slots.Ints[slot] = val; };
            }

            string syscall = effect.GetProperty("call").GetString()!;
            int retSlot = effect.TryGetProperty("retSlot", out var retEl) ? retEl.GetInt32() : -1;
            var ints = ReadInts(effect.GetProperty("ints"));
            var floats = ReadFloats(effect.GetProperty("floats"));
            var refs = ReadStrings(effect.GetProperty("refs"));
            return world =>
            {
                int ret = world.InvokeSyscall(syscall, ints, floats, refs);
                if (retSlot >= 0 && retSlot < slots.Ints.Length) slots.Ints[retSlot] = ret;
            };
        }

        private static int[] ReadInts(JsonElement array)
        {
            var result = new int[array.GetArrayLength()];
            int i = 0;
            foreach (var item in array.EnumerateArray()) result[i++] = item.GetInt32();
            return result;
        }

        private static float[] ReadFloats(JsonElement array)
        {
            var result = new float[array.GetArrayLength()];
            int i = 0;
            foreach (var item in array.EnumerateArray()) result[i++] = item.GetSingle();
            return result;
        }

        private static string?[] ReadStrings(JsonElement array)
        {
            var result = new string?[array.GetArrayLength()];
            int i = 0;
            foreach (var item in array.EnumerateArray())
                result[i++] = item.ValueKind == JsonValueKind.Null ? null : item.GetString();
            return result;
        }
    }
}
