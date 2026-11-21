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
            var addressedLocals = new HashSet<int>();
            // An argument/local whose address can escape is never identity evidence,
            // even if a later call writes through an alias retained earlier in the body.
            foreach (CodeInstruction code in codes)
            {
                if (Argument(code, method, true, out int argument) || ArgumentAddress(code, method, out argument))
                { if (argument >= 0 && argument < 64) arguments &= ~(1UL << argument); }
                if (LocalAddress(code, out int local)) addressedLocals.Add(local);
            }
            var stack = new List<bool>();
            var locals = new Dictionary<int, bool>();
            bool Pop()
            {
                if (stack.Count == 0) return false;
                int last = stack.Count - 1;
                bool value = stack[last]; stack.RemoveAt(last); return value;
            }
            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction code = codes[i];
                OpCode op = code.opcode;
                // No evidence is shared across a control-flow join or exception edge.
                // Direct argument loads after the join can still establish the receiver.
                if (code.labels.Count != 0 || code.blocks.Count != 0) { stack.Clear(); locals.Clear(); }
                if (Argument(code, method, false, out int argument)) { stack.Add(Has(arguments, argument)); continue; }
                if (Argument(code, method, true, out _)) { Pop(); continue; }
                if (Local(code, true, out int local)) { locals[local] = Pop() && !addressedLocals.Contains(local); continue; }
                if (Local(code, false, out local)) { stack.Add(!addressedLocals.Contains(local) && locals.TryGetValue(local, out bool known) && known); continue; }
                if (op == OpCodes.Dup) { bool value = Pop(); stack.Add(value); stack.Add(value); continue; }
                if (op == OpCodes.Castclass || op == OpCodes.Isinst) continue;
                if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) && code.operand is MethodBase called)
                {
                    int count = called.GetParameters().Length + (called.IsStatic || op == OpCodes.Newobj ? 0 : 1);
                    ulong inputs = 0;
                    for (int argumentIndex = count - 1; argumentIndex >= 0; argumentIndex--)
                        if (Pop() && argumentIndex < 64) inputs |= 1UL << argumentIndex;
                    result[i] = op == OpCodes.Newobj ? 0 : inputs;
                    // Returning a Verb does not prove it is the supplied instance.
                    if (op == OpCodes.Newobj || called is MethodInfo info && info.ReturnType != typeof(void)) stack.Add(false);
                    continue;
                }
                int pops = PopCount(op.StackBehaviourPop), pushes = PushCount(op.StackBehaviourPush);
                if (pops < 0 || pushes < 0) { stack.Clear(); locals.Clear(); }
                else
                {
                    for (int pop = 0; pop < pops; pop++) Pop();
                    for (int push = 0; push < pushes; push++) stack.Add(false);
                }
                if (op.FlowControl == FlowControl.Branch || op.FlowControl == FlowControl.Cond_Branch
                    || op.FlowControl == FlowControl.Return || op.FlowControl == FlowControl.Throw)
                { stack.Clear(); locals.Clear(); }
            }
            return result;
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
