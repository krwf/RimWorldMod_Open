using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    // The original SS comp remains the primary memory. This companion owns only
    // secondary choices; it never enters AllComps or SS's static pawn comp cache.
    internal static class RimKataSimpleSidearmsSecondary
    {
        private delegate bool CanUse(ThingWithComps weapon, Pawn pawn, out string reason);
        private sealed class State
        {
            internal ThingComp memory;
            internal List<ThingWithComps> weapons = new List<ThingWithComps>();
            internal bool registering;
            internal bool releasing;
            internal int primaryReplacementDepth;
            internal bool used;
        }

        private sealed class Context : IDisposable
        {
            internal Pawn pawn;
            internal Context previous;
            public void Dispose() { current = previous; }
        }

        private static readonly ConditionalWeakTable<Pawn, State> States = new ConditionalWeakTable<Pawn, State>();
        [ThreadStatic] private static Context current;
        private static Func<ThingComp> createMemory;
        private static Func<ThingComp, IList> remembered;
        private static Func<object, ThingDef> pairDef, pairStuff;
        private static Action<ThingComp, Thing> addMemory;
        private static Action<ThingComp, Thing, bool> dropMemory;
        private static Action<Pawn> fumble;
        private static CanUse canUse;
        private static Func<bool> allowBlocked, playSounds;
        private static bool installed, active;

        internal static bool Apply(Type memory, Type assignment)
        {
            if (installed) return true;
            try
            {
                createMemory = Expression.Lambda<Func<ThingComp>>(Expression.Convert(
                    Expression.New(memory.GetConstructor(Type.EmptyTypes)), typeof(ThingComp))).Compile();
                var comp = Expression.Parameter(typeof(ThingComp), "memory");
                var value = Expression.Convert(comp, memory);
                FieldInfo field = AccessTools.Field(memory, "rememberedWeapons");
                remembered = Expression.Lambda<Func<ThingComp, IList>>(Expression.Convert(
                    Expression.Field(value, field), typeof(IList)), comp).Compile();
                Type pair = field.FieldType.GetGenericArguments()[0];
                var boxed = Expression.Parameter(typeof(object), "pair");
                pairDef = Expression.Lambda<Func<object, ThingDef>>(Expression.Field(
                    Expression.Convert(boxed, pair), "thing"), boxed).Compile();
                pairStuff = Expression.Lambda<Func<object, ThingDef>>(Expression.Field(
                    Expression.Convert(boxed, pair), "stuff"), boxed).Compile();
                var thing = Expression.Parameter(typeof(Thing), "thing");
                addMemory = Expression.Lambda<Action<ThingComp, Thing>>(Expression.Call(value,
                    AccessTools.Method(memory, "InformOfAddedSidearm", new[] { typeof(Thing) }), thing), comp, thing).Compile();
                var intentional = Expression.Parameter(typeof(bool), "intentional");
                dropMemory = Expression.Lambda<Action<ThingComp, Thing, bool>>(Expression.Call(value,
                    AccessTools.Method(memory, "InformOfDroppedSidearm", new[] { typeof(Thing), typeof(bool) }),
                    thing, intentional), comp, thing, intentional).Compile();
                fumble = (Action<Pawn>)Delegate.CreateDelegate(typeof(Action<Pawn>),
                    AccessTools.DeclaredMethod(assignment, "DoFumbleMote", new[] { typeof(Pawn) }));
                Type mod = memory.Assembly.GetType("PeteTimesSix.SimpleSidearms.SimpleSidearms", true);
                MethodInfo settings = AccessTools.PropertyGetter(mod, "Settings");
                allowBlocked = Expression.Lambda<Func<bool>>(Expression.Field(Expression.Call(settings), "AllowBlockedWeaponUse")).Compile();
                playSounds = Expression.Lambda<Func<bool>>(Expression.Field(Expression.Call(settings), "PlaySounds")).Compile();
                Type stats = memory.Assembly.GetType("PeteTimesSix.SimpleSidearms.Utilities.StatCalculator", true);
                canUse = (CanUse)Delegate.CreateDelegate(typeof(CanUse), AccessTools.Method(stats, "canUseSidearmInstance",
                    new[] { typeof(ThingWithComps), typeof(Pawn), typeof(string).MakeByRefType() }));
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                Log.Warning("[RimKata] Simple Sidearms secondary memory was not prepared. " + exception);
                return false;
            }
        }

        internal static void SetActive(bool value) => active = value && installed;

        internal static bool Available(Pawn pawn)
            => active && pawn?.RaceProps?.Humanlike == true && !pawn.Dead
                && pawn.equipment != null && pawn.inventory != null
                && RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)
                && RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.SecondaryWeapon);

        internal static bool HasDisallowedPrimary(Pawn pawn)
        {
            ThingWithComps primary = pawn?.equipment?.Primary;
            if (!active || primary == null || RimKataEquipmentUtility.IsWeaponEnabled(primary.def)) return false;
            if (States.TryGetValue(pawn, out State state) && state.primaryReplacementDepth > 0) return false;
            RimKataSecondaryWeaponRegistry registry = RimKataSecondaryWeaponRegistry.CurrentRegistry;
            // Removing a primary can briefly promote its offhand before the replacement arrives.
            return registry?.GetRegistered(pawn) != primary
                && registry?.HasPendingPrimaryReplacement(pawn) != true
                && !Patch_PawnEquipmentTracker_RimKataMakeRoom.HasPendingReplacement(pawn.equipment, primary);
        }

        internal static bool CanRegister(Pawn pawn) => Available(pawn) && !HasDisallowedPrimary(pawn);

        internal static bool BeginPrimaryReplacement(Pawn pawn)
        {
            if (!active || pawn == null || !States.TryGetValue(pawn, out State state)) return false;
            state.primaryReplacementDepth++;
            return true;
        }

        internal static void EndPrimaryReplacement(Pawn pawn, ThingWithComps incoming,
            ThingWithComps secondary, bool entered)
        {
            if (entered && States.TryGetValue(pawn, out State state)) state.primaryReplacementDepth--;
            if (pawn?.equipment?.Primary == incoming) ReleaseIfPrimaryDisallowed(pawn, secondary);
        }

        internal static bool InContext(Pawn pawn) => pawn != null && current?.pawn == pawn;
        internal static IDisposable Enter(Pawn pawn)
        {
            var next = new Context { pawn = pawn, previous = current };
            current = next;
            return next;
        }

        internal static ThingComp Memory(Pawn pawn, bool create = true)
        {
            if (!installed || pawn == null) return null;
            if (States.TryGetValue(pawn, out State state)) return state.memory;
            if (!create) return null;
            state = new State { memory = createMemory() };
            state.memory.parent = pawn;
            States.Add(pawn, state);
            return state.memory;
        }

        internal static bool IsSecondaryMemory(ThingComp memory)
            => memory?.parent is Pawn pawn && States.TryGetValue(pawn, out State state)
                && ReferenceEquals(state.memory, memory);

        internal static ThingWithComps Primary(Pawn_EquipmentTracker tracker)
            => tracker != null && InContext(tracker.pawn)
                ? RimKataWeaponSlotUtility.SecondaryWeaponWithVerifiedAccess(tracker.pawn) : tracker?.Primary;

        internal static bool HasReservations(Pawn pawn)
            => installed && pawn != null && (States.TryGetValue(pawn, out State state)
                && (state.weapons.Count != 0 || remembered(state.memory)?.Count > 0) || RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out var weapon)
                && weapon != null);

        internal static bool IsReserved(Pawn pawn, Thing weapon)
        {
            if (!active || pawn == null || weapon == null || weapon.Destroyed
                || weapon == pawn.equipment?.Primary) return false;
            if (weapon.holdingOwner != null && weapon.holdingOwner != pawn.inventory?.innerContainer
                && weapon.holdingOwner != pawn.equipment?.GetDirectlyHeldThings()) return false;
            return States.TryGetValue(pawn, out State state) && state.weapons.Contains(weapon as ThingWithComps)
                || RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out var secondary) && secondary == weapon;
        }

        private static bool Carried(Pawn pawn, ThingWithComps weapon)
            => weapon != null && !weapon.Destroyed && !weapon.Spawned
                && (weapon.holdingOwner == pawn.inventory?.innerContainer
                    || weapon == RimKataWeaponSlotUtility.SecondaryWeaponWithVerifiedAccess(pawn));

        internal static List<ThingWithComps> CarriedWeapons(Pawn pawn)
        {
            var result = new List<ThingWithComps>();
            if (pawn?.equipment == null || pawn.inventory == null) return result;
            ThingWithComps secondary = RimKataWeaponSlotUtility.SecondaryWeaponWithVerifiedAccess(pawn);
            if (secondary != null) result.Add(secondary);
            if (States.TryGetValue(pawn, out State state))
                foreach (ThingWithComps weapon in state.weapons)
                    if (weapon != secondary && weapon != pawn.equipment.Primary && Carried(pawn, weapon)) result.Add(weapon);
            return result;
        }

        internal static IEnumerable<ThingWithComps> FilterWeapons(Pawn pawn, IEnumerable<ThingWithComps> source)
        {
            bool secondary = InContext(pawn);
            foreach (ThingWithComps weapon in source)
                if (secondary ? IsReserved(pawn, weapon) && Carried(pawn, weapon) : !IsReserved(pawn, weapon))
                    yield return weapon;
        }

        // Called from simulation equipment/selection boundaries, never as a GUI side effect.
        internal static void SyncEquipment(Pawn pawn)
        {
            if (ReleaseIfPrimaryDisallowed(pawn)) return;
            if (!Available(pawn)) return;
            if (RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out ThingWithComps secondary)
                && secondary != null && secondary.ParentHolder == pawn.equipment) Register(pawn, secondary);
        }

        internal static void Register(Pawn pawn, ThingWithComps weapon)
        {
            if (!installed || pawn == null || weapon == null || weapon.Destroyed || weapon == pawn.equipment?.Primary) return;
            Memory(pawn);
            State state = States.GetValue(pawn, _ => throw new InvalidOperationException());
            state.used = true;
            if (state.registering || state.weapons.Contains(weapon)) return;
            state.registering = true;
            try
            {
                int count = MemoryCount(state, weapon.def, weapon.Stuff), existing = 0, missing = -1;
                for (int i = 0; i < state.weapons.Count; i++)
                {
                    ThingWithComps old = state.weapons[i];
                    if (old?.def != weapon.def || old.Stuff != weapon.Stuff) continue;
                    existing++;
                    if (!Carried(pawn, old)) missing = i;
                }
                // A native retrieval fulfils an existing missing copy. A new pickup
                // has already increased SS's count and instead creates a new reservation.
                if (missing >= 0 && count <= existing) state.weapons[missing] = weapon;
                else
                {
                    state.weapons.Add(weapon);
                    if (count < existing + 1) addMemory(state.memory, weapon);
                }
            }
            finally { state.registering = false; }
        }

        internal static void Forget(Pawn pawn, Thing weapon)
        {
            if (pawn != null && States.TryGetValue(pawn, out State state)) state.weapons.Remove(weapon as ThingWithComps);
        }

        internal static void ReleaseIfDisabled(Pawn pawn, ThingWithComps removed)
        {
            if (ReleaseIfPrimaryDisallowed(pawn, removed)) return;
            if (!active || pawn == null || !States.TryGetValue(pawn, out _)) return;
            RimKataSettings settings = RimKataTargetAccess.SettingsFor(pawn);
            if (settings?.secondaryWeaponEnabled != false) return;
            // A configured AND rule replaces the hidden checkbox. Losing that
            // condition temporarily is not a request to discard the loadout.
            if (settings.featureActivationRules != null)
                foreach (RimKataFeatureActivationRule rule in settings.featureActivationRules)
                    if (rule?.feature == RimKataCombatFeature.SecondaryWeapon && rule.SelectedCount > 0) return;
            ReleaseReservations(pawn, removed);
        }

        internal static bool ReleaseIfPrimaryDisallowed(Pawn pawn, ThingWithComps removed = null)
        {
            if (!active || pawn?.Spawned != true || pawn.inventory?.innerContainer == null
                || !States.TryGetValue(pawn, out State state) || !HasDisallowedPrimary(pawn)) return false;
            if (state.releasing) return true;
            state.releasing = true;
            try
            {
                ThingWithComps held = RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn);
                if (held != null && held != pawn.equipment.Primary && held.ParentHolder == pawn.equipment)
                {
                    try { RimKataWeaponSlotUtility.RemoveInvalidSecondary(pawn, held, forbidDropped: true); }
                    catch (Exception exception)
                    {
                        Log.Warning("[RimKata] Could not release a secondary weapon for "
                            + pawn.GetUniqueLoadID() + ": " + held.GetUniqueLoadID() + ". " + exception);
                    }
                    if (held.Spawned && held.holdingOwner == null) removed = held;
                }
                // Failure to drop one item must not erase its memory or block the other reservations.
                ReleaseReservations(pawn, removed?.Spawned == true && removed.holdingOwner == null ? removed : null,
                    allowHeld: true);
            }
            finally { state.releasing = false; }
            return true;
        }

        private static void ReleaseReservations(Pawn pawn, ThingWithComps removed, bool allowHeld = false)
        {
            if (!active || pawn?.Spawned != true || pawn.inventory?.innerContainer == null
                || !States.TryGetValue(pawn, out State state)) return;
            if (removed != null && (!removed.Spawned || removed.holdingOwner != null)) return;
            ThingWithComps held = RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn);
            if (!allowHeld && held != null && held.ParentHolder == pawn.equipment) return;

            if (removed != null) ForgetReleased(pawn, state, removed);
            // Snapshot only this pawn's existing reservations at the completed
            // release boundary; native memory callbacks may shrink the list.
            foreach (ThingWithComps weapon in state.weapons.ToArray())
            {
                if (weapon == null || weapon.Destroyed || weapon.Spawned
                    || weapon == pawn.equipment?.Primary
                    || weapon.holdingOwner != pawn.inventory.innerContainer) continue;
                try
                {
                    if (pawn.inventory.innerContainer.TryDrop(weapon, pawn.Position, pawn.Map,
                        ThingPlaceMode.Near, out Thing dropped) && dropped?.Spawned == true
                        && weapon.holdingOwner != pawn.inventory.innerContainer)
                        ForgetReleased(pawn, state, weapon);
                }
                catch (Exception exception)
                {
                    Log.Warning("[RimKata] Could not release a secondary sidearm for "
                        + pawn.GetUniqueLoadID() + ": " + weapon.GetUniqueLoadID() + ". " + exception);
                }
            }
        }

        private static void ForgetReleased(Pawn pawn, State state, ThingWithComps weapon)
        {
            // SS may already have forgotten the equipped copy before dropping it.
            // Never consume another identical reserve's memory a second time.
            if (!state.weapons.Remove(weapon)) return;
            try { using (Enter(pawn)) dropMemory(state.memory, weapon, true); }
            catch (Exception exception)
            {
                Log.Warning("[RimKata] Could not forget a released secondary sidearm for "
                    + pawn.GetUniqueLoadID() + ": " + weapon.GetUniqueLoadID() + ". " + exception);
            }
        }

        internal static void MarkUsed(Pawn pawn)
        {
            if (Memory(pawn) != null && States.TryGetValue(pawn, out State state)) state.used = true;
        }

        internal static void ReconcileMemory(Pawn pawn)
        {
            if (pawn == null || !States.TryGetValue(pawn, out State state) || state.registering) return;
            for (int i = state.weapons.Count - 1; i >= 0; i--)
            {
                ThingWithComps weapon = state.weapons[i];
                if (weapon == null) { state.weapons.RemoveAt(i); continue; }
                int earlier = 0;
                for (int j = 0; j < i; j++)
                    if (state.weapons[j]?.def == weapon.def && state.weapons[j].Stuff == weapon.Stuff) earlier++;
                if (earlier >= MemoryCount(state, weapon.def, weapon.Stuff)) state.weapons.RemoveAt(i);
            }
        }

        private static int MemoryCount(State state, ThingDef def, ThingDef stuff)
        {
            int count = 0;
            IList list = remembered(state.memory);
            if (list != null)
                foreach (object pair in list)
                    if (pair != null && pairDef(pair) == def && pairStuff(pair) == stuff) count++;
            return count;
        }

        internal static bool Equip(Pawn pawn, ThingWithComps weapon, bool drop, bool intentional)
        {
            if (!Available(pawn) || pawn.Downed || !pawn.Spawned) return false;
            ThingWithComps previous = RimKataWeaponSlotUtility.SecondaryWeaponWithVerifiedAccess(pawn);
            if (weapon == previous) return true;
            if (weapon != null && (weapon.holdingOwner != pawn.inventory.innerContainer
                || RimKataSidearmInventoryEquip.EquipFailureReason(pawn, weapon) != null
                || (!allowBlocked() && !canUse(weapon, pawn, out _)))) return false;
            if (weapon == null)
            {
                if (previous == null) return true;
                bool removed = drop
                    ? pawn.equipment.TryDropEquipment(previous, out _, pawn.Position, false)
                    : pawn.inventory.innerContainer.TryAddOrTransfer(previous, false);
                if (removed && drop) Dropped(pawn, previous, intentional);
                return removed;
            }
            ThingWithComps accepted;
            if (drop)
            {
                // The ordinary secondary transaction owns validation, drop and rollback.
                accepted = weapon.stackCount > 1 ? weapon.SplitOff(1) as ThingWithComps : weapon;
                bool equipped = false;
                try { equipped = RimKataWeaponSlotUtility.TryEquipSecondary(pawn, accepted); }
                finally
                {
                    if (!equipped && accepted != weapon)
                        RimKataEquipmentRecovery.Restore(pawn, accepted, pawn.inventory.innerContainer);
                }
                if (!equipped) return false;
                if (previous != null && previous.Spawned) Dropped(pawn, previous, intentional);
                if (playSounds() && accepted.def.soundInteract != null)
                    Verse.Sound.SoundStarter.PlayOneShot(accepted.def.soundInteract, new TargetInfo(pawn.Position, pawn.Map));
            }
            else accepted = RimKataSidearmInventoryEquip.EquipFromInventory(pawn, weapon, playSounds());
            if (accepted == null || accepted != RimKataWeaponSlotUtility.SecondaryWeaponWithVerifiedAccess(pawn)) return false;
            Register(pawn, accepted);
            return true;
        }

        private static void Dropped(Pawn pawn, ThingWithComps weapon, bool intentional)
        {
            if (!intentional) fumble(pawn);
            dropMemory(Memory(pawn), weapon, intentional);
            if (intentional) Forget(pawn, weapon);
        }

        internal static void Expose(ThingComp original)
        {
            if (!installed || original?.parent is not Pawn pawn || IsSecondaryMemory(original)) return;
            States.TryGetValue(pawn, out State state);
            bool has = state?.used == true;
            Scribe_Values.Look(ref has, "rimKataSecondarySidearms", false);
            if (!has)
            {
                if (Scribe.mode == LoadSaveMode.LoadingVars) States.Remove(pawn);
                return;
            }
            Memory(pawn);
            state = States.GetValue(pawn, _ => throw new InvalidOperationException());
            state.used = true;
            if (!Scribe.EnterNode("rimKataSecondarySidearmsData")) return;
            try
            {
                state.memory.PostExposeData();
                Scribe_Collections.Look(ref state.weapons, "weapons", LookMode.Reference);
                if (Scribe.mode == LoadSaveMode.PostLoadInit)
                {
                    if (state.weapons == null) state.weapons = new List<ThingWithComps>();
                    state.weapons.RemoveAll(w => w == null || w.Destroyed);
                }
            }
            finally { Scribe.ExitNode(); }
        }
    }
}
