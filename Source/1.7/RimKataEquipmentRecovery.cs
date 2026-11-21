using System;
using Verse;

namespace KRWF.RimKata
{
    // Failure-only ownership recovery. Never take a weapon back from a successful
    // callback, bypass a holder's acceptance policy, or schedule background work.
    internal static class RimKataEquipmentRecovery
    {
        internal static bool NeedsRecovery(ThingWithComps weapon)
            => weapon != null && !weapon.Destroyed && !weapon.Spawned && weapon.holdingOwner == null;

        internal static bool Restore(Pawn pawn, ThingWithComps weapon, ThingOwner originalOwner = null,
            Map originalMap = null, IntVec3 originalPosition = default)
        {
            if (!NeedsRecovery(weapon)) return true;
            TryOwner(originalOwner, weapon);
            if (!NeedsRecovery(weapon)) return true;
            TryGround(weapon, originalMap, originalPosition);
            if (!NeedsRecovery(weapon)) return true;
            ThingOwner inventory = pawn?.inventory?.innerContainer;
            if (inventory != originalOwner) TryOwner(inventory, weapon);
            if (!NeedsRecovery(weapon)) return true;
            if (pawn?.Spawned == true && (pawn.Map != originalMap || pawn.Position != originalPosition))
                TryGround(weapon, pawn.Map, pawn.Position);
            if (!NeedsRecovery(weapon)) return true;
            Log.ErrorOnce("[RimKata] Could not return equipment " + weapon.ThingID
                + " after a failed transfer. The original holder, inventory and ground placement all rejected it.",
                weapon.thingIDNumber ^ 0x524B4552);
            return false;
        }

        private static void TryOwner(ThingOwner owner, ThingWithComps weapon)
        {
            if (owner == null || (owner.Owner is Thing holder && holder.Destroyed)) return;
            try { owner.TryAdd(weapon, false); }
            catch (Exception exception)
            {
                Log.Warning("[RimKata] Equipment return to its holder failed: " + exception);
            }
        }

        private static void TryGround(ThingWithComps weapon, Map map, IntVec3 position)
        {
            if (map == null || !Find.Maps.Contains(map) || !position.InBounds(map)) return;
            try { GenPlace.TryPlaceThing(weapon, position, map, ThingPlaceMode.Near); }
            catch (Exception exception)
            {
                Log.Warning("[RimKata] Equipment return to the ground failed: " + exception);
            }
        }
    }
}
