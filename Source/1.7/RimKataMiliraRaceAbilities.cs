using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    internal static class RimKataMiliraRaceAbilities
    {
        // Ability identity, not its def, distinguishes two copies of the same weapon.
        private static readonly ConditionalWeakTable<Ability, ThingWithComps> Suppliers = new();
        private static readonly ConditionalWeakTable<Thing, ThingWithComps> Flights = new();
        private static readonly HashSet<Type> Flyers = new();
        private static bool installed;

        internal static bool Apply(Harmony harmony)
        {
            if (installed) return true;
            var hooks = new List<(MethodInfo original, MethodInfo patch)>();
            try
            {
                Hook(AccessTools.DeclaredPropertyGetter(Require("AncotLibrary.CompAbilityCheckWeaponCharge"), "CompCharge"),
                    transpiler: nameof(ChargeSource));
                foreach (string name in new[] { "Sickle", "Spear", "Excalibur" })
                    Hook(AccessTools.DeclaredPropertyGetter(Require("Milira.CompAbilityEffect_" + name), "weapon"),
                        postfix: nameof(EffectWeapon));
                foreach (string name in new[] { "Lance", "Hammer", "Blade" })
                {
                    Type verb = Require("Milira.Verb_CastAbilityMiliraFly_" + name);
                    Type flyer = Require("Milira.MiliraPawnFlyer_" + name);
                    Flyers.Add(flyer);
                    Hook(AccessTools.DeclaredPropertyGetter(verb, "compCharge"), transpiler: nameof(ChargeSource));
                    Hook(AccessTools.DeclaredMethod(flyer, "MakeFlyer"), postfix: nameof(BindFlight));
                    Hook(AccessTools.DeclaredPropertyGetter(flyer, "weapon"), postfix: nameof(FlightWeapon));
                    if (name == "Blade")
                        Hook(AccessTools.DeclaredPropertyGetter(flyer, "Ability"), prefix: nameof(BladeAbility));
                }
                Hook(AccessTools.DeclaredMethod(Require("Milira.MiliraPawnFlyer"), nameof(Thing.ExposeData)),
                    postfix: nameof(ExposeFlight));
                Hook(AccessTools.DeclaredMethod(typeof(Verb_CastAbility), "TryCastShot"), prefix: nameof(CheckSupplier));
                Hook(AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.GetGizmos)), postfix: nameof(Commands));
                Hook(AccessTools.DeclaredPropertyGetter(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.AllAbilitiesForReading)),
                    transpiler: nameof(EquipmentAbilities));
                installed = true;
                return true;
            }
            catch (Exception error)
            {
                for (int i = hooks.Count - 1; i >= 0; --i)
                {
                    try { harmony.Unpatch(hooks[i].original, hooks[i].patch); }
                    catch (Exception cleanup) { Log.Message("[RimKata] Milira Race ability hook cleanup: " + cleanup); }
                }
                Log.Warning("[RimKata] Milira Race weapon abilities unavailable: " + error);
                return false;
            }

            Type Require(string name) => RimKataActiveModTypes.Find(name) ?? throw new TypeLoadException(name);

            void Hook(MethodInfo original, string prefix = null, string postfix = null, string transpiler = null)
            {
                if (original == null) throw new MissingMethodException(prefix ?? postfix ?? transpiler);
                var patch = new HarmonyMethod(typeof(RimKataMiliraRaceAbilities), prefix ?? postfix ?? transpiler);
                hooks.Add((original, patch.method));
                RimKataStartupPatches.Patch(harmony, original, prefix == null ? null : patch,
                    postfix == null ? null : patch, transpiler == null ? null : patch);
            }
        }

        // Run only in the dirty-cache branch, after vanilla's optional primary and
        // before its whitelist and sorting. Do not post-process every ability tick.
        private static IEnumerable<CodeInstruction> EquipmentAbilities(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var read = AccessTools.PropertyGetter(typeof(CompEquippableAbility), nameof(CompEquippableAbility.AbilityForReading));
            var add = AccessTools.Method(typeof(List<Ability>), nameof(List<Ability>.Add));
            int i = code.FindLastIndex(c => c.Calls(read));
            if (i < 0 || i + 2 >= code.Count || !code[i + 1].Calls(add))
                throw new InvalidOperationException("Unexpected equipment ability collection");
            i += 2;
            var load = new CodeInstruction(OpCodes.Ldarg_0);
            load.MoveLabelsFrom(code[i]);
            load.MoveBlocksFrom(code[i]);
            code.InsertRange(i, new[] {
                load, CodeInstruction.LoadField(typeof(Pawn_AbilityTracker), "pawn"),
                new CodeInstruction(OpCodes.Ldarg_0), CodeInstruction.LoadField(typeof(Pawn_AbilityTracker), "allAbilitiesCached"),
                CodeInstruction.Call(typeof(RimKataMiliraRaceAbilities), nameof(AppendAbility))
            });
            return code;
        }

        private static void AppendAbility(Pawn pawn, List<Ability> cached)
        {
            if (!installed || pawn?.equipment == null || pawn.equipment.AllEquipmentListForReading.Count < 2
                || !RimKataMiliraRace.TrySecondary(pawn, out var weapon)) return;
            // A queued primary command must remain bound even if the pair is
            // swapped or unequipped before the next cache rebuild.
            ThingWithComps primary = pawn.equipment.Primary;
            if (RimKataMiliraRace.IsWeapon(primary)
                && primary.TryGetComp<CompEquippableAbility>()?.AbilityForReading is Ability first
                && first.pawn == pawn && !Suppliers.TryGetValue(first, out _))
                Suppliers.Add(first, primary);
            Ability ability = weapon.TryGetComp<CompEquippableAbility>()?.AbilityForReading;
            if (ability == null || ability.pawn != pawn) return;
            if (!Suppliers.TryGetValue(ability, out _)) Suppliers.Add(ability, weapon);
            if (!cached.Contains(ability)) cached.Add(ability);
        }

        private static bool IsCurrent(Ability ability, ThingWithComps weapon)
            => ability.pawn?.equipment?.Primary == weapon
                || (RimKataMiliraRace.TrySecondary(ability.pawn, out var held) && held == weapon);

        // Commands can outlive their original loadout. Never spend the primary's
        // charge if the issuing weapon was dropped while the command was queued.
        private static bool CheckSupplier(Verb_CastAbility __instance)
            => __instance.ability == null || !Suppliers.TryGetValue(__instance.ability, out var weapon)
                || IsCurrent(__instance.ability, weapon);

        private static IEnumerable<Command> Commands(IEnumerable<Command> __result, Ability __instance)
        {
            if (!Suppliers.TryGetValue(__instance, out var weapon)) return __result;
            bool secondary = __instance.pawn?.equipment?.Primary != weapon;
            return MarkCommands(__result, secondary ? weapon : null);
        }

        private static IEnumerable<Command> MarkCommands(IEnumerable<Command> commands, ThingWithComps weapon)
        {
            foreach (var command in commands)
            {
                if (command is Command_Ability)
                {
                    if (weapon == null) RimKataSecondaryEquipmentGizmos.RestoreIfChanged(command, null);
                    else RimKataSecondaryEquipmentGizmos.Mark(command, weapon);
                }
                yield return command;
            }
        }

        // Retain the original weapon lookup, including the separate Imperium
        // Odachi hook. Only substitute the input of Ancot's charge lookup.
        private static IEnumerable<CodeInstruction> ChargeSource(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            Type charge = RimKataActiveModTypes.Find("AncotLibrary.CompWeaponCharge");
            int i = code.FindIndex(c => c.operand is MethodInfo m && m.IsStatic && m.IsGenericMethod
                && m.Name == "TryGetComp" && m.ReturnType == charge && m.GetParameters().Length == 1);
            if (i <= 0) throw new InvalidOperationException("Unexpected Ancot weapon charge lookup");
            var self = new CodeInstruction(OpCodes.Ldarg_0);
            self.MoveLabelsFrom(code[i]);
            self.MoveBlocksFrom(code[i]);
            code.Insert(i, self);
            code.Insert(i + 1, CodeInstruction.Call(typeof(RimKataMiliraRaceAbilities), nameof(ChargeWeapon)));
            return code;
        }

        private static Thing ChargeWeapon(Thing original, object source)
        {
            Ability ability = source is AbilityComp comp ? comp.parent : ((Verb_CastAbility)source).ability;
            return ability != null && Suppliers.TryGetValue(ability, out var weapon) ? weapon : original;
        }

        private static void EffectWeapon(AbilityComp __instance, ref ThingWithComps __result)
        {
            if (__instance.parent != null && Suppliers.TryGetValue(__instance.parent, out var weapon)) __result = weapon;
        }

        // MakeFlyer removes the pawn from the map and retains only an AbilityDef.
        // Keep the actual offhand for the lifetime of this flight, including saves.
        private static void BindFlight(Ability triggeringAbility, Thing __result)
        {
            if (__result != null && triggeringAbility != null && Suppliers.TryGetValue(triggeringAbility, out var weapon)
                && triggeringAbility.pawn?.equipment?.Primary != weapon)
                Flights.Add(__result, weapon);
        }

        private static void FlightWeapon(Thing __instance, ref ThingWithComps __result)
        {
            if (Flights.TryGetValue(__instance, out var weapon)) __result = weapon;
        }

        // The blade queries RemainingCharges throughout flight and at landing.
        // Its pawn's temporary list no longer includes the secondary after DeSpawn.
        private static bool BladeAbility(Thing __instance, ref Ability __result)
        {
            if (!Flights.TryGetValue(__instance, out var weapon)) return true;
            __result = weapon.TryGetComp<CompEquippableAbility>()?.AbilityForReading;
            return __result == null;
        }

        private static void ExposeFlight(Thing __instance)
        {
            if (!Flyers.Contains(__instance.GetType())) return;
            Flights.TryGetValue(__instance, out var weapon);
            if (Scribe.mode == LoadSaveMode.Saving && weapon == null) return;
            Scribe_References.Look(ref weapon, "rimKataMiliraFlightWeapon");
            if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs && weapon != null)
                Flights.Add(__instance, weapon);
        }
    }
}
