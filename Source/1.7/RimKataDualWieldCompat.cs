using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    // DW and RK share the actual equipment holder. Handoffs change registration,
    // never manufacture or add a second copy of an already held weapon.
    internal static class RimKataDualWieldCompat
    {
        private static readonly HashSet<Pawn> participants = new HashSet<Pawn>();
        private static List<Pawn> savedParticipants;
        private static Game owningGame;
        private static Func<object> storageFor;
        private static Func<object, ThingWithComps, object> weaponData;
        private static AccessTools.FieldRef<object, Dictionary<int, IExposable>> storedData;
        private static AccessTools.FieldRef<object, bool> offHand;
        private static AccessTools.FieldRef<object, Pawn_StanceTracker> offHandStances;
        private static Type weaponDataType, pawnDataType, cooldownType;
        private static Func<ThingDef, bool> canBeOffHand, isTwoHand;
        private static Func<Pawn, bool> missingNativeLimb;
        [ThreadStatic] private static int changingEquipment;

        internal static bool Detected { get; private set; }
        internal static bool Available { get; private set; }

        internal static void Apply(Harmony unused)
        {
            Type owner = RimKataActiveModTypes.Find("DualWield.DualWield");
            if (owner == null) return;
            Detected = true;
            RimKataCompatibilityCatalog.Expect("DualWield", owner, "Dual Wield", "DualWieldControl");
            var harmony = new Harmony("krwf.rimkata.dualwield");
            try
            {
                Assembly assembly = owner.Assembly;
                Type storage = assembly.GetType("DualWield.Storage.ExtendedDataStorage", true);
                weaponDataType = assembly.GetType("DualWield.Storage.ExtendedThingWithCompsData", true);
                pawnDataType = assembly.GetType("DualWield.Storage.ExtendedPawnData", true);
                cooldownType = assembly.GetType("DualWield.Stances.Stance_Cooldown_DW", true);
                storageFor = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Call(
                    Expression.Property(null, AccessTools.Property(owner, "Instance")),
                    AccessTools.DeclaredMethod(owner, "GetExtendedDataStorage")), typeof(object))).Compile();
                storedData = AccessTools.FieldRefAccess<Dictionary<int, IExposable>>(storage, "_store");
                offHand = AccessTools.FieldRefAccess<bool>(weaponDataType, "isOffHand");
                offHandStances = AccessTools.FieldRefAccess<Pawn_StanceTracker>(pawnDataType, "stancesOffhand");
                var instance = Expression.Parameter(typeof(object), "storage");
                var weapon = Expression.Parameter(typeof(ThingWithComps), "weapon");
                weaponData = Expression.Lambda<Func<object, ThingWithComps, object>>(Expression.Convert(
                    Expression.Call(Expression.Convert(instance, storage), AccessTools.DeclaredMethod(storage,
                        "GetExtendedDataFor", new[] { typeof(ThingWithComps) }), weapon), typeof(object)), instance, weapon).Compile();
                Type definitions = assembly.GetType("DualWield.Ext_ThingDef", true);
                canBeOffHand = (Func<ThingDef, bool>)Delegate.CreateDelegate(typeof(Func<ThingDef, bool>),
                    AccessTools.DeclaredMethod(definitions, "CanBeOffHand", new[] { typeof(ThingDef) }));
                isTwoHand = (Func<ThingDef, bool>)Delegate.CreateDelegate(typeof(Func<ThingDef, bool>),
                    AccessTools.DeclaredMethod(definitions, "IsTwoHand", new[] { typeof(ThingDef) }));
                missingNativeLimb = (Func<Pawn, bool>)Delegate.CreateDelegate(typeof(Func<Pawn, bool>),
                    AccessTools.DeclaredMethod(assembly.GetType("DualWield.Ext_Pawn", true),
                        "HasMissingArmOrHand", new[] { typeof(Pawn) }));
                Type equipment = assembly.GetType("DualWield.Ext_Pawn_EquipmentTracker", true);
                Patch(harmony, AccessTools.DeclaredMethod(equipment, "AddOffHandEquipment"), nameof(AddOffHandPrefix));
                Patch(harmony, AccessTools.DeclaredMethod(equipment, "MakeRoomForOffHand"), nameof(MakeRoomPrefix));
                Patch(harmony, AccessTools.DeclaredMethod(assembly.GetType("DualWield.FloatMenuOptionProvider_Equip", true),
                    "GetSingleOptionFor"), nameof(MenuPrefix));
                Patch(harmony, AccessTools.DeclaredMethod(storage, "ExposeData"), postfix: nameof(ExposePostfix));
                Patch(harmony, AccessTools.DeclaredMethod(typeof(RimKataWeaponSlotUtility), "TryEquipSecondary"),
                    postfix: nameof(EquippedPostfix));
                Patch(harmony, AccessTools.DeclaredMethod(typeof(RimKataWeaponSlotUtility), "RemoveInvalidSecondary"),
                    prefix: nameof(PreviousOwnerCleanupPrefix));
                Patch(harmony, AccessTools.DeclaredMethod(typeof(RimKataSimpleSidearmsSecondary), "Available"),
                    postfix: nameof(SidearmsAvailablePostfix));
                Patch(harmony, AccessTools.DeclaredMethod(typeof(RimKataSecondaryWeaponRegistry), "NormalizeSpawnedLoadouts"),
                    prefix: nameof(RefreshParticipants));
                Patch(harmony, AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Destroy), new[] { typeof(DestroyMode) }),
                    postfix: nameof(RemovedPostfix));
                Patch(harmony, AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Discard), new[] { typeof(bool) }),
                    postfix: nameof(RemovedPostfix));
                RimKataDualWieldRuntime.Install(harmony, assembly);
                Available = true;
                RimKataCompatibilityCatalog.Set("DualWield", "DualWieldControl", Available);
            }
            catch (Exception exception)
            {
                Available = false;
                RimKataCompatibilityCatalog.Set("DualWield", "DualWieldControl", Available);
                harmony.UnpatchAll(harmony.Id);
                Log.Warning("[RimKata] Dual Wield integration was not applied.\n" + exception);
            }
        }

        private static void Patch(Harmony harmony, MethodInfo target, string prefix = null, string postfix = null)
        {
            if (target == null) throw new MissingMethodException("Dual Wield integration target is missing.");
            RimKataStartupPatches.Patch(harmony, target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(RimKataDualWieldCompat), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(RimKataDualWieldCompat), postfix));
        }

        internal static bool Controls(Pawn pawn)
            => Available && RimKataMod.Settings?.dualWieldCompatEnabled == true
                && pawn != null && !pawn.Dead && RimKataEligibilityCache.IsCachedQualifiedPawn(pawn);

        private static void EnsureSession()
        {
            if (owningGame == Current.Game) return;
            owningGame = Current.Game;
            participants.Clear();
            savedParticipants = null;
        }

        private static object Storage()
            => Current.Game != null && Find.World != null ? storageFor?.Invoke() : null;

        private static bool IsNative(object storage, ThingWithComps weapon)
            => weapon != null && storedData(storage).TryGetValue(weapon.thingIDNumber, out IExposable data)
                && weaponDataType.IsInstanceOfType(data) && offHand(data);

        private static void SetNative(object storage, ThingWithComps weapon, bool value)
        {
            if (value) offHand(weaponData(storage, weapon)) = true;
            else if (storedData(storage).TryGetValue(weapon.thingIDNumber, out IExposable data)
                && weaponDataType.IsInstanceOfType(data)) offHand(data) = false;
        }

        private static void ClearNativeStance(object storage, Pawn pawn)
        {
            if (storedData(storage).TryGetValue(pawn.thingIDNumber, out IExposable data)
                && pawnDataType.IsInstanceOfType(data))
            {
                Pawn_StanceTracker tracker = offHandStances(data);
                if (tracker?.curStance is Stance_Busy busy) busy.verb?.Reset();
                tracker?.CancelBusyStanceHard();
            }
            // Preserve remaining main-hand cooldown instead of resetting it.
            if (pawn.stances?.curStance is Stance_Cooldown cooldown && cooldown.GetType() == cooldownType)
                pawn.stances.SetStance(new Stance_Cooldown(cooldown.ticksLeft, cooldown.focusTarg, cooldown.verb));
        }

        private static ThingWithComps HeldSecondary(Pawn pawn)
        {
            ThingWithComps weapon = RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn);
            return weapon != null && !weapon.Destroyed && weapon != pawn.equipment?.Primary
                && weapon.holdingOwner == pawn.equipment?.GetDirectlyHeldThings() ? weapon : null;
        }

        internal static void RefreshPawn(Pawn pawn)
        {
            if (!Available || changingEquipment != 0 || pawn == null) return;
            EnsureSession();
            if (pawn.Destroyed || pawn.Discarded) { participants.Remove(pawn); return; }
            bool controlled = Controls(pawn);
            if (!controlled && !participants.Contains(pawn)) return;
            if (pawn.equipment == null || pawn.health == null) return;
            // Despawning alone is not qualification loss. Keep saved ownership
            // until respawn, or an explicit compatibility OFF transition.
            if (!pawn.Spawned && RimKataMod.Settings?.dualWieldCompatEnabled == true) return;
            object storage = Storage();
            if (storage == null || RimKataSecondaryWeaponRegistry.CurrentRegistry == null) return;
            changingEquipment++;
            try
            {
                if (!controlled)
                {
                    if (participants.Contains(pawn) && ReturnToNative(pawn, storage)) participants.Remove(pawn);
                    return;
                }
                if (participants.Add(pawn)) ClearNativeStance(storage, pawn);
                bool changed = false;
                ThingWithComps secondary = HeldSecondary(pawn);
                foreach (ThingWithComps weapon in new List<ThingWithComps>(pawn.equipment.AllEquipmentListForReading))
                {
                    if (!IsNative(storage, weapon)) continue;
                    if (weapon == pawn.equipment.Primary || weapon == secondary)
                    { SetNative(storage, weapon, false); changed = true; continue; }
                    if (secondary == null && RimKataWeaponSlotUtility.CanEquipAsSecondary(pawn, weapon)
                        && EquipmentUtility.CanEquip(weapon, pawn))
                    {
                        SetNative(storage, weapon, false);
                        RimKataSecondaryWeaponRegistry.CurrentRegistry.Set(pawn, weapon, true);
                        secondary = weapon;
                        changed = true;
                    }
                    else
                    {
                        changed |= StoreUnsupported(pawn, storage, weapon);
                    }
                }
                if (changed) RimKataWeaponSlotUtility.NotifyLoadoutChanged(pawn);
            }
            catch (Exception exception)
            {
                Log.ErrorOnce("[RimKata] Dual Wield equipment handoff failed for " + pawn.thingIDNumber
                    + ": " + exception, pawn.thingIDNumber ^ 0x524B4457);
            }
            finally { changingEquipment--; }
        }

        private static bool StoreUnsupported(Pawn pawn, object storage, ThingWithComps weapon)
        {
            bool wasNative = IsNative(storage, weapon);
            SetNative(storage, weapon, false);
            try
            {
                if (pawn.inventory?.innerContainer.TryAddOrTransfer(weapon, false) == true) return true;
                if (weapon.holdingOwner != pawn.equipment.GetDirectlyHeldThings()) return true;
                if (pawn.Spawned && pawn.equipment.TryDropEquipment(weapon, out _, pawn.Position, false)) return true;
                Log.ErrorOnce("[RimKata] Could not store or drop unsupported Dual Wield equipment "
                    + weapon.ThingID + ". The weapon remains with its owner.", weapon.thingIDNumber ^ 0x524B4457);
                return false;
            }
            finally
            {
                RimKataEquipmentRecovery.Restore(pawn, weapon, pawn.equipment.GetDirectlyHeldThings());
                if (weapon.holdingOwner == pawn.equipment.GetDirectlyHeldThings()) SetNative(storage, weapon, wasNative);
            }
        }

        private static bool ReturnToNative(Pawn pawn, object storage)
        {
            ThingWithComps weapon = HeldSecondary(pawn);
            ClearNativeStance(storage, pawn);
            if (weapon == null) return true;
            bool supported = pawn.equipment.Primary != null && canBeOffHand(weapon.def)
                && !isTwoHand(weapon.def) && !isTwoHand(pawn.equipment.Primary.def)
                && !missingNativeLimb(pawn);
            if (!supported && !StoreUnsupported(pawn, storage, weapon)) return false;
            if (supported) SetNative(storage, weapon, true);
            RimKataSecondaryWeaponRegistry.CurrentRegistry?.Clear(pawn, weapon, true);
            RimKataWeaponSlotUtility.NotifyLoadoutChanged(pawn);
            return true;
        }

        internal static void RefreshParticipants()
        {
            if (!Available || Current.Game == null) return;
            EnsureSession();
            var pawns = new HashSet<Pawn>(participants);
            foreach (Map map in Find.Maps)
            {
                IReadOnlyList<Pawn> qualified = RimKataEligibilityCache.GetQualifiedPawns(map);
                for (int i = 0; i < qualified.Count; i++) pawns.Add(qualified[i]);
            }
            foreach (Pawn pawn in pawns) RefreshPawn(pawn);
        }

        private static bool MenuPrefix(FloatMenuContext __1, ref FloatMenuOption __result)
        {
            if (!Controls(__1.FirstSelectedPawn)) return true;
            __result = null;
            return false;
        }

        private static bool MakeRoomPrefix(Pawn_EquipmentTracker __0) => !Controls(__0?.pawn);

        private static bool AddOffHandPrefix(Pawn_EquipmentTracker __0, ThingWithComps __1)
        {
            if (!Controls(__0?.pawn)) return true;
            // This also covers an old queued DW job and NPC equipment generation.
            if (!RimKataWeaponSlotUtility.TryEquipSecondary(__0.pawn, __1))
                RimKataEquipmentRecovery.Restore(__0.pawn, __1);
            return false;
        }

        private static void EquippedPostfix(Pawn __0, ThingWithComps __1, bool __result)
        {
            if (!__result || !Controls(__0) || __1 == null) return;
            object storage = Storage();
            if (storage == null) return;
            EnsureSession();
            if (participants.Add(__0)) ClearNativeStance(storage, __0);
            SetNative(storage, __1, false);
        }

        private static bool PreviousOwnerCleanupPrefix(Pawn __0, ThingWithComps __1)
        {
            if (__1 == null || __0?.equipment == null || Controls(__0)
                || RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(__0) == __1) return true;
            object storage = Storage();
            // Qualification invalidation can have captured this weapon before
            // the handoff. Only its current owner may remove it afterwards.
            return storage == null || __1.holdingOwner != __0.equipment.GetDirectlyHeldThings()
                || !IsNative(storage, __1);
        }

        private static void SidearmsAvailablePostfix(Pawn __0, ref bool __result)
        {
            if (!__result || Controls(__0)) return;
            object storage = Storage();
            if (storage == null) return;
            foreach (ThingWithComps weapon in __0.equipment.AllEquipmentListForReading)
                if (weapon != __0.equipment.Primary && IsNative(storage, weapon))
                { __result = false; return; }
        }

        private static void ExposePostfix()
        {
            EnsureSession();
            if (Scribe.mode == LoadSaveMode.Saving) savedParticipants = new List<Pawn>(participants);
            Scribe_Collections.Look(ref savedParticipants, "rimKataManagedPawns", LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (savedParticipants != null)
                    foreach (Pawn pawn in savedParticipants)
                        if (pawn != null && !pawn.Destroyed) participants.Add(pawn);
                savedParticipants = null;
            }
        }

        private static void RemovedPostfix(Pawn __instance)
        {
            if (__instance.Destroyed || __instance.Discarded) participants.Remove(__instance);
        }
    }
}
