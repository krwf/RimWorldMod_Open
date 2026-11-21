using System;
using System.Collections.Generic;
using System.Linq;
using Verse;

namespace KRWF.RimKata
{
    public enum RimKataCombatFeature
    {
        SecondaryWeapon, SingleShotConversion, RandomAttack, ExplosiveInterception,
        MovingFire, CloseFire, ProneFire, CrawlFire, DirectionalFire, TargetRush,
        Breach, FlyingKick, Kick, PushKick, Subdue, AutoSubdue, SubdueDamageTransfer,
        RangedDodge, Tumble, Response, ShakeOff, Sliding
    }

    public sealed class RimKataFeatureActivationRule : IExposable
    {
        public RimKataCombatFeature feature;
        public bool enableRimKataA, enableRimKataP, enableRimKataI, enableRimKataG, enableSerumDependency;
        public List<RimKataSkillActivationRule> skillActivationRules = new List<RimKataSkillActivationRule>();
        public List<RimKataTraitActivationRule> traitActivationRules = new List<RimKataTraitActivationRule>();
        public List<RimKataStatActivationRule> statActivationRules = new List<RimKataStatActivationRule>();

        public int SelectedCount => (enableRimKataA ? 1 : 0) + (enableRimKataP ? 1 : 0)
            + (enableRimKataI ? 1 : 0) + (enableRimKataG ? 1 : 0) + (enableSerumDependency ? 1 : 0)
            + (skillActivationRules?.Count(rule => rule?.enabled == true) ?? 0)
            + (statActivationRules?.Count(rule => rule?.enabled == true) ?? 0)
            + (traitActivationRules?.Count(rule => rule != null && (rule.friendly || rule.hostile)) ?? 0);

        public RimKataFeatureActivationRule Copy() => new RimKataFeatureActivationRule
        {
            feature = feature, enableRimKataA = enableRimKataA, enableRimKataP = enableRimKataP,
            enableRimKataI = enableRimKataI, enableRimKataG = enableRimKataG,
            enableSerumDependency = enableSerumDependency,
            skillActivationRules = skillActivationRules?.Where(rule => rule != null).Select(rule => rule.Copy()).ToList()
                ?? new List<RimKataSkillActivationRule>(),
            statActivationRules = statActivationRules?.Where(rule => rule != null).Select(rule => rule.Copy()).ToList()
                ?? new List<RimKataStatActivationRule>(),
            traitActivationRules = traitActivationRules?.Where(rule => rule != null).Select(rule =>
                new RimKataTraitActivationRule { defName = rule.defName, degree = rule.degree,
                    friendly = rule.friendly, hostile = rule.hostile }).ToList()
                ?? new List<RimKataTraitActivationRule>()
        };

        public void ExposeData()
        {
            Scribe_Values.Look(ref feature, "feature");
            Scribe_Values.Look(ref enableRimKataA, "enableRimKataA", false);
            Scribe_Values.Look(ref enableRimKataP, "enableRimKataP", false);
            Scribe_Values.Look(ref enableRimKataI, "enableRimKataI", false);
            Scribe_Values.Look(ref enableRimKataG, "enableRimKataG", false);
            Scribe_Values.Look(ref enableSerumDependency, "enableSerumDependency", false);
            Scribe_Collections.Look(ref skillActivationRules, "skillActivationRules", LookMode.Deep);
            Scribe_Collections.Look(ref traitActivationRules, "traitActivationRules", LookMode.Deep);
            Scribe_Collections.Look(ref statActivationRules, "statActivationRules", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                skillActivationRules ??= new List<RimKataSkillActivationRule>();
                traitActivationRules ??= new List<RimKataTraitActivationRule>();
                statActivationRules ??= new List<RimKataStatActivationRule>();
            }
        }
    }
}
