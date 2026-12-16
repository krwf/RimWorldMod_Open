using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace KRWF.LookOnTopOfTheFurniture
{
    // Restrict the alternate cell lookup to drawing code. Real zone membership,
    // storage destinations, selection hit tests and item counts stay independent.
    internal static class ShelfRendering
    {
        private static Action<Zone> invalidateSelection;
        private static Action<Zone> invalidateLabel;

        internal static void Install(Harmony harmony)
        {
            Patch(harmony, typeof(Zone).Assembly.GetType("Verse.SectionLayer_Zones"), "Regenerate");
            Patch(harmony, typeof(SelectionDrawer), nameof(SelectionDrawer.DrawSelectionBracketFor));
            Patch(harmony, typeof(Designator_Zone), nameof(Designator_Zone.SelectedUpdate));
            // This setter invalidates the mesh for each cell when visibility changes.
            Patch(harmony, typeof(Zone), "set_Hidden");

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "BetterLookingOverlays") continue;

                // Rounded corners replace the vanilla fill. Both the center cell
                // and its neighbors must use the same shape across section edges.
                const string ns = "BetterLookingOverlays.";
                Type borders = assembly.GetType(ns + "SectionLayer_ZoneBorders");
                Patch(harmony, borders, "Regenerate");
                Patch(harmony, assembly.GetType(ns + "SectionLayer_ZoneBorders+ZoneShape"), "Inside");
                Patch(harmony, assembly.GetType(ns + "SectionLayer_ZonePatterns"), "Regenerate");

                // BLO recognizes the selected zone by reference equality. Compare
                // against the same cached list passed by the two callers above.
                invalidateSelection = Invalidator(assembly.GetType(ns + "SelectedZoneShapes"));
                Patch(harmony, assembly.GetType(ns + "GenDraw_DrawFieldEdges_Patch"), "Prefix");
                Type labels = assembly.GetType(ns + "FloorLabels");
                invalidateLabel = Invalidator(labels);
                Patch(harmony, labels, "Draw");
                Patch(harmony, labels, "DrawHovered");
                Patch(harmony, labels, "AnchorCell");
                break;
            }
        }

        private static Action<Zone> Invalidator(Type type)
        {
            MethodInfo method = type?.GetMethod("Invalidate", BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic, null, new[] { typeof(Zone) }, null);
            return method == null ? null : (Action<Zone>)Delegate.CreateDelegate(typeof(Action<Zone>), method, false);
        }

        internal static void Invalidate(Zone_Stockpile zone, IntVec3 cell)
        {
            if (invalidateSelection == null && invalidateLabel == null) return;
            invalidateSelection?.Invoke(zone);
            invalidateLabel?.Invoke(zone);

            // The caller dirties the current section. A rounded corner can change
            // the mesh in an adjacent section only on a section boundary.
            int x = cell.x % Section.Size;
            int z = cell.z % Section.Size;
            if (x != 0 && z != 0 && x != Section.Size - 1 && z != Section.Size - 1) return;
            Map map = zone.zoneManager?.map;
            if (map?.mapDrawer != null && cell.InBounds(map))
                map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Zone, true, false);
        }

        private static void Patch(Harmony harmony, Type type, string name)
        {
            try
            {
                MethodInfo target = type == null ? null : AccessTools.DeclaredMethod(type, name);
                if (target == null) throw new MissingMethodException(type?.FullName, name);
                harmony.Patch(target, transpiler: new HarmonyMethod(typeof(ShelfRendering), nameof(DrawCells)));
            }
            catch (Exception ex)
            {
                ModInfo.Warn("Could not extend the shelf overlay in "
                    + type?.FullName + "." + name + ". " + ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> DrawCells(IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            MethodInfo lookup = AccessTools.DeclaredMethod(typeof(ZoneManager), nameof(ZoneManager.ZoneAt));
            MethodInfo getter = AccessTools.PropertyGetter(typeof(Zone), nameof(Zone.Cells));
            FieldInfo field = AccessTools.Field(typeof(Zone), nameof(Zone.cells));
            MethodInfo visible = AccessTools.DeclaredMethod(typeof(ShelfZones), nameof(ShelfZones.VisibleAt));
            MethodInfo display = AccessTools.DeclaredMethod(typeof(ShelfZones), nameof(ShelfZones.DisplayCells));
            MethodInfo selection = AccessTools.DeclaredMethod(typeof(ShelfZones), nameof(ShelfZones.SelectionCells));
            bool matched = false;
            foreach (CodeInstruction code in instructions)
            {
                if (code.Calls(lookup))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = visible;
                    matched = true;
                }
                else if (code.Calls(getter) || (code.opcode == OpCodes.Ldfld && field.Equals(code.operand)))
                {
                    code.operand = code.opcode == OpCodes.Ldfld ? display : selection;
                    code.opcode = OpCodes.Call;
                    matched = true;
                }
                yield return code;
            }
            if (!matched)
                ModInfo.Warn("No zone drawing lookup in "
                    + original.DeclaringType?.FullName + "." + original.Name + ".");
        }
    }
}
