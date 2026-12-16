using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace KRWF.LookOnTopOfTheFurniture
{
    internal static class StockpileRules
    {
        // Match the finished structure throughout construction. A storage building
        // must keep its own slot group; the map can only register one per cell.
        private static ThingDef FinishedDef(ThingDef def)
        {
            if (def.entityDefToBuild is ThingDef target && (def.IsBlueprint || def.IsFrame))
                return target;
            return def;
        }

        // Passability covers workbenches, stoves and fences across build categories.
        internal static bool IsPassThroughBuilding(ThingDef def)
        {
            def = FinishedDef(def);
            return def.category == ThingCategory.Building
                && def.passability == Traversability.PassThroughOnly
                && !typeof(ISlotGroupParent).IsAssignableFrom(def.thingClass);
        }

        internal static bool IsStorageBuilding(ThingDef def)
        {
            def = FinishedDef(def);
            return def.category == ThingCategory.Building
                && def.passability != Traversability.Impassable
                && typeof(ISlotGroupParent).IsAssignableFrom(def.thingClass);
        }

        // Only reconsider a stockpile refusal caused by a qualifying structure.
        // Preserve the generic zone checks and explicit rejection messages.
        internal static void Designation(Designator_ZoneAddStockpile __instance,
            IntVec3 __0, bool __runOriginal, ref AcceptanceReport __result)
        {
            if (!__runOriginal || __result.Accepted || !string.IsNullOrEmpty(__result.Reason)) return;

            IntVec3 cell = __0;
            Map map = __instance.Map;
            if (!cell.InBounds(map) || cell.Fogged(map) || cell.InNoZoneEdgeArea(map)) return;
            Zone zone = map.zoneManager.ZoneAt(cell);
            if (zone != null && zone.GetType() != typeof(Zone_Stockpile)) return;
            if (cell.GetTerrain(map).passability == Traversability.Impassable) return;

            bool extended = false;
            List<Thing> things = map.thingGrid.ThingsListAt(cell);
            for (int i = 0; i < things.Count; i++)
            {
                ThingDef def = things[i].def;
                if (def.CanOverlapZones) continue;
                if (!IsPassThroughBuilding(def) && !IsStorageBuilding(def)) return;
                extended = true;
            }
            if (extended) __result = true;
        }

        internal static bool AllowsOverlap(ThingDef def, Zone zone)
        {
            return def.CanOverlapZones || (zone is Zone_Stockpile && IsPassThroughBuilding(def));
        }

        // Called per footprint cell so ordinary zones are still removed normally.
        internal static Zone ZoneToRemove(ZoneManager manager, IntVec3 cell, Thing spawned)
        {
            Zone zone = ShelfZones.VisibleAt(manager, cell);
            if (!(zone is Zone_Stockpile pile)) return zone;
            if (IsStorageBuilding(spawned.def))
            {
                ShelfZones.Cover(pile, cell);
                return null;
            }
            return IsPassThroughBuilding(spawned.def) ? null : zone;
        }

        // Only the storage-destination check sees this surface as unavailable.
        // Vanilla already blocks non-standable construction sites.
        internal static SurfaceType StorageSurface(ThingDef def, IntVec3 cell, Map map)
        {
            if (def.surfaceType != SurfaceType.None && def.category == ThingCategory.Building
                && def.passability == Traversability.PassThroughOnly
                && map.zoneManager.ZoneAt(cell) is Zone_Stockpile && IsPassThroughBuilding(def))
                return SurfaceType.None;
            return def.surfaceType;
        }

        // The structure may have been built after the hauler picked a destination.
        // Ingredient delivery and intentional drops use other placement rules.
        internal static void CheckArrival(TargetIndex __0, bool __2, Toil __result)
        {
            if (__2 && __result != null) GuardDelivery(__result, __0);
        }

        private static void GuardDelivery(Toil toil, TargetIndex target)
        {
            toil.AddEndCondition(() =>
            {
                Pawn pawn = toil.actor;
                Map map = pawn.Map;
                IntVec3 cell = pawn.CurJob.GetTarget(target).Cell;
                if (map != null && cell.InBounds(map) && map.zoneManager.ZoneAt(cell) is Zone_Stockpile
                    && Occupant(cell, map, false) != null)
                    return JobCondition.Incompletable;
                return JobCondition.Ongoing;
            });
        }

        // One physical cell can contain the bench, a stack and a pawn. Count it once.
        private static Thing Occupant(IntVec3 cell, Map map, bool includeItems)
        {
            List<Thing> things = map.thingGrid.ThingsListAt(cell);
            for (int i = 0; i < things.Count; i++)
            {
                Thing thing = things[i];
                if ((includeItems && thing.def.category == ThingCategory.Item) || IsPassThroughBuilding(thing.def))
                    return thing;
            }
            return null;
        }

        internal static Thing FirstOccupant(IntVec3 cell, Map map)
        {
            return Occupant(cell, map, true);
        }

        internal static int UsedCells(Zone zone)
        {
            Map map = zone.Map;
            // The Cells property shuffles the list and consumes game RNG.
            List<IntVec3> cells = zone.cells;
            int count = 0;
            for (int i = 0; i < cells.Count; i++)
                if (FirstOccupant(cells[i], map) != null) count++;
            return count;
        }
    }
}
