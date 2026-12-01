// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Wol.Games.Saga2.Installation;

/// <summary>
/// Translates a Xenosaga Episode II <see cref="ScriptBinary"/> (<c>SB  </c> v1.0 + <c>SBL </c> v1.0) into
/// <c>wol-engine</c> <c>FlowRuntime</c> basic-block CFG JSON flows at install time, matching Saga's translated-flow
/// architecture: no runtime bytecode interpreter or title-specific VM is shipped.
/// </summary>
public static class SceneTranslation
{
    /// <summary>
    /// Reserved flag slot used by translated <c>switch</c> statements that dispatch on a function parameter
    /// (such as <c>kowaremono(id)</c>, <c>mapjump(id)</c>, or <c>locater(id)</c>) rather than a story flag.
    /// </summary>
    public const int SwitchArgumentFlagId = 100000;

    private readonly record struct ValueItem(char Kind, int IntVal, float FloatVal, string? StrVal, int Extra = 0);

    private sealed class SbInsn
    {
        public int WordOffset;
        public ushort Opcode;
        public int Operand;
        public float FloatOperand;
        public (int CaseVal, int TargetWord)[]? SwitchCases;
        public int SwitchDefaultTarget = -1;
    }

    private sealed class TranslatedStep
    {
        public string Name = "";
        public string? SpawnFlow;
        public List<int> IntArgs = new();
        public List<float> FloatArgs = new();
        public List<string?> StringArgs = new();
    }

    private sealed class BasicBlock
    {
        public int StartWord;
        public List<TranslatedStep> Steps = new();
        public int? GuardFlagId;
        public int GuardEquals;
        public int? SwitchFlagId;
        public List<(int CaseVal, int TargetWord)>? SwitchCases;
        public int SwitchDefaultTarget = -1;
        public int? NextWord;
        public int? BranchTargetWord;
        public bool Terminates;
    }

    public static string Translate(string sceneName, ScriptBinary binary)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });

        writer.WriteStartObject();
        writer.WriteString("scene", sceneName);
        writer.WriteString("module", binary.ModuleName);

        writer.WriteStartArray("syscalls");
        foreach (var sys in binary.Syscalls) writer.WriteStringValue(sys.FullName);
        writer.WriteEndArray();

        writer.WriteStartArray("flows");

        int mainEnd = FindNextFunctionByteOffset(binary, 0);
        WriteFunctionFlow(writer, sceneName, binary, "main", 0, mainEnd);

        for (int i = 0; i < binary.Functions.Length; i++)
        {
            var fn = binary.Functions[i];
            int startByte = fn.CodeOffset * 2;
            if (startByte < 0 || startByte >= binary.Code.Length) continue;
            int endByte = FindNextFunctionByteOffset(binary, startByte);
            WriteFunctionFlow(writer, sceneName, binary, fn.Name, startByte, endByte);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static int FindNextFunctionByteOffset(ScriptBinary binary, int startByte)
    {
        int end = binary.Code.Length;
        for (int i = 0; i < binary.Functions.Length; i++)
        {
            int candidate = binary.Functions[i].CodeOffset * 2;
            if (candidate > startByte && candidate < end) end = candidate;
        }
        return end;
    }

    private static void WriteFunctionFlow(Utf8JsonWriter writer, string sceneName, ScriptBinary binary, string fnName, int startByte, int endByte)
    {
        var blocks = BuildControlFlowGraph(sceneName, fnName, binary, startByte, endByte);
        string flowId = $"{sceneName}.{fnName}";
        string entryNode = blocks.Count > 0 ? $"bb_{blocks[0].StartWord}" : "entry";
        var validNodes = new HashSet<int>();
        foreach (var b in blocks) validNodes.Add(b.StartWord);

        writer.WriteStartObject();
        writer.WriteString("id", flowId);
        writer.WriteStartObject("slots");
        writer.WriteNumber("ints", 16);
        writer.WriteNumber("floats", 8);
        writer.WriteNumber("references", 8);
        writer.WriteEndObject();

        writer.WriteStartObject("flow");
        writer.WriteString("id", flowId);
        writer.WriteString("entry", entryNode);
        writer.WriteStartObject("nodes");

        if (blocks.Count == 0)
        {
            writer.WriteStartObject("entry");
            writer.WriteStartArray("transitions");
            writer.WriteStartObject();
            writer.WriteBoolean("automatic", true);
            writer.WriteString("end", "complete");
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        else
        {
            foreach (var block in blocks)
            {
                writer.WriteStartObject($"bb_{block.StartWord}");
                writer.WriteStartArray("transitions");

                bool CanForward(int? target) => target.HasValue && target.Value > block.StartWord && validNodes.Contains(target.Value);

                if (block.GuardFlagId.HasValue)
                {
                    // True branch (flag == GuardEquals): execute fall-through block
                    writer.WriteStartObject();
                    writer.WriteBoolean("automatic", true);
                    writer.WriteStartObject("when");
                    writer.WriteNumber("flag", block.GuardFlagId.Value);
                    writer.WriteNumber("equals", block.GuardEquals);
                    writer.WriteEndObject();
                    WriteEffectsArray(writer, block.Steps);
                    if (CanForward(block.NextWord)) writer.WriteString("to", $"bb_{block.NextWord!.Value}");
                    else writer.WriteString("end", "complete");
                    writer.WriteEndObject();

                    // False branch (JZ target)
                    writer.WriteStartObject();
                    writer.WriteBoolean("automatic", true);
                    WriteEffectsArray(writer, block.Steps);
                    if (CanForward(block.BranchTargetWord)) writer.WriteString("to", $"bb_{block.BranchTargetWord!.Value}");
                    else writer.WriteString("end", "complete");
                    writer.WriteEndObject();
                }
                else if (block.SwitchCases is { Count: > 0 } switchCases)
                {
                    int switchFlag = block.SwitchFlagId ?? SwitchArgumentFlagId;
                    int? fallbackTarget = null;
                    foreach (var (caseVal, targetWord) in switchCases)
                    {
                        if (targetWord == block.StartWord || !validNodes.Contains(targetWord)) continue;
                        fallbackTarget ??= targetWord;
                        writer.WriteStartObject();
                        writer.WriteBoolean("automatic", true);
                        writer.WriteStartObject("when");
                        writer.WriteNumber("flag", switchFlag);
                        writer.WriteNumber("equals", caseVal);
                        writer.WriteEndObject();
                        WriteEffectsArray(writer, block.Steps);
                        writer.WriteString("to", $"bb_{targetWord}");
                        writer.WriteEndObject();
                    }
                    int defaultTarget = block.SwitchFlagId.HasValue
                        ? block.SwitchDefaultTarget
                        : (fallbackTarget ?? block.SwitchDefaultTarget);
                    writer.WriteStartObject();
                    writer.WriteBoolean("automatic", true);
                    WriteEffectsArray(writer, block.Steps);
                    if (defaultTarget != block.StartWord && validNodes.Contains(defaultTarget))
                        writer.WriteString("to", $"bb_{defaultTarget}");
                    else
                        writer.WriteString("end", "complete");
                    writer.WriteEndObject();
                }
                else if (block.Terminates)
                {
                    writer.WriteStartObject();
                    writer.WriteBoolean("automatic", true);
                    WriteEffectsArray(writer, block.Steps);
                    writer.WriteString("end", "complete");
                    writer.WriteEndObject();
                }
                else if (CanForward(block.BranchTargetWord) && !block.NextWord.HasValue)
                {
                    // Unconditional JMP forward
                    writer.WriteStartObject();
                    writer.WriteBoolean("automatic", true);
                    WriteEffectsArray(writer, block.Steps);
                    writer.WriteString("to", $"bb_{block.BranchTargetWord!.Value}");
                    writer.WriteEndObject();
                }
                else
                {
                    // Fall-through to next basic block
                    writer.WriteStartObject();
                    writer.WriteBoolean("automatic", true);
                    WriteEffectsArray(writer, block.Steps);
                    if (CanForward(block.NextWord)) writer.WriteString("to", $"bb_{block.NextWord!.Value}");
                    else writer.WriteString("end", "complete");
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }
        }

        writer.WriteEndObject(); // nodes
        writer.WriteEndObject(); // flow
        writer.WriteEndObject(); // flow entry
    }

    private static void WriteEffectsArray(Utf8JsonWriter writer, List<TranslatedStep> steps)
    {
        if (steps.Count == 0) return;
        writer.WriteStartArray("effects");
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            writer.WriteStartObject();
            if (step.SpawnFlow != null)
            {
                writer.WriteString("spawn", step.SpawnFlow);
            }
            else
            {
                writer.WriteString("call", step.Name);
                writer.WriteStartArray("ints");
                foreach (int v in step.IntArgs) writer.WriteNumberValue(v);
                writer.WriteEndArray();
                writer.WriteStartArray("floats");
                foreach (float v in step.FloatArgs) writer.WriteNumberValue(v);
                writer.WriteEndArray();
                writer.WriteStartArray("refs");
                foreach (string? v in step.StringArgs)
                {
                    if (v == null) writer.WriteNullValue();
                    else writer.WriteStringValue(v);
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static List<BasicBlock> BuildControlFlowGraph(string sceneName, string currentFn, ScriptBinary binary, int startByte, int endByte)
    {
        byte[] code = binary.Code;
        int pc = Math.Clamp(startByte, 0, code.Length) & ~1;
        int limit = Math.Clamp(endByte, pc, code.Length) & ~1;
        int startWord = pc / 2;
        int endWord = limit / 2;

        // Pass 1: Disassemble instructions and discover basic block leaders
        var insns = new List<SbInsn>();
        var leaders = new SortedSet<int>();
        if (pc + 1 < limit) leaders.Add(startWord);

        while (pc + 1 < limit)
        {
            int wordOff = pc / 2;
            ushort op = BitConverter.ToUInt16(code, pc);
            pc += 2;
            var insn = new SbInsn { WordOffset = wordOff, Opcode = op };

            switch (op)
            {
                case 0x0001:
                case 0x0003:
                case 0x0004:
                case 0x0006:
                case 0x0007:
                case 0x0008:
                case 0x0015:
                    if (pc + 3 < limit) { insn.Operand = BitConverter.ToInt32(code, pc); pc += 4; }
                    break;
                case 0x0005:
                    if (pc + 3 < limit) { insn.FloatOperand = BitConverter.ToSingle(code, pc); pc += 4; }
                    break;
                case 0x000e: // JMP
                case 0x000f: // JZ
                case 0x0012: // JMP_THREAD
                    if (pc + 3 < limit)
                    {
                        insn.Operand = BitConverter.ToInt32(code, pc);
                        pc += 4;
                        if (insn.Operand >= startWord && insn.Operand < endWord) leaders.Add(insn.Operand);
                        if (pc / 2 < endWord) leaders.Add(pc / 2);
                    }
                    break;
                case 0x0017:
                case 0x001c:
                    if (pc / 2 < endWord) leaders.Add(pc / 2);
                    break;
                case 0x0025: // SWITCH
                    if (pc + 3 < limit)
                    {
                        int count = Math.Clamp(BitConverter.ToInt32(code, pc), 0, 256);
                        pc += 4;
                        if (pc + 3 < limit)
                        {
                            int defTarget = BitConverter.ToInt32(code, pc);
                            pc += 4;
                            if (defTarget >= startWord && defTarget < endWord) leaders.Add(defTarget);
                            insn.SwitchDefaultTarget = defTarget;
                        }
                        var cases = new List<(int CaseVal, int TargetWord)>(count);
                        for (int c = 0; c < count && pc + 7 < limit; c++)
                        {
                            int caseVal = BitConverter.ToInt32(code, pc);
                            int target = BitConverter.ToInt32(code, pc + 4);
                            pc += 8;
                            if (target >= startWord && target < endWord) leaders.Add(target);
                            cases.Add((caseVal, target));
                        }
                        insn.SwitchCases = cases.ToArray();
                        if (pc / 2 < endWord) leaders.Add(pc / 2);
                    }
                    break;
            }
            insns.Add(insn);
        }

        if (insns.Count == 0) return new List<BasicBlock>();

        // Pass 2: Group instructions into basic blocks and symbolically evaluate stack per block
        var blocks = new List<BasicBlock>();
        var spawned = new HashSet<string>(StringComparer.Ordinal) { currentFn };
        var stack = new List<ValueItem>();
        var locals = new Dictionary<int, ValueItem>();
        BasicBlock? current = null;

        for (int i = 0; i < insns.Count; i++)
        {
            var insn = insns[i];
            if (current == null || leaders.Contains(insn.WordOffset))
            {
                if (current != null && !current.Terminates && !current.NextWord.HasValue && !current.BranchTargetWord.HasValue)
                    current.NextWord = insn.WordOffset;
                current = new BasicBlock { StartWord = insn.WordOffset };
                blocks.Add(current);
                stack.Clear();
            }

            int? fallthrough = i + 1 < insns.Count ? insns[i + 1].WordOffset : null;
            switch (insn.Opcode)
            {
                case 0x0001: // BINARY_OP
                    if (stack.Count >= 2)
                    {
                        var rhs = stack[^1];
                        var lhs = stack[^2];
                        stack.RemoveAt(stack.Count - 1);
                        if (lhs.Kind == 'G' && rhs.Kind == 'I')
                            stack[^1] = new ValueItem('C', lhs.IntVal, 0f, null, rhs.IntVal);
                        else if (rhs.Kind == 'G' && lhs.Kind == 'I')
                            stack[^1] = new ValueItem('C', rhs.IntVal, 0f, null, lhs.IntVal);
                        else
                            stack[^1] = new ValueItem('I', FoldBinary(insn.Operand, lhs.IntVal, rhs.IntVal), 0f, null);
                    }
                    break;
                case 0x0003: // LOAD_VAR
                    stack.Add(locals.TryGetValue(insn.Operand, out var lv) ? lv : new ValueItem('I', 0, 0f, null));
                    break;
                case 0x000a: // STORE_VAR
                    if (stack.Count > 0)
                    {
                        locals[insn.Operand] = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                    }
                    break;
                case 0x0004: // PUSH_I32
                    stack.Add(new ValueItem('I', insn.Operand, 0f, null));
                    break;
                case 0x0005: // PUSH_F32
                    stack.Add(new ValueItem('F', 0, insn.FloatOperand, null));
                    break;
                case 0x0006: // PUSH_STR (low 16 bits = SBL string index)
                {
                    int idx = insn.Operand & 0xffff;
                    string s = idx < binary.Strings.Length ? binary.Strings[idx] : "";
                    stack.Add(new ValueItem('S', idx, 0f, s));
                    break;
                }
                case 0x0007: // PUSH_ADDR
                    stack.Add(new ValueItem('A', insn.Operand, 0f, null));
                    break;
                case 0x0008: // LOAD_CONST
                {
                    int v = insn.Operand >= 0 && insn.Operand < binary.Constants.Length ? unchecked((int)binary.Constants[insn.Operand]) : 0;
                    stack.Add(new ValueItem('I', v, 0f, null));
                    break;
                }
                case 0x000e: // JMP
                    current.BranchTargetWord = insn.Operand;
                    break;
                case 0x000f: // JZ
                {
                    ValueItem? cond = null;
                    if (stack.Count > 0)
                    {
                        cond = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                    }
                    if (cond is { Kind: 'C' } cmp)
                    {
                        current.GuardFlagId = cmp.IntVal;
                        current.GuardEquals = cmp.Extra;
                    }
                    else if (cond is { Kind: 'G' } flagVal)
                    {
                        current.GuardFlagId = flagVal.IntVal;
                        current.GuardEquals = 0;
                    }
                    else if (current.Steps.Count > 0 && current.Steps[^1].Name == "runtime.getFlag" && current.Steps[^1].IntArgs.Count >= 1)
                    {
                        current.GuardFlagId = current.Steps[^1].IntArgs[0];
                        current.GuardEquals = 0;
                    }
                    current.BranchTargetWord = insn.Operand;
                    current.NextWord = fallthrough;
                    break;
                }
                case 0x0012: // JMP_THREAD
                    current.NextWord = fallthrough;
                    break;
                case 0x0015: // SYSCALL
                    EmitSyscall(current.Steps, stack, binary, insn.Operand);
                    break;
                case 0x0016: // CALL_FUNC
                    if (stack.Count > 0)
                    {
                        var target = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        if (target.Kind == 'A')
                        {
                            for (int f = 0; f < binary.Functions.Length; f++)
                            {
                                if (binary.Functions[f].CodeOffset == target.IntVal)
                                {
                                    if (currentFn != "main" && spawned.Add(binary.Functions[f].Name))
                                        current.Steps.Add(new TranslatedStep { SpawnFlow = $"{sceneName}.{binary.Functions[f].Name}" });
                                    break;
                                }
                            }
                        }
                    }
                    break;
                case 0x0017:
                case 0x001c:
                    current.Terminates = true;
                    break;
                case 0x0019: // POP
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    break;
                case 0x0025: // SWITCH
                {
                    ValueItem? expr = null;
                    if (stack.Count > 0)
                    {
                        expr = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                    }
                    if (expr is { Kind: 'G' } swFlag)
                        current.SwitchFlagId = swFlag.IntVal;
                    if (insn.SwitchCases != null)
                        current.SwitchCases = new List<(int, int)>(insn.SwitchCases);
                    current.SwitchDefaultTarget = insn.SwitchDefaultTarget;
                    break;
                }
                case 0x0026: // PUSH_0
                    stack.Add(new ValueItem('I', 0, 0f, null));
                    break;
            }
        }

        return blocks;
    }

    private static int FoldBinary(int op, int a, int b) => op switch
    {
        0 => a + b,
        1 => a - b,
        2 => a * b,
        3 => b != 0 ? a / b : 0,
        4 => b != 0 ? a % b : 0,
        5 => a == b ? 1 : 0,
        6 => a != b ? 1 : 0,
        7 => a < b ? 1 : 0,
        8 => a <= b ? 1 : 0,
        9 => a > b ? 1 : 0,
        10 => a >= b ? 1 : 0,
        _ => 0,
    };

    private static void EmitSyscall(List<TranslatedStep> steps, List<ValueItem> stack, ScriptBinary binary, int sysIdx)
    {
        if (sysIdx < 0 || sysIdx >= binary.Syscalls.Length) return;
        int argc = 0;
        if (stack.Count > 0)
        {
            argc = Math.Clamp(stack[^1].IntVal, 0, Math.Min(8, stack.Count - 1));
            stack.RemoveAt(stack.Count - 1);
        }

        var args = new List<ValueItem>(argc);
        for (int i = 0; i < argc && stack.Count > 0; i++)
        {
            args.Add(stack[^1]);
            stack.RemoveAt(stack.Count - 1);
        }
        args.Reverse();

        string fullName = binary.Syscalls[sysIdx].FullName;
        var step = new TranslatedStep { Name = fullName };
        foreach (var item in args)
        {
            if (item.Kind == 'S') step.StringArgs.Add(item.StrVal);
            else if (item.Kind == 'F') step.FloatArgs.Add(item.FloatVal);
            else step.IntArgs.Add(item.IntVal);
        }
        steps.Add(step);

        if (fullName == "runtime.getFlag" && step.IntArgs.Count >= 1)
            stack.Add(new ValueItem('G', step.IntArgs[0], 0f, null));
    }
}
