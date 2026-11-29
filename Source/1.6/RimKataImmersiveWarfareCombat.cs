using System;
using System.Reflection;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    internal static partial class RimKataImmersiveWarfareCompat
    {
        private static JobDef combatWait;
        private static MethodInfo securedCarryGuard;

        internal static bool IsCombatWait(JobDef jobDef)
            => combatWait != null && jobDef == combatWait;

        internal static bool IsCarryGuard(CodeInstruction code)
            => securedCarryGuard != null && code.Calls(securedCarryGuard);

        private static void InitializeCombat(Harmony harmony, Assembly owner)
        {
            // This binding is independent of stack rendering and combat-job support.
            Type carry = RimKataActiveModTypes.Find(owner, "SmartCombat.Patch_SecuredCarryAutoAttack");
            MethodInfo guard = AccessTools.DeclaredMethod(carry, "BlocksAutoAttack",
                new[] { typeof(Pawn), typeof(Pawn) });
            if (guard?.IsStatic == true && guard.ReturnType == typeof(bool))
                securedCarryGuard = guard;

            try
            {
                Type driver = RimKataActiveModTypes.Find(owner, "SmartCombat.JobDriver_CombatWait");
                Type pointBlank = RimKataActiveModTypes.Find(owner, "SmartCombat.PointBlankCombat");
                JobDef wait = DefDatabase<JobDef>.GetNamedSilentFail("SC_CombatWait");
                MethodInfo attack = AccessTools.DeclaredMethod(pointBlank, "TryShootOrMeleeAdjacent",
                    new[] { typeof(Pawn), typeof(Thing), typeof(Verb), typeof(bool) });
                if (driver == null || wait?.driverClass != driver
                    || attack?.IsStatic != true || attack.ReturnType != typeof(bool))
                    throw new MissingMemberException("Immersive Warfare combat wait/adjacent attack");

                harmony.Patch(attack, prefix: new HarmonyMethod(typeof(RimKataImmersiveWarfareCompat),
                    nameof(TryShootOrMeleeAdjacentPrefix)));
                // Publish only after the handoff is installed. Other IW jobs remain unchanged.
                combatWait = wait;
                RimKataCompatibilityCatalog.Set("IW", "ImmersiveWarfareCombat");
            }
            catch (Exception exception)
            {
                combatWait = null;
                RimKataCompatibilityCatalog.Set("IW", "ImmersiveWarfareCombat", false);
                Log.Warning("[RimKata] Immersive Warfare combat wait integration was not applied: "
                    + exception.GetType().Name + ": " + exception.Message);
            }
        }

        private static bool TryShootOrMeleeAdjacentPrefix(Pawn pawn, Thing target, ref bool __result)
        {
            if (!IsCombatWait(pawn?.CurJobDef)
                || !RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)
                || !RimKataDraftedFireController.TryQueuePhysicalMeleeAttack(pawn, target))
                return true;

            // IW already selected this target. A queued RK attack consumes this attempt;
            // do not let IW issue a second native attack during the same scan.
            __result = true;
            return false;
        }
    }
}
