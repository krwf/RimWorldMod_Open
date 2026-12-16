using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

[assembly: AssemblyTitle(KRWF.LookOnTopOfTheFurniture.ModInfo.DisplayName)]
[assembly: AssemblyProduct(KRWF.LookOnTopOfTheFurniture.ModInfo.DisplayName)]
[assembly: AssemblyCompany("KRWF")]

namespace KRWF.LookOnTopOfTheFurniture
{
    internal static class ModInfo
    {
        internal const string DisplayName = "Look on Top of the Furniture";
        internal const string PackageId = "krwf.lookontopofthefurniture";

        internal static void Warn(string message) => Log.Warning("[" + DisplayName + "] " + message);
    }

    [StaticConstructorOnStartup]
    internal static class Bootstrap
    {
        static Bootstrap()
        {
            Harmony harmony = new Harmony(ModInfo.PackageId);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Designator_ZoneAddStockpile), "CanDesignateCell"),
                postfix: new HarmonyMethod(typeof(StockpileRules), nameof(StockpileRules.Designation)) { priority = Priority.First });
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Zone), nameof(Zone.AddCell)),
                transpiler: Rewrite(nameof(AddCell)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ZoneManager), "Notify_NoZoneOverlapThingSpawned"),
                transpiler: Rewrite(nameof(Spawn)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(StoreUtility), "NoStorageBlockersIn"),
                transpiler: Rewrite(nameof(Destination)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Toils_Haul), nameof(Toils_Haul.PlaceHauledThingInCell)),
                postfix: new HarmonyMethod(typeof(StockpileRules), nameof(StockpileRules.CheckArrival)));
            harmony.Patch(AccessTools.DeclaredPropertyGetter(typeof(Zone_Stockpile), "SpaceRemaining"),
                transpiler: Rewrite(nameof(Capacity)));
            ShelfZones.Install(harmony);
            ShelfRendering.Install(harmony);

            // No hard assembly reference or changes to the optional mod's files.
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "EverydayIcons") continue;
                try
                {
                    MethodInfo fill = assembly.GetType("EverydayIcons.InspectHintPatches")?.GetMethod(
                        "StockpileFill", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(Zone_Stockpile), typeof(Map) }, null);
                    if (fill == null)
                        ModInfo.Warn("Could not find the stockpile usage display in Everyday Icons and Info.");
                    else
                        harmony.Patch(fill, transpiler: Rewrite(nameof(Hint)));
                }
                catch (Exception e)
                {
                    ModInfo.Warn("Could not adjust the stockpile usage display in Everyday Icons and Info. " + e.Message);
                }
                break;
            }
        }

        private static HarmonyMethod Rewrite(string method) => new HarmonyMethod(typeof(Bootstrap), method);

        private static IEnumerable<CodeInstruction> AddCell(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.PropertyGetter(typeof(ThingDef), "CanOverlapZones"),
                nameof(StockpileRules.AllowsOverlap), OpCodes.Ldarg_0);

        private static IEnumerable<CodeInstruction> Spawn(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.Method(typeof(ZoneManager), nameof(ZoneManager.ZoneAt)),
                nameof(StockpileRules.ZoneToRemove), OpCodes.Ldarg_1);

        private static IEnumerable<CodeInstruction> Destination(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.Field(typeof(ThingDef), nameof(ThingDef.surfaceType)),
                nameof(StockpileRules.StorageSurface), OpCodes.Ldarg_0, OpCodes.Ldarg_1);

        private static IEnumerable<CodeInstruction> Capacity(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.PropertyGetter(typeof(Zone), "HeldThingsCount"),
                nameof(StockpileRules.UsedCells));

        private static IEnumerable<CodeInstruction> Hint(IEnumerable<CodeInstruction> instructions)
            => Replace(instructions, AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.GetFirstItem)),
                nameof(StockpileRules.FirstOccupant));

        // Keep the original branching and stack order. Retain labels on the first
        // instruction of the replacement, including jumps from other patches.
        private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions,
            MemberInfo original, string helper, params OpCode[] extraArgs)
        {
            var codes = new List<CodeInstruction>(instructions);
            int index = -1;
            for (int i = 0; i < codes.Count; ++i)
            {
                CodeInstruction code = codes[i];
                if (code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt && code.opcode != OpCodes.Ldfld) continue;
                if (original == null || !original.Equals(code.operand)) continue;
                if (index >= 0) { index = -1; break; }
                index = i;
            }
            if (index < 0)
            {
                ModInfo.Warn("Unexpected game or mod code. Skipping " + helper + ".");
                return codes;
            }
            foreach (OpCode argument in extraArgs)
            {
                codes[index].opcode = argument;
                codes[index].operand = null;
                codes.Insert(++index, new CodeInstruction(OpCodes.Nop));
            }
            codes[index].opcode = OpCodes.Call;
            codes[index].operand = AccessTools.Method(typeof(StockpileRules), helper);
            return codes;
        }
    }
}
