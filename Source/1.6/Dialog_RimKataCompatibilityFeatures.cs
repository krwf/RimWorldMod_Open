using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    public sealed class Dialog_RimKataCompatibilityFeatures : RimKataSettingsWindow
    {
        private readonly RimKataSettings settings;
        private bool dual, moving, confirmed;

        public Dialog_RimKataCompatibilityFeatures(RimKataSettings settings)
        {
            this.settings = settings;
            dual = settings.roeDualWieldCompatEnabled;
            moving = settings.roeMovingFireCompatEnabled;
            doCloseX = doCloseButton = closeOnAccept = false;
            closeOnCancel = closeOnClickedOutside = absorbInputAroundWindow = draggable = true;
        }

        private static string PatchLabel => RimKataFeatureWindowUtility.CountLabel(
            "KRWF_RimKata_PatchContents".Translate(), RimKataCompatibilityCatalog.Count);

        public override Vector2 InitialSize => new Vector2(Mathf.Min(UI.screenWidth - 80f,
            Mathf.Max(300f, Mathf.Max(Text.CalcSize(PatchLabel).x,
                RimKataCompatibilityCatalog.HasRoE ? Mathf.Max(Text.CalcSize("KRWF_RimKata_RoEDualWield".Translate()).x,
                    Text.CalcSize("KRWF_RimKata_RoEMovingFire".Translate()).x) : 0f) + 70f)),
            RimKataCompatibilityCatalog.HasRoE ? (RimKataCompatibilityCatalog.Count > 0 ? 218f : 180f) : 126f);

        public override void DoWindowContents(Rect inRect)
        {
            float y = inRect.y;
            bool hasRoE = RimKataCompatibilityCatalog.HasRoE;
            if (hasRoE)
            {
                DrawRow(inRect, ref y, "KRWF_RimKata_RoEDualWield",
                    RimKataRulesOfEngagementEquipment.Available, ref dual);
                DrawRow(inRect, ref y, "KRWF_RimKata_RoEMovingFire",
                    RimKataRulesOfEngagementMovingFire.Available, ref moving);
            }
            if (RimKataCompatibilityCatalog.Count > 0
                && Widgets.ButtonText(new Rect(inRect.x, inRect.yMax - 68f, inRect.width, 30f), PatchLabel))
                Find.WindowStack.Add(new Dialog_RimKataCompatibilityDescriptions());
            float width = hasRoE ? (inRect.width - 8f) * 0.5f : inRect.width;
            if (Widgets.ButtonText(new Rect(inRect.x, inRect.yMax - 30f, width, 30f), "Close".Translate())) Close();
            if (hasRoE && Widgets.ButtonText(new Rect(inRect.x + width + 8f, inRect.yMax - 30f, width, 30f), "Confirm".Translate()))
            { confirmed = true; Close(); }
        }

        private static void DrawRow(Rect area, ref float y, string key, bool available, ref bool value)
        {
            var row = new Rect(area.x, y, area.width, 30f);
            Color previousColor = GUI.color;
            bool previousEnabled = GUI.enabled;
            if (!available) { GUI.color = Color.gray; GUI.enabled = false; }
            RimKataFeatureWindowUtility.DrawCheckbox(row, key.Translate(), ref value);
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
            RimKataRulesOfEngagementEquipment.RefreshParticipants();
            RimKataMod.RefreshSettingsSnapshot();
        }
    }
}
