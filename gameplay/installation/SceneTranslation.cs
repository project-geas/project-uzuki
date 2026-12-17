// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Translates a scene's Java bytecode into shared-engine flows at install time. Xenosaga's scene scripts are Java
/// classes the retail VM runs against the <c>xeno/*</c> native API; nothing here runs them.
/// <para>
/// The scene runs as one flow: the scene object is constructed, then <c>init</c>, <c>play</c> and <c>cleanup</c> run in
/// turn. Every thread a script creates (<c>Thread.create(object, "method")</c>, the method named by a constant) becomes
/// a flow of its own, started and stopped by the effects that start and stop the thread. Calls to the scene's own
/// methods and to the library's Java methods are expanded in place at each call site, so a flow needs no call stack;
/// recursion is rejected. Calls to <c>java/lang</c> strings and to native methods stay calls, bound by the runtime to
/// typed game behaviour.
/// </para>
/// <para>
/// Within a flow the operand stack is resolved at translation time into expressions over typed slots: each local
/// variable and each stack value held across a block boundary or a call has an int, float or reference slot of its
/// flow. Each run of bytecode up to a branch, a call into Java code or a wait becomes one transition carrying its
/// effects in order. <c>System.sleep(n)</c> becomes a wait of <i>n</i> ticks of the VM's clock, and every other wait in
/// the library (<c>waitSignal</c>, <c>waitFor</c>) is a loop of one-tick sleeps as in the library itself.
/// </para>
/// </summary>
public sealed class SceneTranslation
{
    /// <summary>The lifecycle the scene runner starts on the scene object, in order, when the scene declares it.</summary>
    public static readonly string[] Lifecycle = { "init", "play", "cleanup" };

    private const int MaximumDepth = 24;
    private const string ThreadClass = "xeno/vm/Thread", ObjectClass = "java/lang/Object";

    private readonly Dictionary<string, JavaClass> _classes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Layout> _layouts = new(StringComparer.Ordinal);
    private readonly List<(string Class, string Method)> _threads = new();
    /// <summary>
    /// The flows being written, in the order they will be published: a flow's place in this list is the program the
    /// runtime runs it as, so a thread's program is the flow it is written into.
    /// </summary>
    private readonly List<(Flow Flow, string Id)> _pending = new();
    private readonly JsonArray _flows = new();
    private readonly SortedDictionary<string, int> _natives = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _expanded = new(StringComparer.Ordinal);

    /// <summary>The numbers of the effects the script names, as the game creates them.</summary>
    private readonly SortedSet<int> _effects = new();
    /// <summary>The method names bound by <c>Chr.talkto</c> and <c>Chr.touchto</c> on this stage.</summary>
    private readonly List<string> _interactions = new();
    private readonly HashSet<string> _interactionSet = new(StringComparer.Ordinal);

    /// <summary>The numbers of the effects the script names: the game creates an effect with the number of one.</summary>
    public IReadOnlyCollection<int> Effects => _effects;

    /// <summary>
    /// The parts of the place's map the script shows or hides by number (<c>Stage.setVisible</c>): the installer keeps
    /// them apart in the maps it converts, for the retail's map is drawn as one model whose parts it hides alone.
    /// </summary>
    public IReadOnlyCollection<int> StageParts => _stageParts;
    private readonly SortedSet<int> _stageParts = new();

    /// <summary>
    /// The methods the engine calls into the scene's script, with the numbers each of them takes: the player enters one
    /// of the place's objects, breaks one of them, or reaches one of the map's event points (KickEvent: the kind of the
    /// caller, 100 for the player, and the number of the pair of points).
    /// </summary>
    private static readonly (string Name, string Descriptor, int Numbers)[] EngineCalls = { ("entered", "(I)V", 1), ("broken", "(I)V", 1), ("KickEvent", "(II)V", 2) };

    /// <summary>The method descriptors <c>Chr.talkto</c> and <c>Chr.touchto</c> handlers declare on stage classes.</summary>
    private static readonly string[] InteractionDescriptors =
    {
        "(Lxeno/Enepc;Lxeno/util/Window;)V",
        "(Lxeno/Enepc;)V",
        "(Lxeno/util/Window;)V",
        "()V",
    };

    /// <summary>The translated scene: class layouts, the scene flow and its threads' flows, and the natives they call.</summary>
    public JsonObject Document { get; }
    public string Scene { get; }

    /// <param name="scene">The scene's package (<c>scene\NAME.evt</c>).</param>
    /// <param name="library">The library packages (<c>base.evt</c>, <c>system.evt</c>).</param>
    public SceneTranslation(string name, ScriptPackage scene, params ScriptPackage[] library)
    {
        foreach (var package in library.Append(scene))
            foreach (var type in package.Classes) _classes[type.Name] = type;
        // The scene is the package's one subclass of xeno/Scene (a cutscene) or of xeno/Stage (a place's stage
        // script); a placeholder scene's class is not named after it.
        var scenes = scene.Classes.Where(type => type.Super is "xeno/Scene" or "xeno/Stage").ToList();
        if (scenes.Count != 1) throw new InvalidDataException($"Scene {name} has {scenes.Count} scene classes.");
        var main = scenes[0];
        Scene = name;
        name = main.Name;

        var flow = new Flow(this);
        var frame = new Frame(flow, main, null, null);
        int self = flow.Local('A');
        flow.Effect(new JsonObject { ["set"] = "local", ["slot"] = self, ["k"] = "A", ["v"] = new JsonObject { ["new"] = name } });
        var receiver = new Value(Local(self, 'A'), 'A', name);
        string Next() => flow.Label("lifecycle");
        var steps = new List<string> { "<init>" };
        steps.AddRange(Lifecycle.Where(step => main.Method(step, "()V") != null));
        foreach (string step in steps)
        {
            string resume = Next();
            Invoke(frame, false, name, step, "()V", receiver, Array.Empty<Value>(), resume, null);
            if (!flow.Open) flow.Begin(resume);
            if (step == "<init>") Cast(flow, frame, main, receiver, Next);
        }
        flow.End("complete");
        _pending.Add((flow, Scene));

        int threadIndex = 0;
        void TranslateThreads()
        {
            for (; threadIndex < _threads.Count; threadIndex++)
            {
                var (owner, method) = _threads[threadIndex];
                var thread = new Flow(this) { Thread = true };
                int target = thread.Local('A');
                if (target != 0) throw new InvalidOperationException("A thread's target must be its first reference slot.");
                string done = thread.Label("end");
                // A thread whose method the disc does not have ends at once: the retail's VM finds nothing to run on it.
                if (Resolve(owner, method, "()V") is { } found && found.Method.Code != null)
                    Invoke(new Frame(thread, _classes[found.Class.Name], null, null), false, owner, method, "()V", new Value(Local(target, 'A'), 'A', owner), Array.Empty<Value>(), done, null);
                if (!thread.Open) thread.Begin(done);
                thread.End("complete");
                // Two threads of one method are two programs; their ids tell them apart.
                string id = $"{owner}.{method}";
                if (_pending.Any(flow => flow.Id == id)) id += "#" + threadIndex;
                _pending.Add((thread, id));
            }
        }
        TranslateThreads();

        // The methods the engine calls into the script. The retail's own engine finds these on the scene's class and
        // calls them with its numbers. Each of them is a flow of its own, whose first numbers are the numbers the engine
        // gives, in order.
        foreach (var (method, descriptor, numbers) in EngineCalls)
        {
            if (main.Method(method, descriptor)?.Code == null) continue;
            var entry = new Flow(this);
            int owner = entry.Local('A');
            var given = new Value[numbers];
            for (int number = 0; number < numbers; number++) given[number] = new Value(Local(entry.Local('I'), 'I'), 'I', "I");
            string done = entry.Label("end");
            Invoke(new Frame(entry, main, null, null), false, name, method, descriptor,
                new Value(Local(owner, 'A'), 'A', name), given, done, null);
            if (!entry.Open) entry.Begin(done);
            entry.End("complete");
            _pending.Add((entry, $"{Scene}.{method}"));
        }

        // The methods bound by Chr.talkto and Chr.touchto on this stage: reference slot 0 is the stage instance,
        // slot 1 is the actor (xeno/Enepc), and slot 2 is the window (xeno/util/Window).
        for (int i = 0; i < _interactions.Count; i++)
        {
            string handler = _interactions[i];
            string? descriptor = null;
            foreach (string candidate in InteractionDescriptors)
                if (main.Method(handler, candidate)?.Code != null) { descriptor = candidate; break; }
            if (descriptor == null) continue;
            int savedThreads = _threads.Count;
            try
            {
                var entry = new Flow(this);
                int owner = entry.Local('A');
                int actor = entry.Local('A');
                int window = entry.Local('A');
                Value[] args = descriptor switch
                {
                    "(Lxeno/Enepc;Lxeno/util/Window;)V" => new[] { new Value(Local(actor, 'A'), 'A', "xeno/Enepc"), new Value(Local(window, 'A'), 'A', "xeno/util/Window") },
                    "(Lxeno/Enepc;)V" => new[] { new Value(Local(actor, 'A'), 'A', "xeno/Enepc") },
                    "(Lxeno/util/Window;)V" => new[] { new Value(Local(window, 'A'), 'A', "xeno/util/Window") },
                    _ => Array.Empty<Value>(),
                };
                string done = entry.Label("end");
                Invoke(new Frame(entry, main, null, null), false, name, handler, descriptor,
                    new Value(Local(owner, 'A'), 'A', name), args, done, null);
                if (!entry.Open) entry.Begin(done);
                entry.End("complete");
                _pending.Add((entry, $"{Scene}.{handler}"));
            }
            catch (InvalidDataException)
            {
                // Some field interaction handlers (e.g. ST0140.Operation1) use recursion, which the flat-flow
                // translator does not expand; skip that handler rather than rejecting the stage.
                if (_threads.Count > savedThreads) _threads.RemoveRange(savedThreads, _threads.Count - savedThreads);
            }
        }
        TranslateThreads();

        foreach (var (written, id) in _pending) _flows.Add(written.Document(id));
        // The numbers of the effects the script names, read now that the flows are whole.
        foreach (var (written, _) in _pending)
            foreach (var (expression, step) in written.Effects)
            {
                if (written.NumberOf(expression, step) is { } number) _effects.Add(number);
            }

        var layouts = new JsonObject();
        foreach (var (type, layout) in _layouts) layouts[type] = layout.Document();
        var natives = new JsonObject();
        foreach (var (signature, count) in _natives) natives[signature] = count;
        Document = new JsonObject
        {
            ["scene"] = name,
            ["lifecycle"] = new JsonArray(steps.Select(step => (JsonNode)step).ToArray()),
            ["classes"] = layouts,
            ["flows"] = _flows,
            ["natives"] = natives,
            ["expanded"] = new JsonArray(_expanded.Select(method => (JsonNode)method).ToArray()),
        };
    }

    /// <summary>The flows' ids in program order: the scene flow first, then each thread's.</summary>
    public IEnumerable<string> FlowIds => _flows.Select(flow => flow!["id"]!.GetValue<string>());

    private int ThreadProgram(string owner, string method)
    {
        // Every thread is a program of its own: the retail starts a thread of its own each time, so two threads of one
        // method run beside each other.
        _threads.Add((owner, method));
        return _threads.Count;
    }

    /// <summary>
    /// The scene's cast, made as the retail's runtime makes it once the scene is constructed and before its own
    /// <c>init</c>. SCENE_instance (0x25a210) goes through the scene class's own instance fields: each whose class is a
    /// <c>xeno/Chr</c> or <c>xeno/Unit</c> and declares <c>init()V</c> gets a new object of that class, constructed with the
    /// scene (its <c>(Lscene;)V</c> constructor, when it has one), then its <c>init()</c> runs and the field holds it; the
    /// object's own fields of the scene's class are given the scene. A place's script (STAGE_instance, 0x25ae30) does the
    /// same for <c>xeno/Chr</c> fields alone, and runs only their <c>init()</c>. SCE01003B1's Allen, Shion, KOS-MOS and
    /// operator are made this way; nothing in the script makes them.
    /// </summary>
    private void Cast(Flow flow, Frame frame, JavaClass main, Value scene, Func<string> next)
    {
        bool stage = IsSubclass(main.Name, "xeno/Stage");
        foreach (var field in main.Fields)
        {
            if (field.IsStatic || TypeOf(field.Descriptor) is not { Length: > 0 } type || !_classes.ContainsKey(type)) continue;
            if (!IsSubclass(type, "xeno/Chr") && (stage || !IsSubclass(type, "xeno/Unit"))) continue;
            if (Resolve(type, "init", "()V") is not { Method.Code: not null }) continue;
            LayoutOf(type);
            int made = flow.Local('A');
            flow.Effect(new JsonObject { ["set"] = "local", ["slot"] = made, ["k"] = "A", ["v"] = new JsonObject { ["new"] = type } });
            var value = new Value(Local(made, 'A'), 'A', type);
            string outer = $"(L{main.Name};)V";
            if (!stage && Resolve(type, "<init>", outer) is { Method.Code: not null })
            {
                string constructed = next();
                Invoke(frame, false, type, "<init>", outer, value, new[] { scene }, constructed, null);
                if (!flow.Open) flow.Begin(constructed);
            }
            string ready = next();
            Invoke(frame, false, type, "init", "()V", value, Array.Empty<Value>(), ready, null);
            if (!flow.Open) flow.Begin(ready);
            var (kind, slot) = Field(main.Name, field.Name, false);
            flow.Effect(new JsonObject { ["set"] = "field", ["slot"] = slot, ["k"] = kind.ToString(), ["of"] = scene.Expression.DeepClone(), ["v"] = value.Expression.DeepClone() });
            if (_classes.TryGetValue(type, out var madeClass))
                foreach (var back in madeClass.Fields)
                    if (!back.IsStatic && TypeOf(back.Descriptor) == main.Name)
                    {
                        var (backKind, backSlot) = Field(type, back.Name, false);
                        flow.Effect(new JsonObject { ["set"] = "field", ["slot"] = backSlot, ["k"] = backKind.ToString(), ["of"] = value.Expression.DeepClone(), ["v"] = scene.Expression.DeepClone() });
                    }
        }
    }

    // ---- Classes ----

    private sealed class Layout
    {
        public readonly Dictionary<string, (char Kind, int Slot)> Fields = new(StringComparer.Ordinal), Statics = new(StringComparer.Ordinal);
        public readonly int[] Count = new int[3], StaticCount = new int[3];
        public string? Super;
        public JsonObject Document()
        {
            static JsonObject Slots(Dictionary<string, (char Kind, int Slot)> fields)
            {
                var slots = new JsonObject();
                foreach (var (name, (kind, slot)) in fields) slots[name] = $"{kind}{slot}";
                return slots;
            }
            return new JsonObject
            {
                ["super"] = Super,
                ["ints"] = Count[0], ["floats"] = Count[1], ["references"] = Count[2],
                ["static_ints"] = StaticCount[0], ["static_floats"] = StaticCount[1], ["static_references"] = StaticCount[2],
                ["fields"] = Slots(Fields), ["statics"] = Slots(Statics),
            };
        }
    }

    private static int KindIndex(char kind) => kind switch { 'I' => 0, 'F' => 1, 'A' => 2, _ => throw new InvalidDataException($"Unsupported value kind {kind}.") };

    private static char Kind(string descriptor) => descriptor[0] switch
    {
        'I' or 'Z' or 'B' or 'C' or 'S' => 'I',
        'F' => 'F',
        // The game's scripts use a double only to compare a number with another; the game works in floats.
        'D' => 'F',
        'L' or '[' => 'A',
        _ => throw new InvalidDataException($"Scripts are translated without 64-bit values; {descriptor} is not supported."),
    };

    private static string TypeOf(string descriptor) => descriptor[0] switch
    {
        'L' => descriptor[1..^1],
        '[' => descriptor,
        _ => "",
    };

    private Layout LayoutOf(string type)
    {
        if (_layouts.TryGetValue(type, out var layout)) return layout;
        layout = new Layout();
        if (_classes.TryGetValue(type, out var declared))
        {
            if (declared.Super is { } super && super != ObjectClass)
            {
                var inherited = LayoutOf(super);
                foreach (var field in inherited.Fields) layout.Fields[field.Key] = field.Value;
                Array.Copy(inherited.Count, layout.Count, 3);
                layout.Super = super;
            }
            foreach (var field in declared.Fields)
            {
                char kind = Kind(field.Descriptor);
                if (field.IsStatic) layout.Statics[field.Name] = (kind, layout.StaticCount[KindIndex(kind)]++);
                else layout.Fields[field.Name] = (kind, layout.Count[KindIndex(kind)]++);
            }
        }
        _layouts[type] = layout;
        return layout;
    }

    private (char Kind, int Slot) Field(string type, string name, bool isStatic)
    {
        for (string? at = type; at != null; at = _classes.TryGetValue(at, out var declared) ? declared.Super : null)
        {
            var layout = LayoutOf(at);
            if ((isStatic ? layout.Statics : layout.Fields).TryGetValue(name, out var slot)) return slot;
            if (!isStatic) break;
        }
        throw new InvalidDataException($"{type} has no {(isStatic ? "static " : "")}field {name}.");
    }

    private (JavaClass Class, JavaClass.Member Method)? Resolve(string type, string name, string descriptor)
    {
        for (string? at = type; at != null && _classes.TryGetValue(at, out var declared); at = declared.Super)
            if (declared.Method(name, descriptor) is { } method) return (declared, method);
        return null;
    }

    private bool IsSubclass(string type, string of)
    {
        for (string? at = type; at != null && _classes.TryGetValue(at, out var declared); at = declared.Super)
            if (at == of) return true;
        return false;
    }

    /// <summary>
    /// The script method a name gives on a receiver: the method of the receiver's own class, or the method of a
    /// subclass of it that has one. The retail's VM looks the method up on the receiver when a script starts it.
    /// </summary>
    /// <param name="type">The receiver's class, as the script declares it.</param>
    /// <param name="name">The name the script gives the method.</param>
    private (JavaClass Class, JavaClass.Member Method)? ScriptMethod(string type, string name)
    {
        if (type.Length > 0 && Resolve(type, name, "()V") is { } own && own.Method.Code != null) return own;
        foreach (var candidate in _classes.Values.OrderBy(candidate => candidate.Name, StringComparer.Ordinal))
            if (candidate.Method(name, "()V") is { Code: not null } method && (type.Length == 0 || IsSubclass(candidate.Name, type)))
                return (candidate, method);
        return null;
    }

    // ---- Flows ----

    private readonly record struct Value(JsonNode Expression, char Kind, string Type)
    {
        public string? Constant => Expression is JsonObject { Count: 1 } literal && literal["s"] is JsonValue text ? text.GetValue<string>() : null;
        /// <summary>The number a constant expression holds; none when it is not a number the script wrote down.</summary>
        public int? Integer => Expression is JsonObject { Count: 1 } literal && literal["i"] is JsonValue number ? number.GetValue<int>() : null;
    }

    private static JsonObject Local(int slot, char kind) => new() { ["l"] = slot, ["k"] = kind.ToString() };

    /// <summary>One flow being written: its typed slots and its nodes, each with one automatic transition or a test.</summary>
    private sealed class Flow(SceneTranslation owner)
    {
        public readonly SceneTranslation Owner = owner;
        public readonly JsonObject Nodes = new();
        public readonly int[] Slots = new int[3];
        /// <summary>Whether the flow is a thread the script started (Chr.start, Thread.start), which a motion can hold.</summary>
        public bool Thread;
        private int _labels;
        private string? _node = "entry";
        private readonly JsonArray _effects = new();

        public int Local(char kind) => Slots[KindIndex(kind)]++;
        public string Label(string hint) => $"{hint}{_labels++}";
        public bool Open => _node != null;

        /// <summary>The numbers the flow writes into its locals, in the order it writes them.</summary>
        public readonly List<(int Slot, int Step, int Value, int Alias)> Writes = new();

        /// <summary>The numbers the flow writes into the effects the game makes, and where it writes them.</summary>
        public readonly List<(JsonNode Expression, int Step)> Effects = new();

        /// <summary>The number of the steps the flow holds, which tells where a write stands in it.</summary>
        private int _steps;

        /// <summary>The number of the steps the flow holds, which tells where a write stands in it.</summary>
        public int Steps => _steps;

        public void Effect(JsonNode effect)
        {
            if (_node == null) throw new InvalidOperationException("Code after a flow's end.");
            _effects.Add(effect);
            int step = _steps++;
            // The number a local holds, so that the number the game names an effect by can be read. A local is written
            // more than once, so the write that counts is the one before the step that reads it.
            if (effect is JsonObject held && held["set"] is JsonValue set && set.GetValue<string>() == "local"
                && held["k"] is JsonValue kind && kind.GetValue<string>() == "I" && held["slot"] is JsonValue slot)
            {
                int at = Number(held["slot"]);
                int value = 0, alias = -1;
                if (held["v"] is JsonObject written)
                {
                    if (written["i"] is JsonValue) value = Number(written["i"]);
                    else if (written["l"] is JsonValue) alias = Number(written["l"]);
                }
                Writes.Add((at, step, value, alias));
            }
        }

        /// <summary>The number a node of the flow holds, in whichever of the retail's own kinds it is written.</summary>
        public static int Number(JsonNode? node)
        {
            if (node is not JsonValue value) return 0;
            if (value.TryGetValue<int>(out int number)) return number;
            if (value.TryGetValue<short>(out short small)) return small;
            if (value.TryGetValue<sbyte>(out sbyte signed)) return signed;
            if (value.TryGetValue<byte>(out byte tiny)) return tiny;
            return 0;
        }

        /// <summary>The number an expression holds, as the flow held it where the expression stands.</summary>
        /// <param name="expression">The expression the number is read from.</param>
        /// <param name="step">The step the expression stands at; the locals hold what they held before it.</param>
        public int? NumberOf(JsonNode expression, int step)
        {
            if (expression is not JsonObject local || local["l"] is not JsonValue) return null;
            int at = Number(local["l"]);
            for (int hop = 0; hop < 8; hop++)
            {
                int value = 0, alias = -1;
                bool found = false;
                foreach (var write in Writes)
                    if (write.Slot == at && write.Step < step)
                    {
                        found = true;
                        value = write.Value;
                        alias = write.Alias;
                    }
                if (!found) return null;
                if (alias < 0) return value;
                at = alias;
            }
            return null;
        }

        private JsonObject Transition(JsonArray? commands)
        {
            var transition = new JsonObject { ["automatic"] = true };
            if (_effects.Count > 0) transition["effects"] = new JsonArray(_effects.Select(effect => effect!.DeepClone()).ToArray());
            _effects.Clear();
            if (commands != null) transition["commands"] = commands;
            return transition;
        }

        /// <summary>Ends the open node with its effects (and an awaited command) and continues at <paramref name="to"/>.</summary>
        public void Jump(string to, JsonArray? commands = null)
        {
            var transition = Transition(commands);
            transition["to"] = to;
            Nodes[_node!] = new JsonObject { ["transitions"] = new JsonArray(transition) };
            _node = null;
        }

        /// <summary>Ends the open node with a test: the first true condition's destination, else <paramref name="otherwise"/>.</summary>
        public void Test(IReadOnlyList<(JsonNode When, string To)> cases, string otherwise)
        {
            var transitions = new JsonArray();
            foreach (var (when, to) in cases) transitions.Add(new JsonObject { ["automatic"] = true, ["when"] = when.DeepClone(), ["to"] = to });
            transitions.Add(new JsonObject { ["automatic"] = true, ["to"] = otherwise });
            // Effects run before the test, so a node with effects continues into a separate test node.
            if (_effects.Count > 0) { string test = Label("test"); Jump(test); _node = test; }
            Nodes[_node!] = new JsonObject { ["transitions"] = transitions };
            _node = null;
        }

        public void End(string reason)
        {
            var transition = Transition(null);
            transition["end"] = reason;
            Nodes[_node!] = new JsonObject { ["transitions"] = new JsonArray(transition) };
            _node = null;
        }

        public void Begin(string node)
        {
            if (_node != null) Jump(node);
            if (Nodes.ContainsKey(node)) throw new InvalidOperationException($"Flow node {node} is written twice.");
            _node = node;
        }

        public JsonObject Document(string flowId)
        {
            Fold();
            return new()
            {
                ["id"] = flowId,
                ["slots"] = new JsonObject { ["ints"] = Slots[0], ["floats"] = Slots[1], ["references"] = Slots[2] },
                ["flow"] = new JsonObject { ["id"] = flowId, ["entry"] = "entry", ["nodes"] = Nodes },
            };
        }

        private static JsonObject? Plain(JsonNode? node) =>
            node!["transitions"]!.AsArray() is { Count: 1 } only && only[0] is JsonObject transition && !transition.ContainsKey("when") ? transition : null;

        /// <summary>
        /// Folds the expansion's bookkeeping away: a node that only passes control on is skipped, and a node reached only
        /// from one plain transition joins it, its effects after the transition's.
        /// </summary>
        private void Fold()
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                var through = new Dictionary<string, string>();
                foreach (var (name, node) in Nodes)
                    if (name != "entry" && Plain(node) is { } transition && transition.Count == 2 && transition["to"] is JsonValue to && to.GetValue<string>() != name)
                        through[name] = to.GetValue<string>();
                string Final(string name) { for (int hops = 0; through.TryGetValue(name, out var next) && hops < 64; hops++) name = next; return name; }
                var incoming = new Dictionary<string, int>();
                foreach (var (_, node) in Nodes)
                    foreach (var transition in node!["transitions"]!.AsArray())
                        if (transition!["to"] is JsonValue to)
                        {
                            string target = Final(to.GetValue<string>());
                            if (target != to.GetValue<string>()) { transition["to"] = target; changed = true; }
                            incoming[target] = incoming.GetValueOrDefault(target) + 1;
                        }
                foreach (string name in through.Keys) if (incoming.GetValueOrDefault(name) == 0) { Nodes.Remove(name); changed = true; }
                foreach (string name in Nodes.Select(node => node.Key).ToList())
                {
                    if (!Nodes.ContainsKey(name) || Plain(Nodes[name]) is not { } first || first.ContainsKey("commands") || first["to"] is not JsonValue to) continue;
                    string next = to.GetValue<string>();
                    if (next == "entry" || next == name || incoming.GetValueOrDefault(next) != 1 || Plain(Nodes[next]) is not { } second) continue;
                    var effects = first["effects"] as JsonArray ?? new JsonArray();
                    first.Remove("effects"); first.Remove("to");
                    if (second["effects"] is JsonArray more) foreach (var effect in more.ToList()) { more.Remove(effect); effects.Add(effect); }
                    if (effects.Count > 0) first["effects"] = effects;
                    foreach (var property in second.ToList())
                        if (property.Key is not ("automatic" or "effects")) { second.Remove(property.Key); first[property.Key] = property.Value; }
                    Nodes.Remove(next);
                    incoming.Remove(next);
                    changed = true;
                }
            }
        }
    }

    /// <summary>One expansion of a method at one call site: its locals' slots and where its returns continue.</summary>
    private sealed class Frame(Flow flow, JavaClass type, Frame? caller, string? method)
    {
        public readonly Flow Flow = flow;
        public readonly JavaClass Class = type;
        public readonly Frame? Caller = caller;
        public readonly string? Method = method;
        public readonly int Id = flow.Owner._frames++;
        private readonly Dictionary<(int, char), int> _locals = new();
        private readonly Dictionary<(int, char), int> _stack = new();
        public string Return = "";
        public (char Kind, int Slot)? Result;
        public int Depth => Caller == null ? 0 : Caller.Depth + 1;

        public int Local(int index, char kind)
        {
            if (!_locals.TryGetValue((index, kind), out int slot)) _locals[(index, kind)] = slot = Flow.Local(kind);
            return slot;
        }

        public int Stack(int depth, char kind)
        {
            if (!_stack.TryGetValue((depth, kind), out int slot)) _stack[(depth, kind)] = slot = Flow.Local(kind);
            return slot;
        }

        public string Node(int pc) => $"m{Id}_{pc}";
    }

    private int _frames;

    /// <summary>
    /// Calls <paramref name="name"/> on <paramref name="receiver"/> (or statically) from the open node: a Java method is
    /// expanded and continues at <paramref name="resume"/>; a native is a call. Returns the call's value when it has one.
    /// </summary>
    private Value? Invoke(Frame caller, bool isStatic, string type, string name, string descriptor, Value? receiver, Value[] arguments, string resume, (char Kind, int Slot)? result, bool special = false)
    {
        var flow = caller.Flow;
        char? returns = descriptor[^1] == 'V' ? null : Kind(descriptor[(descriptor.IndexOf(')') + 1)..]);
        string signature = $"{type}.{name}{descriptor}";

        // The game creates an effect with the number of one: the number the retail's table of the effects names.
        if (signature == "xeno/Effect.<init>(I)V" && arguments.Length == 1 && flow.NumberOf(arguments[0].Expression, flow.Steps) is { } number)
            _effects.Add(number);

        if (signature == "xeno/Stage.setVisible(IZ)V" && arguments.Length == 2
            && (arguments[0].Expression is JsonObject { } literal && literal["i"] is JsonValue written ? Flow.Number(written) : flow.NumberOf(arguments[0].Expression, flow.Steps)) is >= 0 and var part)
            _stageParts.Add(part);

        // An object numbered below 0x1000 is one of the map's own units (Unit_CreateUwamono): its part of the map is
        // kept apart, for the field to stand it where the part is and to take the part away when it breaks.
        if (type == "xeno/Uwamono" && name == "<init>" && descriptor.StartsWith("(IS", StringComparison.Ordinal) && arguments.Length >= 2
            && (arguments[0].Expression is JsonObject { } unitLiteral && unitLiteral["i"] is JsonValue unitWritten ? Flow.Number(unitWritten) : flow.NumberOf(arguments[0].Expression, flow.Steps)) is > 0 and < 0x1000 and var unitPart)
            _stageParts.Add(unitPart);

        // Chr.talkto and Chr.touchto bind a stage method by constant name.
        if (signature is "xeno/Chr.talkto(Ljava/lang/String;)V" or "xeno/Chr.touchto(Ljava/lang/String;)V"
            && arguments.Length == 1 && arguments[0].Constant is { Length: > 0 } handler && _interactionSet.Add(handler))
            _interactions.Add(handler);

        // Strings are the runtime's own; a thread's target names its flow.
        if (type is "java/lang/String" or "java/lang/StringBuffer" || type == ObjectClass && name != "<init>")
            return Native(flow, signature, isStatic, receiver, arguments, returns, resume, result);
        if (type == ThreadClass && name == "create" && descriptor == "(Ljava/lang/Object;Ljava/lang/String;)Lxeno/vm/Thread;")
        {
            string method = arguments[1].Constant ?? throw new InvalidDataException("A thread is created for a method named at run time.");
            int program = ThreadProgram(arguments[0].Type, method);
            var thread = new JsonObject { ["thread"] = program, ["target"] = arguments[0].Expression.DeepClone() };
            return Store(flow, thread, 'A', ThreadClass, resume, result);
        }
        if (type == ThreadClass && name == "create" && descriptor == "()Lxeno/vm/Thread;")
        {
            var thread = new JsonObject { ["thread"] = -1 };
            return Store(flow, thread, 'A', ThreadClass, resume, result);
        }
        if (type == ThreadClass && name == "setTarget" && descriptor == "(Ljava/lang/Object;Ljava/lang/String;)V"
            && arguments.Length == 2 && arguments[1].Constant is { Length: > 0 } targetMethod)
        {
            int program = ThreadProgram(arguments[0].Type, targetMethod);
            flow.Effect(new JsonObject
            {
                ["set_target"] = receiver!.Value.Expression.DeepClone(),
                ["program"] = program,
                ["target"] = arguments[0].Expression.DeepClone(),
            });
            return null;
        }
        if (type == ThreadClass && name is "start" or "stop" && descriptor == "()V")
        {
            flow.Effect(new JsonObject { [name] = receiver!.Value.Expression.DeepClone() });
            return null;
        }
        // The retail's start(1, name) runs the script method the name gives on the receiver, on a thread of its own.
        if (!isStatic && name == "start" && descriptor == "(ILjava/lang/Object;)V" && arguments.Length == 2
            && arguments[0].Integer is 1 && arguments[1].Constant is { } script && receiver is { } called
            && ScriptMethod(called.Type, script) is { } started)
        {
            int program = ThreadProgram(started.Class.Name, script);
            int held = flow.Local('A');
            flow.Effect(Assign(held, 'A', new JsonObject { ["thread"] = program, ["target"] = called.Expression.DeepClone() }));
            flow.Effect(new JsonObject { ["start"] = Local(held, 'A') });
            return null;
        }
        if (signature == "xeno/vm/System.sleep(I)V")
        {
            flow.Jump(resume, new JsonArray(new JsonObject { ["type"] = "wait", ["args"] = new JsonObject { ["ticks"] = arguments[0].Expression.DeepClone() }, ["await"] = true }));
            return null;
        }
        // A motion whose last argument is true holds the thread that plays it until it has played through: CHR_motion
        // (0x2fe5f8) parks the calling thread on the character (SCE01002's c2_3 plays Allen's motion 259 to frame 210,
        // then from 210 on). The flow asks the character each tick whether its motion still plays. It parks only a
        // thread that is marked for it (+0x24 bit 0x40): the scene's own flow goes on, as the longplay's SCE01002 does
        // past its main flow's mtn(262, …, true); the threads the script starts wait.
        if (flow.Thread && signature is "xeno/Chr.mtn(IIFZ)V" or "xeno/Chr.mtn(IIIIIFZ)V" && arguments[^1].Integer is 1 && receiver is { } mover)
        {
            Native(flow, signature, false, mover, arguments, null, resume, null);
            int held = flow.Local('A');
            flow.Effect(Assign(held, 'A', mover.Expression));
            _natives[Wol.Games.Saga.Runtime.SceneScript.MotionPlaying] = _natives.GetValueOrDefault(Wol.Games.Saga.Runtime.SceneScript.MotionPlaying) + 1;
            var playing = new JsonObject { ["call"] = Wol.Games.Saga.Runtime.SceneScript.MotionPlaying, ["args"] = new JsonArray(), ["this"] = Local(held, 'A') };
            string check = flow.Label("motion"), sleep = flow.Label("motion");
            flow.Begin(check);
            flow.Test(new[] { ((JsonNode)new JsonObject { ["cmp"] = "eq", ["a"] = playing, ["b"] = new JsonObject { ["i"] = 0 } }, resume) }, sleep);
            flow.Begin(sleep);
            flow.Jump(check, new JsonArray(new JsonObject { ["type"] = "wait", ["args"] = new JsonObject { ["ticks"] = new JsonObject { ["i"] = 1 } }, ["await"] = true }));
            return null;
        }
        if (signature == "xeno/vm/System.waitFor(Ljava/lang/Object;)V")
        {
            // The VM's waitFor resumes once the awaited thread has ended; checked each tick like the library's waits.
            int held = flow.Local('A');
            flow.Effect(new JsonObject { ["set"] = "local", ["slot"] = held, ["k"] = "A", ["v"] = arguments[0].Expression.DeepClone() });
            string check = flow.Label("waitfor"), sleep = flow.Label("waitfor");
            flow.Begin(check);
            flow.Test(new[] { ((JsonNode)new JsonObject { ["ended"] = Local(held, 'A') }, resume) }, sleep);
            flow.Begin(sleep);
            flow.Jump(check, new JsonArray(new JsonObject { ["type"] = "wait", ["args"] = new JsonObject { ["ticks"] = new JsonObject { ["i"] = 1 } }, ["await"] = true }));
            return null;
        }
        if (signature == "xeno/util/Runtime.mpeg2(Ljava/lang/String;)V")
        {
            flow.Jump(resume, new JsonArray(new JsonObject { ["type"] = "movie", ["args"] = new JsonObject { ["name"] = arguments[0].Expression.DeepClone() }, ["await"] = true }));
            return null;
        }

        // Virtual calls dispatch on the receiver's class; each class overriding the method gets its own expansion.
        var target = Resolve(type, name, descriptor);
        if (target == null || target.Value.Method.IsNative || target.Value.Method.Code == null)
        {
            if (target == null && !_classes.ContainsKey(type)) throw new InvalidDataException($"{signature} is not in the scene or the library.");
            return Native(flow, signature, isStatic, receiver, arguments, returns, resume, result);
        }
        var overrides = new List<JavaClass>();
        if (!isStatic && !special && name != "<init>")
            foreach (var other in _classes.Values)
                if (other.Name != target.Value.Class.Name && IsSubclass(other.Name, receiver!.Value.Type == "" ? type : receiver.Value.Type) && other.Method(name, descriptor) is { Code: not null })
                    overrides.Add(other);

        var parameters = Parameters(descriptor);
        (char Kind, int Slot)? value = returns is { } kind ? result ?? (kind, flow.Local(kind)) : null;
        // Arguments are held in the callee's parameter slots before its code runs.
        void Expand(JavaClass declared, JavaClass.Member method)
        {
            for (var at = caller; at != null; at = at.Caller)
                if (at.Class.Name == declared.Name && at.Method == method.Name + method.Descriptor)
                    throw new InvalidDataException($"{declared.Name}.{method.Name}{method.Descriptor} is recursive.");
            if (caller.Depth >= MaximumDepth) throw new InvalidDataException($"Calls nest deeper than {MaximumDepth} at {declared.Name}.{method.Name}.");
            var frame = new Frame(flow, declared, caller, method.Name + method.Descriptor) { Return = resume, Result = value };
            int local = 0;
            if (!method.IsStatic) flow.Effect(Assign(frame.Local(local++, 'A'), 'A', receiver!.Value.Expression));
            for (int i = 0; i < parameters.Count; i++)
            {
                flow.Effect(Assign(frame.Local(local, parameters[i]), parameters[i], arguments[i].Expression));
                local++;
            }
            _expanded.Add($"{declared.Name}.{method.Name}{method.Descriptor}");
            Translate(frame, method);
        }

        if (overrides.Count == 0) Expand(target.Value.Class, target.Value.Method);
        else
        {
            // Most derived first, so a subclass's override wins over its parent's.
            overrides.Sort((a, b) => IsSubclass(a.Name, b.Name) ? -1 : IsSubclass(b.Name, a.Name) ? 1 : string.CompareOrdinal(a.Name, b.Name));
            int held = flow.Local('A');
            flow.Effect(Assign(held, 'A', receiver!.Value.Expression));
            receiver = receiver.Value with { Expression = Local(held, 'A') };
            var cases = new List<(JsonNode, string)>();
            var labels = new List<string>();
            foreach (var other in overrides)
            {
                string label = flow.Label("dispatch");
                cases.Add((new JsonObject { ["is"] = other.Name, ["a"] = Local(held, 'A') }, label));
                labels.Add(label);
            }
            string fallback = flow.Label("dispatch");
            flow.Test(cases, fallback);
            for (int i = 0; i < overrides.Count; i++)
            {
                flow.Begin(labels[i]);
                Expand(overrides[i], overrides[i].Method(name, descriptor)!);
            }
            flow.Begin(fallback);
            Expand(target.Value.Class, target.Value.Method);
        }
        return value is { } held2 ? new Value(Local(held2.Slot, held2.Kind), held2.Kind, returns == 'A' ? TypeOf(descriptor[(descriptor.IndexOf(')') + 1)..]) : "") : null;
    }

    private Value? Native(Flow flow, string signature, bool isStatic, Value? receiver, Value[] arguments, char? returns, string resume, (char Kind, int Slot)? result)
    {
        _natives[signature] = _natives.GetValueOrDefault(signature) + 1;
        var call = new JsonObject { ["call"] = signature, ["args"] = new JsonArray(arguments.Select(argument => argument.Expression.DeepClone()).ToArray()) };
        if (!isStatic) call["this"] = receiver!.Value.Expression.DeepClone();
        if (returns is not { } kind)
        {
            flow.Effect(call);
            return null;
        }
        string descriptor = signature[(signature.IndexOf(')') + 1)..];
        return Store(flow, call, kind, TypeOf(descriptor), resume, result);
    }

    private static Value Store(Flow flow, JsonObject expression, char kind, string type, string resume, (char Kind, int Slot)? result)
    {
        int slot = result?.Slot ?? flow.Local(kind);
        flow.Effect(Assign(slot, kind, expression));
        return new Value(Local(slot, kind), kind, type);
    }

    private static JsonObject Assign(int slot, char kind, JsonNode value) => new() { ["set"] = "local", ["slot"] = slot, ["k"] = kind.ToString(), ["v"] = value.DeepClone() };

    private static List<char> Parameters(string descriptor)
    {
        var kinds = new List<char>();
        for (int at = 1; descriptor[at] != ')';)
        {
            int start = at;
            while (descriptor[at] == '[') at++;
            if (descriptor[at] == 'L') at = descriptor.IndexOf(';', at);
            at++;
            kinds.Add(Kind(descriptor[start..at]));
        }
        return kinds;
    }

    private static List<string> ParameterTypes(string descriptor)
    {
        var types = new List<string>();
        for (int at = 1; descriptor[at] != ')';)
        {
            int start = at;
            while (descriptor[at] == '[') at++;
            if (descriptor[at] == 'L') at = descriptor.IndexOf(';', at);
            at++;
            types.Add(TypeOf(descriptor[start..at]));
        }
        return types;
    }

    // ---- Bytecode ----

    private static int Length(byte[] code, int pc)
    {
        int op = code[pc];
        switch (op)
        {
            case 0x10: case 0x12: case 0x15: case 0x16: case 0x17: case 0x18: case 0x19: case 0x36: case 0x37: case 0x38: case 0x39: case 0x3a: case 0xa9: case 0xbc: return 2;
            case 0x11: case 0x13: case 0x14: case 0x84: case 0xb2: case 0xb3: case 0xb4: case 0xb5: case 0xb6: case 0xb7: case 0xb8: case 0xbb: case 0xbd: case 0xc0: case 0xc1: case 0xc6: case 0xc7: return 3;
            case 0xc5: return 4;
            case 0xb9: case 0xc8: case 0xc9: return 5;
            case 0xaa:
            {
                int at = (pc + 4) & ~3;
                int low = BinaryPrimitives.ReadInt32BigEndian(code.AsSpan(at + 4)), high = BinaryPrimitives.ReadInt32BigEndian(code.AsSpan(at + 8));
                return at + 12 + 4 * (high - low + 1) - pc;
            }
            case 0xab:
            {
                int at = (pc + 4) & ~3;
                return at + 8 + 8 * BinaryPrimitives.ReadInt32BigEndian(code.AsSpan(at + 4)) - pc;
            }
            case 0xc4: return code[pc + 1] == 0x84 ? 6 : 4;
            default: return op is >= 0x99 and <= 0xa8 ? 3 : 1;
        }
    }

    private static short S16(byte[] code, int at) => BinaryPrimitives.ReadInt16BigEndian(code.AsSpan(at));
    private static int S32(byte[] code, int at) => BinaryPrimitives.ReadInt32BigEndian(code.AsSpan(at));

    /// <summary>Where control may go after the instruction at <paramref name="pc"/>, and whether it can fall through.</summary>
    private static (List<int> Targets, bool FallsThrough) Successors(byte[] code, int pc)
    {
        int op = code[pc];
        var targets = new List<int>();
        if (op is >= 0x99 and <= 0xa6 or 0xc6 or 0xc7) { targets.Add(pc + S16(code, pc + 1)); return (targets, true); }
        if (op == 0xa7) { targets.Add(pc + S16(code, pc + 1)); return (targets, false); }
        if (op == 0xaa)
        {
            int at = (pc + 4) & ~3, low = S32(code, at + 4), high = S32(code, at + 8);
            targets.Add(pc + S32(code, at));
            for (int i = 0; i <= high - low; i++) targets.Add(pc + S32(code, at + 12 + 4 * i));
            return (targets, false);
        }
        if (op == 0xab)
        {
            int at = (pc + 4) & ~3, count = S32(code, at + 4);
            targets.Add(pc + S32(code, at));
            for (int i = 0; i < count; i++) targets.Add(pc + S32(code, at + 12 + 8 * i));
            return (targets, false);
        }
        if (op is >= 0xac and <= 0xb1 or 0xbf) return (targets, false);
        if (op is 0xa8 or 0xa9 or 0xc8 or 0xc9) throw new InvalidDataException($"Opcode 0x{op:x2} is not used by scene scripts.");
        return (targets, true);
    }

    private void Translate(Frame frame, JavaClass.Member method)
    {
        var code = method.Code!;
        var flow = frame.Flow;
        var leaders = new SortedSet<int> { 0 };
        for (int pc = 0; pc < code.Length; pc += Length(code, pc))
        {
            var (targets, falls) = Successors(code, pc);
            foreach (int target in targets) leaders.Add(target);
            if (targets.Count > 0 || !falls) leaders.Add(pc + Length(code, pc));
        }
        // The operand stack each block starts with: held in the frame's stack slots across the boundary.
        var entry = new Dictionary<int, char[]> { [0] = Array.Empty<char>() };
        var pending = new Stack<int>();
        pending.Push(0);
        var done = new HashSet<int>();
        flow.Jump(frame.Node(0));
        while (pending.Count > 0)
        {
            int start = pending.Pop();
            if (!done.Add(start)) continue;
            var stack = new List<Value>();
            foreach (char kind in entry[start]) stack.Add(new Value(Local(frame.Stack(stack.Count, kind), kind), kind, ""));
            flow.Begin(frame.Node(start));

            void Flow(int target)
            {
                var shape = stack.Select(value => value.Kind).ToArray();
                if (entry.TryGetValue(target, out var known))
                {
                    if (!known.SequenceEqual(shape)) throw new InvalidDataException($"{frame.Class.Name}.{frame.Method}: the stack differs where control meets at {target}.");
                }
                else entry[target] = shape;
                for (int depth = 0; depth < stack.Count; depth++)
                    flow.Effect(Assign(frame.Stack(depth, stack[depth].Kind), stack[depth].Kind, stack[depth].Expression));
                pending.Push(target);
            }

            int pc = start;
            while (true)
            {
                if (pc != start && leaders.Contains(pc)) { Flow(pc); flow.Jump(frame.Node(pc)); break; }
                if (pc >= code.Length) throw new InvalidDataException($"{frame.Class.Name}.{frame.Method} runs off its code.");
                bool open = Step(frame, code, ref pc, stack, Flow);
                if (!open) break;
            }
        }
    }

    private static readonly string[] Comparisons = { "eq", "ne", "lt", "ge", "gt", "le" };

    /// <summary>Translates one instruction; false once the block has ended.</summary>
    private bool Step(Frame frame, byte[] code, ref int pc, List<Value> stack, Action<int> flowTo)
    {
        var flow = frame.Flow;
        int op = code[pc], at = pc;
        pc += Length(code, at);
        Value Pop() { var value = stack[^1]; stack.RemoveAt(stack.Count - 1); return value with { Expression = value.Expression.DeepClone() }; }
        void Push(JsonNode expression, char kind, string type = "") => stack.Add(new Value(expression, kind, type));
        // A statement with values still on the stack holds them in slots first, so they keep the order Java gives them.
        // Values that only read a local stay unheld: effects cannot change locals, and a store to a local first holds
        // the stack values that read it (as in x++ used as a value).
        void Settle(int? local = null, char kind = ' ')
        {
            for (int depth = 0; depth < stack.Count; depth++)
            {
                var expression = stack[depth].Expression;
                if (local is { } stored ? !Reads(expression, stored, kind) : expression is JsonObject literal && (literal.ContainsKey("i") || literal.ContainsKey("f") || literal.ContainsKey("s") || literal.ContainsKey("null") || literal.ContainsKey("l"))) continue;
                int slot = flow.Local(stack[depth].Kind);
                flow.Effect(Assign(slot, stack[depth].Kind, stack[depth].Expression));
                stack[depth] = stack[depth] with { Expression = Local(slot, stack[depth].Kind) };
            }
        }
        JsonObject Binary(string name, char kind) { var b = Pop(); var a = Pop(); return new JsonObject { ["op"] = name, ["k"] = kind.ToString(), ["a"] = a.Expression, ["b"] = b.Expression }; }
        int Index() => code[at + 1];
        int Wide() => (code[at + 1] << 8) | code[at + 2];

        switch (op)
        {
            case 0x00: break;
            case 0x01: Push(new JsonObject { ["null"] = 0 }, 'A'); break;
            case >= 0x02 and <= 0x08: Push(new JsonObject { ["i"] = op - 0x03 }, 'I'); break;
            case >= 0x0b and <= 0x0d: Push(new JsonObject { ["f"] = (float)(op - 0x0b) }, 'F'); break;
            // The game's scripts use a double only to compare a number with another; the game works in floats.
            case 0x0e: Push(new JsonObject { ["f"] = 0f }, 'F'); break;
            case 0x0f: Push(new JsonObject { ["f"] = 1f }, 'F'); break;
            case 0x10: Push(new JsonObject { ["i"] = (sbyte)code[at + 1] }, 'I'); break;
            case 0x11: Push(new JsonObject { ["i"] = S16(code, at + 1) }, 'I'); break;
            case 0x12: case 0x13: case 0x14:
            {
                int index = op == 0x12 ? Index() : Wide();
                switch (frame.Class.Tag(index))
                {
                    case 3: Push(new JsonObject { ["i"] = frame.Class.Integer(index) }, 'I'); break;
                    case 4: Push(new JsonObject { ["f"] = frame.Class.Float(index) }, 'F'); break;
                    case 6: Push(new JsonObject { ["f"] = frame.Class.Float(index) }, 'F'); break;
                    case 8: Push(new JsonObject { ["s"] = frame.Class.String(index) }, 'A', "java/lang/String"); break;
                    default: throw new InvalidDataException($"ldc of constant tag {frame.Class.Tag(index)} is not supported.");
                }
                break;
            }
            case 0x15: case 0x17: case 0x19: { char kind = op == 0x15 ? 'I' : op == 0x17 ? 'F' : 'A'; Push(Local(frame.Local(Index(), kind), kind), kind); break; }
            case >= 0x1a and <= 0x1d: Push(Local(frame.Local(op - 0x1a, 'I'), 'I'), 'I'); break;
            case >= 0x22 and <= 0x25: Push(Local(frame.Local(op - 0x22, 'F'), 'F'), 'F'); break;
            case >= 0x2a and <= 0x2d:
            {
                int index = op - 0x2a;
                string type = index == 0 && frame.Method != null && !IsStaticFrame(frame) ? frame.Class.Name : "";
                if (index > 0 && frame.Method is { } signature) type = ArgumentType(frame, signature, index);
                Push(Local(frame.Local(index, 'A'), 'A'), 'A', type);
                break;
            }
            case 0x2e: case 0x30: case 0x32: case 0x33: case 0x34: case 0x35:
            {
                var index = Pop(); var array = Pop();
                char kind = op == 0x30 ? 'F' : op == 0x32 ? 'A' : 'I';
                string type = op == 0x32 && array.Type.StartsWith("[", StringComparison.Ordinal) ? TypeOf(array.Type[1..]) : "";
                Push(new JsonObject { ["aget"] = kind.ToString(), ["of"] = array.Expression, ["at"] = index.Expression }, kind, type);
                break;
            }
            case 0x36: case 0x38: case 0x3a:
            {
                char kind = op == 0x36 ? 'I' : op == 0x38 ? 'F' : 'A';
                var value = Pop(); Settle(frame.Local(Index(), kind), kind);
                flow.Effect(Assign(frame.Local(Index(), kind), kind, value.Expression));
                break;
            }
            case >= 0x3b and <= 0x3e: { var value = Pop(); Settle(frame.Local(op - 0x3b, 'I'), 'I'); flow.Effect(Assign(frame.Local(op - 0x3b, 'I'), 'I', value.Expression)); break; }
            case >= 0x43 and <= 0x46: { var value = Pop(); Settle(frame.Local(op - 0x43, 'F'), 'F'); flow.Effect(Assign(frame.Local(op - 0x43, 'F'), 'F', value.Expression)); break; }
            case >= 0x4b and <= 0x4e: { var value = Pop(); Settle(frame.Local(op - 0x4b, 'A'), 'A'); flow.Effect(Assign(frame.Local(op - 0x4b, 'A'), 'A', value.Expression)); break; }
            case 0x4f: case 0x51: case 0x53: case 0x54: case 0x55: case 0x56:
            {
                var value = Pop(); var index = Pop(); var array = Pop(); Settle();
                char kind = op == 0x51 ? 'F' : op == 0x53 ? 'A' : 'I';
                flow.Effect(new JsonObject { ["set"] = "array", ["k"] = kind.ToString(), ["of"] = array.Expression, ["at"] = index.Expression, ["v"] = value.Expression, ["width"] = op switch { 0x54 => "byte", 0x55 => "char", 0x56 => "short", _ => "word" } });
                break;
            }
            case 0x57: Pop(); break;
            case 0x58: throw new InvalidDataException("pop2 is not used by scene scripts.");
            case 0x59: { Settle(); stack.Add(stack[^1]); break; }
            case 0x5a: { Settle(); var top = Pop(); var under = Pop(); stack.Add(top); stack.Add(under); stack.Add(top); break; }
            case 0x5c:
            {
                Settle();
                if (stack[^1].Kind is 'I' or 'F' or 'A' && stack.Count >= 2) { var b = stack[^1]; var a = stack[^2]; stack.Add(a); stack.Add(b); }
                break;
            }
            case 0x60: Push(Binary("add", 'I'), 'I'); break;
            case 0x62: Push(Binary("add", 'F'), 'F'); break;
            case 0x64: Push(Binary("sub", 'I'), 'I'); break;
            case 0x66: Push(Binary("sub", 'F'), 'F'); break;
            case 0x68: Push(Binary("mul", 'I'), 'I'); break;
            case 0x6a: Push(Binary("mul", 'F'), 'F'); break;
            case 0x6c: Push(Binary("div", 'I'), 'I'); break;
            case 0x6e: Push(Binary("div", 'F'), 'F'); break;
            case 0x70: Push(Binary("rem", 'I'), 'I'); break;
            case 0x72: Push(Binary("rem", 'F'), 'F'); break;
            case 0x74: Push(new JsonObject { ["op"] = "neg", ["k"] = "I", ["a"] = Pop().Expression }, 'I'); break;
            case 0x76: Push(new JsonObject { ["op"] = "neg", ["k"] = "F", ["a"] = Pop().Expression }, 'F'); break;
            case 0x78: Push(Binary("shl", 'I'), 'I'); break;
            case 0x7a: Push(Binary("shr", 'I'), 'I'); break;
            case 0x7c: Push(Binary("ushr", 'I'), 'I'); break;
            case 0x7e: Push(Binary("and", 'I'), 'I'); break;
            case 0x80: Push(Binary("or", 'I'), 'I'); break;
            case 0x82: Push(Binary("xor", 'I'), 'I'); break;
            case 0x84:
            {
                int slot = frame.Local(code[at + 1], 'I');
                Settle(slot, 'I');
                flow.Effect(Assign(slot, 'I', new JsonObject { ["op"] = "add", ["k"] = "I", ["a"] = Local(slot, 'I'), ["b"] = new JsonObject { ["i"] = (sbyte)code[at + 2] } }));
                break;
            }
            case 0x86: Push(new JsonObject { ["op"] = "i2f", ["a"] = Pop().Expression }, 'F'); break;
            // A double is kept as a float: the game's scripts only compare numbers with one another.
            case 0x87: Push(new JsonObject { ["op"] = "i2f", ["a"] = Pop().Expression }, 'F'); break;
            case 0x8b: Push(new JsonObject { ["op"] = "f2i", ["a"] = Pop().Expression }, 'I'); break;
            case 0x8d: Push(Pop().Expression, 'F'); break;
            case 0x8e: Push(new JsonObject { ["op"] = "f2i", ["a"] = Pop().Expression }, 'I'); break;
            case 0x90: Push(Pop().Expression, 'F'); break;
            case 0x91: Push(new JsonObject { ["op"] = "i2b", ["a"] = Pop().Expression }, 'I'); break;
            case 0x92: Push(new JsonObject { ["op"] = "i2c", ["a"] = Pop().Expression }, 'I'); break;
            case 0x93: Push(new JsonObject { ["op"] = "i2s", ["a"] = Pop().Expression }, 'I'); break;
            case 0x95: case 0x96: case 0x97: case 0x98:
            {
                var b = Pop(); var a = Pop();
                Push(new JsonObject { ["op"] = op is 0x95 or 0x97 ? "fcmpl" : "fcmpg", ["a"] = a.Expression, ["b"] = b.Expression }, 'I'); break;
            }
            case >= 0x99 and <= 0xa6: case 0xc6: case 0xc7:
            {
                JsonObject when;
                if (op <= 0x9e) when = new JsonObject { ["cmp"] = Comparisons[op - 0x99], ["a"] = Pop().Expression, ["b"] = new JsonObject { ["i"] = 0 } };
                else if (op <= 0xa4) { var b = Pop(); var a = Pop(); when = new JsonObject { ["cmp"] = Comparisons[op - 0x9f], ["a"] = a.Expression, ["b"] = b.Expression }; }
                else if (op <= 0xa6) { var b = Pop(); var a = Pop(); when = new JsonObject { ["cmp"] = op == 0xa5 ? "same" : "differ", ["a"] = a.Expression, ["b"] = b.Expression }; }
                else when = new JsonObject { ["cmp"] = op == 0xc6 ? "null" : "nonnull", ["a"] = Pop().Expression };
                int target = at + S16(code, at + 1);
                flowTo(target);
                flowTo(pc);
                flow.Test(new[] { ((JsonNode)when, frame.Node(target)) }, frame.Node(pc));
                return false;
            }
            case 0xa7: { int target = at + S16(code, at + 1); flowTo(target); flow.Jump(frame.Node(target)); return false; }
            case 0xaa: case 0xab:
            {
                var key = Pop();
                int held = flow.Local('I');
                flow.Effect(Assign(held, 'I', key.Expression));
                var (targets, _) = Successors(code, at);
                var cases = new List<(JsonNode, string)>();
                int align = (at + 4) & ~3;
                if (op == 0xaa)
                {
                    int low = S32(code, align + 4);
                    for (int i = 1; i < targets.Count; i++) cases.Add((new JsonObject { ["cmp"] = "eq", ["a"] = Local(held, 'I'), ["b"] = new JsonObject { ["i"] = low + i - 1 } }, frame.Node(targets[i])));
                }
                else
                    for (int i = 1; i < targets.Count; i++) cases.Add((new JsonObject { ["cmp"] = "eq", ["a"] = Local(held, 'I'), ["b"] = new JsonObject { ["i"] = S32(code, align + 8 + 8 * (i - 1)) } }, frame.Node(targets[i])));
                foreach (int target in targets.Distinct()) flowTo(target);
                flow.Test(cases, frame.Node(targets[0]));
                return false;
            }
            case >= 0xac and <= 0xb0:
            {
                var value = Pop();
                if (frame.Result is { } result) flow.Effect(Assign(result.Slot, result.Kind, value.Expression));
                if (frame.Caller == null) flow.End("complete"); else flow.Jump(frame.Return);
                return false;
            }
            case 0xb1:
                if (frame.Caller == null) flow.End("complete"); else flow.Jump(frame.Return);
                return false;
            case 0xb2: case 0xb3:
            {
                var reference = frame.Class.MemberReference(Wide());
                var (kind, slot) = Field(reference.Class, reference.Name, true);
                string owner = OwnerOf(reference.Class, reference.Name);
                if (op == 0xb2) Push(new JsonObject { ["sget"] = slot, ["k"] = kind.ToString(), ["c"] = owner }, kind, TypeOf(reference.Descriptor));
                else { var value = Pop(); Settle(); flow.Effect(new JsonObject { ["set"] = "static", ["c"] = owner, ["slot"] = slot, ["k"] = kind.ToString(), ["v"] = value.Expression }); }
                break;
            }
            case 0xb4:
            {
                var reference = frame.Class.MemberReference(Wide());
                var target = Pop();
                var (kind, slot) = Field(reference.Class, reference.Name, false);
                Push(new JsonObject { ["get"] = slot, ["k"] = kind.ToString(), ["of"] = target.Expression }, kind, TypeOf(reference.Descriptor));
                break;
            }
            case 0xb5:
            {
                var reference = frame.Class.MemberReference(Wide());
                var value = Pop(); var target = Pop(); Settle();
                var (kind, slot) = Field(reference.Class, reference.Name, false);
                // The number an effect is named by: the game writes it into the effect it makes. The number is
                // read when the flow is whole, because the local that holds it is written before the effect is made.
                if (reference.Name == "id" && reference.Class == "xeno/Effect") flow.Effects.Add((value.Expression.DeepClone(), flow.Steps));
                flow.Effect(new JsonObject { ["set"] = "field", ["slot"] = slot, ["k"] = kind.ToString(), ["of"] = target.Expression, ["v"] = value.Expression });
                break;
            }
            case 0xb6: case 0xb7: case 0xb8: case 0xb9:
            {
                var reference = frame.Class.MemberReference(Wide());
                var parameters = Parameters(reference.Descriptor);
                var arguments = new Value[parameters.Count];
                for (int i = arguments.Length - 1; i >= 0; i--) arguments[i] = Pop();
                Value? receiver = op == 0xb8 ? null : Pop();
                Settle();
                string resume = flow.Label("r");
                var result = Invoke(frame, op == 0xb8, reference.Class, reference.Name, reference.Descriptor, receiver, arguments, resume, null, op == 0xb7);
                if (!flow.Open) flow.Begin(resume);
                if (result is { } value) stack.Add(value);
                break;
            }
            case 0xbb: { var type = frame.Class.ClassName(Wide()); LayoutOf(type); Push(new JsonObject { ["new"] = type }, 'A', type); Settle(); break; }
            case 0xbc:
            {
                char kind = code[at + 1] == 6 ? 'F' : code[at + 1] is 7 or 11 ? throw new InvalidDataException("64-bit arrays are not supported.") : 'I';
                Push(new JsonObject { ["newarray"] = kind.ToString(), ["n"] = Pop().Expression }, 'A', kind == 'F' ? "[F" : "[I");
                Settle();
                break;
            }
            case 0xbd: { var type = frame.Class.ClassName(Wide()); Push(new JsonObject { ["newarray"] = "A", ["n"] = Pop().Expression }, 'A', "[L" + type + ";"); Settle(); break; }
            case 0xbe: Push(new JsonObject { ["len"] = Pop().Expression }, 'I'); break;
            case 0xbf: throw new InvalidDataException($"{frame.Class.Name}.{frame.Method} throws, which scene scripts are not translated with.");
            case 0xc0: { var type = frame.Class.ClassName(Wide()); var value = Pop(); stack.Add(value with { Type = type }); break; }
            case 0xc1: { var type = frame.Class.ClassName(Wide()); Push(new JsonObject { ["is"] = type, ["a"] = Pop().Expression }, 'I'); break; }
            default: throw new InvalidDataException($"{frame.Class.Name}.{frame.Method}: opcode 0x{op:x2} at {at} is not translated.");
        }
        return true;
    }

    /// <summary>Whether <paramref name="expression"/> reads local slot <paramref name="slot"/> of <paramref name="kind"/>.</summary>
    private static bool Reads(JsonNode? expression, int slot, char kind) => expression switch
    {
        JsonObject node when node["l"] is JsonValue local => local.GetValue<int>() == slot && node["k"]!.GetValue<string>()[0] == kind,
        JsonObject node => node.Any(property => Reads(property.Value, slot, kind)),
        JsonArray items => items.Any(item => Reads(item, slot, kind)),
        _ => false,
    };

    private string OwnerOf(string type, string field)
    {
        for (string? at = type; at != null && _classes.TryGetValue(at, out var declared); at = declared.Super)
            if (LayoutOf(at).Statics.ContainsKey(field)) return at;
        return type;
    }

    private static bool IsStaticFrame(Frame frame) => frame.Method != null && frame.Class.Methods.Any(method => method.Name + method.Descriptor == frame.Method && method.IsStatic);

    /// <summary>The declared type of reference local <paramref name="index"/> when it is a parameter.</summary>
    private static string ArgumentType(Frame frame, string signature, int index)
    {
        string descriptor = signature[signature.IndexOf('(')..];
        var types = ParameterTypes(descriptor);
        var kinds = Parameters(descriptor);
        int local = IsStaticFrame(frame) ? 0 : 1;
        for (int i = 0; i < types.Count; i++, local++)
            if (local == index) return kinds[i] == 'A' ? types[i] : "";
        return "";
    }
}
