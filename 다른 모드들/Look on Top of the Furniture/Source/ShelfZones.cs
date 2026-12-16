using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.LookOnTopOfTheFurniture
{
    // The two indices exist only for zones with covered cells. The actual zone
    // grid, slot group and Zone.cells always describe physical storage alone.
    internal static class ShelfZones
    {
        private const string ShelfCellsKey = "lookOnTopOfTheFurnitureShelfCells";

        private sealed class Shape
        {
            internal readonly HashSet<IntVec3> covered = new HashSet<IntVec3>();
            internal List<IntVec3> combined;
            internal List<IntVec3> loading;
        }

        // Subscribe only on maps with covered cells. By the time this event
        // fires both the thing grid and the storage grid have released the shelf.
        private sealed class Index : Dictionary<IntVec3, Zone_Stockpile>
        {
            internal void Despawned(Thing thing)
            {
                if (!(thing is ISlotGroupParent || thing is Blueprint || thing is Frame)) return;
                if (!StockpileRules.IsStorageBuilding(thing.def)) return;
                foreach (IntVec3 c in thing.OccupiedRect())
                    if (TryGetValue(c, out var zone)) Restore(zone, c);
            }
        }

        private static readonly ConditionalWeakTable<ZoneManager, Index> byMap
            = new ConditionalWeakTable<ZoneManager, Index>();
        private static readonly ConditionalWeakTable<Zone_Stockpile, Shape> shapes
            = new ConditionalWeakTable<Zone_Stockpile, Shape>();

        internal static void Install(Harmony harmony)
        {
            HarmonyMethod Hook(string name) => name == null ? null : new HarmonyMethod(typeof(ShelfZones), name);
            void Patch(Type type, string name, string before = null, string after = null, string rewrite = null)
            {
                harmony.Patch(AccessTools.DeclaredMethod(type, name), prefix: Hook(before),
                    postfix: Hook(after), transpiler: Hook(rewrite));
            }

            Patch(typeof(Zone_Stockpile), nameof(Zone.AddCell), before: nameof(Add));
            Patch(typeof(Zone_Stockpile), nameof(Zone.RemoveCell), before: nameof(Remove));
            Patch(typeof(Zone), nameof(Zone.RemoveCell), rewrite: nameof(KeepCoveredZone));
            Patch(typeof(Zone), nameof(Zone.CheckContiguous), rewrite: nameof(IncludeBridges));
            Patch(typeof(Zone), "get_Position", after: nameof(Position));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Zone), nameof(Zone.Delete), new[] { typeof(bool) }),
                prefix: Hook(nameof(Forget)));
            Patch(typeof(ZoneManager), nameof(ZoneManager.DeregisterZone), before: nameof(Deregister));
            Patch(typeof(Zone_Stockpile), nameof(Zone.ExposeData), after: nameof(Expose));
            Patch(typeof(Map), nameof(Map.FinalizeInit), after: nameof(AfterLoad));

            // Vanilla decides which existing zone to extend, removes already
            // covered cells via a predicate, then grows the zone by four-neighbors.
            Patch(typeof(Designator_ZoneAdd), nameof(Designator_ZoneAdd.DesignateMultiCell), rewrite: nameof(AddLookup));
            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(typeof(Designator_ZoneAdd)))
            {
                if (method.Name.StartsWith("<DesignateMultiCell>", StringComparison.Ordinal)
                    && method.ReturnType == typeof(bool) && !method.IsStatic)
                    harmony.Patch(method, transpiler: Hook(nameof(AddLookup)));
            }
            Patch(typeof(Designator_ZoneDelete), nameof(Designator_ZoneDelete.CanDesignateCell), rewrite: nameof(ZoneLookup));
            Patch(typeof(Designator_ZoneDelete), nameof(Designator_ZoneDelete.DesignateSingleCell), rewrite: nameof(ZoneLookup));
        }

        internal static Zone VisibleAt(ZoneManager manager, IntVec3 cell)
        {
            Zone zone = manager.ZoneAt(cell);
            if (zone == null && byMap.TryGetValue(manager, out var cells) && cells.TryGetValue(cell, out var owner))
                return owner;
            return zone;
        }

        private static List<IntVec3> Combined(Zone zone)
        {
            if (zone is Zone_Stockpile pile && shapes.TryGetValue(pile, out Shape shape) && shape.covered.Count != 0)
            {
                if (shape.combined == null)
                {
                    var list = new List<IntVec3>(zone.cells.Count + shape.covered.Count);
                    list.AddRange(zone.cells);
                    list.AddRange(shape.covered);
                    shape.combined = list;
                }
                return shape.combined;
            }
            return null;
        }

        // The Cells getter shuffles the backing list. Raw reads (labels and
        // connectivity) must not shuffle ordinary zones or consume game RNG.
        internal static List<IntVec3> DisplayCells(Zone zone) => Combined(zone) ?? zone.cells;
        internal static List<IntVec3> SelectionCells(Zone zone) => Combined(zone) ?? zone.Cells;

        private static void Position(Zone __instance, ref IntVec3 __result)
        {
            if (__instance.cells.Count == 0 && __instance is Zone_Stockpile pile
                && shapes.TryGetValue(pile, out Shape shape) && shape.covered.Count != 0)
                __result = DisplayCells(pile)[0];
        }

        private static void Dirty(Zone_Stockpile zone, IntVec3 c)
        {
            zone.Map.mapDrawer?.MapMeshDirty(c, MapMeshFlagDefOf.Zone);
            ShelfRendering.Invalidate(zone, c);
        }

        private static bool Mark(Zone_Stockpile zone, IntVec3 cell)
        {
            var index = byMap.GetOrCreateValue(zone.zoneManager);
            if (index.ContainsKey(cell)) return false;
            if (index.Count == 0 && zone.Map.events != null) zone.Map.events.ThingDespawned += index.Despawned;
            var shape = shapes.GetOrCreateValue(zone);
            index.Add(cell, zone);
            shape.covered.Add(cell);
            shape.combined = null;
            return true;
        }

        // During SpawnSetup the old zone must release the slot before the
        // incoming building registers its own. Mark first to preserve the last cell.
        internal static void Cover(Zone_Stockpile zone, IntVec3 cell)
        {
            if (!Mark(zone, cell)) return;
            if (zone.zoneManager.ZoneAt(cell) == zone) zone.RemoveCell(cell);
            Dirty(zone, cell);
        }

        private static void Unmark(Zone_Stockpile zone, Shape shape, IntVec3 cell)
        {
            shape.covered.Remove(cell);
            shape.combined = null;
            if (shape.covered.Count == 0) shapes.Remove(zone);
            if (byMap.TryGetValue(zone.zoneManager, out var index))
            {
                index.Remove(cell);
                if (index.Count == 0)
                {
                    if (zone.Map.events != null) zone.Map.events.ThingDespawned -= index.Despawned;
                    byMap.Remove(zone.zoneManager);
                }
            }
            Dirty(zone, cell);
        }

        private static void Forget(Zone __instance)
        {
            if (!(__instance is Zone_Stockpile zone) || !shapes.TryGetValue(zone, out Shape shape)) return;
            foreach (IntVec3 c in new List<IntVec3>(shape.covered)) Unmark(zone, shape, c);
        }

        private static void Deregister(Zone __0) => Forget(__0);

        private static bool Add(Zone_Stockpile __instance, IntVec3 __0)
        {
            var manager = __instance.zoneManager;
            if (byMap.TryGetValue(manager, out var cells) && cells.ContainsKey(__0)) return false;
            List<Thing> things = manager.map.thingGrid.ThingsListAt(__0);
            for (int i = 0; i < things.Count; i++)
            {
                if (!StockpileRules.IsStorageBuilding(things[i].def)) continue;
                if (manager.ZoneAt(__0) == null) Cover(__instance, __0);
                return false;
            }
            if (shapes.TryGetValue(__instance, out Shape shape)) shape.combined = null;
            return true;
        }

        private static bool Remove(Zone_Stockpile __instance, IntVec3 __0)
        {
            if (!shapes.TryGetValue(__instance, out Shape shape)) return true;
            shape.combined = null;
            if (!shape.covered.Contains(__0) || __instance.zoneManager.ZoneAt(__0) == __instance) return true;
            // Shrinking a visual cell must never run SlotGroup.Notify_LostCell.
            Unmark(__instance, shape, __0);
            if (__instance.cells.Count == 0) DeregisterIfEmpty(__instance);
            return false;
        }

        private static void DeregisterIfEmpty(Zone zone)
        {
            if (!(zone is Zone_Stockpile pile) || !shapes.TryGetValue(pile, out Shape shape) || shape.covered.Count == 0)
                zone.Deregister();
        }

        private static void Restore(Zone_Stockpile zone, IntVec3 cell)
        {
            Map map = zone.Map;
            if (!shapes.TryGetValue(zone, out Shape shape) || !shape.covered.Contains(cell)) return;
            if (map.haulDestinationManager.SlotGroupAt(cell) != null) return;
            bool valid = map.zoneManager.ZoneAt(cell) == null
                && cell.GetTerrain(map).passability != Traversability.Impassable;
            List<Thing> things = map.thingGrid.ThingsListAt(cell);
            for (int i = 0; i < things.Count; i++)
            {
                ThingDef def = things[i].def;
                if (StockpileRules.IsStorageBuilding(def)) return;
                if (!StockpileRules.AllowsOverlap(def, zone)) valid = false;
            }
            if (!valid)
            {
                zone.RemoveCell(cell);
                zone.CheckContiguous();
                return;
            }
            Unmark(zone, shape, cell);
            zone.AddCell(cell);
        }

        private static void Expose(Zone_Stockpile __instance)
        {
            // No new save types. Load the optional coordinates before indexing
            // them, because zoneManager links do not exist during LoadingVars.
            List<IntVec3> saved = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (!shapes.TryGetValue(__instance, out var shape) || shape.covered.Count == 0) return;
                saved = new List<IntVec3>(shape.covered);
                Scribe_Collections.Look(ref saved, ShelfCellsKey, LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Scribe_Collections.Look(ref saved, ShelfCellsKey, LookMode.Value);
                if (saved != null && saved.Count != 0) shapes.GetOrCreateValue(__instance).loading = saved;
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit && shapes.TryGetValue(__instance, out var state)
                && state.loading != null && __instance.zoneManager != null)
            {
                foreach (IntVec3 c in state.loading)
                    if (c.InBounds(__instance.Map) && __instance.zoneManager.ZoneAt(c) == null) Mark(__instance, c);
                state.loading = null;
            }
        }

        private static void AfterLoad(Map __instance)
        {
            // A removed storage mod or a changed footprint can leave bare floor.
            // Reconcile only saved covered cells, once after all things spawn.
            if (!byMap.TryGetValue(__instance.zoneManager, out var index)) return;
            foreach (var pair in new List<KeyValuePair<IntVec3, Zone_Stockpile>>(index))
                Restore(pair.Value, pair.Key);
        }

        private static IEnumerable<CodeInstruction> KeepCoveredZone(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.Method(typeof(Zone), nameof(Zone.Deregister)), nameof(DeregisterIfEmpty));

        private static IEnumerable<CodeInstruction> IncludeBridges(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.Field(typeof(Zone), nameof(Zone.cells)), nameof(DisplayCells));

        private static IEnumerable<CodeInstruction> ZoneLookup(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.Method(typeof(ZoneManager), nameof(ZoneManager.ZoneAt)), nameof(VisibleAt));

        private static Zone ForAdd(ZoneManager manager, IntVec3 cell, Designator_ZoneAdd tool)
            => tool is Designator_ZoneAddStockpile ? VisibleAt(manager, cell) : manager.ZoneAt(cell);

        private static IEnumerable<CodeInstruction> AddLookup(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.Method(typeof(ZoneManager), nameof(ZoneManager.ZoneAt)), nameof(ForAdd), true);

        private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions,
            MemberInfo member, string helper, bool passTool = false)
        {
            var replacement = AccessTools.DeclaredMethod(typeof(ShelfZones), helper);
            bool found = false;
            foreach (var code in instructions)
            {
                if ((code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt || code.opcode == OpCodes.Ldfld)
                    && member.Equals(code.operand))
                {
                    if (passTool)
                    {
                        code.opcode = OpCodes.Ldarg_0;
                        code.operand = null;
                        yield return code;
                        yield return new CodeInstruction(OpCodes.Call, replacement);
                        found = true;
                        continue;
                    }
                    code.opcode = OpCodes.Call;
                    code.operand = replacement;
                    found = true;
                }
                yield return code;
            }
            if (!found) ModInfo.Warn("Could not locate zone operation for " + helper + ".");
        }
    }
}
