using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Only the moving-fire branches are filtered. RoE's saved pawn toggle,
    // stationary mixed attacks, off-hand routing and other accuracy factors stay intact.
    internal static class RimKataRulesOfEngagementMovingFire
    {
        private sealed class NativeCast
        {
            internal Verb verb;
            internal Thing weapon;
            internal bool primary;
        }

        private sealed class NativeCasts
        {
            internal readonly List<NativeCast> casts = new List<NativeCast>(2);
        }

        private struct Opening
        {
            internal Verb verb;
            internal bool native;
        }

        private struct SavedOpening
        {
            internal Opening previous;
            internal bool entered;
        }

        private static readonly ConditionalWeakTable<Pawn, NativeCasts> nativeCasts =
            new ConditionalWeakTable<Pawn, NativeCasts>();
        [ThreadStatic] private static Opening opening;
        private static Type arsenalType, warmupType, cooldownType, offHandWarmupType;
        private static FieldInfo walkFireField, runAndGunField;
        private static Func<Pawn, bool> readPawnToggle;
        private static Func<bool> readWalkFireEnabled, readRunAndGunEnabled, readCombatExtended;
        private static Func<Pawn, Stance> readOffHandStance;
        private static Func<int, LocalTargetInfo, Verb, Stance_Cooldown> createRoECooldown;

        internal static bool Detected { get; private set; }
        internal static bool Available { get; private set; }
        private static bool Enabled => Available && RimKataMod.Settings?.roeMovingFireCompatEnabled == true;

        internal static void Apply(Harmony harmony)
        {
            if (Available) return;
            foreach (ModContentPack mod in LoadedModManager.RunningModsListForReading)
                if (string.Equals(mod.ModMetaData?.PackageIdNonUnique ?? mod.PackageIdPlayerFacing,
                    "asunib.RulesOfEngagement", StringComparison.OrdinalIgnoreCase))
                {
                    Detected = true;
                    RimKataCompatibilityCatalog.Expect("RulesOfEngagement", mod, "RulesOfEngagementMovingFire");
                    break;
                }
            if (!Detected) return;
            Harmony adapter = new Harmony(harmony.Id + ".roeMovingFire");
            try
            {
                Type walkFire = RimKataActiveModTypes.Find("AsuRim.Armoury.WalkFire")
                    ?? throw new TypeLoadException("AsuRim.Armoury.WalkFire");
                Assembly owner = walkFire.Assembly;
                Type arsenal = arsenalType = RequiredType(owner, "AsuRim.Armoury.CompArsenal");
                Type settings = RequiredType(owner, "AsuRim.Armoury.ArmourySettings");
                Type tactics = RequiredType(owner, "ArmouryTactics.ModSettings_ArmouryTactics");
                Type extensions = RequiredType(owner, "ArmouryTactics.RunAndGunExtensions");
                Type dualWield = RequiredType(owner, "AsuRim.Armoury.DualWield");
                Type ce = RequiredType(owner, "ArmouryTactics.Compatability.CombatExtendedCompat");
                warmupType = RequiredType(owner, "ArmouryTactics.Stance_RunAndGun");
                cooldownType = RequiredType(owner, "ArmouryTactics.Stance_RunAndGun_Cooldown");
                offHandWarmupType = RimKataActiveModTypes.Find(owner, "ArmouryTactics.DualWield.Stance_Warmup_DW");
                if (!typeof(Stance_Warmup).IsAssignableFrom(warmupType)
                    || !typeof(Stance_Cooldown).IsAssignableFrom(cooldownType))
                    throw new InvalidOperationException("RoE moving stance inheritance changed.");
                walkFireField = RequiredBoolField(arsenal, "walkFire", false);
                runAndGunField = RequiredBoolField(tactics, "runAndGunEnabled", true);
                readWalkFireEnabled = BoolReader(RequiredBoolField(settings, "walkFireEnabled", true));
                readRunAndGunEnabled = BoolReader(runAndGunField);
                readCombatExtended = AccessTools.MethodDelegate<Func<bool>>(
                    RequiredMethod(ce, "get_Active", typeof(bool)));
                readOffHandStance = AccessTools.MethodDelegate<Func<Pawn, Stance>>(
                    RequiredMethod(dualWield, "CurrentOffHandStance", typeof(Stance), typeof(Pawn)));
                readPawnToggle = PawnToggleReader(RequiredMethod(arsenal, "For", arsenal, typeof(Pawn)));

                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(walkFire, "Tick", typeof(void), typeof(Pawn), arsenal, typeof(int)),
                    transpiler: Patch(nameof(WalkFireTranspiler)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(extensions, "RunsAndGuns", typeof(bool), typeof(Pawn)),
                    postfix: Patch(nameof(RunsAndGunsPostfix)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(RequiredType(owner, "ArmouryTactics.Patch_TicksPerMove"),
                        "Postfix", typeof(float), typeof(float), typeof(Pawn)),
                    prefix: Patch(nameof(MovementPenaltyPrefix)));
                Type stance = RequiredType(owner, "ArmouryTactics.RunAndGunStance");
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(stance, "Warmup", typeof(bool), typeof(Pawn), typeof(Stance).MakeByRefType()),
                    prefix: Patch(nameof(WarmupPrefix)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(stance, "Cooldown", typeof(bool),
                        typeof(Pawn_StanceTracker), typeof(Pawn), typeof(Stance_Cooldown)),
                    transpiler: Patch(nameof(CooldownTranspiler)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(RequiredType(owner, "AsuRim.Armoury.Patch_StanceAccuracy"),
                        "TacticsAccuracy", typeof(float), typeof(float), typeof(VerbProperties), typeof(Thing), typeof(Pawn)),
                    transpiler: Patch(nameof(AccuracyTranspiler)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(dualWield, "WalkFiring", typeof(bool), typeof(Pawn)),
                    postfix: Patch(nameof(RunsAndGunsPostfix)));
                createRoECooldown = CooldownFactory();
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(RequiredType(owner, "AsuRim.Armoury.StanceKiting"),
                        "FreeToMove", typeof(void), typeof(Pawn_StanceTracker)),
                    transpiler: Patch(nameof(KitingTranspiler)));

                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(stance, "Intercept", typeof(bool),
                        typeof(Pawn_StanceTracker), typeof(Stance).MakeByRefType()),
                    transpiler: Patch(nameof(RefreshWrapper)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(RequiredType(owner, "AsuRim.Armoury.Patch_SetStance_OffHand"),
                        "Prefix", typeof(bool), typeof(Pawn_StanceTracker), typeof(Stance).MakeByRefType()),
                    transpiler: Patch(nameof(RefreshWrapper)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(RequiredType(owner, "AsuRim.Armoury.Patch_StanceAccuracy"),
                        "Postfix", typeof(float), typeof(float), typeof(VerbProperties), typeof(Thing)),
                    transpiler: Patch(nameof(RefreshWrapper)));
                RimKataStartupPatches.Patch(adapter,
                    RequiredMethod(RequiredType(owner, "AsuRim.Armoury.Patch_FullBodyBusy_OffHand"),
                        "Postfix", typeof(void), typeof(Pawn_StanceTracker), typeof(bool).MakeByRefType()),
                    transpiler: Patch(nameof(RefreshWrapper)));
                RimKataStartupPatches.Patch(adapter,
                    AccessTools.DeclaredPropertyGetter(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.FullBodyBusy)),
                    transpiler: Patch(nameof(RefreshWrapper)));

                HarmonyMethod begin = Patch(nameof(BeginOpening));
                begin.priority = Priority.First;
                begin.before = new[] { harmony.Id };
                HarmonyMethod accepted = Patch(nameof(AcceptOpening));
                accepted.priority = Priority.First;
                accepted.before = new[] { harmony.Id };
                RimKataStartupPatches.Patch(adapter,
                    AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.TryStartCastOn),
                        new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(bool),
                            typeof(bool), typeof(bool), typeof(bool) }),
                    prefix: begin, postfix: accepted, finalizer: Patch(nameof(EndOpening)));
                RimKataStartupPatches.Patch(adapter,
                    AccessTools.DeclaredMethod(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.SetStance)),
                    postfix: Patch(nameof(StanceChanged)));
                // Existing game wrappers may already have inlined a RoE callback.
                // Rebuild those wrappers after filtering it; keep every other owner.
                RimKataStartupPatches.Patch(adapter,
                    AccessTools.DeclaredMethod(typeof(Pawn), "TicksPerMove"),
                    transpiler: Patch(nameof(RefreshWrapper)));
                RimKataStartupPatches.Patch(adapter,
                    AccessTools.DeclaredMethod(typeof(VerbProperties), "AdjustedAccuracy"),
                    transpiler: Patch(nameof(RefreshWrapper)));
                Available = true;
                RimKataCompatibilityCatalog.Set("RulesOfEngagement", "RulesOfEngagementMovingFire", Available);
            }
            catch (Exception exception)
            {
                Available = false;
                RimKataCompatibilityCatalog.Set("RulesOfEngagement", "RulesOfEngagementMovingFire", Available);
                try { adapter.UnpatchAll(adapter.Id); }
                catch (Exception cleanup)
                {
                    Log.Warning("[RimKata] RoE moving-fire integration cleanup failed: " + cleanup);
                }
                Log.Warning("[RimKata] RoE moving-fire integration was not installed: " + exception);
            }
        }

        // This is an execution ownership question, not a new source of qualification.
        internal static bool OwnsMovingFire(Pawn pawn, Verb verb = null)
        {
            return Enabled && Live(pawn)
                && RimKataCanUseMovingFire(pawn)
                && !HasNativeCast(pawn, verb, true);
        }

        // The controller calls this before accepting an external opening. Native moving
        // casts drain their original warmup/burst/cooldown even if a setting changes.
        internal static bool CanRunNativeMovingFire(Pawn pawn, Verb verb = null)
        {
            if (!Available || !Live(pawn) || (verb != null && verb.IsMeleeAttack)) return false;
            if (HasNativeCast(pawn, verb, false)) return true;
            if (!Enabled || !RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)) return false;
            if (HasNativeCast(pawn, verb, true)) return true;
            return !RimKataCanUseMovingFire(pawn)
                && RoEAllowsMovingFire(pawn)
                && Moving(pawn);
        }

        internal static bool PreservesNativeMovingFire(Pawn pawn, Verb verb = null)
            => Available && Live(pawn) && HasNativeCast(pawn, verb,
                Enabled && RimKataEligibilityCache.IsCachedQualifiedPawn(pawn));

        private static bool Live(Pawn pawn) => pawn != null && pawn.Spawned && !pawn.Dead;
        private static bool RimKataCanUseMovingFire(Pawn pawn)
            => RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.MovingFire)
                && RimKataEligibility.CanBeginGunKataAttack(pawn);
        private static bool Moving(Pawn pawn) => pawn.pather?.Moving == true;
        private static bool RoEAllowsMovingFire(Pawn pawn)
            => !readCombatExtended() && readRunAndGunEnabled()
                && readWalkFireEnabled() && readPawnToggle(pawn);

        private static bool HasNativeCast(Pawn pawn, Verb verb, bool adopt)
        {
            if (adopt)
            {
                AdoptStance(pawn, pawn.stances?.curStance, true);
                AdoptStance(pawn, readOffHandStance(pawn), false);
            }
            if (!nativeCasts.TryGetValue(pawn, out NativeCasts known)) return false;
            bool found = false;
            for (int i = known.casts.Count - 1; i >= 0; i--)
            {
                NativeCast cast = known.casts[i];
                if (!StillRunning(pawn, cast))
                {
                    known.casts.RemoveAt(i);
                    continue;
                }
                if (verb == null || cast.verb == verb) found = true;
            }
            if (known.casts.Count == 0) nativeCasts.Remove(pawn);
            return found;
        }

        private static bool StillRunning(Pawn pawn, NativeCast cast)
        {
            Verb verb = cast.verb;
            return verb != null && verb.CasterPawn == pawn && verb.EquipmentSource == cast.weapon
                && HoldsCastWeapon(pawn, cast.weapon)
                && (ReferenceEquals(pawn.equipment?.Primary, cast.weapon) == cast.primary)
                && (verb.state == VerbState.Bursting
                    || IsBusyFor(pawn.stances?.curStance, verb)
                    || IsBusyFor(readOffHandStance(pawn), verb));
        }

        private static bool HoldsCastWeapon(Pawn pawn, Thing weapon)
        {
            if (weapon == null || weapon.Destroyed) return false;
            IThingHolder holder = weapon.ParentHolder;
            return ReferenceEquals(holder, pawn.equipment)
                || (holder is ThingComp comp && comp.parent == pawn && comp.GetType() == arsenalType);
        }

        private static bool IsBusyFor(Stance stance, Verb verb)
            => stance is Stance_Busy busy && !(stance is Stance_RimKataAim)
                // Warmup expires at zero before calling WarmupComplete. Its current
                // stance still owns the verb until that call installs cooldown/mobile.
                && busy.verb == verb && (busy.ticksLeft > 0 || stance is Stance_Warmup);

        private static bool IsNativeMovingStance(Stance stance)
        {
            Type type = stance?.GetType();
            return type != null && (type == warmupType || type == cooldownType || type == offHandWarmupType
                || RimKataRunAndGunCompat.IsMovingFireStance(stance));
        }

        private static void AdoptStance(Pawn pawn, Stance stance, bool primary)
        {
            if (!IsNativeMovingStance(stance) || !(stance is Stance_Busy busy)
                || busy.verb == null || busy.verb.IsMeleeAttack || !IsBusyFor(stance, busy.verb)) return;
            // A leftover stance from a swapped slot does not own the new slot's cycle.
            if (ReferenceEquals(pawn.equipment?.Primary, busy.verb.EquipmentSource) != primary) return;
            Remember(pawn, busy.verb);
        }

        private static void Remember(Pawn pawn, Verb verb)
        {
            Thing weapon = verb?.EquipmentSource;
            if (weapon == null || verb.CasterPawn != pawn || !HoldsCastWeapon(pawn, weapon)) return;
            bool primary = ReferenceEquals(pawn.equipment?.Primary, weapon);
            NativeCasts known = nativeCasts.GetValue(pawn, _ => new NativeCasts());
            foreach (NativeCast cast in known.casts)
            {
                if (cast.verb != verb) continue;
                cast.weapon = weapon;
                cast.primary = primary;
                return;
            }
            known.casts.Add(new NativeCast { verb = verb, weapon = weapon, primary = primary });
        }

        private static void BeginOpening(Verb __instance, out SavedOpening __state)
        {
            __state = new SavedOpening { previous = opening, entered = true };
            Pawn pawn = __instance?.CasterPawn;
            bool native = Available && Live(pawn)
                && RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)
                && CanRunNativeMovingFire(pawn, __instance);
            opening = new Opening { verb = __instance, native = native };
        }

        private static void AcceptOpening(Verb __instance, bool __result)
        {
            if (__result) AcceptExternalOpening(__instance);
        }

        internal static void AcceptExternalOpening(Verb verb)
        {
            if (verb == null || opening.verb != verb || !opening.native) return;
            Pawn pawn = verb.CasterPawn;
            if (Live(pawn) && (verb.state == VerbState.Bursting
                || IsBusyFor(pawn.stances?.curStance, verb)
                || IsBusyFor(readOffHandStance(pawn), verb)))
                Remember(pawn, verb);
        }

        private static void EndOpening(SavedOpening __state)
        {
            if (__state.entered) opening = __state.previous;
        }

        private static void StanceChanged(Pawn_StanceTracker __instance)
        {
            if (!Available || !IsNativeMovingStance(__instance?.curStance)) return;
            Pawn pawn = __instance.pawn;
            if (!Live(pawn) || !RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)) return;
            if (Enabled || (opening.native && opening.verb?.CasterPawn == pawn))
                AdoptStance(pawn, __instance.curStance, ReferenceEquals(__instance, pawn.stances));
        }

        private static bool FilterWalkFire(bool allowed, Pawn pawn)
            => allowed && !OwnsMovingFire(pawn);

        private static void RunsAndGunsPostfix(Pawn __0, ref bool __result)
        {
            if (opening.verb != null && opening.verb.CasterPawn == __0 && opening.verb.IsMeleeAttack) return;
            if (__result && OwnsMovingFire(__0)) __result = false;
        }

        private static bool FilterTactics(bool allowed, Pawn pawn)
            => allowed && !OwnsMovingFire(pawn);

        private static bool FilterTrackerTactics(bool allowed, Pawn_StanceTracker tracker)
            => allowed && !OwnsMovingFire(tracker?.pawn);

        private static bool FilterAccuracy(bool allowed, Thing equipment)
            => allowed && (!(equipment?.ParentHolder is Pawn_EquipmentTracker holder)
                || !SuppressMovingPenalty(holder.pawn));

        private static bool SuppressMovingPenalty(Pawn pawn)
            => !((pawn?.stances?.curStance as Stance_Busy)?.verb?.IsMeleeAttack == true)
                && OwnsMovingFire(pawn);

        private static bool MovementPenaltyPrefix(float __0, Pawn __1, ref float __result)
        {
            if (!SuppressMovingPenalty(__1)) return true;
            __result = __0;
            return false;
        }

        private static IEnumerable<CodeInstruction> WalkFireTranspiler(IEnumerable<CodeInstruction> instructions)
            => FilterField(instructions, walkFireField, OpCodes.Ldfld, OpCodes.Ldarg_0, nameof(FilterWalkFire));

        private static IEnumerable<CodeInstruction> RefreshWrapper(IEnumerable<CodeInstruction> instructions)
            => instructions;

        private static IEnumerable<CodeInstruction> AccuracyTranspiler(IEnumerable<CodeInstruction> instructions)
            => FilterField(instructions, runAndGunField, OpCodes.Ldsfld, OpCodes.Ldarg_2, nameof(FilterAccuracy));

        private static IEnumerable<CodeInstruction> CooldownTranspiler(IEnumerable<CodeInstruction> instructions)
            => FilterField(instructions, runAndGunField, OpCodes.Ldsfld, OpCodes.Ldarg_1, nameof(FilterTactics));

        private static IEnumerable<CodeInstruction> FilterField(IEnumerable<CodeInstruction> instructions,
            FieldInfo field, OpCode load, OpCode argument, string filter)
        {
            var result = new List<CodeInstruction>();
            int matches = 0;
            foreach (CodeInstruction code in instructions)
            {
                result.Add(code);
                if (code.opcode != load || !Equals(code.operand, field)) continue;
                matches++;
                result.Add(new CodeInstruction(argument));
                result.Add(new CodeInstruction(OpCodes.Call,
                    AccessTools.DeclaredMethod(typeof(RimKataRulesOfEngagementMovingFire), filter)));
            }
            if (matches != 1) throw new InvalidOperationException(
                "RoE moving-fire field boundary changed: " + filter + " (" + matches + ").");
            return result;
        }

        private static bool WarmupPrefix(Pawn __0, ref Stance __1, ref bool __result)
        {
            Verb verb = (__1 as Stance_Busy)?.verb;
            if (verb?.IsMeleeAttack != false || !OwnsMovingFire(__0, verb)) return true;
            __result = false;
            return false;
        }

        private static Stance_Cooldown KitingCooldown(int ticks, LocalTargetInfo target, Verb verb)
            => OwnsMovingFire(verb?.CasterPawn, verb)
                ? new Stance_RimKataRoECooldown(ticks, target, verb)
                : createRoECooldown(ticks, target, verb);

        private static IEnumerable<CodeInstruction> KitingTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            ConstructorInfo constructor = cooldownType.GetConstructor(
                new[] { typeof(int), typeof(LocalTargetInfo), typeof(Verb) });
            var result = new List<CodeInstruction>(instructions);
            int matches = 0;
            foreach (CodeInstruction code in result)
            {
                if (code.opcode != OpCodes.Newobj || !Equals(code.operand, constructor)) continue;
                matches++;
                code.opcode = OpCodes.Call;
                code.operand = AccessTools.DeclaredMethod(typeof(RimKataRulesOfEngagementMovingFire),
                    nameof(KitingCooldown));
            }
            if (matches != 1) throw new InvalidOperationException("RoE kiting cooldown boundary changed.");
            return result;
        }

        private static Func<int, LocalTargetInfo, Verb, Stance_Cooldown> CooldownFactory()
        {
            ConstructorInfo constructor = cooldownType.GetConstructor(
                new[] { typeof(int), typeof(LocalTargetInfo), typeof(Verb) });
            if (constructor == null) throw new MissingMethodException(cooldownType.FullName, ".ctor");
            var method = new DynamicMethod("RimKata_RoE_Cooldown", typeof(Stance_Cooldown),
                new[] { typeof(int), typeof(LocalTargetInfo), typeof(Verb) },
                typeof(RimKataRulesOfEngagementMovingFire).Module, true);
            ILGenerator il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Newobj, constructor);
            il.Emit(OpCodes.Ret);
            return (Func<int, LocalTargetInfo, Verb, Stance_Cooldown>)method.CreateDelegate(
                typeof(Func<int, LocalTargetInfo, Verb, Stance_Cooldown>));
        }

        private static Type RequiredType(Assembly owner, string name)
            => RimKataActiveModTypes.Find(owner, name) ?? throw new TypeLoadException(name);

        private static MethodInfo RequiredMethod(Type type, string name, Type result, params Type[] arguments)
        {
            MethodInfo method = AccessTools.DeclaredMethod(type, name, arguments);
            if (method == null || !method.IsStatic || method.ReturnType != result)
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        private static FieldInfo RequiredBoolField(Type type, string name, bool isStatic)
        {
            FieldInfo field = AccessTools.DeclaredField(type, name);
            if (field == null || field.IsStatic != isStatic || field.FieldType != typeof(bool))
                throw new MissingFieldException(type.FullName, name);
            return field;
        }

        private static Func<bool> BoolReader(FieldInfo field)
        {
            var method = new DynamicMethod("RimKata_RoE_" + field.Name,
                typeof(bool), Type.EmptyTypes, typeof(RimKataRulesOfEngagementMovingFire).Module, true);
            ILGenerator il = method.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<bool>)method.CreateDelegate(typeof(Func<bool>));
        }

        private static Func<Pawn, bool> PawnToggleReader(MethodInfo compFor)
        {
            var method = new DynamicMethod("RimKata_RoE_WalkFireFor",
                typeof(bool), new[] { typeof(Pawn) }, typeof(RimKataRulesOfEngagementMovingFire).Module, true);
            ILGenerator il = method.GetILGenerator();
            Label found = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, compFor);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brtrue, found);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(found);
            il.Emit(OpCodes.Ldfld, walkFireField);
            il.Emit(OpCodes.Ret);
            return (Func<Pawn, bool>)method.CreateDelegate(typeof(Func<Pawn, bool>));
        }

        private static HarmonyMethod Patch(string method)
            => new HarmonyMethod(typeof(RimKataRulesOfEngagementMovingFire), method);
    }
    // RoE's kiting job may release a cooldown even with Walk-fire off. Preserve
    // that job's mobility and exact cooldown without reintroducing RoE's firing owner.
    public sealed class Stance_RimKataRoECooldown : Stance_Cooldown
    {
        public Stance_RimKataRoECooldown() { }
        public Stance_RimKataRoECooldown(int ticks, LocalTargetInfo focusTarg, Verb verb)
            : base(ticks, focusTarg, verb) { }
        public override bool StanceBusy => Pawn?.pather?.Moving != true;
    }
}

