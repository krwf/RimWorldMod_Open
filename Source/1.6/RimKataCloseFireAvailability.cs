using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    internal static class RimKataCloseFireAvailability
    {
        [ThreadStatic] private static Verb checkedVerb;

        internal static Verb Enter(Verb verb)
        {
            Verb previous = checkedVerb;
            checkedVerb = verb;
            return previous;
        }

        internal static void Exit(Verb previous) => checkedVerb = previous;

        // Change only vanilla's adjacent-melee-threat gate. Other Available checks,
        // including an overriding weapon's refusal, retain their original result.
        internal static bool IgnoresMeleeThreat(bool original, Verb verb)
        {
            if (original) return true;
            bool checking = verb != null && checkedVerb == verb;
            bool prepared = verb != null && RimKataFireContext.ActiveVerb == verb
                && RimKataFireContext.CloseShot;
            bool originalClose = !checking && !prepared
                && RimKataNativeAttack.HasOriginalCloseContext(verb);
            if (!checking && !prepared && !originalClose) return false;
            Pawn pawn = verb?.CasterPawn;
            if (pawn?.Spawned != true || Faction.OfPlayer == null
                || pawn.Faction?.HostileTo(Faction.OfPlayer) != true
                || !RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)
                || !RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.CloseFire))
                return false;

            if (checking || originalClose) return true;
            if (prepared)
            {
                Thing target = RimKataFireContext.CloseTarget;
                if (target?.Spawned == true && target.Map == pawn.Map
                    && pawn.CanReachImmediate(target, PathEndMode.Touch)) return true;
            }
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_VerbLaunchProjectile_RimKataCloseAvailability
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Verb_LaunchProjectile), nameof(Verb.Available));
            // CE derives directly from Verb and repeats the same vanilla gate.
            // Resolve only the active compatibility type; its other refusals stay intact.
            Type ce = RimKataActiveModTypes.Find("CombatExtended.Verb_LaunchProjectileCE");
            MethodInfo available = ce == null ? null : AccessTools.DeclaredMethod(ce, nameof(Verb.Available));
            if (available != null) yield return available;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            FieldInfo ignoresThreat = AccessTools.Field(typeof(VerbProperties),
                nameof(VerbProperties.ai_ProjectileLaunchingIgnoresMeleeThreats));
            MethodInfo resolve = AccessTools.Method(typeof(RimKataCloseFireAvailability),
                nameof(RimKataCloseFireAvailability.IgnoresMeleeThreat));
            int count = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;
                if (!instruction.LoadsField(ignoresThreat)) continue;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, resolve);
                count++;
            }
            if (count == 0)
                throw new InvalidOperationException("RimKata close-fire melee-threat check was not found.");
        }
    }
}
