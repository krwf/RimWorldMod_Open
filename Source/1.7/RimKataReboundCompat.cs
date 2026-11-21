using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    internal static class RimKataReboundCompat
    {
        private struct WeaponScope
        {
            internal Pawn_EquipmentTracker tracker;
            internal ThingWithComps weapon;
            internal bool resolved, overridden;
        }

        private struct WeaponState
        {
            internal WeaponScope previous;
            internal bool entered;
        }

        [ThreadStatic] private static WeaponScope current;
        private static bool weaponLookupsMatched;
        private static readonly MethodInfo PrimaryGetter = AccessTools.PropertyGetter(
            typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Primary));

        internal static void Apply()
        {
            Type api = RimKataActiveModTypes.Find("ProjectileInversion.API");
            if (api == null) return;
            RimKataCompatibilityCatalog.Expect("Rebound", api, "Rebound", "ReboundSecondary");
            var harmony = new Harmony("krwf.rimkata.rebound");
            try
            {
                MethodInfo impact = AccessTools.DeclaredMethod(
                    RimKataActiveModTypes.Find("ProjectileInversion.Projectile_ImpactSomething"), "Prefix");
                MethodInfo hasWeapon = AccessTools.DeclaredMethod(api, "hasWeapon", new[] { typeof(Pawn) });
                MethodInfo chance = AccessTools.DeclaredMethod(api, "CheckPawnInverseChance", new[] { typeof(Pawn) });
                MethodInfo damage = AccessTools.DeclaredMethod(api, "DamageWeapon", new[] { typeof(Pawn) });
                Validate(impact, typeof(bool), typeof(Projectile), typeof(LocalTargetInfo), typeof(Thing));
                Validate(hasWeapon, typeof(bool), typeof(Pawn));
                Validate(chance, typeof(bool), typeof(Pawn));
                Validate(damage, typeof(void), typeof(Pawn));
                Type ceImpactType = RimKataActiveModTypes.Find("ProjectileInversion.BulletCE_Impact");
                MethodInfo ceImpact = ceImpactType == null ? null : AccessTools.DeclaredMethod(ceImpactType, "Prefix");
                if (ceImpactType != null && (ceImpact?.ReturnType != typeof(bool)
                    || !ceImpact.IsStatic || ceImpact.GetParameters().Length == 0
                    || ceImpact.GetParameters()[0].ParameterType != typeof(Thing)))
                    throw new InvalidOperationException("Rebound CE impact API did not match.");

                weaponLookupsMatched = true;
                var transpiler = new HarmonyMethod(typeof(RimKataReboundCompat), nameof(WeaponTranspiler));
                RimKataStartupPatches.Patch(harmony, hasWeapon, transpiler: transpiler);
                RimKataStartupPatches.Patch(harmony, chance, transpiler: transpiler);
                RimKataStartupPatches.Patch(harmony, damage, transpiler: transpiler);
                RimKataStartupPatches.Patch(harmony, impact,
                    prefix: new HarmonyMethod(typeof(RimKataReboundCompat), nameof(ImpactPrefix)) { priority = Priority.First },
                    transpiler: transpiler,
                    finalizer: new HarmonyMethod(typeof(RimKataReboundCompat), nameof(ImpactFinalizer)) { priority = Priority.Last });
                if (ceImpact != null)
                    RimKataStartupPatches.Patch(harmony, ceImpact,
                        prefix: new HarmonyMethod(typeof(RimKataReboundCompat), nameof(CeImpactPrefix)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(RimKataReboundCompat), nameof(ImpactFinalizer)) { priority = Priority.Last });
                RimKataCompatibilityCatalog.Set("Rebound", "ReboundSecondary", weaponLookupsMatched);
            }
            catch (Exception exception)
            {
                harmony.UnpatchAll(harmony.Id);
                RimKataCompatibilityCatalog.Set("Rebound", "ReboundSecondary", false);
                Log.Warning("[RimKata] Rebound secondary weapon integration was not applied.\n" + exception);
            }
        }

        private static void Validate(MethodInfo method, Type returnType, params Type[] parameters)
        {
            if (method == null || !method.IsStatic || method.ReturnType != returnType)
                throw new InvalidOperationException("Rebound weapon API did not match.");
            ParameterInfo[] actual = method.GetParameters();
            if (actual.Length != parameters.Length)
                throw new InvalidOperationException("Rebound weapon parameters did not match.");
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != parameters[i])
                    throw new InvalidOperationException("Rebound weapon parameters did not match.");
            bool found = false;
            foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(method))
                if (instruction.Calls(PrimaryGetter)) found = true;
            if (!found) throw new InvalidOperationException("Rebound primary weapon lookup was not found.");
        }

        private static void ImpactPrefix(LocalTargetInfo __1, out WeaponState __state)
        {
            __state = new WeaponState { previous = current, entered = true };
            current = new WeaponScope { tracker = (__1.Thing as Pawn)?.equipment };
        }

        private static void CeImpactPrefix(Thing __0, out WeaponState __state)
        {
            __state = new WeaponState { previous = current, entered = true };
            current = new WeaponScope { tracker = (__0 as Pawn)?.equipment };
        }

        private static Exception ImpactFinalizer(Exception __exception, WeaponState __state)
        {
            if (__state.entered) current = __state.previous;
            return __exception;
        }

        private static IEnumerable<CodeInstruction> WeaponTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo replacement = AccessTools.Method(typeof(RimKataReboundCompat), nameof(SelectedWeapon));
            bool found = false;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(PrimaryGetter))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                    found = true;
                }
                yield return instruction;
            }
            if (!found)
            {
                weaponLookupsMatched = false;
                RimKataCompatibilityCatalog.Set("Rebound", "ReboundSecondary", false);
            }
        }

        private static ThingWithComps SelectedWeapon(Pawn_EquipmentTracker tracker)
        {
            if (tracker == null || tracker != current.tracker) return tracker?.Primary;
            if (!current.resolved)
            {
                current.resolved = true;
                Pawn pawn = tracker.pawn;
                ThingWithComps secondary = RimKataWeaponSlotUtility.SecondaryWeapon(pawn);
                if (UsableMeleeWeapon(secondary) && tracker.AllEquipmentListForReading.Contains(secondary)
                    && RimKataWeaponSlotUtility.CanUseSecondarySlot(pawn))
                {
                    ThingWithComps primary = tracker.Primary;
                    current.weapon = UsableMeleeWeapon(primary) && Rand.Bool ? primary : secondary;
                    current.overridden = true;
                }
            }
            if (!current.overridden) return tracker.Primary;
            return current.weapon != null && !current.weapon.Destroyed
                && tracker.AllEquipmentListForReading.Contains(current.weapon) ? current.weapon : null;
        }

        private static bool UsableMeleeWeapon(ThingWithComps weapon)
        {
            return weapon != null && !weapon.Destroyed && weapon.def.IsMeleeWeapon
                && !BreakdownableUtility.IsBrokenDown(weapon);
        }
    }
}
