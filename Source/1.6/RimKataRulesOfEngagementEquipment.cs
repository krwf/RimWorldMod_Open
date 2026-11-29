using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    // RoE continues to choose, remember and store its loadouts. For participating
    // pawns the equipped offhand has one owner and one combat driver: RimKata.
    internal static class RimKataRulesOfEngagementEquipment
    {
        private const string HarmonyId = "krwf.rimkata.rulesofengagement.equipment";
        private static ConditionalWeakTable<Pawn, Ownership> Ownerships =
            new ConditionalWeakTable<Pawn, Ownership>();
        private static readonly HashSet<Pawn> Participants = new HashSet<Pawn>();
        private static Func<Pawn, ThingComp> arsenalFor;
        private static Func<ThingComp, ThingWithComps> nativeOffHand;
        private static Func<ThingComp, ThingWithComps> nativeTake;
        private static Func<ThingComp, ThingWithComps, bool> nativeSet;
        private static Action<ThingComp> clearNativeStance;
        private static Action<Pawn, Thing> remember;
        private static Func<bool> sourceEnabled;
        private static FieldInfo policyField;
        private static FieldInfo policyOffDef;
        private static FieldInfo policyOffStuff;
        [ThreadStatic] private static int nativeScope;
        [ThreadStatic] private static int changingEquipment;
        private static bool initialized;
        private static Game owningGame;

        internal static bool Detected { get; private set; }
        internal static bool Available { get; private set; }
        internal static string Failure { get; private set; }

        private sealed class Ownership
        {
            internal bool linked;
            internal bool warned;
            public Ownership() { }
        }

        internal static void Apply(Harmony harmony)
        {
            if (initialized) return;
            initialized = true;
            foreach (ModContentPack mod in LoadedModManager.RunningModsListForReading)
                if (string.Equals(mod.PackageIdPlayerFacing, "asunib.rulesofengagement", StringComparison.OrdinalIgnoreCase))
                {
                    Detected = true;
                    RimKataCompatibilityCatalog.Expect("RulesOfEngagement", mod, "RulesOfEngagementDualWield");
                    break;
                }
            if (!Detected) return;

            var patches = new Harmony(HarmonyId);
            try
            {
                Type comp = RequiredType("AsuRim.Armoury.CompArsenal");
                Prepare(comp);
                Patch(patches, Required(AccessTools.PropertyGetter(comp, "offHand"), typeof(ThingWithComps)),
                    postfix: nameof(OffHandPostfix));
                Patch(patches, Required(AccessTools.DeclaredMethod(comp, "SetOffHand", new[] { typeof(ThingWithComps) }), typeof(bool)),
                    prefix: nameof(SetOffHandPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(comp, "TakeOffHand", Type.EmptyTypes), typeof(ThingWithComps)),
                    prefix: nameof(TakeOffHandPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(comp, "PostExposeData", Type.EmptyTypes), typeof(void)),
                    postfix: nameof(ExposeDataPostfix));
                Patch(patches, Required(AccessTools.DeclaredMethod(comp, "PostDraw", Type.EmptyTypes), typeof(void)),
                    prefix: nameof(NativeCompDrawPrefix));

                Type dual = RequiredType("AsuRim.Armoury.DualWield");
                Patch(patches, Required(AccessTools.DeclaredMethod(dual, "Tick", new[] { typeof(Pawn), comp }), typeof(void)),
                    prefix: nameof(NativeTickPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(dual, "TryStartOffHandMelee", new[] { typeof(Pawn), typeof(Thing) }), typeof(bool)),
                    prefix: nameof(NativePawnPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(dual, "OffHandIsEffective", new[] { typeof(Pawn) }), typeof(bool)),
                    prefix: nameof(NativePawnPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(dual, "EffectiveVerbFor",
                    new[] { typeof(Pawn), typeof(Thing), typeof(Verb) }), typeof(Verb)),
                    prefix: nameof(NativeEffectiveVerbPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(RequiredType("AsuRim.Armoury.Patch_TryStartCastOn_OffHand"), "Postfix"), typeof(void)),
                    prefix: nameof(NativeRangedPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(RequiredType("AsuRim.Armoury.Patch_DrawEquipmentAndApparelExtras_OffHand"), "Postfix"), typeof(void)),
                    prefix: nameof(NativePawnPrefix));
                Patch(patches, Required(AccessTools.DeclaredMethod(RequiredType("AsuRim.Armoury.DualWieldAttackGizmo"), "Process",
                    new[] { typeof(IEnumerable<Gizmo>), typeof(Pawn) }), typeof(IEnumerable<Gizmo>)),
                    prefix: nameof(NativeGizmosPrefix));

                // The 1.6 legacy implementation also reaches the new CompArsenal.
                // Hide the managed weapon from its combat/render-only facade.
                Type legacy = RimKataActiveModTypes.Find("ArmouryTactics.DualWieldExtensions");
                if (legacy != null)
                {
                    Patch(patches, Required(AccessTools.DeclaredMethod(legacy, "GetOffHander",
                        new[] { typeof(Pawn), typeof(ThingWithComps).MakeByRefType() }), typeof(bool)),
                        prefix: nameof(LegacyOffHandPrefix));
                    Patch(patches, Required(AccessTools.DeclaredMethod(legacy, "HasOffHand",
                        new[] { typeof(Pawn) }), typeof(bool)), prefix: nameof(NativePawnPrefix));
                }

                Type rules = RequiredType("AsuRim.Armoury.ArsenalRules");
                Patch(patches, Required(AccessTools.DeclaredMethod(rules, "CanDualWield",
                    new[] { typeof(Pawn), typeof(ThingWithComps), typeof(ThingWithComps) }), typeof(bool)),
                    prefix: nameof(CanPairPrefix));
                MethodInfo holdPair = AccessTools.DeclaredMethod(rules, "CanHoldPair",
                    new[] { typeof(Pawn), typeof(ThingWithComps), typeof(ThingWithComps) });
                if (holdPair != null) Patch(patches, Required(holdPair, typeof(bool)), prefix: nameof(CanPairPrefix));

                PatchMenu(patches, RequiredType("AsuRim.Armoury.FloatMenuOptionProvider_DualWield"));
                Type legacyMenu = RimKataActiveModTypes.Find("ArmouryTactics.DualWield.FloatMenuOptionProvider_EquipOffHand");
                if (legacyMenu != null) PatchMenu(patches, legacyMenu);
                Patch(patches, Required(AccessTools.DeclaredMethod(typeof(FloatMenuOptionProvider_RimKataEquipSecondary),
                    "GetSingleOptionFor", new[] { typeof(Thing), typeof(FloatMenuContext) }), typeof(FloatMenuOption)),
                    postfix: nameof(RimKataMenuPostfix));
                Patch(patches, Required(AccessTools.DeclaredMethod(typeof(RimKataWeaponSlotUtility), "TryEquipSecondary",
                    new[] { typeof(Pawn), typeof(ThingWithComps), typeof(bool) }), typeof(bool)),
                    postfix: nameof(RimKataEquippedPostfix));
                Patch(patches, Required(AccessTools.DeclaredMethod(typeof(RimKataSecondaryWeaponRegistry),
                    "NormalizeSpawnedLoadouts", Type.EmptyTypes), typeof(void)), prefix: nameof(SourceSettingsPostfix));
                Patch(patches, Required(AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker),
                    nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved)), typeof(void)),
                    postfix: nameof(EquipmentRemovedPostfix));
                Patch(patches, Required(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Destroy),
                    new[] { typeof(DestroyMode) }), typeof(void)), postfix: nameof(PawnRemovedPostfix));
                Patch(patches, Required(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Discard),
                    new[] { typeof(bool) }), typeof(void)), postfix: nameof(PawnRemovedPostfix));
                // RoE has its own settings window; an offhand already handed to
                // RK must also return when that window disables dual wielding.
                foreach (string owner in new[] { "AsuRimArmoury.AsuRimArmouryMod", "ArmouryTactics.Mod_ArmouryTactics" })
                    Patch(patches, Required(AccessTools.DeclaredMethod(RequiredType(owner), "WriteSettings", Type.EmptyTypes), typeof(void)),
                        postfix: nameof(SourceSettingsPostfix));
                RefreshNativeCallers(patches, comp.Assembly);
                Available = true;
                RimKataCompatibilityCatalog.Set("RulesOfEngagement", "RulesOfEngagementDualWield", Available);
            }
            catch (Exception exception)
            {
                Available = false;
                RimKataCompatibilityCatalog.Set("RulesOfEngagement", "RulesOfEngagementDualWield", Available);
                Failure = exception.GetBaseException().Message;
                patches.UnpatchAll(HarmonyId);
                Log.Warning("[RimKata] Rules of Engagement offhand integration was not applied.\n" + exception);
            }
        }

        private static void Prepare(Type comp)
        {
            if (!typeof(ThingComp).IsAssignableFrom(comp))
                throw new InvalidOperationException("Unsupported RoE arsenal component.");
            var pawn = Expression.Parameter(typeof(Pawn), "pawn");
            var instance = Expression.Parameter(typeof(ThingComp), "comp");
            var weapon = Expression.Parameter(typeof(ThingWithComps), "weapon");
            Expression typed = Expression.Convert(instance, comp);
            MethodInfo forMethod = Required(AccessTools.DeclaredMethod(comp, "For", new[] { typeof(Pawn) }), comp);
            arsenalFor = Expression.Lambda<Func<Pawn, ThingComp>>(
                Expression.Convert(Expression.Call(forMethod, pawn), typeof(ThingComp)), pawn).Compile();
            nativeOffHand = Expression.Lambda<Func<ThingComp, ThingWithComps>>(
                Expression.Call(typed, Required(AccessTools.PropertyGetter(comp, "offHand"), typeof(ThingWithComps))), instance).Compile();
            nativeTake = Expression.Lambda<Func<ThingComp, ThingWithComps>>(
                Expression.Call(typed, Required(AccessTools.DeclaredMethod(comp, "TakeOffHand", Type.EmptyTypes), typeof(ThingWithComps))), instance).Compile();
            nativeSet = Expression.Lambda<Func<ThingComp, ThingWithComps, bool>>(
                Expression.Call(typed, Required(AccessTools.DeclaredMethod(comp, "SetOffHand", new[] { typeof(ThingWithComps) }), typeof(bool)), weapon), instance, weapon).Compile();
            FieldInfo stances = AccessTools.Field(comp, "offHandStances");
            if (stances?.FieldType != typeof(Pawn_StanceTracker))
                throw new MissingFieldException(comp.FullName, "offHandStances");
            clearNativeStance = Expression.Lambda<Action<ThingComp>>(
                Expression.Block(Expression.Assign(Expression.Field(typed, stances),
                    Expression.Constant(null, typeof(Pawn_StanceTracker))), Expression.Empty()), instance).Compile();

            Type actions = RequiredType("AsuRim.Armoury.ArsenalActions");
            remember = (Action<Pawn, Thing>)Delegate.CreateDelegate(typeof(Action<Pawn, Thing>),
                Required(AccessTools.DeclaredMethod(actions, "Remember", new[] { typeof(Pawn), typeof(Thing) }), typeof(void)));
            policyField = AccessTools.Field(comp, "policy");
            policyOffDef = AccessTools.Field(policyField?.FieldType, "offDef");
            policyOffStuff = AccessTools.Field(policyField?.FieldType, "offStuff");
            if (policyOffDef?.FieldType != typeof(ThingDef) || policyOffStuff?.FieldType != typeof(ThingDef))
                throw new MissingFieldException("RoE offhand policy fields are not supported.");
            FieldInfo enabled = AccessTools.Field(RequiredType("AsuRim.Armoury.ArmourySettings"), "dualWieldEnabled");
            if (enabled?.FieldType != typeof(bool) || !enabled.IsStatic)
                throw new MissingFieldException("RoE dual wield setting is not supported.");
            Expression enabledExpression = Expression.Field(null, enabled);
            Type oldSettings = RimKataActiveModTypes.Find("ArmouryTactics.ModSettings_ArmouryTactics");
            FieldInfo oldEnabled = AccessTools.Field(oldSettings, "dualWieldEnabled");
            FieldInfo nativeEnabled = AccessTools.Field(enabled.DeclaringType, "nativeDualWieldEnabled");
            if (oldEnabled?.FieldType == typeof(bool) && oldEnabled.IsStatic
                && nativeEnabled?.FieldType == typeof(bool) && nativeEnabled.IsStatic)
                enabledExpression = Expression.OrElse(enabledExpression,
                    Expression.AndAlso(Expression.Not(Expression.Field(null, nativeEnabled)), Expression.Field(null, oldEnabled)));
            sourceEnabled = Expression.Lambda<Func<bool>>(enabledExpression).Compile();
        }

        private static Type RequiredType(string name)
            => RimKataActiveModTypes.Find(name) ?? throw new TypeLoadException(name);

        private static MethodInfo Required(MethodInfo method, Type returns)
        {
            if (method == null || method.ReturnType != returns || method.ContainsGenericParameters)
                throw new MissingMethodException("Unsupported RoE integration method: " + (method?.ToString() ?? "missing"));
            return method;
        }

        private static void Patch(Harmony harmony, MethodInfo target, string prefix = null, string postfix = null)
        {
            RimKataStartupPatches.Patch(harmony, target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(RimKataRulesOfEngagementEquipment), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(RimKataRulesOfEngagementEquipment), postfix));
        }

        private static void PatchMenu(Harmony harmony, Type provider)
        {
            Patch(harmony, Required(AccessTools.DeclaredMethod(provider, "GetSingleOptionFor",
                new[] { typeof(Thing), typeof(FloatMenuContext) }), typeof(FloatMenuOption)), prefix: nameof(RoEMenuPrefix));
        }

        private static void RefreshNativeCallers(Harmony harmony, Assembly owner)
        {
            // A game wrapper emitted before this adapter can have inlined a small
            // RoE callback. Re-emit just the offhand callers after their adapters
            // exist; every other owner's original patches remain installed.
            foreach (MethodBase original in new List<MethodBase>(Harmony.GetAllPatchedMethods()))
            {
                Patches info = Harmony.GetPatchInfo(original);
                if (info == null) continue;
                bool affected = false;
                foreach (HarmonyLib.Patch callback in info.Prefixes)
                    affected |= OffhandCallback(callback.PatchMethod, owner);
                foreach (HarmonyLib.Patch callback in info.Postfixes)
                    affected |= OffhandCallback(callback.PatchMethod, owner);
                foreach (HarmonyLib.Patch callback in info.Transpilers)
                    affected |= OffhandCallback(callback.PatchMethod, owner);
                if (affected)
                    RimKataStartupPatches.Patch(harmony, original,
                        transpiler: new HarmonyMethod(typeof(RimKataRulesOfEngagementEquipment), nameof(RefreshWrapper)));
            }
        }

        private static bool OffhandCallback(MethodInfo method, Assembly owner)
        {
            Type type = method?.DeclaringType;
            if (type?.Assembly != owner) return false;
            string name = type.FullName;
            return name.StartsWith("ArmouryTactics.DualWield.", StringComparison.Ordinal)
                || name == "AsuRim.Armoury.Patch_TryStartCastOn_OffHand"
                || name == "AsuRim.Armoury.Patch_DrawEquipmentAndApparelExtras_OffHand"
                || name == "AsuRim.Armoury.Patch_Pawn_CurrentEffectiveVerb_DualWield"
                || name == "AsuRim.Armoury.Patch_Pawn_TryGetAttackVerb_DualWield"
                || name == "AsuRim.Armoury.Patch_Pawn_MeleeVerbs_TryMeleeAttack_DualWield"
                || name == "AsuRim.Armoury.Patch_Pawn_MeleeVerbs_List_DualWield"
                || name == "AsuRim.Armoury.Patch_Pawn_GetGizmos_Stance";
        }

        private static IEnumerable<CodeInstruction> RefreshWrapper(IEnumerable<CodeInstruction> instructions) => instructions;

        private static bool WantsOwnership(Pawn pawn)
        {
            return Available && nativeScope == 0
                && RimKataMod.Settings?.roeDualWieldCompatEnabled == true
                && pawn != null && !pawn.Dead && pawn.equipment != null && pawn.inventory != null
                && sourceEnabled() && RimKataFeatureAccess.Enabled(pawn, RimKataCombatFeature.SecondaryWeapon)
                && arsenalFor(pawn) != null;
        }

        // This is a published ownership lookup, not a repair or equipment change.
        private static bool Owns(Pawn pawn)
            => Available && nativeScope == 0 && pawn != null
                && Ownerships.TryGetValue(pawn, out Ownership value) && value.linked;

        private static ThingWithComps HeldSecondary(Pawn pawn)
        {
            ThingWithComps weapon = RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn);
            return weapon != null && !weapon.Destroyed && pawn?.equipment != null
                && pawn.equipment.Primary != weapon
                && weapon.holdingOwner == pawn.equipment.GetDirectlyHeldThings() ? weapon : null;
        }

        private static ThingWithComps ReadNative(ThingComp comp)
        {
            nativeScope++;
            try { return nativeOffHand(comp); }
            finally { nativeScope--; }
        }

        private static ThingWithComps TakeNative(ThingComp comp)
        {
            nativeScope++;
            try
            {
                ThingWithComps weapon = nativeTake(comp);
                clearNativeStance(comp);
                if (weapon != null)
                {
                    CompEquippable equippable = weapon.GetComp<CompEquippable>();
                    if (equippable != null)
                        foreach (Verb verb in equippable.AllVerbs) verb.Reset();
                }
                return weapon;
            }
            finally { nativeScope--; }
        }

        private static bool SetNative(ThingComp comp, ThingWithComps weapon)
        {
            nativeScope++;
            try { return nativeSet(comp, weapon); }
            finally { nativeScope--; }
        }

        private static void EnsureSession()
        {
            if (owningGame != Current.Game)
            {
                owningGame = Current.Game;
                Participants.Clear();
                Ownerships = new ConditionalWeakTable<Pawn, Ownership>();
            }
        }

        private static void Publish(Pawn pawn, bool linked)
        {
            EnsureSession();
            Ownership value = Ownerships.GetOrCreateValue(pawn);
            value.linked = linked;
            if (linked) Participants.Add(pawn);
            else Participants.Remove(pawn);
        }

        // Called by the existing preparation/qualification lifecycle, before an
        // invalid RK slot is normalized away. Never called from a combat getter.
        internal static void RefreshPawn(Pawn pawn)
        {
            if (!Available || pawn == null || changingEquipment != 0 || nativeScope != 0) return;
            EnsureSession();
            if (Current.Game == null) return;
            if (pawn.Destroyed || pawn.Discarded) { ForgetPawn(pawn); return; }
            ThingComp comp = arsenalFor(pawn);
            if (comp == null) { ForgetPawn(pawn); return; }
            changingEquipment++;
            try
            {
                if (!WantsOwnership(pawn))
                {
                    if (Owns(pawn)) ReturnOwnership(pawn, comp);
                    return;
                }
                ThingWithComps secondary = HeldSecondary(pawn);
                ThingWithComps native = ReadNative(comp);
                if (native != null)
                {
                    if (secondary != null)
                    {
                        // Enabling compatibility must not discard an already
                        // equipped RK secondary or the additional RoE weapon.
                        ThingWithComps extra = TakeNative(comp);
                        if (!Store(pawn, extra)) SetNative(comp, extra);
                    }
                    else if (CanEquip(pawn, native))
                    {
                        ThingWithComps taken = TakeNative(comp);
                        if (!EquipManaged(pawn, comp, taken)) SetNative(comp, taken);
                    }
                }
                secondary = HeldSecondary(pawn);
                if (secondary == null) ForgetPawn(pawn);
                else if (ReadNative(comp) == null) Publish(pawn, true);
            }
            catch (Exception exception)
            {
                Log.Warning("[RimKata] RoE offhand ownership could not be refreshed for " + pawn + ".\n" + exception);
            }
            finally { changingEquipment--; }
        }

        internal static void RefreshParticipants()
        {
            EnsureSession();
            if (!Available) return;
            var copy = new HashSet<Pawn>(Participants);
            // Settings can re-enable ownership after OFF returned every weapon
            // and removed its participant. Include published feature-only users.
            if (Current.Game != null && RimKataMod.Settings?.roeDualWieldCompatEnabled == true)
                foreach (Map map in Find.Maps)
                {
                    IReadOnlyList<Pawn> pawns = RimKataEligibilityCache.GetQualifiedPawns(map);
                    for (int i = 0; i < pawns.Count; i++)
                        if (RimKataFeatureAccess.Enabled(pawns[i], RimKataCombatFeature.SecondaryWeapon))
                            copy.Add(pawns[i]);
                }
            foreach (Pawn pawn in copy) RefreshPawn(pawn);
        }

        private static void SourceSettingsPostfix() => RefreshParticipants();

        private static void EquipmentRemovedPostfix(Pawn ___pawn)
        {
            if (Available && changingEquipment == 0 && nativeScope == 0 && ___pawn != null
                && Participants.Contains(___pawn) && HeldSecondary(___pawn) == null)
                ForgetPawn(___pawn);
        }

        private static void PawnRemovedPostfix(Pawn __instance)
        {
            if (Available && Participants.Contains(__instance) && (__instance.Destroyed || __instance.Discarded))
                ForgetPawn(__instance);
        }

        internal static void ForgetPawn(Pawn pawn)
        {
            if (pawn == null) return;
            // Despawning does not relinquish equipment ownership (caravans and
            // transported pawns keep their real equipment and saved marker).
            Participants.Remove(pawn);
            Ownerships.Remove(pawn);
        }

        private static void ReturnOwnership(Pawn pawn, ThingComp comp)
        {
            ThingWithComps weapon = HeldSecondary(pawn);
            if (weapon == null)
            {
                Publish(pawn, false);
                return;
            }
            if (ReadNative(comp) != null)
            {
                if (Store(pawn, weapon)) Publish(pawn, false);
                return;
            }
            ThingOwner equipment = pawn.equipment.GetDirectlyHeldThings();
            if (!equipment.Remove(weapon)) return;
            RimKataSecondaryWeaponRegistry.CurrentRegistry?.Clear(pawn, weapon, false);
            Publish(pawn, false);
            if (!SetNative(comp, weapon))
            {
                if (!Store(pawn, weapon) && equipment.TryAdd(weapon, false))
                {
                    RimKataSecondaryWeaponRegistry.CurrentRegistry?.Set(pawn, weapon, false);
                    Publish(pawn, true);
                }
            }
            RimKataWeaponSlotUtility.NotifyLoadoutChanged(pawn);
        }

        private static bool Store(Pawn pawn, ThingWithComps weapon)
        {
            return weapon == null || weapon.Destroyed
                || (pawn.inventory != null && pawn.inventory.innerContainer.TryAddOrTransfer(weapon, false));
        }

        private static bool EquipManaged(Pawn pawn, ThingComp comp, ThingWithComps weapon)
        {
            if (weapon == null) return true;
            if (weapon == HeldSecondary(pawn)) return true;
            if (weapon.Destroyed || weapon.Spawned || !CanEquip(pawn, weapon)) return false;
            ThingOwner originalOwner = weapon.holdingOwner;
            if (originalOwner != null && originalOwner != pawn.inventory.innerContainer
                && originalOwner != pawn.equipment.GetDirectlyHeldThings()) return false;
            ThingWithComps previous = HeldSecondary(pawn);
            if (previous != null && !Store(pawn, previous)) return false;
            bool equipped = false;
            try
            {
                if (originalOwner != null && !originalOwner.Remove(weapon)) return false;
                equipped = RimKataWeaponSlotUtility.TryEquipSecondary(pawn, weapon);
                if (equipped)
                {
                    clearNativeStance(comp);
                    Publish(pawn, true);
                    RememberChoice(pawn, comp, weapon, false);
                }
                return equipped;
            }
            finally
            {
                if (!equipped)
                {
                    if (originalOwner != null && weapon.holdingOwner == null && !weapon.Destroyed)
                        originalOwner.TryAdd(weapon, false);
                    if (previous != null && previous.holdingOwner == pawn.inventory.innerContainer
                        && HeldSecondary(pawn) == null && RimKataWeaponSlotUtility.CanEquipAsSecondary(pawn, previous)
                        && pawn.inventory.innerContainer.Remove(previous))
                    {
                        if (!RimKataWeaponSlotUtility.TryEquipSecondary(pawn, previous)) Store(pawn, previous);
                    }
                }
            }
        }

        private static bool CanEquip(Pawn pawn, ThingWithComps weapon)
        {
            return RimKataWeaponSlotUtility.CanEquipAsSecondary(pawn, weapon)
                && EquipmentUtility.CanEquip(weapon, pawn)
                && (!weapon.def.IsWeapon || !pawn.WorkTagIsDisabled(WorkTags.Violent))
                && (!weapon.def.IsRangedWeapon || !pawn.WorkTagIsDisabled(WorkTags.Shooting));
        }

        private static void RememberChoice(Pawn pawn, ThingComp comp, ThingWithComps weapon, bool updatePolicy)
        {
            try
            {
                object policy = updatePolicy ? policyField.GetValue(comp) : null;
                if (policy != null)
                {
                    policyOffDef.SetValue(policy, weapon.def);
                    policyOffStuff.SetValue(policy, weapon.Stuff);
                }
                remember(pawn, weapon);
            }
            catch (Exception exception)
            {
                Ownership state = Ownerships.GetOrCreateValue(pawn);
                if (!state.warned)
                {
                    state.warned = true;
                    Log.Warning("[RimKata] The equipped secondary was retained, but RoE could not remember its loadout.\n" + exception);
                }
            }
        }

        private static void OffHandPostfix(ThingComp __instance, ref ThingWithComps __result)
        {
            Pawn pawn = __instance.parent as Pawn;
            if (Owns(pawn)) __result = HeldSecondary(pawn);
        }

        private static bool SetOffHandPrefix(ThingComp __instance, ThingWithComps __0, ref bool __result)
        {
            Pawn pawn = __instance.parent as Pawn;
            if (Owns(pawn) && !WantsOwnership(pawn)) RefreshPawn(pawn);
            if (!WantsOwnership(pawn)) return true;
            changingEquipment++;
            try { __result = EquipManaged(pawn, __instance, __0); }
            finally { changingEquipment--; }
            return false;
        }

        private static bool TakeOffHandPrefix(ThingComp __instance, ref ThingWithComps __result)
        {
            Pawn pawn = __instance.parent as Pawn;
            if (Owns(pawn) && !WantsOwnership(pawn)) RefreshPawn(pawn);
            if (!Owns(pawn)) return true;
            ThingWithComps weapon = HeldSecondary(pawn);
            __result = null;
            if (weapon == null) { Publish(pawn, false); return false; }
            changingEquipment++;
            try
            {
                if (pawn.equipment.GetDirectlyHeldThings().Remove(weapon))
                {
                    RimKataSecondaryWeaponRegistry.CurrentRegistry?.Clear(pawn, weapon, false);
                    Publish(pawn, false);
                    RimKataWeaponSlotUtility.NotifyLoadoutChanged(pawn);
                    __result = weapon;
                }
            }
            finally { changingEquipment--; }
            return false;
        }

        private static void ExposeDataPostfix(ThingComp __instance)
        {
            Pawn pawn = __instance.parent as Pawn;
            if (pawn == null || !Available) return;
            Ownerships.TryGetValue(pawn, out Ownership value);
            bool linked = value?.linked == true;
            Scribe_Values.Look(ref linked, "rimKataManagedOffHand", false);
            if (Scribe.mode == LoadSaveMode.LoadingVars) Publish(pawn, linked);
        }

        private static bool NativeCompDrawPrefix(ThingComp __instance)
            => !Owns(__instance.parent as Pawn);

        private static bool NativePawnPrefix(Pawn __0) => !Owns(__0);

        private static bool NativeTickPrefix(Pawn __0)
        {
            // RoE's own setting can also change without an RK settings event.
            // Reconcile only an already published participant at its native
            // equipment update, never in its rendering or attack getters.
            if (Owns(__0) && !WantsOwnership(__0)) RefreshPawn(__0);
            return !Owns(__0);
        }

        private static bool NativeRangedPrefix(Verb __1) => !Owns(__1?.caster as Pawn);

        private static bool NativeEffectiveVerbPrefix(Pawn __0, Verb __2, ref Verb __result)
        {
            if (!Owns(__0)) return true;
            __result = __2;
            return false;
        }

        private static bool NativeGizmosPrefix(IEnumerable<Gizmo> __0, Pawn __1, ref IEnumerable<Gizmo> __result)
        {
            if (!Owns(__1)) return true;
            __result = __0;
            return false;
        }

        private static bool LegacyOffHandPrefix(Pawn __0, ref ThingWithComps __1, ref bool __result)
        {
            if (!Owns(__0)) return true;
            __1 = null;
            __result = false;
            return false;
        }

        private static bool CanPairPrefix(Pawn __0, ThingWithComps __1, ThingWithComps __2, ref bool __result)
        {
            if (!WantsOwnership(__0)) return true;
            if (__1 != __0.equipment.Primary || __2 == null)
                __result = false;
            else if (__2 == HeldSecondary(__0))
                __result = RimKataEquipmentUtility.IsWeaponEnabled(__1?.def)
                    && RimKataEquipmentUtility.IsWeaponEnabled(__2.def)
                    && RimKataSecondaryHandRequirement.HasEnoughManipulationLimbs(__0)
                    && RimKataGripUtility.CanGripPair(__0, __1.def, __2.def);
            else
                __result = CanEquip(__0, __2);
            return false;
        }

        private static bool MergeMenu(Pawn pawn, Thing thing)
        {
            return thing is ThingWithComps weapon && weapon.def?.equipmentType == EquipmentType.Primary
                && weapon.GetComp<CompEquippable>() != null && weapon != pawn?.equipment?.Primary
                && WantsOwnership(pawn);
        }

        private static bool RoEMenuPrefix(Thing __0, FloatMenuContext __1, ref FloatMenuOption __result)
        {
            if (!MergeMenu(__1.FirstSelectedPawn, __0)) return true;
            __result = null;
            return false;
        }

        private static void RimKataMenuPostfix(Thing __0, FloatMenuContext __1, FloatMenuOption __result)
        {
            if (__result == null || !MergeMenu(__1.FirstSelectedPawn, __0)) return;
            const string ownTag = " [RimKata]";
            if (__result.Label.Contains(ownTag)) __result.Label = __result.Label.Replace(ownTag, " [RK & RoE]");
            else __result.Label += " [RK & RoE]";
            // Keep the already validated disabled reason, persona confirmation,
            // reservation decoration and the single RK equip job action intact.
        }

        private static void RimKataEquippedPostfix(Pawn __0, ThingWithComps __1, bool __result)
        {
            if (!__result || changingEquipment != 0 || !WantsOwnership(__0)) return;
            ThingComp comp = arsenalFor(__0);
            changingEquipment++;
            try
            {
                ThingWithComps other = ReadNative(comp);
                if (other != null)
                {
                    ThingWithComps taken = TakeNative(comp);
                    if (!Store(__0, taken))
                    {
                        SetNative(comp, taken);
                        return;
                    }
                }
                Publish(__0, true);
                clearNativeStance(comp);
                bool manualGroundEquip = __0.CurJob?.def == RimKataDefOf.RimKata_EquipSecondary
                    && __0.CurJob.playerForced;
                RememberChoice(__0, comp, __1, manualGroundEquip);
            }
            finally { changingEquipment--; }
        }
    }
}
