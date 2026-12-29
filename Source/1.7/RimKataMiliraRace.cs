using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    // Milira Race uses Ancot's powered weapons and vanilla equipment abilities.
    // The Imperium add-on has a separate attack controller and separate grants.
    internal static class RimKataMiliraRace
    {
        private const string Id = "MiliraRace";
        private static readonly HashSet<ThingDef> Weapons = new();
        private static bool abilities;

        internal static void Apply(Harmony harmony)
        {
            Type owner = RimKataActiveModTypes.Find("Milira.MiliraPawnFlyer");
            if (owner == null || Weapons.Count != 0) return;
            RimKataCompatibilityCatalog.Expect(Id, owner, "Milira Race",
                "MiliraRaceAbilities", "MiliraRaceAncot", "MiliraRaceCombo");
            Type charge = RimKataActiveModTypes.Find("AncotLibrary.CompWeaponCharge");
            if (charge == null) return;
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def.equipmentType == EquipmentType.Primary && def.IsMeleeWeapon
                    && def.modContentPack?.assemblies?.loadedAssemblies?.Contains(owner.Assembly) == true
                    && def.comps?.Exists(c => c?.compClass == charge) == true)
                    Weapons.Add(def);
            }
            if (Weapons.Count == 0) return;
            abilities = RimKataMiliraRaceAbilities.Apply(harmony);
            RimKataCompatibilityCatalog.Set(Id, "MiliraRaceAbilities", abilities);
            RimKataCompatibilityCatalog.Set(Id, "MiliraRaceAncot", RimKataMiliraRaceAncot.Apply(harmony));
            RimKataCompatibilityCatalog.Set(Id, "MiliraRaceCombo", RimKataMiliraRaceCombo.Apply(harmony));
        }

        internal static bool IsWeapon(ThingWithComps weapon)
            => weapon?.def != null && Weapons.Contains(weapon.def);

        internal static bool TrySecondary(Pawn pawn, out ThingWithComps weapon)
        {
            weapon = null;
            if (pawn?.Spawned != true || pawn.Dead || pawn.equipment == null) return false;
            var pair = RimKataResponseVisualParticipantCache.BodyVisualFor(pawn);
            if (pair?.registeredQualified != true || !IsWeapon(pair.equipmentSecondary)) return false;
            var held = pair.equipmentSecondary;
            if (held.Destroyed || held.ParentHolder != pawn.equipment
                || pawn.equipment.Primary == null || pawn.equipment.Primary == held
                || !RimKataEquipmentUtility.IsWeaponEnabled(held.def)) return false;
            weapon = held;
            return true;
        }

        // Qualification/feature changes and save restoration can publish a different
        // usable pair without calling CompEquippableAbility.Notify_Equipped.
        internal static void PairChanged(Pawn pawn, ThingWithComps previous, ThingWithComps current)
        {
            if (abilities && previous != current && (IsWeapon(previous) || IsWeapon(current)))
                pawn.abilities?.Notify_TemporaryAbilitiesChanged();
        }
    }
}
