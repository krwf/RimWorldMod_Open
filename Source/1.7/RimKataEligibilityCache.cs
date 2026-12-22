using System.Runtime.CompilerServices;
using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    public static class RimKataEligibilityCache
    {
        private const int AccessUnknown = 0;
        private const int AccessDenied = 1;
        private const int AccessGranted = 2;

        private sealed class Entry
        {
            public volatile int accessState;
            public bool rimKataGeneKnown;
            public bool hasRimKataGene;
            public bool ampouleKnown;
            public bool hasAmpoule;
            public bool psycastKnown;
            public bool hasPsycast;
            public bool roleKnown;
            public bool hasRole;
            public bool dependencyGeneKnown;
            public bool hasDependencyGene;
            public Gene_MindNumbSerumDependency dependencyGene;
            public bool mindNumbedKnown;
            public bool mindNumbed;
            public bool bondKnown;
            public bool bond;
            public Map publishedMap;
            public bool qualified;
            public bool qualificationPublished = true;
            public bool publishingQualification;
            public bool? pendingQualification;
            public MapUsers pendingQualificationUsers;
            public int weaponPreparationRevision;
            public bool unrestricted;
            public bool traitsKnown;
            public Trait[] qualifyingTraits = Array.Empty<Trait>();
            public bool skillsKnown;
            public bool skillsQualified;
            public bool statsQualified;
            public bool statsKnown = true;
            public bool publicationTarget;
            public bool sourcesPending;
            public bool featuresChanged;
            public MapUsers publicationUsers;
            public int publicationSteps;
            public int statsTooltipTick = -1;
            public string qualificationTooltip;
        }

        private sealed class RegisteredUser
        {
            public volatile ThingWithComps secondaryWeapon;
        }

        private sealed class MapUsers
        {
            internal readonly HashSet<Pawn> permittedSources = new HashSet<Pawn>();
            internal readonly List<Pawn> qualified = new List<Pawn>();
            internal readonly Dictionary<Pawn, int> qualifiedIndices = new Dictionary<Pawn, int>();
            internal bool initialized;
        }

        private static ConditionalWeakTable<Pawn, Entry> entries = new ConditionalWeakTable<Pawn, Entry>();
        private static readonly ConditionalWeakTable<Pawn, Entry>.CreateValueCallback CreateEntry = delegate { return new Entry(); };
        private static ConditionalWeakTable<Pawn, RegisteredUser>
            registeredUsers = new ConditionalWeakTable<Pawn, RegisteredUser>();
        private static readonly ConditionalWeakTable<Pawn, RegisteredUser>.CreateValueCallback
            CreateRegisteredUser = delegate { return new RegisteredUser(); };
        private static ConditionalWeakTable<Map, MapUsers> mapUsers = new ConditionalWeakTable<Map, MapUsers>();
        private static readonly ConditionalWeakTable<Map, MapUsers>.CreateValueCallback
            CreateMapUsers = delegate { return new MapUsers(); };
        private static readonly Pawn[] NoQualifiedPawns = Array.Empty<Pawn>();
        // Only the existing per-map due schedule calls this recovery boundary.
        internal static void RefreshPendingAccess(Pawn pawn)
        {
            if (pawn == null || !TryGetEntry(pawn, out Entry entry)
                || entry.publishingQualification || pawn.health?.hediffSet == null) return;
            if (!pawn.Spawned) return;
            try
            {
                if (RimKataFeatureAccess.HasRules || entry.sourcesPending || !entry.traitsKnown || !entry.skillsKnown || !entry.statsKnown)
                    NotifyPawnSpawned(pawn);
                else PublishAccess(pawn, entry.accessState == AccessGranted);
            }
            catch (Exception exception)
            {
                RimKataStatActivation.ScheduleQualificationRefresh(pawn);
                Log.ErrorOnce("[RimKata] Qualification publication is still incomplete for pawn "
                    + pawn.thingIDNumber + ": " + exception, pawn.thingIDNumber ^ 0x39D04B2);
            }
        }
        private static int publishedTargetRulesRevision;
        private static HediffDef mindNumbSerumDef;
        private static HediffDef psychicBondDef;
        private static bool anomalyDefsResolved;

        public static bool TryGetCachedAccess(
            Pawn pawn,
            out bool cachedAccess)
        {
            cachedAccess = false;

            if (!TryGetEntry(pawn, out Entry entry))
            {
                return false;
            }

            int accessState = entry.accessState;
            if (accessState == AccessUnknown)
            {
                return false;
            }

            cachedAccess = accessState == AccessGranted;
            return true;
        }

        internal static IReadOnlyList<Pawn> GetQualifiedPawns(Map map)
        {
            return map != null && mapUsers.TryGetValue(map, out MapUsers users)
                ? users.qualified
                : (IReadOnlyList<Pawn>)NoQualifiedPawns;
        }

        internal static bool IsCachedQualifiedPawn(Pawn pawn)
        {
            return TryGetEntry(pawn, out Entry entry) && entry.qualified;
        }

        internal static void InitializeMap(Map map)
        {
            if (map == null) return;
            MapUsers users = mapUsers.GetValue(map, CreateMapUsers);
            if (users.initialized) return;
            users.initialized = true;
            IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++) NotifyPawnSpawned(pawns[i], refreshPersonal: true);
        }

        // A mod can spawn a pawn while the world's factions are still being built.
        // Leave the last result unpublished/unchanged and use the existing map retry.
        private static bool WaitingForInitialFaction(Pawn pawn)
        {
            if (Current.ProgramState == ProgramState.Playing || RimKataEligibility.PlayerFaction != null) return false;
            Entry entry = entries.GetValue(pawn, CreateEntry);
            entry.sourcesPending = true;
            entry.traitsKnown = entry.skillsKnown = false;
            RimKataStatActivation.ScheduleQualificationRefresh(pawn);
            return true;
        }

        internal static void NotifyPawnSpawned(Pawn pawn, bool refreshPersonal = false)
        {
            if (pawn?.health == null || !pawn.Spawned || pawn.Map == null || pawn.Dead || WaitingForInitialFaction(pawn)) return;
            using var relation = new RimKataEligibility.RelationScope(pawn);
            RimKataSecondaryHandRequirement.Forget(pawn);
            bool wasQualified = IsCachedQualifiedPawn(pawn);
            Entry entry = entries.GetValue(pawn, CreateEntry);
            bool hasSource;
            lock (entry)
            {
                if (refreshPersonal)
                {
                    entry.traitsKnown = false;
                    entry.skillsKnown = false;
                    entry.qualificationTooltip = null;
                    entry.statsTooltipTick = -1;
                }
                hasSource = RefreshAccessSources(pawn, entry, refreshStats: refreshPersonal);
            }
            UpdateRegisteredUser(pawn, hasSource);
            if (entry.featuresChanged)
            {
                entry.featuresChanged = false;
                RimKataFeatureAccess.NotifyChanged(pawn);
            }
            RimKataRulesOfEngagementEquipment.RefreshPawn(pawn);
            RimKataDualWieldCompat.RefreshPawn(pawn);
            if (wasQualified && IsCachedQualifiedPawn(pawn))
                RimKataDormantHostileMovementRegistry.NotifyAccessChanged(pawn, true);
        }

        internal static void NotifyPawnDespawned(Pawn pawn)
        {
            RimKataSecondaryHandRequirement.Forget(pawn);
            RimKataStatActivation.Forget(pawn);
            int id = pawn?.thingIDNumber ?? 0;
            int page = id >> RimKataFlyingKickApproach.PageShift;
            if (id > 0 && page < RimKataFlyingKickApproach.pages.Length
                && RimKataFlyingKickApproach.pages[page]?[id & RimKataFlyingKickApproach.PageMask]?.pawn == pawn)
                RimKataFlyingKickApproach.NotifyDespawned(pawn);
            if (TryGetEntry(pawn, out Entry entry))
            {
                RimKataDormantHostileMovementRegistry.NotifyDespawned(pawn, entry.publishedMap);
                RemovePublishedAccess(pawn, entry);
            }
            ForgetAccess(pawn);
        }

        // Off-map events only invalidate snapshots. The actual equipment belongs to
        // the secondary registry and stays there until a valid user can inspect it.
        private static void ForgetAccess(Pawn pawn)
        {
            if (pawn == null) return;
            bool hadFeatures = RimKataFeatureAccess.Forget(pawn);
            registeredUsers.Remove(pawn);
            if (!TryGetEntry(pawn, out Entry entry)) return;
            lock (entry)
            {
                entry.featuresChanged |= hadFeatures || entry.unrestricted || entry.accessState == AccessGranted;
                entry.accessState = AccessUnknown;
                entry.traitsKnown = entry.skillsKnown = entry.statsKnown = false;
                entry.qualifyingTraits = Array.Empty<Trait>();
                entry.skillsQualified = entry.statsQualified = false;
                entry.statsTooltipTick = -1;
                entry.qualificationTooltip = null;
            }
        }

        private static void InvalidateOffMap(Pawn pawn)
        {
            ForgetAccess(pawn);
            if (pawn?.health == null || !RimKataCaravanEquipment.IsManagedMember(pawn)) return;
            RimKataStrengthUtility.Refresh(pawn);
            RimKataColonistBarWeaponCache.Refresh(pawn);
        }

        internal static void NotifyTargetChanged(Pawn pawn)
        {
            if (pawn == null) return;
            if (!pawn.Spawned)
            {
                InvalidateOffMap(pawn);
                return;
            }
            if (pawn.health == null || pawn.Dead || WaitingForInitialFaction(pawn)) return;
            using var relation = new RimKataEligibility.RelationScope(pawn);
            NotifyPawnSpawned(pawn, refreshPersonal: true);
            RimKataWeaponSlotUtility.NotifyTargetProfileChanged(pawn);
        }

        internal static void ForgetMap(Map map)
        {
            RimKataStatActivation.ForgetMap(map);
            if (map == null || !mapUsers.TryGetValue(map, out MapUsers users)) return;
            foreach (Pawn pawn in users.permittedSources)
            {
                if (TryGetEntry(pawn, out Entry entry) && entry.publishedMap == map)
                {
                    if (entry.qualified)
                    {
                        RimKataWeaponEffects.ReleasePawn(pawn);
                        RimKataEquippedWeaponPlans.Forget(pawn);
                    }
                    entry.publishedMap = null;
                    entry.publicationUsers = null;
                    entry.qualified = false;
                    RimKataStrengthUtility.NotifyQualificationChanged(pawn, false);
                    RimKataResponseVisualParticipantCache.NotifyQualificationChanged(pawn, false);
                    ForgetAccess(pawn);
                }
            }
            mapUsers.Remove(map);
        }

        internal static void ResetGame()
        {
            RimKataSecondaryHandRequirement.Reset();
            RimKataEquippedWeaponPlans.Clear();
            RimKataStatActivation.ResetGame();
            RimKataFeatureAccess.ResetGame();
            RimKataWeaponEffects.ResetGame();
            RimKataWeaponExecutionRuntime.ResetGame();
            RimKataStrengthUtility.ResetGame();
            RimKataMotionJobGate.ResetGame();
            RimKataFlyingKick.ResetGame();
            RimKataKick.ResetGame();
            RimKataResponseVisualParticipantCache.ResetGame();
            mapUsers = new ConditionalWeakTable<Map, MapUsers>();
            entries = new ConditionalWeakTable<Pawn, Entry>();
            registeredUsers = new ConditionalWeakTable<Pawn, RegisteredUser>();
            publishedTargetRulesRevision = RimKataTargetAccess.Revision;
        }

        internal static void RefreshFaction(Faction faction)
        {
            if (Current.Game == null) return;
            List<Map> maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                IReadOnlyList<Pawn> pawns = maps[i].mapPawns.AllPawnsSpawned;
                for (int j = 0; j < pawns.Count; j++)
                {
                    Pawn pawn = pawns[j];
                    if (pawn.Faction == faction) NotifyTargetChanged(pawn);
                }
            }
        }

        internal static void RefreshPermissions()
        {
            if (Current.Game == null) return;
            List<Map> maps = Find.Maps;
            // A side previously disabled may contain stat candidates that were never
            // qualified. Rebuild registration once at this settings boundary, not in tick.
            if (RimKataStatActivation.Enabled || RimKataFeatureAccess.HasRules)
            {
                foreach (Map map in maps)
                {
                    IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
                    for (int i = 0; i < pawns.Count; i++) NotifyPawnSpawned(pawns[i], refreshPersonal: true);
                }
                return;
            }
            for (int i = 0; i < maps.Count; i++)
            {
                if (!mapUsers.TryGetValue(maps[i], out MapUsers users)) continue;
                foreach (Pawn pawn in users.permittedSources)
                {
                    if (!TryGetEntry(pawn, out Entry entry)) continue;
                    bool wasQualified = entry.qualified;
                    SetQualified(pawn, entry, users, RimKataEligibility.FactionEffectsEnabled(pawn));
                    if (wasQualified && entry.qualified)
                        RimKataDormantHostileMovementRegistry.NotifyAccessChanged(pawn, true);
                }
            }
        }

        internal static void RefreshSettings()
        {
            if (Current.Game == null) return;
            int revision = RimKataTargetAccess.Revision;
            if (publishedTargetRulesRevision == revision)
            {
                RefreshPermissions();
                return;
            }
            publishedTargetRulesRevision = revision;
            List<Map> maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                IReadOnlyList<Pawn> pawns = maps[i].mapPawns.AllPawnsSpawned;
                for (int j = 0; j < pawns.Count; j++)
                {
                    NotifyPawnSpawned(pawns[j], refreshPersonal: RimKataStatActivation.Enabled || RimKataFeatureAccess.HasRules);
                }
            }
        }

        internal static void RefreshFeatureSettings()
        {
            if (Current.Game == null) return;
            foreach (Map map in Find.Maps)
            {
                IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn pawn = pawns[i];
                    if (pawn.health == null || pawn.Dead) continue;
                    Entry entry = entries.GetValue(pawn, CreateEntry);
                    entry.featuresChanged = true;
                    NotifyPawnSpawned(pawn, refreshPersonal: true);
                }
            }
        }

        private static void PublishAccess(Pawn pawn, bool hasSource)
        {
            if (pawn?.Spawned != true || pawn.Dead) return;
            Entry entry = entries.GetValue(pawn, CreateEntry);
            Map map = pawn.Map;
            bool unrestricted = RimKataTargetAccess.IsEnabled(pawn);
            if (entry.unrestricted != unrestricted) entry.qualificationTooltip = null;
            entry.unrestricted = unrestricted;
            bool permittedSource = hasSource || unrestricted || RimKataFeatureAccess.HasAnyFeatureAccess(pawn);
            if (entry.publishedMap != null && entry.publishedMap != map)
                RemovePublishedAccess(pawn, entry);
            if (map == null) return;
            MapUsers users = mapUsers.GetValue(map, CreateMapUsers);
            if (permittedSource) users.permittedSources.Add(pawn);
            else users.permittedSources.Remove(pawn);
            entry.publishedMap = permittedSource || !entry.qualificationPublished ? map : null;
            SetQualified(pawn, entry, users, permittedSource && RimKataEligibility.FactionEffectsEnabled(pawn));
            if (!permittedSource && entry.qualificationPublished) entry.publishedMap = null;
        }

        private const int PublishStrength = 1, PublishParticipant = 2, PublishWeapons = 4,
            PublishApproach = 8, ReleaseEffects = 16, ReleaseBreach = 32, ReleaseFlyingKick = 64,
            ReleaseKick = 128, ReleaseSubdue = 256, ReleaseMotion = 512, ReleaseMotionGate = 1024,
            PublishBindings = 2048, PublishMovement = 4096;

        private static void SetQualified(Pawn pawn, Entry entry, MapUsers users, bool qualified)
        {
            if (entry.publishingQualification)
            {
                entry.pendingQualification = qualified;
                entry.pendingQualificationUsers = users;
                return;
            }
            if (entry.qualified == qualified && entry.qualificationPublished) return;
            entry.pendingQualification = null;
            entry.pendingQualificationUsers = null;
            if (entry.qualificationPublished || entry.publicationTarget != qualified
                || entry.publicationUsers != users)
            {
                entry.publicationTarget = qualified;
                entry.publicationUsers = users;
                entry.publicationSteps = PublishStrength | PublishParticipant | PublishWeapons
                    | PublishBindings | PublishMovement | (qualified ? PublishApproach
                        : ReleaseEffects | ReleaseBreach | ReleaseFlyingKick | ReleaseKick
                            | ReleaseSubdue | ReleaseMotion | ReleaseMotionGate);
            }
            entry.qualificationPublished = false;
            // A successful denial takes effect immediately, even if a later cleanup fails.
            if (!qualified) entry.qualified = false;
            entry.publishingQualification = true;
            try
            {
                if (!qualified)
                    TryPublicationStep(pawn, entry, PublishParticipant,
                        () => RimKataResponseVisualParticipantCache.NotifyQualificationChanged(pawn, false));
                TryPublicationStep(pawn, entry, PublishStrength,
                    () => RimKataStrengthUtility.NotifyQualificationChanged(pawn,
                        qualified && RimKataEligibility.HasRimKataAccess(pawn)));
                if (qualified)
                {
                    // Participant consumers must not see a grant before its core data is ready.
                    if ((entry.publicationSteps & PublishStrength) == 0
                        && entry.pendingQualification != false)
                        TryPublicationStep(pawn, entry, PublishParticipant,
                            () => RimKataResponseVisualParticipantCache.NotifyQualificationChanged(pawn, true));
                    if ((entry.publicationSteps & (PublishStrength | PublishParticipant)) == 0
                        && entry.pendingQualification != false)
                    {
                        entry.qualified = true;
                        if (!users.qualifiedIndices.ContainsKey(pawn))
                        {
                            users.qualifiedIndices.Add(pawn, users.qualified.Count);
                            users.qualified.Add(pawn);
                        }
                        if ((entry.publicationSteps & PublishWeapons) != 0)
                        {
                            int revision = entry.weaponPreparationRevision;
                            if (RimKataEquippedWeaponPlans.Sync(pawn)
                                && revision == entry.weaponPreparationRevision)
                                entry.publicationSteps &= ~PublishWeapons;
                        }
                        TryPublicationStep(pawn, entry, PublishApproach,
                            () => RimKataFlyingKickApproach.NotifyQualifiedPath(pawn));
                    }
                }
                else if (users.qualifiedIndices.TryGetValue(pawn, out int index))
                {
                    int lastIndex = users.qualified.Count - 1;
                    Pawn last = users.qualified[lastIndex];
                    users.qualified[index] = last;
                    users.qualifiedIndices[last] = index;
                    users.qualified.RemoveAt(lastIndex);
                    users.qualifiedIndices.Remove(pawn);
                }
                if (!qualified)
                {
                    TryPublicationStep(pawn, entry, ReleaseEffects, () => RimKataWeaponEffects.ReleasePawn(pawn));
                    TryPublicationStep(pawn, entry, ReleaseBreach, () => RimKataBreachUtility.NotifyEligibilityLost(pawn));
                    TryPublicationStep(pawn, entry, ReleaseFlyingKick, () => RimKataFlyingKick.QualificationLost(pawn));
                    TryPublicationStep(pawn, entry, ReleaseKick, () => RimKataKick.QualificationLost(pawn));
                    TryPublicationStep(pawn, entry, ReleaseSubdue, () => RimKataSubdueUtility.NotifyEligibilityLost(pawn));
                    TryPublicationStep(pawn, entry, ReleaseMotion, () => RimKataReactiveMotion.Remove(pawn));
                    TryPublicationStep(pawn, entry, ReleaseMotionGate, () => RimKataMotionJobGate.Clear(pawn));
                    TryPublicationStep(pawn, entry, PublishWeapons, () => RimKataEquippedWeaponPlans.Forget(pawn));
                }
                if (!qualified || entry.qualified)
                {
                    TryPublicationStep(pawn, entry, PublishBindings,
                        () => RimKataDualWeaponController.InvalidateWeaponBindings(pawn));
                    TryPublicationStep(pawn, entry, PublishMovement,
                        () => RimKataDormantHostileMovementRegistry.NotifyAccessChanged(pawn, qualified));
                }
                entry.qualificationPublished = entry.publicationSteps == 0;
            }
            catch (Exception exception)
            {
                // Keep the unfinished steps even if a preparation/notification escapes
                // its local guard. Initial spawn/settings calls need the same recovery.
                entry.qualificationPublished = false;
                Log.ErrorOnce("[RimKata] Qualification publication could not finish for pawn "
                    + pawn.thingIDNumber + ": " + exception, pawn.thingIDNumber ^ 0x39D04B4);
            }
            finally
            {
                entry.publishingQualification = false;
                if (!entry.qualificationPublished) SchedulePublication(pawn);
            }
            if (entry.pendingQualification.HasValue)
            {
                bool pending = entry.pendingQualification.Value;
                MapUsers pendingUsers = entry.pendingQualificationUsers;
                entry.pendingQualification = null;
                entry.pendingQualificationUsers = null;
                if (pending != qualified || pendingUsers != users)
                {
                    entry.qualificationPublished = false;
                    SetQualified(pawn, entry, pendingUsers, pending);
                }
            }
        }

        private static void TryPublicationStep(Pawn pawn, Entry entry, int step, Action publish)
        {
            if ((entry.publicationSteps & step) == 0) return;
            try
            {
                publish();
                entry.publicationSteps &= ~step;
            }
            catch (Exception exception)
            {
                Log.ErrorOnce("[RimKata] Qualification publication step " + step
                    + " could not finish for pawn " + pawn.thingIDNumber + ": " + exception,
                    pawn.thingIDNumber ^ step ^ 0x39D04B2);
            }
        }

        private static void SchedulePublication(Pawn pawn)
        {
            RimKataStatActivation.ScheduleQualificationRefresh(pawn);
        }

        internal static void ScheduleWeaponPreparation(Pawn pawn)
        {
            if (!TryGetEntry(pawn, out Entry entry) || !entry.qualified) return;
            entry.weaponPreparationRevision++;
            entry.publicationSteps |= PublishWeapons;
            entry.qualificationPublished = false;
            SchedulePublication(pawn);
        }

        private static void RemovePublishedAccess(Pawn pawn, Entry entry)
        {
            if (entry.publishedMap != null && mapUsers.TryGetValue(entry.publishedMap, out MapUsers users))
            {
                SetQualified(pawn, entry, users, false);
                users.permittedSources.Remove(pawn);
            }
            if (entry.qualified) RimKataEquippedWeaponPlans.Forget(pawn);
            entry.qualified = false;
            entry.publishedMap = null;
            entry.publicationUsers = null;
            RimKataResponseVisualParticipantCache.NotifyQualificationChanged(pawn, false);
        }

        public static bool HasAnyAccessSource(Pawn pawn)
        {
            // PostMake can query access before CreateInitialComponents supplies health.
            // Do not cache that incomplete pawn as denied; spawn will read its sources.
            if (pawn?.health == null)
            {
                return false;
            }

            if (TryGetCachedAccess(pawn, out bool cachedAccess)) return cachedAccess;
            if (pawn.Spawned) return false;

            // World pawns and early external callers can precede lifecycle registration.
            // Read a source snapshot only: no publication, watch registration or weapon preparation.
            var snapshot = new Entry();
            return ResolveOtherSources(pawn, snapshot)
                || RimKataStatActivation.ReadQualified(pawn, monitor: false);
        }

        public static bool IsRegisteredUser(Pawn pawn)
        {
            return pawn != null
                && registeredUsers.TryGetValue(
                    pawn,
                    out RegisteredUser _);
        }

        public static bool TryGetRegisteredSecondaryWeapon(
            Pawn pawn,
            out ThingWithComps secondaryWeapon)
        {
            secondaryWeapon = null;
            if (pawn == null
                || !registeredUsers.TryGetValue(
                    pawn,
                    out RegisteredUser registeredUser))
            {
                return false;
            }

            secondaryWeapon = registeredUser.secondaryWeapon;
            return true;
        }

        public static void NotifySecondaryWeaponChanged(
            Pawn pawn,
            ThingWithComps secondaryWeapon,
            bool accessVerified = false,
            bool slotVerified = false)
        {
            RimKataDualWeaponController.InvalidateWeaponBindings(pawn);
            UpdateRegisteredSecondaryWeapon(pawn, secondaryWeapon, accessVerified, slotVerified);
        }

        internal static void UpdateRegisteredSecondaryWeapon(
            Pawn pawn,
            ThingWithComps secondaryWeapon,
            bool accessVerified = false,
            bool slotVerified = false,
            ThingWithComps heldPairPrimary = null)
        {
            if (pawn != null
                && registeredUsers.TryGetValue(
                    pawn,
                    out RegisteredUser registeredUser))
            {
                registeredUser.secondaryWeapon = secondaryWeapon;
            }

            RimKataColonistBarWeaponCache.Set(
                pawn, secondaryWeapon, accessVerified, slotVerified, heldPairPrimary);
            if (RimKataResponseVisualParticipantCache.BodyVisualFor(pawn) != null)
                RimKataResponseVisualParticipantCache.PublishEquipment(
                    pawn, heldPairPrimary ?? pawn.equipment?.Primary, secondaryWeapon, slotVerified);
        }

        public static bool HasActiveDependencyGene(Pawn pawn)
        {
            if (pawn == null)
            {
                return false;
            }

            Entry entry = entries.GetValue(pawn, CreateEntry);
            lock (entry)
            {
                ResolveDependencyGene(pawn, entry);
                return entry.hasDependencyGene;
            }
        }

        public static Gene_MindNumbSerumDependency DependencyGene(Pawn pawn)
        {
            if (pawn == null)
            {
                return null;
            }

            Entry entry = entries.GetValue(pawn, CreateEntry);
            lock (entry)
            {
                ResolveDependencyGene(pawn, entry);
                return entry.dependencyGene;
            }
        }

        public static bool IsMindNumbed(Pawn pawn)
        {
            if (pawn?.health?.hediffSet == null)
            {
                return false;
            }

            Entry entry = entries.GetValue(pawn, CreateEntry);
            lock (entry)
            {
                if (!entry.mindNumbedKnown)
                {
                    ResolveAnomalyDefs();
                    entry.mindNumbed = mindNumbSerumDef != null
                        && pawn.health.hediffSet.HasHediff(mindNumbSerumDef);
                    entry.mindNumbedKnown = true;
                }

                return entry.mindNumbed;
            }
        }

        public static bool DependencyOvercomeByBond(Pawn pawn)
        {
            if (pawn == null)
            {
                return false;
            }

            Entry entry = entries.GetValue(pawn, CreateEntry);
            lock (entry)
            {
                if (!entry.bondKnown)
                {
                    entry.bond = ScanForOvercomingBond(pawn);
                    entry.bondKnown = true;
                }

                return entry.bond;
            }
        }

        public static void InvalidateGenes(Pawn pawn)
        {
            ThingWithComps registeredSecondary =
                BeginAccessInvalidation(pawn);
            if (TryGetEntry(pawn, out Entry entry))
            {
                lock (entry)
                {
                    entry.rimKataGeneKnown = false;
                    entry.dependencyGeneKnown = false;
                    entry.dependencyGene = null;
                }
            }

            FinishAccessInvalidation(pawn, registeredSecondary);
            if (pawn?.health != null && pawn.Spawned && !pawn.Dead && !WaitingForInitialFaction(pawn))
                RimKataWeaponSlotUtility.NotifyTargetProfileChanged(pawn);
        }

        public static void InvalidatePsycast(Pawn pawn)
        {
            ThingWithComps registeredSecondary =
                BeginAccessInvalidation(pawn);
            if (TryGetEntry(pawn, out Entry entry))
            {
                lock (entry)
                {
                    entry.psycastKnown = false;
                }
            }

            FinishAccessInvalidation(pawn, registeredSecondary);
        }

        internal static void InvalidateActivationSources(Pawn pawn)
        {
            if (pawn?.health == null) return;
            ThingWithComps secondary = null;
            if (IsCachedQualifiedPawn(pawn))
                secondary = RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn);
            if (TryGetEntry(pawn, out Entry entry))
            {
                lock (entry)
                {
                    entry.rimKataGeneKnown = false;
                    entry.ampouleKnown = false;
                    entry.psycastKnown = false;
                    entry.roleKnown = false;
                    entry.dependencyGeneKnown = false;
                    entry.dependencyGene = null;
                    entry.traitsKnown = false;
                    entry.skillsKnown = false;
                    entry.statsTooltipTick = -1;
                    entry.qualificationTooltip = null;
                }
            }
            if (pawn.Spawned)
            {
                if (pawn.Dead || WaitingForInitialFaction(pawn)) return;
                NotifyPawnSpawned(pawn, refreshPersonal: true);
                if (StillEquippedSecondary(pawn, secondary) && !IsCachedQualifiedPawn(pawn))
                    RimKataWeaponSlotUtility.RemoveInvalidSecondary(pawn, secondary);
                RimKataColonistBarWeaponCache.Refresh(pawn);
            }
            else InvalidateOffMap(pawn);
        }

        public static void InvalidateRole(Pawn pawn)
        {
            ThingWithComps registeredSecondary =
                BeginAccessInvalidation(pawn);
            if (TryGetEntry(pawn, out Entry entry))
            {
                lock (entry)
                {
                    entry.roleKnown = false;
                }
            }

            FinishAccessInvalidation(pawn, registeredSecondary);
        }

        public static void InvalidateRelations(Pawn pawn)
        {
            if (TryGetEntry(pawn, out Entry entry))
            {
                lock (entry)
                {
                    entry.bondKnown = false;
                }
            }
        }

        public static void InvalidateHediff(Pawn pawn, HediffDef changedDef)
        {
            if (changedDef == null)
            {
                return;
            }

            ThingWithComps registeredSecondary =
                changedDef == RimKataDefOf.RimKata_A_Effect
                    ? BeginAccessInvalidation(pawn)
                    : null;

            if (TryGetEntry(pawn, out Entry entry))
            {
                lock (entry)
                {
                    if (changedDef == RimKataDefOf.RimKata_A_Effect)
                    {
                        entry.ampouleKnown = false;
                    }

                    if (changedDef.defName == "MindNumbSerum")
                    {
                        entry.mindNumbedKnown = false;
                    }

                    if (changedDef.defName == "PsychicBond")
                    {
                        entry.bondKnown = false;
                    }
                }
            }

            if (changedDef == RimKataDefOf.RimKata_A_Effect)
            {
                FinishAccessInvalidation(pawn, registeredSecondary);
            }
        }

        private static ThingWithComps BeginAccessInvalidation(Pawn pawn)
        {
            if (pawn?.health == null || !pawn.Spawned) return null;
            if (TryGetEntry(pawn, out Entry entry)) entry.qualificationTooltip = null;
            RimKataDualWeaponController.InvalidateWeaponBindings(pawn);
            ThingWithComps registeredSecondary = null;
            if (!TryGetRegisteredSecondaryWeapon(pawn, out registeredSecondary)
                && IsCachedQualifiedPawn(pawn))
            {
                registeredSecondary = RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn);
            }
            return registeredSecondary;
        }

        // Refresh can already drop the weapon or return it to another mod.
        // The pre-refresh snapshot must still belong to this pawn's RimKata slot.
        private static bool StillEquippedSecondary(Pawn pawn, ThingWithComps secondary)
            => secondary != null && pawn.equipment?.AllEquipmentListForReading.Contains(secondary) == true
                && RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn) == secondary;

        private static void FinishAccessInvalidation(
            Pawn pawn,
            ThingWithComps registeredSecondary)
        {
            if (pawn?.Spawned != true)
            {
                InvalidateOffMap(pawn);
                return;
            }
            if (pawn.health == null || pawn.Dead || WaitingForInitialFaction(pawn)) return;
            using var relation = new RimKataEligibility.RelationScope(pawn);
            NotifyPawnSpawned(pawn);
            bool hasAccess = IsCachedQualifiedPawn(pawn);
            if (!StillEquippedSecondary(pawn, registeredSecondary))
            {
                RimKataColonistBarWeaponCache.Refresh(pawn);
            }
            else if (hasAccess)
            {
                UpdateRegisteredSecondaryWeapon(pawn, registeredSecondary, accessVerified: true);
            }
            else
            {
                RimKataWeaponSlotUtility.RemoveInvalidSecondary(
                    pawn, registeredSecondary);
            }
        }

        private static bool TryGetEntry(Pawn pawn, out Entry entry)
        {
            entry = null;
            return pawn != null && entries.TryGetValue(pawn, out entry);
        }

        private static bool StoreAccess(Entry entry, bool value)
        {
            // An unavailable read is not a successful denial of the previous source result.
            if (value) entry.accessState = AccessGranted;
            else if (entry.traitsKnown && entry.skillsKnown && entry.statsKnown)
                entry.accessState = AccessDenied;
            return entry.accessState == AccessGranted;
        }

        private static bool RefreshAccessSources(Pawn pawn, Entry entry, bool refreshStats = false)
        {
            entry.sourcesPending = true;
            try
            {
                bool previousAccess = entry.accessState == AccessGranted;
                bool hasSource = StoreAccess(entry, ResolveAccess(pawn, entry, refreshStats));
                entry.featuresChanged |= RimKataFeatureAccess.RefreshPawn(pawn) || previousAccess != hasSource;
                entry.sourcesPending = false;
                return hasSource;
            }
            catch (Exception exception)
            {
                Log.ErrorOnce("[RimKata] Access sources could not be refreshed for pawn "
                    + pawn.thingIDNumber + ": " + exception, pawn.thingIDNumber ^ 0x39D04B3);
                return entry.accessState == AccessGranted;
            }
            finally
            {
                if (entry.sourcesPending || !entry.traitsKnown || !entry.skillsKnown || !entry.statsKnown)
                    RimKataStatActivation.ScheduleQualificationRefresh(pawn);
            }
        }

        private static bool ResolveAccess(Pawn pawn, Entry entry, bool refreshStats = false)
        {
            bool otherSource = ResolveOtherSources(pawn, entry);
            if (otherSource && !RimKataFeatureAccess.NeedsStats(pawn))
            {
                // Another source keeps access valid; stat-only monitoring is unnecessary.
                entry.statsKnown = true;
                RimKataStatActivation.StopMonitoring(pawn);
                return true;
            }
            entry.statsKnown = RimKataStatActivation.TryReadQualified(pawn,
                out bool qualified, refresh: refreshStats);
            entry.statsQualified = qualified;
            return otherSource || qualified;
        }

        private static bool ResolveOtherSources(Pawn pawn, Entry entry)
        {
            ResolvePersonalSources(pawn, entry);
            if (entry.skillsQualified || entry.qualifyingTraits.Length != 0)
                return true;
            ResolveRimKataGene(pawn, entry);
            if (entry.hasRimKataGene)
            {
                return true;
            }

            ResolveAmpoule(pawn, entry);
            if (entry.hasAmpoule)
            {
                return true;
            }

            ResolvePsycast(pawn, entry);
            if (entry.hasPsycast)
            {
                return true;
            }

            ResolveRole(pawn, entry);
            if (entry.hasRole)
            {
                return true;
            }

            ResolveDependencyGene(pawn, entry);
            return entry.hasDependencyGene;
        }

        private static void ResolvePersonalSources(Pawn pawn, Entry entry)
        {
            if (!entry.traitsKnown && RimKataPersonalActivation.TryReadTraits(pawn, out Trait[] traits))
            {
                entry.qualifyingTraits = traits;
                entry.traitsKnown = true;
            }
            if (!entry.skillsKnown && RimKataPersonalActivation.TryReadSkills(pawn, out bool skills))
            {
                entry.skillsQualified = skills;
                entry.skillsKnown = true;
            }
        }

        // Called only by a changed pawn's level, trait or aptitude event. No pawn tick polling.
        internal static void RefreshPersonalSources(Pawn pawn, bool traits, bool skills)
        {
            traits &= RimKataPersonalActivation.TraitsEnabled;
            skills &= RimKataPersonalActivation.SkillsEnabled;
            // Modded PostMake can assign skills/traits before health exists.
            // SpawnSetup refreshes both sources once the pawn is initialized.
            if ((!traits && !skills) || pawn?.health == null || pawn.Dead) return;
            if (!pawn.Spawned)
            {
                InvalidateOffMap(pawn);
                return;
            }
            if (WaitingForInitialFaction(pawn)) return;
            using var relation = new RimKataEligibility.RelationScope(pawn);
            if (!TryGetEntry(pawn, out Entry entry))
            {
                NotifyPawnSpawned(pawn);
                return;
            }
            bool changed;
            lock (entry)
            {
                if (traits) entry.traitsKnown = false;
                if (skills) entry.skillsKnown = false;
                bool previous = entry.accessState == AccessGranted;
                bool hasAccess = RefreshAccessSources(pawn, entry);
                changed = previous != hasAccess || entry.featuresChanged || !entry.qualificationPublished;
                entry.qualificationTooltip = null;
                // Reuse source results in FinishAccessInvalidation without re-reading skills/traits.
            }
            if (!changed) return;
            ThingWithComps secondary = BeginAccessInvalidation(pawn);
            FinishAccessInvalidation(pawn, secondary);
        }

        internal static void RefreshStatSource(Pawn pawn)
        {
            if (pawn?.health == null || pawn.Dead || !TryGetEntry(pawn, out Entry entry)) return;
            if (!pawn.Spawned)
            {
                InvalidateOffMap(pawn);
                return;
            }
            if (WaitingForInitialFaction(pawn)) return;
            using var relation = new RimKataEligibility.RelationScope(pawn);
            bool changed;
            lock (entry)
            {
                bool previous = entry.accessState == AccessGranted;
                bool hasAccess = RefreshAccessSources(pawn, entry);
                changed = previous != hasAccess || entry.featuresChanged || !entry.qualificationPublished;
                entry.statsTooltipTick = -1;
                entry.qualificationTooltip = null;
            }
            if (!changed) return;
            ThingWithComps secondary = BeginAccessInvalidation(pawn);
            FinishAccessInvalidation(pawn, secondary);
        }

        internal static bool TryGetQualificationDisplay(Pawn pawn, out bool unrestricted)
        {
            unrestricted = false;
            if (pawn?.health == null || pawn.Dead) return false;
            if (pawn.Spawned)
            {
                if (!TryGetEntry(pawn, out Entry entry) || !entry.qualified) return false;
                unrestricted = entry.unrestricted;
                return true;
            }
            // Character cards also show caravan/world pawns. Resolve only the opened card,
            // using the same cached access sources; never create map combat/render registration.
            if (RimKataEligibility.PlayerFaction == null) return false;
            using var relation = new RimKataEligibility.RelationScope(pawn);
            unrestricted = RimKataTargetAccess.IsEnabled(pawn);
            return RimKataEligibility.FactionEffectsEnabled(pawn)
                && (unrestricted || HasAnyAccessSource(pawn));
        }

        internal static string GetQualificationTooltip(Pawn pawn)
        {
            if (!TryGetQualificationDisplay(pawn, out bool unrestricted)) return string.Empty;
            Entry entry = entries.GetValue(pawn, CreateEntry);
            lock (entry)
            {
                if (entry.unrestricted != unrestricted) entry.qualificationTooltip = null;
                entry.unrestricted = unrestricted;
                // A pawn kept qualified by another source needs no continuous stat reads.
                // Refresh this display-only reason lazily on hover, at most once per interval.
                int tick = Find.TickManager?.TicksGame ?? 0;
                if (RimKataStatActivation.Enabled && (entry.statsTooltipTick < 0
                    || tick < entry.statsTooltipTick || tick - entry.statsTooltipTick >= 250))
                {
                    bool stats = RimKataStatActivation.ReadQualified(pawn, monitor: false);
                    if (stats != entry.statsQualified) entry.qualificationTooltip = null;
                    entry.statsQualified = stats;
                    entry.statsTooltipTick = tick;
                }
                if (entry.qualificationTooltip != null) return entry.qualificationTooltip;
                // Access checks short-circuit. Complete the other cached reasons only on hover.
                ResolveRimKataGene(pawn, entry);
                ResolveAmpoule(pawn, entry);
                ResolvePsycast(pawn, entry);
                ResolveRole(pawn, entry);
                ResolveDependencyGene(pawn, entry);
                ResolvePersonalSources(pawn, entry);
                var text = new StringBuilder("KRWF_RimKata_QualificationDescription".Translate());
                text.Append("\n\n").Append("KRWF_RimKata_QualificationRequirements".Translate()
                    .Colorize(UnityEngine.Color.yellow));
                if (unrestricted) text.Append("\n- ").Append("KRWF_RimKata_RemoveRestrictions".Translate()
                    .Colorize(ColoredText.NameColor));
                if (entry.hasAmpoule) text.Append("\n- RimKata-A");
                if (entry.hasPsycast) text.Append("\n- RimKata-P");
                if (entry.hasRole) text.Append("\n- RimKata-I");
                if (entry.hasRimKataGene) text.Append("\n- RimKata-G");
                if (entry.hasDependencyGene) text.Append("\n- ").Append("KRWF_RimKata_EnableSerumDependency".Translate());
                if (entry.skillsQualified) text.Append("\n- ").Append("SkillLevel".Translate().CapitalizeFirst());
                if (RimKataStatActivation.Enabled && entry.statsQualified)
                    text.Append("\n- ").Append("KRWF_RimKata_StatQualification".Translate());
                if (entry.qualifyingTraits.Length != 0)
                {
                    var labels = new string[entry.qualifyingTraits.Length];
                    for (int i = 0; i < labels.Length; i++) labels[i] = entry.qualifyingTraits[i].LabelCap;
                    text.Append("\n- ").Append("KRWF_RimKata_QualificationTraits".Translate(string.Join(", ", labels)));
                }
                return entry.qualificationTooltip = text.ToString();
            }
        }

        private static void UpdateRegisteredUser(Pawn pawn, bool hasAccess)
        {
            if (pawn == null)
            {
                return;
            }

            hasAccess |= RimKataFeatureAccess.HasAnyFeatureAccess(pawn);
            if (hasAccess)
            {
                RegisteredUser registeredUser = registeredUsers.GetValue(
                    pawn,
                    CreateRegisteredUser);
                registeredUser.secondaryWeapon =
                    RimKataSecondaryWeaponRegistry.CurrentRegistry?.Get(pawn);
            }
            else
            {
                registeredUsers.Remove(pawn);
            }
            PublishAccess(pawn, hasAccess);
        }

        private static void ResolveRimKataGene(Pawn pawn, Entry entry)
        {
            if (entry.rimKataGeneKnown)
            {
                return;
            }

            entry.hasRimKataGene = RimKataActivationSettings.GEnabled
                && ModsConfig.BiotechActive
                && pawn.genes != null
                && RimKataDefOf.RimKata_G != null
                && pawn.genes.HasActiveGene(RimKataDefOf.RimKata_G);
            entry.rimKataGeneKnown = true;
        }

        private static void ResolveAmpoule(Pawn pawn, Entry entry)
        {
            if (entry.ampouleKnown)
            {
                return;
            }

            entry.hasAmpoule = RimKataActivationSettings.AEnabled
                && RimKataDefOf.RimKata_A_Effect != null
                && pawn.health?.hediffSet?.HasHediff(RimKataDefOf.RimKata_A_Effect) == true;
            entry.ampouleKnown = true;
        }

        private static void ResolvePsycast(Pawn pawn, Entry entry)
        {
            if (entry.psycastKnown)
            {
                return;
            }

            entry.hasPsycast = RimKataActivationSettings.PEnabled
                && ModsConfig.RoyaltyActive
                && RimKataDefOf.RimKata_P != null
                && pawn.abilities?.GetAbility(RimKataDefOf.RimKata_P, true) != null;
            entry.psycastKnown = true;
        }

        private static void ResolveRole(Pawn pawn, Entry entry)
        {
            if (entry.roleKnown)
            {
                return;
            }

            entry.hasRole = RimKataActivationSettings.IEnabled
                && ModsConfig.IdeologyActive
                && RimKataDefOf.RimKata_I != null
                && pawn.Ideo?.GetRole(pawn)?.def == RimKataDefOf.RimKata_I;
            entry.roleKnown = true;
        }

        private static void ResolveDependencyGene(Pawn pawn, Entry entry)
        {
            if (entry.dependencyGeneKnown)
            {
                return;
            }

            GeneDef geneDef = RimKataAnomalyUtility.DependencyGeneDef;
            Gene gene = geneDef == null || !RimKataActivationSettings.DependencyEnabled
                ? null : pawn.genes?.GetGene(geneDef);
            entry.dependencyGene = gene as Gene_MindNumbSerumDependency;
            entry.hasDependencyGene = gene?.Active == true;
            entry.dependencyGeneKnown = true;
        }

        private static bool ScanForOvercomingBond(Pawn pawn)
        {
            if (pawn.relations?.DirectRelations != null)
            {
                for (int i = 0; i < pawn.relations.DirectRelations.Count; i++)
                {
                    if (IsOvercomingRelation(pawn.relations.DirectRelations[i].def))
                    {
                        return true;
                    }
                }
            }

            if (pawn.relations?.VirtualRelations != null)
            {
                for (int i = 0; i < pawn.relations.VirtualRelations.Count; i++)
                {
                    if (IsOvercomingRelation(pawn.relations.VirtualRelations[i].def))
                    {
                        return true;
                    }
                }
            }

            ResolveAnomalyDefs();
            return psychicBondDef != null && pawn.health?.hediffSet?.HasHediff(psychicBondDef) == true;
        }

        private static bool IsOvercomingRelation(PawnRelationDef relation)
        {
            return relation == PawnRelationDefOf.Lover
                || relation == PawnRelationDefOf.Fiance
                || relation == PawnRelationDefOf.Spouse;
        }

        private static void ResolveAnomalyDefs()
        {
            if (anomalyDefsResolved)
            {
                return;
            }

            mindNumbSerumDef = DefDatabase<HediffDef>.GetNamedSilentFail("MindNumbSerum");
            psychicBondDef = DefDatabase<HediffDef>.GetNamedSilentFail("PsychicBond");
            anomalyDefsResolved = true;
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.DeSpawn))]
    internal static class Patch_PawnDeSpawn_RimKataEligibilityCache
    {
        private static void Prefix(Pawn __instance, out bool __state)
        {
            __state = __instance.Spawned;
        }

        private static Exception Finalizer(Pawn __instance, bool __state, Exception __exception)
        {
            // publishedMap retains the old map even after the native despawn clears Map.
            // A cancelled despawn, or a callback that has already respawned the pawn,
            // must retain its current qualification and participants.
            if (__state && !__instance.Spawned)
            {
                try { RimKataEligibilityCache.NotifyPawnDespawned(__instance); }
                catch (Exception exception)
                {
                    Log.Error("[RimKata] Could not finish qualification cleanup after despawning pawn "
                        + __instance.thingIDNumber + ": " + exception);
                }
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(Pawn_GeneTracker), "Notify_GenesChanged")]
    public static class Patch_PawnGeneTracker_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn)
        {
            RimKataEligibilityCache.InvalidateGenes(___pawn);
        }
    }

    [HarmonyPatch]
    internal static class Patch_PawnMutantTracker_RimKataTargetAccess
    {
        private static bool Prepare() => ModsConfig.AnomalyActive;

        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Pawn_MutantTracker), nameof(Pawn_MutantTracker.Turn));
            yield return AccessTools.Method(typeof(Pawn_MutantTracker), nameof(Pawn_MutantTracker.Revert));
        }

        private static void Postfix(Pawn ___pawn)
        {
            // Revert has already cleared pawn.mutant; both transitions must refresh the target.
            RimKataEligibilityCache.NotifyTargetChanged(___pawn);
        }
    }

    [HarmonyPatch(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.SetXenotype))]
    internal static class Patch_PawnGeneTracker_SetXenotype_RimKataTargetAccess
    {
        private static void Postfix(Pawn ___pawn)
        {
            RimKataEligibilityCache.NotifyTargetChanged(___pawn);
        }
    }

    [HarmonyPatch(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.SetXenotypeDirect))]
    internal static class Patch_PawnGeneTracker_SetXenotypeDirect_RimKataTargetAccess
    {
        private static void Postfix(Pawn ___pawn)
        {
            RimKataEligibilityCache.NotifyTargetChanged(___pawn);
        }
    }

    // These operations can set the custom name after their last gene notification.
    [HarmonyPatch(typeof(GeneUtility), nameof(GeneUtility.ReimplantXenogerm))]
    internal static class Patch_GeneUtility_Reimplant_RimKataTargetAccess
    {
        private static void Postfix(Pawn recipient)
        {
            RimKataEligibilityCache.NotifyTargetChanged(recipient);
        }
    }

    [HarmonyPatch(typeof(GeneUtility), nameof(GeneUtility.ImplantXenogermItem))]
    internal static class Patch_GeneUtility_ImplantItem_RimKataTargetAccess
    {
        private static void Postfix(Pawn pawn)
        {
            RimKataEligibilityCache.NotifyTargetChanged(pawn);
        }
    }

    [HarmonyPatch(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.GainAbility))]
    public static class Patch_PawnAbilityTracker_Gain_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn, AbilityDef __0)
        {
            if (__0 == RimKataDefOf.RimKata_P)
            {
                RimKataEligibilityCache.InvalidatePsycast(___pawn);
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.RemoveAbility))]
    public static class Patch_PawnAbilityTracker_Remove_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn, AbilityDef __0)
        {
            if (__0 == RimKataDefOf.RimKata_P)
            {
                RimKataEligibilityCache.InvalidatePsycast(___pawn);
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.SetIdeo))]
    public static class Patch_PawnIdeoTracker_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn)
        {
            RimKataEligibilityCache.InvalidateRole(___pawn);
        }
    }

    [HarmonyPatch(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.Assign))]
    public static class Patch_PreceptRoleMulti_Assign_RimKataEligibilityCache
    {
        public static void Postfix(Precept_RoleMulti __instance, Pawn p)
        {
            if (__instance?.def == RimKataDefOf.RimKata_I)
            {
                RimKataEligibilityCache.InvalidateRole(p);
            }
        }
    }

    [HarmonyPatch(typeof(Precept_RoleMulti), nameof(Precept_RoleMulti.Unassign))]
    public static class Patch_PreceptRoleMulti_Unassign_RimKataEligibilityCache
    {
        public static void Postfix(Precept_RoleMulti __instance, Pawn p)
        {
            if (__instance?.def == RimKataDefOf.RimKata_I)
            {
                RimKataEligibilityCache.InvalidateRole(p);
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_HediffChanged))]
    public static class Patch_PawnHealthTracker_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn, Hediff __0)
        {
            RimKataWeaponEffectStats.NotifyHealthChanged(___pawn, __0);
            if (RimKataDualWeaponController.HasExecutionFailures && !RimKataWeaponEffects.IsInternalHealthChange(___pawn))
                RimKataDualWeaponController.NotifyCombatInputsChanged(___pawn);
            if (__0?.Part != null)
            {
                RimKataWeaponSlotUtility.InvalidateCombatVerbCache(___pawn);
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.AddHediff), new Type[]
    {
        typeof(Hediff),
        typeof(BodyPartRecord),
        typeof(DamageInfo?),
        typeof(DamageWorker.DamageResult)
    })]

    public static class Patch_PawnHealthTracker_AddHediff_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn, Hediff __0)
        {
            RimKataWeaponEffectStats.NotifyHealthChanged(___pawn, __0);
            if (RimKataDualWeaponController.HasExecutionFailures && !RimKataWeaponEffects.IsInternalHealthChange(___pawn))
                RimKataDualWeaponController.NotifyCombatInputsChanged(___pawn);
            RimKataSecondaryHandRequirement.NotifyHealthChanged(___pawn, __0);
            RimKataEligibilityCache.InvalidateHediff(___pawn, __0?.def);
            RimKataSecondaryHandRequirement.NotifyMissingPartAdded(___pawn, __0);
            RimKataStrengthUtility.NotifyHediffChanged(___pawn, __0);
            if (__0?.def?.defName == "MindNumbSerum")
            {
                Gene_MindNumbSerumDependency gene =
                    RimKataAnomalyUtility.DependencyGene(___pawn);
                if (gene?.Active == true)
                {
                    gene.ResetWithoutSerumTicks();
                }
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.RemoveHediff))]
    public static class Patch_PawnHealthTracker_RemoveHediff_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn, Hediff __0)
        {
            RimKataWeaponEffectStats.NotifyHealthChanged(___pawn, __0);
            if (RimKataDualWeaponController.HasExecutionFailures && !RimKataWeaponEffects.IsInternalHealthChange(___pawn))
                RimKataDualWeaponController.NotifyCombatInputsChanged(___pawn);
            RimKataSecondaryHandRequirement.NotifyHealthChanged(___pawn, __0);
            RimKataEligibilityCache.InvalidateHediff(___pawn, __0?.def);
            RimKataStrengthUtility.NotifyHediffChanged(___pawn, __0);
        }
    }

    [HarmonyPatch(typeof(Pawn_RelationsTracker), "GainedOrLostDirectRelation")]
    public static class Patch_PawnRelationsTracker_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn)
        {
            RimKataEligibilityCache.InvalidateRelations(___pawn);
        }
    }

    [HarmonyPatch(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.RemoveRelation))]
    public static class Patch_PawnRelationsTracker_RemoveVirtual_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn)
        {
            RimKataEligibilityCache.InvalidateRelations(___pawn);
        }
    }

    [HarmonyPatch(typeof(Pawn_RelationsTracker), "CleanupVirtualRelationReferences")]
    public static class Patch_PawnRelationsTracker_CleanupVirtual_RimKataEligibilityCache
    {
        public static void Postfix(Pawn ___pawn)
        {
            RimKataEligibilityCache.InvalidateRelations(___pawn);
        }
    }
}
