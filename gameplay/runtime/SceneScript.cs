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

/// <summary>A voice stream a script started (<c>Sound.streamPlay(id, rate, volume, pan)</c>); volume 127 is full, pan 64 centred.</summary>
public readonly record struct SceneStream(int Id, int Rate, int Volume, int Pan);

/// <summary>Where a scene's script sends the game when it ends: a field scene (<c>jumpCF</c>) or an event scene (<c>jumpEvent</c>).</summary>
public readonly record struct SceneExit(bool Event, int Scene, int Entrance);

/// <summary>A class of the scene or its library: its instance slots by kind, its statics, and its parent.</summary>
public sealed class ScriptClass(string name, ScriptClass? parent, int ints, int floats, int references, int staticInts, int staticFloats, int staticReferences)
{
    public string Name { get; } = name;
    public ScriptClass? Parent { get; } = parent;
    public int Ints { get; } = ints;
    public int Floats { get; } = floats;
    public int References { get; } = references;
    public int[] StaticInts { get; } = new int[staticInts];
    public float[] StaticFloats { get; } = new float[staticFloats];
    public object?[] StaticReferences { get; } = new object?[staticReferences];
    /// <summary>The class's own fields by name: the kind of the field and the slot it is in.</summary>
    public Dictionary<string, (char Kind, int Slot)> Fields { get; } = new(StringComparer.Ordinal);

    public bool Is(string name)
    {
        for (var type = this; type != null; type = type.Parent) if (type.Name == name) return true;
        return false;
    }

    /// <summary>The slot a field of the class is in, by the field's name; null when the class has no such field.</summary>
    public (char Kind, int Slot)? Field(string name)
    {
        for (var type = this; type != null; type = type.Parent)
            if (type.Fields.TryGetValue(name, out var slot)) return slot;
        return null;
    }
}

/// <summary>An object a scene script created: its class and its fields.</summary>
public sealed class ScriptObject(ScriptClass type)
{
    public ScriptClass Class { get; } = type;
    public int[] Ints { get; } = new int[type.Ints];
    public float[] Floats { get; } = new float[type.Floats];
    public object?[] References { get; } = new object?[type.References];
}

/// <summary>A script thread: the flow running its method and the object it runs on.</summary>
public sealed class ScriptThread(int program, object? target)
{
    public int Program { get; set; } = program;
    public object? Target { get; set; } = target;
}

/// <summary>One flow's typed slots: its expanded methods' locals and the stack values held across its transitions.</summary>
public sealed class ScriptSlots(int ints, int floats, int references)
{
    public int[] Ints { get; } = new int[ints];
    public float[] Floats { get; } = new float[floats];
    public object?[] References { get; } = new object?[references];
}

/// <summary>The values a native call receives, by kind in parameter order, and its result.</summary>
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
/// A translated scene's live state and its flows: the installer's translation (<see cref="Installation.SceneTranslation"/>)
/// compiled once into engine flow programs whose effects, conditions and delays are bound to this state's typed slots.
/// The scene flow is program 0; each script thread is a further program, started and stopped by the script.
/// <para>
/// Natives the presentation does not carry out yet are bound to no effect and give their kind's default; they are
/// counted in <see cref="Unpresented"/>.
/// </para>
/// </summary>
public sealed class SceneScript : IFlowPresentation<SceneCommand>
{
    /// <summary>
    /// The question a translated script asks while it waits on a character's motion (Chr.mtn with its last argument
    /// true): one while the motion has yet to play through, zero once it has. It is the translation's own, not the
    /// retail's: CHR_motion (0x2fe5f8) parks the calling thread on the character, and the flow asks each tick instead.
    /// A runtime that does not answer it lets the script go on at once.
    /// </summary>
    public const string MotionPlaying = "saga/Chr.motionPlaying()I";

    private readonly Dictionary<string, ScriptClass> _classes = new(StringComparer.Ordinal);
    private readonly ScriptSlots[] _slots;
    private readonly FlowRuntime<SceneScript, SceneCommand> _runtime;
    private readonly List<(PresentationReceipt Receipt, SceneCommand Command)> _pending = new();
    private readonly SortedDictionary<string, int> _unpresented = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<SceneScript, NativeCall>?> _natives = new(StringComparer.Ordinal);

    public string Scene { get; }
    public IReadOnlyList<string> Flows { get; }
    /// <summary>Set once the script jumps to another scene.</summary>
    public SceneExit? Exit { get; private set; }

    /// <summary>
    /// Sends the game to a place, as the retail does when a script names one: the first place the script names is the
    /// one the game goes to.
    /// </summary>
    /// <param name="exit">The place the game goes to.</param>
    public void GoTo(SceneExit exit) => Exit ??= exit;
    /// <summary>The message window's current text, in the game's EUC-JP bytes as Latin-1 code units; empty when cleared.</summary>
    public string Message { get; private set; } = "";
    /// <summary>Where the script placed the message window (<c>Window.setLocation</c>).</summary>
    public int WindowX { get; private set; }
    public int WindowY { get; private set; }
    public const int DefaultWindowLines = 3;
    /// <summary>How many lines and columns the script sized the message window to (<c>Window.setSize</c>).</summary>
    public int WindowLines { get; private set; } = DefaultWindowLines;
    public int WindowColumns { get; private set; }
    /// <summary>The voice stream the script last started, and how many it has started, so a presentation sees each start.</summary>
    public SceneStream? Stream { get; private set; }
    public int StreamStarts { get; private set; }

    /// <summary>
    /// Records the voice stream the script starts, so the presentation that shows the scene can play it. The stream
    /// is the script's own, and the scene that shows it owns the voice it plays on.
    /// </summary>
    public void StartStream(SceneStream stream)
    {
        Stream = stream;
        StreamStarts++;
        _host?.OnVoiceRequested(stream);
    }
    /// <summary>
    /// Whether the characters' own actions are to be cleared when they next start. The retail's system signals it
    /// once, and the next character that starts with the sequence path clears its own action; the signal is taken
    /// away when the scene changes, for a new script starts with nothing signalled.
    /// </summary>
    public bool MethodCleared { get; private set; }
    /// <summary>The movie the scene waits on, if any.</summary>
    public SceneCommand? Movie => _pending.Count > 0 ? _pending[0].Command : null;
    public long Tick => _runtime.Tick;
    public bool Ended => _runtime.Status(0) is FlowStatus.Complete or FlowStatus.Cancelled or FlowStatus.Faulted;
    public IReadOnlyDictionary<string, int> Unpresented => _unpresented;

    private readonly ISceneHost? _host;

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
        foreach (var type in document.GetProperty("classes").EnumerateObject()) Class(document.GetProperty("classes"), type.Name);
        var flows = document.GetProperty("flows");
        _slots = new ScriptSlots[flows.GetArrayLength()];
        var programs = new FlowProgram<SceneScript, SceneCommand>[_slots.Length];
        var ids = new string[_slots.Length];
        int index = 0;
        foreach (var flow in flows.EnumerateArray())
        {
            var slots = flow.GetProperty("slots");
            _slots[index] = new ScriptSlots(slots.GetProperty("ints").GetInt32(), slots.GetProperty("floats").GetInt32(), slots.GetProperty("references").GetInt32());
            ids[index] = flow.GetProperty("id").GetString()!;
            programs[index] = FlowProgram<SceneScript, SceneCommand>.Compile(flow.GetProperty("flow"), new Binder(this, _slots[index]));
            index++;
        }
        Flows = ids;
        _runtime = new FlowRuntime<SceneScript, SceneCommand>(this, programs, this);
        // The flows the engine calls into: the player enters one of the place's objects, or breaks one of them.
        for (int program = 0; program < ids.Length; program++)
        {
            if (ids[program] == $"{Scene}.entered") _entered = program;
            if (ids[program] == $"{Scene}.broken") _broken = program;
            if (ids[program] == $"{Scene}.KickEvent") _kick = program;
        }
    }

    /// <summary>The program the engine runs when the player enters one of the place's objects; none when the script has no such method.</summary>
    private int _entered = -1;
    /// <summary>The program the engine runs when the player breaks one of the place's objects; none when the script has no such method.</summary>
    private int _broken = -1;
    /// <summary>The program the engine runs when the player reaches one of the map's event points; none when the script has no such method.</summary>
    private int _kick = -1;

    /// <summary>
    /// The engine calls the script when the player enters one of the place's objects: the number of the object is given
    /// to the script, as the retail's own engine gives it.
    /// </summary>
    /// <param name="id">The number of the object the player entered.</param>
    /// <returns>Whether the script has a method the engine can call.</returns>
    public bool Enter(int id) => Call(_entered, id);

    /// <summary>
    /// The engine calls the script when the player breaks one of the place's objects: the number of the object is given
    /// to the script, as the retail's own engine gives it.
    /// </summary>
    /// <param name="id">The number of the object the player broke.</param>
    /// <returns>Whether the script has a method the engine can call.</returns>
    public bool Break(int id) => Call(_broken, id);

    /// <summary>
    /// The engine calls the script when a character reaches one of the map's event points (<c>KickEvent</c>): the kind
    /// of the character, 100 for the player, and the number of the pair of points, as the retail's own engine gives them.
    /// </summary>
    /// <param name="kind">The kind of the character that reached the points: 100 for the player.</param>
    /// <param name="id">The number of the pair of points the character reached.</param>
    /// <returns>Whether the script has a method the engine can call.</returns>
    public bool Kick(int kind, int id) => Call(_kick, kind, id);

    /// <summary>
    /// Invokes a translated <c>Chr.talkto</c> or <c>Chr.touchto</c> handler (<c>Scene.method</c>) on this stage with
    /// the stage instance in reference slot 0, <paramref name="actor"/> in slot 1, and <paramref name="window"/> in
    /// slot 2.
    /// </summary>
    /// <summary>Whether the handler <paramref name="method"/> of the scene's class is still running.</summary>
    public bool Running(string method)
    {
        string id = $"{Scene}.{method}";
        for (int i = 0; i < Flows.Count; i++)
            if (Flows[i] == id) return _runtime.Status(i) is not (FlowStatus.Idle or FlowStatus.Complete or FlowStatus.Cancelled);
        return false;
    }

    public bool InvokeHandler(string method, object? actor, object? window = null)
    {
        if (string.IsNullOrEmpty(method)) return false;
        string id = $"{Scene}.{method}";
        int program = -1;
        for (int i = 0; i < Flows.Count; i++)
            if (Flows[i] == id) { program = i; break; }
        if (program < 0) return false;
        if (_runtime.Status(program) is not (FlowStatus.Idle or FlowStatus.Complete or FlowStatus.Cancelled)) return false;
        var refs = _slots[program].References;
        if (refs.Length > 0 && _slots[0].References.Length > 0) refs[0] = _slots[0].References[0];
        if (refs.Length > 1) refs[1] = actor;
        if (refs.Length > 2) refs[2] = window ?? new ScriptObject(Named("xeno/util/Window"));
        if (!_runtime.Start(program)) return false;
        Drain();
        return true;
    }

    /// <summary>Runs the flow the engine calls, with the numbers the engine gives as its first numbers.</summary>
    private bool Call(int program, params int[] numbers)
    {
        if (program < 0) return false;
        // A flow that is still running is left alone: the retail's engine runs the method on a task of its own, and a
        // second task waits for the first to end.
        if (_runtime.Status(program) is not (FlowStatus.Idle or FlowStatus.Complete or FlowStatus.Cancelled)) return false;
        var refs = _slots[program].References;
        if (refs.Length > 0 && _slots[0].References.Length > 0) refs[0] = _slots[0].References[0];
        for (int number = 0; number < numbers.Length; number++) _slots[program].Ints[number] = numbers[number];
        if (!_runtime.Start(program)) return false;
        Drain();
        return true;
    }

    private ScriptClass Class(JsonElement classes, string name)
    {
        if (_classes.TryGetValue(name, out var known)) return known;
        var layout = classes.GetProperty(name);
        ScriptClass? parent = layout.GetProperty("super").GetString() is { } super ? Class(classes, super) : null;
        var type = new ScriptClass(name, parent, layout.GetProperty("ints").GetInt32(), layout.GetProperty("floats").GetInt32(), layout.GetProperty("references").GetInt32(),
            layout.GetProperty("static_ints").GetInt32(), layout.GetProperty("static_floats").GetInt32(), layout.GetProperty("static_references").GetInt32());
        if (layout.TryGetProperty("fields", out var fields))
            foreach (var field in fields.EnumerateObject())
            {
                string slot = field.Value.GetString()!;
                type.Fields[field.Name] = (slot[0], int.Parse(slot[1..], System.Globalization.CultureInfo.InvariantCulture));
            }
        _classes.Add(name, type);
        return type;
    }

    /// <summary>
    /// A new object of a class. A character carries a light, which the field gives it; its children are the retail's own
    /// <c>xeno/Chr.init</c> makes, in the array it puts them in.
    /// </summary>
    public ScriptObject Create(ScriptClass type)
    {
        var value = new ScriptObject(type);
        if (type.Field("light") is { } light) value.References[light.Slot] = new ScriptObject(Named("xeno/Light"));
        // A place's stage holds the player: the actor the game puts under the player's control.
        if (type.Field("player") is { } player)
        {
            value.References[player.Slot] = new ScriptObject(Named("xeno/Chr"));
            Player = value.References[player.Slot] as ScriptObject;
        }
        return value;
    }

    /// <summary>
    /// The actor the game puts under the player's control, when the script has made one: the stage's player field, or
    /// the character that last called <c>Chr.setPlayer</c> (a place's own player class calls it from its <c>init</c>,
    /// which the retail runs as it makes the stage, STAGE_instance).
    /// </summary>
    public ScriptObject? Player { get; set; }

    /// <summary>A class the script names, with the slots a native needs it to have.</summary>
    /// <param name="name">The class's name ("xeno/util/Layout").</param>
    /// <param name="ints">The number of int slots the class holds.</param>
    /// <param name="floats">The number of float slots the class holds.</param>
    /// <param name="references">The number of reference slots the class holds.</param>
    public ScriptClass Class(string name, int ints = 0, int floats = 0, int references = 0)
    {
        if (_classes.TryGetValue(name, out var type)) return type;
        _classes.Add(name, type = new ScriptClass(name, null, ints, floats, references, 0, 0, 0));
        return type;
    }

    /// <summary>The value of a field of an object the script holds, by the field's name; null when it has no such field.</summary>
    public static object? Field(object? target, string name)
    {
        if (target is not ScriptObject value) return null;
        if (value.Class.Field(name) is not { } field) return null;
        return field.Kind switch
        {
            'I' => value.Ints[field.Slot],
            'F' => value.Floats[field.Slot],
            _ => value.References[field.Slot],
        };
    }

    /// <summary>The number a field of an object the script holds holds; zero when it has no such field.</summary>
    /// <param name="target">The object the script holds.</param>
    /// <param name="name">The field's name ("px" for an actor's position).</param>
    public static float Number(object? target, string name) => Field(target, name) switch
    {
        float value => value,
        int value => value,
        _ => 0f,
    };

    /// <summary>Sets a float field of an object the script holds, by the field's name.</summary>
    /// <param name="target">The object the script holds.</param>
    /// <param name="name">The field's name ("px" for an actor's position).</param>
    /// <param name="value">The value the field takes.</param>
    public void SetFloat(object? target, string name, float value)
    {
        if (target is not ScriptObject held) return;
        if (held.Class.Field(name) is not { Kind: 'F', Slot: var slot }) return;
        held.Floats[slot] = value;
    }

    /// <summary>A class the script names: from the translation, or a library class with no fields of its own.</summary>
    public ScriptClass Named(string name)
    {
        if (!_classes.TryGetValue(name, out var type)) _classes.Add(name, type = new ScriptClass(name, null, 0, 0, 0, 0, 0, 0));
        return type;
    }

    /// <summary>Runs the scene flow: construction, then its lifecycle.</summary>
    public void Start()
    {
        if (!_runtime.Start(0)) throw new InvalidOperationException($"Scene {Scene} could not start.");
        Drain();
    }

    /// <summary>
    /// Signals that the characters' own actions are to be cleared when they next start. The retail's system takes no
    /// notice of a signal that is not given.
    /// </summary>
    /// <param name="signal">Whether the actions are to be cleared.</param>
    public void SignalMethod(bool signal)
    {
        if (signal) MethodCleared = true;
    }

    /// <summary>Advances the script's clock by one tick and runs everything that falls due.</summary>
    public void Advance()
    {
        const string prefix = "Event instruction budget exceeded at program ";
        try
        {
            _runtime.AdvanceTick();
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith(prefix, StringComparison.Ordinal))
        {
            int comma = error.Message.IndexOf(',', prefix.Length);
            if (comma > prefix.Length && int.TryParse(error.Message[prefix.Length..comma], out int slot) && slot > 0)
                _runtime.Cancel(slot);
            else
                throw;
        }
        Drain();
    }

    /// <summary>The presentation has finished the awaited <see cref="Movie"/>.</summary>
    public void Finished()
    {
        if (_pending.Count == 0) throw new InvalidOperationException("No movie is playing.");
        var (receipt, _) = _pending[0];
        _pending.RemoveAt(0);
        _runtime.Complete(receipt);
        Drain();
    }

    /// <summary>
    /// Runs every ready program until it waits or ends. If a background sub-thread hits the instruction budget in a
    /// spin-wait loop, cancel that sub-thread and finish draining so the main cutscene thread continues cleanly.
    /// </summary>
    private void Drain()
    {
        const string prefix = "Event instruction budget exceeded at program ";
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                _runtime.Drain();
                return;
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith(prefix, StringComparison.Ordinal))
            {
                int comma = error.Message.IndexOf(',', prefix.Length);
                if (comma > prefix.Length && int.TryParse(error.Message[prefix.Length..comma], out int slot) && slot > 0)
                {
                    _runtime.Cancel(slot);
                    continue;
                }
                throw;
            }
        }
    }

    void IFlowPresentation<SceneCommand>.Present(in PresentationReceipt receipt, in SceneCommand command)
    {
        _pending.Add((receipt, command));
        if (command.Kind == SceneCommandKind.Movie) _host?.OnMovieRequested(command.Name);
    }
    void IFlowPresentation<SceneCommand>.Cancel(in PresentationReceipt receipt)
    {
        for (int i = 0; i < _pending.Count; i++) if (_pending[i].Receipt == receipt) { _pending.RemoveAt(i); return; }
    }

    private void StartThread(ScriptThread thread)
    {
        if (thread.Program < 0) return;
        _slots[thread.Program].References[0] = thread.Target;
        _runtime.Start(thread.Program);
    }

    private void StopThread(ScriptThread thread)
    {
        if (thread.Program < 0) return;
        _runtime.Cancel(thread.Program);
    }

    private bool HasEnded(object? value) => value switch
    {
        null => true,
        ScriptThread thread => thread.Program < 0 || _runtime.Status(thread.Program) is FlowStatus.Idle or FlowStatus.Complete or FlowStatus.Cancelled or FlowStatus.Faulted,
        // A menu the player has answered ends like the thread a script waits on.
        FieldMenu menu => menu.Ended,
        // A window whose message has closed ends like the thread a script waits on.
        FieldWindow window => !window.Open,
        _ => false,
    };

    // ---- Natives ----

    /// <summary>Natives with behaviour so far; the rest are unpresented. A native the caller binds wins.</summary>
    private Action<SceneScript, NativeCall>? Native(string signature)
    {
        if (_natives.TryGetValue(signature, out var bound)) return bound;
        return signature switch
        {
        // The retail's strings are the runtime's own: a Java string is the runtime's string, and a string buffer is a
        // script object whose own reference slot holds the text it has built (the class's "strings" field) and whose int
        // slot holds how long that text is (its "count").
        "java/lang/String.valueOf(Ljava/lang/Object;)Ljava/lang/String;" => static (_, call) => call.Reference = call.References[0] switch
        {
            null => "null",
            string text => text,
            var other => other.ToString() ?? "null",
        },
        "java/lang/StringBuffer.<init>(Ljava/lang/String;)V" => static (_, call) =>
        {
            if (call.This is not ScriptObject buffer) return;
            string text = call.References[0] as string ?? "";
            if (buffer.References.Length > 0) buffer.References[0] = text;
            if (buffer.Ints.Length > 0) buffer.Ints[0] = text.Length;
        },
        "java/lang/StringBuffer.append(Ljava/lang/String;)Ljava/lang/StringBuffer;" => static (_, call) =>
        {
            if (call.This is ScriptObject buffer && buffer.References.Length > 0)
            {
                string text = buffer.References[0] as string ?? "";
                string added = call.References[0] as string ?? "";
                buffer.References[0] = text + added;
                if (buffer.Ints.Length > 0) buffer.Ints[0] = text.Length + added.Length;
            }
            call.Reference = call.This;
        },
        "java/lang/StringBuffer.toString()Ljava/lang/String;" => static (_, call) =>
        {
            string text = call.This is ScriptObject buffer && buffer.References.Length > 0 ? (buffer.References[0] as string ?? "") : "";
            call.Reference = text;
        },
        "xeno/vm/System.println(Ljava/lang/String;)V" => static (_, _) => { },
        "xeno/vm/Math.sin(F)F" => static (_, call) => call.Float = MathF.Sin(call.Floats[0]),
        "xeno/vm/Math.cos(F)F" => static (_, call) => call.Float = MathF.Cos(call.Floats[0]),
        "xeno/vm/Math.random()I" => static (_, call) => call.Int = Random.Shared.Next(),
        "xeno/util/Format.floatToIntBits(F)I" => static (_, call) => call.Int = BitConverter.SingleToInt32Bits(call.Floats[0]),
        "xeno/vm/System.methodSignal(I)V" => (scene, call) => scene.SignalMethod(call.Ints[0] != 0),
        "xeno/util/Runtime.jumpCF(II)V" => static (scene, call) =>
        {
            if (scene.Exit == null)
            {
                var exit = new SceneExit(false, call.Ints[0], call.Ints[1]);
                scene.Exit = exit;
                scene._host?.OnExitRequested(exit);
            }
        },
        "xeno/util/Runtime.jumpEvent(I)V" => static (scene, call) =>
        {
            if (scene.Exit == null)
            {
                var exit = new SceneExit(true, call.Ints[0], 0);
                scene.Exit = exit;
                scene._host?.OnExitRequested(exit);
            }
        },
        // The place the game goes to: the retail loads the place's own file, and the map and the script of that place
        // are the ones the game shows. A place the disc does not hold is not loaded, and the script goes on.
        "xeno/util/Runtime.setLocation(III)V" => static (_, _) => { },
        "xeno/util/Window.create(I)Lxeno/util/Window;" => static (scene, call) => call.Reference = new ScriptObject(scene.Named("xeno/util/Window")),
        "xeno/util/Window.print(Ljava/lang/String;)V" => static (scene, call) =>
        {
            scene.Message = call.References[0] as string ?? "";
            scene._host?.OnMessageChanged(scene.Message, scene.WindowX, scene.WindowY, scene.WindowLines);
        },
        "xeno/util/Window.clear()V" => static (scene, _) =>
        {
            scene.Message = "";
            scene._host?.OnMessageChanged("", scene.WindowX, scene.WindowY, scene.WindowLines);
        },
        "xeno/util/Window.close()V" => static (scene, _) =>
        {
            scene.Message = "";
            scene._host?.OnMessageChanged("", scene.WindowX, scene.WindowY, scene.WindowLines);
        },
        "xeno/util/Window.setLocation(II)V" => static (scene, call) => { scene.WindowX = call.Ints[0]; scene.WindowY = call.Ints[1]; },
        "xeno/util/Window.setSize(II)V" => static (scene, call) => { scene.WindowLines = call.Ints[0]; scene.WindowColumns = call.Ints[1]; },
        "xeno/Sound.streamPlay(IIII)V" => static (scene, call) => scene.StartStream(new SceneStream(call.Ints[0], call.Ints[1], call.Ints[2], call.Ints[3])),
        // The short form gives the stream and its rate, at full volume (127) and centred (64).
        "xeno/Sound.streamPlay(II)V" => static (scene, call) => scene.StartStream(new SceneStream(call.Ints[0], call.Ints[1], 127, 64)),
        "xeno/util/Input.create(I)Lxeno/util/Input;" => static (scene, call) => call.Reference = new ScriptObject(scene.Named("xeno/util/Input")),
        "xeno/Camera.create(I)Lxeno/Camera;" => static (scene, call) => call.Reference = new ScriptObject(scene.Named("xeno/Camera")),
        "xeno/util/Spline.create()Lxeno/util/Spline;" => static (scene, call) => call.Reference = new ScriptObject(scene.Named("xeno/util/Spline")),
        _ => null,
        };
    }

    /// <summary>Compiles one flow's translated operations into delegates over its slots and the scene's objects.</summary>
    private sealed class Binder(SceneScript scene, ScriptSlots slots) : IFlowPresentationBindings<SceneScript, SceneCommand>, IFlowDelayBindings<SceneScript>
    {
        public Func<SceneScript, long> BindDelay(JsonElement command)
        {
            var ticks = Int(command.GetProperty("args").GetProperty("ticks"));
            return world => Math.Max(0, ticks(world));
        }

        public Func<SceneScript, SceneCommand> BindPresentation(JsonElement command)
        {
            if (command.GetProperty("type").GetString() != "movie") throw new InvalidDataException("Unknown scene command " + command.GetProperty("type").GetString());
            var name = Reference(command.GetProperty("args").GetProperty("name"));
            return world => new SceneCommand(SceneCommandKind.Movie, name(world) as string ?? "");
        }

        public Predicate<SceneScript> BindCondition(JsonElement when)
        {
            if (when.TryGetProperty("ended", out var awaited)) { var thread = Reference(awaited); return world => world.HasEnded(thread(world)); }
            if (when.TryGetProperty("is", out _)) { var test = Int(when); return world => test(world) != 0; }
            string comparison = when.GetProperty("cmp").GetString()!;
            switch (comparison)
            {
                case "null": { var a = Reference(when.GetProperty("a")); return world => a(world) == null; }
                case "nonnull": { var a = Reference(when.GetProperty("a")); return world => a(world) != null; }
                case "same": { var a = Reference(when.GetProperty("a")); var b = Reference(when.GetProperty("b")); return world => ReferenceEquals(a(world), b(world)); }
                case "differ": { var a = Reference(when.GetProperty("a")); var b = Reference(when.GetProperty("b")); return world => !ReferenceEquals(a(world), b(world)); }
            }
            var left = Int(when.GetProperty("a")); var right = Int(when.GetProperty("b"));
            return comparison switch
            {
                "eq" => world => left(world) == right(world),
                "ne" => world => left(world) != right(world),
                "lt" => world => left(world) < right(world),
                "ge" => world => left(world) >= right(world),
                "gt" => world => left(world) > right(world),
                "le" => world => left(world) <= right(world),
                _ => throw new InvalidDataException("Unknown comparison " + comparison),
            };
        }

        public Action<SceneScript> BindEffect(JsonElement effect)
        {
            if (effect.TryGetProperty("call", out _)) { var call = Call(effect); return world => call(world); }
            if (effect.TryGetProperty("start", out var started)) { var thread = Reference(started); return world => { if (thread(world) is ScriptThread value) world.StartThread(value); }; }
            if (effect.TryGetProperty("stop", out var stopped)) { var thread = Reference(stopped); return world => { if (thread(world) is ScriptThread value) world.StopThread(value); }; }
            if (effect.TryGetProperty("set_target", out var retargeted))
            {
                var thread = Reference(retargeted);
                int index = effect.GetProperty("program").GetInt32();
                var target = Reference(effect.GetProperty("target"));
                return world => { if (thread(world) is ScriptThread value) { value.Program = index; value.Target = target(world); } };
            }
            char kind = effect.GetProperty("k").GetString()![0];
            var value = effect.GetProperty("v");
            switch (effect.GetProperty("set").GetString())
            {
                case "local":
                {
                    int slot = effect.GetProperty("slot").GetInt32();
                    switch (kind)
                    {
                        case 'I': { var v = Int(value); var store = slots.Ints; return world => store[slot] = v(world); }
                        case 'F': { var v = Float(value); var store = slots.Floats; return world => store[slot] = v(world); }
                        default: { var v = Reference(value); var store = slots.References; return world => store[slot] = v(world); }
                    }
                }
                case "field":
                {
                    int slot = effect.GetProperty("slot").GetInt32();
                    var target = Reference(effect.GetProperty("of"));
                    string what = $"the field {kind}{slot} of {effect.GetProperty("of").GetRawText()}";
                    switch (kind)
                    {
                        case 'I': { var v = Int(value); return world => { if (target(world) is ScriptObject o && (uint)slot < (uint)o.Ints.Length) o.Ints[slot] = v(world); }; }
                        case 'F': { var v = Float(value); return world => { if (target(world) is ScriptObject o && (uint)slot < (uint)o.Floats.Length) o.Floats[slot] = v(world); }; }
                        default: { var v = Reference(value); return world => { if (target(world) is ScriptObject o && (uint)slot < (uint)o.References.Length) o.References[slot] = v(world); }; }
                    }
                }
                case "static":
                {
                    int slot = effect.GetProperty("slot").GetInt32();
                    var type = scene.Named(effect.GetProperty("c").GetString()!);
                    switch (kind)
                    {
                        case 'I': { var v = Int(value); return world => type.StaticInts[slot] = v(world); }
                        case 'F': { var v = Float(value); return world => type.StaticFloats[slot] = v(world); }
                        default: { var v = Reference(value); return world => type.StaticReferences[slot] = v(world); }
                    }
                }
                case "array":
                {
                    var array = Reference(effect.GetProperty("of"));
                    var index = Int(effect.GetProperty("at"));
                    string width = effect.GetProperty("width").GetString()!;
                    switch (kind)
                    {
                        case 'I':
                        {
                            var v = Int(value);
                            return width switch
                            {
                                "byte" => world => { if (array(world) is int[] a && (uint)index(world) is uint i && i < (uint)a.Length) a[i] = (sbyte)v(world); },
                                "char" => world => { if (array(world) is int[] a && (uint)index(world) is uint i && i < (uint)a.Length) a[i] = (char)v(world); },
                                "short" => world => { if (array(world) is int[] a && (uint)index(world) is uint i && i < (uint)a.Length) a[i] = (short)v(world); },
                                _ => world => { if (array(world) is int[] a && (uint)index(world) is uint i && i < (uint)a.Length) a[i] = v(world); },
                            };
                        }
                        case 'F': { var v = Float(value); return world => { if (array(world) is float[] a && (uint)index(world) is uint i && i < (uint)a.Length) a[i] = v(world); }; }
                        default: { var v = Reference(value); return world => { if (array(world) is object?[] a && (uint)index(world) is uint i && i < (uint)a.Length) a[i] = v(world); }; }
                    }
                }
            }
            throw new InvalidDataException("Unknown scene effect " + effect.GetRawText());
        }

        private static ScriptObject Object(object? value, string what) =>
            value as ScriptObject ?? throw new InvalidOperationException($"A scene script used a missing object: {what}.");

        private Func<SceneScript, int> Int(JsonElement expression)
        {
            if (expression.TryGetProperty("i", out var constant)) { int value = constant.GetInt32(); return _ => value; }
            if (expression.TryGetProperty("l", out var local)) { int slot = local.GetInt32(); var store = slots.Ints; return _ => store[slot]; }
            if (expression.TryGetProperty("get", out var field)) { int slot = field.GetInt32(); var target = Reference(expression.GetProperty("of")); return world => target(world) is ScriptObject o && (uint)slot < (uint)o.Ints.Length ? o.Ints[slot] : 0; }
            if (expression.TryGetProperty("sget", out var statics)) { int slot = statics.GetInt32(); var type = scene.Named(expression.GetProperty("c").GetString()!); return _ => type.StaticInts[slot]; }
            if (expression.TryGetProperty("aget", out _)) { var array = Reference(expression.GetProperty("of")); var index = Int(expression.GetProperty("at")); return world => array(world) is int[] a && (uint)index(world) is uint i && i < (uint)a.Length ? a[i] : 0; }
            if (expression.TryGetProperty("len", out var length)) { var array = Reference(length); return world => array(world) is Array a ? a.Length : 0; }
            if (expression.TryGetProperty("is", out var tested)) { string name = tested.GetString()!; var value = Reference(expression.GetProperty("a")); return world => value(world) is ScriptObject o && o.Class.Is(name) ? 1 : 0; }
            if (expression.TryGetProperty("call", out _)) { var call = Call(expression); return world => call(world).Int; }
            string op = expression.GetProperty("op").GetString()!;
            switch (op)
            {
                case "f2i": { var a = Float(expression.GetProperty("a")); return world => FloatToInt(a(world)); }
                case "i2b": { var a = Int(expression.GetProperty("a")); return world => (sbyte)a(world); }
                case "i2c": { var a = Int(expression.GetProperty("a")); return world => (char)a(world); }
                case "i2s": { var a = Int(expression.GetProperty("a")); return world => (short)a(world); }
                case "neg": { var a = Int(expression.GetProperty("a")); return world => unchecked(-a(world)); }
                case "fcmpl": case "fcmpg":
                {
                    var a = Float(expression.GetProperty("a")); var b = Float(expression.GetProperty("b")); int nan = op == "fcmpl" ? -1 : 1;
                    return world => { float x = a(world), y = b(world); return x > y ? 1 : x < y ? -1 : x == y ? 0 : nan; };
                }
            }
            var left = Int(expression.GetProperty("a")); var right = Int(expression.GetProperty("b"));
            return op switch
            {
                "add" => world => unchecked(left(world) + right(world)),
                "sub" => world => unchecked(left(world) - right(world)),
                "mul" => world => unchecked(left(world) * right(world)),
                "div" => world => { int b = right(world); int a = left(world); return b == -1 ? unchecked(-a) : a / b; },
                "rem" => world => { int b = right(world); int a = left(world); return b == -1 ? 0 : a % b; },
                "shl" => world => left(world) << (right(world) & 31),
                "shr" => world => left(world) >> (right(world) & 31),
                "ushr" => world => (int)((uint)left(world) >> (right(world) & 31)),
                "and" => world => left(world) & right(world),
                "or" => world => left(world) | right(world),
                "xor" => world => left(world) ^ right(world),
                _ => throw new InvalidDataException("Unknown integer operation " + op),
            };
        }

        /// <summary>Java's float-to-int: NaN is 0 and values beyond the range saturate.</summary>
        private static int FloatToInt(float value) => float.IsNaN(value) ? 0 : value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : (int)value;

        private Func<SceneScript, float> Float(JsonElement expression)
        {
            if (expression.TryGetProperty("f", out var constant)) { float value = constant.GetSingle(); return _ => value; }
            if (expression.TryGetProperty("l", out var local)) { int slot = local.GetInt32(); var store = slots.Floats; return _ => store[slot]; }
            if (expression.TryGetProperty("get", out var field)) { int slot = field.GetInt32(); var target = Reference(expression.GetProperty("of")); return world => target(world) is ScriptObject o && (uint)slot < (uint)o.Floats.Length ? o.Floats[slot] : 0f; }
            if (expression.TryGetProperty("sget", out var statics)) { int slot = statics.GetInt32(); var type = scene.Named(expression.GetProperty("c").GetString()!); return _ => type.StaticFloats[slot]; }
            if (expression.TryGetProperty("aget", out _)) { var array = Reference(expression.GetProperty("of")); var index = Int(expression.GetProperty("at")); return world => array(world) is float[] a && (uint)index(world) is uint i && i < (uint)a.Length ? a[i] : 0f; }
            if (expression.TryGetProperty("call", out _)) { var call = Call(expression); return world => call(world).Float; }
            string op = expression.GetProperty("op").GetString()!;
            if (op == "i2f") { var a = Int(expression.GetProperty("a")); return world => a(world); }
            if (op == "neg") { var a = Float(expression.GetProperty("a")); return world => -a(world); }
            var left = Float(expression.GetProperty("a")); var right = Float(expression.GetProperty("b"));
            return op switch
            {
                "add" => world => left(world) + right(world),
                "sub" => world => left(world) - right(world),
                "mul" => world => left(world) * right(world),
                "div" => world => left(world) / right(world),
                "rem" => world => left(world) % right(world),
                _ => throw new InvalidDataException("Unknown float operation " + op),
            };
        }

        private Func<SceneScript, object?> Reference(JsonElement expression)
        {
            if (expression.TryGetProperty("null", out _)) return _ => null;
            if (expression.TryGetProperty("s", out var text)) { string value = text.GetString()!; return _ => value; }
            if (expression.TryGetProperty("l", out var local)) { int slot = local.GetInt32(); var store = slots.References; return _ => store[slot]; }
            if (expression.TryGetProperty("get", out var field)) { int slot = field.GetInt32(); var target = Reference(expression.GetProperty("of")); return world => target(world) is ScriptObject o && (uint)slot < (uint)o.References.Length ? o.References[slot] : null; }
            if (expression.TryGetProperty("sget", out var statics)) { int slot = statics.GetInt32(); var type = scene.Named(expression.GetProperty("c").GetString()!); return _ => type.StaticReferences[slot]; }
            if (expression.TryGetProperty("aget", out _)) { var array = Reference(expression.GetProperty("of")); var index = Int(expression.GetProperty("at")); return world => array(world) is object?[] a && (uint)index(world) is uint i && i < (uint)a.Length ? a[i] : null; }
            if (expression.TryGetProperty("new", out var created))
            {
                var type = scene.Named(created.GetString()!);
                if (type.Name == scene.Scene && !ReferenceEquals(slots, scene._slots[0]))
                    return world => world._slots[0].References.Length > 0 && world._slots[0].References[0] is { } live ? live : world.Create(type);
                return _ => scene.Create(type);
            }
            if (expression.TryGetProperty("newarray", out var element))
            {
                var length = Int(expression.GetProperty("n"));
                return element.GetString() switch
                {
                    "I" => world => new int[length(world)],
                    "F" => world => new float[length(world)],
                    _ => world => new object?[length(world)],
                };
            }
            if (expression.TryGetProperty("thread", out var program))
            {
                int index = program.GetInt32();
                var target = expression.TryGetProperty("target", out var tgt) ? Reference(tgt) : null;
                return world => new ScriptThread(index, target?.Invoke(world));
            }
            if (expression.TryGetProperty("call", out _)) { var call = Call(expression); return world => call(world).Reference; }
            throw new InvalidDataException("Unknown reference expression " + expression.GetRawText());
        }

        /// <summary>A native call site: its arguments by kind, then the bound native (or nothing, counted as unpresented).</summary>
        private Func<SceneScript, NativeCall> Call(JsonElement expression)
        {
            string signature = expression.GetProperty("call").GetString()!;
            var call = new NativeCall();
            var self = expression.TryGetProperty("this", out var receiver) ? Reference(receiver) : null;
            var setters = new List<Action<SceneScript>>();
            int ints = 0, floats = 0, references = 0;
            var arguments = expression.GetProperty("args");
            int position = 0;
            string descriptor = signature[signature.IndexOf('(')..];
            for (int at = 1; descriptor[at] != ')'; position++)
            {
                char first = descriptor[at];
                while (descriptor[at] == '[') at++;
                if (descriptor[at] == 'L') at = descriptor.IndexOf(';', at);
                at++;
                var argument = arguments[position];
                switch (first)
                {
                    case 'F': case 'D': { var v = Float(argument); int slot = floats++; setters.Add(world => call.Floats[slot] = v(world)); break; }
                    case 'L': case '[': { var v = Reference(argument); int slot = references++; setters.Add(world => call.References[slot] = v(world)); break; }
                    default: { var v = Int(argument); int slot = ints++; setters.Add(world => call.Ints[slot] = v(world)); break; }
                }
            }
            var bound = scene.Native(signature);
            if (bound == null) scene._unpresented[signature] = scene._unpresented.GetValueOrDefault(signature) + 1;
            var run = setters.ToArray();
            return world =>
            {
                call.This = self?.Invoke(world);
                foreach (var setter in run) setter(world);
                call.Int = 0; call.Float = 0; call.Reference = null;
                bound?.Invoke(world, call);
                return call;
            };
        }
    }
}
