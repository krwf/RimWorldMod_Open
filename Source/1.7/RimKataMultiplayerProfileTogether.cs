using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    internal static class RimKataMultiplayerProfileTogether
    {
        private static bool installed;
        private static PropertyInfo data, hash, fileName, modConfigs, modSettings;
        private static Func<object, bool, string> hashText;

        internal static bool Install(Harmony harmony)
        {
            if (installed) return true;
            Type manager = AccessTools.TypeByName("RTClient.PacketManagers.ModManagerH");
            Type packets = AccessTools.TypeByName("RTClient.PacketManagers.PM_Mods");
            Type setting = AccessTools.TypeByName("RTShared.Files.Mods.FL_ModSetting");
            Type config = AccessTools.TypeByName("RTShared.Files.Configs.FL_ModConfig");
            Type hasher = AccessTools.TypeByName("RTShared.Misc.Hasher");
            if (manager == null || packets == null || setting == null || config == null || hasher == null) return false;
            MethodInfo export = null, apply = null;
            MethodInfo exportPatch = AccessTools.DeclaredMethod(typeof(RimKataMultiplayerProfileTogether), nameof(ExportPostfix));
            MethodInfo applyPatch = AccessTools.DeclaredMethod(typeof(RimKataMultiplayerProfileTogether), nameof(ApplyTranspiler));
            MethodInfo preparePatch = AccessTools.DeclaredMethod(typeof(RimKataMultiplayerProfileTogether), nameof(ApplyPrefix));
            try
            {
                export = AccessTools.DeclaredMethod(manager, "GetModSettings", new[] { typeof(ModContentPack) });
                apply = AccessTools.DeclaredMethod(packets, "ApplyModConfigs", new[] { config });
                data = AccessTools.DeclaredProperty(setting, "DataString");
                hash = AccessTools.DeclaredProperty(setting, "Hash");
                fileName = AccessTools.DeclaredProperty(setting, "FileName");
                modConfigs = AccessTools.DeclaredProperty(config, "ModConfigs");
                Type modData = setting.Assembly.GetType("RTShared.Files.Mods.FL_ModData", true);
                modSettings = AccessTools.DeclaredProperty(modData, "Settings");
                MethodInfo compute = AccessTools.DeclaredMethod(hasher, "GetHashFromString", new[] { typeof(object), typeof(bool) });
                if (export?.ReturnType != setting || apply?.ReturnType != typeof(void)
                    || data?.PropertyType != typeof(string) || !data.CanWrite
                    || hash?.PropertyType != typeof(string) || !hash.CanWrite || compute?.ReturnType != typeof(string)
                    || fileName?.PropertyType != typeof(string) || modConfigs == null
                    || !typeof(IEnumerable).IsAssignableFrom(modConfigs.PropertyType) || modSettings?.PropertyType != setting)
                    throw new MissingMethodException("RimWorld Together profile transport methods do not match.");
                hashText = (Func<object, bool, string>)Delegate.CreateDelegate(typeof(Func<object, bool, string>), compute);
                harmony.Patch(export, postfix: new HarmonyMethod(exportPatch));
                harmony.Patch(apply, prefix: new HarmonyMethod(preparePatch), transpiler: new HarmonyMethod(applyPatch));
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                if (export != null) harmony.Unpatch(export, exportPatch);
                if (apply != null) harmony.Unpatch(apply, applyPatch);
                if (apply != null) harmony.Unpatch(apply, preparePatch);
                Log.Warning("[RimKata] RimWorld Together profile transport could not be connected: " + exception);
                return false;
            }
        }

        private static void ApplyPrefix(object __0)
            => PrepareConfigs(__0, GenFilePaths.ConfigFolderPath);

        private static void PrepareConfigs(object config, string folder)
        {
            // Together deletes old config files before writing each payload.
            // Prepare ownership before entering that native deletion boundary.
            if (config == null || !(modConfigs.GetValue(config, null) is IEnumerable records)) return;
            foreach (object record in records)
            {
                if (record == null) continue;
                object settings = modSettings.GetValue(record, null);
                if (settings == null) continue;
                string name = (string)fileName.GetValue(settings, null);
                if (!RimKataProfileTransport.IsRimKataConfig(null, name)) continue;
                RimKataProfileTransport.PrepareReceived("together", (string)data.GetValue(settings, null), Path.Combine(folder, name));
            }
        }

        private static void ExportPostfix(ModContentPack __0, object __result)
        {
            if (__result == null || __0 == null || !RimKataProfileTransport.IsRimKataConfig(__0.PackageId, null)) return;
            string original = (string)data.GetValue(__result, null);
            string exported = RimKataProfileTransport.Export(original);
            if (string.Equals(original, exported, StringComparison.Ordinal)) return;
            // This is the transport result just constructed by Together. Its
            // source config file and the native hash algorithm stay untouched.
            string digest = hashText(exported, true);
            data.SetValue(__result, exported, null);
            hash.SetValue(__result, digest, null);
        }

        private static IEnumerable<CodeInstruction> ApplyTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo write = AccessTools.DeclaredMethod(typeof(File), nameof(File.WriteAllText), new[] { typeof(string), typeof(string) });
            MethodInfo receive = AccessTools.DeclaredMethod(typeof(RimKataMultiplayerProfileTogether), nameof(WriteReceived));
            int matches = 0;
            foreach (CodeInstruction code in codes)
            {
                if (!code.Calls(write)) continue;
                code.opcode = OpCodes.Call;
                code.operand = receive;
                ++matches;
            }
            if (matches != 1) throw new InvalidOperationException("Together config write boundary changed.");
            return codes;
        }

        private static void WriteReceived(string path, string xml)
        {
            // The receipt is committed only after the native write succeeds and
            // before Together can restart the process, including ModOrder's path.
            File.WriteAllText(path, xml);
            if (RimKataProfileTransport.IsRimKataConfig(null, path))
                RimKataProfileTransport.ReceiveApplied("together", xml, path, true);
        }
    }
}
