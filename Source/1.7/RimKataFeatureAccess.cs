using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    // Prepared once at settings boundaries. Pawn events publish masks; combat getters
    // never scan conditions, read stats, prepare weapons or perform file I/O.
    internal static class RimKataFeatureAccess
    {
        private sealed class Prepared
        {
            internal readonly RimKataFeatureActivationRule[] rules = new RimKataFeatureActivationRule[22];
            internal readonly byte[] sources = new byte[22];
            internal readonly HashSet<string> stats = new HashSet<string>(StringComparer.Ordinal);
            internal bool hasRules;
        }
        private sealed class Result { internal uint mask; internal bool reading; }
        private struct StatValue
        {
            internal bool known;
            internal float value;
            internal RimKataActivationStatItem.ReadResult result;
        }
        private static readonly Dictionary<RimKataSettings, Prepared> prepared = new Dictionary<RimKataSettings, Prepared>();
        private static readonly HashSet<SkillDef> skills = new HashSet<SkillDef>();
        private static readonly HashSet<string> statKeys = new HashSet<string>(StringComparer.Ordinal);
        private static ConditionalWeakTable<Pawn, Result> results = new ConditionalWeakTable<Pawn, Result>();
        internal static bool HasRules { get; private set; }
        internal static bool TraitsEnabled { get; private set; }
        internal static bool SkillsEnabled => skills.Count != 0;
        internal static IEnumerable<string> StatKeys => statKeys;
        internal static bool WatchesSkill(SkillDef skill) => skill != null && skills.Contains(skill);
        internal static bool AnyInterceptionConditions { get; private set; }

        internal static void Rebuild()
        {
            prepared.Clear(); skills.Clear(); statKeys.Clear();
            HasRules = TraitsEnabled = AnyInterceptionConditions = false;
            Prepare(RimKataMod.Settings);
            if (RimKataMod.Profiles?.IsInitialized == true)
                foreach (RimKataStoredProfile profile in RimKataMod.Profiles.Profiles) Prepare(profile.RuntimeSettings);
        }

        internal static void ApplySettingsChange()
        {
            PrepareSettingsChange();
            RimKataEligibilityCache.RefreshFeatureSettings();
        }

        internal static void PrepareSettingsChange()
        {
            Rebuild();
            RimKataPersonalActivation.Rebuild(RimKataMod.Settings);
            RimKataStatActivation.Rebuild(RimKataMod.Settings);
        }

        internal static void NotifyChanged(Pawn pawn)
        {
            // Preserve the owner's handoff before ordinary invalid-secondary cleanup.
            RimKataRulesOfEngagementEquipment.RefreshPawn(pawn);
            RimKataDualWieldCompat.RefreshPawn(pawn);
            RimKataWeaponSlotUtility.NotifyTargetProfileChanged(pawn);
            if (!Enabled(pawn, RimKataCombatFeature.Breach)) RimKataBreachUtility.NotifyEligibilityLost(pawn);
            if (!Enabled(pawn, RimKataCombatFeature.FlyingKick)) RimKataFlyingKick.QualificationLost(pawn);
            if (!Enabled(pawn, RimKataCombatFeature.Kick)) RimKataKick.QualificationLost(pawn);
            if (!Enabled(pawn, RimKataCombatFeature.Subdue)) RimKataSubdueUtility.NotifyEligibilityLost(pawn);
            if (!Enabled(pawn, RimKataCombatFeature.Sliding) && !Enabled(pawn, RimKataCombatFeature.ShakeOff))
                RimKataReactiveMotion.Remove(pawn);
            RimKataGroundPoseUtility.NotifyLoadoutChanged(pawn);
            if (!Enabled(pawn, RimKataCombatFeature.CrawlFire)) RimKataCrawlFireUtility.NotifyPathStopped(pawn);
            else RimKataCrawlFireUtility.NotifyPathStarted(pawn);
        }

        private static void Prepare(RimKataSettings settings)
        {
            if (settings == null || prepared.ContainsKey(settings)) return;
            Prepared next = new Prepared();
            prepared.Add(settings, next);
            if (settings.featureActivationRules == null) return;
            foreach (RimKataFeatureActivationRule original in settings.featureActivationRules)
            {
                if (original == null || (uint)original.feature >= 22 || original.SelectedCount == 0) continue;
                RimKataFeatureActivationRule rule = original.Copy();
                next.rules[(int)rule.feature] = rule;
                next.sources[(int)rule.feature] = (byte)((rule.enableRimKataA ? 1 : 0)
                    | (rule.enableRimKataP ? 2 : 0) | (rule.enableRimKataI ? 4 : 0)
                    | (rule.enableRimKataG ? 8 : 0) | (rule.enableSerumDependency ? 16 : 0));
                next.hasRules = true;
                HasRules = true;
                AnyInterceptionConditions |= rule.feature == RimKataCombatFeature.ExplosiveInterception;
                foreach (RimKataSkillActivationRule item in rule.skillActivationRules)
                    if (item.enabled && !string.IsNullOrEmpty(item.defName))
                    {
                        SkillDef def = DefDatabase<SkillDef>.GetNamedSilentFail(item.defName);
                        if (def != null) skills.Add(def);
                    }
                TraitsEnabled |= rule.traitActivationRules.Any(item => item.friendly || item.hostile);
                foreach (RimKataStatActivationRule item in rule.statActivationRules)
                    if (item.enabled && !string.IsNullOrEmpty(item.key))
                    { next.stats.Add(item.key); statKeys.Add(item.key); }
            }
        }

        private static Prepared For(Pawn pawn) =>
            HasRules ? ForSettings(RimKataTargetAccess.SettingsFor(pawn)) : null;

        private static Prepared ForSettings(RimKataSettings settings) =>
            settings != null && prepared.TryGetValue(settings, out Prepared value) && value.hasRules ? value : null;

        internal static bool NeedsStats(Pawn pawn) => For(pawn)?.stats.Count > 0
            && !RimKataTargetAccess.IsEnabled(pawn);
        internal static bool NeedsStat(Pawn pawn, string key) => For(pawn)?.stats.Contains(key) == true;
        internal static bool HasAnyFeatureAccess(Pawn pawn)
        {
            if (!HasRules || pawn == null) return false;
            // Like the existing world-pawn source snapshot: no watch registration,
            // participant publication or weapon preparation from an off-map query.
            if (!pawn.Spawned && !results.TryGetValue(pawn, out _)) RefreshPawn(pawn);
            return results.TryGetValue(pawn, out Result value) && value.mask != 0;
        }

        internal static bool Enabled(Pawn pawn, RimKataCombatFeature feature)
        {
            if (pawn?.health == null || pawn.Dead || !RimKataEligibility.FactionEffectsEnabled(pawn)) return false;
            if (feature == RimKataCombatFeature.AutoSubdue && !Enabled(pawn, RimKataCombatFeature.Subdue)) return false;
            RimKataSettings settings = RimKataTargetAccess.SettingsFor(pawn);
            RimKataFeatureActivationRule rule = HasRules ? ForSettings(settings)?.rules[(int)feature] : null;
            // Restriction release bypasses a configured condition, including its hidden
            // old checkbox. With no conditions, the visible feature OFF still applies.
            if (RimKataTargetAccess.IsEnabled(pawn)) return rule != null || RawEnabled(settings, feature);
            if (rule != null)
            {
                if (!pawn.Spawned && !results.TryGetValue(pawn, out _)) RefreshPawn(pawn);
                return results.TryGetValue(pawn, out Result value) && (value.mask & (1u << (int)feature)) != 0;
            }
            return RawEnabled(settings, feature) && RimKataEligibility.HasRimKataAccess(pawn);
        }

        internal static bool RawEnabled(RimKataSettings settings, RimKataCombatFeature feature)
        {
            if (settings == null) return feature != RimKataCombatFeature.Sliding;
            switch (feature)
            {
                case RimKataCombatFeature.SecondaryWeapon: return settings.secondaryWeaponEnabled;
                case RimKataCombatFeature.SingleShotConversion: return settings.singleShotConversionEnabled;
                case RimKataCombatFeature.RandomAttack: return settings.randomAttackEnabled;
                case RimKataCombatFeature.ExplosiveInterception: return settings.explosiveInterceptionEnabled;
                case RimKataCombatFeature.MovingFire: return settings.movingFireEnabled;
                case RimKataCombatFeature.CloseFire: return settings.closeFireEnabled;
                case RimKataCombatFeature.ProneFire: return settings.proneFireEnabled;
                case RimKataCombatFeature.CrawlFire: return settings.crawlFireEnabled;
                case RimKataCombatFeature.DirectionalFire: return settings.directionalFireEnabled;
                case RimKataCombatFeature.TargetRush: return settings.targetRushEnabled;
                case RimKataCombatFeature.Breach: return settings.breachEnabled;
                case RimKataCombatFeature.FlyingKick: return settings.flyingKickEnabled;
                case RimKataCombatFeature.Kick: return settings.kickEnabled;
                case RimKataCombatFeature.PushKick: return settings.pushKickEnabled;
                case RimKataCombatFeature.Subdue: return settings.subdueEnabled;
                case RimKataCombatFeature.AutoSubdue: return settings.autoSubdueEnabled;
                case RimKataCombatFeature.SubdueDamageTransfer: return settings.subdueDamageTransferEnabled;
                case RimKataCombatFeature.RangedDodge: return settings.rangedDodgeEnabled;
                case RimKataCombatFeature.Tumble: return settings.tumbleEnabled;
                case RimKataCombatFeature.Response: return settings.responseEnabled;
                case RimKataCombatFeature.ShakeOff: return settings.shakeOffEnabled;
                case RimKataCombatFeature.Sliding: return settings.slidingEnabled;
                default: return false;
            }
        }

        internal static bool CanOperateCombatWeapons(Pawn pawn)
            => !RimKataTemporaryInactivity.IsInactive(pawn) && HasCombatWeaponAccess(pawn);

        internal static bool HasCombatWeaponAccess(Pawn pawn)
            => RimKataEligibility.HasRimKataAccess(pawn)
                || Enabled(pawn, RimKataCombatFeature.SecondaryWeapon)
                || Enabled(pawn, RimKataCombatFeature.SingleShotConversion)
                || Enabled(pawn, RimKataCombatFeature.RandomAttack)
                || Enabled(pawn, RimKataCombatFeature.ExplosiveInterception)
                || Enabled(pawn, RimKataCombatFeature.MovingFire)
                || Enabled(pawn, RimKataCombatFeature.CloseFire)
                || Enabled(pawn, RimKataCombatFeature.ProneFire)
                || Enabled(pawn, RimKataCombatFeature.CrawlFire)
                || Enabled(pawn, RimKataCombatFeature.DirectionalFire)
                || Enabled(pawn, RimKataCombatFeature.TargetRush);

        internal static bool Forget(Pawn pawn)
        {
            if (pawn == null || !results.TryGetValue(pawn, out Result previous)) return false;
            results.Remove(pawn);
            return previous.mask != 0;
        }

        // Called by the existing source/stat/settings lifecycle, before participant
        // publication. Each enabled source is read at most once in this refresh.
        internal static bool RefreshPawn(Pawn pawn)
        {
            if (pawn?.health == null || pawn.Dead) return false;
            if (!HasRules) return Forget(pawn);
            if (!pawn.Spawned && RimKataEligibility.PlayerFaction == null) return false;
            using var relation = new RimKataEligibility.RelationScope(pawn);
            Prepared config = For(pawn);
            if (config == null) return Forget(pawn);
            Result result = results.GetValue(pawn, _ => new Result());
            if (result.reading) return false;
            uint previous = result.mask;
            if (!RimKataEligibility.FactionEffectsEnabled(pawn) || RimKataTargetAccess.IsEnabled(pawn))
            { result.mask = 0; return previous != 0; }
            result.reading = true;
            Dictionary<int, bool> sourceValues = null;
            Dictionary<string, int> skillValues = null;
            Dictionary<string, StatValue> statValues = null;
            List<Trait> traitValues = null;
            bool traitsRead = false;
            try
            {
                for (int i = 0; i < config.rules.Length; i++)
                {
                    RimKataFeatureActivationRule rule = config.rules[i];
                    uint bit = 1u << i;
                    if (rule == null) { result.mask &= ~bit; continue; }
                    try
                    {
                        bool match = true, known = true, applicable = false;
                        byte enabled = config.sources[i];
                        for (int source = 0; source < 5; source++)
                        {
                            if ((enabled & (1 << source)) == 0) continue;
                            applicable = true;
                            if (sourceValues == null) sourceValues = new Dictionary<int, bool>();
                            if (!sourceValues.TryGetValue(source, out bool value))
                            { value = ReadSource(pawn, source); sourceValues.Add(source, value); }
                            match &= value;
                        }
                        foreach (RimKataSkillActivationRule skill in rule.skillActivationRules)
                        {
                            if (!skill.enabled) continue;
                            applicable = true;
                            if (skillValues == null) skillValues = new Dictionary<string, int>(StringComparer.Ordinal);
                            if (!skillValues.TryGetValue(skill.defName ?? string.Empty, out int value))
                            {
                                SkillDef def = string.IsNullOrEmpty(skill.defName) ? null
                                    : DefDatabase<SkillDef>.GetNamedSilentFail(skill.defName);
                                value = def == null ? -1 : pawn.skills == null
                                    ? pawn.RaceProps?.Humanlike == true ? int.MinValue : -1
                                    : pawn.skills.GetSkill(def)?.Level ?? int.MinValue;
                                skillValues[skill.defName ?? string.Empty] = value;
                            }
                            if (value == int.MinValue) known = false;
                            else match &= value >= Math.Max(0, skill.requiredLevel);
                        }
                        foreach (RimKataTraitActivationRule trait in rule.traitActivationRules)
                        {
                            if (!(trait.friendly == trait.hostile ? trait.friendly
                                : RimKataEligibility.HostileFor(pawn) ? trait.hostile : trait.friendly)) continue;
                            applicable = true;
                            if (!traitsRead) { traitValues = pawn.story?.traits?.allTraits; traitsRead = true; }
                            if (traitValues == null && pawn.RaceProps?.Humanlike == true) known = false;
                            else match &= traitValues != null && traitValues.Any(value => !value.Suppressed
                                    && value.def.defName == trait.defName && value.Degree == trait.degree);
                        }
                        foreach (RimKataStatActivationRule stat in rule.statActivationRules)
                        {
                            if (!stat.enabled) continue;
                            applicable = true;
                            if (statValues == null) statValues = new Dictionary<string, StatValue>(StringComparer.Ordinal);
                            string key = stat.key ?? string.Empty;
                            if (!statValues.TryGetValue(key, out StatValue value))
                            {
                                value.known = RimKataStatActivation.TryReadValue(pawn, key, out value.value, out value.result);
                                statValues.Add(key, value);
                            }
                            if (!value.known) known = false;
                            else match &= value.result == RimKataActivationStatItem.ReadResult.Value
                                && RimKataActivationStatCatalog.Find(key)?.Compare(value.value, stat) == true;
                        }
                        // A side with no applicable selected condition does not receive
                        // an empty-AND grant and does not fall through to global OR.
                        if (!match || !applicable) result.mask &= ~bit;
                        else if (known) result.mask |= bit;
                        else RimKataStatActivation.ScheduleQualificationRefresh(pawn);
                    }
                    catch (Exception)
                    {
                        // Retain this feature's last successful result on a transient
                        // source read failure; retry only this pawn via the existing watch.
                        RimKataStatActivation.ScheduleQualificationRefresh(pawn);
                    }
                }
            }
            finally { result.reading = false; }
            return previous != result.mask;
        }

        private static bool ReadSource(Pawn pawn, int source)
        {
            switch (source)
            {
                case 0: return RimKataDefOf.RimKata_A_Effect != null
                    && pawn.health.hediffSet.HasHediff(RimKataDefOf.RimKata_A_Effect);
                case 1: return ModsConfig.RoyaltyActive && RimKataDefOf.RimKata_P != null
                    && pawn.abilities?.GetAbility(RimKataDefOf.RimKata_P, true) != null;
                case 2: return ModsConfig.IdeologyActive && RimKataDefOf.RimKata_I != null
                    && pawn.Ideo?.GetRole(pawn)?.def == RimKataDefOf.RimKata_I;
                case 3: return ModsConfig.BiotechActive && RimKataDefOf.RimKata_G != null
                    && pawn.genes?.HasActiveGene(RimKataDefOf.RimKata_G) == true;
                case 4: GeneDef dependency = RimKataAnomalyUtility.DependencyGeneDef;
                    return dependency != null && pawn.genes?.GetGene(dependency)?.Active == true;
                default: return false;
            }
        }

        internal static void ResetGame() => results = new ConditionalWeakTable<Pawn, Result>();
    }
}
