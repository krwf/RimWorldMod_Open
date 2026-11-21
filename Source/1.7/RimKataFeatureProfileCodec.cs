using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace KRWF.RimKata
{
    // Uses the existing profile entries transport, including detached multiplayer catalogues.
    // XML escaping preserves mod Def names; no executable types or assembly names are serialized.
    internal static class RimKataFeatureProfileCodec
    {
        internal const string Key = "featureActivationRules";

        internal static string Encode(IEnumerable<RimKataFeatureActivationRule> source)
        {
            var text = new StringBuilder();
            using (XmlWriter writer = XmlWriter.Create(text, new XmlWriterSettings
            { OmitXmlDeclaration = true, Indent = false }))
            {
                writer.WriteStartElement("features");
                foreach (var rule in (source ?? Enumerable.Empty<RimKataFeatureActivationRule>())
                    .Where(rule => rule != null).OrderBy(rule => rule.feature))
                {
                    writer.WriteStartElement("feature");
                    writer.WriteAttributeString("id", rule.feature.ToString());
                    int sources = (rule.enableRimKataA ? 1 : 0) | (rule.enableRimKataP ? 2 : 0)
                        | (rule.enableRimKataI ? 4 : 0) | (rule.enableRimKataG ? 8 : 0)
                        | (rule.enableSerumDependency ? 16 : 0);
                    writer.WriteAttributeString("sources", sources.ToString(CultureInfo.InvariantCulture));
                    foreach (var skill in (rule.skillActivationRules ?? new List<RimKataSkillActivationRule>())
                        .Where(item => item != null).OrderBy(item => item.defName, StringComparer.Ordinal))
                    {
                        writer.WriteStartElement("skill");
                        writer.WriteAttributeString("def", skill.defName);
                        writer.WriteAttributeString("use", skill.enabled ? "1" : "0");
                        writer.WriteAttributeString("level", skill.requiredLevel.ToString(CultureInfo.InvariantCulture));
                        writer.WriteEndElement();
                    }
                    foreach (var trait in (rule.traitActivationRules ?? new List<RimKataTraitActivationRule>())
                        .Where(item => item != null).OrderBy(item => item.defName, StringComparer.Ordinal).ThenBy(item => item.degree))
                    {
                        writer.WriteStartElement("trait");
                        writer.WriteAttributeString("def", trait.defName);
                        writer.WriteAttributeString("degree", trait.degree.ToString(CultureInfo.InvariantCulture));
                        writer.WriteAttributeString("sides", ((trait.friendly ? 1 : 0) | (trait.hostile ? 2 : 0)).ToString(CultureInfo.InvariantCulture));
                        writer.WriteEndElement();
                    }
                    foreach (var stat in (rule.statActivationRules ?? new List<RimKataStatActivationRule>())
                        .Where(item => item != null).OrderBy(item => item.key, StringComparer.Ordinal))
                    {
                        writer.WriteStartElement("stat");
                        writer.WriteAttributeString("key", stat.key);
                        writer.WriteAttributeString("use", stat.enabled ? "1" : "0");
                        writer.WriteAttributeString("compare", stat.comparison.ToString());
                        writer.WriteAttributeString("value", stat.value.ToString("R", CultureInfo.InvariantCulture));
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
            return text.ToString();
        }

        internal static List<RimKataFeatureActivationRule> Decode(string xml)
        {
            var result = new List<RimKataFeatureActivationRule>();
            if (string.IsNullOrWhiteSpace(xml)) return result;
            var document = new XmlDocument { XmlResolver = null };
            using (var input = new StringReader(xml))
            using (var reader = XmlReader.Create(input, new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                document.Load(reader);
            if (document.DocumentElement?.Name != "features")
                throw new FormatException("Invalid RimKata feature conditions.");
            var seen = new HashSet<RimKataCombatFeature>();
            foreach (XmlNode node in document.DocumentElement.ChildNodes)
            {
                if (!(node is XmlElement element) || element.Name != "feature") continue;
                if (!Enum.TryParse(element.GetAttribute("id"), out RimKataCombatFeature feature)
                    || !Enum.IsDefined(typeof(RimKataCombatFeature), feature) || !seen.Add(feature))
                    throw new FormatException("Invalid or duplicate RimKata feature.");
                int flags = Number(element, "sources");
                if (flags < 0 || flags > 31) throw new FormatException("Invalid activation sources.");
                var rule = new RimKataFeatureActivationRule
                {
                    feature = feature, enableRimKataA = (flags & 1) != 0,
                    enableRimKataP = (flags & 2) != 0, enableRimKataI = (flags & 4) != 0,
                    enableRimKataG = (flags & 8) != 0, enableSerumDependency = (flags & 16) != 0
                };
                var rows = new HashSet<string>(StringComparer.Ordinal);
                foreach (XmlNode child in element.ChildNodes)
                {
                    if (!(child is XmlElement item)) continue;
                    string key = item.GetAttribute(item.Name == "stat" ? "key" : "def");
                    if (string.IsNullOrEmpty(key)) throw new FormatException("Missing activation condition key.");
                    string identity = item.Name + ":" + key + (item.Name == "trait" ? ":" + item.GetAttribute("degree") : "");
                    if (!rows.Add(identity)) throw new FormatException("Duplicate activation condition.");
                    switch (item.Name)
                    {
                        case "skill":
                            int level = Number(item, "level");
                            if (level < 0) throw new FormatException("Invalid skill level.");
                            rule.skillActivationRules.Add(new RimKataSkillActivationRule
                            { defName = key, enabled = Flag(item), requiredLevel = level });
                            break;
                        case "trait":
                            int sides = Number(item, "sides");
                            if (sides < 0 || sides > 3) throw new FormatException("Invalid trait side.");
                            rule.traitActivationRules.Add(new RimKataTraitActivationRule
                            { defName = key, degree = Number(item, "degree"), friendly = (sides & 1) != 0, hostile = (sides & 2) != 0 });
                            break;
                        case "stat":
                            if (!Enum.TryParse(item.GetAttribute("compare"), out RimKataStatComparison comparison)
                                || !Enum.IsDefined(typeof(RimKataStatComparison), comparison)
                                || !float.TryParse(item.GetAttribute("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                                || float.IsNaN(value) || float.IsInfinity(value))
                                throw new FormatException("Invalid stat condition.");
                            rule.statActivationRules.Add(new RimKataStatActivationRule
                            { key = key, enabled = Flag(item), comparison = comparison, value = value });
                            break;
                        default:
                            throw new FormatException("Unknown activation condition.");
                    }
                }
                result.Add(rule);
            }
            return result;
        }

        private static int Number(XmlElement element, string name)
            => int.TryParse(element.GetAttribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value : throw new FormatException("Invalid activation number: " + name);

        private static bool Flag(XmlElement element)
        {
            string value = element.GetAttribute("use");
            return value == "1" ? true : value == "0" ? false
                : throw new FormatException("Invalid activation flag.");
        }
    }
}
