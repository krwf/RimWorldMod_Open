using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    // Keep SS inventory housekeeping on its existing events. Only the secondary
    // reservation is added; the original primary memory and pickup jobs remain native.
    internal static class RimKataSimpleSidearmsInventory
    {
        private static Action<ThingComp> undraft;
        private static Action<ThingComp, Thing, bool> dropped;
        private static Func<Pawn, bool, Job> retrieve;
        private static bool installed;

        internal static bool Apply(Type memory, Type assignment)
        {
            if (installed) return true;
            var harmony = new Harmony("krwf.rimkata.simplesidearms.inventory");
            try
            {
                MethodInfo undraftMethod = Required(memory, "InformOfUndraft");
                MethodInfo droppedMethod = Required(memory, "InformOfDroppedSidearm");
                Type retrieval = memory.Assembly.GetType("SimpleSidearms.rimworld.JobGiver_RetrieveWeapon", true);
                MethodInfo retrieveMethod = Required(retrieval, "TryGiveJobStatic");
                undraft = CompileUndraft(memory, undraftMethod);
                dropped = CompileDropped(memory, droppedMethod);
                retrieve = (Func<Pawn, bool, Job>)Delegate.CreateDelegate(typeof(Func<Pawn, bool, Job>), retrieveMethod);

                Patch(harmony, undraftMethod, postfix: nameof(UndraftPostfix));
                Patch(harmony, droppedMethod, prefix: nameof(DroppedPrefix));
                Patch(harmony, Required(memory, "InformOfAddedSidearm"), postfix: nameof(AddedPostfix));
                Patch(harmony, Required(memory, "ForgetSidearmMemory"), postfix: nameof(ForgottenPostfix));
                Patch(harmony, retrieveMethod, postfix: nameof(RetrievePostfix));
                Type drop = memory.Assembly.GetType(
                    "PeteTimesSix.SimpleSidearms.Intercepts.JobGiver_DropUnusedInventory_Drop", true);
                Patch(harmony, Required(drop, "Prefix"), postfix: nameof(DropUnusedPostfix),
                    transpiler: nameof(DropUnusedTranspiler));
                Type unload = memory.Assembly.GetType(
                    "PeteTimesSix.SimpleSidearms.Intercepts.Pawn_InventoryTracker_FirstUnloadableThing", true);
                Patch(harmony, Required(unload, "Postfix"), transpiler: nameof(UnloadTranspiler));
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                harmony.UnpatchAll(harmony.Id);
                Log.Warning("[RimKata] Simple Sidearms secondary inventory integration was not applied. " + exception);
                return false;
            }
        }

        private static MethodInfo Required(Type type, string name)
            => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type?.FullName, name);

        private static void Patch(Harmony harmony, MethodInfo target, string prefix = null,
            string postfix = null, string transpiler = null)
            => RimKataStartupPatches.Patch(harmony, target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(RimKataSimpleSidearmsInventory), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(RimKataSimpleSidearmsInventory), postfix),
                transpiler: transpiler == null ? null : new HarmonyMethod(typeof(RimKataSimpleSidearmsInventory), transpiler));

        private static Action<ThingComp> CompileUndraft(Type memory, MethodInfo method)
        {
            var comp = Expression.Parameter(typeof(ThingComp), "comp");
            return Expression.Lambda<Action<ThingComp>>(
                Expression.Call(Expression.Convert(comp, memory), method), comp).Compile();
        }

        private static Action<ThingComp, Thing, bool> CompileDropped(Type memory, MethodInfo method)
        {
            var comp = Expression.Parameter(typeof(ThingComp), "comp");
            var weapon = Expression.Parameter(typeof(Thing), "weapon");
            var intentional = Expression.Parameter(typeof(bool), "intentional");
            return Expression.Lambda<Action<ThingComp, Thing, bool>>(
                Expression.Call(Expression.Convert(comp, memory), method, weapon, intentional),
                comp, weapon, intentional).Compile();
        }

        private static void UndraftPostfix(ThingComp __instance)
        {
            if (!installed || RimKataSimpleSidearmsSecondary.IsSecondaryMemory(__instance)) return;
            Pawn pawn = __instance.parent as Pawn;
            ThingComp secondary = RimKataSimpleSidearmsSecondary.Memory(pawn, false);
            if (secondary == null) return;
            using (RimKataSimpleSidearmsSecondary.Enter(pawn)) undraft(secondary);
        }

        private static bool DroppedPrefix(ThingComp __instance, Thing __0, bool __1)
        {
            if (!installed) return true;
            Pawn pawn = __instance.parent as Pawn;
            if (RimKataSimpleSidearmsSecondary.IsSecondaryMemory(__instance))
            {
                // Remove the exact instance before SS subtracts its type's memory.
                // Otherwise reconciliation could evict a different identical copy.
                if (__1) RimKataSimpleSidearmsSecondary.Forget(pawn, __0);
                return true;
            }
            if (!RimKataSimpleSidearmsSecondary.IsReserved(pawn, __0)) return true;
            ThingComp secondary = RimKataSimpleSidearmsSecondary.Memory(pawn, false);
            if (secondary == null) return true;
            using (RimKataSimpleSidearmsSecondary.Enter(pawn)) dropped(secondary, __0, __1);
            return false;
        }

        private static void AddedPostfix(ThingComp __instance, Thing __0)
        {
            if (installed && __0 is ThingWithComps weapon
                && RimKataSimpleSidearmsSecondary.IsSecondaryMemory(__instance))
                RimKataSimpleSidearmsSecondary.Register(__instance.parent as Pawn, weapon);
        }

        private static void ForgottenPostfix(ThingComp __instance)
        {
            if (installed && RimKataSimpleSidearmsSecondary.IsSecondaryMemory(__instance))
                RimKataSimpleSidearmsSecondary.ReconcileMemory(__instance.parent as Pawn);
        }

        private static void DropUnusedPostfix(Pawn __0, Thing __1, ref bool __result)
        {
            if (installed && __result && RimKataSimpleSidearmsSecondary.IsReserved(__0, __1))
                __result = false;
        }

        private static void RetrievePostfix(Pawn __0, bool __1, ref Job __result)
        {
            if (!installed || __result != null || RimKataSimpleSidearmsSecondary.InContext(__0)
                || !RimKataSimpleSidearmsSecondary.CanRegister(__0)
                || !RimKataSimpleSidearmsSecondary.HasReservations(__0)) return;
            using (RimKataSimpleSidearmsSecondary.Enter(__0)) __result = retrieve(__0, __1);
            if (__result != null) RimKataSimpleSidearmsPickup.MarkJob(__0, __result);
        }

        private static bool IsReserved(Pawn_InventoryTracker inventory, Thing thing)
            => installed && RimKataSimpleSidearmsSecondary.IsReserved(inventory?.pawn, thing);

        private static IEnumerable<ThingWithComps> CountedWeapons(IEnumerable<ThingWithComps> source, Pawn pawn)
            => RimKataSimpleSidearmsSecondary.FilterWeapons(pawn, source);

        private static IEnumerable<CodeInstruction> DropUnusedTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            int site = -1;
            for (int i = 0; i < code.Count; i++)
                if (code[i].operand is MethodInfo method && method.Name == "GetCarriedWeapons"
                    && method.DeclaringType?.FullName == "PeteTimesSix.SimpleSidearms.Extensions")
                {
                    if (site >= 0) throw new InvalidOperationException("SS unused inventory count is ambiguous.");
                    site = i;
                }
            if (site < 0) throw new InvalidOperationException("SS unused inventory count was not found.");
            // This count belongs to the selected memory, not total carrying capacity.
            // A duplicate in the other slot's pool cannot make this slot's copy surplus.
            code.InsertRange(site + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RimKataSimpleSidearmsInventory), nameof(CountedWeapons)))
            });
            return code;
        }

        // SS already walks the inventory while subtracting the primary's remembered
        // items. Skip a secondary reservation before that subtraction, so equal
        // Def+Stuff weapons in the two pools cannot consume each other's counts.
        private static IEnumerable<CodeInstruction> UnloadTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            int item = -1, remove = -1;
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (!(code[i].operand is MethodInfo method)) continue;
                if (method.Name == "get_Item" && method.DeclaringType == typeof(ThingOwner<Thing>))
                {
                    if (item >= 0) throw new InvalidOperationException("SS unload inventory item is ambiguous.");
                    item = i;
                }
                else if (item >= 0 && method.Name == "Remove"
                    && method.DeclaringType?.IsGenericType == true
                    && method.DeclaringType.GetGenericTypeDefinition() == typeof(List<>))
                    remove = i;
            }
            if (item < 0 || remove <= item || !code[item + 1].IsStloc())
                throw new InvalidOperationException("SS unload inventory loop was not found.");
            object continuation = null;
            for (int i = remove + 1; i < code.Count && i < remove + 6; i++)
                if (code[i].opcode == OpCodes.Br || code[i].opcode == OpCodes.Br_S)
                { continuation = code[i].operand; break; }
            if (!(continuation is Label label))
                throw new InvalidOperationException("SS unload inventory continuation was not found.");

            CodeInstruction store = code[item + 1];
            var load = new CodeInstruction(OpCodes.Ldloc, store.operand);
            if (store.opcode == OpCodes.Stloc_0) load = new CodeInstruction(OpCodes.Ldloc_0);
            else if (store.opcode == OpCodes.Stloc_1) load = new CodeInstruction(OpCodes.Ldloc_1);
            else if (store.opcode == OpCodes.Stloc_2) load = new CodeInstruction(OpCodes.Ldloc_2);
            else if (store.opcode == OpCodes.Stloc_3) load = new CodeInstruction(OpCodes.Ldloc_3);
            var guard = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0), load,
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RimKataSimpleSidearmsInventory), nameof(IsReserved))),
                new CodeInstruction(OpCodes.Brtrue, label)
            };
            guard[0].MoveLabelsFrom(code[item + 2]);
            code.InsertRange(item + 2, guard);
            return code;
        }
    }
}
