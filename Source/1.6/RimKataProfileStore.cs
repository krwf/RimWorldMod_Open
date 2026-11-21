using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Xml;
using Verse;

namespace KRWF.RimKata
{
    internal enum RimKataProfileOrigin { LegacyConfig, Xml }

    public sealed class RimKataSettingsProfileDef : Def
    {
        public List<string> entries = new List<string>();
    }

    public sealed class RimKataStoredProfile
    {
        public string Id { get; }
        public string Name { get; private set; }
        public RimKataSettingsProfile Values { get; private set; }
        public int Version { get; private set; }
        internal RimKataProfileOrigin Origin { get; }
        internal RimKataSettings RuntimeSettings { get; private set; }
        internal string FilePath { get; set; }

        internal RimKataStoredProfile(string id, string name, RimKataSettingsProfile values, string filePath,
            int version = 0, RimKataProfileOrigin origin = RimKataProfileOrigin.LegacyConfig)
        {
            Id = id;
            Name = name;
            Values = values;
            FilePath = filePath;
            Version = version;
            Origin = origin;
            RuntimeSettings = new RimKataSettings();
            values.ApplyTo(RuntimeSettings);
        }

        internal void AcceptSaved(string name, RimKataSettingsProfile values)
        {
            Name = name;
            Values = values;
            RuntimeSettings = new RimKataSettings();
            values.ApplyTo(RuntimeSettings);
        }

        internal void AcceptSavedVersion(int version) => Version = version;
    }

    public sealed class RimKataProfileStore
    {
        internal const int CurrentProfileVersion = 2;
        private const string ProfileTypeName = "KRWF.RimKata.RimKataSettingsProfileDef";
        private const string NormalId = "RimKata_Profile_Normal";
        private const string OpId = "RimKata_Profile_Op";
        private readonly string directory;
        private readonly string legacyDirectory;
        private readonly bool received;
        private readonly List<RimKataStoredProfile> profiles = new List<RimKataStoredProfile>();
        private List<RimKataStoredProfile> preparedProfiles;
        private Exception preparationError;
        public IReadOnlyList<RimKataStoredProfile> Profiles { get; }
        public RimKataStoredProfile Current { get; private set; }
        public bool IsInitialized { get; private set; }
        internal bool NeedsPersistence { get; private set; }
        internal bool IsReceived => received;

        public RimKataProfileStore(string modRoot, bool received = false)
        {
            if (string.IsNullOrWhiteSpace(modRoot))
                throw new ArgumentException("The mod root is missing.", nameof(modRoot));
            directory = Path.GetFullPath(Path.Combine(modRoot, "Profiles"));
            legacyDirectory = Path.GetFullPath(Path.Combine(modRoot, "Defs", "Profiles"));
            this.received = received;
            Profiles = profiles.AsReadOnly();
        }

        // Config profiles retain their original storage. Only versioned XML joins
        // the personal catalog; a received catalog never consults local files.
        internal void Prepare(RimKataSettings settings)
        {
            if (IsInitialized || preparedProfiles != null || preparationError != null) return;
            try
            {
                bool legacyBootstrap = !received && !settings.profileFileStorageInitialized
                    && settings.storedProfiles == null;
                if (legacyBootstrap) MigrateLegacyFiles();
                NeedsPersistence = !received && !settings.profileFileStorageInitialized;
                var loaded = new List<RimKataStoredProfile>();
                RimKataSettingsProfile defaults = RimKataSettingsProfile.Capture(new RimKataSettings());
                if (settings.storedProfiles != null)
                {
                    foreach (RimKataProfileRecord record in settings.storedProfiles)
                    {
                        if (record == null || string.IsNullOrEmpty(record.id) || record.values == null)
                            throw new InvalidDataException("Invalid saved RimKata profile.");
                        RimKataSettingsProfile values = RimKataSettingsProfile.FromEntries(record.values.CopyEntries());
                        values.FillMissingFrom(defaults);
                        loaded.Add(new RimKataStoredProfile(record.id, CheckName(record.name), values,
                            null, record.version));
                    }
                }
                if (!received && Directory.Exists(directory))
                    foreach (string path in Directory.GetFiles(directory, "*.xml", SearchOption.TopDirectoryOnly)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                    {
                        try
                        {
                            RimKataStoredProfile profile = ReadProfile(path, defaults, legacyBootstrap);
                            if (profile == null) continue;
                            RimKataStoredProfile existing = loaded.Find(p =>
                                string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
                            if (existing == null) loaded.Add(profile);
                            else if (existing.Name != profile.Name || existing.Version != profile.Version
                                || !existing.Values.CopyEntries().SequenceEqual(profile.Values.CopyEntries()))
                                throw new InvalidDataException("The profile ID is already in use: " + profile.Id);
                        }
                        catch (Exception exception)
                        {
                            Log.Warning("[RimKata] Could not load profile XML; the file was preserved. "
                                + path + "\n" + exception);
                        }
                    }
                if (loaded.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() != 1))
                    throw new InvalidDataException("Duplicate saved RimKata profile ID.");
                preparedProfiles = loaded;
            }
            catch (Exception exception)
            {
                // Report once through the normal initialization boundary, when Mod setup is complete.
                preparationError = exception;
            }
        }

        private void MigrateLegacyFiles()
        {
            if (!Directory.Exists(legacyDirectory)) return;
            string[] files = Directory.GetFiles(legacyDirectory, "*.xml", SearchOption.TopDirectoryOnly);
            if (files.Length == 0) return;
            Directory.CreateDirectory(directory);
            foreach (string source in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string fullSource = Path.GetFullPath(source);
                if (!string.Equals(Path.GetDirectoryName(fullSource), legacyDirectory, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("A legacy profile is outside its directory.");
                string stem = Path.GetFileNameWithoutExtension(fullSource);
                string destination = Path.Combine(directory, Path.GetFileName(fullSource));
                for (int suffix = 2; File.Exists(destination) || Directory.Exists(destination); suffix++)
                    destination = Path.Combine(directory, stem + " (import " + suffix + ").xml");
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(destination)), directory,
                    StringComparison.OrdinalIgnoreCase))
                    throw new IOException("A profile import destination is outside its directory.");
                // Preserve the old XML as an import source outside the game's Def input.
                File.Move(fullSource, destination);
            }
        }

        private void CaptureProfiles(RimKataSettings settings)
        {
            settings.storedProfiles = profiles.Where(profile => profile.Origin == RimKataProfileOrigin.LegacyConfig)
                .Select(CopyRecord).ToList();
        }

        internal List<RimKataProfileRecord> ExportRecords()
            => profiles.Select(CopyRecord).ToList();

        private static RimKataProfileRecord CopyRecord(RimKataStoredProfile profile)
            => new RimKataProfileRecord
            {
                id = profile.Id, name = profile.Name, version = profile.Version,
                values = RimKataSettingsProfile.FromEntries(profile.Values.CopyEntries())
            };

        public void Initialize(RimKataSettings settings)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));
            if (IsInitialized)
                return;

            Prepare(settings);
            if (preparationError != null)
            {
                Exception error = preparationError;
                preparationError = null;
                ExceptionDispatchInfo.Capture(error).Throw();
            }
            List<RimKataStoredProfile> loaded = new List<RimKataStoredProfile>(preparedProfiles);
            if (received)
            {
                Current = loaded.Find(profile => profile.Id == settings.ActiveProfileId)
                    ?? throw new InvalidDataException("The received RimKata profile selection is missing.");
                profiles.AddRange(loaded);
                IsInitialized = true;
                return;
            }
            HashSet<string> ids = new HashSet<string>(loaded.Select(profile => profile.Id), StringComparer.OrdinalIgnoreCase);
            RimKataSettingsProfile defaults = RimKataSettingsProfile.Capture(new RimKataSettings());

            List<RimKataStoredProfile> pending = new List<RimKataStoredProfile>();
            RimKataStoredProfile selected;
            if (string.IsNullOrEmpty(settings.ActiveProfileId)
                && !settings.profileFileStorageInitialized && settings.storedProfiles == null)
            {
                RimKataSettingsProfile normal = settings.LegacyOpProfileActive
                    ? settings.GetLegacyNormalProfile() : RimKataSettingsProfile.Capture(settings);
                RimKataSettingsProfile op = settings.LegacyOpProfileActive
                    ? RimKataSettingsProfile.Capture(settings) : settings.GetLegacyOpProfile();
                normal.FillMissingFrom(defaults);
                op.FillMissingFrom(defaults);
                string[] legacyIds = { NormalId, OpId };
                string[] legacyNames = { "OP OFF", "OP ON" };
                RimKataSettingsProfile[] legacyValues = { normal, op };
                for (int i = 0; i < legacyIds.Length; i++)
                {
                    if (ids.Contains(legacyIds[i]))
                        continue;
                    RimKataStoredProfile profile = new RimKataStoredProfile(legacyIds[i],
                        UniqueName(legacyNames[i], loaded), legacyValues[i], null);
                    loaded.Add(profile);
                    pending.Add(profile);
                }
                string legacyActiveId = settings.LegacyOpProfileActive ? OpId : NormalId;
                selected = loaded.Find(profile => string.Equals(profile.Id, legacyActiveId,
                    StringComparison.OrdinalIgnoreCase));
                if (!selected.Values.Matches(settings))
                    selected = null;
            }
            else
            {
                selected = loaded.Find(profile => string.Equals(profile.Id, settings.ActiveProfileId,
                    StringComparison.Ordinal));
            }
            if (selected == null)
            {
                selected = InDisplayOrder(loaded).FirstOrDefault(profile => profile.Values.Matches(settings));
                if (selected == null)
                {
                    selected = CreateProfile(NewId(), UniqueName("Recovered profile", loaded),
                        RimKataSettingsProfile.Capture(settings));
                    loaded.Add(selected);
                    pending.Add(selected);
                }
            }
            foreach (RimKataStoredProfile profile in pending)
                if (profile.Origin == RimKataProfileOrigin.Xml)
                    WriteProfile(profile, profile.Name, profile.Values);
            if (settings.ProfileSavePending && !pending.Contains(selected))
            {
                RimKataSettingsProfile values = RimKataSettingsProfile.Capture(settings);
                if (selected.Origin == RimKataProfileOrigin.Xml) WriteProfile(selected, selected.Name, values);
                selected.AcceptSaved(selected.Name, values);
            }

            NeedsPersistence |= settings.ActiveProfileId != selected.Id || settings.ProfileSavePending;
            selected.Values.ApplyTo(settings);
            settings.CompleteProfileMigration(selected.Id);
            settings.ProfileSavePending = false;
            profiles.AddRange(loaded);
            Current = selected;
            IsInitialized = true;
            CaptureProfiles(settings);
            settings.profileFileStorageInitialized = true;
        }

        public void SaveCurrent(RimKataSettings settings)
        {
            RequireInitialized(settings);
            RequireWritable();
            if (Current.Values.Matches(settings))
            {
                settings.ProfileSavePending = false;
                CaptureProfiles(settings);
                return;
            }
            RimKataSettingsProfile values = RimKataSettingsProfile.Capture(settings);
            settings.ProfileSavePending = true;
            if (Current.Origin == RimKataProfileOrigin.Xml) WriteProfile(Current, Current.Name, values);
            Current.AcceptSaved(Current.Name, values);
            settings.ProfileSavePending = false;
            CaptureProfiles(settings);
        }

        public void Select(RimKataSettings settings, RimKataStoredProfile profile)
        {
            RequireInitialized(settings);
            RequireWritable();
            if (profile == null || !profiles.Contains(profile))
                throw new ArgumentException("The selected profile is not in this store.", nameof(profile));
            SaveCurrent(settings);
            if (ReferenceEquals(profile, Current))
                return;
            profile.Values.ApplyTo(settings);
            Current = profile;
            settings.ActiveProfileId = profile.Id;
        }

        public void DeleteCurrent(RimKataSettings settings)
        {
            RequireInitialized(settings);
            RequireWritable();
            if (profiles.Count <= 1)
                throw new InvalidOperationException("At least one profile must remain.");

            int index = profiles.IndexOf(Current);
            RimKataStoredProfile replacement = profiles[index > 0 ? index - 1 : 1];
            if (Current.Origin == RimKataProfileOrigin.Xml)
                File.Delete(CheckedProfilePath(Current.FilePath));
            foreach (RimKataTargetRule rule in settings.targetAccessRules)
            {
                if (rule.profileIdFriendly == Current.Id) rule.profileIdFriendly = replacement.Id;
                if (rule.profileIdHostile == Current.Id) rule.profileIdHostile = replacement.Id;
            }
            profiles.RemoveAt(index);
            replacement.Values.ApplyTo(settings);
            Current = replacement;
            settings.ActiveProfileId = replacement.Id;
            settings.ProfileSavePending = false;
            CaptureProfiles(settings);
        }

        public void Add(RimKataSettings settings, string name)
        {
            RequireInitialized(settings);
            RequireWritable();
            name = ValidateName(name, null);
            SaveCurrent(settings);
            RimKataStoredProfile profile = CreateProfile(NewId(), name, RimKataSettingsProfile.Capture(settings));
            WriteProfile(profile, profile.Name, profile.Values);
            profiles.Add(profile);
            Current = profile;
            settings.ActiveProfileId = profile.Id;
            CaptureProfiles(settings);
        }

        public void RenameCurrent(RimKataSettings settings, string name)
        {
            RequireInitialized(settings);
            RequireWritable();
            name = ValidateName(name, Current);
            if (string.Equals(name, Current.Name, StringComparison.Ordinal))
            {
                SaveCurrent(settings);
                return;
            }
            RimKataSettingsProfile values = RimKataSettingsProfile.Capture(settings);
            settings.ProfileSavePending = true;
            if (Current.Origin == RimKataProfileOrigin.Xml) WriteProfile(Current, name, values);
            Current.AcceptSaved(name, values);
            settings.ProfileSavePending = false;
            CaptureProfiles(settings);
        }

        private void RequireInitialized(RimKataSettings settings)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));
            if (!IsInitialized)
                throw new InvalidOperationException("The profile store has not been initialized.");
        }

        private void RequireWritable()
        {
            if (received) throw new InvalidOperationException("Received RimKata profiles are read-only.");
        }

        internal IEnumerable<RimKataStoredProfile> DisplayProfiles => InDisplayOrder(profiles);

        private static IEnumerable<RimKataStoredProfile> InDisplayOrder(IEnumerable<RimKataStoredProfile> source)
            => source.GroupBy(profile => profile.Name, StringComparer.Ordinal)
                .SelectMany(group => group.OrderByDescending(profile => profile.Version));

        internal bool NameExists(string name, string excludedId)
        {
            int version = profiles.Find(profile => profile.Id == excludedId)?.Version ?? CurrentProfileVersion;
            return profiles.Exists(profile => profile.Id != excludedId && profile.Version == version
                && string.Equals(profile.Name, name, StringComparison.Ordinal));
        }

        private string ValidateName(string name, RimKataStoredProfile excluding)
        {
            name = CheckName(name);
            if (NameExists(name, excluding?.Id))
                throw new ArgumentException("A profile with this name already exists.", nameof(name));
            return name;
        }

        private static string CheckName(string name)
        {
            name = name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 60)
                throw new ArgumentException("Profile names must contain between 1 and 60 characters.", nameof(name));
            XmlConvert.VerifyXmlChars(name);
            return name;
        }

        private RimKataStoredProfile CreateProfile(string id, string name, RimKataSettingsProfile values)
        {
            return new RimKataStoredProfile(id, name, values, null,
                CurrentProfileVersion, RimKataProfileOrigin.Xml);
        }

        private string ProfileFilePath(string name, string currentPath)
        {
            char[] invalidCharacters = Path.GetInvalidFileNameChars();
            string fileName = new string(name.Select(character =>
                Array.IndexOf(invalidCharacters, character) >= 0 ? '_' : character).ToArray())
                .TrimEnd(' ', '.');
            if (fileName.Length == 0) fileName = "_";

            string deviceName = fileName.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (deviceName == "CON" || deviceName == "PRN" || deviceName == "AUX"
                || deviceName == "NUL" || deviceName == "CONIN$" || deviceName == "CONOUT$"
                || (deviceName.Length == 4
                    && (deviceName.StartsWith("COM", StringComparison.Ordinal)
                        || deviceName.StartsWith("LPT", StringComparison.Ordinal))
                    && "123456789¹²³".IndexOf(deviceName[3]) >= 0))
                fileName = "_" + fileName;

            string path = Path.Combine(directory, fileName + ".xml");
            for (int suffix = 2; !string.Equals(path, currentPath, StringComparison.OrdinalIgnoreCase)
                && (File.Exists(path) || Directory.Exists(path)); suffix++)
                path = Path.Combine(directory, fileName + " (" + suffix + ").xml");
            return CheckedProfilePath(path);
        }

        private void MoveProfileFile(RimKataStoredProfile profile, string path)
        {
            path = CheckedProfilePath(path);
            string currentPath = CheckedProfilePath(profile.FilePath);
            if (string.Equals(currentPath, path, StringComparison.Ordinal)) return;
            File.Move(currentPath, path);
            profile.FilePath = path;
        }

        private static string NewId()
        {
            return "RimKata_Profile_" + Guid.NewGuid().ToString("N");
        }

        private static string UniqueName(string baseName, List<RimKataStoredProfile> loaded)
        {
            string name = baseName;
            for (int suffix = 2; loaded.Exists(profile => string.Equals(profile.Name, name,
                StringComparison.OrdinalIgnoreCase)); suffix++)
                name = baseName + " " + suffix;
            return name;
        }

        private string CheckedProfilePath(string path)
        {
            path = Path.GetFullPath(path);
            if (!string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The profile file is outside the profile directory.");
            return path;
        }

        private RimKataStoredProfile ReadProfile(string path, RimKataSettingsProfile defaults, bool allowLegacy)
        {
            path = CheckedProfilePath(path);
            XmlDocument document = new XmlDocument { XmlResolver = null };
            using (XmlReader reader = XmlReader.Create(path, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true
            }))
                document.Load(reader);
            XmlElement root = document.DocumentElement;
            if (root == null || root.Name != "Defs" || root.ChildNodes.Count != 1
                || !(root.FirstChild is XmlElement definition) || definition.Name != ProfileTypeName
                || definition.ChildNodes.Count != 3)
                throw new InvalidDataException("Invalid profile XML structure: " + path);

            int version = 0;
            if (definition.HasAttribute("version")
                && (!int.TryParse(definition.GetAttribute("version"), out version)
                    || version < 0 || version > CurrentProfileVersion))
                throw new InvalidDataException("Unsupported profile version: " + path);
            if (version == 0 && !allowLegacy) return null;

            string id = ReadText(definition, "defName", path);
            if (id.Length == 0 || id.Length > 100 || !IsAsciiLetter(id[0])
                || id.Any(character => !IsAsciiLetter(character) && !char.IsDigit(character) && character != '_'))
                throw new InvalidDataException("Invalid profile ID: " + path);
            string name = CheckName(ReadText(definition, "label", path));
            XmlNode entriesNode = definition["entries"];
            if (entriesNode == null)
                throw new InvalidDataException("Missing profile entries: " + path);
            List<string> entries = new List<string>();
            foreach (XmlNode entry in entriesNode.ChildNodes)
            {
                if (!(entry is XmlElement element) || element.Name != "li"
                    || element.ChildNodes.Cast<XmlNode>().Any(child => child.NodeType != XmlNodeType.Text))
                    throw new InvalidDataException("Invalid profile entry: " + path);
                entries.Add(element.InnerText);
            }
            RimKataSettingsProfile values = RimKataSettingsProfile.FromEntries(entries);
            values.FillMissingFrom(defaults);
            return new RimKataStoredProfile(id, name, values, path, version,
                version == 0 ? RimKataProfileOrigin.LegacyConfig : RimKataProfileOrigin.Xml);
        }

        private void WriteProfile(RimKataStoredProfile profile, string name, RimKataSettingsProfile values)
        {
            RequireWritable();
            string previousPath = profile.FilePath == null ? null : CheckedProfilePath(profile.FilePath);
            string destination = previousPath == null || !string.Equals(name, profile.Name, StringComparison.Ordinal)
                ? ProfileFilePath(name, previousPath) : previousPath;
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (XmlWriter writer = XmlWriter.Create(stream, new XmlWriterSettings
                    { Encoding = new UTF8Encoding(false), Indent = true, CloseOutput = false }))
                    {
                        writer.WriteStartElement("Defs");
                        writer.WriteStartElement(ProfileTypeName);
                        writer.WriteAttributeString("version", CurrentProfileVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        writer.WriteElementString("defName", profile.Id);
                        writer.WriteElementString("label", name);
                        writer.WriteStartElement("entries");
                        foreach (string entry in values.CopyEntries()) writer.WriteElementString("li", entry);
                        writer.WriteEndElement();
                        writer.WriteEndElement();
                        writer.WriteEndElement();
                    }
                    stream.Flush(true);
                }
                if (previousPath != null && File.Exists(previousPath))
                {
                    // Preserve the original rename rule: move first, then replace the XML.
                    MoveProfileFile(profile, destination);
                    File.Replace(temporary, destination, null);
                }
                else
                {
                    File.Move(temporary, destination);
                    profile.FilePath = destination;
                }
                // Only a successful XML write upgrades a version 1 profile.
                profile.AcceptSavedVersion(CurrentProfileVersion);
            }
            catch
            {
                if (previousPath != null && !string.Equals(profile.FilePath, previousPath, StringComparison.Ordinal))
                {
                    try { MoveProfileFile(profile, previousPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                throw;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static bool IsAsciiLetter(char character)
        {
            return (character >= 'A' && character <= 'Z') || (character >= 'a' && character <= 'z');
        }

        private static string ReadText(XmlElement parent, string name, string path)
        {
            XmlNode node = parent[name];
            if (node == null || parent.ChildNodes.Cast<XmlNode>().Count(child => child.Name == name) != 1
                || node.ChildNodes.Cast<XmlNode>().Any(child => child.NodeType != XmlNodeType.Text))
                throw new InvalidDataException("Missing or invalid profile " + name + ": " + path);
            return node.InnerText;
        }

    }
}
