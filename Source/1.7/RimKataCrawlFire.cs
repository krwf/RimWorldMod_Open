using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    internal sealed class RimKataCrawlFireEntry : IAttackTargetSearcher
    {
        internal RimKataDownedWeaponState record;
        internal RimKataCrawlFireMapComponent owner;
        internal Verb verb;
        internal Thing target;
        internal bool casting;
        internal bool starting;
        internal bool fired;
        internal bool removed;
        internal int nextSearchTick;
        internal int cooldownTicks;

        public Thing Thing => record.pawn;
        public Verb CurrentEffectiveVerb => verb;
        public LocalTargetInfo LastAttackedTarget => record.pawn.LastAttackedTarget;
        public int LastAttackTargetTick => record.pawn.LastAttackTargetTick;
    }

    public sealed class RimKataCrawlFireMapComponent : MapComponent
    {
        private readonly List<RimKataCrawlFireEntry> moving = new List<RimKataCrawlFireEntry>();

        public RimKataCrawlFireMapComponent(Map map) : base(map) { }

        internal void Add(RimKataCrawlFireEntry entry) => moving.Add(entry);

        public override void MapComponentTick()
        {
            for (int i = moving.Count - 1; i >= 0; i--)
            {
                RimKataCrawlFireEntry entry = moving[i];
                try
                {
                    if (!entry.removed) RimKataCrawlFireUtility.Tick(entry);
                }
                catch (Exception exception) { RimKataCrawlFireUtility.FailTick(entry, exception); }
                if (entry.removed) moving.RemoveAt(i);
            }
        }

        public override void MapRemoved()
        {
            for (int i = moving.Count - 1; i >= 0; i--)
                RimKataCrawlFireUtility.NotifyPathStopped(moving[i].record.pawn);
            moving.Clear();
            RimKataCrawlFireUtility.ForgetMap(map);
            base.MapRemoved();
        }
    }

    public sealed class Stance_RimKataCrawlWarmup : Stance_Warmup
    {
        public Stance_RimKataCrawlWarmup() { }
        public Stance_RimKataCrawlWarmup(int ticks, LocalTargetInfo target, Verb verb)
            : base(ticks, target, verb) { }

        public override bool StanceBusy => false;

        public override void StanceTick()
        {
            if (!RimKataCrawlFireUtility.CanContinue(verb))
            {
                try { RimKataCrawlFireUtility.CancelCast(verb); }
                finally { if (stanceTracker.curStance == this) Interrupt(); }
                return;
            }
            base.StanceTick();
        }
    }

    internal static class RimKataCrawlFireUtility
    {
        internal static Func<Verb, RimKataPreparedWeaponValues, float> ResolveOriginalWarmup;
        private sealed class Aim
        {
            internal ThingWithComps weapon;
            internal LocalTargetInfo target;
        }

        private static readonly Dictionary<Pawn, RimKataDownedWeaponState> Retained =
            new Dictionary<Pawn, RimKataDownedWeaponState>();
        private static readonly Dictionary<Pawn, RimKataCrawlFireEntry> Moving =
            new Dictionary<Pawn, RimKataCrawlFireEntry>();
        private static readonly Dictionary<Verb, RimKataCrawlFireEntry> Verbs =
            new Dictionary<Verb, RimKataCrawlFireEntry>(RimKataReferenceComparer<Verb>.Instance);
        private static readonly HashSet<ThingWithComps> Weapons = new HashSet<ThingWithComps>();
        private static readonly ConcurrentDictionary<Pawn, Aim> Aims = new ConcurrentDictionary<Pawn, Aim>();
        private static volatile bool hasAims;
        private static readonly Dictionary<Map, HashSet<Pawn>> FireOverrides = new Dictionary<Map, HashSet<Pawn>>();

        internal static void ClearRuntime()
        {
            RimKataCrawlFireHits.ClearRuntime();
            foreach (RimKataCrawlFireEntry entry in Moving.Values) entry.removed = true;
            foreach (var record in Retained.Values) record.fireOverrideMap = null;
            Retained.Clear();
            Moving.Clear();
            Verbs.Clear();
            Weapons.Clear();
            foreach (Pawn pawn in Aims.Keys) RimKataResponseVisualParticipantCache.ClearCrawl(pawn);
            Aims.Clear();
            hasAims = false;
            FireOverrides.Clear();
        }

        internal static bool IsCrawlVerb(Verb verb) =>
            Verbs.Count != 0 && verb != null && Verbs.ContainsKey(verb);

        internal static bool CanStartCast(Verb verb) =>
            Verbs.Count != 0 && verb != null && Verbs.TryGetValue(verb, out var entry)
            && entry.starting && CanContinue(entry);

        internal static bool IsCrawlWeapon(ThingWithComps weapon) =>
            Weapons.Count != 0 && weapon != null && Weapons.Contains(weapon);


        internal static bool TryGetCooldownIndicator(Pawn pawn, out Verb verb,
            out LocalTargetInfo target, out int ticks)
        {
            verb = null;
            target = LocalTargetInfo.Invalid;
            ticks = 0;
            if (!hasAims || pawn == null || !Moving.TryGetValue(pawn, out var entry)
                || entry.removed || entry.casting || !entry.fired || entry.verb.Bursting
                || !Aims.TryGetValue(pawn, out Aim aim)
                || pawn.stances?.curStance is Stance_Cooldown) return false;
            ticks = entry.record.nextFireTick - Find.TickManager.TicksGame;
            if (ticks <= 0) return false;
            verb = entry.verb;
            target = aim.target;
            return true;
        }

        internal static void NotifyRetained(Pawn pawn)
        {
            if (!RimKataDownedWeaponUtility.TryGet(pawn, out RimKataDownedWeaponState record)) return;
            NotifyReleased(pawn);
            // Actual ownership survives a failed external reset. Only a completed
            // preparation may enter the firing loop; retry at the next explicit restore.
            Retained[pawn] = record;
            Weapons.Add(record.weapon);
            record.firePreparationFailed = true;
            try
            {
                if (RimKataCombatStatePresenceCache.TryGetOwner(pawn, out RimKataMapComponent owner))
                {
                    RimKataPawnCombatState state = owner.GetState(pawn, false);
                    state?.CancelDraftedFire(false);
                    state?.CancelWeaponCycles();
                }
                Verb verb = record.weapon.TryGetComp<CompEquippable>()?.PrimaryVerb;
                if (verb != null)
                {
                    // A loaded native burst can resume before its movement gate has been restored.
                    if (verb.state == VerbState.Bursting)
                        record.nextFireTick = Math.Max(record.nextFireTick,
                            Find.TickManager.TicksGame + NativeCooldown(pawn, verb));
                    if (pawn.stances?.curStance is Stance_Warmup warmup && warmup.verb == verb)
                        warmup.Interrupt();
                    Reset(verb);
                }
                TrackFireOverride(record);
                record.firePreparationFailed = false;
                NotifyPathStarted(pawn);
            }
            catch (Exception exception)
            {
                record.firePreparationFailed = true;
                ReportFailure(record, exception);
            }
        }

        internal static void NotifyReleased(Pawn pawn)
        {
            if (pawn == null) return;
            if (Moving.Count != 0) NotifyPathStopped(pawn);
            if (Retained.Count == 0 || !Retained.TryGetValue(pawn, out var record)) return;
            Weapons.Remove(record.weapon);
            Retained.Remove(pawn);
            RemoveFireOverride(record);
        }

        internal static void NotifySettingsChanged()
        {
            foreach (Pawn pawn in new List<Pawn>(Retained.Keys))
            {
                if (Retained.TryGetValue(pawn, out var record)) TrackFireOverride(record);
                NotifyPathStopped(pawn);
                NotifyPathStarted(pawn);
            }
        }

        internal static void NotifyPathStarted(Pawn pawn)
        {
            if (Retained.Count == 0 || pawn == null || Moving.ContainsKey(pawn)
                || !Retained.TryGetValue(pawn, out RimKataDownedWeaponState record)
                || record.firePreparationFailed || !record.activeDowned || !record.fireAllowed || !pawn.Spawned || !pawn.Downed
                || pawn.pather?.Moving != true || !pawn.Crawling
                || RimKataTemporaryInactivity.IsInactive(pawn)
                || !RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.CrawlFire)
                || !RimKataGroundPoseHead.Supports(pawn))
                return;
            Verb verb = record.weapon.TryGetComp<CompEquippable>()?.PrimaryVerb;
            if (verb == null || verb.IsMeleeAttack) return;
            var entry = new RimKataCrawlFireEntry
            {
                record = record,
                verb = verb,
                owner = pawn.Map.GetComponent<RimKataCrawlFireMapComponent>()
            };
            Moving[pawn] = entry;
            Verbs[verb] = entry;
            entry.owner.Add(entry);
        }

        internal static void NotifyPathStopped(Pawn pawn)
        {
            if (pawn == null || Moving.Count == 0 || !Moving.TryGetValue(pawn, out var entry)) return;
            try { Cancel(entry); }
            catch (Exception exception) { ReportFailure(entry, exception); }
            finally
            {
                entry.removed = true;
                Moving.Remove(pawn);
                Verbs.Remove(entry.verb);
                RimKataPreparedWeaponData.Restore(entry.verb);
            }
        }

        private static bool ActuallyMoving(Pawn pawn, bool firing = false) =>
            pawn.Spawned && !pawn.Dead && pawn.Downed && pawn.Crawling
            && pawn.pather?.MovingNow == true
            && pawn.pather.LastMovedTick >= Find.TickManager.TicksGame - (firing ? 0 : 1)
            && pawn.stances?.stunner.Stunned != true
            && !RimKataTemporaryInactivity.IsInactive(pawn);

        internal static bool CanContinue(Verb verb) =>
            Verbs.Count != 0 && verb != null && Verbs.TryGetValue(verb, out var entry) && CanContinue(entry);

        private static bool CanContinue(RimKataCrawlFireEntry entry) =>
            !entry.removed && entry.casting && entry.record.activeDowned && entry.record.fireAllowed
            && !entry.record.weapon.Destroyed && ActuallyMoving(entry.record.pawn, firing: true)
            && ValidTarget(entry, entry.target);

        private static bool ValidTarget(RimKataCrawlFireEntry entry, Thing target) =>
            target != null && target.Spawned && !target.Destroyed
            && target.Map == entry.record.pawn.Map
            && RimKataTargeting.IsAutomaticEnemy(entry.record.pawn, target)
            && (!(target is Pawn targetPawn) || RimKataTargeting.IsPawnTargetStateValid(targetPawn));

        internal static void Tick(RimKataCrawlFireEntry entry)
        {
            Pawn pawn = entry.record.pawn;
            if (!entry.record.activeDowned || !pawn.Spawned || !pawn.Downed || pawn.Dead
                || entry.record.weapon.Destroyed || pawn.pather?.Moving != true || !pawn.Crawling)
            {
                NotifyPathStopped(pawn);
                return;
            }
            if (!entry.record.fireAllowed || !ActuallyMoving(pawn, firing: true)
                || (pawn.stances.curStance.StanceBusy
                    && !(pawn.stances.curStance is Stance_RimKataCrawlWarmup)))
            {
                Cancel(entry);
                return;
            }
            if (entry.casting)
            {
                if (!ValidTarget(entry, entry.target)) Cancel(entry);
                else if (entry.verb.state == VerbState.Bursting
                    || pawn.stances.curStance is Stance_RimKataCrawlWarmup)
                    return;
                else FinishBurst(entry);
            }
            int now = Find.TickManager.TicksGame;
            if (now < entry.record.nextFireTick || now < entry.nextSearchTick) return;
            if (!RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.CrawlFire))
            {
                NotifyPathStopped(pawn);
                return;
            }
            RimKataPreparedWeaponData.Bind(entry.verb);
            if (!entry.verb.Available() || entry.verb.ApparelPreventsShooting())
            {
                Cancel(entry);
                entry.nextSearchTick = now + 30;
                return;
            }
            if (!ValidTarget(entry, entry.target) || !entry.verb.CanHitTarget(entry.target))
            {
                IAttackTarget target = AttackTargetFinder.BestShootTargetFromCurrentPosition(entry,
                    TargetScanFlags.NeedLOSToAll | TargetScanFlags.NeedThreat | TargetScanFlags.NeedAutoTargetable,
                    thing => ValidTarget(entry, thing) && entry.verb.CanHitTarget(thing));
                entry.target = target?.Thing;
            }
            if (entry.target == null)
            {
                ClearAim(pawn);
                entry.nextSearchTick = now + 30;
                return;
            }
            entry.cooldownTicks = NativeCooldown(pawn, entry.verb);
            entry.casting = true;
            entry.fired = false;
            Aims[pawn] = new Aim { weapon = entry.record.weapon, target = entry.target };
            hasAims = true;
            RimKataResponseVisualParticipantCache.PublishCrawl(pawn, entry.record.weapon, entry.target);
            bool started;
            entry.starting = true;
            try
            {
                started = entry.verb.TryStartCastOn(entry.target, LocalTargetInfo.Invalid,
                    false, true, false, true);
            }
            finally { entry.starting = false; }
            if (!started)
            {
                Cancel(entry);
                entry.nextSearchTick = now + 30;
            }
        }

        private static int NativeCooldown(Pawn pawn, Verb verb)
        {
            float cooldown = RimKataWeaponEffectStats.AdjustedCooldownTicks(verb, pawn);
            if (!RimKataPreparedWeaponData.TryGetPrepared(verb, out var prepared))
                return Mathf.Max(1, Mathf.RoundToInt(cooldown));
            float warmup = (ResolveOriginalWarmup?.Invoke(verb, prepared) ?? prepared.OriginalWarmupSeconds)
                * RimKataWeaponEffectStats.GetStatValue(verb, pawn, StatDefOf.AimingDelayFactor) * 60f;
            return ConvertedCooldown(cooldown, warmup, prepared.TotalBurstSpacingTicks,
                prepared.TimingBurstCount);
        }

        internal static int ConvertedCooldown(float cooldown, float warmup, float spacing, int burst)
        {
            burst = Math.Max(1, burst);
            return Mathf.Max(1, Mathf.RoundToInt((warmup + cooldown + spacing) / burst)
                - Mathf.Max(0, Mathf.RoundToInt(warmup / burst)));
        }

        internal static void NotifyShot(Verb verb)
        {
            if (verb == null || Verbs.Count == 0 || !Verbs.TryGetValue(verb, out var entry)) return;
            entry.fired = true;
            entry.record.nextFireTick = Math.Max(entry.record.nextFireTick,
                Find.TickManager.TicksGame + Math.Max(1, entry.cooldownTicks));
        }

        internal static bool PrepareBurstStep(Verb verb, out RimKataCrawlFireEntry entry)
        {
            entry = null;
            if (Verbs.Count == 0 || verb == null || !Verbs.TryGetValue(verb, out entry)) return true;
            if (CanContinue(entry)) return true;
            try { Cancel(entry); }
            catch (Exception exception) { ReportFailure(entry, exception); }
            return false;
        }

        internal static void NotifyBurstStep(RimKataCrawlFireEntry entry)
        {
            // The native burst call may stop the path and remove this entry synchronously.
            if (entry != null && !entry.removed && entry.verb.state != VerbState.Bursting) FinishBurst(entry);
        }

        private static void FinishBurst(RimKataCrawlFireEntry entry)
        {
            entry.casting = false;
            if (!entry.fired)
            {
                ClearAim(entry.record.pawn);
                entry.nextSearchTick = Find.TickManager.TicksGame + 30;
            }
        }

        internal static void CancelCast(Verb verb)
        {
            if (Verbs.Count == 0 || verb == null || !Verbs.TryGetValue(verb, out var entry)) return;
            try { Cancel(entry); }
            catch (Exception exception) { ReportFailure(entry, exception); }
        }

        internal static void FailTick(RimKataCrawlFireEntry entry, Exception exception)
        {
            // A postfix can throw after a shot was already emitted. Keep the
            // shot notification's nextFireTick and isolate only this caster.
            entry.nextSearchTick = Math.Max(entry.nextSearchTick, Find.TickManager.TicksGame + 30);
            try { Cancel(entry); }
            catch (Exception cleanup)
            { exception = new AggregateException(exception, cleanup); }
            ReportFailure(entry, exception);
        }

        private static void ReportFailure(RimKataCrawlFireEntry entry, Exception exception)
            => ReportFailure(entry.record, exception);

        internal static void ReportFailure(RimKataDownedWeaponState record, Exception exception)
        {
            Pawn pawn = record.pawn;
            Log.ErrorOnce("[RimKata] Crawl firing failed for " + pawn + " with "
                + record.weapon + ".\n" + exception,
                pawn.thingIDNumber ^ record.weapon.thingIDNumber ^ 0x3A176C2);
        }

        private static void Cancel(RimKataCrawlFireEntry entry)
        {
            Pawn pawn = entry.record.pawn;
            bool reset = entry.casting || entry.verb.state == VerbState.Bursting;
            entry.casting = false;
            entry.starting = false;
            entry.target = null;
            try { ClearAim(pawn); }
            finally
            {
                try
                {
                    if (pawn.stances?.curStance is Stance_RimKataCrawlWarmup warmup && warmup.verb == entry.verb)
                        warmup.Interrupt();
                }
                finally { if (reset) Reset(entry.verb); }
            }
        }

        private static void Reset(Verb verb)
        {
            try { verb.Reset(); }
            catch
            {
                // This owned cast was explicitly cancelled. A failing external
                // Reset must not leave its old burst running outside our registry.
                verb.state = VerbState.Idle;
                throw;
            }
            finally { RimKataPreparedWeaponData.Restore(verb); }
        }

        private static void ClearAim(Pawn pawn)
        {
            if (Aims.TryRemove(pawn, out _) && Aims.IsEmpty) hasAims = false;
            RimKataResponseVisualParticipantCache.ClearCrawl(pawn);
        }

        internal static void NotifyHit(Thing victim, DamageInfo info, DamageWorker.DamageResult result)
        {
            if (Retained.Count == 0 || !(victim is Pawn) || !(info.Instigator is Pawn shooter)
                || info.Def?.isRanged != true
                || result == null || (result.totalDamageDealt <= 0f && result.hitThing != victim)
                || !Retained.TryGetValue(shooter, out var record) || record.hasHitWhileCrawling
                || info.Weapon != record.weapon.def
                || !ActuallyMoving(shooter)
                || !RimKataCrawlFireHits.IsTrackedHit(record, victim))
                return;
            record.hasHitWhileCrawling = true;
        }

        internal static bool IsThreateningCrawler(Pawn pawn) =>
            Retained.Count != 0 && Retained.TryGetValue(pawn, out var record)
            && record.activeDowned && record.hasHitWhileCrawling && !record.weapon.Destroyed
            && ActuallyMoving(pawn);

        internal static IEnumerable<Gizmo> AddGizmos(Pawn pawn, IEnumerable<Gizmo> original)
        {
            if (Retained.Count == 0 || !Retained.TryGetValue(pawn, out var record)
                || !pawn.Downed || pawn.Faction != Faction.OfPlayer || pawn.IsPrisoner)
                return original;
            return AppendFireAtWill(pawn, record, original);
        }

        private static IEnumerable<Gizmo> AppendFireAtWill(
            Pawn pawn, RimKataDownedWeaponState record, IEnumerable<Gizmo> original)
        {
            foreach (Gizmo gizmo in original) yield return gizmo;
            yield return new Command_Toggle
            {
                defaultLabel = "CommandFireAtWillLabel".Translate(),
                defaultDesc = "CommandFireAtWillDesc".Translate(),
                icon = TexCommand.FireAtWill,
                isActive = () => record.fireAllowed,
                toggleAction = () => RimKataMultiplayerCommands.SetCrawlFireAllowed(pawn, !record.fireAllowed)
            };
        }

        internal static void SetFireAllowed(Pawn pawn, bool allowed)
        {
            if (pawn?.Downed != true || !Retained.TryGetValue(pawn, out var record)) return;
            record.fireAllowed = allowed;
            TrackFireOverride(record);
            if (!allowed) NotifyPathStopped(pawn);
            else NotifyPathStarted(pawn);
        }

        internal static void NotifyFactionChanged(Pawn pawn)
        {
            if (Retained.Count != 0 && pawn != null && Retained.TryGetValue(pawn, out var record))
                TrackFireOverride(record);
        }

        internal static void NotifyFactionRelationsChanged(Faction faction)
        {
            if (Retained.Count == 0 || faction == null) return;
            foreach (RimKataDownedWeaponState record in Retained.Values)
                if (record.pawn.Faction == faction) TrackFireOverride(record);
        }

        private static void RemoveFireOverride(RimKataDownedWeaponState record)
        {
            Map owner = record.fireOverrideMap;
            if (owner == null) return;
            record.fireOverrideMap = null;
            if (FireOverrides.TryGetValue(owner, out var pawns) && pawns.Remove(record.pawn) && pawns.Count == 0)
                FireOverrides.Remove(owner);
        }

        private static void TrackFireOverride(RimKataDownedWeaponState record)
        {
            Map map = record.pawn.Map;
            bool overridden = map != null && record.fireAllowed != (RimKataTargetAccess.SettingsFor(record.pawn)
                ?.crawlFireDefaultAllowed ?? RimKataSettings.DefaultCrawlFireDefaultAllowed);
            if (overridden && map == record.fireOverrideMap) return;
            RemoveFireOverride(record);
            if (!overridden) return;
            if (!FireOverrides.TryGetValue(map, out var pawns))
                FireOverrides[map] = pawns = new HashSet<Pawn>();
            pawns.Add(record.pawn);
            record.fireOverrideMap = map;
        }

        internal static void NotifyCombatEnded(Map map) => ClearFireOverrides(map, reset: true);
        internal static void ForgetMap(Map map) => ClearFireOverrides(map, reset: false);

        private static void ClearFireOverrides(Map map, bool reset)
        {
            if (!FireOverrides.TryGetValue(map, out HashSet<Pawn> pawns)) return;
            FireOverrides.Remove(map);
            foreach (Pawn pawn in pawns)
                if (Retained.TryGetValue(pawn, out var record) && record.fireOverrideMap == map)
                {
                    record.fireOverrideMap = null;
                    if (!reset) continue;
                    record.fireAllowed = RimKataTargetAccess.SettingsFor(pawn)?.crawlFireDefaultAllowed
                        ?? RimKataSettings.DefaultCrawlFireDefaultAllowed;
                    if (record.fireAllowed) NotifyPathStarted(pawn);
                    else NotifyPathStopped(pawn);
                }
        }

    }

    [HarmonyPatch(typeof(Verb), "TryCastNextBurstShot")]
    internal static class Patch_Verb_RimKataCrawlBurst
    {
        private static bool Prefix(Verb __instance, out RimKataCrawlFireEntry __state)
            => RimKataCrawlFireUtility.PrepareBurstStep(__instance, out __state);

        private static void Postfix(RimKataCrawlFireEntry __state)
            => RimKataCrawlFireUtility.NotifyBurstStep(__state);
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.Notify_UsedVerb))]
    internal static class Patch_Pawn_RimKataCrawlShot
    {
        private static void Postfix(Verb __1) => RimKataCrawlFireUtility.NotifyShot(__1);
    }

    [HarmonyPatch(typeof(Thing), nameof(Thing.TakeDamage))]
    internal static class Patch_Thing_RimKataCrawlHit
    {
        private static void Postfix(Thing __instance, DamageInfo dinfo, DamageWorker.DamageResult __result)
            => RimKataCrawlFireUtility.NotifyHit(__instance, dinfo, __result);
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.CanAttackWhileCrawling), MethodType.Getter)]
    internal static class Patch_Pawn_RimKataCrawlingThreat
    {
        private static void Postfix(Pawn __instance, ref bool __result)
        {
            if (!__result) __result = RimKataCrawlFireUtility.IsThreateningCrawler(__instance);
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.GetGizmos))]
    internal static class Patch_Pawn_RimKataCrawlFireGizmo
    {
        private static void Postfix(Pawn __instance, ref IEnumerable<Gizmo> __result)
        {
            var hold = RimKataSubdueUtility.Get(__instance);
            __result = hold != null ? RimKataSubdueGizmos.ForPawn(__result, hold)
                : RimKataCrawlFireUtility.AddGizmos(__instance, __result);
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.DeSpawn))]
    internal static class Patch_Pawn_RimKataCrawlFireDespawn
    {
        private static void Prefix(Pawn __instance) => RimKataCrawlFireUtility.NotifyReleased(__instance);
    }
}
