using System;
using System.Collections.Generic;
using System.Linq;
using Verse;

namespace KRWF.RimKata
{
    // Installation results only. Opening settings never discovers or installs patches.
    internal static class RimKataCompatibilityCatalog
    {
        internal sealed class Entry
        {
            internal string Id;
            internal string Name;
            internal int ExpectedCount;
            internal string[] AppliedParts;
        }

        private sealed class Installation
        {
            internal string name;
            internal readonly Dictionary<string, bool> parts = new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Installation> Installations =
            new Dictionary<string, Installation>(StringComparer.Ordinal);

        internal static int Count { get { lock (Gate) return Installations.Count; } }
        internal static bool HasRoE => RimKataRulesOfEngagementEquipment.Detected
            || RimKataRulesOfEngagementMovingFire.Detected;
        internal static bool HasAny => HasRoE || RimKataDualWieldCompat.Detected || Count != 0;

        internal static void Expect(string id, Type ownerType, string fallbackName, params string[] parts)
        {
            if (ownerType == null) return;
            lock (Gate)
            {
                if (!Installations.ContainsKey(id))
                {
                    ModContentPack owner = LoadedModManager.RunningModsListForReading.FirstOrDefault(
                        mod => mod.assemblies?.loadedAssemblies?.Contains(ownerType.Assembly) == true);
                    Installations.Add(id, new Installation { name = owner?.Name ?? fallbackName });
                }
                ExpectParts(Installations[id], parts);
            }
        }

        internal static void Expect(string id, ModContentPack mod, params string[] parts)
        {
            if (mod == null) return;
            lock (Gate)
            {
                if (!Installations.ContainsKey(id))
                    Installations.Add(id, new Installation { name = mod.Name });
                ExpectParts(Installations[id], parts);
            }
        }

        private static void ExpectParts(Installation installation, string[] parts)
        {
            foreach (string part in parts)
                if (!installation.parts.ContainsKey(part)) installation.parts.Add(part, false);
        }

        internal static void Set(string id, string part, bool applied = true)
        {
            lock (Gate)
            {
                if (Installations.TryGetValue(id, out Installation installation)
                    && installation.parts.ContainsKey(part)) installation.parts[part] = applied;
            }
        }

        internal static Entry[] Snapshot()
        {
            lock (Gate)
                return Installations.Select(pair => new Entry
                {
                    Id = pair.Key,
                    Name = pair.Value.name,
                    ExpectedCount = pair.Value.parts.Count,
                    AppliedParts = pair.Value.parts.Where(part => part.Value).Select(part => part.Key).ToArray()
                }).OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }
}
