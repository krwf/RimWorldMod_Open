using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Preparation-only reachability proof. This never changes or invokes an external
    // callback: its original wrapper remains in the firing/effect execution.
    internal static class RimKataWeaponDefinitionGuard
    {
        private static readonly MethodInfo EquipmentSource = AccessTools.PropertyGetter(typeof(Verb), nameof(Verb.EquipmentSource));
        private static readonly MethodInfo EquipmentCompSource = AccessTools.PropertyGetter(typeof(Verb), nameof(Verb.EquipmentCompSource));
        private static readonly MethodInfo DirectOwner = AccessTools.PropertyGetter(typeof(Verb), nameof(Verb.DirectOwner));
        private static readonly FieldInfo ThingDefinition = AccessTools.Field(typeof(Thing), nameof(Thing.def));
        private static readonly FieldInfo VerbTracker = AccessTools.Field(typeof(Verb), nameof(Verb.verbTracker));
        private static readonly FieldInfo TrackerOwner = AccessTools.Field(typeof(VerbTracker), "directOwner");
        private static readonly FieldInfo ComponentParent = AccessTools.Field(typeof(ThingComp), nameof(ThingComp.parent));
        private enum Value { Unknown, Null, False, True, Verb, Tracker, Owner, Equipment, Definition, BooleanReference }
        private enum Purpose { ExtensionGuard, GetterPrefix, EquipmentGetter }

        private sealed class Path
        {
            internal int Position;
            internal readonly List<Value> Stack = new List<Value>();
            internal readonly Dictionary<int, Value> Locals = new Dictionary<int, Value>();
            internal Path Copy(int position)
            {
                var copy = new Path { Position = position };
                copy.Stack.AddRange(Stack);
                foreach (var local in Locals) copy.Locals.Add(local.Key, local.Value);
                return copy;
            }
            internal Value Pop()
            {
                if (Stack.Count == 0) throw new InvalidOperationException("An extension guard has an invalid stack.");
                int last = Stack.Count - 1;
                Value value = Stack[last]; Stack.RemoveAt(last); return value;
            }
        }

        // The extension set and actual equippable owner declaration affect this proof.
        // Keep ambiguous owner counts distinct even when their classes are identical.
        internal static string Fingerprint(ThingDef weapon)
        {
            var types = new SortedSet<string>(StringComparer.Ordinal);
            if (weapon?.modExtensions != null)
                foreach (DefModExtension extension in weapon.modExtensions)
                    if (extension != null) types.Add("extension|" + RimKataWeaponExecutionPlans.TypeIdentity(extension.GetType()));
            var owners = new List<string>();
            if (weapon?.comps != null)
                foreach (CompProperties comp in weapon.comps)
                    if (comp?.compClass != null && typeof(CompEquippable).IsAssignableFrom(comp.compClass))
                        owners.Add(RimKataWeaponExecutionPlans.TypeIdentity(comp.compClass));
            owners.Sort(StringComparer.Ordinal);
            return RimKataEquipmentMemory.Fingerprint(string.Join("\n", types) + "\nowners=" + owners.Count
                + "\n" + string.Join("\n", owners));
        }

        internal static bool ExcludesPatch(MethodInfo patch, MethodBase original, ThingDef weapon,
            Type verbType, bool prefix = false, HashSet<MethodInfo> dependencies = null)
        {
            if (patch == null || original == null || weapon == null || verbType == null
                || original.IsStatic || !typeof(Verb).IsAssignableFrom(original.DeclaringType)
                || !original.DeclaringType.IsAssignableFrom(verbType) || !patch.IsStatic
                || (patch.ReturnType != typeof(void) && (!prefix || patch.ReturnType != typeof(bool)))
                || patch.ContainsGenericParameters) return false;
            var proofMethods = new HashSet<MethodInfo> { patch };
            try
            {
                if (Patched(patch)) return false;
                Type owner = EquippableOwner(weapon);
                if (owner == null) return false;
                if (!ProvesEquipmentGetter(weapon, verbType, owner, proofMethods)
                    || !Prove(patch, weapon, verbType, owner, Purpose.ExtensionGuard, proofMethods)) return false;
                return true;
            }
            catch { return false; }
            // Failed proofs depend on the code/patch state which stopped them too.
            // This is invalidation evidence, never proof of an inert callback.
            finally { dependencies?.UnionWith(proofMethods); }
        }

        private static Type EquippableOwner(ThingDef weapon)
        {
            Type owner = null;
            if (weapon.comps == null) return null;
            foreach (CompProperties comp in weapon.comps)
                if (comp?.compClass != null && typeof(CompEquippable).IsAssignableFrom(comp.compClass))
                {
                    if (owner != null || comp.compClass.IsAbstract || comp.compClass.ContainsGenericParameters) return null;
                    owner = comp.compClass;
                }
            return owner;
        }

        private static bool ProvesEquipmentGetter(ThingDef weapon, Type verbType, Type owner, HashSet<MethodInfo> dependencies)
        {
            // RimKata obtains this weapon's verbs from its declared CompEquippable.
            // Only the native tracker -> owner readers establish that source; a rewritten
            // owner reader cannot be replaced by a declaration about the weapon's Def.
            if (DirectOwner != null) dependencies.Add(DirectOwner);
            if (EquipmentCompSource != null) dependencies.Add(EquipmentCompSource);
            if (Patched(DirectOwner) || Patched(EquipmentCompSource)) return false;
            List<CodeInstruction> direct = Body(DirectOwner), equipment = Body(EquipmentCompSource);
            if (direct.Count != 4 || direct[0].opcode != OpCodes.Ldarg_0
                || direct[1].opcode != OpCodes.Ldfld || !Equals(direct[1].operand, VerbTracker)
                || direct[2].opcode != OpCodes.Ldfld || !Equals(direct[2].operand, TrackerOwner)
                || direct[3].opcode != OpCodes.Ret || equipment.Count != 4
                || equipment[0].opcode != OpCodes.Ldarg_0 || equipment[1].opcode != OpCodes.Call
                || !Equals(equipment[1].operand, DirectOwner) || equipment[2].opcode != OpCodes.Isinst
                || !Equals(equipment[2].operand, typeof(CompEquippable)) || equipment[3].opcode != OpCodes.Ret) return false;
            if (EquipmentSource != null) dependencies.Add(EquipmentSource);
            Patches patches = Harmony.GetPatchInfo(EquipmentSource);
            if (patches != null)
            {
                if (patches.Postfixes.Count != 0 || patches.Transpilers.Count != 0 || patches.Finalizers.Count != 0) return false;
                foreach (string kind in new[] { "InnerPostfixes", "InnerFinalizers" })
                    foreach (Patch ignored in RimKataWeaponExecutionPlans.ExtraPatches(patches, kind)) return false;
                foreach (Patch patch in patches.Prefixes)
                    if (!ProvesGetterPrefix(patch.PatchMethod, weapon, verbType, owner, dependencies)) return false;
                foreach (Patch patch in RimKataWeaponExecutionPlans.ExtraPatches(patches, "InnerPrefixes"))
                    if (!ProvesGetterPrefix(patch.PatchMethod, weapon, verbType, owner, dependencies)) return false;
            }
            if (!Prove(EquipmentSource, weapon, verbType, owner, Purpose.EquipmentGetter, dependencies)) return false;
            return true;
        }

        private static bool ProvesGetterPrefix(MethodInfo prefix, ThingDef weapon, Type verbType, Type owner,
            HashSet<MethodInfo> dependencies)
        {
            if (prefix == null) return false;
            dependencies.Add(prefix);
            return prefix.IsStatic && prefix.ReturnType == typeof(bool)
                && !prefix.ContainsGenericParameters && !Patched(prefix)
                && Prove(prefix, weapon, verbType, owner, Purpose.GetterPrefix, dependencies);
        }

        private static List<CodeInstruction> Body(MethodInfo method)
        {
            List<CodeInstruction> codes = PatchProcessor.GetOriginalInstructions(method);
            if (codes.Exists(code => code.blocks.Count != 0)) throw new NotSupportedException("An owner reader contains exception handling.");
            codes.RemoveAll(code => code.opcode == OpCodes.Nop);
            return codes;
        }

        private static bool Prove(MethodInfo method, ThingDef weapon, Type verbType, Type owner,
            Purpose purpose, HashSet<MethodInfo> dependencies)
        {
                dependencies.Add(method);
                ParameterInfo[] parameters = method.GetParameters();
                int instance = purpose == Purpose.EquipmentGetter ? 0
                    : Array.FindIndex(parameters, parameter => parameter.Name == "__instance"
                    && typeof(Verb).IsAssignableFrom(parameter.ParameterType)
                    && parameter.ParameterType.IsAssignableFrom(verbType));
                if (instance < 0) return false;
                List<CodeInstruction> codes = PatchProcessor.GetOriginalInstructions(method);
                if (codes.Count == 0 || codes.Count > 512 || codes.Exists(code => code.blocks.Count != 0)) return false;
                var labels = new Dictionary<Label, int>();
                for (int i = 0; i < codes.Count; i++)
                    foreach (Label label in codes[i].labels) labels.Add(label, i);
                var pending = new Stack<Path>();
                pending.Push(new Path());
                bool absentExtension = false;
                int budget = 4096, paths = 0;
                while (pending.Count != 0)
                {
                    if (++paths > 128) return false;
                    Path path = pending.Pop();
                    bool returned = false;
                    while (path.Position < codes.Count)
                    {
                        if (--budget < 0) return false;
                        int position = path.Position++;
                        CodeInstruction code = codes[position];
                        OpCode op = code.opcode;
                        if (op == OpCodes.Nop) continue;
                        int argument = Argument(code, method.IsStatic);
                        if (argument >= 0)
                        {
                            int parameter = argument - (method.IsStatic ? 0 : 1);
                            if (argument != instance && (parameter < 0 || parameter >= parameters.Length)) return false;
                            path.Stack.Add(argument == instance ? Value.Verb
                                : parameters[parameter].ParameterType == typeof(bool).MakeByRefType()
                                    ? Value.BooleanReference : Value.Unknown);
                            continue;
                        }
                        if (Local(code, true, out int local)) { path.Locals[local] = path.Pop(); continue; }
                        if (Local(code, false, out local))
                        { path.Stack.Add(path.Locals.TryGetValue(local, out Value value) ? value : Value.Unknown); continue; }
                        if (op == OpCodes.Dup) { Value value = path.Pop(); path.Stack.Add(value); path.Stack.Add(value); continue; }
                        if (op == OpCodes.Pop) { path.Pop(); continue; }
                        if (op == OpCodes.Ldnull) { path.Stack.Add(Value.Null); continue; }
                        if (op == OpCodes.Ldc_I4_0 || op == OpCodes.Ldc_I4_1)
                        { path.Stack.Add(op == OpCodes.Ldc_I4_0 ? Value.False : Value.True); continue; }
                        if (op == OpCodes.Ldind_U1 && path.Pop() == Value.BooleanReference)
                        { path.Stack.Add(Value.Unknown); continue; }
                        if (op == OpCodes.Isinst && code.operand is Type cast)
                        {
                            Value value = path.Pop();
                            if (value == Value.Null) path.Stack.Add(Value.Null);
                            else if (value == Value.Owner) path.Stack.Add(cast.IsAssignableFrom(owner) ? value : Value.Null);
                            else if (value == Value.Verb) path.Stack.Add(cast.IsAssignableFrom(verbType) ? value : Value.Null);
                            else return false;
                            continue;
                        }
                        if (op == OpCodes.Ldfld && Equals(code.operand, VerbTracker) && path.Pop() == Value.Verb)
                        { path.Stack.Add(Value.Tracker); continue; }
                        if (op == OpCodes.Ldfld && Equals(code.operand, TrackerOwner) && path.Pop() == Value.Tracker)
                        { path.Stack.Add(Value.Owner); continue; }
                        if (purpose == Purpose.EquipmentGetter && op == OpCodes.Ldfld
                            && Equals(code.operand, ComponentParent) && path.Pop() == Value.Owner)
                        { path.Stack.Add(Value.Equipment); continue; }
                        if (op == OpCodes.Ldfld && Equals(code.operand, ThingDefinition) && path.Pop() == Value.Equipment)
                        { path.Stack.Add(Value.Definition); continue; }
                        if ((op == OpCodes.Call || op == OpCodes.Callvirt) && code.operand is MethodInfo called)
                        {
                            if (purpose == Purpose.ExtensionGuard && called == EquipmentSource && path.Pop() == Value.Verb)
                            { path.Stack.Add(Value.Equipment); continue; }
                            if (purpose != Purpose.ExtensionGuard && called == DirectOwner && path.Pop() == Value.Verb)
                            { path.Stack.Add(Value.Owner); continue; }
                            if (purpose == Purpose.EquipmentGetter && called == EquipmentCompSource && path.Pop() == Value.Verb)
                            { path.Stack.Add(Value.Owner); continue; }
                            if (purpose == Purpose.ExtensionGuard && called.DeclaringType == typeof(Def) && called.Name == nameof(Def.GetModExtension)
                                && !called.IsStatic && called.IsGenericMethod && called.GetParameters().Length == 0
                                && called.GetGenericArguments().Length == 1 && path.Pop() == Value.Definition)
                            {
                                dependencies.Add(called);
                                dependencies.Add(called.GetGenericMethodDefinition());
                                if (Patched(called) || Patched(called.GetGenericMethodDefinition())) return false;
                                Type extension = called.GetGenericArguments()[0];
                                if (!typeof(DefModExtension).IsAssignableFrom(extension)
                                    || weapon.modExtensions?.Exists(value => value != null && extension.IsInstanceOfType(value)) == true)
                                    return false;
                                absentExtension = true;
                                path.Stack.Add(Value.Null);
                                continue;
                            }
                            return false;
                        }
                        if (op == OpCodes.Ceq || op == OpCodes.Cgt_Un)
                        {
                            Value right = path.Pop(), left = path.Pop();
                            bool known = Constant(left) && Constant(right);
                            int leftNumber = left == Value.True ? 1 : 0, rightNumber = right == Value.True ? 1 : 0;
                            bool referenceNull = (NonNull(left) && right == Value.Null) || (left == Value.Null && NonNull(right));
                            path.Stack.Add(referenceNull ? op == OpCodes.Cgt_Un && NonNull(left) ? Value.True : Value.False : !known ? Value.Unknown
                                : (op == OpCodes.Ceq ? leftNumber == rightNumber : leftNumber > rightNumber) ? Value.True : Value.False);
                            continue;
                        }
                        bool unconditional = op == OpCodes.Br || op == OpCodes.Br_S;
                        bool whenTrue = op == OpCodes.Brtrue || op == OpCodes.Brtrue_S;
                        bool whenFalse = op == OpCodes.Brfalse || op == OpCodes.Brfalse_S;
                        if (unconditional || whenTrue || whenFalse)
                        {
                            if (!(code.operand is Label label) || !labels.TryGetValue(label, out int target)
                                || target <= position) return false;
                            if (unconditional) { path.Position = target; continue; }
                            Value condition = path.Pop();
                            bool? truth = condition == Value.True || NonNull(condition) ? true
                                : condition == Value.False || condition == Value.Null ? false : (bool?)null;
                            if (!truth.HasValue) pending.Push(path.Copy(target));
                            else if (truth.Value == whenTrue) path.Position = target;
                            continue;
                        }
                        if (op == OpCodes.Ret)
                        {
                            if (purpose == Purpose.EquipmentGetter)
                            { if (path.Pop() != Value.Equipment) return false; }
                            else if (method.ReturnType == typeof(bool) && path.Pop() != Value.True) return false;
                            if (path.Stack.Count != 0) return false;
                            returned = true;
                            break;
                        }
                        // Writes, addresses, other calls, indirect control flow and unknown
                        // predicates cannot establish an inert callback for this definition.
                        return false;
                    }
                    if (!returned) return false;
                }
                if (purpose == Purpose.ExtensionGuard && !absentExtension) return false;
                return true;
        }

        private static bool Patched(MethodBase method)
            => method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0;

        private static bool Constant(Value value)
            => value == Value.Null || value == Value.False || value == Value.True;

        private static bool NonNull(Value value)
            => value == Value.Verb || value == Value.Tracker || value == Value.Owner;

        private static int Argument(CodeInstruction code, bool isStatic)
        {
            if (code.opcode == OpCodes.Ldarg_0) return 0;
            if (code.opcode == OpCodes.Ldarg_1) return 1;
            if (code.opcode == OpCodes.Ldarg_2) return 2;
            if (code.opcode == OpCodes.Ldarg_3) return 3;
            if (code.opcode != OpCodes.Ldarg && code.opcode != OpCodes.Ldarg_S) return -1;
            return code.operand is ParameterInfo parameter ? parameter.Position + (isStatic ? 0 : 1) : Convert.ToInt32(code.operand);
        }

        private static bool Local(CodeInstruction code, bool store, out int index)
        {
            index = code.opcode == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0) ? 0
                : code.opcode == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1) ? 1
                : code.opcode == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2) ? 2
                : code.opcode == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3) ? 3 : -1;
            if (code.opcode == (store ? OpCodes.Stloc : OpCodes.Ldloc)
                || code.opcode == (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S))
                index = code.operand is LocalVariableInfo local ? local.LocalIndex : Convert.ToInt32(code.operand);
            return index >= 0;
        }
    }
}
