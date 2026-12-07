using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    internal static class RimKataSimpleSidearmsPickup
    {
        private delegate bool CanPickup(ThingWithComps weapon, Pawn pawn, out string reason);
        private static Type providerType;
        private static Func<FloatMenuOptionProvider, Thing, FloatMenuContext, FloatMenuOption> nativeOption;
        private static Func<JobDef> equipJob;
        private static Func<ConceptDef> concept;
        private static CanPickup canPickup;
        private static MethodInfo carriedMethod, countMethod;
        private static Func<Pawn, bool, bool, List<ThingWithComps>> carriedWeapons;
        private static Func<Pawn, int, int> countWeapons;
        private static Func<Thing, bool> toolOnly;
        private static FieldInfo pairThing, pairStuff;
        private static bool installed;
        [ThreadStatic] private static PickupAttempt currentPickup;
        [ThreadStatic] private static PickupAllowance currentAllowance;
        [ThreadStatic] private static Pawn secondaryCountOwner;
        private static readonly ConditionalWeakTable<Pawn, JobMarks> pending = new ConditionalWeakTable<Pawn, JobMarks>();
        private static readonly ConditionalWeakTable<FloatMenuOption, MenuPair> menuPairs = new ConditionalWeakTable<FloatMenuOption, MenuPair>();

        private sealed class JobMarks { internal List<int> ids = new List<int>(); }
        private sealed class PickupAttempt { internal Pawn pawn; internal ThingWithComps acquired; }
        private sealed class PickupAllowance { internal Pawn pawn; internal ThingWithComps weapon; }
        private sealed class MenuPair { internal FloatMenuOption original; }

        internal static bool Apply(Type memory)
        {
            var harmony = new Harmony("krwf.rimkata.simplesidearms.pickup");
            try
            {
                providerType = memory.Assembly.GetType("PeteTimesSix.SimpleSidearms.FloatMenuOptionProvider_EquipSidearm", true);
                // SS inherits this implementation. Harmony needs the declared
                // method, not a MethodInfo reflected through the derived provider.
                MethodInfo options = AccessTools.DeclaredMethod(typeof(FloatMenuOptionProvider), nameof(FloatMenuOptionProvider.GetOptionsFor),
                    new[] { typeof(Thing), typeof(FloatMenuContext) });
                if (options?.ReturnType != typeof(IEnumerable<FloatMenuOption>))
                    throw new MissingMethodException(providerType.FullName, "GetOptionsFor");
                MethodInfo getOption = AccessTools.DeclaredMethod(providerType, "GetSingleOptionFor",
                    new[] { typeof(Thing), typeof(FloatMenuContext) });
                if (getOption?.ReturnType != typeof(FloatMenuOption))
                    throw new MissingMethodException(providerType.FullName, "GetSingleOptionFor");
                var provider = Expression.Parameter(typeof(FloatMenuOptionProvider), "provider");
                var thing = Expression.Parameter(typeof(Thing), "thing");
                var context = Expression.Parameter(typeof(FloatMenuContext), "context");
                nativeOption = Expression.Lambda<Func<FloatMenuOptionProvider, Thing, FloatMenuContext, FloatMenuOption>>(
                    Expression.Call(Expression.Convert(provider, providerType), getOption, thing, context), provider, thing, context).Compile();
                Type defOf = memory.Assembly.GetType("SimpleSidearms.rimworld.SidearmsDefOf", true);
                equipJob = StaticField<JobDef>(defOf, "EquipSecondary");
                concept = StaticField<ConceptDef>(defOf, "Concept_SimpleSidearmsBasic");
                Type stats = memory.Assembly.GetType("PeteTimesSix.SimpleSidearms.Utilities.StatCalculator", true);
                MethodInfo canPickupMethod = AccessTools.DeclaredMethod(stats, "CanPickupSidearmInstance",
                    new[] { typeof(ThingWithComps), typeof(Pawn), typeof(string).MakeByRefType() });
                canPickup = (CanPickup)Delegate.CreateDelegate(typeof(CanPickup), canPickupMethod);
                MethodInfo canPickupType = AccessTools.DeclaredMethod(stats, "CanPickupSidearmType");
                Type pair = canPickupType.GetParameters()[0].ParameterType;
                pairThing = AccessTools.Field(pair, "thing");
                pairStuff = AccessTools.Field(pair, "stuff");
                Type extensions = memory.Assembly.GetType("PeteTimesSix.SimpleSidearms.Extensions", true);
                carriedMethod = AccessTools.DeclaredMethod(extensions, "GetCarriedWeapons",
                    new[] { typeof(Pawn), typeof(bool), typeof(bool) });
                carriedWeapons = (Func<Pawn, bool, bool, List<ThingWithComps>>)Delegate.CreateDelegate(
                    typeof(Func<Pawn, bool, bool, List<ThingWithComps>>), carriedMethod);
                countMethod = AccessTools.DeclaredMethod(stats, "countForLimitType");
                var countPawn = Expression.Parameter(typeof(Pawn), "pawn");
                var kind = Expression.Parameter(typeof(int), "kind");
                countWeapons = Expression.Lambda<Func<Pawn, int, int>>(Expression.Call(countMethod,
                    countPawn, Expression.Convert(kind, countMethod.GetParameters()[1].ParameterType)), countPawn, kind).Compile();
                MethodInfo toPair = AccessTools.DeclaredMethod(extensions, "toThingDefStuffDefPair", new[] { typeof(Thing) });
                toolOnly = Expression.Lambda<Func<Thing, bool>>(Expression.Call(
                    AccessTools.DeclaredMethod(extensions, "isToolNotWeapon", new[] { pair }),
                    Expression.Call(toPair, thing)), thing).Compile();
                Type driver = memory.Assembly.GetType("SimpleSidearms.rimworld.JobDriver_EquipSidearm", true);
                MethodInfo toils = AccessTools.DeclaredMethod(driver, "MakeNewToils", Type.EmptyTypes);
                if (toils?.ReturnType != typeof(IEnumerable<Toil>))
                    throw new MissingMethodException(driver.FullName, "MakeNewToils");
                MethodInfo add = AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.TryAdd),
                    new[] { typeof(Thing), typeof(bool) });
                MethodInfo pickup = null;
                foreach (MethodInfo method in AccessTools.GetDeclaredMethods(driver))
                {
                    if (!method.Name.StartsWith("<MakeNewToils>", StringComparison.Ordinal)
                        || method.IsStatic || method.ReturnType != typeof(void) || method.GetParameters().Length != 0) continue;
                    int calls = 0;
                    foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(method))
                        if (instruction.Calls(add)) calls++;
                    if (calls == 0) continue;
                    if (calls != 1 || pickup != null)
                        throw new InvalidOperationException("Simple Sidearms inventory pickup call is ambiguous.");
                    pickup = method;
                }
                if (pickup == null) throw new MissingMethodException(driver.FullName, "pickup TryAdd");
                RimKataStartupPatches.Patch(harmony, pickup,
                    transpiler: new HarmonyMethod(typeof(RimKataSimpleSidearmsPickup), nameof(SeparatePickupStack)));
                RimKataStartupPatches.Patch(harmony, toils,
                    postfix: new HarmonyMethod(typeof(RimKataSimpleSidearmsPickup), nameof(PrepareToils)));
                RimKataStartupPatches.Patch(harmony, options,
                    postfix: new HarmonyMethod(typeof(RimKataSimpleSidearmsPickup), nameof(AppendPickupOption)));
                RimKataStartupPatches.Patch(harmony, countMethod,
                    transpiler: new HarmonyMethod(typeof(RimKataSimpleSidearmsPickup), nameof(CountTranspiler)));
                RimKataStartupPatches.Patch(harmony, canPickupType,
                    transpiler: new HarmonyMethod(typeof(RimKataSimpleSidearmsPickup), nameof(PickupCountTranspiler)));
                RimKataStartupPatches.Patch(harmony,
                    AccessTools.Constructor(typeof(FloatMenu), new[] { typeof(List<FloatMenuOption>) }),
                    postfix: new HarmonyMethod(typeof(RimKataSimpleSidearmsPickup), nameof(PlaceCompanions)));
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                installed = false;
                harmony.UnpatchAll(harmony.Id);
                Log.Warning("[RimKata] Simple Sidearms secondary pickup was not applied.\n" + exception);
                return false;
            }
        }

        private static Func<T> StaticField<T>(Type owner, string name)
        {
            FieldInfo field = AccessTools.Field(owner, name);
            if (field?.FieldType != typeof(T) || !field.IsStatic) throw new MissingFieldException(owner.FullName, name);
            return Expression.Lambda<Func<T>>(Expression.Field(null, field)).Compile();
        }

        internal static bool Available(Pawn pawn) => installed && RimKataSimpleSidearmsSecondary.Available(pawn);

        private static void AppendPickupOption(FloatMenuOptionProvider __instance, Thing __0, FloatMenuContext __1,
            ref IEnumerable<FloatMenuOption> __result)
        {
            // SS inherits this method from the common provider. The exact type
            // guard leaves every other provider and its original enumeration alone.
            if (installed && __instance.GetType() == providerType && __result != null
                && RimKataSimpleSidearmsSecondary.CanRegister(__1.FirstSelectedPawn))
                __result = WithPickupOption(__result, __instance, __0, __1);
        }

        private static IEnumerable<FloatMenuOption> WithPickupOption(IEnumerable<FloatMenuOption> original,
            FloatMenuOptionProvider provider, Thing weapon, FloatMenuContext context)
        {
            foreach (FloatMenuOption option in original)
            {
                yield return option;
                if (option == null) continue;
                FloatMenuOption companion = Companion(option, provider, weapon, context);
                if (companion != null) yield return companion;
            }
        }

        private static FloatMenuOption Companion(FloatMenuOption original, FloatMenuOptionProvider provider,
            Thing weapon, FloatMenuContext context)
        {
            Pawn pawn = context.FirstSelectedPawn;
            PickupAllowance previous = currentAllowance;
            currentAllowance = new PickupAllowance { pawn = pawn, weapon = weapon as ThingWithComps };
            FloatMenuOption option;
            try { option = nativeOption(provider, weapon, context); }
            finally { currentAllowance = previous; }
            if (option == null) return null;
            option.Label += " [RimKata]";
            option.orderInPriority = original.orderInPriority;
            menuPairs.Add(option, new MenuPair { original = original });
            if (option.Disabled || EquipmentUtility.AlreadyBondedToWeapon(weapon, pawn)) return option;
            option.action = () =>
            {
                string confirmation = EquipmentUtility.GetPersonaWeaponConfirmationText(weapon, pawn);
                Action submit = () => RimKataMultiplayerCommands.OrderSidearmsSecondaryPickup(pawn, weapon as ThingWithComps);
                if (confirmation.NullOrEmpty()) submit();
                else Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(confirmation, submit));
            };
            return option;
        }

        private static IEnumerable<CodeInstruction> CountTranspiler(IEnumerable<CodeInstruction> source)
        {
            int replacements = 0;
            foreach (CodeInstruction code in source)
            {
                if (code.Calls(carriedMethod))
                {
                    code.operand = AccessTools.Method(typeof(RimKataSimpleSidearmsPickup), nameof(CountedWeapons));
                    replacements++;
                }
                yield return code;
            }
            if (replacements != 1) throw new InvalidOperationException("Simple Sidearms weapon count boundary changed.");
        }

        private static List<ThingWithComps> CountedWeapons(Pawn pawn, bool includeEquipped, bool includeTools)
        {
            List<ThingWithComps> result = carriedWeapons(pawn, includeEquipped, includeTools);
            if (!Available(pawn)) return result;
            bool secondary = secondaryCountOwner == pawn;
            for (int i = result.Count - 1; i >= 0; i--)
                if (RimKataSimpleSidearmsSecondary.IsReserved(pawn, result[i]) != secondary) result.RemoveAt(i);
            // SS's native carried list contains its primary and inventory, but
            // does not include the equipped RK offhand. Count that real weapon once.
            if (secondary && includeEquipped
                && RimKataEligibilityCache.TryGetRegisteredSecondaryWeapon(pawn, out ThingWithComps held)
                && held?.Destroyed == false && held.ParentHolder == pawn.equipment
                && held != pawn.equipment.Primary && !result.Contains(held)
                && (includeTools || !toolOnly(held))) result.Add(held);
            return result;
        }

        private static IEnumerable<CodeInstruction> PickupCountTranspiler(IEnumerable<CodeInstruction> source)
        {
            int replacements = 0;
            foreach (CodeInstruction code in source)
            {
                if (code.Calls(countMethod))
                {
                    // Keep SS's limits and comparisons; supply the requested
                    // slot's count only at these four pickup count calls.
                    yield return new CodeInstruction(OpCodes.Ldarga_S, (byte)0).MoveLabelsFrom(code);
                    yield return new CodeInstruction(OpCodes.Ldfld, pairThing);
                    yield return new CodeInstruction(OpCodes.Ldarga_S, (byte)0);
                    yield return new CodeInstruction(OpCodes.Ldfld, pairStuff);
                    code.operand = AccessTools.Method(typeof(RimKataSimpleSidearmsPickup), nameof(CountForPickup));
                    replacements++;
                }
                yield return code;
            }
            if (replacements != 4) throw new InvalidOperationException("Simple Sidearms pickup count calls changed.");
        }

        private static int CountForPickup(Pawn pawn, int kind, ThingDef def, ThingDef stuff)
        {
            PickupAllowance scope = currentAllowance;
            Pawn previous = secondaryCountOwner;
            secondaryCountOwner = scope != null && scope.pawn == pawn && scope.weapon != null
                && scope.weapon.def == def && scope.weapon.Stuff == stuff ? pawn : null;
            try { return countWeapons(pawn, kind); }
            finally { secondaryCountOwner = previous; }
        }

        private static bool CanReserve(ThingWithComps weapon, Pawn pawn)
        {
            PickupAllowance previous = currentAllowance;
            currentAllowance = new PickupAllowance { pawn = pawn, weapon = weapon };
            try { return canPickup(weapon, pawn, out _); }
            finally { currentAllowance = previous; }
        }

        private static void PlaceCompanions(List<FloatMenuOption> ___options)
        {
            if (!installed || ___options == null) return;
            // FloatMenu sorts disabled SS options separately from an allowed RK
            // reserve option. Relocate only our paired item after that native sort;
            // preserve both options' actual priority, action and disabled state.
            List<FloatMenuOption> companions = null;
            foreach (FloatMenuOption option in ___options)
                if (option != null && menuPairs.TryGetValue(option, out _))
                    (companions ?? (companions = new List<FloatMenuOption>())).Add(option);
            if (companions == null) return;
            foreach (FloatMenuOption companion in companions)
            {
                if (!menuPairs.TryGetValue(companion, out MenuPair pair)) continue;
                int i = ___options.IndexOf(companion);
                int originalIndex = ___options.IndexOf(pair.original);
                if (originalIndex < 0 || originalIndex + 1 == i) continue;
                ___options.RemoveAt(i);
                if (originalIndex > i) originalIndex--;
                ___options.Insert(originalIndex + 1, companion);
            }
        }

        internal static void ExecutePickup(Pawn pawn, ThingWithComps weapon)
        {
            // The player may have confirmed a persona dialog, queued the command,
            // or received it over the network after the original menu was built.
            if (!installed || !RimKataSimpleSidearmsSecondary.CanRegister(pawn)
                || pawn.Spawned != true || pawn.Dead || pawn.Downed
                || weapon == null || weapon.Destroyed || !weapon.Spawned || weapon.Map != pawn.Map
                || weapon.TryGetComp<CompEquippable>() == null || weapon.IsBurning()
                || !pawn.CanReach(weapon, PathEndMode.ClosestTouch, Danger.Deadly)
                || !pawn.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)
                || weapon.def.IsRangedWeapon && pawn.WorkTagIsDisabled(WorkTags.Shooting)
                || pawn.IsQuestLodger() && !EquipmentUtility.QuestLodgerCanEquip(weapon, pawn)
                || !EquipmentUtility.CanEquip(weapon, pawn, out _, checkBonded: false)
                || EquipmentUtility.AlreadyBondedToWeapon(weapon, pawn)
                || !CanReserve(weapon, pawn)) return;
            Job job = JobMaker.MakeJob(equipJob(), weapon);
            MarkJob(pawn, job);
            weapon.SetForbidden(false);
            UnityEngine.Vector3 drawPos = weapon.DrawPos;
            Map map = weapon.MapHeld;
            bool accepted = false;
            try { accepted = pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc); }
            finally { if (!accepted) UnmarkJob(pawn, job); }
            if (!accepted) return;
            FleckMaker.Static(drawPos, map, FleckDefOf.FeedbackEquip);
            PlayerKnowledgeDatabase.KnowledgeDemonstrated(concept(), KnowledgeAmount.SmallInteraction);
        }

        internal static void MarkJob(Pawn pawn, Job job)
        {
            if (!installed || pawn == null || job == null) return;
            JobMarks marks = pending.GetOrCreateValue(pawn);
            Prune(pawn, marks.ids);
            if (!marks.ids.Contains(job.loadID)) marks.ids.Add(job.loadID);
        }

        private static bool Marked(Pawn pawn, Job job)
            => pawn != null && job != null && pending.TryGetValue(pawn, out JobMarks marks) && marks.ids.Contains(job.loadID);

        private static void UnmarkJob(Pawn pawn, Job job)
        {
            if (pawn != null && job != null && pending.TryGetValue(pawn, out JobMarks marks)) marks.ids.Remove(job.loadID);
        }

        private static void PrepareToils(JobDriver __instance, ref IEnumerable<Toil> __result)
        {
            if (installed && __result != null && Marked(__instance.pawn, __instance.job))
                __result = ScopedToils(__instance, __result);
        }

        private static IEnumerable<Toil> ScopedToils(JobDriver driver, IEnumerable<Toil> source)
        {
            Pawn pawn = driver.pawn;
            Job job = driver.job;
            driver.AddFinishAction(_ => UnmarkJob(pawn, job));
            foreach (Toil toil in source)
            {
                if (toil?.initAction != null)
                {
                    Action action = toil.initAction;
                    toil.initAction = () => RunPickupToil(pawn, job, action);
                }
                yield return toil;
            }
        }

        private static void RunPickupToil(Pawn pawn, Job job, Action action)
        {
            if (!Marked(pawn, job)) { action(); return; }
            if (!RimKataSimpleSidearmsSecondary.CanRegister(pawn))
            {
                if (pawn.CurJob == job) pawn.jobs.EndCurrentJob(JobCondition.Incompletable);
                return;
            }
            PickupAttempt previous = currentPickup;
            var attempt = new PickupAttempt { pawn = pawn };
            currentPickup = attempt;
            try
            {
                using (RimKataSimpleSidearmsSecondary.Enter(pawn))
                {
                    try { action(); }
                    finally
                    {
                        // ReequipSidearm does not add native memory, but its
                        // successfully recovered/split object still owns this slot.
                        if (attempt.acquired?.holdingOwner == pawn.inventory.innerContainer
                            && !attempt.acquired.Destroyed)
                            RimKataSimpleSidearmsSecondary.Register(pawn, attempt.acquired);
                    }
                }
            }
            finally { currentPickup = previous; }
        }

        private static IEnumerable<CodeInstruction> SeparatePickupStack(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo add = AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.TryAdd),
                new[] { typeof(Thing), typeof(bool) });
            MethodInfo scoped = AccessTools.Method(typeof(RimKataSimpleSidearmsPickup), nameof(TryAddPickup));
            var codes = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (!codes[i].Calls(add)) continue;
                codes[i] = new CodeInstruction(codes[i]) { opcode = OpCodes.Call, operand = scoped };
                replaced++;
            }
            if (replaced != 1) throw new InvalidOperationException("Simple Sidearms inventory pickup call changed.");
            return codes;
        }

        private static bool TryAddPickup(ThingOwner owner, Thing weapon, bool canMerge)
        {
            PickupAttempt attempt = currentPickup;
            bool secondary = attempt != null && owner == attempt.pawn.inventory?.innerContainer
                && RimKataSimpleSidearmsSecondary.InContext(attempt.pawn);
            bool accepted = owner.TryAdd(weapon, secondary ? false : canMerge);
            if (secondary && accepted && weapon?.holdingOwner == owner)
                attempt.acquired = weapon as ThingWithComps;
            return accepted;
        }

        internal static void Expose(ThingComp originalMemory)
        {
            if (!installed || originalMemory?.parent is not Pawn pawn
                || RimKataSimpleSidearmsSecondary.IsSecondaryMemory(originalMemory)) return;
            pending.TryGetValue(pawn, out JobMarks marks);
            List<int> ids = marks?.ids;
            if (Scribe.mode == LoadSaveMode.Saving && ids != null) Prune(pawn, ids);
            Scribe_Collections.Look(ref ids, "rimKataSecondarySidearmJobs", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                pending.Remove(pawn);
                if (ids?.Count > 0) pending.Add(pawn, new JobMarks { ids = ids });
            }
        }

        private static void Prune(Pawn pawn, List<int> ids)
        {
            for (int i = ids.Count - 1; i >= 0; i--)
            {
                int id = ids[i];
                if (pawn.CurJob?.loadID == id) continue;
                bool queued = false;
                if (pawn.jobs?.jobQueue != null)
                    for (int j = 0; j < pawn.jobs.jobQueue.Count; j++)
                        if (pawn.jobs.jobQueue[j].job?.loadID == id) { queued = true; break; }
                if (!queued) ids.RemoveAt(i);
            }
        }
    }

}
