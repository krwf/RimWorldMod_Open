using System.Linq;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    public sealed class Dialog_RimKataCompatibilityFeatures : RimKataSettingsWindow
    {
        private readonly RimKataSettings settings;
        private readonly RimKataCompatibilityCatalog.Entry[] patches;
        private readonly int patchCount;
        private readonly float[] patchRowHeights;
        private readonly bool hasRoE, hasDualWield;
        private bool dual, moving, standaloneDual, confirmed;
        private Vector2 scroll;
        private float measuredWidth = -1f, contentHeight;
        private const float RowHeight = 30f, GroupGap = 8f;
        private const string DualWieldLabel = "Dual Wield";

        public Dialog_RimKataCompatibilityFeatures(RimKataSettings settings)
        {
            this.settings = settings;
            dual = settings.roeDualWieldCompatEnabled;
            moving = settings.roeMovingFireCompatEnabled;
            standaloneDual = settings.dualWieldCompatEnabled;
            var allPatches = RimKataCompatibilityCatalog.Snapshot();
            patchCount = allPatches.Length;
            // Toggle modules keep their rows above, but remain included in patch details.
            patches = allPatches.Where(entry => entry.Id != "RulesOfEngagement" && entry.Id != "DualWield").ToArray();
            patchRowHeights = new float[patches.Length];
            hasRoE = RimKataCompatibilityCatalog.HasRoE;
            hasDualWield = RimKataDualWieldCompat.Detected;
            doCloseX = doCloseButton = closeOnAccept = false;
            closeOnCancel = closeOnClickedOutside = absorbInputAroundWindow = draggable = true;
        }

        private string PatchLabel => RimKataFeatureWindowUtility.CountLabel(
            "KRWF_RimKata_PatchContents".Translate(), patchCount);

        private int ToggleRows => (hasRoE ? 2 : 0) + (hasDualWield ? 1 : 0);
        private float FooterHeight => patchCount > 0 ? 78f : 40f;

        public override Vector2 InitialSize
        {
            get
            {
                float labelWidth = Text.CalcSize(PatchLabel).x;
                if (hasRoE)
                    labelWidth = Mathf.Max(labelWidth, Mathf.Max(Text.CalcSize("KRWF_RimKata_RoEDualWield".Translate()).x,
                        Text.CalcSize("KRWF_RimKata_RoEMovingFire".Translate()).x));
                if (hasDualWield)
                    labelWidth = Mathf.Max(labelWidth, Text.CalcSize(DualWieldLabel).x);
                foreach (var patch in patches)
                    labelWidth = Mathf.Max(labelWidth, Text.CalcSize(patch.Name).x);
                float width = Mathf.Min(UI.screenWidth - 80f, Mathf.Max(300f, labelWidth + 70f));
                MeasureRows(Mathf.Max(1f, width - Margin * 2f - 18f));
                float height = Mathf.Max(126f, contentHeight + FooterHeight + Margin * 2f);
                return new Vector2(width, Mathf.Min(UI.screenHeight - 80f, height));
            }
        }

        public override void DoWindowContents(Rect inRect)
        {
            GameFont previousFont = Text.Font;
            TextAnchor previousAnchor = Text.Anchor;
            bool previousWrap = Text.WordWrap;
            try
            {
                Text.Font = GameFont.Small;
                Text.WordWrap = true;
                Rect viewport = new Rect(inRect.x, inRect.y, inRect.width,
                    Mathf.Max(0f, inRect.height - FooterHeight));
                float contentWidth = Mathf.Max(1f, viewport.width - 18f);
                MeasureRows(contentWidth);
                Rect content = new Rect(0f, 0f, contentWidth, contentHeight);
                Widgets.BeginScrollView(viewport, ref scroll, content);
                try
                {
                    float y = 0f;
                    if (hasRoE)
                    {
                        DrawRow(content, ref y, "KRWF_RimKata_RoEDualWield".Translate(),
                            RimKataRulesOfEngagementEquipment.Available, ref dual);
                        DrawRow(content, ref y, "KRWF_RimKata_RoEMovingFire".Translate(),
                            RimKataRulesOfEngagementMovingFire.Available, ref moving);
                    }
                    if (hasDualWield)
                        DrawRow(content, ref y, DualWieldLabel, RimKataDualWieldCompat.Available, ref standaloneDual);
                    if (ToggleRows > 0 && patches.Length > 0) y += GroupGap;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    for (int i = 0; i < patches.Length; i++)
                    {
                        DrawPatchName(new Rect(0f, y, contentWidth, patchRowHeights[i]), patches[i]);
                        y += patchRowHeights[i];
                    }
                }
                finally { Widgets.EndScrollView(); }
                Text.Anchor = previousAnchor;
                if (patchCount > 0
                    && Widgets.ButtonText(new Rect(inRect.x, inRect.yMax - 68f, inRect.width, 30f), PatchLabel))
                    Find.WindowStack.Add(new Dialog_RimKataCompatibilityDescriptions());
                bool hasToggles = ToggleRows > 0;
                float width = hasToggles ? (inRect.width - 8f) * 0.5f : inRect.width;
                if (Widgets.ButtonText(new Rect(inRect.x, inRect.yMax - 30f, width, 30f), "Close".Translate())) Close();
                if (hasToggles && Widgets.ButtonText(new Rect(inRect.x + width + 8f, inRect.yMax - 30f, width, 30f), "Confirm".Translate()))
                { confirmed = true; Close(); }
            }
            finally
            {
                Text.Font = previousFont;
                Text.Anchor = previousAnchor;
                Text.WordWrap = previousWrap;
            }
        }

        private void MeasureRows(float width)
        {
            if (Mathf.Approximately(measuredWidth, width)) return;
            measuredWidth = width;
            contentHeight = ToggleRows * RowHeight;
            if (ToggleRows > 0 && patches.Length > 0) contentHeight += GroupGap;
            GameFont previousFont = Text.Font;
            bool previousWrap = Text.WordWrap;
            try
            {
                Text.Font = GameFont.Small;
                Text.WordWrap = true;
                for (int i = 0; i < patches.Length; i++)
                {
                    patchRowHeights[i] = Mathf.Max(RowHeight, Text.CalcHeight(patches[i].Name, width) + 6f);
                    contentHeight += patchRowHeights[i];
                }
            }
            finally
            {
                Text.Font = previousFont;
                Text.WordWrap = previousWrap;
            }
        }

        private static void DrawPatchName(Rect row, RimKataCompatibilityCatalog.Entry patch)
        {
            bool unavailable = patch.AppliedParts.Length == 0;
            Color previousColor = GUI.color;
            try
            {
                if (unavailable) GUI.color = Color.gray;
                Widgets.Label(row, patch.Name);
            }
            finally { GUI.color = previousColor; }
            if (unavailable) TooltipHandler.TipRegion(row, "KRWF_RimKata_CompatibilityUnavailable".Translate());
            else if (patch.AppliedParts.Length < patch.ExpectedCount)
                TooltipHandler.TipRegion(row, "KRWF_RimKata_CompatibilityPartial".Translate());
        }

        private static void DrawRow(Rect area, ref float y, string label, bool available, ref bool value)
        {
            var row = new Rect(area.x, y, area.width, 30f);
            Color previousColor = GUI.color;
            bool previousEnabled = GUI.enabled;
            if (!available) { GUI.color = Color.gray; GUI.enabled = false; }
            RimKataFeatureWindowUtility.DrawCheckbox(row, label, ref value);
            GUI.enabled = previousEnabled;
            GUI.color = previousColor;
            if (!available) TooltipHandler.TipRegion(row, "KRWF_RimKata_CompatibilityUnavailable".Translate());
            y += 30f;
        }

        protected override void OnSettingsClosed()
        {
            if (!confirmed) return;
            settings.roeDualWieldCompatEnabled = dual;
            settings.roeMovingFireCompatEnabled = moving;
            settings.dualWieldCompatEnabled = standaloneDual;
            RimKataRulesOfEngagementEquipment.RefreshParticipants();
            RimKataDualWieldCompat.RefreshParticipants();
            RimKataMod.RefreshSettingsSnapshot();
        }
    }
}
