using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    internal static class RimKataMiliraRaceAncot
    {
        private const string AncotOwner = "Ancot.AncotPatch_AncotLibraryPatchSetUp";
        private static Type blockType;
        private static FieldInfo barCharge;
        private static bool separateWindows;

        internal static bool Apply(Harmony harmony)
        {
            blockType = RimKataActiveModTypes.Find("AncotLibrary.CompBlock");
            // A successful primary block skips all subsequent stateful prefixes.
            bool guard = blockType != null && typeof(ThingComp).IsAssignableFrom(blockType)
                && Install(harmony, typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.PreApplyDamage),
                    nameof(SecondaryBlock), HarmonyPatchType.Prefix);

            Type bar = RimKataActiveModTypes.Find("AncotLibrary.Gizmo_ChargeBar");
            barCharge = bar == null ? null : AccessTools.DeclaredField(bar, "compWeaponCharge");
            if (barCharge == null || barCharge.FieldType != RimKataActiveModTypes.Find("AncotLibrary.CompWeaponCharge"))
                return false;
            return Install(harmony, bar, nameof(Gizmo.GizmoOnGUI), nameof(SeparateChargeWindows), HarmonyPatchType.Transpiler)
                && separateWindows && Install(harmony, typeof(Pawn), nameof(Pawn.GetGizmos),
                    nameof(SecondaryCharge), HarmonyPatchType.Postfix) && guard;
        }

        // A changed UI method should not remove a working block hook, or vice versa.
        private static bool Install(Harmony harmony, Type type, string target, string handler, HarmonyPatchType kind)
        {
            var method = AccessTools.DeclaredMethod(type, target);
            if (method == null) return false;
            var hook = new HarmonyMethod(typeof(RimKataMiliraRaceAncot), handler) { after = new[] { AncotOwner } };
            try
            {
                RimKataStartupPatches.Patch(harmony, method,
                    prefix: kind == HarmonyPatchType.Prefix ? hook : null,
                    postfix: kind == HarmonyPatchType.Postfix ? hook : null,
                    transpiler: kind == HarmonyPatchType.Transpiler ? hook : null);
                return true;
            }
            catch (Exception error)
            {
                try { harmony.Unpatch(method, hook.method); }
                catch (Exception cleanup) { Log.Message("[RimKata] Milira Race hook cleanup: " + cleanup); }
                Log.Warning("[RimKata] Milira Race " + handler + " unavailable: " + error);
                return false;
            }
        }

        private static ThingComp FindComp(ThingWithComps weapon, Type type)
        {
            List<ThingComp> comps = weapon.AllComps;
            for (int i = 0; i < comps.Count; i++)
                if (type.IsInstanceOfType(comps[i])) return comps[i];
            return null;
        }

        private static bool SecondaryBlock(Pawn ___pawn, DamageInfo dinfo, ref bool absorbed)
        {
            if (absorbed || ___pawn?.equipment == null || ___pawn.equipment.AllEquipmentListForReading.Count < 2
                || !RimKataMiliraRace.TrySecondary(___pawn, out var weapon)) return true;
            var block = FindComp(weapon, blockType);
            if (block == null) return true;
            // Ancot owns the stance, faction, skill, charge and chance checks.
            block.PostPreApplyDamage(ref dinfo, out absorbed);
            return !absorbed;
        }

        private static IEnumerable<Gizmo> SecondaryCharge(IEnumerable<Gizmo> __result, Pawn __instance)
        {
            if (!separateWindows || !RimKataMiliraRace.TrySecondary(__instance, out var weapon)) return __result;
            var charge = FindComp(weapon, barCharge.FieldType);
            return charge == null ? __result : AppendCharge(__result, charge);
        }

        private static IEnumerable<Gizmo> AppendCharge(IEnumerable<Gizmo> original, ThingComp charge)
        {
            bool found = false;
            foreach (var gizmo in original)
            {
                if (barCharge.DeclaringType.IsInstanceOfType(gizmo) && ReferenceEquals(barCharge.GetValue(gizmo), charge))
                {
                    if (found) continue;
                    found = true;
                    RimKataSecondaryEquipmentGizmos.Mark(gizmo, charge.parent);
                }
                yield return gizmo;
            }
            if (found) yield break;
            // CompWeaponCharge forwards to its own GetWeaponGizmos, including selection and faction checks.
            foreach (var gizmo in charge.CompGetGizmosExtra())
                if (barCharge.DeclaringType.IsInstanceOfType(gizmo))
                    yield return RimKataSecondaryEquipmentGizmos.Mark(gizmo, charge.parent);
        }

        // ImmediateWindow updates an existing window with the same ID. Ancot uses one
        // constant for every charge bar, so only change it for a marked off-hand bar.
        private static IEnumerable<CodeInstruction> SeparateChargeWindows(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo stack = AccessTools.PropertyGetter(typeof(Find), nameof(Find.WindowStack));
            int index = code.FindIndex(c => c.Calls(stack));
            separateWindows = index >= 0 && index + 1 < code.Count && code[index + 1].LoadsConstant(1523289473);
            if (separateWindows)
            {
                code.Insert(index + 2, new CodeInstruction(OpCodes.Ldarg_0));
                code.Insert(index + 3, new CodeInstruction(OpCodes.Call,
                    AccessTools.DeclaredMethod(typeof(RimKataMiliraRaceAncot), nameof(ChargeWindowId))));
            }
            return code;
        }

        private static int ChargeWindowId(int original, Gizmo bar)
            => RimKataSecondaryEquipmentGizmos.IsEquipmentExtra(bar) ? 0x524B4D42 : original;
    }
}
