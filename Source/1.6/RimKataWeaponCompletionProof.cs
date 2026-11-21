using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Preparation only. A completion field read is not a completion invocation.
    internal static class RimKataWeaponCompletionProof
    {
        internal enum CallbackKind { Unknown, Own, Other }
        private enum Value { Unknown, OwnVerb, OwnCallback, OtherCallback, Idle }
        private static readonly FieldInfo Completed = AccessTools.Field(typeof(Verb), "castCompleteCallback");
        private static readonly FieldInfo StateField = AccessTools.Field(typeof(Verb), "state");

        internal sealed class Evidence
        {
            internal readonly Dictionary<int, CallbackKind> Invocations = new Dictionary<int, CallbackKind>();
            internal readonly HashSet<int> IdleReturns = new HashSet<int>();
            internal bool HasOwnCallback => Invocations.ContainsValue(CallbackKind.Own);
        }

        private sealed class Frame
        {
            internal readonly List<Value> Stack = new List<Value>();
            internal readonly Dictionary<int, Value> Locals = new Dictionary<int, Value>();
            internal bool Idle;

            internal Frame Copy()
            {
                var copy = new Frame { Idle = Idle };
                copy.Stack.AddRange(Stack);
                foreach (var local in Locals) copy.Locals.Add(local.Key, local.Value);
                return copy;
            }

            internal Value Pop()
            {
                if (Stack.Count == 0) return Value.Unknown;
                int index = Stack.Count - 1;
                Value value = Stack[index]; Stack.RemoveAt(index); return value;
            }

            internal bool Merge(Frame other, out bool changed)
            {
                changed = false;
                if (Stack.Count != other.Stack.Count) return false;
                for (int i = 0; i < Stack.Count; i++)
                {
                    Value merged = Meet(Stack[i], other.Stack[i]);
                    if (Stack[i] != merged) { Stack[i] = merged; changed = true; }
                }
                foreach (int index in new List<int>(Locals.Keys))
                {
                    other.Locals.TryGetValue(index, out Value value);
                    Value merged = Meet(Locals[index], value);
                    if (Locals[index] != merged) { Locals[index] = merged; changed = true; }
                }
                if (Idle && !other.Idle) { Idle = false; changed = true; }
                return true;
            }

            private static Value Meet(Value left, Value right)
                => left == right ? left
                    : (left == Value.OwnCallback || left == Value.OtherCallback)
                        && (right == Value.OwnCallback || right == Value.OtherCallback)
                        ? Value.OtherCallback : Value.Unknown;
        }

        internal static Evidence Inspect(MethodBase method, List<CodeInstruction> codes, ulong verbArguments)
        {
            var result = new Evidence();
            // Exception control flow needs its own proof; never infer it from normal edges.
            if (method == null || codes == null || codes.Count == 0 || codes.Count > 16384
                || codes.Exists(code => code.blocks.Count != 0)) return result;
            if (!codes.Exists(code => code.opcode == OpCodes.Ldfld && Equals(code.operand, Completed)
                || code.opcode == OpCodes.Stfld && Equals(code.operand, StateField))) return result;
            var addressedLocals = new HashSet<int>();
            var labels = new Dictionary<Label, int>();
            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction code = codes[i];
                foreach (Label label in code.labels) labels[label] = i;
                if (Argument(code, method, true, out int argument) || ArgumentAddress(code, method, out argument))
                { if (argument >= 0 && argument < 64) verbArguments &= ~(1UL << argument); }
                if (LocalAddress(code, out int local)) addressedLocals.Add(local);
            }
            var frames = new Frame[codes.Count];
            var pending = new Queue<int>();
            var queued = new bool[codes.Count];
            frames[0] = new Frame(); pending.Enqueue(0); queued[0] = true;
            int budget = 65536;
            while (pending.Count != 0)
            {
                if (--budget < 0) return new Evidence();
                int index = pending.Dequeue(); queued[index] = false;
                Frame frame = frames[index].Copy();
                CodeInstruction code = codes[index];
                Transfer(method, code, index, frame, verbArguments, addressedLocals, result);
                bool Enqueue(int target)
                {
                    if (target < 0 || target >= codes.Count) return false;
                    bool changed = true;
                    if (frames[target] == null) frames[target] = frame.Copy();
                    else if (!frames[target].Merge(frame, out changed)) return false;
                    if (changed && !queued[target]) { pending.Enqueue(target); queued[target] = true; }
                    return true;
                }
                FlowControl flow = code.opcode.FlowControl;
                if (flow == FlowControl.Return || flow == FlowControl.Throw) continue;
                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                {
                    if (code.operand is Label branch)
                    {
                        if (!labels.TryGetValue(branch, out int target) || !Enqueue(target)) return new Evidence();
                    }
                    else if (code.operand is Label[] branches)
                    {
                        foreach (Label branchTarget in branches)
                            if (!labels.TryGetValue(branchTarget, out int target) || !Enqueue(target)) return new Evidence();
                    }
                    else return new Evidence();
                    if (flow == FlowControl.Branch) continue;
                }
                if (!Enqueue(index + 1)) return new Evidence();
            }
            return result;
        }

        private static void Transfer(MethodBase method, CodeInstruction code, int index, Frame frame,
            ulong arguments, HashSet<int> addressedLocals, Evidence result)
        {
            OpCode op = code.opcode;
            if (Argument(code, method, false, out int argument))
            { frame.Stack.Add(RimKataWeaponReceiverProof.Has(arguments, argument) ? Value.OwnVerb : Value.Unknown); return; }
            if (Argument(code, method, true, out _)) { frame.Pop(); return; }
            if (Local(code, true, out int local))
            { Value value = frame.Pop(); frame.Locals[local] = addressedLocals.Contains(local) ? Value.Unknown : value; return; }
            if (Local(code, false, out local))
            { frame.Stack.Add(!addressedLocals.Contains(local) && frame.Locals.TryGetValue(local, out Value value) ? value : Value.Unknown); return; }
            if (op == OpCodes.Dup) { Value value = frame.Pop(); frame.Stack.Add(value); frame.Stack.Add(value); return; }
            if (op == OpCodes.Castclass || op == OpCodes.Isinst) return;
            if (Integer(code, out int constant))
            { frame.Stack.Add(constant == (int)VerbState.Idle ? Value.Idle : Value.Unknown); return; }
            if (op == OpCodes.Ldfld && Equals(code.operand, Completed))
            { frame.Stack.Add(frame.Pop() == Value.OwnVerb ? Value.OwnCallback : Value.OtherCallback); return; }
            if (op == OpCodes.Stfld)
            {
                Value value = frame.Pop(), receiver = frame.Pop();
                if (Equals(code.operand, StateField)) frame.Idle = receiver == Value.OwnVerb && value == Value.Idle;
                return;
            }
            if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) && code.operand is MethodBase called)
            {
                int count = called.GetParameters().Length;
                for (int i = 0; i < count; i++) frame.Pop();
                Value receiver = called.IsStatic || op == OpCodes.Newobj ? Value.Unknown : frame.Pop();
                if (called.DeclaringType != null && typeof(Delegate).IsAssignableFrom(called.DeclaringType))
                    result.Invocations[index] = called.Name == "Invoke" && !called.IsStatic
                        && called.DeclaringType == typeof(Action)
                        ? receiver == Value.OwnCallback ? CallbackKind.Own
                            : receiver == Value.OtherCallback ? CallbackKind.Other : CallbackKind.Unknown
                        : CallbackKind.Unknown;
                // A call may change state, including through a retained alias. Only an
                // Idle store after the last call can independently prove an Idle return.
                frame.Idle = false;
                if (op == OpCodes.Newobj || called is MethodInfo info && info.ReturnType != typeof(void)) frame.Stack.Add(Value.Unknown);
                return;
            }
            if (op == OpCodes.Ret)
            {
                if (frame.Idle) result.IdleReturns.Add(index); else result.IdleReturns.Remove(index);
            }
            if (op == OpCodes.Stind_I4 || op == OpCodes.Stobj || op == OpCodes.Calli) frame.Idle = false;
            int pops = PopCount(op.StackBehaviourPop), pushes = PushCount(op.StackBehaviourPush);
            if (pops < 0 || pushes < 0) { frame.Stack.Clear(); frame.Locals.Clear(); frame.Idle = false; }
            else
            {
                for (int i = 0; i < pops; i++) frame.Pop();
                for (int i = 0; i < pushes; i++) frame.Stack.Add(Value.Unknown);
            }
        }

        private static bool Integer(CodeInstruction code, out int value)
        {
            OpCode op = code.opcode;
            if (op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S) { value = Convert.ToInt32(code.operand); return true; }
            value = op == OpCodes.Ldc_I4_M1 ? -1 : op == OpCodes.Ldc_I4_0 ? 0 : op == OpCodes.Ldc_I4_1 ? 1
                : op == OpCodes.Ldc_I4_2 ? 2 : op == OpCodes.Ldc_I4_3 ? 3 : op == OpCodes.Ldc_I4_4 ? 4
                : op == OpCodes.Ldc_I4_5 ? 5 : op == OpCodes.Ldc_I4_6 ? 6 : op == OpCodes.Ldc_I4_7 ? 7
                : op == OpCodes.Ldc_I4_8 ? 8 : int.MinValue;
            return value != int.MinValue;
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
