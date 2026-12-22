using System;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    public static class RimKataEligibility
    {
        // A relation is reusable only during this pawn's refresh, including nested
        // stat/profile queries. Preserve the Together override on the actual read.
        [ThreadStatic] private static Pawn refreshing;
        [ThreadStatic] private static bool? hostile;

        internal readonly struct RelationScope : IDisposable
        {
            private readonly Pawn previous;
            private readonly bool? previousHostile;

            internal RelationScope(Pawn pawn)
            {
                previous = refreshing;
                previousHostile = hostile;
                if (previous != pawn) { refreshing = pawn; hostile = null; }
            }

            public void Dispose()
            {
                if (previous == refreshing) return;
                refreshing = previous;
                hostile = previousHostile;
            }
        }

        internal static bool HostileFor(Pawn pawn) => pawn != null && pawn == refreshing
            ? hostile ??= IsHostileToPlayerFaction(pawn)
            : IsHostileToPlayerFaction(pawn);

        // World creation and PostLoadInit may precede the player faction or even its manager.
        internal static Faction PlayerFaction =>
            (Current.ProgramState != ProgramState.Playing ? Find.GameInitData?.playerFaction : null)
            ?? Find.World?.factionManager?.OfPlayer;

        public static bool HasRimKataAccess(Pawn pawn)
        {
            if (pawn?.health == null)
            {
                return false;
            }

            bool accessRestrictionsDisabled =
                RimKataTargetAccess.IsEnabled(pawn);
            if (!accessRestrictionsDisabled
                && RimKataEligibilityCache.TryGetCachedAccess(
                    pawn,
                    out bool cachedAccess)
                && !cachedAccess)
            {
                return false;
            }

            if (!FactionEffectsEnabled(pawn))
            {
                return false;
            }

            if (accessRestrictionsDisabled)
            {
                return true;
            }

            return RimKataEligibilityCache.HasAnyAccessSource(pawn);
        }

        public static bool HasActiveRimKataAccess(Pawn pawn)
        {
            return HasRimKataAccess(pawn)
                && !RimKataTemporaryInactivity.IsInactive(pawn);
        }

        internal static bool HasAnyRimKataAccess(Pawn pawn)
            => HasRimKataAccess(pawn) || pawn?.health != null && !pawn.Dead
                && RimKataEligibility.FactionEffectsEnabled(pawn) && RimKataFeatureAccess.HasAnyFeatureAccess(pawn);

        internal static bool HasActiveAnyRimKataAccess(Pawn pawn)
            => HasAnyRimKataAccess(pawn) && !RimKataTemporaryInactivity.IsInactive(pawn);

        public static bool RandomAttackEnabledForPawn(Pawn pawn)
        {
            return pawn != null
                && RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.RandomAttack);
        }

        public static bool FactionEffectsEnabled(Pawn pawn)
        {
            if (pawn == null)
            {
                return false;
            }

            RimKataSettings settings = RimKataMod.Settings;
            if (settings == null)
            {
                return true;
            }

            if (settings.enableFriendlyPawnEffects
                == settings.enableHostilePawnEffects)
            {
                return settings.enableFriendlyPawnEffects;
            }

            bool hostileToPlayer = HostileFor(pawn);
            return hostileToPlayer
                ? settings.enableHostilePawnEffects
                : settings.enableFriendlyPawnEffects;
        }

        public static bool IsHostileToPlayerFaction(Pawn pawn)
        {
            Faction playerFaction = PlayerFaction;
            return pawn != null
                && playerFaction != null
                && pawn.Faction?.HostileTo(playerFaction) == true;
        }

        public static bool IsWorking(Pawn pawn)
        {
            return pawn != null
                && !pawn.Drafted
                && pawn.CurJob?.workGiverDef != null;
        }

        public static bool IsWorkMovementDefenseException(Pawn pawn)
        {
            return IsWorkMovementDefenseExceptionCore(pawn, IsWorking(pawn));
        }

        private static bool IsWorkMovementDefenseExceptionCore(
            Pawn pawn,
            bool isWorking)
        {
            return isWorking
                && pawn.pather?.MovingNow == true
                && pawn.carryTracker?.CarriedThing == null;
        }

        public static bool CanUseDefense(Pawn pawn)
        {
            return TryGetDefenseEligibility(pawn, out _);
        }

        internal static bool TryGetDefenseEligibility(
            Pawn pawn,
            out bool workMovementDefenseException)
        {
            workMovementDefenseException = false;
            if (!IsLiveOnMap(pawn) || !HasActiveAnyRimKataAccess(pawn)
                || pawn.Downed || !pawn.Awake())
            {
                return false;
            }

            bool isWorking = IsWorking(pawn);
            if (isWorking)
            {
                workMovementDefenseException =
                    IsWorkMovementDefenseExceptionCore(pawn, true);
                if (!workMovementDefenseException)
                {
                    return false;
                }
            }

            return pawn.health.capacities.CapableOf(PawnCapacityDefOf.Moving);
        }

        public static bool CanRollRangedDodge(Pawn pawn, bool shieldAbsorbed)
        {
            return IsLiveOnMap(pawn) && CanRollRangedDodgeVerified(pawn, shieldAbsorbed)
                && CanUseDefense(pawn);
        }

        internal static bool CanRollRangedDodgeVerified(
            Pawn pawn,
            bool shieldAbsorbed)
        {
            return pawn != null
                && RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.RangedDodge)
                && !shieldAbsorbed;
        }

        public static bool CanRollMeleeDodge(Pawn pawn)
        {
            return IsLiveOnMap(pawn) && HasActiveRimKataAccess(pawn) && CanUseDefense(pawn);
        }

        internal static bool CanTryRangedAvoidance(Pawn pawn, bool shieldAbsorbed)
            => CanTryRangedAvoidanceVerified(pawn, shieldAbsorbed) && CanUseDefense(pawn);

        internal static bool CanTryRangedAvoidanceVerified(Pawn pawn, bool shieldAbsorbed)
            => !shieldAbsorbed && (RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.RangedDodge)
                || RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.Tumble));


        public static bool CanUseMeleeResponse(Pawn pawn)
        {
            return CanUseDefense(pawn)
                && RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.Response)
                && pawn.kindDef?.canMeleeAttack == true;
        }

        public static bool CanBeginGunKataAttack(Pawn pawn)
        {
            return CanOperateCombatWeapon(pawn)
                && RimKataEquipmentUtility.IsPrimaryWeaponEnabled(pawn);
        }

        internal static bool CanUseProjectileInterception(Pawn pawn)
        {
            return RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.ExplosiveInterception)
                && CanOperateCombatWeapon(pawn);
        }

        internal static bool CanOperateCombatWeapon(Pawn pawn)
        {
            return IsLiveOnMap(pawn) && RimKataFeatureAccess.CanOperateCombatWeapons(pawn)
                && !pawn.Downed && pawn.Awake()
                && !pawn.WorkTagIsDisabled(WorkTags.Violent);
        }

        public static bool TryGetEnabledCombatVerb(Pawn pawn, out Verb verb)
        {
            verb = null;
            if (!CanBeginGunKataAttack(pawn))
            {
                return false;
            }

            verb = RimKataWeaponSlotUtility.CombatVerb(pawn, pawn.equipment?.Primary);
            return verb != null;
        }

        public static bool IsRangedVerbAvailableInCloseCombat(Pawn pawn, Verb verb)
        {
            if (!RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.CloseFire)
                || pawn == null
                || verb == null
                || verb.IsMeleeAttack
                || verb.ApparelPreventsShooting())
            {
                return false;
            }

            bool hostileNpc = Faction.OfPlayer != null
                && pawn.Faction?.HostileTo(Faction.OfPlayer) == true;
            if (!hostileNpc || !RimKataTargeting.IsProjectileVerb(verb) || verb.verbProps == null)
            {
                return verb.Available();
            }

            Verb previous = RimKataCloseFireAvailability.Enter(verb);
            try
            {
                return verb.Available();
            }
            finally
            {
                RimKataCloseFireAvailability.Exit(previous);
            }
        }

        // Combat only. Ownership, cleanup and the character card also need off-map pawns.
        internal static bool IsCachedQualifiedDefender(Pawn pawn)
            => IsLiveOnMap(pawn) && RimKataEligibilityCache.IsCachedQualifiedPawn(pawn);

        internal static bool IsLiveOnMap(Pawn pawn)
            => pawn?.Spawned == true && pawn.health != null && !pawn.Dead;
    }
}
