using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    // Milira grants these abilities to the pawn. One AbilityDef has one command and
    // one cooldown even when both equipped blades grant it. Primary wins that tie.
    internal static class RimKataMiliraOdachi
    {
        private static readonly Dictionary<ThingDef, List<AbilityDef>> Grants = new();
        private static readonly HashSet<AbilityDef> Slashes = new();
        private static bool enabled;

        internal static void Apply(Harmony harmony)
        {
            if (enabled) return;
            Type effect = RimKataActiveModTypes.Find("MiliraImperium.CompAbilityEffect_AfterimageSlash");
            Type grant = RimKataActiveModTypes.Find("MiliraImperium.CompEquippableAbilities");
            Type props = RimKataActiveModTypes.Find("MiliraImperium.CompProperties_EquippableAbilities");
            Type charge = RimKataActiveModTypes.Find("AncotLibrary.CompAbilityCheckWeaponCharge");
            if (effect == null) return;
            const string id = "MiliraImperium", part = "MiliraImperiumOdachi";
            RimKataCompatibilityCatalog.Expect(id, effect, "Milira Faction: Milira Imperium", part);
            if (grant == null || props == null || charge == null) return;
            var hooks = new List<(MethodInfo original, MethodInfo patch)>();
            try
            {
                var abilities = AccessTools.DeclaredField(props, "abilities")
                    ?? throw new MissingFieldException(props.FullName, "abilities");
                foreach (var weapon in DefDatabase<ThingDef>.AllDefsListForReading)
                {
                    if (weapon.equipmentType != EquipmentType.Primary || weapon.comps == null) continue;
                    foreach (var comp in weapon.comps)
                    {
                        if (comp?.compClass != grant || !props.IsInstanceOfType(comp)
                            || abilities.GetValue(comp) is not List<AbilityDef> defs) continue;
                        foreach (var def in defs)
                        {
                            if (def?.comps == null || !def.comps.Exists(c => c?.compClass == effect)
                                || !def.comps.Exists(c => c?.compClass == charge)) continue;
                            if (!Grants.TryGetValue(weapon, out var list)) Grants[weapon] = list = new();
                            Slashes.Add(def);
                            if (!list.Contains(def)) list.Add(def);
                        }
                    }
                }
                if (Grants.Count == 0) return;
                Hook(AccessTools.DeclaredPropertyGetter(charge, "CompCharge"));
                Hook(AccessTools.DeclaredPropertyGetter(effect, "weapon"));
                // In 1.6 Apply uses get_weapon for both charge consumption and damage.
                // It has no Primary call of its own to replace.
                Hook(AccessTools.DeclaredMethod(effect, "Apply", new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) }),
                    prefix: nameof(BeforeSlash));
                Hook(AccessTools.DeclaredMethod(grant, nameof(ThingComp.Notify_Unequipped), new[] { typeof(Pawn) }));
                Hook(AccessTools.DeclaredMethod(typeof(RimKataEligibilityCache), "UpdateRegisteredSecondaryWeapon"),
                    postfix: nameof(Refresh));
                Hook(AccessTools.DeclaredMethod(typeof(RimKataEquippedWeaponPlans), "Sync"),
                    postfix: nameof(AfterSync));
                enabled = true;
                RimKataCompatibilityCatalog.Set(id, part);
            }
            catch (Exception error)
            {
                for (int i = hooks.Count - 1; i >= 0; --i)
                {
                    try { harmony.Unpatch(hooks[i].original, hooks[i].patch); }
                    catch (Exception cleanup) { Log.Message("[RimKata] Odachi hook cleanup: " + cleanup); }
                }
                Log.Message("[RimKata] Milira offhand Odachi abilities unavailable: " + error);
            }

            void Hook(MethodInfo original, string prefix = null, string postfix = null)
            {
                if (original == null) throw new MissingMethodException("Milira weapon ability integration");
                var patch = new HarmonyMethod(typeof(RimKataMiliraOdachi), prefix ?? postfix ?? nameof(Connect));
                hooks.Add((original, patch.method));
                RimKataStartupPatches.Patch(harmony, original, prefix: prefix == null ? null : patch,
                    postfix: postfix == null ? null : patch, transpiler: prefix == null && postfix == null ? patch : null);
            }
        }

        // Only change the single lookup inside each supplier. Equipment.Primary
        // remains the actual primary throughout damage, teleport and echo callbacks.
        private static IEnumerable<CodeInstruction> Connect(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = new List<CodeInstruction>(instructions);
            bool removal = original.Name == nameof(ThingComp.Notify_Unequipped);
            MethodInfo call = removal
                ? AccessTools.Method(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.RemoveAbility))
                : AccessTools.PropertyGetter(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Primary));
            int i = code.FindIndex(c => c.Calls(call));
            if (i < 0 || i != code.FindLastIndex(c => c.Calls(call)))
                throw new InvalidOperationException("Unexpected Milira weapon lookup in " + original);
            var self = new CodeInstruction(OpCodes.Ldarg_0);
            self.MoveLabelsFrom(code[i]);
            self.MoveBlocksFrom(code[i]);
            code[i] = CodeInstruction.Call(typeof(RimKataMiliraOdachi), removal ? nameof(RemoveIfLast) : nameof(Source));
            code.Insert(i, self);
            if (removal) code.Insert(i + 1, new CodeInstruction(OpCodes.Ldarg_1));
            return code;
        }

        private static bool GrantsAbility(ThingWithComps weapon, AbilityDef def)
            => weapon?.def != null && Grants.TryGetValue(weapon.def, out var abilities) && abilities.Contains(def);

        private static bool IsSecondary(Pawn pawn, ThingWithComps weapon)
            => pawn?.Spawned == true && !pawn.Dead && weapon != null && !weapon.Destroyed
                && pawn.equipment?.Primary is ThingWithComps primary && primary != weapon
                && weapon.ParentHolder == pawn.equipment && RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)
                && RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.SecondaryWeapon)
                && RimKataWeaponSlotUtility.SecondaryWeapon(pawn) == weapon;

        private static ThingWithComps Source(Pawn_EquipmentTracker equipment, AbilityComp component)
        {
            var primary = equipment?.Primary;
            var ability = component.parent;
            if (!enabled || ability?.def == null || !Slashes.Contains(ability.def)
                || GrantsAbility(primary, ability.def) || ability.pawn?.equipment != equipment) return primary;
            var other = RimKataWeaponSlotUtility.SecondaryWeapon(ability.pawn);
            if (!GrantsAbility(other, ability.def)) return primary;
            return IsSecondary(ability.pawn, other) ? other : null;
        }

        // Milira still teleports when its weapon lookup returns null. Reject a
        // revoked secondary cast before Apply, including a lost source during warmup.
        private static bool BeforeSlash(AbilityComp __instance)
        {
            var ability = __instance.parent;
            Pawn pawn = ability?.pawn;
            if (!enabled || pawn == null || !Slashes.Contains(ability.def)
                || GrantsAbility(pawn.equipment?.Primary, ability.def)) return true;
            var other = RimKataWeaponSlotUtility.SecondaryWeapon(pawn);
            if (!GrantsAbility(other, ability.def))
                return !RimKataEligibilityCache.IsCachedQualifiedPawn(pawn) || pawn.abilities?.GetAbility(ability.def) == ability;
            return IsSecondary(pawn, other)
                && pawn.abilities?.GetAbility(ability.def) == ability;
        }

        private static void RemoveIfLast(Pawn_AbilityTracker tracker, AbilityDef def, ThingComp supplier, Pawn pawn)
        {
            // Equipment removal notifies the old comp before the registry releases its slot.
            if (enabled && GrantsAbility(supplier.parent, def)
                && pawn.equipment?.Primary is ThingWithComps remaining && remaining != supplier.parent
                && !remaining.Destroyed && GrantsAbility(remaining, def))
            {
                var registered = RimKataWeaponSlotUtility.SecondaryWeapon(pawn);
                if (registered == supplier.parent || registered == remaining) return;
            }
            tracker.RemoveAbility(def);
        }

        private static void AfterSync(Pawn __0)
        {
            if (__0?.equipment?.AllEquipmentListForReading.Count > 1)
                Refresh(__0, RimKataWeaponSlotUtility.SecondaryWeapon(__0));
        }

        // A slot swap or save restore may register a weapon without Notify_Equipped.
        // Keep the existing ability instance and its cooldown if already present.
        private static void Refresh(Pawn __0, ThingWithComps __1)
        {
            if (!enabled || __1?.def == null || !Grants.TryGetValue(__1.def, out var abilities)
                || __0?.abilities == null || !IsSecondary(__0, __1)) return;
            foreach (var def in abilities)
                if (__0.abilities.GetAbility(def) == null) __0.abilities.GainAbility(def);
        }
    }
}
