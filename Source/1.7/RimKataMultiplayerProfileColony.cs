using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Colony's own-settings backup also calls Written. Export only the XML read
    // by its inventory comparison, never every serialization of ModSettings.
    internal static class RimKataMultiplayerProfileColony
    {
        private sealed class RestoreState
        {
            internal IDisposable scope;
            internal RestoreState previous;
            internal bool failed;
            internal bool personal;
        }

        private sealed class LoadState
        {
            internal IDisposable scope;
            internal RestoreState restore;
        }

        private static bool installed;
        [ThreadStatic] private static bool exporting;
        [ThreadStatic] private static RestoreState restoring;

        internal static bool Install(Harmony harmony)
        {
            if (installed) return true;
            Type inventory = AccessTools.TypeByName("ColonyTogether.ModSettingsInventory");
            Type profile = AccessTools.TypeByName("ColonyTogether.ModSettingsProfile");
            if (inventory == null || profile == null) return false;
            var applied = new List<(MethodBase original, MethodInfo patch)>();
            try
            {
                MethodInfo describe = AccessTools.DeclaredMethod(inventory, "Describe", new[]
                { typeof(string), typeof(ModSettings), typeof(string), typeof(Dictionary<(string, string), string>), typeof(string) });
                MethodInfo written = AccessTools.DeclaredMethod(inventory, "Written", new[] { typeof(ModSettings) });
                MethodInfo load = AccessTools.DeclaredMethod(profile, "Load", new[] { typeof(ModSettings), typeof(string) });
                MethodInfo restore = AccessTools.DeclaredMethod(profile, "RestoreOwn", Type.EmptyTypes);
                MethodInfo active = AccessTools.DeclaredProperty(profile, "Active")?.GetGetMethod(true);
                if (describe == null || written?.ReturnType != typeof(string) || load == null || restore == null
                    || active?.ReturnType != typeof(bool))
                    throw new MissingMethodException("ColonyTogether profile transport methods do not match.");
                var nativeSource = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), active);
                Patch(harmony, applied, describe, nameof(DescribePrefix), 0);
                Patch(harmony, applied, describe, nameof(DescribeFinalizer), 2);
                Patch(harmony, applied, written, nameof(WrittenPostfix), 1);
                Patch(harmony, applied, load, nameof(LoadPrefix), 0);
                Patch(harmony, applied, load, nameof(LoadPostfix), 1);
                Patch(harmony, applied, load, nameof(LoadFinalizer), 2);
                Patch(harmony, applied, restore, nameof(RestorePrefix), 0);
                Patch(harmony, applied, restore, nameof(RestorePostfix), 1);
                Patch(harmony, applied, restore, nameof(RestoreFinalizer), 2);
                // A restart can activate Colony's redirected settings before RK
                // is constructed, so no Load hook has seen that receipt yet.
                RimKataProfileTransport.SetNativeSource(nativeSource);
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                for (int i = applied.Count - 1; i >= 0; --i)
                    harmony.Unpatch(applied[i].original, applied[i].patch);
                Log.Warning("[RimKata] ColonyTogether profile transport could not be connected: " + exception);
                return false;
            }
        }

        private static void Patch(Harmony harmony, List<(MethodBase original, MethodInfo patch)> applied,
            MethodBase original, string name, int kind)
        {
            MethodInfo method = AccessTools.DeclaredMethod(typeof(RimKataMultiplayerProfileColony), name);
            var patch = new HarmonyMethod(method);
            harmony.Patch(original, prefix: kind == 0 ? patch : null,
                postfix: kind == 1 ? patch : null, finalizer: kind == 2 ? patch : null);
            applied.Add((original, method));
        }

        private static void DescribePrefix(string __0, ModSettings __1, string __4, out bool __state)
        {
            __state = exporting;
            exporting = __1 is RimKataSettings && RimKataProfileTransport.IsRimKataConfig(__4, __0);
        }

        private static Exception DescribeFinalizer(Exception __exception, bool __state)
        {
            exporting = __state;
            return __exception;
        }

        private static void WrittenPostfix(ModSettings __0, ref string __result)
        {
            if (exporting && __0 is RimKataSettings && __result != null)
                __result = RimKataProfileTransport.Export(__result);
        }

        private static void LoadPrefix(ModSettings __0, out LoadState __state)
        {
            __state = null;
            if (!(__0 is RimKataSettings)) return;
            __state = new LoadState { restore = restoring };
            if (restoring == null) __state.scope = RimKataProfileTransport.BeginReceived();
        }

        private static void LoadPostfix(string __1, LoadState __state)
        {
            if (__state != null && __state.restore == null)
                RimKataProfileTransport.ReceiveApplied("colony", null, __1, false);
        }

        private static Exception LoadFinalizer(Exception __exception, LoadState __state)
        {
            if (__state != null)
            {
                if (__exception != null && __state.restore != null) __state.restore.failed = true;
                __state.scope?.Dispose();
            }
            return __exception;
        }

        private static void RestorePrefix(out RestoreState __state)
        {
            // Native "own" can itself be a persistent received Config left by a
            // different provider. Restoring it must not import it into personal files.
            bool personal = !RimKataProfileTransport.HasPersistentReceivedSource();
            __state = new RestoreState { previous = restoring, personal = personal,
                scope = personal ? RimKataProfileTransport.BeginPersonalRestore() : RimKataProfileTransport.BeginReceived() };
            restoring = __state;
        }

        private static void RestorePostfix(RestoreState __state)
        {
            // RestoreOwn catches a per-mod load failure; do not call that a
            // successful RK restoration merely because the outer method returned.
            if (__state != null && __state.personal && !__state.failed) RimKataProfileTransport.PersonalRestored();
        }

        private static Exception RestoreFinalizer(Exception __exception, RestoreState __state)
        {
            if (__state != null)
            {
                restoring = __state.previous;
                __state.scope?.Dispose();
            }
            return __exception;
        }
    }
}
