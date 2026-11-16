using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Native rwmt config transport only. Content/Def checks and combat synchronization stay native.
    internal static class RimKataMultiplayerProfileRwmt
    {
        private static bool installed, installWarned, exportWarned, receiveWarned, sourceWarned;
        private static Func<bool> applicable;
        private static Func<string, bool> ignored;
        private static Func<string, string, string> temporaryPath, nativePath, settingsPath;
        private static PropertyInfo configModId, configHandle, configContents;
        private static ConstructorInfo configConstructor;
        private static string ownerFolder, ownerPackage;

        internal static bool Install(Harmony harmony)
        {
            if (installed) return true;
            ModContentPack provider = null, owner = null;
            foreach (ModContentPack mod in LoadedModManager.RunningModsListForReading)
            {
                if (string.Equals(mod.ModMetaData?.PackageIdNonUnique, "rwmt.Multiplayer",
                    StringComparison.OrdinalIgnoreCase)) provider = mod;
                if (mod.assemblies?.loadedAssemblies?.Contains(typeof(RimKataMod).Assembly) == true)
                    owner = mod;
            }
            if (provider == null || owner == null) return false;

            // AssembliesCustom may arrive after the first attempt. Do not cache a missing type.
            Type configs = null;
            if (provider.assemblies?.loadedAssemblies != null)
                foreach (Assembly assembly in provider.assemblies.loadedAssemblies)
                    if ((configs = assembly.GetType("Multiplayer.Client.Util.SyncConfigs", false)) != null) break;
            if (configs == null) return false;

            Harmony adapter = null;
            try
            {
                MethodInfo collect = Bind(configs);
                ownerFolder = owner.FolderName;
                ownerPackage = owner.PackageIdPlayerFacing.ToLowerInvariant();
                adapter = new Harmony(harmony.Id + ".profiles.rwmt");
                adapter.Patch(collect, postfix: Hook(nameof(ExportPostfix)));
                if (nativePath != null)
                {
                    Type records = collect.ReturnType;
                    MethodInfo save = AccessTools.DeclaredMethod(configs, "SaveConfigs",
                        new[] { records, typeof(List<string>) });
                    if (save == null || !save.IsStatic || save.ReturnType != typeof(void))
                        throw new MissingMethodException(configs.FullName, "SaveConfigs");
                    HarmonyMethod prepare = Hook(nameof(SavePrefix));
                    prepare.priority = Priority.Last;
                    adapter.Patch(save, prefix: prepare, postfix: Hook(nameof(SavePostfix)));
                }
                RimKataProfileTransport.SetNativeSource(IsUsingReceivedConfig);
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                try { adapter?.UnpatchAll(adapter.Id); }
                catch (Exception cleanup) { Log.Warning("[RimKata] rwmt profile hook cleanup failed: " + cleanup); }
                applicable = null;
                temporaryPath = nativePath = null;
                Warn(ref installWarned, "rwmt profile transport was not installed", exception);
                return false;
            }
        }

        private static MethodInfo Bind(Type configs)
        {
            Type record = configs.Assembly.GetType("Multiplayer.Client.ModConfig", true);
            Type records = typeof(List<>).MakeGenericType(record);
            MethodInfo collect = AccessTools.DeclaredMethod(configs, "GetSyncableConfigContents",
                new[] { typeof(List<string>) });
            if (collect == null || !collect.IsStatic || collect.ReturnType != records)
                throw new MissingMethodException(configs.FullName, "GetSyncableConfigContents");
            configModId = StringProperty(record, "ModId");
            configHandle = StringProperty(record, "FileName");
            configContents = StringProperty(record, "Contents");
            configConstructor = record.GetConstructor(new[] { typeof(string), typeof(string), typeof(string) })
                ?? throw new MissingMethodException(record.FullName, ".ctor");
            MethodInfo flag = AccessTools.PropertyGetter(configs, "Applicable");
            if (flag == null || !flag.IsStatic || flag.ReturnType != typeof(bool))
                throw new MissingMethodException(configs.FullName, "get_Applicable");
            applicable = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), flag);
            temporaryPath = BindPath(configs, "GetConfigPath", required: true);
            nativePath = BindPath(configs, "GetNativeConfigPath", required: false);
            settingsPath = BindPath(typeof(LoadedModManager), "GetSettingsFilename", required: true);
            ignored = null;
            if (nativePath != null)
            {
                MethodInfo skip = AccessTools.DeclaredMethod(configs, "IsIgnored", new[] { typeof(string) });
                if (skip == null || !skip.IsStatic || skip.ReturnType != typeof(bool))
                    throw new MissingMethodException(configs.FullName, "IsIgnored");
                ignored = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), skip);
            }
            return collect;
        }

        private static PropertyInfo StringProperty(Type type, string name)
        {
            PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (property?.PropertyType != typeof(string) || property.GetGetMethod() == null)
                throw new MissingMemberException(type.FullName, name);
            return property;
        }

        private static Func<string, string, string> BindPath(Type type, string name, bool required)
        {
            MethodInfo method = AccessTools.DeclaredMethod(type, name, new[] { typeof(string), typeof(string) });
            if (method == null && !required) return null;
            if (method == null || !method.IsStatic || method.ReturnType != typeof(string))
                throw new MissingMethodException(type.FullName, name);
            return (Func<string, string, string>)Delegate.CreateDelegate(
                typeof(Func<string, string, string>), method);
        }

        private static HarmonyMethod Hook(string name) =>
            new HarmonyMethod(typeof(RimKataMultiplayerProfileRwmt), name);

        private static bool IsUsingReceivedConfig()
        {
            // 1.7 writes the native Config and loses Applicable on restart; its successful
            // SaveConfigs receipt owns that lifetime. 1.6 instead keeps a process-wide override.
            if (nativePath != null || applicable == null) return false;
            bool received = false;
            try
            {
                received = applicable();
                if (!received) return false;
                string actual = settingsPath(ownerFolder, nameof(RimKataMod));
                string expected = temporaryPath(ownerPackage, nameof(RimKataMod));
                return string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception exception)
            {
                Warn(ref sourceWarned, "rwmt profile source could not be checked", exception);
                // An unreadable active host override must not merge personal XML into its catalog.
                return true;
            }
        }

        private static void ExportPostfix(object __result)
        {
            if (!(__result is IList records)) return;
            try
            {
                for (int i = 0; i < records.Count; i++)
                {
                    object record = records[i];
                    if (record == null) continue;
                    string modId = (string)configModId.GetValue(record);
                    string handle = (string)configHandle.GetValue(record);
                    if (!RimKataProfileTransport.IsRimKataConfig(modId, handle)) continue;
                    string original = (string)configContents.GetValue(record);
                    string exported = RimKataProfileTransport.Export(original);
                    if (!string.Equals(original, exported, StringComparison.Ordinal))
                        records[i] = configConstructor.Invoke(new object[] { modId, handle, exported });
                }
            }
            catch (Exception exception)
            {
                Warn(ref exportWarned, "rwmt profile export failed", exception);
                // Sending an incomplete catalog as success would change the guest's combat settings.
                throw;
            }
        }

        private static void SavePrefix(object __0, bool __runOriginal)
        {
            if (!__runOriginal || nativePath == null || !(__0 is IEnumerable records)) return;
            foreach (object record in records)
            {
                if (record == null) continue;
                string modId = (string)configModId.GetValue(record);
                string handle = (string)configHandle.GetValue(record);
                if (!RimKataProfileTransport.IsRimKataConfig(modId, handle) || ignored(modId)) continue;
                string xml = (string)configContents.GetValue(record);
                // Persist ownership before native Config replacement. A failed receipt must
                // stop this save, not leave foreign profiles looking personal after restart.
                RimKataProfileTransport.PrepareReceived("rwmt", xml, nativePath(modId, handle));
            }
        }

        private static void SavePostfix(object __0, bool __runOriginal)
        {
            if (!__runOriginal || nativePath == null || !(__0 is IEnumerable records)) return;
            try
            {
                foreach (object record in records)
                {
                    if (record == null) continue;
                    string modId = (string)configModId.GetValue(record);
                    string handle = (string)configHandle.GetValue(record);
                    if (!RimKataProfileTransport.IsRimKataConfig(modId, handle) || ignored(modId)) continue;
                    string xml = (string)configContents.GetValue(record);
                    RimKataProfileTransport.ReceiveApplied("rwmt", xml, nativePath(modId, handle), true);
                }
            }
            catch (Exception exception)
            {
                // The native replacement already completed. Never roll it back or pretend it failed.
                Warn(ref receiveWarned, "rwmt received profile source could not be recorded", exception);
            }
        }

        private static void Warn(ref bool warned, string message, Exception exception)
        {
            if (warned) return;
            warned = true;
            Log.Warning("[RimKata] " + message + ": " + exception);
        }
    }
}
