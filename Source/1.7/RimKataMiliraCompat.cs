using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    // Ariandel owns the primary action and its hit events. Only an equipped, registered
    // pair needs the secondary slot to be independent of that action's stance and hands.
    internal static class RimKataMiliraCompat
    {
        private const string Id = "MiliraImperium";
        private const string Part = "MiliraImperiumMelee";
        internal static bool Enabled { get; private set; }
        private static Func<ThingDef, bool> includes;
        private static Type clipStance;
        private static Func<PawnRenderNode, bool> isOffHand;

        internal static void Apply(Harmony harmony)
        {
            if (Enabled) return;
            Type owner = RimKataActiveModTypes.Find("MiliraImperium.MiliraClipMeleeRegistration");
            if (owner == null) return;
            RimKataCompatibilityCatalog.Expect(Id, owner, "Milira Faction: Milira Imperium", Part);
            var hooks = new List<(MethodInfo original, MethodInfo patch)>();
            try
            {
                includes = AccessTools.DeclaredMethod(owner, "Includes", new[] { typeof(ThingDef) })
                    .CreateDelegate<Func<ThingDef, bool>>();
                clipStance = RimKataMiliraApi.Require("Melee.Stance_ClipMelee");
                RimKataMiliraApi.Bind();
                // After breach handling, before the ordinary clip prefix can consume this attempt.
                Hook(typeof(Pawn_MeleeVerbs), nameof(Pawn_MeleeVerbs.TryMeleeAttack), nameof(BeforeMelee));
                Hook(RimKataMiliraApi.Require("Melee.ClipMeleeExecution"), "TryContinueOrdinary", nameof(BeforeContinuation));
                Hook(RimKataMiliraApi.Require("Melee.MeleeStrike"), "Credit", nameof(BeforeCredit));
                Hook(typeof(Verb_RimKataFlyingKick), nameof(Verb_RimKataFlyingKick.FullBodyBusy), nameof(AfterBusy), true);
                Hook(typeof(RimKataWeaponSlotUtility), nameof(RimKataWeaponSlotUtility.NotifyEquipmentChanged), nameof(EquipmentChanged), true);
                Hook(typeof(RimKataEligibilityCache), nameof(RimKataEligibilityCache.NotifyPawnDespawned), nameof(Clear), true);
                Enabled = true;
                RimKataMiliraBackCarry.Apply(harmony);
                RimKataMiliraArts.Apply(harmony);
                // Optional visual bindings must never remove the contact handler.
                try
                {
                    Hook(RimKataMiliraApi.Require("Draw.AnimRenderGate"), "OnDrawEquipmentAiming", nameof(BeforeAnimation));
                    if (RimKataMiliraMotion.Bind())
                    {
                        isOffHand = RimKataMiliraApi.OffHandPredicate();
                        Hook(RimKataMiliraApi.Require("Draw.PawnRenderNodeWorker_AnimVisual"), "AppendDrawRequests", nameof(BeforeHands));
                    }
                }
                catch (Exception error)
                {
                    Log.Warning("[RimKata] Milira secondary visual integration incomplete: " + error);
                }
                RimKataCompatibilityCatalog.Set(Id, Part);
            }
            catch (Exception error)
            {
                Enabled = false;
                for (int i = hooks.Count - 1; i >= 0; i--)
                {
                    try { harmony.Unpatch(hooks[i].original, hooks[i].patch); }
                    catch (Exception cleanup) { Log.Message("[RimKata] Milira hook cleanup: " + cleanup); }
                }
                Log.Warning("[RimKata] Milira Imperium melee integration unavailable: " + error);
            }

            void Hook(Type type, string name, string handler, bool postfix = false)
            {
                MethodInfo original = AccessTools.DeclaredMethod(type, name)
                    ?? throw new MissingMethodException(type.FullName, name);
                var hook = new HarmonyMethod(typeof(RimKataMiliraCompat), handler) { priority = Priority.High };
                hooks.Add((original, hook.method));
                RimKataStartupPatches.Patch(harmony, original, postfix ? null : hook, postfix ? hook : null);
            }
        }

        internal static bool Weapon(ThingWithComps weapon)
            => weapon != null && !weapon.Destroyed && weapon.def.IsMeleeWeapon && includes(weapon.def);

        internal static bool Pair(Pawn pawn, out ThingWithComps secondary)
        {
            // Unrestricted (RK-X) pawns also publish equipment, without requiring
            // a skill/trait entry in the ordinary access-source table.
            secondary = RimKataResponseVisualParticipantCache.BodyVisualFor(pawn)?.equipmentSecondary;
            return pawn?.Spawned == true && !pawn.Dead && !pawn.Downed
                && secondary != null && !secondary.Destroyed && secondary.ParentHolder == pawn.equipment
                && RimKataEquipmentUtility.IsWeaponEnabled(secondary.def)
                && pawn.equipment?.Primary is ThingWithComps primary && primary != secondary;
        }

        private static bool HasCombatPair(Pawn pawn)
        {
            if (!RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)) return false;
            var secondary = RimKataWeaponSlotUtility.SecondaryWeapon(pawn);
            return secondary != null && !secondary.Destroyed && secondary.ParentHolder == pawn.equipment
                && secondary != pawn.equipment?.Primary
                && RimKataWeaponSlotUtility.CanUseSecondarySlot(pawn, accessVerified: true)
                && RimKataWeaponSlotUtility.CanUseOneHandWeapon(pawn, secondary, accessVerified: true);
        }

        private static bool BeforeMelee(Pawn ___pawn, Thing target, ref bool __result)
        {
            if (!Enabled || !Weapon(___pawn?.equipment?.Primary) || !HasCombatPair(___pawn)
                || !RimKataDraftedFireController.TryQueuePhysicalMeleeAttack(___pawn, target)) return true;
            RimKataDraftedFireController.NotifyTargetedByHostile(target as Pawn, ___pawn);
            __result = false;
            return false;
        }

        // The native toil can request the next swing during the same combo window.
        // For our own primary run the next request must pass slot timing and targeting.
        private static bool BeforeContinuation(object __0, ref bool __result)
        {
            if (!Enabled || !RimKataMiliraAttack.Owns(__0)) return true;
            __result = false;
            return false;
        }

        internal static bool PrimaryBusy(Pawn pawn, ThingWithComps weapon)
        {
            if (pawn?.stances?.curStance is not Stance_Busy busy || !clipStance.IsInstanceOfType(busy)
                || busy.verb?.EquipmentSource != weapon || !Weapon(weapon)) return false;
            object run = RimKataMiliraApi.CurrentRun(pawn);
            return run != null && (RimKataMiliraAttack.Owns(run)
                ? !RimKataMiliraApi.CanChain(run) : HasCombatPair(pawn));
        }

        private static bool BeforeCredit(Pawn __0, Pawn __1, Verb_MeleeAttack __2, object __3)
            => !Enabled || __3 != null
                || RimKataNativeAttack.PendingRequest(RimKataFireContext.ActiveVerb)?.CreditMiliraHit(__0, __1, __2) != true;

        // Never make the pawn mobile or replace its stance. Only the exact ordinary
        // off-hand strike issued by our controller may ignore the main clip's busy flag.
        private static void AfterBusy(Pawn_StanceTracker __0, Verb_MeleeAttack __1, ref bool __result)
        {
            if (!Enabled || !__result || __0 == null || !clipStance.IsInstanceOfType(__0.curStance)
                || __0.stunner.Stunned || RimKataFireContext.ActiveVerb != __1) return;
            RimKataNativeAttack attack = RimKataNativeAttack.PendingRequest(__1);
            if (attack?.Executing == true && attack.OwnsSecondaryStrike()
                && attack.reactiveMotion == null && attack.subdueState == null && attack.pawn.stances == __0
                && Weapon(attack.pawn.equipment?.Primary))
                __result = false;
        }

        private static bool BeforeAnimation(Thing __0, ref bool __result)
        {
            if (!Enabled || !RimKataDualWeaponRenderUtility.DrawingSecondary
                || __0?.ParentHolder is not Pawn_EquipmentTracker tracker
                || !Weapon(tracker.Primary) || !Pair(tracker.pawn, out var secondary) || secondary != __0) return true;
            // Permit the actual secondary mesh instead of substituting the snapshot's primary.
            __result = true;
            return false;
        }

        private static bool BeforeHands(PawnRenderNode __0, PawnDrawParms __1)
        {
            if (!Enabled || __1.Portrait || !isOffHand(__0)) return true;
            Pawn pawn = __1.pawn;
            return !Weapon(pawn?.equipment?.Primary) || !Pair(pawn, out _)
                || RimKataMiliraArtVisual.PresentingSecondary(pawn);
        }

        internal static bool DrawSecondary(Pawn pawn, ThingWithComps weapon, Vector3 pivot, Rot4 facing, float altitude)
        {
            if (!Weapon(weapon)
                || !Pair(pawn, out var secondary) || secondary != weapon
                || (!RimKataMiliraArtVisual.PresentingSecondary(pawn)
                    && !RimKataMiliraMotion.TryDraw(pawn, weapon, pivot, facing, altitude))) return false;
            RimKataWeaponRenderProbe.NotifySecondaryDraw(weapon);
            return true;
        }

        private static void EquipmentChanged(Pawn pawn, ThingWithComps changedEquipment, bool removed)
        {
            if (removed && changedEquipment != null) Clear(pawn);
        }

        private static void Clear(Pawn pawn)
        {
            if (!Enabled || pawn == null) return;
            RimKataMiliraMotion.Clear(pawn);
            RimKataMiliraAttack.Clear(pawn);
        }

    }
}
