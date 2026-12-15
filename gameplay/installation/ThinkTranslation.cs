// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace Wol.Games.Saga.Installation;

/// <summary>
/// Translates the battle overlay's think code into shared-engine flows at install time. The battle's enemy AI, its
/// tutorial messages and its cameras are programs for one small VM of the overlay (thinkExecSub); nothing here runs
/// them.
/// <para>
/// A program is a stream of halfwords: an opcode below 99, then the operands the command reads. An operand with bit 15
/// set names a register, otherwise it is a 15-bit signed number. Registers belong to the running context and may be
/// indirect (bit 14: the register holds a byte offset into the program's own image), and commands write the image's
/// data area, so the runtime keeps the image and the registers and the flows hand every command and operand to it as
/// a call (<c>think/NAME(I…)V</c> with the raw operand halfwords). Control flow is the flows' own: GO and BRA become
/// transitions, GOSUB and ONGOSUB are expanded in place at each call site (so a flow needs no call stack; recursion is
/// rejected), ONGO and ONGOSUB become tests, EXIT ends the flow, and the waiting commands become awaited waits.
/// </para>
/// </summary>
public static class ThinkTranslation
{
    /// <summary>The overlay's debug names of the commands (cmdStrTbl from entry 68), by opcode.</summary>
    public static readonly string[] Names =
    {
        "EXIT", "GO", "GOSUB", "RETURN", "BRA", "ONGO", "ONGOSUB", "RSET", "RINC", "RDEC", "RADD", "RSUB", "RMUL", "RDIV",
        "RMOD", "R_AND", "R_OR", "R_XOR", "R_NOT", "R_NEG", "RRRND", "RPUSH", "RPOP", "TBLGET", "TBLSET", "RPUT", "PRINT",
        "MEMDUMP", "CMDPUTON", "CMDPUTOFF", "NULL", "NULL", "MSGPOS", "MSG", "THINKSET", "THINKSET2", "BOOST", "STATCHK",
        "LINECHK", "UNITPARA_GET", "UNITPARA_SET", "UNITTBL", "UNIT_CREATE", "UNIT_CHANGE", "ATKTBL", "ATKSET",
        "ATKTBL_SORT", "ATKTBL_SORT_REV", "ATKTBL_SEARCH", "TECPARA_GET", "MONSSETNO_GET", "PARTYSIZE_GET", "LIGHT_AMB",
        "LIGHT_COL", "LIGHT_DIR", "CAM_REF_MODE", "CAM_CAM_MODE", "CAM_PERS_MODE", "CAM_BANK_MODE", "CAM_REF_MOVE_MODE",
        "CAM_CAM_MOVE_MODE", "CAM_PERS_MOVE_MODE", "CAM_BANK_MOVE_MODE", "CAM_LOCK", "CAM_COPY", "CAM_SET_POS",
        "CAM_SET_ACT", "CAM_SET_ACT2", "CAM_SET_ACT3", "CAM_OFFS_POS", "CAM_OFFS_ANG", "CAM_MOVE", "CAM_SHAKE",
        "CAM_CENTER_LENGTH", "CAM_UNIT_HEIGHT", "CAM_COORD_GET", "CAM_BANK", "CAM_PERS", "CAM_TBL_SET", "CAM_MOVE_STOP",
        "EVENT", "WAIT_EVENT", "WAIT_CNT", "WAIT_CAM_MOVE", "WAIT_MSG", "VPAD_ENEBLE", "VPAD_DISABLE", "VPAD_SET",
        "MAP_MULSET", "HP_PER_GET", "EVENT_SLOT_GET", "THINK_CAM_EVENT", "CF_ENCOUNT_GET", "CF_EVENT_GET", "THINKNO_GET",
        "STAT_GET", "STAT_SET", "STAT_RESET", "DEAD_TIME",
    };

    /// <summary>
    /// The operands each command reads, by opcode, as the overlay's command functions read them. The control commands
    /// (GO, GOSUB, BRA, ONGO, ONGOSUB) and the ones carrying text (PRINT, MSG) are laid out by the translation itself.
    /// </summary>
    private static readonly byte[] Operands =
    {
        0, 1, 1, 0, 4, 3, 3, 2, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 2, 1, 1, 3, 3, 1, 0, 2, 0, 0, 0, 0, 2, 1, 0, 0, 0, 3, 2,
        3, 3, 3, 4, 2, 3, 2, 2, 2, 4, 3, 1, 2, 3, 4, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 5, 8, 7, 3, 3, 5, 5, 1, 2, 3, 1, 1,
        1, 0, 2, 1, 1, 0, 0, 0, 0, 1, 4, 2, 1, 1, 1, 1, 1, 4, 4, 3, 2,
    };

    private const int Exit = 0, Go = 1, Gosub = 2, Return = 3, Bra = 4, Ongo = 5, Ongosub = 6, Print = 26, Msg = 33;
    private const int WaitEvent = 81, WaitCount = 82, WaitCamera = 83, WaitMessage = 84;

    /// <summary>The tests BRA names by its second operand: EQ, NE, GT, GE, LT, LE.</summary>
    private static readonly string[] Comparisons = { "eq", "ne", "gt", "ge", "lt", "le" };

    /// <summary>How deep subroutines nest, as the overlay's own return stack holds them.</summary>
    private const int MaximumDepth = 16;

    /// <summary>The call that reads an operand's value: a register's (direct or indirect) through the runtime.</summary>
    public const string ValueCall = "think/value(I)I";

    /// <summary>
    /// Translates a program into a document of flows, one for each entry, in the form the scene runner runs.
    /// </summary>
    /// <param name="name">The program's name, which the flows are named after (<c>name.entry</c>).</param>
    /// <param name="image">The program's image: its data area and its code.</param>
    /// <param name="entries">The entries the battle starts, by name and byte offset.</param>
    public static JsonObject Translate(string name, ReadOnlySpan<byte> image, IEnumerable<(string Name, int Offset)> entries)
    {
        var flows = new JsonArray();
        var natives = new SortedDictionary<string, int>(StringComparer.Ordinal);
        byte[] held = image.ToArray();
        foreach (var (entry, offset) in entries)
            flows.Add(Flow($"{name}.{entry}", held, offset, natives));
        var nativeTable = new JsonObject();
        foreach (var (signature, count) in natives) nativeTable[signature] = count;
        return new JsonObject { ["scene"] = name, ["classes"] = new JsonObject(), ["flows"] = flows, ["natives"] = nativeTable };
    }

    private static JsonObject Flow(string id, byte[] image, int entry, SortedDictionary<string, int> natives)
    {
        var nodes = new JsonObject();
        var pending = new Stack<(int At, int[] Returns)>();
        string Label(int at, int[] returns) => returns.Length == 0 ? $"a{at:x}" : $"a{at:x}_{string.Join('_', returns.Select(r => r.ToString("x")))}";
        string Visit(int at, int[] returns)
        {
            string label = Label(at, returns);
            if (!nodes.ContainsKey(label) && !pending.Any(p => Label(p.At, p.Returns) == label)) pending.Push((at, returns));
            return label;
        }
        int U16(int at) => at + 2 <= image.Length && at >= 0 ? BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(at)) : throw new InvalidOperationException($"{id}: code runs past its image at 0x{at:x}.");
        JsonNode Operand(int raw)
        {
            if ((raw & 0x8000) == 0) return new JsonObject { ["i"] = ((raw & 0x7fff) ^ 0x4000) - 0x4000 };
            natives[ValueCall] = natives.GetValueOrDefault(ValueCall) + 1;
            return new JsonObject { ["call"] = ValueCall, ["args"] = new JsonArray(new JsonObject { ["i"] = raw }) };
        }
        JsonObject Call(string command, IEnumerable<JsonNode> arguments, string descriptor, string result = "V")
        {
            string signature = $"think/{command}({descriptor}){result}";
            natives[signature] = natives.GetValueOrDefault(signature) + 1;
            return new JsonObject { ["call"] = signature, ["args"] = new JsonArray(arguments.ToArray()) };
        }
        JsonObject Raw(int raw) => new() { ["i"] = raw };
        void Node(string label, params JsonObject[] transitions) => nodes[label] = new JsonObject { ["transitions"] = new JsonArray(transitions) };
        JsonObject Step(string to, JsonObject? effect = null, JsonArray? commands = null)
        {
            var transition = new JsonObject { ["automatic"] = true, ["to"] = to };
            if (effect != null) transition["effects"] = new JsonArray(effect);
            if (commands != null) transition["commands"] = commands;
            return transition;
        }
        JsonArray Wait(JsonNode ticks) => new(new JsonObject { ["type"] = "wait", ["args"] = new JsonObject { ["ticks"] = ticks }, ["await"] = true });
        JsonObject End(string reason) => new() { ["automatic"] = true, ["end"] = reason };
        string Text(int at, out int after)
        {
            int end = Array.IndexOf(image, (byte)0, at);
            if (end < 0) throw new InvalidOperationException($"{id}: unterminated text at 0x{at:x}.");
            after = end + 1 + ((end + 1) & 1);
            return Encoding.Latin1.GetString(image, at, end - at);
        }
        int[] Push(int[] returns, int to)
        {
            if (returns.Contains(to) || returns.Length >= MaximumDepth) throw new InvalidOperationException($"{id}: recursive or too deep subroutine at 0x{to:x}.");
            return returns.Append(to).ToArray();
        }

        Visit(entry, Array.Empty<int>());
        nodes["entry"] = new JsonObject { ["transitions"] = new JsonArray(Step(Label(entry, Array.Empty<int>()))) };
        while (pending.Count > 0)
        {
            var (at, returns) = pending.Pop();
            string label = Label(at, returns);
            if (nodes.ContainsKey(label)) continue;
            int op = U16(at);
            if (op >= Names.Length || Names[op] == "NULL") throw new InvalidOperationException($"{id}: unknown command {op} at 0x{at:x}.");
            int o = at + 2;
            switch (op)
            {
                case Exit:
                    Node(label, End("exit"));
                    break;
                case Return:
                    Node(label, returns.Length == 0 ? End("return") : Step(Visit(returns[^1], returns[..^1])));
                    break;
                case Go:
                    Node(label, Step(Visit(U16(o), returns)));
                    break;
                case Gosub:
                    Node(label, Step(Visit(U16(o), Push(returns, o + 2))));
                    break;
                case Bra:
                {
                    int test = U16(o + 2);
                    if (test >= Comparisons.Length) throw new InvalidOperationException($"{id}: BRA with test {test} at 0x{at:x}.");
                    var when = new JsonObject { ["cmp"] = Comparisons[test], ["a"] = Operand(U16(o)), ["b"] = Operand(U16(o + 4)) };
                    var taken = Step(Visit(U16(o + 6), returns));
                    taken["when"] = when;
                    Node(label, taken, Step(Visit(o + 8, returns)));
                    break;
                }
                case Ongo:
                case Ongosub:
                {
                    var value = Operand(U16(o));
                    int count = U16(o + 2);
                    int after = o + 4 + count * 2;
                    var transitions = new List<JsonObject>();
                    for (int index = 0; index < count; index++)
                    {
                        int target = U16(o + 4 + index * 2);
                        var taken = Step(Visit(target, op == Ongosub ? Push(returns, after) : returns));
                        taken["when"] = new JsonObject { ["cmp"] = "eq", ["a"] = value.DeepClone(), ["b"] = new JsonObject { ["i"] = index } };
                        transitions.Add(taken);
                    }
                    transitions.Add(Step(Visit(after, returns)));
                    Node(label, transitions.ToArray());
                    break;
                }
                case Print:
                {
                    Text(o, out int after);
                    Node(label, Step(Visit(after, returns)));
                    break;
                }
                case Msg:
                {
                    string text = Text(o, out int after);
                    var effect = Call("MSG", new JsonNode[] { new JsonObject { ["s"] = text }, Raw(U16(after)) }, "Ljava/lang/String;I");
                    Node(label, Step(Visit(after + 2, returns), effect));
                    break;
                }
                case WaitCount:
                    Node(label, Step(Visit(o + 2, returns), commands: Wait(Operand(U16(o)))));
                    break;
                case WaitEvent:
                case WaitCamera:
                case WaitMessage:
                {
                    // The overlay runs the command again each frame until what it waits for is over: the flow asks the
                    // runtime each tick and waits a tick while it is not.
                    int count = Operands[op];
                    var arguments = Enumerable.Range(0, count).Select(index => (JsonNode)Raw(U16(o + index * 2))).ToArray();
                    string sleep = label + "_sleep";
                    var waiting = Step(sleep);
                    waiting["when"] = new JsonObject { ["cmp"] = "ne", ["a"] = Call(Names[op], arguments, new string('I', count), "I"), ["b"] = new JsonObject { ["i"] = 0 } };
                    Node(label, waiting, Step(Visit(o + count * 2, returns)));
                    Node(sleep, Step(label, commands: Wait(new JsonObject { ["i"] = 1 })));
                    break;
                }
                default:
                {
                    int count = Operands[op];
                    var arguments = Enumerable.Range(0, count).Select(index => (JsonNode)Raw(U16(o + index * 2))).ToArray();
                    Node(label, Step(Visit(o + count * 2, returns), Call(Names[op], arguments, new string('I', count))));
                    break;
                }
            }
        }
        return new JsonObject
        {
            ["id"] = id,
            ["slots"] = new JsonObject { ["ints"] = 0, ["floats"] = 0, ["references"] = 0 },
            ["flow"] = new JsonObject { ["id"] = id, ["entry"] = "entry", ["nodes"] = nodes },
        };
    }
}
