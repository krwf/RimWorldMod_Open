using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Preparation-only identity evidence. A bit denotes an IL argument containing
    // this weapon's Verb, not merely an object with the same runtime type.
    internal static class RimKataWeaponReceiverProof
    {
        internal static bool Has(ulong arguments, int index)
            => index >= 0 && index < 64 && (arguments & (1UL << index)) != 0;

        internal static bool OwnInstance(MethodBase method, ulong arguments)
            => !method.IsStatic && Has(arguments, 0) && typeof(Verb).IsAssignableFrom(method.DeclaringType);

        internal static ulong PatchArguments(MethodInfo patch, MethodBase original, ulong arguments)
        {
            if (patch == null || !patch.IsStatic || !OwnInstance(original, arguments)) return 0;
            ulong result = 0;
            foreach (ParameterInfo parameter in patch.GetParameters())
                if (parameter.Name == "__instance" && typeof(Verb).IsAssignableFrom(parameter.ParameterType)
                    && parameter.Position < 64) result |= 1UL << parameter.Position;
            return result;
        }

        internal static Dictionary<int, ulong> Calls(MethodBase method, List<CodeInstruction> codes, ulong arguments)
        {
            var result = new Dictionary<int, ulong>();
            if (codes.Count == 0) return result;
            var addressedLocals = new HashSet<int>();
            var labels = new Dictionary<Label, int>();
            var boundaries = new SortedSet<int> { 0, codes.Count };
            // An argument/local whose address can escape is never identity evidence,
            // even if a later call writes through an alias retained earlier in the body.
            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction code = codes[i];
                if (Argument(code, method, true, out int argument) || ArgumentAddress(code, method, out argument))
                { if (argument >= 0 && argument < 64) arguments &= ~(1UL << argument); }
                if (LocalAddress(code, out int local)) addressedLocals.Add(local);
                foreach (Label label in code.labels)
                {
                    if (labels.ContainsKey(label)) return result;
                    labels.Add(label, i);
                }
                if (code.labels.Count != 0 || code.blocks.Count != 0) boundaries.Add(i);
                FlowControl flow = code.opcode.FlowControl;
                if (code.opcode == OpCodes.Jmp || flow == FlowControl.Branch || flow == FlowControl.Cond_Branch
                    || flow == FlowControl.Return || flow == FlowControl.Throw) boundaries.Add(i + 1);
            }
            var starts = new List<int>(boundaries);
            var blocks = new Dictionary<int, int>();
            for (int i = 0; i < starts.Count - 1; i++) blocks.Add(starts[i], i);
            var entries = new ReceiverFrame[starts.Count - 1];
            var queued = new bool[entries.Length];
            var pending = new Queue<int>();
            bool Enqueue(int instruction, ReceiverFrame frame)
            {
                if (instruction == codes.Count) return true;
                if (!blocks.TryGetValue(instruction, out int block)) return false;
                bool changed;
                if (entries[block] == null) { entries[block] = frame.Copy(); changed = true; }
                else if (!entries[block].Merge(frame, out changed)) return false;
                if (changed && !queued[block]) { pending.Enqueue(block); queued[block] = true; }
                return true;
            }
            bool Branch(object operand, ReceiverFrame frame)
            {
                return operand is Label label && labels.TryGetValue(label, out int target) && Enqueue(target, frame);
            }
            Enqueue(0, new ReceiverFrame());
            // Exception entries have no proven locals. Do not infer their state from
            // the preceding textual instruction or propagate locals through finally.
            for (int i = 0; i < codes.Count; i++)
                foreach (ExceptionBlock exception in codes[i].blocks)
                    if (exception.blockType == ExceptionBlockType.BeginCatchBlock
                        || exception.blockType == ExceptionBlockType.BeginExceptFilterBlock
                        || exception.blockType == ExceptionBlockType.BeginFaultBlock
                        || exception.blockType == ExceptionBlockType.BeginFinallyBlock)
                    {
                        var handler = new ReceiverFrame();
                        if (exception.blockType == ExceptionBlockType.BeginCatchBlock
                            || exception.blockType == ExceptionBlockType.BeginExceptFilterBlock) handler.stack.Add(false);
                        if (!Enqueue(i, handler)) return new Dictionary<int, ulong>();
                    }
            // Each reachable block is initialized once, then its incoming identity
            // bits can only be removed. Loops converge without speculative execution.
            while (pending.Count != 0)
            {
                int block = pending.Dequeue();
                queued[block] = false;
                ReceiverFrame frame = entries[block].Copy();
                int end = starts[block + 1];
                for (int i = starts[block]; i < end; i++)
                {
                    CodeInstruction code = codes[i];
                    OpCode op = code.opcode;
                    if (code.blocks.Count != 0) frame.locals.Clear();
                    if (Argument(code, method, false, out int argument)) { frame.stack.Add(Has(arguments, argument)); continue; }
                    if (Local(code, false, out int local)) { frame.stack.Add(!addressedLocals.Contains(local) && frame.locals.Contains(local)); continue; }
                    if (Local(code, true, out local))
                    {
                        if (frame.stack.Count == 0) return new Dictionary<int, ulong>();
                        if (frame.Pop() && !addressedLocals.Contains(local)) frame.locals.Add(local);
                        else frame.locals.Remove(local);
                        continue;
                    }
                    if (op == OpCodes.Dup)
                    {
                        if (frame.stack.Count == 0) return new Dictionary<int, ulong>();
                        frame.stack.Add(frame.stack[frame.stack.Count - 1]); continue;
                    }
                    if (op == OpCodes.Castclass || op == OpCodes.Isinst)
                    { if (frame.stack.Count == 0) return new Dictionary<int, ulong>(); continue; }
                    if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) && code.operand is MethodBase called)
                    {
                        int count = called.GetParameters().Length + (called.IsStatic || op == OpCodes.Newobj ? 0 : 1);
                        if (frame.stack.Count < count) return new Dictionary<int, ulong>();
                        ulong inputs = 0;
                        for (int argumentIndex = count - 1; argumentIndex >= 0; argumentIndex--)
                            if (frame.Pop() && argumentIndex < 64) inputs |= 1UL << argumentIndex;
                        result[i] = op == OpCodes.Newobj ? 0 : inputs;
                        // Returning a Verb does not prove it is the supplied instance.
                        if (op == OpCodes.Newobj || called is MethodInfo info && info.ReturnType != typeof(void)) frame.stack.Add(false);
                        continue;
                    }
                    if (op == OpCodes.Ret || op == OpCodes.Jmp) continue;
                    if (op == OpCodes.Leave || op == OpCodes.Leave_S)
                    { frame.stack.Clear(); frame.locals.Clear(); continue; }
                    int pops = PopCount(op.StackBehaviourPop), pushes = PushCount(op.StackBehaviourPush);
                    if (pops < 0 || pushes < 0 || frame.stack.Count < pops) return new Dictionary<int, ulong>();
                    for (int pop = 0; pop < pops; pop++) frame.Pop();
                    for (int push = 0; push < pushes; push++) frame.stack.Add(false);
                }
                CodeInstruction last = codes[end - 1];
                FlowControl flow = last.opcode.FlowControl;
                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                {
                    if (last.operand is Label[] targets)
                    {
                        foreach (Label target in targets)
                            if (!Branch(target, frame)) return new Dictionary<int, ulong>();
                    }
                    else if (!Branch(last.operand, frame)) return new Dictionary<int, ulong>();
                }
                if (last.opcode != OpCodes.Jmp && flow != FlowControl.Branch && flow != FlowControl.Return && flow != FlowControl.Throw
                    && !Enqueue(end, frame)) return new Dictionary<int, ulong>();
            }
            return result;
        }

        private sealed class ReceiverFrame
        {
            internal readonly List<bool> stack = new List<bool>();
            internal readonly HashSet<int> locals = new HashSet<int>();
            internal ReceiverFrame Copy()
            {
                var copy = new ReceiverFrame();
                copy.stack.AddRange(stack);
                copy.locals.UnionWith(locals);
                return copy;
            }
            internal bool Pop()
            {
                int last = stack.Count - 1;
                bool value = stack[last]; stack.RemoveAt(last); return value;
            }
            internal bool Merge(ReceiverFrame incoming, out bool changed)
            {
                changed = false;
                if (stack.Count != incoming.stack.Count) return false;
                for (int i = 0; i < stack.Count; i++)
                    if (stack[i] && !incoming.stack[i]) { stack[i] = false; changed = true; }
                int count = locals.Count;
                locals.IntersectWith(incoming.locals);
                changed |= count != locals.Count;
                return true;
            }
        }

        private static int PopCount(StackBehaviour behavior)
        {
            switch (behavior)
            {
                case StackBehaviour.Pop0: return 0;
                case StackBehaviour.Pop1: case StackBehaviour.Popi: case StackBehaviour.Popref: return 1;
                case StackBehaviour.Pop1_pop1: case StackBehaviour.Popi_pop1: case StackBehaviour.Popi_popi:
                case StackBehaviour.Popi_popi8: case StackBehaviour.Popi_popr4: case StackBehaviour.Popi_popr8:
                case StackBehaviour.Popref_pop1: case StackBehaviour.Popref_popi: return 2;
                case StackBehaviour.Popi_popi_popi: case StackBehaviour.Popref_popi_pop1:
                case StackBehaviour.Popref_popi_popi: case StackBehaviour.Popref_popi_popi8:
                case StackBehaviour.Popref_popi_popr4: case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popref: return 3;
                default: return -1;
            }
        }

        private static int PushCount(StackBehaviour behavior)
        {
            switch (behavior)
            {
                case StackBehaviour.Push0: return 0;
                case StackBehaviour.Push1: case StackBehaviour.Pushi: case StackBehaviour.Pushi8:
                case StackBehaviour.Pushr4: case StackBehaviour.Pushr8: case StackBehaviour.Pushref: return 1;
                case StackBehaviour.Push1_push1: return 2;
                default: return -1;
            }
        }

        private static bool Argument(CodeInstruction code, MethodBase method, bool store, out int index)
        {
            index = !store && code.opcode == OpCodes.Ldarg_0 ? 0 : !store && code.opcode == OpCodes.Ldarg_1 ? 1
                : !store && code.opcode == OpCodes.Ldarg_2 ? 2 : !store && code.opcode == OpCodes.Ldarg_3 ? 3 : -1;
            if (code.opcode == (store ? OpCodes.Starg : OpCodes.Ldarg) || code.opcode == (store ? OpCodes.Starg_S : OpCodes.Ldarg_S))
                index = ArgumentIndex(code.operand, method);
            return index >= 0;
        }

        private static bool ArgumentAddress(CodeInstruction code, MethodBase method, out int index)
        {
            index = code.opcode == OpCodes.Ldarga || code.opcode == OpCodes.Ldarga_S ? ArgumentIndex(code.operand, method) : -1;
            return index >= 0;
        }

        private static int ArgumentIndex(object operand, MethodBase method)
            => operand is ParameterInfo parameter ? parameter.Position + (method.IsStatic ? 0 : 1) : Convert.ToInt32(operand);

        private static bool Local(CodeInstruction code, bool store, out int index)
        {
            index = code.opcode == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0) ? 0
                : code.opcode == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1) ? 1
                : code.opcode == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2) ? 2
                : code.opcode == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3) ? 3 : -1;
            if (code.opcode == (store ? OpCodes.Stloc : OpCodes.Ldloc) || code.opcode == (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S))
                index = LocalIndex(code.operand);
            return index >= 0;
        }

        private static bool LocalAddress(CodeInstruction code, out int index)
        {
            index = code.opcode == OpCodes.Ldloca || code.opcode == OpCodes.Ldloca_S ? LocalIndex(code.operand) : -1;
            return index >= 0;
        }

        private static int LocalIndex(object operand)
            => operand is LocalVariableInfo local ? local.LocalIndex : Convert.ToInt32(operand);
    }
}
