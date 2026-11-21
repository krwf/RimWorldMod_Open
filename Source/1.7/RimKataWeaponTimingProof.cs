using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Preparation only. A supported timing source is the unchanged result of an
    // argument-free getter on this Verb, stored on this Verb. Unknown expressions
    // retain their original execution; they are never sampled or reconstructed.
    internal static class RimKataWeaponTimingProof
    {
        private static readonly FieldInfo Count = AccessTools.Field(typeof(Verb), "burstShotsLeft");
        private static readonly FieldInfo Spacing = AccessTools.Field(typeof(Verb), "ticksToNextBurstShot");
        private static readonly FieldInfo State = AccessTools.Field(typeof(Verb), "state");
        private static readonly MethodInfo Shot = AccessTools.Method(typeof(Verb), "TryCastShot");

        internal sealed class Sources
        {
            private readonly Dictionary<(MethodBase, int), MethodInfo> counts = new Dictionary<(MethodBase, int), MethodInfo>();
            private readonly Dictionary<(MethodBase, int), MethodInfo> spacings = new Dictionary<(MethodBase, int), MethodInfo>();
            private int budget = RimKataWeaponExecutionDiscovery.MaximumInstructions;
            internal string Reason;
            internal void Invalidate(string reason) => Reason ??= reason;

            internal void Inspect(MethodInfo method, List<CodeInstruction> codes, ulong arguments, Type verbType, bool warmup, bool tick = false)
            {
                if (!codes.Exists(code => (code.opcode == OpCodes.Stfld || code.opcode == OpCodes.Ldflda)
                    && (Equals(code.operand, Count) || Equals(code.operand, Spacing)))) return;
                Evidence evidence = Read(method, codes, arguments, verbType, ref budget);
                if (evidence == null) { Reject(method, "Timing control flow could not be established."); return; }
                var stores = new List<Store>(evidence.Stores.Values);
                bool initializesCount = stores.Exists(store => Equals(store.Field, Count) && store.Value.Kind != Kind.Decrement
                    && (store.Value.Kind != Kind.Constant || store.Value.Number != 0));
                var failedCounts = new HashSet<int>();
                if (!initializesCount && !warmup)
                    foreach (Store store in stores)
                        if (store.Own && Equals(store.Field, Count) && store.Value.Kind == Kind.Constant && store.Value.Number == 0
                            && FailedShotCount(codes, evidence, store.Index, ref budget)) failedCounts.Add(store.Index);
                bool reset = stores.TrueForAll(store => !Equals(store.Field, Count) && !Equals(store.Field, Spacing)
                    || store.Own && store.Idle && store.Value.Kind == Kind.Constant && store.Value.Number == 0);
                foreach (Store store in stores)
                {
                    bool count = Equals(store.Field, Count);
                    if (!count && !Equals(store.Field, Spacing)) continue;
                    if (!store.Own) { Reject(method, "A timing write has an unresolved weapon receiver."); continue; }
                    bool initializes = stores.Exists(other => Equals(other.Field, store.Field)
                        && other.Value.Kind != Kind.Decrement && (other.Value.Kind != Kind.Constant || other.Value.Number != 0));
                    if (store.Value.Kind == Kind.Decrement && Equals(store.Value.Field, store.Field)
                        && !initializes && !warmup && (count ? evidence.ShotDecrements.Contains(store.Index) : tick)) continue;
                    // A zero is maintenance only on a proved reset/exhaustion path.
                    // An Idle or decrement in another branch is not evidence for it.
                    if (store.Value.Kind == Kind.Constant && store.Value.Number == 0 && (reset
                        && KeepsIdle(codes, evidence, store.Index + 1, ref budget)
                        || count && !initializes && stores.Exists(other => other.Own && Equals(other.Field, Count)
                            && other.Value.Kind == Kind.Decrement && Equals(other.Value.Field, Count))
                        && (failedCounts.Contains(store.Index)
                            || ReachesIdle(codes, evidence, store.Index + 1, ref budget)))) continue;
                    if (store.Value.Kind != Kind.Reader)
                    { Reject(method, "A timing write is not a proven unchanged reader result."); continue; }
                    (count ? counts : spacings)[(method, store.Index)] = store.Value.Reader;
                }
            }

            internal bool TryReaders(out MethodInfo count, out MethodInfo spacing)
            {
                count = Select(counts); spacing = Select(spacings);
                return Reason == null && count != null && spacing != null;
            }

            private MethodInfo Select(Dictionary<(MethodBase, int), MethodInfo> sources)
            {
                MethodInfo selected = null;
                foreach (MethodInfo candidate in sources.Values)
                {
                    if (selected != null && selected != candidate)
                    { Reason ??= "Timing writes do not establish one unchanged reader."; return null; }
                    selected = candidate;
                }
                return selected;
            }

            private void Reject(MethodBase method, string reason)
                => Reason ??= reason + " " + method.DeclaringType?.FullName + "." + method.Name;
        }

        private enum Kind { Unknown, Own, Reader, Field, Constant, Decrement, ShotResult }
        private readonly struct Value
        {
            internal readonly Kind Kind;
            internal readonly MethodInfo Reader;
            internal readonly FieldInfo Field;
            internal readonly int Number;
            internal Value(Kind kind, MethodInfo reader = null, FieldInfo field = null, int number = 0)
            { Kind = kind; Reader = reader; Field = field; Number = number; }
        }
        private readonly struct Store
        {
            internal readonly int Index;
            internal readonly FieldInfo Field;
            internal readonly bool Own;
            internal readonly Value Value;
            internal readonly bool Idle;
            internal Store(int index, FieldInfo field, bool own, Value value, bool idle = false)
            { Index = index; Field = field; Own = own; Value = value; Idle = idle; }
        }

        private sealed class Evidence
        {
            internal readonly Dictionary<int, Store> Stores = new Dictionary<int, Store>();
            internal readonly Dictionary<int, bool> ZeroBranches = new Dictionary<int, bool>();
            internal readonly Dictionary<int, bool> FailedShotBranches = new Dictionary<int, bool>();
            internal readonly HashSet<int> ShotDecrements = new HashSet<int>();
            internal readonly Dictionary<Label, int> Labels = new Dictionary<Label, int>();
        }

        private sealed class Frame
        {
            internal readonly List<Value> Stack = new List<Value>();
            internal readonly Dictionary<int, Value> Locals = new Dictionary<int, Value>();
            internal bool Idle;
            internal Frame Copy()
            {
                var copy = new Frame { Idle = Idle }; copy.Stack.AddRange(Stack);
                foreach (var local in Locals) copy.Locals.Add(local.Key, local.Value);
                return copy;
            }
            internal Value Pop()
            {
                if (Stack.Count == 0) return default;
                int index = Stack.Count - 1; Value value = Stack[index]; Stack.RemoveAt(index); return value;
            }
            internal bool Merge(Frame other, out bool changed)
            {
                changed = false;
                if (Stack.Count != other.Stack.Count) return false;
                for (int i = 0; i < Stack.Count; i++)
                    if (!Stack[i].Equals(other.Stack[i]) && Stack[i].Kind != Kind.Unknown)
                    { Stack[i] = default; changed = true; }
                foreach (int index in new List<int>(Locals.Keys))
                {
                    other.Locals.TryGetValue(index, out Value value);
                    if (!Locals[index].Equals(value) && Locals[index].Kind != Kind.Unknown)
                    { Locals[index] = default; changed = true; }
                }
                if (Idle && !other.Idle) { Idle = false; changed = true; }
                return true;
            }
        }

        private static Evidence Read(MethodInfo method, List<CodeInstruction> codes, ulong arguments, Type verbType, ref int budget)
        {
            if (codes.Count == 0 || codes.Exists(code => code.blocks.Count != 0)) return null;
            var result = new Evidence();
            var invalidLocals = new HashSet<int>();
            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction code = codes[i];
                foreach (Label label in code.labels) result.Labels[label] = i;
                if ((code.opcode == OpCodes.Starg || code.opcode == OpCodes.Starg_S
                        || code.opcode == OpCodes.Ldarga || code.opcode == OpCodes.Ldarga_S))
                {
                    int index = Index(code.operand, method);
                    if (index >= 0 && index < 64) arguments &= ~(1UL << index);
                }
                if (code.opcode == OpCodes.Ldloca || code.opcode == OpCodes.Ldloca_S) invalidLocals.Add(LocalIndex(code.operand));
            }
            var frames = new Frame[codes.Count];
            var pending = new Queue<int>();
            var queued = new bool[codes.Count];
            frames[0] = new Frame(); pending.Enqueue(0); queued[0] = true;
            while (pending.Count != 0)
            {
                if (--budget < 0) return null;
                int index = pending.Dequeue(); queued[index] = false;
                Frame frame = frames[index].Copy();
                CodeInstruction code = codes[index];
                Transfer(method, code, index, frame, arguments, invalidLocals, verbType, result);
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
                    { if (!result.Labels.TryGetValue(branch, out int target) || !Enqueue(target)) return null; }
                    else if (code.operand is Label[] branches)
                    {
                        foreach (Label targetLabel in branches)
                            if (!result.Labels.TryGetValue(targetLabel, out int target) || !Enqueue(target)) return null;
                    }
                    else return null;
                    if (flow == FlowControl.Branch) continue;
                }
                if (!Enqueue(index + 1)) return null;
            }
            return result;
        }

        private static void Transfer(MethodInfo method, CodeInstruction code, int index, Frame frame,
            ulong arguments, HashSet<int> invalidLocals, Type verbType, Evidence result)
        {
                var stack = frame.Stack; var locals = frame.Locals;
                Value Pop() => frame.Pop();
                OpCode op = code.opcode;
                int arg = op == OpCodes.Ldarg_0 ? 0 : op == OpCodes.Ldarg_1 ? 1 : op == OpCodes.Ldarg_2 ? 2 : op == OpCodes.Ldarg_3 ? 3
                    : op == OpCodes.Ldarg || op == OpCodes.Ldarg_S ? Index(code.operand, method) : -1;
                if (arg >= 0) { stack.Add(RimKataWeaponReceiverProof.Has(arguments, arg) ? new Value(Kind.Own) : default); return; }
                if (Local(code, true, out int local)) { Value value = Pop(); locals[local] = invalidLocals.Contains(local) ? default : value; return; }
                if (Local(code, false, out local)) { stack.Add(locals.TryGetValue(local, out Value value) ? value : default); return; }
                if (op == OpCodes.Dup) { Value value = Pop(); stack.Add(value); stack.Add(value); return; }
                if (op == OpCodes.Castclass || op == OpCodes.Isinst) return;
                if (op == OpCodes.Ldc_I4_0 || op == OpCodes.Ldc_I4_1)
                { stack.Add(new Value(Kind.Constant, number: op == OpCodes.Ldc_I4_1 ? 1 : 0)); return; }
                if (op == OpCodes.Ldfld && code.operand is FieldInfo read)
                { stack.Add(Pop().Kind == Kind.Own ? new Value(Kind.Field, field: read) : default); return; }
                if (op == OpCodes.Ldflda && code.operand is FieldInfo addressed)
                { result.Stores[index] = new Store(index, addressed, false, default); frame.Idle = false; Pop(); stack.Add(default); return; }
                if (op == OpCodes.Stfld && code.operand is FieldInfo field)
                {
                    Value value = Pop(), owner = Pop();
                    if (Equals(field, State)) frame.Idle = owner.Kind == Kind.Own && value.Kind == Kind.Constant && value.Number == (int)VerbState.Idle;
                    result.Stores[index] = new Store(index, field, owner.Kind == Kind.Own, value, frame.Idle); return;
                }
                if (op == OpCodes.Sub)
                {
                    Value right = Pop(), left = Pop();
                    stack.Add(left.Kind == Kind.Field && right.Kind == Kind.Constant && right.Number == 1
                        ? new Value(Kind.Decrement, field: left.Field) : default); return;
                }
                if (op.FlowControl == FlowControl.Cond_Branch)
                {
                    result.ZeroBranches.Remove(index);
                    result.FailedShotBranches.Remove(index);
                    if (stack.Count != 0 && stack[stack.Count - 1].Kind == Kind.ShotResult)
                    {
                        if (op == OpCodes.Brfalse || op == OpCodes.Brfalse_S) result.FailedShotBranches[index] = true;
                        else if (op == OpCodes.Brtrue || op == OpCodes.Brtrue_S) result.FailedShotBranches[index] = false;
                    }
                    if (stack.Count >= 2 && stack[stack.Count - 2].Kind == Kind.Field
                        && Equals(stack[stack.Count - 2].Field, Count)
                        && stack[stack.Count - 1].Kind == Kind.Constant && stack[stack.Count - 1].Number == 0)
                    {
                        if (op == OpCodes.Ble || op == OpCodes.Ble_S || op == OpCodes.Beq || op == OpCodes.Beq_S
                            || op == OpCodes.Bge || op == OpCodes.Bge_S) result.ZeroBranches[index] = true;
                        else if (op == OpCodes.Bgt || op == OpCodes.Bgt_S || op == OpCodes.Blt || op == OpCodes.Blt_S
                            || op == OpCodes.Bne_Un || op == OpCodes.Bne_Un_S) result.ZeroBranches[index] = false;
                    }
                }
                if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) && code.operand is MethodBase called)
                {
                    ParameterInfo[] parameters = called.GetParameters();
                    for (int parameter = 0; parameter < parameters.Length; parameter++) Pop();
                    Value owner = called.IsStatic || op == OpCodes.Newobj ? default : Pop();
                    // Even an argument-free getter may have a hook or mutate state.
                    // Only a later Idle store can re-establish a local reset proof.
                    frame.Idle = false;
                    if (op == OpCodes.Newobj) stack.Add(default);
                    else if (called is MethodInfo reader && reader.ReturnType != typeof(void))
                    {
                        bool valid = owner.Kind == Kind.Own && !reader.IsStatic && reader.ReturnType == typeof(int)
                            && parameters.Length == 0 && !reader.ContainsGenericParameters && typeof(Verb).IsAssignableFrom(reader.DeclaringType);
                        bool shot = owner.Kind == Kind.Own && reader.IsVirtual && reader.GetBaseDefinition() == Shot.GetBaseDefinition();
                        stack.Add(shot ? new Value(Kind.ShotResult) : valid ? new Value(Kind.Reader, reader: op == OpCodes.Callvirt
                            ? RimKataWeaponExecutionDiscovery.ResolveSlot(verbType, reader) : reader) : default);
                    }
                    return;
                }
                int pops = Pops(op.StackBehaviourPop), pushes = Pushes(op.StackBehaviourPush);
                if (pops < 0 || pushes < 0) { stack.Clear(); locals.Clear(); frame.Idle = false; }
                else { for (int pop = 0; pop < pops; pop++) Pop(); for (int push = 0; push < pushes; push++) stack.Add(default); }
        }

        // A failed shot cancels the remaining burst; it does not choose its initial
        // count. Prove the actual own-shot result and its paired successful decrement.
        // This avoids assuming that a later mode getter is pure merely from its type.
        private static bool FailedShotCount(List<CodeInstruction> codes, Evidence evidence, int zero, ref int budget)
        {
            foreach (var branch in evidence.FailedShotBranches)
            {
                if (!(codes[branch.Key].operand is Label label) || !evidence.Labels.TryGetValue(label, out int target)) continue;
                int failure = branch.Value ? target : branch.Key + 1;
                int success = branch.Value ? branch.Key + 1 : target;
                if (!DirectFailure(codes, evidence, failure, zero, ref budget)) continue;
                var pending = new Stack<int>(); var visited = new HashSet<int>();
                pending.Push(success); var decrements = new HashSet<int>(); bool valid = true;
                while (pending.Count != 0 && valid)
                {
                    if (--budget < 0) return false;
                    int index = pending.Pop();
                    if (index < 0 || index >= codes.Count || index == zero) { valid = false; break; }
                    if (!visited.Add(index)) continue;
                    if (evidence.Stores.TryGetValue(index, out Store store) && Equals(store.Field, Count))
                    {
                        if (!store.Own || store.Value.Kind != Kind.Decrement || !Equals(store.Value.Field, Count)) { valid = false; break; }
                        decrements.Add(index); continue;
                    }
                    CodeInstruction code = codes[index]; FlowControl flow = code.opcode.FlowControl;
                    if (flow == FlowControl.Return || flow == FlowControl.Throw) continue;
                    if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                    {
                        if (!(code.operand is Label next) || !evidence.Labels.TryGetValue(next, out int destination)
                            || destination <= index) { valid = false; break; }
                        pending.Push(destination);
                        if (flow == FlowControl.Branch) continue;
                    }
                    pending.Push(index + 1);
                }
                if (valid && decrements.Count != 0) { evidence.ShotDecrements.UnionWith(decrements); return true; }
            }
            return false;
        }

        private static bool DirectFailure(List<CodeInstruction> codes, Evidence evidence, int start, int zero, ref int budget)
        {
            for (int index = start, steps = 0; steps < 32; steps++, index++)
            {
                if (--budget < 0 || index < 0 || index >= codes.Count) return false;
                if (index == zero) return true;
                if (evidence.Stores.ContainsKey(index)) return false;
                CodeInstruction code = codes[index]; FlowControl flow = code.opcode.FlowControl;
                if (flow == FlowControl.Branch)
                {
                    if (!(code.operand is Label label) || !evidence.Labels.TryGetValue(label, out int target) || target <= index) return false;
                    index = target - 1;
                }
                else if (flow != FlowControl.Next && flow != FlowControl.Meta) return false;
            }
            return false;
        }

        private static bool ReachesIdle(List<CodeInstruction> codes, Evidence evidence, int start, ref int budget)
        {
            var pending = new Stack<int>(); var visited = new HashSet<int>();
            pending.Push(start); bool reached = false;
            while (pending.Count != 0)
            {
                if (--budget < 0) return false;
                int index = pending.Pop();
                if (index < 0 || index >= codes.Count) return false;
                if (!visited.Add(index)) continue;
                if (evidence.Stores.TryGetValue(index, out Store store))
                {
                    if (Equals(store.Field, State) && store.Own && store.Value.Kind == Kind.Constant
                        && store.Value.Number == (int)VerbState.Idle) { reached = true; continue; }
                    if (Equals(store.Field, Count) || Equals(store.Field, Spacing)) return false;
                }
                CodeInstruction code = codes[index]; FlowControl flow = code.opcode.FlowControl;
                if (flow == FlowControl.Return || flow == FlowControl.Throw) return false;
                if (code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt
                    || code.opcode == OpCodes.Newobj || code.opcode == OpCodes.Calli) return false;
                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                {
                    if (!(code.operand is Label label) || !evidence.Labels.TryGetValue(label, out int target)) return false;
                    if (target <= index) return false;
                    bool known = evidence.ZeroBranches.TryGetValue(index, out bool take);
                    if (!known || take) pending.Push(target);
                    if (flow == FlowControl.Branch || known && take) continue;
                }
                pending.Push(index + 1);
            }
            return reached;
        }

        private static bool KeepsIdle(List<CodeInstruction> codes, Evidence evidence, int start, ref int budget)
        {
            var pending = new Stack<int>(); var visited = new HashSet<int>();
            pending.Push(start); bool returned = false;
            while (pending.Count != 0)
            {
                if (--budget < 0) return false;
                int index = pending.Pop();
                if (index < 0 || index >= codes.Count) return false;
                if (!visited.Add(index)) continue;
                if (evidence.Stores.TryGetValue(index, out Store store) && Equals(store.Field, State)
                    && !(store.Own && store.Value.Kind == Kind.Constant && store.Value.Number == (int)VerbState.Idle)) return false;
                CodeInstruction code = codes[index]; FlowControl flow = code.opcode.FlowControl;
                if (code.opcode == OpCodes.Ret) { returned = true; continue; }
                if (flow == FlowControl.Throw || flow == FlowControl.Call || code.opcode == OpCodes.Stind_I4 || code.opcode == OpCodes.Stobj) return false;
                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                {
                    if (!(code.operand is Label label) || !evidence.Labels.TryGetValue(label, out int target) || target <= index) return false;
                    pending.Push(target);
                    if (flow == FlowControl.Branch) continue;
                }
                pending.Push(index + 1);
            }
            return returned;
        }

        private static int Index(object operand, MethodBase method)
            => operand is ParameterInfo parameter ? parameter.Position + (method.IsStatic ? 0 : 1) : Convert.ToInt32(operand);
        private static int LocalIndex(object operand)
            => operand is LocalVariableInfo variable ? variable.LocalIndex : Convert.ToInt32(operand);
        private static bool Local(CodeInstruction code, bool store, out int index)
        {
            index = code.opcode == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0) ? 0 : code.opcode == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1) ? 1
                : code.opcode == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2) ? 2 : code.opcode == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3) ? 3 : -1;
            if (code.opcode == (store ? OpCodes.Stloc : OpCodes.Ldloc) || code.opcode == (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S)) index = LocalIndex(code.operand);
            return index >= 0;
        }
        private static int Pops(StackBehaviour behavior)
        {
            switch (behavior)
            {
                case StackBehaviour.Pop0: return 0;
                case StackBehaviour.Pop1: case StackBehaviour.Popi: case StackBehaviour.Popref: return 1;
                case StackBehaviour.Pop1_pop1: case StackBehaviour.Popi_pop1: case StackBehaviour.Popi_popi: case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4: case StackBehaviour.Popi_popr8: case StackBehaviour.Popref_pop1: case StackBehaviour.Popref_popi: return 2;
                case StackBehaviour.Popi_popi_popi: case StackBehaviour.Popref_popi_pop1: case StackBehaviour.Popref_popi_popi:
                case StackBehaviour.Popref_popi_popi8: case StackBehaviour.Popref_popi_popr4: case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popref: return 3;
                default: return -1;
            }
        }
        private static int Pushes(StackBehaviour behavior)
        {
            switch (behavior)
            {
                case StackBehaviour.Push0: return 0;
                case StackBehaviour.Push1: case StackBehaviour.Pushi: case StackBehaviour.Pushi8: case StackBehaviour.Pushr4:
                case StackBehaviour.Pushr8: case StackBehaviour.Pushref: return 1;
                case StackBehaviour.Push1_push1: return 2;
                default: return -1;
            }
        }
    }
}
