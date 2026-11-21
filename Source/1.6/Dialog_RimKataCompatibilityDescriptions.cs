using System.Linq;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    public sealed class Dialog_RimKataCompatibilityDescriptions : Window
    {
        private sealed class Row
        {
            internal string title, description;
            internal bool unavailable;
            internal float titleHeight, descriptionHeight;
        }

        private readonly Row[] rows;
        private readonly string introduction;
        private Vector2 scrollPosition;
        private float measuredWidth = -1f, introductionHeight, contentHeight;
        private const float Gap = 12f;

        public Dialog_RimKataCompatibilityDescriptions()
        {
            introduction = "KRWF_RimKata_CompatibilityDescriptionIntro".Translate();
            rows = RimKataCompatibilityCatalog.Snapshot().Select(entry =>
            {
                bool unavailable = entry.AppliedParts.Length == 0;
                string status = unavailable ? "KRWF_RimKata_CompatibilityNotApplied".Translate().ToString()
                    : entry.AppliedParts.Length < entry.ExpectedCount
                        ? "KRWF_RimKata_CompatibilityPartial".Translate().ToString() : string.Empty;
                return new Row
                {
                    title = "<b>" + entry.Name + "</b>" + (status.Length == 0 ? string.Empty : " — " + status),
                    description = entry.Id == "CE" && entry.AppliedParts.Length == entry.ExpectedCount
                        ? "KRWF_RimKata_CompatCESummary".Translate().ToString()
                        : string.Join(" ", entry.AppliedParts.Select(part =>
                            ("KRWF_RimKata_Compat" + part).Translate().ToString())),
                    unavailable = unavailable
                };
            }).ToArray();
            draggable = resizeable = closeOnCancel = absorbInputAroundWindow = true;
            doCloseX = closeOnAccept = closeOnClickedOutside = false;
        }

        public override Vector2 InitialSize => new Vector2(UI.screenWidth * 0.7f, UI.screenHeight * 0.7f);

        public override void DoWindowContents(Rect inRect)
        {
            GameFont previousFont = Text.Font;
            TextAnchor previousAnchor = Text.Anchor;
            bool previousWrap = Text.WordWrap;
            Color previousColor = GUI.color;
            try
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.UpperLeft;
                Text.WordWrap = true;
                Rect outRect = new Rect(inRect.x, inRect.y, inRect.width, Mathf.Max(1f, inRect.height - 42f));
                float width = Mathf.Max(1f, outRect.width - 18f);
                Measure(width);
                Widgets.BeginScrollView(outRect, ref scrollPosition, new Rect(0f, 0f, width, contentHeight));
                try
                {
                    Widgets.Label(new Rect(0f, 0f, width, introductionHeight), introduction);
                    float y = introductionHeight + Gap * 2f;
                    foreach (Row row in rows)
                    {
                        GUI.color = row.unavailable ? Color.gray : previousColor;
                        Widgets.Label(new Rect(0f, y, width, row.titleHeight), row.title);
                        y += row.titleHeight;
                        if (row.descriptionHeight > 0f)
                            Widgets.Label(new Rect(0f, y, width, row.descriptionHeight), row.description);
                        y += row.descriptionHeight + Gap * 2f;
                    }
                }
                finally { Widgets.EndScrollView(); }
                GUI.color = previousColor;
                float buttonWidth = Mathf.Min(inRect.width, Mathf.Max(140f, Text.CalcSize("Close".Translate()).x + 28f));
                if (Widgets.ButtonText(new Rect(inRect.center.x - buttonWidth * 0.5f,
                    inRect.yMax - 30f, buttonWidth, 30f), "Close".Translate())) Close();
            }
            finally
            {
                GUI.color = previousColor;
                Text.Font = previousFont;
                Text.Anchor = previousAnchor;
                Text.WordWrap = previousWrap;
            }
        }

        private void Measure(float width)
        {
            if (Mathf.Approximately(measuredWidth, width)) return;
            measuredWidth = width;
            introductionHeight = Text.CalcHeight(introduction, width);
            contentHeight = introductionHeight + Gap * 2f;
            foreach (Row row in rows)
            {
                row.titleHeight = Text.CalcHeight(row.title, width);
                row.descriptionHeight = row.description.Length == 0 ? 0f : Text.CalcHeight(row.description, width);
                contentHeight += row.titleHeight + row.descriptionHeight + Gap * 2f;
            }
        }
    }
}
