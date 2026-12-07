using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Preparation only. Prove a receiver before closing its virtual slot; never execute a lookup.
    internal static class RimKataWeaponEffectCallbacks
    {
        private const int Limit = 2048;
        private static Assembly[] assemblies = Array.Empty<Assembly>();
        private static readonly Dictionary<Assembly, Type[]> Types = new Dictionary<Assembly, Type[]>();
        private static readonly Dictionary<Assembly, string[]> References = new Dictionary<Assembly, string[]>();
        private static readonly Dictionary<Assembly, CandidateSet> Closures = new Dictionary<Assembly, CandidateSet>();
        private static readonly Dictionary<MethodInfo, Dispatch> Dispatches = new Dictionary<MethodInfo, Dispatch>();
        private sealed class CandidateSet { internal Assembly[] assemblies; internal string fingerprint; }
        private sealed class Dispatch { internal string fingerprint, receiverFingerprint; internal MethodInfo[] methods; }

        internal static void ClearPreparationScratch()
        { assemblies = Array.Empty<Assembly>(); Types.Clear(); References.Clear(); Closures.Clear(); Dispatches.Clear(); }

        private static void Capture()
        {
            Assembly[] current = AppDomain.CurrentDomain.GetAssemblies().Where(assembly => !assembly.IsDynamic)
                .OrderBy(assembly => assembly.FullName, StringComparer.Ordinal)
                .ThenBy(assembly => assembly.ManifestModule.ModuleVersionId).ToArray();
            // Static assembly metadata is immutable, but resolving types can load
            // another reverse reference. Share closures only within this snapshot.
            if (!assemblies.SequenceEqual(current)) Closures.Clear();
            assemblies = current;
        }

        private static CandidateSet Closure(MethodInfo slot)
        {
            Assembly declaring = slot.DeclaringType.Assembly;
            if (Closures.TryGetValue(declaring, out CandidateSet prepared)) return prepared;
            var included = new HashSet<Assembly> { declaring };
            var names = new HashSet<string>(StringComparer.Ordinal) { declaring.GetName().Name };
            bool changed;
            do
            {
                changed = false;
                foreach (Assembly assembly in assemblies)
                {
                    if (included.Contains(assembly)) continue;
                    if (!References.TryGetValue(assembly, out string[] references))
                        References[assembly] = references = assembly.GetReferencedAssemblies().Select(reference => reference.Name).ToArray();
                    if (references.Any(names.Contains))
                    { included.Add(assembly); names.Add(assembly.GetName().Name); changed = true; }
                }
            } while (changed);
            Assembly[] candidates = assemblies.Where(included.Contains).ToArray();
            return Closures[declaring] = new CandidateSet { assemblies = candidates, fingerprint = Identity(candidates) };
        }

        private static string Identity(IEnumerable<Assembly> source)
            => string.Join("\n", source.Select(assembly => assembly.FullName + ":" + assembly.ManifestModule.ModuleVersionId.ToString("D")));

        internal static string Fingerprint(IEnumerable<MethodInfo> slots)
        {
            MethodInfo[] callbacks = slots.ToArray();
            if (callbacks.Length == 0) return string.Empty;
            // Resolving candidate types can load referenced assemblies. A cache
            // restore must reach the same metadata closure as a fresh analysis
            // before comparing identities; this does not inspect method bodies.
            bool stable = false;
            for (int attempt = 0; attempt < 3 && !stable; attempt++)
            {
                foreach (MethodInfo callback in callbacks)
                    if (!TryImplementations(callback, callback.DeclaringType.IsInterface, out _))
                        throw new InvalidOperationException("The effect callback type catalog is incomplete.");
                stable = SnapshotsMatch(callbacks);
            }
            if (!stable) throw new InvalidOperationException("The effect callback type catalog changed during validation.");
            return string.Join("\n", callbacks.Select(slot => slot.DeclaringType.AssemblyQualifiedName + ":"
                + slot.MetadataToken + "\n" + Dispatches[slot].receiverFingerprint)
                .OrderBy(value => value, StringComparer.Ordinal));
        }

        internal static bool SnapshotsMatch(IEnumerable<MethodInfo> slots)
        {
            Capture();
            return slots.All(slot => !HasDynamicSubtype(slot.DeclaringType) && Dispatches.TryGetValue(slot, out Dispatch prepared)
                && prepared.fingerprint == Closure(slot).fingerprint);
        }

        private static bool HasDynamicSubtype(Type baseType)
        {
            try
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if (assembly.IsDynamic)
                    {
                        Type[] dynamicTypes;
                        try { dynamicTypes = assembly.GetTypes(); }
                        catch (ReflectionTypeLoadException exception) { dynamicTypes = exception.Types; }
                        if (dynamicTypes.Any(type => type != null && baseType.IsAssignableFrom(type))) return true;
                    }
                return false;
            }
            catch { return true; }
        }

        internal static bool TryImplementations(MethodInfo slot, out MethodInfo[] result)
            => TryImplementations(slot, false, out result);

        internal static bool TryInterfaceImplementations(MethodInfo slot, out MethodInfo[] result)
        {
            result = null;
            return slot?.DeclaringType?.IsInterface == true && TryImplementations(slot, true, out result);
        }

        // Capture the catalog that produced the returned bodies, not a later rescan.
        internal static string PreparedInterfaceFingerprint(MethodInfo slot)
            => Dispatches.TryGetValue(slot, out Dispatch prepared)
                ? slot.DeclaringType.AssemblyQualifiedName + ":" + slot.MetadataToken + "\n" + prepared.receiverFingerprint
                : null;

        private static bool TryImplementations(MethodInfo slot, bool allowInterface, out MethodInfo[] result)
        {
            result = null;
            if (slot == null || slot.DeclaringType == null || slot.ContainsGenericParameters
                || slot.IsStatic || (slot.DeclaringType.IsInterface && !allowInterface)
                || slot.DeclaringType.Assembly.IsDynamic) return false;
            // GetTypes returns open definitions, not every constructed receiver.
            // A closed generic base can hide an executable generic override from
            // IsAssignableFrom. Keep its effects original until that set is proved.
            if (slot.DeclaringType.IsGenericType) return false;
            try
            {
                // A partial type load cannot establish a closed candidate set.
                if (HasDynamicSubtype(slot.DeclaringType)) return false;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    Capture();
                    CandidateSet candidates = Closure(slot);
                    string identity = candidates.fingerprint;
                    if (Dispatches.TryGetValue(slot, out Dispatch prepared) && prepared.fingerprint == identity)
                    { result = prepared.methods; return true; }
                    var methods = new HashSet<MethodInfo>();
                    var receiverTypes = new SortedSet<string>(StringComparer.Ordinal);
                    MethodInfo root = slot.GetBaseDefinition();
                    foreach (Assembly assembly in candidates.assemblies)
                    {
                        if (!Types.TryGetValue(assembly, out Type[] types))
                            Types[assembly] = types = assembly.GetTypes();
                        foreach (Type type in types)
                        {
                            if (!slot.DeclaringType.IsAssignableFrom(type)) continue;
                            receiverTypes.Add(type.AssemblyQualifiedName + ":" + type.Module.ModuleVersionId.ToString("D"));
                            if (type.IsAbstract) continue;
                            if (type.ContainsGenericParameters) return false;
                            MethodInfo implementation;
                            if (slot.DeclaringType.IsInterface)
                            {
                                InterfaceMapping mapping = type.GetInterfaceMap(slot.DeclaringType);
                                int index = Array.IndexOf(mapping.InterfaceMethods, slot);
                                implementation = index < 0 ? null : mapping.TargetMethods[index];
                                // Default/generic interface dispatch needs a separate proof.
                                if (implementation?.DeclaringType?.IsInterface == true) return false;
                            }
                            else implementation = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                .FirstOrDefault(method => method.GetBaseDefinition() == root);
                            if (implementation == null || implementation.IsAbstract || implementation.GetMethodBody() == null) return false;
                            // Inherited lookups carry the derived ReflectedType even when
                            // they refer to one base implementation. Use the declaring
                            // member so deduplication and disk identity restore agree.
                            implementation = implementation.DeclaringType.GetMethods(BindingFlags.Instance | BindingFlags.Public
                                | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                                .FirstOrDefault(method => method.MetadataToken == implementation.MetadataToken);
                            if (implementation == null || implementation.ContainsGenericParameters) return false;
                            methods.Add(implementation);
                            if (methods.Count > RimKataWeaponExecutionDiscovery.MaximumMethods) return false;
                        }
                    }
                    Capture();
                    if (identity != Closure(slot).fingerprint) continue;
                    if (methods.Count == 0) return false;
                    result = methods.ToArray();
                    // Unrelated helper assemblies can receive new MVIDs every process.
                    // They invalidate temporary discovery, but cannot change this slot's
                    // persistent identity unless they actually declare a receiver type.
                    string receivers = string.Join("\n", receiverTypes) + "\n" + string.Join("\n",
                        result.Select(method => method.DeclaringType.AssemblyQualifiedName + ":"
                            + method.Module.ModuleVersionId.ToString("D") + ":" + method.MetadataToken)
                            .OrderBy(value => value, StringComparer.Ordinal));
                    Dispatches[slot] = new Dispatch { fingerprint = identity, receiverFingerprint = receivers, methods = result };
                    return true;
                }
                return false;
            }
            catch { return false; }
        }

        internal static bool FromVerbLookup(MethodBase caller, List<CodeInstruction> codes, MethodInfo callback,
            int verbArgument, out MethodBase[] dependencies)
        {
            dependencies = null;
            if (verbArgument < 0 || !caller.IsStatic || !SupportedCallback(callback)
                || caller is not MethodInfo entry || (entry.ReturnType != typeof(void) && entry.ReturnType != typeof(bool))
                || Patched(entry)) return false;
            try
            {
                var proof = new Proof(callback);
                var args = new Value[caller.GetParameters().Length];
                args[verbArgument] = new Value(Kind.Verb);
                if (!proof.Read(caller, codes, args, 0, true, out _) || !proof.Found) return false;
                dependencies = proof.Methods.ToArray();
                return true;
            }
            catch { return false; }
        }

        // A transpiler may insert a callback into the native Verb body. Prove just
        // this receiver-producing slice; the surrounding original control flow,
        // including a false callback result, remains intact and is not waived.
        internal static bool FromVerbCallSite(MethodBase caller, List<CodeInstruction> codes, int callIndex,
            MethodInfo callback, out MethodBase[] dependencies, out int lookupIndex)
        {
            dependencies = null;
            lookupIndex = -1;
            if (caller.IsStatic || !typeof(Verb).IsAssignableFrom(caller.DeclaringType)
                || !SupportedCallback(callback) || callIndex < 1 || callIndex >= codes.Count
                || codes[callIndex].opcode != OpCodes.Callvirt || !Equals(codes[callIndex].operand, callback)) return false;
            try
            {
                int producer = callIndex - 1;
                foreach (ParameterInfo ignored in callback.GetParameters())
                {
                    while (producer >= 0 && codes[producer].opcode == OpCodes.Ldind_Ref) producer--;
                    if (producer < 0 || !ArgumentLoad(codes[producer])) return false;
                    producer--;
                }
                if (codes[producer].opcode == OpCodes.Brfalse || codes[producer].opcode == OpCodes.Brfalse_S)
                {
                    if (producer < 1 || codes[producer - 1].opcode != OpCodes.Dup
                        || codes[producer].operand is not Label target
                        || !codes.Skip(callIndex + 1).Any(code => code.labels.Contains(target))) return false;
                    producer -= 2;
                }
                if (producer < 0 || codes[producer].opcode != OpCodes.Call
                    || codes[producer].operand is not MethodInfo helper || !helper.IsStatic
                    || helper.ReturnType != callback.DeclaringType || Patched(helper)) return false;
                int count = helper.GetParameters().Length, first = producer - count;
                if (count == 0 || first < 0) return false;
                var arguments = new Value[count];
                bool hasVerb = false;
                for (int i = first; i <= callIndex; i++)
                    if (codes[i].blocks.Count != 0 || (i != first && codes[i].labels.Count != 0)) return false;
                for (int i = 0; i < count; i++)
                {
                    CodeInstruction code = codes[first + i];
                    if (Argument(code, true) == 0) { arguments[i] = new Value(Kind.Verb); hasVerb = true; }
                    else if (Constant(code, out int number)) arguments[i] = new Value(Kind.Number, number);
                    else return false;
                }
                if (!hasVerb) return false;
                var proof = new Proof(callback);
                if (!proof.Read(helper, PatchProcessor.GetCurrentInstructions(helper), arguments, 0, false, out Value result)
                    || result.kind != Kind.Wrapper) return false;
                proof.Methods.Add(helper);
                dependencies = proof.Methods.ToArray();
                lookupIndex = producer;
                return true;
            }
            catch { return false; }
        }

        private static bool SupportedCallback(MethodInfo callback)
            => !callback.ContainsGenericParameters && !callback.ReturnType.IsByRef && !callback.ReturnType.IsPointer;

        // Argument values remain native. Only loads with an unambiguous one-value
        // stack effect can be crossed while locating their receiver; method calls,
        // field chains and control-flow joins must be analyzed by the normal graph.
        private static bool ArgumentLoad(CodeInstruction code)
            => Argument(code) >= 0 || Local(code, false) >= 0 || Constant(code, out _)
                || code.opcode == OpCodes.Ldnull || code.opcode == OpCodes.Ldloca || code.opcode == OpCodes.Ldloca_S
                || code.opcode == OpCodes.Ldarga || code.opcode == OpCodes.Ldarga_S;

        // A later callback must come from this proven callback object's own collection.
        // This is receiver provenance, not a declaration that its elements own weapon effects.
        internal static bool FromInstanceList(MethodBase caller, List<CodeInstruction> codes, int callIndex, MethodInfo callback,
            HashSet<MethodBase> dependencies = null)
        {
            if (caller.IsStatic || !SupportedCallback(callback)
                || callIndex < 0 || callIndex >= codes.Count || codes[callIndex].labels.Count != 0
                || codes[callIndex].blocks.Count != 0) return false;
            int i = callIndex - 1;
            CodeInstruction Previous()
            {
                while (i >= 0 && codes[i].opcode == OpCodes.Nop)
                {
                    if (codes[i].labels.Count != 0 || codes[i].blocks.Count != 0) return null;
                    i--;
                }
                return i >= 0 ? codes[i--] : null;
            }
            foreach (ParameterInfo ignored in callback.GetParameters())
            {
                CodeInstruction argument = Previous();
                while (argument != null && argument.opcode == OpCodes.Ldind_Ref)
                {
                    if (argument.labels.Count != 0 || argument.blocks.Count != 0) return false;
                    argument = Previous();
                }
                if (argument == null || !ArgumentLoad(argument) || argument.labels.Count != 0 || argument.blocks.Count != 0) return false;
            }
            CodeInstruction item = Previous(), index = Previous(), field = Previous(), owner = Previous();
            if (item?.operand is not MethodInfo getter || item.opcode != OpCodes.Callvirt
                || getter.Name != "get_Item" || getter.DeclaringType?.IsGenericType != true
                || getter.DeclaringType.GetGenericTypeDefinition() != typeof(List<>)
                || getter.GetParameters().Length != 1 || getter.GetParameters()[0].ParameterType != typeof(int)
                || Patched(getter)
                || !callback.DeclaringType.IsAssignableFrom(getter.ReturnType)
                || field?.opcode != OpCodes.Ldfld || field.operand is not FieldInfo member
                || member.IsStatic || member.FieldType != getter.DeclaringType
                || !member.DeclaringType.IsAssignableFrom(caller.DeclaringType)
                || owner?.opcode != OpCodes.Ldarg_0 || item.labels.Count != 0 || item.blocks.Count != 0
                || field.labels.Count != 0 || field.blocks.Count != 0
                || index == null || index.labels.Count != 0 || index.blocks.Count != 0) return false;
            if (Local(index, false) < 0 && !Constant(index, out _)) return false;
            dependencies?.Add(getter);
            return true;
        }

        private enum Kind { Unknown, Null, Number, Verb, Table, Box, Address, Wrapper, LocalAddress }
        private readonly struct Value
        {
            internal readonly Kind kind;
            internal readonly int number;
            internal Value(Kind kind, int number = 0) { this.kind = kind; this.number = number; }
        }
        private sealed class State
        {
            internal int position;
            internal List<Value> stack = new List<Value>();
            internal Dictionary<int, Value> locals = new Dictionary<int, Value>();
            internal HashSet<int> keyed = new HashSet<int>();
            internal State Copy(int target) => new State { position = target, stack = new List<Value>(stack),
                locals = new Dictionary<int, Value>(locals), keyed = new HashSet<int>(keyed) };
            internal Value Pop() { if (stack.Count == 0) throw new InvalidOperationException(); int last = stack.Count - 1; Value value = stack[last]; stack.RemoveAt(last); return value; }
        }

        private sealed class Proof
        {
            private readonly MethodInfo callback;
            private readonly Type wrapper;
            private int steps, boxes;
            internal bool Found;
            internal readonly HashSet<MethodBase> Methods = new HashSet<MethodBase>();
            internal Proof(MethodInfo callback) { this.callback = callback; wrapper = callback.DeclaringType; }

            internal bool Read(MethodBase method, List<CodeInstruction> codes, Value[] args, int depth, bool entry, out Value result)
            {
                result = default;
                if (depth > 8 || codes.Count == 0 || codes.Count > Limit || codes.Any(code => code.blocks.Count != 0)) return false;
                var labels = new Dictionary<Label, int>();
                for (int i = 0; i < codes.Count; i++) foreach (Label label in codes[i].labels) labels[label] = i;
                var pending = new Queue<State>(); pending.Enqueue(new State());
                bool returned = false;
                while (pending.Count != 0)
                {
                    State state = pending.Dequeue();
                    bool completed = false;
                    while (state.position < codes.Count)
                    {
                        if (++steps > Limit) return false;
                        int position = state.position++;
                        CodeInstruction code = codes[position]; OpCode op = code.opcode;
                        if (op == OpCodes.Nop) continue;
                        int local = Local(code, true);
                        if (local >= 0) { state.locals[local] = state.Pop(); continue; }
                        local = Local(code, false);
                        if (local >= 0) { state.stack.Add(state.locals.TryGetValue(local, out Value value) ? value : default); continue; }
                        if (op == OpCodes.Ldloca || op == OpCodes.Ldloca_S) { state.stack.Add(new Value(Kind.LocalAddress, LocalIndex(code.operand))); continue; }
                        int argument = Argument(code);
                        if (argument >= 0) { if (argument >= args.Length) return false; state.stack.Add(args[argument]); continue; }
                        if (Constant(code, out int number)) { state.stack.Add(new Value(Kind.Number, number)); continue; }
                        if (op == OpCodes.Ldnull) { state.stack.Add(new Value(Kind.Null)); continue; }
                        if (op == OpCodes.Dup) { Value value = state.Pop(); state.stack.Add(value); state.stack.Add(value); continue; }
                        if (op == OpCodes.Pop) { state.Pop(); continue; }
                        if (op == OpCodes.Ldsfld && code.operand is FieldInfo table && Table(table.FieldType))
                        { state.stack.Add(new Value(Kind.Table)); continue; }
                        // Some runtimes store the keyed value directly on the Verb. The
                        // receiver must still be the supplied Verb, never a shared field
                        // or another object's callback. The helper body is fingerprinted.
                        if ((op == OpCodes.Ldfld || op == OpCodes.Ldflda) && code.operand is FieldInfo owned
                            && !owned.IsStatic && typeof(Verb).IsAssignableFrom(owned.DeclaringType)
                            && owned.FieldType == wrapper)
                        {
                            if (state.Pop().kind != Kind.Verb) return false;
                            state.stack.Add(new Value(op == OpCodes.Ldflda ? Kind.Address : Kind.Wrapper));
                            continue;
                        }
                        if (op == OpCodes.Ldflda && code.operand is FieldInfo field && Box(field.DeclaringType)
                            && field.Name == nameof(StrongBox<object>.Value) && field.FieldType == wrapper)
                        { Value box = state.Pop(); if (box.kind != Kind.Box || !state.keyed.Contains(box.number)) return false; state.stack.Add(new Value(Kind.Address)); continue; }
                        if (op == OpCodes.Ldind_Ref)
                        { if (state.Pop().kind != Kind.Address) return false; state.stack.Add(new Value(Kind.Wrapper)); continue; }
                        if (op == OpCodes.Ceq || op == OpCodes.Cgt_Un)
                        {
                            Value right = state.Pop(), left = state.Pop();
                            int? comparison = Compare(left, right, op == OpCodes.Ceq);
                            state.stack.Add(comparison.HasValue ? new Value(Kind.Number, comparison.Value) : default); continue;
                        }
                        if (op == OpCodes.Br || op == OpCodes.Br_S || op == OpCodes.Brtrue || op == OpCodes.Brtrue_S
                            || op == OpCodes.Brfalse || op == OpCodes.Brfalse_S)
                        {
                            if (code.operand is not Label label || !labels.TryGetValue(label, out int target) || target <= position) return false;
                            bool unconditional = op == OpCodes.Br || op == OpCodes.Br_S;
                            int? truth = unconditional ? 1 : Truth(state.Pop());
                            bool inverse = op == OpCodes.Brfalse || op == OpCodes.Brfalse_S;
                            if (!truth.HasValue) pending.Enqueue(state.Copy(target));
                            else if ((truth.Value != 0) != inverse) state.position = target;
                            continue;
                        }
                        if ((op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj) && code.operand is MethodBase called)
                        {
                            var values = new Value[called.GetParameters().Length];
                            for (int i = values.Length - 1; i >= 0; i--) values[i] = state.Pop();
                            Value receiver = called.IsStatic || op == OpCodes.Newobj ? default : state.Pop();
                            if (entry && called == callback && op == OpCodes.Callvirt && receiver.kind == Kind.Wrapper)
                            {
                                for (int i = 0; i < values.Length; i++)
                                    if (callback.GetParameters()[i].ParameterType.IsByRef)
                                    {
                                        if (values[i].kind == Kind.Address) return false;
                                        if (values[i].kind == Kind.LocalAddress) state.locals[values[i].number] = default;
                                    }
                                Found = true;
                                if (callback.ReturnType != typeof(void)) state.stack.Add(default);
                                continue;
                            }
                            if (op == OpCodes.Newobj && Box(called.DeclaringType) && values.Length == 0)
                            { if (Patched(called)) return false; Methods.Add(called); state.stack.Add(new Value(Kind.Box, ++boxes)); continue; }
                            if (receiver.kind == Kind.Table && Table(called.DeclaringType))
                            {
                                if (Patched(called)) return false;
                                if (called.Name == "TryGetValue" && values.Length == 2 && values[0].kind == Kind.Verb
                                    && values[1].kind == Kind.LocalAddress)
                                { Methods.Add(called); int id = ++boxes; state.keyed.Add(id); state.locals[values[1].number] = new Value(Kind.Box, id); state.stack.Add(default); continue; }
                                if (called.Name == "Add" && values.Length == 2 && values[0].kind == Kind.Verb && values[1].kind == Kind.Box)
                                { Methods.Add(called); state.keyed.Add(values[1].number); continue; }
                                return false;
                            }
                            if (op == OpCodes.Call && called is MethodInfo helper && helper.IsStatic
                                && (helper.ReturnType == wrapper || helper.ReturnType == wrapper.MakeByRefType())
                                && values.Any(value => value.kind == Kind.Verb) && !Patched(helper))
                            {
                                if (!Read(helper, PatchProcessor.GetCurrentInstructions(helper), values, depth + 1, false, out Value value)) return false;
                                Methods.Add(helper); state.stack.Add(value); continue;
                            }
                            return false;
                        }
                        if (op == OpCodes.Ret)
                        {
                            if (entry)
                            {
                                if (((MethodInfo)method).ReturnType == typeof(bool)) state.Pop();
                                if (state.stack.Count != 0) return false;
                            }
                            else
                            {
                                Value value = state.Pop();
                                if (state.stack.Count != 0 || (value.kind != Kind.Null && value.kind != Kind.Wrapper && value.kind != Kind.Address)) return false;
                                if (value.kind != Kind.Null)
                                { if (returned && result.kind != Kind.Null && result.kind != value.kind) return false; result = value; }
                                else if (!returned) result = value;
                            }
                            returned = true; completed = true; break;
                        }
                        return false;
                    }
                    if (!completed) return false;
                }
                return returned;
            }

            private bool Box(Type type) => type?.IsGenericType == true
                && type.GetGenericTypeDefinition() == typeof(StrongBox<>) && type.GetGenericArguments()[0] == wrapper;
            private bool Table(Type type) => type?.IsGenericType == true
                && type.GetGenericTypeDefinition() == typeof(ConditionalWeakTable<,>)
                && type.GetGenericArguments()[0] == typeof(Verb) && Box(type.GetGenericArguments()[1]);
            private static int? Truth(Value value) => value.kind == Kind.Number ? value.number != 0 ? 1 : 0
                : value.kind == Kind.Null ? 0 : value.kind == Kind.Verb ? 1 : (int?)null;
            private static int? Compare(Value left, Value right, bool equal)
            {
                if (left.kind == Kind.Number && right.kind == Kind.Number)
                    return (equal ? left.number == right.number : (uint)left.number > (uint)right.number) ? 1 : 0;
                if (right.kind != Kind.Null) return null;
                int? truth = Truth(left);
                return truth.HasValue ? equal ? 1 - truth.Value : truth.Value : (int?)null;
            }
        }

        private static bool Patched(MethodBase method)
        {
            Patches patches = Harmony.GetPatchInfo(method);
            if (patches == null) return false;
            if (patches.Prefixes.Count != 0 || patches.Postfixes.Count != 0 || patches.Finalizers.Count != 0
                || patches.Transpilers.Any(patch => patch.PatchMethod?.DeclaringType != typeof(RimKataWeaponEffects)
                    || patch.PatchMethod.Name != "RewriteAccess")) return true;
            foreach (string kind in new[] { "InnerPrefixes", "InnerPostfixes", "InnerFinalizers" })
                if (RimKataWeaponExecutionPlans.ExtraPatches(patches, kind).Any()) return true;
            return false;
        }
        private static int Argument(CodeInstruction code, bool instance = false)
        {
            if (code.opcode == OpCodes.Ldarg_0) return 0; if (code.opcode == OpCodes.Ldarg_1) return 1;
            if (code.opcode == OpCodes.Ldarg_2) return 2; if (code.opcode == OpCodes.Ldarg_3) return 3;
            return code.opcode == OpCodes.Ldarg || code.opcode == OpCodes.Ldarg_S
                ? code.operand is ParameterInfo parameter ? parameter.Position + (instance ? 1 : 0) : Convert.ToInt32(code.operand) : -1;
        }
        private static int Local(CodeInstruction code, bool store)
        {
            OpCode op = code.opcode;
            if (op == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0)) return 0;
            if (op == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1)) return 1;
            if (op == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2)) return 2;
            if (op == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3)) return 3;
            return op == (store ? OpCodes.Stloc : OpCodes.Ldloc) || op == (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S)
                ? LocalIndex(code.operand) : -1;
        }
        private static int LocalIndex(object value) => value is LocalBuilder builder ? builder.LocalIndex
            : value is LocalVariableInfo info ? info.LocalIndex : Convert.ToInt32(value);
        private static bool Constant(CodeInstruction code, out int value)
        {
            OpCode op = code.opcode;
            if (op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S) { value = Convert.ToInt32(code.operand); return true; }
            if (op.Value >= OpCodes.Ldc_I4_M1.Value && op.Value <= OpCodes.Ldc_I4_8.Value)
            { value = op.Value - OpCodes.Ldc_I4_0.Value; return true; }
            value = 0; return false;
        }
    }
}
