using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    internal static class RimKataMiliraRaceCombo
    {
        internal static bool Apply(Harmony harmony)
        {
            Type combo = RimKataActiveModTypes.Find("AncotLibrary.CompMeleeCombo");
            if (combo == null || !typeof(ThingComp).IsAssignableFrom(combo)) return false;
            MethodInfo original = AccessTools.DeclaredMethod(combo, "TryComboOnce", Type.EmptyTypes);
            if (original == null || original.IsStatic) return false;
            var hook = new HarmonyMethod(typeof(RimKataMiliraRaceCombo), nameof(RouteCooldown));
            try
            {
                RimKataStartupPatches.Patch(harmony, original, transpiler: hook);
                return true;
            }
            catch (Exception error)
            {
                try { harmony.Unpatch(original, hook.method); }
                catch (Exception cleanup) { Log.Message("[RimKata] Milira Race combo cleanup: " + cleanup); }
                Log.Warning("[RimKata] Milira Race combo integration unavailable: " + error);
                return false;
            }
        }

        // Ancot rolls the chance, checks charge and advances its own combo counter.
        // Only its successful combo issues this cooldown with no Verb reference.
        private static IEnumerable<CodeInstruction> RouteCooldown(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var set = AccessTools.DeclaredMethod(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.SetStance),
                new[] { typeof(Stance) });
            int i = code.FindIndex(c => c.Calls(set));
            if (i < 1 || i != code.FindLastIndex(c => c.Calls(set))
                || code[i - 1].opcode != OpCodes.Newobj
                || code[i - 1].operand is not ConstructorInfo ctor || ctor.DeclaringType != typeof(Stance_Cooldown))
                throw new InvalidOperationException("Unexpected Ancot combo cooldown");
            var self = new CodeInstruction(OpCodes.Ldarg_0);
            self.MoveLabelsFrom(code[i]);
            self.MoveBlocksFrom(code[i]);
            code[i] = CodeInstruction.Call(typeof(RimKataMiliraRaceCombo), nameof(SetComboStance));
            code.Insert(i, self);
            return code;
        }

        private static void SetComboStance(Pawn_StanceTracker tracker, Stance stance, ThingComp combo)
        {
            Verb verb = RimKataFireContext.ActiveVerb;
            var request = RimKataNativeAttack.PendingRequest(verb);
            if (request?.Executing == true && request.pawn?.stances == tracker
                && request.weapon != null && request.weapon == combo.parent && request.cycle?.weapon == request.weapon
                && verb.EquipmentSource == request.weapon && RimKataMiliraRace.IsWeapon(request.weapon)
                && stance is Stance_Cooldown cooldown && cooldown.verb == null)
            {
                request.meleeComboTicks = Math.Max(1, cooldown.ticksLeft);
                return;
            }
            tracker.SetStance(stance);
        }
    }
}
