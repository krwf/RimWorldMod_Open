using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    // A weapon art is an Ariandel spell, not the hit event of a normal swing.
    // Publish the original comp. Ariandel still owns selection, costs, movement and recovery.
    internal static class RimKataMiliraArts
    {
        private const string Library = "AriandelLibrary.";
        private const string Spell = Library + "Spell.";
        private static readonly ConditionalWeakTable<Pawn, ThingComp> sources = new();
        private static Type skills, job, art, staged;
        private static PropertyInfo instance, spells, sourceWeapon;
        private static MethodInfo bind, register, withdraw;
        private static FieldInfo jobRequest, requestSource, definition, components;
        private static Func<Pawn, Thing> castingWeapon;
        private static bool enabled;

        private static Type Require(string name)
            => RimKataActiveModTypes.Find(name) ?? throw new TypeLoadException(name);

        internal static void Apply(Harmony harmony)
        {
            if (enabled) return;
            var hooks = new List<(MethodInfo original, MethodInfo handler)>();
            try
            {
                Type game = Require(Library + "AriandelLibrary_GameComponent");
                Type casting = Require(Spell + "SpellCasting");
                Type source = Require(Spell + "SpellSourceRef");
                Type request = Require(Spell + "SpellRequest");
                skills = Require(Library + "CompWeaponSkills");
                job = Require(Spell + "SpellJob");
                art = Require(Spell + "SpellCompProperties_WeaponArt");
                staged = Require(Spell + "SpellCompProperties_StagedWeaponArt");
                instance = Property(game, "Instance");
                spells = Property(game, "Spells");
                sourceWeapon = Property(source, "Equipment");
                bind = Method(skills, "BindCaster");
                register = Method(casting, "RegisterSource");
                withdraw = Method(casting, "WithdrawSource", new[] { Require(Spell + "ISpellSourceProvider"), typeof(string) });
                jobRequest = Field(job, "Request");
                requestSource = Field(request, "source");
                definition = Field(source, "def");
                components = Field(definition.FieldType, "comps");
                var pawn = Expression.Parameter(typeof(Pawn));
                var current = Method(casting, "Current", new[] { typeof(Pawn) });
                var run = Expression.Variable(current.ReturnType);
                castingWeapon = Expression.Lambda<Func<Pawn, Thing>>(Expression.Block(new[] { run },
                    Expression.Assign(run, Expression.Call(current, pawn)),
                    Expression.Condition(Expression.ReferenceEqual(run, Expression.Constant(null, run.Type)),
                        Expression.Constant(null, typeof(Thing)), Expression.Property(run, "Equipment"))), pawn).Compile();

                // Restrict the substitution to the exact equipment check inside each action.
                // Never swap the pawn's primary or change what an unrelated caller reads.
                foreach (var (type, name) in new[]
                {
                    (skills, "get_EquippedPawn"),
                    (Require(Spell + "WeaponArtRun"), "Prepare"),
                    (Require(Spell + "WeaponArtRun"), "Move"),
                    (Require(Spell + "StagedWeaponArtRun"), "Prepare"),
                    (Require(Spell + "StagedWeaponArtRun"), "Advance"),
                    (Require(Spell + "FiniteSpellExecution"), "Tick"),
                    (Require(Spell + "FiniteSpellExecution"), "SettlePlayback"),
                    (Require(Library + "AnimFw.Playback.FlyingObjectCastPlaybackData"), "TryValidateTarget"),
                    (Require("MiliraImperium.SpellComp_AncientLightningSpear"), "Release"),
                    (Require("MiliraImperium.SpellComp_DragonboltSlash"), "Release")
                }) Hook(Method(type, name), nameof(UseSourceWeapon), HarmonyPatchType.Transpiler);
                Hook(Method(casting, "Discover"), nameof(AfterDiscovery));
                Hook(Method(typeof(RimKataEligibilityCache), "UpdateRegisteredSecondaryWeapon"), nameof(AfterRegistration));
                Hook(Method(typeof(RimKataEquippedWeaponPlans), "Sync"), nameof(AfterEquipment));
                Hook(Method(typeof(RimKataEquippedWeaponPlans), "Forget"), nameof(AfterEquipment));
                enabled = true;
            }
            catch (Exception error)
            {
                for (int i = hooks.Count - 1; i >= 0; --i)
                {
                    try { harmony.Unpatch(hooks[i].original, hooks[i].handler); }
                    catch (Exception cleanup) { Log.Message("[RimKata] Milira spell hook cleanup: " + cleanup); }
                }
                Log.Warning("[RimKata] Milira secondary weapon arts unavailable: " + error);
                return;
            }
            RimKataMiliraOdachi.Apply(harmony);
            ConnectOrders(harmony);
            RimKataMiliraArtVisual.Apply(harmony);
            try
            {
                Hook(Method(Require(Spell + "SpellSourceRef"), "get_Command"), nameof(AfterCommand));
            }
            catch (Exception error)
            {
                Log.Message("[RimKata] Milira offhand command labels unavailable: " + error);
            }

            void Hook(MethodInfo original, string handler, HarmonyPatchType kind = HarmonyPatchType.Postfix)
            {
                var patch = new HarmonyMethod(typeof(RimKataMiliraArts), handler);
                hooks.Add((original, patch.method));
                RimKataStartupPatches.Patch(harmony, original, kind == HarmonyPatchType.Prefix ? patch : null,
                    kind == HarmonyPatchType.Postfix ? patch : null, kind == HarmonyPatchType.Transpiler ? patch : null);
            }
        }

        private static MethodInfo Method(Type type, string name, Type[] args = null)
            => AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.FullName, name);
        private static PropertyInfo Property(Type type, string name)
            => AccessTools.DeclaredProperty(type, name) ?? throw new MissingMemberException(type.FullName, name);
        private static FieldInfo Field(Type type, string name)
            => AccessTools.DeclaredField(type, name) ?? throw new MissingFieldException(type.FullName, name);

        internal static bool IsSecondary(Pawn pawn, Thing weapon)
            => enabled && weapon is ThingWithComps item && pawn?.Spawned == true && !pawn.Dead
                && item.ParentHolder == pawn.equipment && pawn.equipment?.Primary is ThingWithComps first && first != item
                && RimKataEligibilityCache.IsCachedQualifiedPawn(pawn) && RimKataMiliraCompat.Weapon(item)
                && RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.SecondaryWeapon)
                && RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn) == item;

        internal static bool IsCasting(Pawn pawn)
            => enabled && pawn != null && (job.IsInstanceOfType(pawn.CurJob) || castingWeapon(pawn) != null);

        private static ThingWithComps ForCast(Pawn_EquipmentTracker tracker, Thing expected)
        {
            ThingWithComps primary = tracker.Primary;
            return expected != primary && IsSecondary(tracker.pawn, expected) ? (ThingWithComps)expected : primary;
        }

        private static IEnumerable<CodeInstruction> UseSourceWeapon(IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            var primary = AccessTools.PropertyGetter(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Primary));
            int replaced = 0;
            foreach (CodeInstruction code in instructions)
            {
                if (!code.Calls(primary)) { yield return code; continue; }
                ++replaced;
                Type type = original.DeclaringType;
                bool parameter = type.Name is "WeaponArtRun" or "StagedWeaponArtRun" || original.Name == "Release";
                var load = new CodeInstruction(parameter ? OpCodes.Ldarg_1 : OpCodes.Ldarg_0);
                yield return load.MoveLabelsFrom(code).MoveBlocksFrom(code);
                if (parameter) type = original.GetParameters()[0].ParameterType;
                if (type.IsByRef)
                {
                    var view = Field(type.GetElementType(), "Cast");
                    yield return new CodeInstruction(OpCodes.Ldfld, view);
                    type = view.FieldType;
                }
                if (type.Name == "FlyingObjectCastPlaybackData")
                    yield return new CodeInstruction(OpCodes.Ldfld, Field(type, "Equipment"));
                else
                    yield return new CodeInstruction(OpCodes.Call, Property(type,
                        type.Name == "FiniteSpellExecution" ? "castingEquipment" : "Equipment").GetGetMethod(true));
                yield return CodeInstruction.Call(typeof(RimKataMiliraArts), nameof(ForCast));
            }
            if (replaced != 1) throw new InvalidOperationException("Unexpected equipment check in " + original);
        }

        private static void AfterRegistration(Pawn __0, ThingWithComps __1) => Refresh(__0, __1);

        // Ariandel supplies its own cached commands outside CompEquippable's extras.
        private static void AfterCommand(Pawn ___pawn, object ___provider, Gizmo __result)
        {
            if (___pawn == null || ___provider is not ThingComp comp || !skills.IsInstanceOfType(comp)) return;
            var secondary = sources.TryGetValue(___pawn, out var active) && active == comp
                && comp.parent != ___pawn.equipment?.Primary ? comp.parent : null;
            RimKataSecondaryEquipmentGizmos.RestoreIfChanged(__result, secondary);
            if (secondary != null) RimKataSecondaryEquipmentGizmos.Mark(__result, secondary);
        }

        private static void AfterEquipment(Pawn __0)
        {
            if (!enabled || __0 == null) return;
            Refresh(__0, RimKataResponseVisualParticipantCache.BodyVisualFor(__0)?.equipmentSecondary);
        }

        private static void AfterDiscovery(Pawn __0)
        {
            if (enabled && __0?.equipment?.AllEquipmentListForReading.Count > 1)
                Refresh(__0, RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(__0), true);
        }

        // A save restore and an in-place slot swap need not send Notify_Equipped.
        private static void Refresh(Pawn pawn, ThingWithComps weapon, bool rediscover = false)
        {
            if (!enabled || pawn == null) return;
            sources.TryGetValue(pawn, out ThingComp old);
            if (old == null && weapon == null) return;
            try
            {
                ThingComp next = null;
                if (IsSecondary(pawn, weapon) && RimKataWeaponSlotUtility.CanUseSecondarySlot(pawn, true)
                    && RimKataWeaponSlotUtility.CanUseOneHandWeapon(pawn, weapon, true))
                {
                    if (!rediscover) RimKataMiliraOdachi.Refresh(pawn);
                    foreach (var comp in weapon.AllComps)
                        if (skills.IsInstanceOfType(comp)) { next = comp; break; }
                }
                if (next == old && (!rediscover || next == null)) return;
                object game = instance.GetValue(null);
                if (game == null || spells.GetValue(game) is not object manager) return;
                if (old != null && old != next)
                {
                    sources.Remove(pawn);
                    if (old.parent != pawn.equipment?.Primary && old.parent.ParentHolder == pawn.equipment)
                        withdraw.Invoke(manager, new object[] { old, "Off-hand weapon changed." });
                }
                if (next == null) return;
                bind.Invoke(next, new object[] { pawn });
                register.Invoke(manager, new object[] { next });
                sources.AddOrUpdate(pawn, next);
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimKata] Milira weapon skill registration for " + weapon + ": " + error,
                    21002531 ^ pawn.thingIDNumber);
            }
        }

        // Automatic casts go through AutoSpellPawnState. Manual arts and Odachi
        // abilities both arrive here. Leave movement and unrelated orders alone.
        private static void ConnectOrders(Harmony harmony)
        {
            MethodInfo target = AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob));
            var prepare = new HarmonyMethod(typeof(RimKataMiliraArts), nameof(QueueOtherArt)) { priority = Priority.First };
            var compare = new HarmonyMethod(typeof(RimKataMiliraArts), nameof(CompareOrders));
            try
            {
                RimKataStartupPatches.Patch(harmony, target, prefix: prepare, transpiler: compare);
            }
            catch (Exception error)
            {
                if (target != null)
                {
                    try { harmony.Unpatch(target, compare.method); harmony.Unpatch(target, prepare.method); }
                    catch (Exception cleanup) { Log.Message("[RimKata] Milira order cleanup: " + cleanup); }
                }
                Log.Warning("[RimKata] Milira manual art queuing unavailable: " + error);
            }
        }

        private static void QueueOtherArt(Pawn ___pawn, Job __0, ref bool requestQueueing)
        {
            if (!requestQueueing && __0 != null && (__0.ability != null || job.IsInstanceOfType(__0))
                && OtherArt(___pawn, ___pawn.CurJob, __0)) requestQueueing = true;
        }

        // Vanilla returns success without queuing when two SpellJobs use the same
        // Def, verb and cells. Only distinguish this pawn's two different weapons.
        private static IEnumerable<CodeInstruction> CompareOrders(IEnumerable<CodeInstruction> instructions)
        {
            var same = AccessTools.Method(typeof(Job), nameof(Job.JobIsSameAs));
            int count = 0;
            foreach (var code in instructions)
            {
                if (code.Calls(same))
                {
                    count++;
                    code.opcode = OpCodes.Call;
                    code.operand = AccessTools.Method(typeof(RimKataMiliraArts), nameof(SameOrder));
                }
                yield return code;
            }
            if (count != 1) throw new InvalidOperationException("Unexpected order comparison count.");
        }

        private static bool SameOrder(Job current, Pawn pawn, Job next)
            => current.JobIsSameAs(pawn, next) && (!job.IsInstanceOfType(next) || !OtherArt(pawn, current, next));

        private static bool OtherArt(Pawn pawn, Job current, Job next)
        {
            if (current == null || current == next || !RimKataEligibilityCache.IsCachedQualifiedPawn(pawn)
                || (current.ability == null && !job.IsInstanceOfType(current))) return false;
            var first = MovementWeapon(pawn, current);
            if (first == null) return false;
            var second = MovementWeapon(pawn, next);
            if (second == null || first == second) return false;
            var primary = pawn.equipment?.Primary;
            return first == primary && IsSecondary(pawn, second) || second == primary && IsSecondary(pawn, first);
        }

        private static ThingWithComps MovementWeapon(Pawn pawn, Job order)
        {
            if (order.ability != null) return RimKataMiliraOdachi.Supplier(pawn, order.ability.def);
            if (!job.IsInstanceOfType(order) || jobRequest.GetValue(order) is not object request
                || requestSource.GetValue(request) is not object source
                || sourceWeapon.GetValue(source) is not ThingWithComps item || !RimKataMiliraCompat.Weapon(item)
                || definition.GetValue(source) is not object def || components.GetValue(def) is not IList list) return null;
            foreach (object comp in list) if (art.IsInstanceOfType(comp) || staged.IsInstanceOfType(comp)) return item;
            return null;
        }
    }
}
