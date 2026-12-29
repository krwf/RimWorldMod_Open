using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // AnimFw checks the clip's markers immediately, then queues the actual presentation.
    // Keep both captures tied to the cast object, including when the queue drains later.
    internal static class RimKataMiliraArtVisual
    {
        private static readonly ConditionalWeakTable<object, ThingWithComps> bound = new();
        [ThreadStatic] private static ThingWithComps selected;
        private static Func<object, Pawn> hostPawn;
        private static Func<object, Thing> optionWeapon, requestWeapon, capturedWeapon;
        private static Func<object, object> previousPresentation;
        private static Func<Pawn, object> displayedPresentation;
        private static bool enabled;

        internal static void Apply(Harmony harmony)
        {
            if (enabled) return;
            var hooks = new List<(MethodInfo original, MethodInfo patch)>();
            try
            {
                Type host = RimKataMiliraApi.Require("Playback.AnimPlaybackHost");
                Type source = RimKataMiliraApi.Require("Playback.AnimPresentationSource");
                Type presentation = RimKataMiliraApi.Require("Draw.AnimWeaponPresentation");
                Type casting = RimKataMiliraApi.Require("Playback.FlyingObjectCastPlaybackData");
                MethodInfo play = Method(host, "TryPlay"), apply = Method(host, "ApplyPlay");
                var value = Expression.Parameter(typeof(object));
                var pawn = Expression.Parameter(typeof(Pawn));
                hostPawn = Expression.Lambda<Func<object, Pawn>>(Expression.Property(
                    Expression.Convert(value, host), "Pawn"), value).Compile();
                optionWeapon = ReadWeapon(Expression.Convert(value, play.GetParameters()[1].ParameterType));
                requestWeapon = ReadWeapon(Expression.Field(Expression.Convert(value,
                    apply.GetParameters()[0].ParameterType), "options"));
                capturedWeapon = Expression.Lambda<Func<object, Thing>>(Expression.Field(
                    Expression.Convert(value, presentation), "Weapon"), value).Compile();
                previousPresentation = Expression.Lambda<Func<object, object>>(Expression.Field(
                    Expression.Property(Expression.Convert(value, source), "Bindings"), "Weapon"), value).Compile();
                var snapshot = Expression.Call(Method(RimKataMiliraApi.Require("Playback.AnimClipPlayback"),
                    "GetSnapshot"), pawn);
                displayedPresentation = Expression.Lambda<Func<Pawn, object>>(
                    Expression.Property(snapshot, "WeaponPresentation"), pawn).Compile();

                Hook(play, nameof(BeforePlay));
                Hook(apply, nameof(BeforeApply));
                Hook(Method(source, "RefreshBindings"), nameof(BeforeRefresh));
                Hook(Method(presentation, "IsValidFor"), postfix: nameof(AfterValid));
                Hook(Method(RimKataMiliraApi.Require("Melee.MeleeDrawAttachmentPolicy"), "CaptureWeapon"),
                    postfix: nameof(AfterCapture), transpiler: nameof(SelectEquipment));
                enabled = true;

                Func<object, Thing> ReadWeapon(Expression options)
                {
                    var data = Expression.Field(options, "playbackData");
                    return Expression.Lambda<Func<object, Thing>>(Expression.Condition(
                        Expression.TypeIs(data, casting), Expression.Field(Expression.Convert(data, casting),
                            "Equipment"), Expression.Default(typeof(Thing))), value).Compile();
                }
            }
            catch (Exception error)
            {
                for (int i = hooks.Count - 1; i >= 0; i--)
                {
                    try { harmony.Unpatch(hooks[i].original, hooks[i].patch); }
                    catch (Exception cleanup) { Log.Message("[RimKata] Milira art cleanup: " + cleanup); }
                }
                Log.Message("[RimKata] Milira offhand art presentation unavailable: " + error);
            }

            static MethodInfo Method(Type type, string name)
                => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);

            void Hook(MethodInfo original, string prefix = null, string postfix = null, string transpiler = null)
            {
                HarmonyMethod Patch(string name)
                {
                    if (name == null) return null;
                    var method = Method(typeof(RimKataMiliraArtVisual), name);
                    hooks.Add((original, method));
                    return new HarmonyMethod(method);
                }
                RimKataStartupPatches.Patch(harmony, original, Patch(prefix), Patch(postfix), Patch(transpiler),
                    prefix == null ? null : Patch(nameof(Restore)));
            }
        }

        private static void BeforePlay(object __instance, object __1, out ThingWithComps __state)
        {
            __state = selected;
            selected = ForCast(__instance, optionWeapon(__1));
        }

        private static void BeforeApply(object __instance, object __0, out ThingWithComps __state)
        {
            __state = selected;
            selected = ForCast(__instance, requestWeapon(__0));
        }

        private static ThingWithComps ForCast(object host, Thing weapon)
            => enabled && weapon is ThingWithComps item && RimKataMiliraArts.IsSecondary(hostPawn(host), item)
                ? item : null;

        // Rebuilding the render tree reuses only the equipment already bound to this source.
        private static void BeforeRefresh(object __instance, out ThingWithComps __state)
        {
            __state = selected;
            object previous = previousPresentation(__instance);
            selected = previous != null && bound.TryGetValue(previous, out var item) ? item : null;
        }

        private static void Restore(ThingWithComps __state) => selected = __state;

        // Preserve the framework's own profile, rig and instance selection. Never swap the live primary.
        private static IEnumerable<CodeInstruction> SelectEquipment(IEnumerable<CodeInstruction> instructions)
        {
            var primary = AccessTools.PropertyGetter(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Primary));
            int sites = 0;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (!instruction.Calls(primary)) continue;
                sites++;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return CodeInstruction.Call(typeof(RimKataMiliraArtVisual), nameof(ForPawn));
            }
            if (sites != 1) throw new InvalidOperationException("Milira weapon capture changed.");
        }

        private static ThingWithComps ForPawn(ThingWithComps primary, Pawn pawn)
            => selected != null && !selected.Destroyed && selected.ParentHolder == pawn.equipment ? selected : primary;

        private static void AfterCapture(object __result)
        {
            if (selected == null || __result == null || capturedWeapon(__result) != selected) return;
            bound.AddOrUpdate(__result, selected);
            // A completion callback may start another clip before the enclosing method returns.
            selected = null;
        }

        private static void AfterValid(object __instance, Pawn __0, bool __1, ref bool __result)
        {
            if (!__result && __1 && IsBound(__0, __instance)) __result = true;
        }

        private static bool IsBound(Pawn pawn, object presentation)
            => presentation != null && bound.TryGetValue(presentation, out var item)
                && !item.Destroyed && pawn?.equipment != null && item.ParentHolder == pawn.equipment
                && item != pawn.equipment.Primary;

        internal static bool PresentingSecondary(Pawn pawn)
            => enabled && pawn != null && IsBound(pawn, displayedPresentation(pawn));
    }
}
