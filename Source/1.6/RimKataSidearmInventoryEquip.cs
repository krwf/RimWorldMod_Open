using RimWorld;
using Verse;
using Verse.Sound;

namespace KRWF.RimKata
{
    internal static class RimKataSidearmInventoryEquip
    {
        internal static void TryEquip(Pawn pawn, ThingWithComps weapon)
        {
            if (!CanEquipFromInventory(pawn, weapon)) return;

            string confirmation = EquipmentUtility.GetPersonaWeaponConfirmationText(weapon, pawn);
            if (confirmation.NullOrEmpty())
            {
                RequestEquipFromInventory(pawn, weapon);
            }
            else
            {
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(confirmation, delegate
                {
                    // Ownership and equipment conditions may change while the dialog is open.
                    if (CanEquipFromInventory(pawn, weapon)) RequestEquipFromInventory(pawn, weapon);
                }, false, null, WindowLayer.Dialog));
            }
        }

        private static bool CanEquipFromInventory(Pawn pawn, ThingWithComps weapon)
        {
            return pawn?.inventory != null && weapon != null
                && weapon.holdingOwner == pawn.inventory.innerContainer
                && EquipFailureReason(pawn, weapon) == null;
        }

        // Storage ownership is checked by each caller; equipment policy is shared.
        internal static string EquipFailureReason(Pawn pawn, ThingWithComps weapon)
        {
            if (pawn?.health?.capacities == null || !pawn.Spawned || !pawn.IsPlayerControlled
                || pawn.Dead || pawn.Downed || pawn.equipment == null
                || weapon?.def == null || weapon.Destroyed)
                return "Incapable".Translate().CapitalizeFirst();

            RimKataSecondaryEquipFailure failure =
                RimKataWeaponSlotUtility.SecondaryEquipFailure(pawn, weapon);
            if (failure != RimKataSecondaryEquipFailure.None)
            {
                string key = RimKataWeaponSlotUtility.SecondaryEquipFailureKey(failure);
                return key == null ? "Incapable".Translate().CapitalizeFirst() : key.Translate();
            }
            if (RimKataSecondaryHandRequirement.HasInsufficientManipulationLimbs(pawn))
                return "KRWF_RimKata_SecondaryMissingHand".Translate();
            if (weapon.def.IsWeapon && pawn.WorkTagIsDisabled(WorkTags.Violent))
                return "IsIncapableOfViolenceLower".Translate(pawn.LabelShort, pawn);
            if (weapon.def.IsRangedWeapon && pawn.WorkTagIsDisabled(WorkTags.Shooting))
                return "IsIncapableOfShootingLower".Translate(pawn);
            if (!pawn.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation))
                return "Incapable".Translate().CapitalizeFirst();
            if (pawn.IsQuestLodger() && !EquipmentUtility.QuestLodgerCanEquip(weapon, pawn))
                return "QuestRelated".Translate().CapitalizeFirst();
            if (!EquipmentUtility.CanEquip(weapon, pawn))
            {
                // Preserve the existing overload's external hooks; ask for text only on failure.
                EquipmentUtility.CanEquip(weapon, pawn, out string reason);
                return reason.NullOrEmpty() ? "Incapable".Translate().CapitalizeFirst() : reason;
            }
            return null;
        }

        private static void RequestEquipFromInventory(Pawn pawn, ThingWithComps weapon)
            => RimKataMultiplayerCommands.EquipInventorySecondary(pawn,
                pawn.inventory.innerContainer.IndexOf(weapon), weapon.GetUniqueLoadID());

        internal static ThingWithComps EquipFromInventory(Pawn pawn, ThingWithComps source, bool playSound = true)
        {
            if (!CanEquipFromInventory(pawn, source)) return null;
            ThingOwner inventory = pawn.inventory.innerContainer;
            ThingWithComps primary = pawn.equipment.Primary;
            ThingWithComps previous = RimKataWeaponSlotUtility.SecondaryWeaponWithVerifiedAccess(pawn);
            ThingWithComps weapon = null;
            bool equipped = false;
            try
            {
                // Inventory switching stores the old offhand first. The shared equip
                // method otherwise drops it, as appropriate for a ground equip job.
                // Do not merge: retain the original instance for rollback if needed.
                if (previous != null && !inventory.TryAddOrTransfer(previous, false)) return null;

                if (source.Destroyed || source.Spawned || source.holdingOwner != inventory) return null;

                if (source.stackCount > 1)
                    weapon = (ThingWithComps)source.SplitOff(1);
                else
                    weapon = source;

                equipped = RimKataWeaponSlotUtility.TryEquipSecondary(pawn, weapon);
                if (equipped && playSound)
                    weapon.def.soundInteract?.PlayOneShot(new TargetInfo(pawn.Position, pawn.Map));
            }
            finally
            {
                if (!equipped)
                {
                    // The unchanged source was never detached here. The shared transfer
                    // owns its rollback; only a new split stack belongs to this caller.
                    if (weapon != source) ReturnToInventory(pawn, weapon);
                    RestorePreviousSecondary(pawn, primary, previous);
                }
            }
            return equipped ? weapon : null;
        }

        private static void RestorePreviousSecondary(Pawn pawn, ThingWithComps primary, ThingWithComps previous)
        {
            if (previous == null || previous.Destroyed || pawn.equipment.Primary != primary
                || RimKataWeaponSlotUtility.SecondaryWeaponWithVerifiedAccess(pawn) != null
                || !RimKataSecondaryHandRequirement.HasEnoughManipulationLimbs(pawn)
                || !EquipmentUtility.CanEquip(previous, pawn)
                || !RimKataWeaponSlotUtility.CanEquipAsSecondary(pawn, previous)) return;

            if (previous.holdingOwner == pawn.equipment.GetDirectlyHeldThings())
            {
                // ThingOwner may already have returned a rejected transfer to equipment.
                // Its remove notification cleared the offhand registration meanwhile.
                RimKataSecondaryWeaponRegistry.CurrentRegistry?.Set(pawn, previous, false);
                RimKataWeaponSlotUtility.NotifyLoadoutChanged(pawn);
            }
            else if (previous.holdingOwner == pawn.inventory.innerContainer
                && !previous.Spawned)
            {
                RimKataWeaponSlotUtility.TryEquipSecondary(pawn, previous);
            }
        }

        private static void ReturnToInventory(Pawn pawn, ThingWithComps weapon)
        {
            RimKataEquipmentRecovery.Restore(pawn, weapon, pawn.inventory.innerContainer);
        }
    }
}
