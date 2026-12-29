using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    // SQUISHY owns motion generation, sampling and the pawn's body/hit layers.
    // Only weapon action history and equipment sampling have separate ownership here.
    internal static class RimKataSquishyMeleeCompat
    {
        private static bool enabled;
        private static readonly ConditionalWeakTable<Pawn, PawnPlayback> playbacks =
            new ConditionalWeakTable<Pawn, PawnPlayback>();
        [ThreadStatic] private static AttackScope attack;

        private sealed class WeaponPlayback
        {
            internal object chain, chainKey;
            internal readonly IList actions = RimKataSquishyMeleeApi.NewActions();
            internal bool failed;
        }

        private sealed class PawnPlayback
        {
            internal Map map;
            internal ThingWithComps primary, secondary;
            internal WeaponPlayback primaryPlayback, secondaryPlayback;

            internal WeaponPlayback For(Pawn pawn, ThingWithComps weapon, ThingWithComps secondaryWeapon)
            {
                ThingWithComps primaryWeapon = pawn.equipment.Primary;
                if (map != pawn.Map)
                {
                    primaryPlayback = secondaryPlayback = null;
                    primary = secondary = null;
                    map = pawn.Map;
                }
                // A slot exchange keeps the real weapon's history; a replacement does not inherit it.
                WeaponPlayback p = primaryWeapon == primary ? primaryPlayback
                    : primaryWeapon == secondary ? secondaryPlayback : null;
                WeaponPlayback s = secondaryWeapon == secondary ? secondaryPlayback
                    : secondaryWeapon == primary ? primaryPlayback : null;
                primary = primaryWeapon;
                secondary = secondaryWeapon;
                primaryPlayback = p;
                secondaryPlayback = s;
                if (weapon == primary) return primaryPlayback ?? (primaryPlayback = new WeaponPlayback());
                return secondaryPlayback ?? (secondaryPlayback = new WeaponPlayback());
            }
        }

        private sealed class AttackScope
        {
            internal AttackScope previous, nativeParent;
            internal Pawn pawn;
            internal ThingWithComps weapon;
            internal WeaponPlayback playback;
            internal object previousChain;
            internal object[] previousTrack;
            internal bool locked, chainEntered, entered, ended;
        }

        private struct DrawScope
        {
            internal Pawn pawn;
            internal ThingWithComps weapon;
            internal WeaponPlayback playback;
            internal object previousActions, chainKey, previousChain;
            internal bool locked, entered;
        }

        internal static void Apply(Harmony harmony)
        {
            if (enabled) return;
            Type owner = RimKataActiveModTypes.Find("SquishyMelee.Patch_Verb_MeleeAttack");
            if (owner == null) return;
            const string part = "SquishyMeleePlayback";
            RimKataCompatibilityCatalog.Expect("SquishyMelee", owner, "SQUISHY Melee", part);
            var installed = new List<KeyValuePair<MethodBase, MethodInfo>>();
            try
            {
                RimKataSquishyMeleeApi.Bind(owner, RimKataActiveModTypes.Find("SquishyMelee.MotionEngine"));
                Install(harmony, installed, AccessTools.DeclaredMethod(typeof(Verb_MeleeAttack), "TryCastShot"),
                    nameof(BeforeAttack), null, nameof(AfterAttack));
                Install(harmony, installed, RimKataSquishyMeleeApi.PlayLocked,
                    nameof(BeforePlay), nameof(AfterPlay), null);
                Install(harmony, installed, RimKataSquishyMeleeApi.IsWeaponMotionActive,
                    null, nameof(AfterMotionActive), null);
                Install(harmony, installed, AccessTools.Method(typeof(PawnRenderUtility),
                    nameof(PawnRenderUtility.DrawEquipmentAiming), new[] { typeof(Thing), typeof(Vector3), typeof(float) }),
                    nameof(BeforeDraw), null, nameof(AfterDraw), Priority.First - 10);
                Install(harmony, installed, AccessTools.Method(typeof(RimKataWeaponSlotUtility),
                    nameof(RimKataWeaponSlotUtility.NotifyEquipmentChanged)), null, nameof(EquipmentChanged), null);
                Install(harmony, installed, AccessTools.Method(typeof(RimKataEligibilityCache),
                    nameof(RimKataEligibilityCache.NotifyPawnDespawned)), null, nameof(PawnDespawned), null);
                enabled = true;
                RimKataCompatibilityCatalog.Set("SquishyMelee", part);
            }
            catch (Exception exception)
            {
                // Remove only this attempt's hooks; never unpatch other RimKata compatibility work.
                for (int i = installed.Count - 1; i >= 0; --i)
                {
                    try { harmony.Unpatch(installed[i].Key, installed[i].Value); }
                    catch (Exception cleanup) { Log.Message("[RimKata] SQUISHY Melee hook cleanup failed: " + cleanup); }
                }
                Log.Warning("[RimKata] SQUISHY Melee weapon animation integration could not be installed. " + exception);
            }
        }

        private static void Install(Harmony harmony, List<KeyValuePair<MethodBase, MethodInfo>> installed,
            MethodBase target, string prefix, string postfix, string finalizer, int priority = Priority.First)
        {
            if (target == null) throw new MissingMethodException("SQUISHY Melee integration target is missing.");
            HarmonyMethod before = Hook(prefix, priority), after = Hook(postfix, Priority.Last),
                finish = Hook(finalizer, Priority.Last);
            foreach (HarmonyMethod hook in new[] { before, after, finish })
                if (hook != null) installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, hook.method));
            RimKataStartupPatches.Patch(harmony, target, before, after, finalizer: finish);
        }

        private static HarmonyMethod Hook(string name, int priority)
            => name == null ? null : new HarmonyMethod(typeof(RimKataSquishyMeleeCompat), name) { priority = priority };

        private static bool IsWeapon(Pawn pawn, ThingWithComps weapon, out ThingWithComps secondary)
        {
            secondary = null;
            return pawn != null && pawn.Spawned && !pawn.Dead && weapon != null && !weapon.Destroyed
                && RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out secondary)
                && (weapon == pawn.equipment?.Primary || weapon == secondary)
                && weapon.ParentHolder == pawn.equipment;
        }

        private static WeaponPlayback Playback(Pawn pawn, ThingWithComps weapon, ThingWithComps secondary)
            => playbacks.GetValue(pawn, _ => new PawnPlayback()).For(pawn, weapon, secondary);

        private static void BeforeAttack(Verb_MeleeAttack __instance, bool __runOriginal, out AttackScope __state)
        {
            __state = null;
            if (!enabled) return;
            Pawn pawn = __instance?.CasterPawn;
            ThingWithComps weapon = __instance?.EquipmentSource;
            bool owns = IsWeapon(pawn, weapon, out ThingWithComps secondary) && __runOriginal;
            if (!owns && attack == null) return;
            var scope = new AttackScope { previous = attack, pawn = pawn, weapon = weapon };
            __state = scope;
            attack = scope;
            scope.entered = true;
            try
            {
                Monitor.Enter(RimKataSquishyMeleeApi.Sync, ref scope.locked);
                // Even a nested unarmed/nonparticipant attack must not overwrite the outer SQ scratch state.
                if (scope.previous != null || RimKataSquishyMeleeApi.HasTrack())
                    scope.previousTrack = RimKataSquishyMeleeApi.SaveTrack();
                if (owns)
                {
                    scope.playback = Playback(pawn, weapon, secondary);
                    if (!scope.playback.failed)
                    {
                        scope.previousChain = RimKataSquishyMeleeApi.Chains[pawn.thingIDNumber];
                        scope.chainEntered = true;
                        RestoreEntry(RimKataSquishyMeleeApi.Chains, pawn.thingIDNumber, scope.playback.chain);
                    }
                }
                if (!scope.chainEntered && pawn != null)
                {
                    // A nested unarmed/native attack must see the pawn history, not an outer weapon's history.
                    for (AttackScope parent = scope.previous; parent != null; parent = parent.previous)
                    {
                        if (parent.pawn != pawn) continue;
                        if (parent.nativeParent != null) break; // Already inside a restored common-history boundary.
                        if (parent.chainEntered) scope.nativeParent = parent;
                    }
                    if (scope.nativeParent != null)
                    {
                        scope.previousChain = RimKataSquishyMeleeApi.Chains[pawn.thingIDNumber];
                        scope.chainEntered = true;
                        RestoreEntry(RimKataSquishyMeleeApi.Chains, pawn.thingIDNumber, scope.nativeParent.previousChain);
                    }
                }
            }
            catch (Exception exception)
            {
                Fail(scope.playback, pawn, weapon, exception);
                // Keep the nested boundary until its finalizer, even when its separate playback failed.
            }
        }

        private static Exception AfterAttack(Exception __exception, AttackScope __state)
        {
            EndAttack(__state, __exception == null);
            return __exception;
        }

        private static void EndAttack(AttackScope scope, bool completed)
        {
            if (scope == null || scope.ended) return;
            scope.ended = true;
            try
            {
                if (scope.chainEntered)
                {
                    if (completed)
                    {
                        if (scope.nativeParent != null)
                            scope.nativeParent.previousChain = RimKataSquishyMeleeApi.Chains[scope.pawn.thingIDNumber];
                        else if (scope.playback?.failed == false)
                            scope.playback.chain = RimKataSquishyMeleeApi.Chains[scope.pawn.thingIDNumber];
                    }
                    RestoreEntry(RimKataSquishyMeleeApi.Chains, scope.pawn.thingIDNumber, scope.previousChain);
                }
            }
            catch (Exception exception) { Fail(scope.playback, scope.pawn, scope.weapon, exception); }
            finally
            {
                try
                {
                    if (scope.previousTrack != null) RimKataSquishyMeleeApi.RestoreTrack(scope.previousTrack);
                }
                catch (Exception exception) { Fail(scope.playback, scope.pawn, scope.weapon, exception); }
                finally
                {
                    if (scope.entered) attack = scope.previous;
                    if (scope.locked) Monitor.Exit(RimKataSquishyMeleeApi.Sync);
                }
            }
        }

        // SQUISHY checks the pawn-wide action dictionary before continuing a chain.
        // An active swing in the other hand must not keep an expired chain alive.
        private static void AfterMotionActive(Pawn __0, ref bool __result, bool __runOriginal)
        {
            AttackScope scope = attack;
            if (!__runOriginal || scope?.chainEntered != true || scope.playback?.failed != false
                || scope.pawn != __0 || Current.Game == null) return;
            try
            {
                IList actions = scope.playback.actions;
                int now = Find.TickManager.TicksGame;
                for (int i = actions.Count - 1; i >= 0; --i)
                {
                    if (RimKataSquishyMeleeApi.Over(actions[i], now)) continue;
                    __result = true;
                    return;
                }
                __result = false;
            }
            catch (Exception exception) { Fail(scope.playback, scope.pawn, scope.weapon, exception); }
        }

        private static void BeforePlay(Pawn __0, object __2, out object __state)
        {
            __state = null;
            if (!CanCapture(__0, __2)) return;
            IList original = RimKataSquishyMeleeApi.Actions[__0] as IList;
            if (original?.Count > 0) __state = original[original.Count - 1];
        }

        private static bool CanCapture(Pawn pawn, object layer)
            => enabled && attack?.chainEntered == true && attack.playback?.failed == false && pawn == attack.pawn
                && Convert.ToInt32(layer) == 0;

        private static void AfterPlay(Pawn __0, object __1, object __2, bool __6, object __state, bool __runOriginal)
        {
            if (!__runOriginal || !CanCapture(__0, __2)) return;
            try
            {
                IList original = RimKataSquishyMeleeApi.Actions[__0] as IList;
                if (original == null || original.Count == 0) return;
                object added = original[original.Count - 1];
                if (ReferenceEquals(added, __state) || !ReferenceEquals(RimKataSquishyMeleeApi.ActiveAnimation(added), __1)) return;
                // Native body actions remain native. Mutable playback state must never be shared with them.
                IList own = attack.playback.actions;
                object copy = RimKataSquishyMeleeApi.CloneActive(added);
                int start = RimKataSquishyMeleeApi.ActiveStart(copy);
                int now = Find.TickManager.TicksGame;
                for (int i = own.Count - 1; i >= 0; --i)
                {
                    if (RimKataSquishyMeleeApi.Over(own[i], now)) own.RemoveAt(i);
                    else RimKataSquishyMeleeApi.Supersede(own[i], start, __6);
                }
                if (own.Count >= RimKataSquishyMeleeApi.MaxActions) own.RemoveAt(0);
                own.Add(copy);
            }
            catch (Exception exception) { Fail(attack.playback, attack.pawn, attack.weapon, exception); }
        }

        private static void BeforeDraw(Thing eq, bool __runOriginal, out DrawScope __state)
        {
            __state = default;
            if (!enabled || !__runOriginal) return;
            ref readonly RimKataGunReadyDrawContext context = ref RimKataGunReadyDrawUtility.Current;
            // A lone primary in a native busy stance has no active gun-ready pair, but is still a participant.
            if (!context.scoped || context.portrait || context.scopePawn == null
                || !RimKataWorldRenderContext.HasEquipmentParticipant) return;
            Pawn pawn = context.scopePawn;
            var body = RimKataWorldRenderContext.BodyFor(pawn);
            if (body?.registeredQualified != true || eq == null
                || (eq != body.equipmentPrimary && eq != body.equipmentSecondary)
                || (eq != pawn.equipment?.Primary && eq != body.equipmentSecondary)
                || eq.ParentHolder != pawn.equipment) return;
            ThingWithComps secondary = body.equipmentSecondary;
            __state.pawn = pawn;
            __state.weapon = (ThingWithComps)eq;
            try
            {
                Monitor.Enter(RimKataSquishyMeleeApi.Sync, ref __state.locked);
                if (!playbacks.TryGetValue(pawn, out _)
                    && RimKataSquishyMeleeApi.Actions[pawn] == null)
                {
                    EndDraw(ref __state);
                    return;
                }
                __state.playback = Playback(pawn, (ThingWithComps)eq, secondary);
                if (__state.playback.failed)
                {
                    EndDraw(ref __state);
                    return;
                }
                __state.previousActions = RimKataSquishyMeleeApi.Actions[pawn];
                __state.entered = true;
                // SpearOverarmWeight reads the chain again when sampling the weapon angle.
                if (RimKataSquishyMeleeApi.DrawUsesChain
                    && (__state.playback.actions.Count > 0 || __state.previousActions != null))
                {
                    object key = __state.playback.chainKey ??= pawn.thingIDNumber;
                    __state.previousChain = RimKataSquishyMeleeApi.Chains[key];
                    __state.chainKey = key;
                    RestoreEntry(RimKataSquishyMeleeApi.Chains, key, __state.playback.chain);
                }
                // Native IsAnimating tests key presence, so an idle weapon must have no action entry.
                // The same scope covers SQUISHY's TryGetFrameBack calls used by smear trails.
                RestoreEntry(RimKataSquishyMeleeApi.Actions, pawn,
                    __state.playback.actions.Count == 0 ? null : __state.playback.actions);
            }
            catch (Exception exception)
            {
                Fail(__state.playback, pawn, __state.weapon, exception);
                EndDraw(ref __state);
            }
        }

        private static Exception AfterDraw(Exception __exception, ref DrawScope __state)
        {
            EndDraw(ref __state);
            return __exception;
        }

        private static void EndDraw(ref DrawScope scope)
        {
            try
            {
                try
                {
                    if (scope.entered) RestoreEntry(RimKataSquishyMeleeApi.Actions, scope.pawn, scope.previousActions);
                }
                finally
                {
                    if (scope.chainKey != null)
                        RestoreEntry(RimKataSquishyMeleeApi.Chains, scope.chainKey, scope.previousChain);
                }
            }
            catch (Exception exception) { Fail(scope.playback, scope.pawn, scope.weapon, exception); }
            finally
            {
                scope.entered = false;
                scope.chainKey = null;
                if (scope.locked) Monitor.Exit(RimKataSquishyMeleeApi.Sync);
                scope.locked = false;
            }
        }

        private static void RestoreEntry(IDictionary dictionary, object key, object value)
        {
            if (value == null) dictionary.Remove(key);
            else dictionary[key] = value;
        }

        private static void EquipmentChanged(Pawn pawn, ThingWithComps changedEquipment)
        {
            if (!enabled || pawn == null || changedEquipment == null) return;
            lock (RimKataSquishyMeleeApi.Sync)
            {
                if (!playbacks.TryGetValue(pawn, out PawnPlayback state)) return;
                if (state.primary == changedEquipment) state.primaryPlayback = null;
                if (state.secondary == changedEquipment) state.secondaryPlayback = null;
            }
        }

        private static void PawnDespawned(Pawn pawn)
        {
            if (enabled && pawn != null) playbacks.Remove(pawn);
        }

        private static void Fail(WeaponPlayback state, Pawn pawn, ThingWithComps weapon, Exception exception)
        {
            if (state == null || state.failed) return;
            state.failed = true;
            state.actions.Clear();
            state.chain = null;
            Log.Message("[RimKata] SQUISHY Melee separate weapon playback unavailable for pawn "
                + pawn?.thingIDNumber + ", weapon " + weapon?.def?.defName + ": " + exception);
        }
    }
}
