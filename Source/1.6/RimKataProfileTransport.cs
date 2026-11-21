using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using HarmonyLib;
using Verse;

namespace KRWF.RimKata
{
    // Personal persistence and a multiplayer settings payload have different owners.
    // This boundary never moves profiles or rewrites the user's configuration file.
    internal static class RimKataProfileTransport
    {
        private static string root, receiptPath, provider;
        private static Harmony harmony;
        private static bool installed, received, receiptErrorReported;
        private static Func<bool> nativeSource;
        [ThreadStatic] private static int receivedScope;
        [ThreadStatic] private static int personalScope;

        internal static bool Ready => provider == null || installed;

        internal static bool IsReceived
        {
            get
            {
                if (personalScope != 0) return false;
                if (!Ready) return true;
                if (receivedScope != 0 || received) return true;
                try { return nativeSource?.Invoke() == true; }
                catch { return true; } // An unreadable source must not publish personal files.
            }
        }

        internal static void Configure(ModContentPack content)
        {
            root = Path.GetFullPath(content.RootDir);
            receiptPath = Path.Combine(root, "Profiles", "Multiplayer", "received-source.xml");
            foreach (ModContentPack mod in LoadedModManager.RunningModsListForReading)
            {
                string id = mod.ModMetaData?.PackageIdNonUnique ?? mod.PackageIdPlayerFacing;
                if (string.Equals(id, "rwmt.Multiplayer", StringComparison.OrdinalIgnoreCase)) provider = "rwmt";
#if RIMWORLD_1_7
                else if (string.Equals(id, "Rimworld.Multiplayer", StringComparison.OrdinalIgnoreCase)) provider = "colony";
#endif
                else if (string.Equals(id, "nova.rimworldtogether", StringComparison.OrdinalIgnoreCase)) provider = "together";
                if (provider != null)
                {
                    RimKataCompatibilityCatalog.Expect("Multiplayer", mod, "MultiplayerProfiles");
                    break;
                }
            }
            Initialize();
            received = HasPersistentReceivedSource();
        }

        internal static bool HasPersistentReceivedSource()
        {
            // Native replacement can outlive the multiplayer mod being enabled.
            // The unchanged file remains received data until its native owner restores it.
            if (string.IsNullOrEmpty(receiptPath) || !File.Exists(receiptPath)) return false;
            try
            {
                XmlElement record = Read(File.ReadAllText(receiptPath)).DocumentElement;
                if (record?.Name != "ReceivedProfiles") throw new InvalidDataException("Invalid received profile source.");
                return MatchesCurrentFile(record) || MatchesCurrentFile(record["Previous"]);
            }
            catch (Exception error) { ReportReceiptError(error); return true; }
        }

        internal static void Initialize()
        {
            if (installed || provider == null) return;
            if (harmony == null) harmony = new Harmony("krwf.rimkata.multiplayer.profiles");
            try
            {
                switch (provider)
                {
                    case "rwmt": installed = RimKataMultiplayerProfileRwmt.Install(harmony); break;
#if RIMWORLD_1_7
                    case "colony": installed = RimKataMultiplayerProfileColony.Install(harmony); break;
#endif
                    case "together": installed = RimKataMultiplayerProfileTogether.Install(harmony); break;
                }
            }
            catch (Exception error)
            {
                Log.Warning("[RimKata] Multiplayer profile settings connection failed: " + error);
            }
            RimKataCompatibilityCatalog.Set("Multiplayer", "MultiplayerProfiles", installed);
        }

        internal static void SetNativeSource(Func<bool> source) { nativeSource = source; }

        internal static bool IsRimKataConfig(string modId, string handleName)
        {
            if (!string.IsNullOrEmpty(modId))
            {
                string id = modId.EndsWith("_steam", StringComparison.OrdinalIgnoreCase)
                    ? modId.Substring(0, modId.Length - 6) : modId;
                if (!string.Equals(id, "krwf.rimkata", StringComparison.OrdinalIgnoreCase)
                    && id != "3782736075") return false;
                if (string.IsNullOrEmpty(handleName)) return true;
            }
            if (string.Equals(handleName, nameof(RimKataMod), StringComparison.Ordinal)) return true;
            if (string.IsNullOrEmpty(handleName)) return false;
            string name = Path.GetFileName(handleName);
            return name.StartsWith("Mod_", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith("_" + nameof(RimKataMod) + ".xml", StringComparison.OrdinalIgnoreCase);
        }

        // Keep the 1.1.5 wire shape. Version and local storage metadata are not
        // prerequisites for an older receiver and do not belong in its catalogue.
        internal static string Export(string xml)
        {
            if (IsReceived) return xml;
            RimKataProfileStore store = RimKataMod.Profiles;
            if (store?.IsInitialized != true)
                throw new InvalidOperationException("RimKata profiles are not ready for settings synchronization.");
            XmlDocument document = Read(xml);
            XmlElement settings = document.DocumentElement?.Name == "ModSettings"
                ? document.DocumentElement : document.DocumentElement?["ModSettings"];
            if (settings == null) throw new InvalidDataException("The RimKata settings payload has no ModSettings element.");
            XmlElement catalogue = document.CreateElement("storedProfiles");
            foreach (RimKataProfileRecord record in store.ExportRecords())
            {
                XmlElement item = document.CreateElement("li");
                Add(item, "id", record.id);
                Add(item, "name", record.name);
                XmlElement values = document.CreateElement("values");
                XmlElement entries = document.CreateElement("entries");
                foreach (string entry in record.values.CopyEntries()) Add(entries, "li", entry);
                values.AppendChild(entries);
                item.AppendChild(values);
                catalogue.AppendChild(item);
            }
            XmlNode previous = settings["storedProfiles"];
            if (previous == null) settings.AppendChild(catalogue);
            else settings.ReplaceChild(catalogue, previous);
            XmlNode localLayout = settings["profileFileStorageInitialized"];
            if (localLayout != null) settings.RemoveChild(localLayout);
            return document.OuterXml;
        }

        internal static IDisposable BeginReceived() { receivedScope++; return new Scope(false); }
        internal static IDisposable BeginPersonalRestore() { personalScope++; return new Scope(true); }

        // Persist source identity before the native provider can replace/delete its Config.
        // Retain at most one previous, currently matching receipt so interruption on either
        // side of the native write cannot turn received data into personal data.
        internal static void PrepareReceived(string source, string xml, string path)
        {
            try
            {
                if (string.IsNullOrEmpty(receiptPath)) throw new InvalidOperationException("Profile transport is not configured.");
                if (!IsRimKataConfig(null, path)) throw new InvalidDataException("Unexpected multiplayer settings path.");
                path = Path.GetFullPath(path);
                // Record only a source receipt. No profile/configuration backup and
                // no copies of the received catalogue are stored here.
                XmlDocument document = new XmlDocument { XmlResolver = null };
                XmlElement record = document.CreateElement("ReceivedProfiles");
                record.SetAttribute("provider", source);
                record.SetAttribute("path", path);
                record.SetAttribute("hash", Hash(xml));
                document.AppendChild(record);
                if (File.Exists(receiptPath))
                {
                    XmlElement old = Read(File.ReadAllText(receiptPath)).DocumentElement;
                    if (old?.Name != "ReceivedProfiles") throw new InvalidDataException("Invalid previous profile source.");
                    XmlElement previous = MatchesCurrentFile(old) ? old
                        : MatchesCurrentFile(old["Previous"]) ? old["Previous"] : null;
                    if (previous != null)
                    {
                        XmlElement saved = document.CreateElement("Previous");
                        foreach (string attribute in new[] { "provider", "path", "hash" })
                            saved.SetAttribute(attribute, previous.GetAttribute(attribute));
                        record.AppendChild(saved);
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(receiptPath));
                string temporary = receiptPath + ".tmp";
                try
                {
                    File.WriteAllText(temporary, document.OuterXml, new UTF8Encoding(false));
                    if (File.Exists(receiptPath)) File.Replace(temporary, receiptPath, null);
                    else File.Move(temporary, receiptPath);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            catch (Exception error) { ReportReceiptError(error); throw; }
        }

        internal static void ReceiveApplied(string source, string xml, string path, bool persistent)
        {
            // Persistent providers have already prepared their receipt before any native
            // mutation. Colony owns its reversible in-process source and needs no receipt.
            received = true;
        }

        private static bool MatchesCurrentFile(XmlElement record)
        {
            string path = record?.GetAttribute("path");
            return IsRimKataConfig(null, path) && File.Exists(path)
                && string.Equals(record.GetAttribute("hash"), Hash(File.ReadAllText(path)), StringComparison.Ordinal);
        }

        internal static void PersonalRestored()
        {
            received = false;
            if (string.IsNullOrEmpty(receiptPath)) return;
            try { if (File.Exists(receiptPath)) File.Delete(receiptPath); }
            catch (Exception error) { ReportReceiptError(error); }
        }

        private static void ReportReceiptError(Exception error)
        {
            if (receiptErrorReported) return;
            receiptErrorReported = true;
            Log.Warning("[RimKata] Could not preserve the multiplayer profile settings source: " + error.Message);
        }

        private static string Hash(string text)
        {
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "");
        }

        private static XmlDocument Read(string text)
        {
            var document = new XmlDocument { XmlResolver = null };
            using (var input = new StringReader(text))
            using (XmlReader reader = XmlReader.Create(input, new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true }))
                document.Load(reader);
            return document;
        }

        private static void Add(XmlElement parent, string name, string value)
        {
            XmlElement child = parent.OwnerDocument.CreateElement(name);
            child.InnerText = value ?? string.Empty;
            parent.AppendChild(child);
        }

        private sealed class Scope : IDisposable
        {
            private readonly bool personal;
            private bool disposed;
            internal Scope(bool personal) { this.personal = personal; }
            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (personal) personalScope--; else receivedScope--;
            }
        }
    }
}
