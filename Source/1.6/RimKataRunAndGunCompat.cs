using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    internal static class RimKataRunAndGunCompat
    {
        private struct CastScope
        {
            internal Verb verb;
            internal bool accepted;
        }

        private struct SavedScope
        {
            internal bool entered;
            internal CastScope previous;
        }

        [ThreadStatic] private static CastScope current;
        private static Type movingWarmupType, movingCooldownType;

        internal static void Apply(Harmony harmony)
        {
            Harmony adapter = null;
            try
            {
                Type patchType = RimKataActiveModTypes.Find("RunAndGun.Harmony.Verb_TryStartCastOn");
                if (patchType == null) return;
                RimKataCompatibilityCatalog.Expect("RunAndGun", patchType, "RunAndGun", "RunAndGunOpening");

                MethodInfo runAndGun = AccessTools.DeclaredMethod(patchType, "Prefix", new[]
                {
                    typeof(Verb), typeof(LocalTargetInfo), typeof(bool), typeof(bool),
                    typeof(bool).MakeByRefType(), typeof(bool).MakeByRefType(),
                    typeof(LocalTargetInfo).MakeByRefType()
                });
                if (runAndGun?.ReturnType != typeof(bool))
                    throw new InvalidOperationException("RunAndGun opening cast API does not match.");

                Type warmup = RimKataActiveModTypes.Find(patchType.Assembly, "RunAndGun.Stance_RunAndGun");
                Type cooldown = RimKataActiveModTypes.Find(patchType.Assembly, "RunAndGun.Stance_RunAndGun_Cooldown");

                MethodInfo startCast = AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.TryStartCastOn),
                    new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(bool),
                        typeof(bool), typeof(bool), typeof(bool) });
                adapter = new Harmony(harmony.Id + ".runAndGunOpening");
                RimKataStartupPatches.Patch(adapter, runAndGun,
                    transpiler: Patch(nameof(MarkAcceptedTranspiler)));
                RimKataStartupPatches.Patch(adapter,
                    AccessTools.Method(typeof(Patch_Verb_TryStartCastOn_RimKataOpening), "Postfix"),
                    postfix: Patch(nameof(CompleteOpening)));
                HarmonyMethod begin = Patch(nameof(BeginCast));
                begin.priority = Priority.First;
                begin.before = new[] { harmony.Id, "RunAndGun" };
                RimKataStartupPatches.Patch(adapter, startCast,
                    prefix: begin, finalizer: Patch(nameof(EndCast)));
                movingWarmupType = warmup != null && typeof(Stance_Warmup).IsAssignableFrom(warmup) ? warmup : null;
                movingCooldownType = cooldown != null && typeof(Stance_Cooldown).IsAssignableFrom(cooldown) ? cooldown : null;
                RimKataCompatibilityCatalog.Set("RunAndGun", "RunAndGunOpening");
            }
            catch (Exception exception)
            {
                movingWarmupType = movingCooldownType = null;
                RimKataCompatibilityCatalog.Set("RunAndGun", "RunAndGunOpening", false);
                try { adapter?.UnpatchAll(adapter.Id); }
                catch (Exception cleanup)
                {
                    Log.Warning("[RimKata] RunAndGun opening integration cleanup failed: " + cleanup);
                }
                Log.Warning("[RimKata] RunAndGun opening integration was not installed: " + exception);
            }
        }

        private static HarmonyMethod Patch(string name) =>
            new HarmonyMethod(typeof(RimKataRunAndGunCompat), name);

        internal static bool IsMovingFireStance(Stance stance)
        {
            Type type = stance?.GetType();
            return type != null && (type == movingWarmupType || type == movingCooldownType);
        }

        private static void BeginCast(Verb __instance, out SavedScope __state)
        {
            __state = new SavedScope { entered = true, previous = current };
            current = new CastScope { verb = __instance };
        }

        private static void EndCast(SavedScope __state)
        {
            if (__state.entered) current = __state.previous;
        }

        private static void MarkAccepted(Verb verb)
        {
            if (current.verb != verb) return;
            current.accepted = true;
            // This Prefix accepts a cast while leaving TryStartCastOn's result false.
            // Publish its native owner before the prepared-opening callback can run.
            RimKataRulesOfEngagementMovingFire.AcceptExternalOpening(verb);
        }

        private static void CompleteOpening(Verb __0, LocalTargetInfo __1, bool __2,
            RimKataVanillaOpeningAttempt __3)
        {
            if (__2 || current.verb != __0 || !current.accepted) return;
            current.accepted = false;
            if (!__3.prepared) return;

            // Acceptance is not a successful shot. Keep CE's outer cast completion boundary.
            RimKataCombatExtendedNativeAttack.NotifyOrDeferAim(__0, __1);
            RimKataCombatExtendedNativeAttack.CommitOrDeferOpening(__0?.CasterPawn, __0, __3);
        }

        private static IEnumerable<CodeInstruction> MarkAcceptedTranspiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo warmup = AccessTools.Method(typeof(Verb), nameof(Verb.WarmupComplete));
            MethodInfo stance = AccessTools.Method(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.SetStance));
            int warmupCalls = 0, stanceCalls = 0;
            foreach (CodeInstruction instruction in code)
            {
                if (instruction.Calls(warmup)) warmupCalls++;
                if (instruction.Calls(stance)) stanceCalls++;
            }
            int end = code.Count - 1;
            while (end >= 0 && code[end].opcode == OpCodes.Nop) end--;
            if (warmupCalls != 1 || stanceCalls != 1 || end < 1
                || code[end].opcode != OpCodes.Ret || code[end - 1].opcode != OpCodes.Ldc_I4_0)
                throw new InvalidOperationException("RunAndGun accepted cast boundary does not match.");

            // Only the final return follows its successful warmup/instant-cast branches.
            // All early rejections and the original Prefix return value remain unchanged.
            var loadVerb = new CodeInstruction(OpCodes.Ldarg_0);
            loadVerb.labels.AddRange(code[end - 1].labels);
            code[end - 1].labels.Clear();
            code.InsertRange(end - 1, new[]
            {
                loadVerb,
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RimKataRunAndGunCompat), nameof(MarkAccepted)))
            });
            return code;
        }
    }
}
