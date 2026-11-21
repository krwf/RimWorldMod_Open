using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    public sealed class Dialog_RimKataCombatFeatures : RimKataSettingsWindow
    {
        private const float RowHeight = 30f, Gap = 8f, FooterHeight = 40f;
        private static readonly RimKataCombatFeature[] Features =
            (RimKataCombatFeature[])Enum.GetValues(typeof(RimKataCombatFeature));
        // UI-only reflection, resolved once. Combat uses published feature permissions.
        private static readonly FieldInfo[] Flags = Features.Select(feature =>
        {
            string name = feature.ToString();
            return typeof(RimKataSettings).GetField(char.ToLowerInvariant(name[0]) + name.Substring(1) + "Enabled");
        }).ToArray();
        private readonly RimKataSettings settings;
        private readonly bool[] values;
        private readonly List<RimKataFeatureActivationRule> rules;
        private bool commitChangesOnClose;
        private Vector2 scroll;
        private float conditionWidth;

        public Dialog_RimKataCombatFeatures(RimKataSettings settings)
        {
            this.settings = settings;
            values = Flags.Select(field => settings != null && (bool)field.GetValue(settings)).ToArray();
            rules = settings?.featureActivationRules?.Where(rule => rule != null).Select(rule => rule.Copy()).ToList()
                ?? new List<RimKataFeatureActivationRule>();
            doCloseX = doCloseButton = closeOnAccept = false;
            closeOnClickedOutside = closeOnCancel = absorbInputAroundWindow = draggable = true;
        }

        private static string ConditionLabel(RimKataFeatureActivationRule rule)
        {
            var traits = rule?.traitActivationRules;
            int common = (rule?.SelectedCount ?? 0)
                - (traits?.Count(item => item != null && (item.friendly || item.hostile)) ?? 0);
            return RimKataFeatureWindowUtility.CountLabel("KRWF_RimKata_AllConditions".Translate(),
                common + (traits?.Count(item => item?.friendly == true) ?? 0),
                common + (traits?.Count(item => item?.hostile == true) ?? 0));
        }

        public override Vector2 InitialSize
        {
            get
            {
                conditionWidth = Mathf.Max(Text.CalcSize(ConditionLabel(null)).x,
                    rules.Select(rule => Text.CalcSize(ConditionLabel(rule)).x).DefaultIfEmpty(0f).Max()) + 24f;
                float labelWidth = Features.Max(feature => Text.CalcSize(
                    ("KRWF_RimKata_Feature" + feature).Translate()).x);
                float naturalHeight = Features.Length * RowHeight + FooterHeight + Margin * 2f;
                float height = Mathf.Min(UI.screenHeight - 80f, naturalHeight);
                return new Vector2(Mathf.Min(UI.screenWidth - 80f,
                    labelWidth + 30f + Gap + conditionWidth + Margin * 2f + (height < naturalHeight ? 18f : 0f)), height);
            }
        }

        public override void DoWindowContents(Rect inRect)
        {
            if (settings == null) { Close(); return; }
            Rect viewport = new Rect(inRect.x, inRect.y, inRect.width, inRect.height - FooterHeight);
            float contentHeight = Features.Length * RowHeight;
            Rect content = new Rect(0f, 0f, viewport.width - (contentHeight > viewport.height ? 18f : 0f), contentHeight);
            Widgets.BeginScrollView(viewport, ref scroll, content);
            for (int i = 0; i < Features.Length; i++)
            {
                float y = i * RowHeight;
                if (y + RowHeight < scroll.y || y > scroll.y + viewport.height) continue;
                RimKataCombatFeature feature = Features[i];
                RimKataFeatureActivationRule rule = rules.FirstOrDefault(item => item.feature == feature);
                int count = rule?.SelectedCount ?? 0;
                float buttonWidth = Mathf.Min(conditionWidth, content.width * 0.58f);
                Rect row = new Rect(0f, y, content.width - buttonWidth - Gap, RowHeight);
                string label = ("KRWF_RimKata_Feature" + feature).Translate();
                if (count == 0) RimKataFeatureWindowUtility.DrawCheckbox(row, label, ref values[i]);
                else
                {
                    TextAnchor old = Text.Anchor;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    Widgets.Label(row, label);
                    Text.Anchor = old;
                }
                if (feature == RimKataCombatFeature.SubdueDamageTransfer)
                    TooltipHandler.TipRegion(row, "KRWF_RimKata_FeatureSubdueDamageTransferDesc".Translate());
                if (Widgets.ButtonText(new Rect(row.xMax + Gap, y, buttonWidth, RowHeight - 2f), ConditionLabel(rule)))
                    Find.WindowStack.Add(new Dialog_RimKataActivationFeatures(
                        rule ?? new RimKataFeatureActivationRule { feature = feature }, edited =>
                        {
                            rules.RemoveAll(item => item.feature == feature);
                            rules.Add(edited.Copy());
                            conditionWidth = Mathf.Max(conditionWidth, Text.CalcSize(ConditionLabel(edited)).x + 24f);
                        }));
            }
            Widgets.EndScrollView();
            float width = Mathf.Min(140f, (inRect.width - Gap) * 0.5f);
            float x = inRect.center.x - width - Gap * 0.5f;
            float footerY = inRect.yMax - RowHeight;
            if (Widgets.ButtonText(new Rect(x, footerY, width, RowHeight), "Close".Translate())) Close();
            if (Widgets.ButtonText(new Rect(x + width + Gap, footerY, width, RowHeight), "Confirm".Translate()))
            { commitChangesOnClose = true; Close(); }
        }

        protected override void OnSettingsClosed()
        {
            if (!commitChangesOnClose || settings == null) return;
            commitChangesOnClose = false;
            bool changed = RimKataFeatureProfileCodec.Encode(settings.featureActivationRules)
                != RimKataFeatureProfileCodec.Encode(rules);
            for (int i = 0; i < Flags.Length; i++)
            {
                changed |= (bool)Flags[i].GetValue(settings) != values[i];
                Flags[i].SetValue(settings, values[i]);
            }
            settings.featureActivationRules = rules.Select(rule => rule.Copy()).ToList();
            if (changed) RimKataMod.ApplyCombatFeatureSettingsChange(refreshEquipment: false);
        }
    }
}
