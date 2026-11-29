using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Carry SS's storage decision into RimKata's promoted-offhand cleanup.
    // SS keeps ownership of both automatic and intentional drop decisions.
    internal static class RimKataSimpleSidearmsSwitch
    {
        private sealed class SwitchScope
        {
            internal SwitchScope previous;
            internal Pawn pawn;
            internal ThingWithComps incoming, secondary;
            internal Pawn_EquipmentTracker equipment;
            internal ThingOwner inventory;
            internal bool store, failed, entered;
        }

        [ThreadStatic] private static SwitchScope current;
        private static bool installed;
        private static Func<Pawn, bool, ThingComp> nativeMemory;
        private static readonly MethodInfo SplitOff = AccessTools.Method(typeof(Thing), nameof(Thing.SplitOff),
            new[] { typeof(int) });

        internal static bool Apply(Type assignment)
        {
            if (installed) return true;
            if (assignment == null) return false;
            var harmony = new Harmony("krwf.rimkata.simplesidearms.switch");
            MethodInfo target = AccessTools.DeclaredMethod(assignment, "equipSpecificWeapon",
                new[] { typeof(Pawn), typeof(ThingWithComps), typeof(bool), typeof(bool) });
            HarmonyMethod before = Hook(nameof(BeforeSwitch)), after = Hook(nameof(AfterSwitch)),
                split = Hook(nameof(SplitTranspiler)), finish = Hook(nameof(FinishSwitch));
            try
            {
                if (target == null || !target.IsStatic || target.ReturnType != typeof(bool))
                    throw new MissingMethodException(assignment.FullName, "equipSpecificWeapon");
                Type memory = assignment.Assembly.GetType("SimpleSidearms.rimworld.CompSidearmMemory", true);
                MethodInfo getMemory = AccessTools.DeclaredMethod(memory, "GetMemoryCompForPawn",
                    new[] { typeof(Pawn), typeof(bool) });
                nativeMemory = (Func<Pawn, bool, ThingComp>)Delegate.CreateDelegate(
                    typeof(Func<Pawn, bool, ThingComp>), getMemory);
                RimKataStartupPatches.Patch(harmony, target, before, after, split, finish);
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                if (target != null)
                    foreach (HarmonyMethod hook in new[] { before, after, split, finish })
                        try { harmony.Unpatch(target, hook.method); }
                        catch (Exception cleanup)
                        { Log.Message("[RimKata] Simple Sidearms switch hook cleanup failed: " + cleanup); }
                Log.Warning("[RimKata] Simple Sidearms replacement storage integration was not applied. " + exception);
                return false;
            }
        }

        private static HarmonyMethod Hook(string name)
            => new HarmonyMethod(typeof(RimKataSimpleSidearmsSwitch), name) { priority = Priority.Last };

        private static IEnumerable<CodeInstruction> SplitTranspiler(IEnumerable<CodeInstruction> source)
        {
            int replacements = 0;
            foreach (CodeInstruction code in source)
            {
                if (code.Calls(SplitOff))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = AccessTools.Method(typeof(RimKataSimpleSidearmsSwitch), nameof(SplitIncoming));
                    replacements++;
                }
                yield return code;
            }
            if (replacements != 1)
                throw new InvalidOperationException("Simple Sidearms incoming stack-split boundary changed.");
        }

        private static Thing SplitIncoming(Thing source, int count)
        {
            SwitchScope scope = current;
            Thing result = source.SplitOff(count);
            if (scope?.store == true && scope.entered && current == scope
                && source == scope.incoming && result is ThingWithComps incoming)
                scope.incoming = incoming;
            return result;
        }

        private static bool BeforeSwitch(Pawn __0, ThingWithComps __1, bool __2,
            bool __runOriginal, out SwitchScope __state, ref bool __result)
        {
            __state = null;
            if (!installed) return true;
            Pawn pawn = __0;
            ThingWithComps secondary = null;
            bool validInput = __runOriginal && pawn?.Spawned == true && !pawn.Dead
                && pawn.equipment != null && pawn.inventory != null
                && (__1 != null
                    ? !__1.Destroyed && __1.def?.equipmentType == EquipmentType.Primary
                        && __1.holdingOwner == pawn.inventory.innerContainer
                    : pawn.RaceProps?.Humanlike == true && nativeMemory(pawn, true) != null);
            bool store = validInput && !__2
                && RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out secondary)
                && secondary != null && secondary != __1 && secondary != pawn.equipment.Primary
                && secondary.ParentHolder == pawn.equipment;
            if (!store && current == null) return true;
            // A nested native/intentional-drop request must not borrow the outer request's storage choice.
            __state = new SwitchScope
            {
                previous = current, pawn = pawn, incoming = __1, secondary = secondary,
                equipment = pawn?.equipment, inventory = pawn?.inventory?.innerContainer,
                store = store, entered = true
            };
            current = __state;
            if (store && __1 == null)
            {
                // Native unarmed selection has no incoming AddEquipment boundary.
                // Remove the offhand first so storing the primary cannot promote it.
                TryStoreSecondary(pawn, null, secondary, out bool stored);
                if (!stored) { __result = false; return false; }
            }
            return true;
        }

        internal static bool TryStoreSecondary(Pawn pawn, ThingWithComps incoming,
            ThingWithComps secondary, out bool stored)
        {
            stored = false;
            SwitchScope scope = current;
            if (scope?.store != true || scope.pawn != pawn || scope.incoming != incoming
                || scope.secondary != secondary || scope.equipment != pawn?.equipment
                || scope.inventory != pawn?.inventory?.innerContainer)
                return false;

            // This is the same accepted switch, but a callback may have moved its old secondary.
            if (secondary?.Destroyed == false && secondary.holdingOwner == scope.inventory)
            {
                stored = true;
                return true;
            }
            if (secondary?.Destroyed != false || secondary.ParentHolder != scope.equipment)
            {
                scope.failed = true;
                return true;
            }

            ThingOwner previousOwner = secondary.holdingOwner;
            try
            {
                // Do not merge: preserve the actual weapon and let the normal remove notification clear its slot.
                scope.inventory.TryAddOrTransfer(secondary, false);
                stored = secondary.holdingOwner == scope.inventory;
            }
            catch (Exception exception)
            {
                // A notification can throw after the native transfer has already accepted the item.
                stored = secondary.holdingOwner == scope.inventory;
                Log.Message("[RimKata] Simple Sidearms secondary storage notification failed: " + exception);
            }
            finally
            {
                if (!stored) RimKataEquipmentRecovery.Restore(pawn, secondary, previousOwner);
            }
            if (!stored) scope.failed = true;
            return true;
        }

        private static void AfterSwitch(SwitchScope __state, ref bool __result)
        {
            if (__state?.entered == true && __state.failed) __result = false;
        }

        private static Exception FinishSwitch(Exception __exception, SwitchScope __state)
        {
            if (__state?.entered == true)
            {
                __state.entered = false;
                current = __state.previous;
            }
            return __exception;
        }
    }
}
