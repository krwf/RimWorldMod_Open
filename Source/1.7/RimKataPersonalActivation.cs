using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    public sealed class RimKataSkillActivationRule : IExposable
    {
        public string defName;
        public bool enabled;
        public int requiredLevel;

        public RimKataSkillActivationRule Copy() => new RimKataSkillActivationRule
        { defName = defName, enabled = enabled, requiredLevel = requiredLevel };

        public void ExposeData()
        {
            Scribe_Values.Look(ref defName, "defName");
            Scribe_Values.Look(ref enabled, "enabled", false);
            Scribe_Values.Look(ref requiredLevel, "requiredLevel", 0);
        }
    }

    public sealed class RimKataTraitActivationRule : IExposable
    {
        public string defName;
        public int degree;
        public bool friendly;
        public bool hostile;

        public void ExposeData()
        {
            Scribe_Values.Look(ref defName, "defName");
            Scribe_Values.Look(ref degree, "degree", 0);
            Scribe_Values.Look(ref friendly, "friendly", false);
            Scribe_Values.Look(ref hostile, "hostile", false);
        }
    }

    // Prepared when settings are applied. Pawn events inspect only the changed pawn.
    internal static class RimKataPersonalActivation
    {
        private static readonly Dictionary<TraitDef, Dictionary<int, byte>> traits =
            new Dictionary<TraitDef, Dictionary<int, byte>>();
        private static readonly List<RimKataTraitActivationRule> appliedRules = new List<RimKataTraitActivationRule>();
        private static bool initialized;
        private static readonly Dictionary<SkillDef, int> skills = new Dictionary<SkillDef, int>();
        private static readonly List<RimKataSkillActivationRule> appliedSkillRules = new List<RimKataSkillActivationRule>();
        internal static bool TraitsEnabled => traits.Count != 0 || RimKataFeatureAccess.TraitsEnabled;
        internal static bool SkillsEnabled => skills.Count != 0 || RimKataFeatureAccess.SkillsEnabled;

        internal static bool Rebuild(RimKataSettings settings)
        {
            if (settings == null) return false;
            settings.SanitizePersonalActivation();
            bool changed = !initialized || appliedSkillRules.Count != settings.skillActivationRules.Count
                || appliedRules.Count != settings.traitActivationRules.Count;
            if (!changed)
                for (int i = 0; i < appliedSkillRules.Count; i++)
                {
                    RimKataSkillActivationRule old = appliedSkillRules[i], next = settings.skillActivationRules[i];
                    if (old.defName != next.defName || old.enabled != next.enabled || old.requiredLevel != next.requiredLevel)
                    { changed = true; break; }
                }
            if (!changed)
                for (int i = 0; i < appliedRules.Count; i++)
                {
                    RimKataTraitActivationRule old = appliedRules[i], next = settings.traitActivationRules[i];
                    if (old.defName != next.defName || old.degree != next.degree
                        || old.friendly != next.friendly || old.hostile != next.hostile)
                    { changed = true; break; }
                }
            if (!changed) return false;
            initialized = true;
            skills.Clear();
            appliedSkillRules.Clear();
            foreach (RimKataSkillActivationRule rule in settings.skillActivationRules)
            {
                appliedSkillRules.Add(rule.Copy());
                if (!rule.enabled) continue;
                SkillDef def = DefDatabase<SkillDef>.GetNamedSilentFail(rule.defName);
                if (def != null) skills[def] = rule.requiredLevel;
            }
            traits.Clear();
            appliedRules.Clear();
            foreach (RimKataTraitActivationRule rule in settings.traitActivationRules)
            {
                appliedRules.Add(new RimKataTraitActivationRule
                { defName = rule.defName, degree = rule.degree, friendly = rule.friendly, hostile = rule.hostile });
                if (!rule.friendly && !rule.hostile) continue;
                TraitDef def = DefDatabase<TraitDef>.GetNamedSilentFail(rule.defName);
                if (def == null) continue;
                if (!traits.TryGetValue(def, out Dictionary<int, byte> degrees))
                    traits.Add(def, degrees = new Dictionary<int, byte>());
                degrees.TryGetValue(rule.degree, out byte flags);
                degrees[rule.degree] = (byte)(flags | (rule.friendly ? 1 : 0) | (rule.hostile ? 2 : 0));
            }
            return true;
        }

        internal static bool EnabledFor(SkillDef skill) => skill != null
            && (skills.ContainsKey(skill) || RimKataFeatureAccess.WatchesSkill(skill));


        internal static bool TryReadSkills(Pawn pawn, out bool qualified)
        {
            qualified = false;
            if (skills.Count == 0) return true;
            if (pawn?.skills == null) return pawn?.RaceProps?.Humanlike == false;
            try
            {
                foreach (KeyValuePair<SkillDef, int> requirement in skills)
                {
                    SkillRecord record = pawn.skills.GetSkill(requirement.Key);
                    if (record == null) return false;
                    if (record.Level >= requirement.Value) { qualified = true; break; }
                }
                return true;
            }
            catch (Exception) { return false; }
        }


        internal static bool TryReadTraits(Pawn pawn, out Trait[] result)
        {
            result = Array.Empty<Trait>();
            if (traits.Count == 0) return true;
            List<Trait> all = pawn?.story?.traits?.allTraits;
            if (all == null) return pawn?.RaceProps?.Humanlike == false;
            try
            {
                int side = 0;
                List<Trait> matches = null;
                for (int i = 0; i < all.Count; i++)
                {
                    Trait trait = all[i];
                    if (trait.Suppressed || !traits.TryGetValue(trait.def, out Dictionary<int, byte> degrees)
                        || !degrees.TryGetValue(trait.Degree, out byte flags)) continue;
                    if (flags != 3)
                    {
                        if (side == 0) side = RimKataEligibility.HostileFor(pawn) ? 2 : 1;
                        if ((flags & side) == 0) continue;
                    }
                    (matches ??= new List<Trait>()).Add(trait);
                }
                result = matches?.ToArray() ?? Array.Empty<Trait>();
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
