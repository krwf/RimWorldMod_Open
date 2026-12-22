using System;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    internal static class RimKataInspectUtility
    {
        // Only the most recent display. Do not retain pawns, targets, weapons or combat state.
        [ThreadStatic] private static EquipmentText lastEquipment;
        private sealed class EquipmentText
        {
            internal string equipped, prefix, lineStart, primary, secondary, replacement, input, output;
            internal int index;
        }

        private static int lastFrame, lastPawn;
        private static (string native, string special, int targetId, string label) lastPrimary, lastSecondary;
        private static string lastReport;

        public static void ReplaceEquipmentLine(Pawn pawn, ref string inspectString)
        {
            if (!RimKataEligibilityCache.IsCachedQualifiedPawn(pawn))
            {
                return;
            }

            ThingWithComps primary = RimKataWeaponSlotUtility.PrimaryWeapon(pawn);
            ThingWithComps secondary = RimKataWeaponSlotUtility.SecondaryWeapon(pawn);
            if (primary == null
                || secondary == null
                || secondary.Destroyed
                || pawn?.equipment?.AllEquipmentListForReading?.Contains(secondary) != true
                || inspectString.NullOrEmpty())
            {
                return;
            }

            string equipped = "Equipped".TranslateSimple();
            EquipmentText equipment = lastEquipment;
            if (equipment == null || equipment.equipped != equipped)
                lastEquipment = equipment = new EquipmentText
                    { equipped = equipped, prefix = equipped + ": ", lineStart = "\n" + equipped + ": " };
            bool sameText = equipment.input == inspectString;
            int index = sameText ? equipment.index
                : inspectString.StartsWith(equipment.prefix, StringComparison.Ordinal) ? 0
                : inspectString.IndexOf(equipment.lineStart, StringComparison.Ordinal);
            if (index < 0)
            {
                return;
            }
            // Modded labels can change on the same weapon, even while paused.
            string first = primary.Label;
            string second = secondary.Label;
            if (equipment.replacement == null || first != equipment.primary || second != equipment.secondary)
            {
                equipment.replacement = equipment.prefix + first.CapitalizeFirst() + ", " + second.CapitalizeFirst();
                equipment.primary = first;
                equipment.secondary = second;
            }
            else if (sameText)
            {
                inspectString = equipment.output;
                return;
            }
            if (inspectString[index] == '\n') index++;
            int end = inspectString.IndexOf('\n', index);
            if (end < 0) end = inspectString.Length;
            if (end > index && inspectString[end - 1] == '\r') end--;

            string result = inspectString.Substring(0, index) + equipment.replacement + inspectString.Substring(end);
            equipment.index = index;
            equipment.input = inspectString;
            equipment.output = result;
            inspectString = result;
        }

        public static bool TryGetCombatReport(Pawn pawn, out string report)
        {
            report = null;
            JobDef jobDef = pawn?.CurJobDef;
            if (!RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)
                || pawn?.Map == null
                || (jobDef != JobDefOf.Wait_Combat
                    && jobDef != JobDefOf.Wait
                    && jobDef != JobDefOf.Wait_MaintainPosture
                    && jobDef != JobDefOf.Goto
                    && jobDef != JobDefOf.AttackStatic
                    && jobDef != JobDefOf.AttackMelee
                    && jobDef != RimKataDefOf.RimKata_Attack))
            {
                return false;
            }

            ThingWithComps primary = RimKataWeaponSlotUtility.PrimaryWeapon(pawn);
            ThingWithComps secondary = RimKataWeaponSlotUtility.SecondaryWeapon(pawn);
            if (primary == null || secondary == null)
            {
                return false;
            }

            RimKataPawnCombatState state = pawn.Map
                .GetComponent<RimKataMapComponent>()?
                .GetState(pawn, false);
            if (state == null
                || (!state.dualEngagementActive
                    && state.sharedTargetSearch?.scanActive != true
                    && !HasInspectWork(state.primaryWeaponCycle)
                    && !HasInspectWork(state.secondaryWeaponCycle)))
            {
                return false;
            }

            var first = ReadSlot(pawn, state, primary, state.primaryWeaponCycle, out Thing firstTarget);
            var second = ReadSlot(pawn, state, secondary, state.secondaryWeaponCycle, out Thing secondTarget);
            // Other UI consumers can ask again while drawing this same inspect pane.
            // Always derive both slots from live state before reusing formatted text.
            bool cache = UnityData.IsInMainThread;
            int frame = cache ? UnityEngine.Time.frameCount : -1;
            if (cache && lastReport != null && lastFrame == frame && lastPawn == pawn.thingIDNumber
                && lastPrimary == first && lastSecondary == second)
            {
                report = lastReport;
                return true;
            }
            string primaryLine = SlotReport("KRWF_RimKata_InspectSlotPrimary".Translate(), first, firstTarget);
            string secondaryLine = SlotReport("KRWF_RimKata_InspectSlotSecondary".Translate(), second, secondTarget);
            report = primaryLine.EndWithPeriod() + "\n" + secondaryLine;
            if (cache)
            {
                lastFrame = frame;
                lastPawn = pawn.thingIDNumber;
                lastPrimary = first;
                lastSecondary = second;
                lastReport = report;
            }
            return true;
        }

        private static bool HasInspectWork(RimKataWeaponCycleState cycle)
        {
            return cycle?.Active == true
                || cycle?.DedicatedActive == true;
        }

        private static (string native, string special, int targetId, string label) ReadSlot(
            Pawn pawn, RimKataPawnCombatState state, ThingWithComps weapon,
            RimKataWeaponCycleState cycle, out Thing target)
        {
            Verb verb = RimKataWeaponSlotUtility.CombatVerb(pawn, weapon);
            target = CurrentTarget(pawn, verb, cycle);
            if (target != null)
            {
                if (cycle?.plannedInterception == true || RimKataTargeting.IsProjectile(target))
                    return (null, "KRWF_RimKata_InspectIntercepting", target.thingIDNumber, target.LabelCap);
                var job = verb?.IsMeleeAttack == true ? JobDefOf.AttackMelee : JobDefOf.AttackStatic;
                return (job.reportString, null, target.thingIDNumber, target.LabelShort);
            }

            Thing cached = LiveTarget(pawn, cycle?.cachedCandidateTarget);
            if (cached != null)
                return (null, "KRWF_RimKata_InspectCachedTarget", cached.thingIDNumber, cached.LabelCap);

            RimKataDualWeaponController.ReadWeaponState(pawn, weapon, state, verb, out char weaponState, out _);
            if (weaponState == 'C' || cycle?.cooldownTicksRemaining > 0)
                return (null, "KRWF_RimKata_InspectCooldown", 0, null);

            var wait = state.sharedTargetSearch?.scanActive == true ? JobDefOf.Wait_Combat : JobDefOf.Wait;
            return (wait.reportString, null, 0, null);
        }

        private static string SlotReport(string slot,
            (string native, string special, int targetId, string label) line, Thing target)
        {
            if (line.special != null)
                return line.label == null ? line.special.Translate(slot) : line.special.Translate(slot, line.label);
            string report = JobUtility.GetResolvedJobReport(line.native, target).CapitalizeFirst();
            return slot + ": " + report;
        }

        private static Thing CurrentTarget(
            Pawn pawn,
            Verb verb,
            RimKataWeaponCycleState cycle)
        {
            Thing target = LiveTarget(pawn, cycle?.plannedTarget);
            target ??= LiveTarget(pawn, cycle?.focusedTarget);
            target ??= LiveTarget(pawn, cycle?.visualTarget);
            if (target != null)
            {
                return target;
            }

            if (pawn?.stances?.curStance is Stance_Warmup warmup
                && warmup.verb == verb
                && warmup.focusTarg.HasThing)
            {
                target = LiveTarget(pawn, warmup.focusTarg.Thing);
            }

            if (target == null
                && verb?.Bursting == true
                && verb.CurrentTarget.HasThing)
            {
                target = LiveTarget(pawn, verb.CurrentTarget.Thing);
            }

            return target;
        }

        private static Thing LiveTarget(Pawn pawn, Thing target)
        {
            return target != null
                && !target.Destroyed
                && target.Spawned
                && target.Map == pawn?.Map
                    ? target
                    : null;
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.GetInspectString))]
    internal static class Patch_Pawn_RimKataDualEquipmentInspect
    {
        [HarmonyPriority(Priority.Last)]
        public static void Postfix(Pawn __instance, ref string __result)
        {
            RimKataInspectUtility.ReplaceEquipmentLine(__instance, ref __result);
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.GetJobReport))]
    internal static class Patch_Pawn_RimKataDualCombatReport
    {
        [HarmonyPriority(Priority.Last)]
        public static void Postfix(Pawn __instance, ref string __result)
        {
            if (RimKataInspectUtility.TryGetCombatReport(__instance, out string report))
            {
                __result = report;
            }
        }
    }
}
