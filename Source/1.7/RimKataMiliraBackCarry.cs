using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    // Ariandel creates a back node only for equipment.Primary. Keep that node intact,
    // and let its own node class resolve both graphics for the registered second blade.
    internal static class RimKataMiliraBackCarry
    {
        private sealed record Style(object Comp, PawnRenderNodeProperties Props, bool Portrait);
        private static readonly Dictionary<ThingDef, Style> Styles = new();
        private static AccessTools.FieldRef<object, ThingWithComps> nodeWeapon;
        private static PropertyInfo nodeComp;
        private static Func<Pawn, PawnRenderFlags, bool> drawnInHand;
        private static MethodInfo notify;
        private static bool enabled;

        internal static void Apply(Harmony harmony)
        {
            if (enabled) return;
            var hooks = new List<(MethodInfo original, MethodInfo patch)>();
            try
            {
                Type utility = Require("BackCarriedWeaponRenderUtility");
                Type node = Require("PawnRenderNode_BackCarriedWeapon");
                Type setup = Require("DynamicPawnRenderNodeSetup_BackCarriedWeapon");
                nodeWeapon = AccessTools.FieldRefAccess<ThingWithComps>(node, "weapon");
                nodeComp = AccessTools.DeclaredProperty(node, "BackCarriedCompProperties")
                    ?? throw new MissingMemberException(node.FullName, "BackCarriedCompProperties");
                drawnInHand = AccessTools.DeclaredMethod(utility, "IsPrimaryWeaponDrawnInHand")
                    .CreateDelegate<Func<Pawn, PawnRenderFlags, bool>>();
                notify = AccessTools.DeclaredMethod(utility, "NotifyEquipmentChanged")
                    ?? throw new MissingMethodException(utility.FullName, "NotifyEquipmentChanged");
                PrepareStyles(utility, node);
                if (Styles.Count == 0) return;
                Hook(setup, "GetDynamicNodes", nameof(AppendSecondary));
                Hook(utility, "ApplyRenderCachePolicy", nameof(AfterCachePolicy));
                Hook(typeof(RimKataEligibilityCache), nameof(RimKataEligibilityCache.UpdateRegisteredSecondaryWeapon),
                    nameof(AfterRegistration));
                enabled = true;
            }
            catch (Exception error)
            {
                for (int i = hooks.Count - 1; i >= 0; --i)
                {
                    try { harmony.Unpatch(hooks[i].original, hooks[i].patch); }
                    catch (Exception cleanup) { Log.Message("[RimKata] Milira back node cleanup: " + cleanup); }
                }
                Log.Warning("[RimKata] Milira secondary back node unavailable: " + error);
            }

            void Hook(Type type, string name, string handler)
            {
                var original = AccessTools.DeclaredMethod(type, name)
                    ?? throw new MissingMethodException(type.FullName, name);
                var hook = new HarmonyMethod(typeof(RimKataMiliraBackCarry), handler);
                hooks.Add((original, hook.method));
                RimKataStartupPatches.Patch(harmony, original, null, hook);
            }
        }

        private static Type Require(string name)
            => RimKataActiveModTypes.Find("AriandelLibrary." + name) ?? throw new TypeLoadException(name);

        private static void PrepareStyles(Type utility, Type node)
        {
            // Reuse Ariandel's resolved, inherited definitions, including weapon variants.
            var cache = (IDictionary)AccessTools.DeclaredField(utility, "BackCarriedPropertiesByWeaponDef").GetValue(null);
            var properties = AccessTools.DeclaredField(Require("CompProperties_BackCarriedWeapon"), "backCarriedRenderNode");
            var portrait = AccessTools.DeclaredField(Require("PawnRenderNodeProperties_BackCarriedWeapon"), "drawInPortrait");
            var clone = AccessTools.DeclaredMethod(typeof(object), "MemberwiseClone");
            var subWorkers = AccessTools.DeclaredField(typeof(PawnRenderNodeProperties), "subWorkersInt");
            foreach (DictionaryEntry entry in cache)
            {
                if (entry.Key is not ThingDef def || properties.GetValue(entry.Value) is not PawnRenderNodeProperties original
                    || original.nodeClass != node || original.GetType().Namespace != "MiliraImperium") continue;
                var copy = (PawnRenderNodeProperties)clone.Invoke(original, null);
                copy.workerClass = typeof(SecondaryWorker);
                copy.flipGraphic = !original.flipGraphic;
                // Iaijutsu reads the primary's ability. Never hide or replace the other scabbard with it.
                copy.subworkerClasses = original.subworkerClasses?.FindAll(
                    type => type.FullName != "MiliraImperium.PawnRenderSubWorker_OdachiIaijutsu");
                subWorkers.SetValue(copy, null);
                Styles[def] = new Style(entry.Value, copy, (bool)portrait.GetValue(original));
            }
        }

        private static void AppendSecondary(Pawn __0, PawnRenderTree __1,
            ref IEnumerable<(PawnRenderNode node, PawnRenderNode parent)> __result)
        {
            if (!enabled || __1 == null) return;
            var weapon = RimKataResponseVisualParticipantCache.BodyVisualFor(__0)?.equipmentSecondary;
            if (weapon == null || !Styles.TryGetValue(weapon.def, out var style)) return;
            try
            {
                if (!RimKataMiliraCompat.Pair(__0, out var current) || current != weapon
                    || !__1.ShouldAddNodeToTree(style.Props)) return;
                var node = (PawnRenderNode)Activator.CreateInstance(style.Props.nodeClass, __0, style.Props, __1);
                nodeWeapon(node) = weapon;
                nodeComp.SetValue(node, style.Comp);
                __result = Append(__result, node);
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimKata] Milira secondary back node: " + ex, 1784080431);
            }
        }

        private static IEnumerable<(PawnRenderNode, PawnRenderNode)> Append(
            IEnumerable<(PawnRenderNode, PawnRenderNode)> original, PawnRenderNode node)
        {
            foreach (var pair in original) yield return pair;
            yield return (node, null);
        }

        // A save restore or slot swap can publish a pair without a new Notify_Equipped.
        private static void AfterRegistration(Pawn __0, ThingWithComps __1)
        {
            if (!enabled || __0 == null || __1 == null) return;
            if (!Styles.TryGetValue(__1.def, out var style)
                && (__0.equipment?.Primary is not ThingWithComps first || !Styles.TryGetValue(first.def, out style))) return;
            try { notify.Invoke(null, new[] { __0, style.Comp }); }
            catch (Exception ex) { Log.WarningOnce("[RimKata] Milira back node refresh: " + ex, 1784080432); }
        }

        private static bool Drawn(Pawn pawn, ThingWithComps weapon, PawnRenderFlags flags)
            => RimKataMiliraMotion.Active(pawn, weapon) || drawnInHand(pawn, flags);

        private static void AfterCachePolicy(Pawn __0, bool __1, ref bool __2)
        {
            if (!enabled || __2) return;
            var weapon = RimKataResponseVisualParticipantCache.BodyVisualFor(__0)?.equipmentSecondary;
            if (weapon != null && Styles.ContainsKey(weapon.def)
                && Drawn(__0, weapon, __1 ? PawnRenderFlags.NeverAimWeapon : PawnRenderFlags.None)) __2 = true;
        }

        private sealed class SecondaryWorker : PawnRenderNodeWorker
        {
            public override bool CanDrawNow(PawnRenderNode node, PawnDrawParms parms)
            {
                if (parms.Statue || !base.CanDrawNow(node, parms)) return false;
                var weapon = nodeWeapon(node);
                return weapon != null && !weapon.Destroyed
                    && RimKataResponseVisualParticipantCache.BodyVisualFor(parms.pawn)?.equipmentSecondary == weapon
                    && (parms.Portrait ? Styles.TryGetValue(weapon.def, out var style) && style.Portrait : !parms.pawn.Dead);
            }

            protected override Graphic GetGraphic(PawnRenderNode node, PawnDrawParms parms)
                => !parms.Portrait && node.Graphics.Count > 1 && Drawn(parms.pawn, nodeWeapon(node), parms.flags)
                    ? node.Graphics[1] : base.GetGraphic(node, parms);

            public override float LayerFor(PawnRenderNode node, PawnDrawParms parms)
                => base.LayerFor(node, parms) - 1f;

            public override Vector3 OffsetFor(PawnRenderNode node, PawnDrawParms parms, out Vector3 pivot)
            {
                var offset = base.OffsetFor(node, parms, out pivot);
                // East and west use the same mirrored side texture. Leave room for the first scabbard.
                if (parms.facing.IsHorizontal && parms.pawn.equipment?.Primary is ThingWithComps first
                    && Styles.ContainsKey(first.def))
                    offset.x += (parms.facing == Rot4.East ? -0.06f : 0.06f) * node.Props.drawSize.x;
                return offset;
            }
        }
    }
}
