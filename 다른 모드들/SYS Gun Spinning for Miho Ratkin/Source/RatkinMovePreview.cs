#if NET10_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace KRWF.SYSYayoCompat
{
    internal static class RatkinMovePreview
    {
        private const string RatkinOwner = "com.NewRatkin.rimworld.mod.genedrawscale";

        [ThreadStatic] private static PawnRenderer previewRenderer;
        [ThreadStatic] private static Vector3 previewPosition;

        internal static void TryInstall(Harmony harmony)
        {
            MethodInfo preview = null;
            MethodInfo weapon = null;
            try
            {
                var aiming = AccessTools.Method(typeof(PawnRenderUtility),
                    nameof(PawnRenderUtility.DrawEquipmentAiming),
                    new[] { typeof(Thing), typeof(Vector3), typeof(float) });
                weapon = Harmony.GetPatchInfo(aiming)?.Prefixes
                    .Where(p => p.owner == RatkinOwner)
                    .Select(p => p.PatchMethod)
                    .SingleOrDefault(m => m?.DeclaringType?.FullName == "NewRatkin.GeneDrawScaleRenderPatches"
                        && m.Name == "DrawEquipmentAiming_Prefix");
                if (weapon == null)
                {
                    return;
                }

                preview = AccessTools.Method(typeof(MultiPawnGotoController), nameof(MultiPawnGotoController.Draw));
                harmony.Patch(preview, transpiler: new HarmonyMethod(typeof(RatkinMovePreview), nameof(WrapPreview)));
                harmony.Patch(weapon, transpiler: new HarmonyMethod(typeof(RatkinMovePreview), nameof(UsePreviewRoot)));
                Log.Message("[SYS Gun Spinning] Enabled Ratkin weapon scaling at move preview positions.");
            }
            catch (Exception ex)
            {
                // This optional integration must not undo the main SYS fix.
                RemoveTranspiler(harmony, weapon);
                RemoveTranspiler(harmony, preview);
                Log.Warning($"[SYS Gun Spinning] Could not enable Ratkin move previews. {ex}");
            }
        }

        private static void RemoveTranspiler(Harmony harmony, MethodInfo target)
        {
            try
            {
                if (target != null && Harmony.GetPatchInfo(target)?.Transpilers.Any(p => p.owner == harmony.Id) == true)
                {
                    harmony.Unpatch(target, HarmonyPatchType.Transpiler, harmony.Id);
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[SYS Gun Spinning] Could not remove the preview hook on {target}. {ex}");
            }
        }

        private static IEnumerable<CodeInstruction> WrapPreview(IEnumerable<CodeInstruction> instructions)
        {
            var render = AccessTools.Method(typeof(PawnRenderer), nameof(PawnRenderer.RenderPawnAt),
                new[] { typeof(Vector3), typeof(Rot4?), typeof(bool) });
            return ReplaceCall(instructions, render, nameof(RenderPreview), null);
        }

        private static IEnumerable<CodeInstruction> UsePreviewRoot(IEnumerable<CodeInstruction> instructions)
        {
            // Ratkin also uses ScaleDrawLocFromRoot for icons. Only its weapon prefix
            // should read the destination in place of the pawn's world position.
            return ReplaceCall(instructions, AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos)),
                nameof(WeaponRoot), IsScaleRoot);
        }

        private static bool IsScaleRoot(List<CodeInstruction> code, int index)
        {
            // Match ScaleDrawLocFromRoot(drawLoc, pawn.DrawPos, drawScale).
            return index + 2 < code.Count && code[index + 1].IsLdloc()
                && code[index + 2].opcode == OpCodes.Call
                && code[index + 2].operand is MethodInfo scale
                && scale.DeclaringType?.FullName == "NewRatkin.Gene_DrawScale"
                && scale.Name == "ScaleDrawLocFromRoot";
        }

        private static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> instructions,
            MethodInfo original, string replacement, Func<List<CodeInstruction>, int, bool> matches)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.Calls(original));
            if (matches != null && !matches(code, code.IndexOf(call)))
            {
                throw new InvalidOperationException("Unexpected Ratkin weapon scale calculation.");
            }

            call.opcode = OpCodes.Call;
            call.operand = AccessTools.Method(typeof(RatkinMovePreview), replacement);
            return code;
        }

        private static void RenderPreview(PawnRenderer renderer, Vector3 position, Rot4? facing, bool neverAimWeapon)
        {
            var previousRenderer = previewRenderer;
            var previousPosition = previewPosition;
            previewRenderer = renderer;
            previewPosition = position;
            try
            {
                renderer.RenderPawnAt(position, facing, neverAimWeapon);
            }
            finally
            {
                previewRenderer = previousRenderer;
                previewPosition = previousPosition;
            }
        }

        private static Vector3 WeaponRoot(Thing thing)
        {
            if (previewRenderer != null && thing is Pawn pawn && ReferenceEquals(pawn.Drawer.renderer, previewRenderer))
            {
                return previewPosition;
            }

            return thing.DrawPos;
        }
    }
}
#endif
