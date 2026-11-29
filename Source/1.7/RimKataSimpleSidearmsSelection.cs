using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    // Reuse SS decisions with a separate memory and candidate set. Only calls inside
    // SS selection/display methods are redirected; the pawn's actual primary stays intact.
    internal static class RimKataSimpleSidearmsSelection
    {
        private sealed class SelectionScope
        {
            internal SelectionScope previous;
            internal Pawn pawn;
            internal bool entered;
        }

        private sealed class SelectionFailure
        {
            internal ThingWithComps primary, secondary;
        }

        private sealed class NativeWarmupScope
        {
            internal IDisposable secondary;
        }

        [ThreadStatic] private static SelectionScope current;
        private static readonly ConditionalWeakTable<Pawn, SelectionFailure> Failures =
            new ConditionalWeakTable<Pawn, SelectionFailure>();
        private static bool installed;
        private static MethodInfo carriedList, carriedEnumerable, primaryGetter, orderedJob;
        private static MethodInfo specificType;
        private static Func<Pawn, bool, bool, List<ThingWithComps>> nativeCarried;
        private static Func<Thing, bool> nativeToolOnly;
        private static Func<Thing, object, bool> nativeMatches;
        private static Action<Pawn, Pawn> nativeCqc, nativeMelee;
        private static Action<Pawn, object, object, Pawn> nativePreference;
        private static Func<Pawn, LocalTargetInfo, bool, bool, bool, bool, bool> nativeRanged;
        private static Func<bool> rangedEnabled, skipDangerous, skipEmp;
        private static Func<Pawn, bool> nativeValid, nativeHunting, nativeCombatDrop;
        private static readonly AccessTools.FieldRef<Pawn_JobTracker, Pawn> JobPawn =
            AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");

        internal static bool Apply(Type memory, Type assignment)
        {
            if (installed) return true;
            if (memory == null || assignment == null) return false;
            var harmony = new Harmony("krwf.rimkata.simplesidearms.selection");
            try
            {
                Assembly assembly = assignment.Assembly;
                Type extensions = assembly.GetType("PeteTimesSix.SimpleSidearms.Extensions", true);
                Type filters = assembly.GetType("PeteTimesSix.SimpleSidearms.Utilities.GettersFilters", true);
                Type gizmo = assembly.GetType("SimpleSidearms.rimworld.Gizmo_SidearmsList", true);
                Type stance = assembly.GetType("PeteTimesSix.SimpleSidearms.Intercepts.Stance_Warmup_StanceTick_Postfix", true);
                MethodInfo cqc = Require(assignment, "doCQC", typeof(Pawn), typeof(Pawn));
                MethodInfo melee = Require(assignment, "chooseOptimalMeleeForAttack", typeof(Pawn), typeof(Pawn));
                MethodInfo preference = AccessTools.DeclaredMethod(assignment, "equipBestWeaponFromInventoryByPreference");
                MethodInfo ranged = Require(assignment, "trySwapToMoreAccurateRangedWeapon", typeof(Pawn),
                    typeof(LocalTargetInfo), typeof(bool), typeof(bool), typeof(bool), typeof(bool));
                MethodInfo nativeWarmup = Require(stance, "StanceTick", typeof(Stance_Warmup));
                specificType = AccessTools.DeclaredMethod(assignment, "equipSpecificWeaponTypeFromInventory");
                MethodInfo equip = Require(assignment, "equipSpecificWeapon", typeof(Pawn), typeof(ThingWithComps),
                    typeof(bool), typeof(bool));
                MethodInfo getMemory = Require(memory, "GetMemoryCompForPawn", typeof(Pawn), typeof(bool));
                MethodInfo missingCount = AccessTools.DeclaredMethod(extensions, "missingCountWeaponsOfType");
                carriedList = Require(extensions, "GetCarriedWeapons", typeof(Pawn), typeof(bool), typeof(bool));
                carriedEnumerable = Require(extensions, "getCarriedWeapons", typeof(Pawn), typeof(bool), typeof(bool));
                primaryGetter = AccessTools.PropertyGetter(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Primary));
                orderedJob = Require(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob),
                    typeof(Job), typeof(JobTag?), typeof(bool));
                if (cqc.ReturnType != typeof(void) || melee.ReturnType != typeof(void)
                    || ranged.ReturnType != typeof(bool) || equip.ReturnType != typeof(bool)
                    || getMemory.ReturnType != memory || specificType == null || missingCount == null)
                    throw new InvalidOperationException("Simple Sidearms selection signatures are not supported.");

                nativeCqc = (Action<Pawn, Pawn>)Delegate.CreateDelegate(typeof(Action<Pawn, Pawn>), cqc);
                nativeMelee = (Action<Pawn, Pawn>)Delegate.CreateDelegate(typeof(Action<Pawn, Pawn>), melee);
                nativeRanged = (Func<Pawn, LocalTargetInfo, bool, bool, bool, bool, bool>)Delegate.CreateDelegate(
                    typeof(Func<Pawn, LocalTargetInfo, bool, bool, bool, bool, bool>), ranged);
                nativeCarried = (Func<Pawn, bool, bool, List<ThingWithComps>>)Delegate.CreateDelegate(
                    typeof(Func<Pawn, bool, bool, List<ThingWithComps>>), carriedList);
                nativePreference = CompilePreference(preference);
                PrepareWeaponTests(extensions);
                PrepareAimChecks(assembly, extensions);

                // Read original IL only once while installing. Never reflect or scan methods during combat.
                foreach (Type type in new[] { assignment, memory, gizmo, filters })
                    foreach (MethodInfo method in DeclaredMethodsWithClosures(type))
                    {
                        if (method.GetMethodBody() == null) continue;
                        List<CodeInstruction> codes = PatchProcessor.GetOriginalInstructions(method);
                        if (codes.Any(code => code.Calls(primaryGetter) || code.Calls(orderedJob))
                            || (UsesCandidateList(method) && codes.Any(code => code.Calls(carriedList)
                                || code.Calls(carriedEnumerable))) || method == specificType)
                            RimKataStartupPatches.Patch(harmony, method,
                                transpiler: Hook(nameof(SelectionTranspiler)));
                    }

                RimKataStartupPatches.Patch(harmony, getMemory, prefix: Hook(nameof(MemoryPrefix)));
                RimKataStartupPatches.Patch(harmony, equip, prefix: Hook(nameof(EquipPrefix), Priority.First));
                RimKataStartupPatches.Patch(harmony, missingCount, prefix: Hook(nameof(MissingCountPrefix)));
                InstallReplay(harmony, cqc, nameof(AfterCqc));
                InstallReplay(harmony, melee, nameof(AfterMelee));
                InstallReplay(harmony, preference, nameof(AfterPreference));
                // A ranged decision belongs to its own verb/target. Do not replay a
                // main-hand target against the offhand's independent target.
                RimKataStartupPatches.Patch(harmony, nativeWarmup, Hook(nameof(BeforeNativeWarmup)),
                    transpiler: Hook(nameof(SelectionTranspiler)), finalizer: Hook(nameof(FinishNativeWarmup)));
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                installed = false;
                harmony.UnpatchAll(harmony.Id);
                Log.Warning("[RimKata] Simple Sidearms secondary selection integration was not applied. " + exception);
                return false;
            }
        }

        private static MethodInfo Require(Type type, string name, params Type[] parameters)
            => AccessTools.DeclaredMethod(type, name, parameters)
                ?? throw new MissingMethodException(type.FullName, name);

        private static HarmonyMethod Hook(string name, int priority = Priority.Normal)
            => new HarmonyMethod(typeof(RimKataSimpleSidearmsSelection), name) { priority = priority };

        private static IEnumerable<MethodInfo> DeclaredMethodsWithClosures(Type type)
        {
            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(type)) yield return method;
            foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                foreach (MethodInfo method in DeclaredMethodsWithClosures(nested)) yield return method;
        }

        private static bool UsesCandidateList(MethodBase method)
            => method.Name.StartsWith("findBest", StringComparison.Ordinal)
                || method.Name == "equipBestWeaponFromInventoryByStatModifiers"
                || method.Name == "GenerateRememberedWeaponsFromEquipped";

        private static IEnumerable<CodeInstruction> SelectionTranspiler(IEnumerable<CodeInstruction> source,
            MethodBase __originalMethod)
        {
            bool candidates = UsesCandidateList(__originalMethod);
            bool typedInventory = __originalMethod == specificType;
            int inventorySites = 0;
            foreach (CodeInstruction code in source)
            {
                if (code.Calls(primaryGetter))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = AccessTools.Method(typeof(RimKataSimpleSidearmsSecondary), "Primary");
                }
                else if (code.Calls(orderedJob))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = AccessTools.Method(typeof(RimKataSimpleSidearmsSelection), nameof(TryTakeOrderedJob));
                }
                else if (candidates && code.Calls(carriedList))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = AccessTools.Method(typeof(RimKataSimpleSidearmsSelection), nameof(CandidateList));
                }
                else if (candidates && code.Calls(carriedEnumerable))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = AccessTools.Method(typeof(RimKataSimpleSidearmsSelection), nameof(Candidates));
                }
                yield return code;
                if (typedInventory && code.operand is MethodInfo cast && cast.DeclaringType == typeof(Enumerable)
                    && cast.Name == nameof(Enumerable.Cast) && cast.IsGenericMethod
                    && cast.GetGenericArguments()[0] == typeof(ThingWithComps))
                {
                    // The native type/usable/market-value checks still choose the weapon.
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(RimKataSimpleSidearmsSelection), nameof(FilterInventory)));
                    inventorySites++;
                }
            }
            if (typedInventory && inventorySites != 1)
                throw new InvalidOperationException("Simple Sidearms typed inventory candidate boundary changed.");
        }

        private static IEnumerable<ThingWithComps> FilterInventory(IEnumerable<ThingWithComps> weapons, Pawn pawn)
            => RimKataSimpleSidearmsSecondary.FilterWeapons(pawn, weapons);

        private static List<ThingWithComps> CandidateList(Pawn pawn, bool includeEquipped, bool includeTools)
        {
            List<ThingWithComps> weapons = nativeCarried(pawn, includeEquipped, includeTools);
            if (!RimKataSimpleSidearmsSecondary.InContext(pawn)
                && !RimKataSimpleSidearmsSecondary.HasReservations(pawn)) return weapons;
            // SS's native list knows only the real primary. Add the scoped offhand before filtering.
            ThingWithComps secondary = RimKataSimpleSidearmsSecondary.InContext(pawn)
                ? RimKataSimpleSidearmsSecondary.Primary(pawn?.equipment) : null;
            if (includeEquipped && secondary != null && !weapons.Contains(secondary)
                && (includeTools || !nativeToolOnly(secondary))) weapons.Add(secondary);
            return new List<ThingWithComps>(RimKataSimpleSidearmsSecondary.FilterWeapons(pawn, weapons));
        }

        private static IEnumerable<ThingWithComps> Candidates(Pawn pawn, bool includeEquipped, bool includeTools)
            => CandidateList(pawn, includeEquipped, includeTools);

        private static bool MemoryPrefix(Pawn __0, bool __1, ref object __result)
        {
            if (!installed || !RimKataSimpleSidearmsSecondary.InContext(__0)) return true;
            __result = RimKataSimpleSidearmsSecondary.Memory(__0, __1);
            return false;
        }

        private static bool EquipPrefix(Pawn __0, ThingWithComps __1, bool __2, bool __3,
            ref bool __result)
        {
            if (!installed || !RimKataSimpleSidearmsSecondary.InContext(__0)) return true;
            __result = RimKataSimpleSidearmsSecondary.Equip(__0, __1, __2, __3);
            return false;
        }

        private static bool MissingCountPrefix(Pawn __0, object __1, int __2, int __3, ref int __result)
        {
            if (!installed || __0 == null || (!RimKataSimpleSidearmsSecondary.InContext(__0)
                && !RimKataSimpleSidearmsSecondary.HasReservations(__0))) return true;
            ThingWithComps equipped = RimKataSimpleSidearmsSecondary.Primary(__0.equipment);
            int count = 0;
            foreach (ThingWithComps weapon in CandidateList(__0, true, true))
            {
                if (!nativeMatches(weapon, __1)) continue;
                count += weapon == equipped ? 1 : weapon.stackCount;
                if (count - __3 >= __2) break;
            }
            __result = Math.Max(0, __2 - (count - __3));
            return false;
        }

        private static bool TryTakeOrderedJob(Pawn_JobTracker tracker, Job job, JobTag? tag, bool keepCarrying)
            => !RimKataSimpleSidearmsSecondary.InContext(tracker == null ? null : JobPawn(tracker))
                && tracker.TryTakeOrderedJob(job, tag, keepCarrying);

        private static bool BeforeNativeWarmup(Stance_Warmup __0, bool __runOriginal, out NativeWarmupScope __state)
        {
            __state = null;
            Pawn pawn = __0?.stanceTracker?.pawn;
            if (!installed || !__runOriginal || !RimKataSimpleSidearmsSecondary.Available(pawn)) return true;
            ThingWithComps weapon = __0.verb?.EquipmentSource;
            if (weapon == null || weapon == pawn.equipment.Primary) return true;
            if (!RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out ThingWithComps secondary)
                || secondary != weapon) return true;
            try
            {
                RimKataSimpleSidearmsSecondary.SyncEquipment(pawn);
                __state = new NativeWarmupScope { secondary = RimKataSimpleSidearmsSecondary.Enter(pawn) };
                return true;
            }
            catch (Exception exception) { ReportFailure(pawn, exception); return false; }
        }

        private static Exception FinishNativeWarmup(Exception __exception, NativeWarmupScope __state)
        {
            IDisposable secondary = __state?.secondary;
            if (secondary != null)
            {
                __state.secondary = null;
                secondary.Dispose();
            }
            return __exception;
        }

        // Called once when RK commits a new aim, before its independent warmup starts.
        // RK does not tick a vanilla Stance_Warmup, so SS's stance hook cannot cover this entry.
        internal static bool BeforeAim(Pawn pawn, ThingWithComps weapon, Verb verb, LocalTargetInfo target)
        {
            if (!installed || !RimKataSimpleSidearmsSecondary.Available(pawn) || weapon == null
                || !(verb is Verb_Shoot) || !target.IsValid || !rangedEnabled()
                || !nativeValid(pawn) || nativeHunting(pawn)) return false;
            bool secondary = pawn.equipment.Primary != weapon;
            if (secondary && (!RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out ThingWithComps held)
                || held != weapon)) return false;
            SelectionScope parent = current;
            current = new SelectionScope { previous = parent, pawn = pawn, entered = true };
            try
            {
                RimKataSimpleSidearmsSecondary.SyncEquipment(pawn);
                using (secondary ? RimKataSimpleSidearmsSecondary.Enter(pawn) : null)
                {
                    bool mechanoid = target.Pawn?.RaceProps?.IsMechanoid == true;
                    nativeRanged(pawn, target, nativeCombatDrop(pawn), true,
                        pawn.IsColonistPlayerControlled && skipDangerous(),
                        (pawn.IsColonistPlayerControlled && skipEmp()) || !mechanoid);
                    return RimKataSimpleSidearmsSecondary.Primary(pawn.equipment) != weapon;
                }
            }
            catch (Exception exception) { ReportFailure(pawn, exception); return SlotChanged(pawn, weapon, secondary); }
            finally { current = parent; }
        }

        internal static bool BeforeMelee(Pawn pawn, ThingWithComps weapon, Pawn target)
        {
            if (!installed || !RimKataSimpleSidearmsSecondary.Available(pawn) || weapon == null
                || target == null || !nativeValid(pawn)) return false;
            bool secondary = pawn.equipment.Primary != weapon;
            if (secondary && (!RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out ThingWithComps held)
                || held != weapon)) return false;
            SelectionScope parent = current;
            current = new SelectionScope { previous = parent, pawn = pawn, entered = true };
            try
            {
                RimKataSimpleSidearmsSecondary.SyncEquipment(pawn);
                using (secondary ? RimKataSimpleSidearmsSecondary.Enter(pawn) : null)
                {
                    nativeMelee(pawn, target);
                    return RimKataSimpleSidearmsSecondary.Primary(pawn.equipment) != weapon;
                }
            }
            catch (Exception exception) { ReportFailure(pawn, exception); return SlotChanged(pawn, weapon, secondary); }
            finally { current = parent; }
        }

        private static bool SlotChanged(Pawn pawn, ThingWithComps weapon, bool secondary)
        {
            if (!secondary) return pawn?.equipment?.Primary != weapon;
            return !RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out ThingWithComps currentWeapon)
                || currentWeapon != weapon;
        }

        private static void InstallReplay(Harmony harmony, MethodInfo method, string after)
            => RimKataStartupPatches.Patch(harmony, method, Hook(nameof(BeforeSelection)), Hook(after),
                finalizer: Hook(nameof(FinishSelection)));

        private static void BeforeSelection(Pawn __0, bool __runOriginal, out SelectionScope __state)
        {
            __state = null;
            if (!installed || !__runOriginal || !RimKataSimpleSidearmsSecondary.Available(__0)
                || RimKataSimpleSidearmsSecondary.InContext(__0)) return;
            for (SelectionScope parent = current; parent != null; parent = parent.previous)
                if (parent.pawn == __0) return;
            try { RimKataSimpleSidearmsSecondary.SyncEquipment(__0); }
            catch (Exception exception) { ReportFailure(__0, exception); return; }
            if (!RimKataSimpleSidearmsSecondary.HasReservations(__0)) return;
            __state = new SelectionScope { previous = current, pawn = __0, entered = true };
            current = __state;
        }

        private static bool CanReplay(SelectionScope scope)
            => scope?.entered == true && RimKataSimpleSidearmsSecondary.Available(scope.pawn);

        private static void AfterCqc(Pawn __0, Pawn __1, SelectionScope __state)
        {
            if (!CanReplay(__state)) return;
            try { using (RimKataSimpleSidearmsSecondary.Enter(__0)) nativeCqc(__0, __1); }
            catch (Exception exception) { ReportFailure(__0, exception); }
        }

        private static void AfterMelee(Pawn __0, Pawn __1, SelectionScope __state)
        {
            if (!CanReplay(__state)) return;
            try { using (RimKataSimpleSidearmsSecondary.Enter(__0)) nativeMelee(__0, __1); }
            catch (Exception exception) { ReportFailure(__0, exception); }
        }

        private static void AfterPreference(Pawn __0, object __1, object __2, Pawn __3, SelectionScope __state)
        {
            if (!CanReplay(__state)) return;
            try { using (RimKataSimpleSidearmsSecondary.Enter(__0)) nativePreference(__0, __1, __2, __3); }
            catch (Exception exception) { ReportFailure(__0, exception); }
        }

        private static Exception FinishSelection(Exception __exception, SelectionScope __state)
        {
            if (__state?.entered == true)
            {
                __state.entered = false;
                current = __state.previous;
            }
            return __exception;
        }

        private static void ReportFailure(Pawn pawn, Exception exception)
        {
            ThingWithComps primary = pawn?.equipment?.Primary;
            RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out ThingWithComps secondary);
            if (Failures.TryGetValue(pawn, out SelectionFailure previous)
                && previous.primary == primary && previous.secondary == secondary) return;
            Failures.Remove(pawn);
            Failures.Add(pawn, new SelectionFailure { primary = primary, secondary = secondary });
            Log.Message("[RimKata] Simple Sidearms weapon selection stopped for " + pawn.ThingID + ". " + exception);
        }

        private static Action<Pawn, object, object, Pawn> CompilePreference(MethodInfo method)
        {
            ParameterInfo[] args = method?.GetParameters();
            if (args == null || args.Length != 4 || args[0].ParameterType != typeof(Pawn)
                || !args[1].ParameterType.IsEnum || Nullable.GetUnderlyingType(args[2].ParameterType)?.IsEnum != true
                || args[3].ParameterType != typeof(Pawn) || method.ReturnType != typeof(void))
                throw new InvalidOperationException("Simple Sidearms preference selector signature changed.");
            var pawn = Expression.Parameter(typeof(Pawn), "pawn");
            var drop = Expression.Parameter(typeof(object), "drop");
            var mode = Expression.Parameter(typeof(object), "mode");
            var target = Expression.Parameter(typeof(Pawn), "target");
            return Expression.Lambda<Action<Pawn, object, object, Pawn>>(Expression.Call(method, pawn,
                Expression.Convert(drop, args[1].ParameterType), Expression.Convert(mode, args[2].ParameterType),
                target), pawn, drop, mode, target).Compile();
        }

        private static void PrepareWeaponTests(Type extensions)
        {
            MethodInfo pair = Require(extensions, "toThingDefStuffDefPair", typeof(Thing));
            MethodInfo tool = Require(extensions, "isToolNotWeapon", pair.ReturnType);
            MethodInfo matches = Require(extensions, "matchesThingDefStuffDefPair", typeof(Thing), pair.ReturnType, typeof(bool));
            var weapon = Expression.Parameter(typeof(Thing), "weapon");
            var value = Expression.Parameter(typeof(object), "pair");
            nativeToolOnly = Expression.Lambda<Func<Thing, bool>>(Expression.Call(tool,
                Expression.Call(pair, weapon)), weapon).Compile();
            nativeMatches = Expression.Lambda<Func<Thing, object, bool>>(Expression.Call(matches, weapon,
                Expression.Convert(value, pair.ReturnType), Expression.Constant(false)), weapon, value).Compile();
        }

        private static void PrepareAimChecks(Assembly assembly, Type extensions)
        {
            Type mod = assembly.GetType("PeteTimesSix.SimpleSidearms.SimpleSidearms", true);
            Type stance = assembly.GetType("PeteTimesSix.SimpleSidearms.Intercepts.Stance_Warmup_StanceTick_Postfix", true);
            Type misc = assembly.GetType("PeteTimesSix.SimpleSidearms.Utilities.MiscUtils", true);
            MethodInfo settings = AccessTools.PropertyGetter(mod, "Settings");
            rangedEnabled = SettingFlag(settings, "RangedCombatAutoSwitch");
            skipDangerous = SettingFlag(settings, "SkipDangerousWeapons");
            skipEmp = SettingFlag(settings, "SkipEMPWeapons");
            nativeValid = (Func<Pawn, bool>)Delegate.CreateDelegate(typeof(Func<Pawn, bool>),
                Require(extensions, "IsValidSidearmsCarrierRightNow", typeof(Pawn)));
            nativeHunting = (Func<Pawn, bool>)Delegate.CreateDelegate(typeof(Func<Pawn, bool>),
                Require(stance, "IsHunting", typeof(Pawn)));
            MethodInfo drop = AccessTools.DeclaredMethod(misc, "shouldDrop");
            ParameterInfo[] args = drop?.GetParameters();
            if (args == null || args.Length != 3 || args[0].ParameterType != typeof(Pawn)
                || !args[1].ParameterType.IsEnum || args[2].ParameterType != typeof(bool)
                || drop.ReturnType != typeof(bool))
                throw new InvalidOperationException("Simple Sidearms drop policy signature changed.");
            var pawn = Expression.Parameter(typeof(Pawn), "pawn");
            nativeCombatDrop = Expression.Lambda<Func<Pawn, bool>>(Expression.Call(drop, pawn,
                Expression.Constant(Enum.Parse(args[1].ParameterType, "Combat")), Expression.Constant(false)), pawn).Compile();
        }

        private static Func<bool> SettingFlag(MethodInfo settings, string name)
            => Expression.Lambda<Func<bool>>(Expression.Field(Expression.Call(settings), name)).Compile();
    }
}
