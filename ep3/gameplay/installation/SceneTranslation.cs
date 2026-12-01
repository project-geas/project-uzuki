// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Wol.Games.Saga3.Installation;

/// <summary>
/// Translates a Xenosaga Episode III <see cref="ScriptBinary"/> (<c>SB  </c>) into <c>wol-engine</c>
/// <c>FlowRuntime</c> JSON flows at install time, supporting linear syscall steps, internal function calls,
/// local integer slots, and conditional/unconditional branch targets as multi-node engine flows.
/// </summary>
public static class SceneTranslation
{
    private readonly record struct ValueItem(char Kind, int IntVal, float FloatVal, string? StrVal, int LocalSlot = -1);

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

        var orderedFunctions = OrderFunctions(binary.Functions);
        writer.WriteStartArray("flows");
        for (int i = 0; i < orderedFunctions.Count; i++)
        {
            var fn = orderedFunctions[i];
            int endOffset = FindFunctionEnd(binary, fn.CodeOffset);
            WriteFunctionFlow(writer, sceneName, binary, fn.Name, fn.CodeOffset, endOffset);
        }
        if (orderedFunctions.Count == 0)
            WriteEmptyFlow(writer, $"{sceneName}.main");
        writer.WriteEndArray();

        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static List<ScriptBinary.FunctionEntry> OrderFunctions(ScriptBinary.FunctionEntry[] functions)
    {
        var list = new List<ScriptBinary.FunctionEntry>(functions.Length);
        int mainIndex = -1;
        for (int i = 0; i < functions.Length; i++)
        {
            if (string.Equals(functions[i].Name, "main", StringComparison.Ordinal))
            {
                mainIndex = i;
                break;
            }
        }
        if (mainIndex >= 0) list.Add(functions[mainIndex]);
        for (int i = 0; i < functions.Length; i++)
            if (i != mainIndex) list.Add(functions[i]);
        return list;
    }

    private static int FindFunctionEnd(ScriptBinary binary, int startOffset)
    {
        int end = binary.Code.Length;
        for (int i = 0; i < binary.Functions.Length; i++)
        {
            int candidate = binary.Functions[i].CodeOffset;
            if (candidate > startOffset && candidate < end) end = candidate;
        }
        return end;
    }

    private static void WriteEmptyFlow(Utf8JsonWriter writer, string id)
    {
        writer.WriteStartObject();
        writer.WriteString("id", id);
        writer.WriteStartObject("slots");
        writer.WriteNumber("ints", 0);
        writer.WriteNumber("floats", 0);
        writer.WriteNumber("references", 0);
        writer.WriteEndObject();
        writer.WriteStartObject("flow");
        writer.WriteString("id", id);
        writer.WriteString("entry", "entry");
        writer.WriteStartObject("nodes");
        writer.WriteStartObject("entry");
        writer.WriteStartArray("transitions");
        writer.WriteStartObject();
        writer.WriteBoolean("automatic", true);
        writer.WriteString("end", "complete");
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private enum StepKind : byte { Syscall, Spawn, SetLocal, BranchEqZero }

    private sealed class TranslatedStep
    {
        public StepKind Kind;
        public string Name = "";
        public int LocalSlot;
        public int IntValue;
        public int ResultSlot = -1;
        public List<int> IntArgs = new();
        public List<float> FloatArgs = new();
        public List<string?> StringArgs = new();
    }

    private static void WriteFunctionFlow(Utf8JsonWriter writer, string sceneName, ScriptBinary binary, string fnName, int start, int end)
    {
        var steps = ExtractSteps(binary, start, end, out int maxLocalSlot);
        string flowId = $"{sceneName}.{fnName}";

        writer.WriteStartObject();
        writer.WriteString("id", flowId);
        writer.WriteStartObject("slots");
        writer.WriteNumber("ints", Math.Max(16, maxLocalSlot + 1));
        writer.WriteNumber("floats", 8);
        writer.WriteNumber("references", 8);
        writer.WriteEndObject();

        writer.WriteStartObject("flow");
        writer.WriteString("id", flowId);
        writer.WriteString("entry", "n0");
        writer.WriteStartObject("nodes");

        // Group steps into flow nodes, splitting on BranchEqZero so wol-engine evaluates real `when` conditions
        var nodeEffects = new List<List<TranslatedStep>> { new() };
        var branchSlots = new List<int> { -1 };

        foreach (var step in steps)
        {
            if (step.Kind == StepKind.BranchEqZero)
            {
                branchSlots[^1] = step.LocalSlot;
                nodeEffects.Add(new List<TranslatedStep>());
                branchSlots.Add(-1);
            }
            else
            {
                nodeEffects[^1].Add(step);
            }
        }

        for (int n = 0; n < nodeEffects.Count; n++)
        {
            string nodeId = $"n{n}";
            bool isLast = n == nodeEffects.Count - 1;
            int branchSlot = branchSlots[n];

            writer.WriteStartObject(nodeId);
            writer.WriteStartArray("transitions");

            if (branchSlot >= 0 && !isLast)
            {
                // If local[branchSlot] == 0 -> skip to end (or next fallthrough); else continue to n+1
                writer.WriteStartObject();
                writer.WriteBoolean("automatic", true);
                writer.WriteStartObject("when");
                writer.WriteString("cmp", "eq");
                writer.WriteNumber("slot", branchSlot);
                writer.WriteNumber("val", 0);
                writer.WriteEndObject();
                WriteEffectsArray(writer, sceneName, nodeEffects[n]);
                writer.WriteString("end", "complete");
                writer.WriteEndObject();

                writer.WriteStartObject();
                writer.WriteBoolean("automatic", true);
                WriteEffectsArray(writer, sceneName, nodeEffects[n]);
                writer.WriteString("to", $"n{n + 1}");
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteStartObject();
                writer.WriteBoolean("automatic", true);
                WriteEffectsArray(writer, sceneName, nodeEffects[n]);
                if (isLast) writer.WriteString("end", "complete");
                else writer.WriteString("to", $"n{n + 1}");
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndObject(); // nodes
        writer.WriteEndObject(); // flow
        writer.WriteEndObject(); // flow entry
    }

    private static void WriteEffectsArray(Utf8JsonWriter writer, string sceneName, List<TranslatedStep> effects)
    {
        if (effects.Count == 0) return;
        writer.WriteStartArray("effects");
        foreach (var step in effects)
        {
            if (step.Kind == StepKind.Syscall)
            {
                writer.WriteStartObject();
                writer.WriteString("call", step.Name);
                if (step.ResultSlot >= 0) writer.WriteNumber("retSlot", step.ResultSlot);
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
                writer.WriteEndObject();
            }
            else if (step.Kind == StepKind.Spawn)
            {
                writer.WriteStartObject();
                writer.WriteString("spawn", $"{sceneName}.{step.Name}");
                writer.WriteEndObject();
            }
            else if (step.Kind == StepKind.SetLocal)
            {
                writer.WriteStartObject();
                writer.WriteNumber("setLocal", step.LocalSlot);
                writer.WriteNumber("val", step.IntValue);
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
    }

    private static List<TranslatedStep> ExtractSteps(ScriptBinary binary, int start, int end, out int maxLocalSlot)
    {
        var steps = new List<TranslatedStep>();
        var stack = new List<ValueItem>();
        byte[] code = binary.Code;
        int pc = Math.Clamp(start, 0, code.Length);
        int limit = Math.Clamp(end, pc, code.Length);
        maxLocalSlot = 15;

        while (pc < limit)
        {
            byte op = code[pc++];
            switch (op)
            {
                case 0x14:
                    if (pc < limit) stack.Add(new ValueItem('I', (sbyte)code[pc++], 0f, null));
                    break;
                case 0x15:
                    if (pc + 1 < limit)
                    {
                        short v = (short)(code[pc] | (code[pc + 1] << 8));
                        pc += 2;
                        stack.Add(new ValueItem('I', v, 0f, null));
                    }
                    break;
                case 0x16:
                    if (pc + 3 < limit)
                    {
                        int v = BitConverter.ToInt32(code, pc);
                        pc += 4;
                        stack.Add(new ValueItem('I', v, 0f, null));
                    }
                    break;
                case 0x17: stack.Add(new ValueItem('I', 0, 0f, null)); break;
                case 0x18: stack.Add(new ValueItem('I', 1, 0f, null)); break;
                case 0x19: stack.Add(new ValueItem('I', 2, 0f, null)); break;
                case 0x1a: stack.Add(new ValueItem('I', 3, 0f, null)); break;
                case 0x1b: stack.Add(new ValueItem('I', 4, 0f, null)); break;
                case 0x1c: stack.Add(new ValueItem('I', 5, 0f, null)); break;
                case 0x1d: stack.Add(new ValueItem('I', 6, 0f, null)); break;
                case 0x1e: stack.Add(new ValueItem('I', 7, 0f, null)); break;
                case 0x1f: stack.Add(new ValueItem('I', 8, 0f, null)); break;

                case 0x21: // STORE_LOCAL_8
                    if (pc < limit)
                    {
                        int slot = code[pc++];
                        if (slot > maxLocalSlot) maxLocalSlot = slot;
                        int val = 0;
                        if (stack.Count > 0)
                        {
                            val = stack[^1].IntVal;
                            stack.RemoveAt(stack.Count - 1);
                        }
                        if (steps.Count > 0 && steps[^1].Kind == StepKind.Syscall && steps[^1].ResultSlot < 0)
                            steps[^1].ResultSlot = slot;
                        else
                            steps.Add(new TranslatedStep { Kind = StepKind.SetLocal, LocalSlot = slot, IntValue = val });
                    }
                    break;

                case 0x2e: // LOAD_LOCAL_8
                    if (pc < limit)
                    {
                        int slot = code[pc++];
                        if (slot > maxLocalSlot) maxLocalSlot = slot;
                        stack.Add(new ValueItem('I', 0, 0f, null, slot));
                    }
                    break;

                case 0x23:
                    if (pc < limit) stack.Add(new ValueItem('I', code[pc++], 0f, null));
                    break;
                case 0x24:
                    if (pc + 1 < limit)
                    {
                        int v = code[pc] | (code[pc + 1] << 8);
                        pc += 2;
                        stack.Add(new ValueItem('I', v, 0f, null));
                    }
                    break;
                case 0x26:
                    if (pc < limit)
                    {
                        int idx = code[pc++];
                        string s = idx < binary.Strings.Length ? binary.Strings[idx] : "";
                        stack.Add(new ValueItem('S', 0, 0f, s));
                    }
                    break;
                case 0x27:
                    if (pc + 1 < limit)
                    {
                        int idx = code[pc] | (code[pc + 1] << 8);
                        pc += 2;
                        string s = idx < binary.Strings.Length ? binary.Strings[idx] : "";
                        stack.Add(new ValueItem('S', 0, 0f, s));
                    }
                    break;
                case 0x38:
                    if (pc < limit)
                    {
                        int idx = code[pc++];
                        int iv = idx < binary.Constants.Length ? unchecked((int)binary.Constants[idx]) : 0;
                        float fv = idx < binary.Constants.Length ? BitConverter.Int32BitsToSingle(iv) : 0f;
                        stack.Add(new ValueItem('I', iv, fv, null));
                    }
                    break;
                case 0x39:
                    if (pc + 1 < limit)
                    {
                        int idx = code[pc] | (code[pc + 1] << 8);
                        pc += 2;
                        int iv = idx < binary.Constants.Length ? unchecked((int)binary.Constants[idx]) : 0;
                        float fv = idx < binary.Constants.Length ? BitConverter.Int32BitsToSingle(iv) : 0f;
                        stack.Add(new ValueItem('I', iv, fv, null));
                    }
                    break;

                case 0x41: // JZ_16
                    if (pc + 1 < limit)
                    {
                        pc += 2;
                        if (stack.Count > 0)
                        {
                            var cond = stack[^1];
                            stack.RemoveAt(stack.Count - 1);
                            if (cond.LocalSlot >= 0)
                                steps.Add(new TranslatedStep { Kind = StepKind.BranchEqZero, LocalSlot = cond.LocalSlot });
                        }
                    }
                    break;
                case 0x42:
                case 0x43:
                    if (pc + 1 < limit) pc += 2;
                    break;

                case 0x46:
                    if (pc < limit)
                    {
                        int fnIdx = code[pc++];
                        if (fnIdx >= 0 && fnIdx < binary.Functions.Length)
                            steps.Add(new TranslatedStep { Kind = StepKind.Spawn, Name = binary.Functions[fnIdx].Name });
                    }
                    break;
                case 0x4a:
                    if (pc < limit)
                    {
                        int sysIdx = code[pc++];
                        EmitSyscall(steps, stack, binary, sysIdx);
                    }
                    break;
                case 0x4b:
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    break;
                case 0x4c:
                    if (stack.Count > 0)
                    {
                        var target = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        if (target.IntVal >= 0 && target.IntVal < binary.Functions.Length)
                            steps.Add(new TranslatedStep { Kind = StepKind.Spawn, Name = binary.Functions[target.IntVal].Name });
                    }
                    break;
                case 0x47:
                case 0x4d:
                case 0x59:
                    return steps;

                case 0x22:
                case 0x32:
                    if (pc < limit) pc += 1;
                    break;
                case 0x20:
                    if (pc + 1 < limit) pc += 2;
                    break;
                default:
                    break;
            }
        }

        return steps;
    }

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

        var step = new TranslatedStep
        {
            Kind = StepKind.Syscall,
            Name = binary.Syscalls[sysIdx].FullName,
        };
        foreach (var item in args)
        {
            if (item.Kind == 'S') step.StringArgs.Add(item.StrVal);
            else step.IntArgs.Add(item.IntVal);
        }
        steps.Add(step);
    }
}
