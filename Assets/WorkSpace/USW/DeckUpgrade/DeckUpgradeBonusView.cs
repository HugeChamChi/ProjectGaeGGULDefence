using TMPro;
using UnityEngine;
using System.Text.RegularExpressions;

namespace GaeGGUL.DeckUpgrade
{
    // Presentation only. Combat bonuses are not applied by this preview UI.
    public sealed class DeckUpgradeBonusView : MonoBehaviour
    {
        private readonly TMP_Text[] descriptions = new TMP_Text[5];
        private readonly TermLinkTapTarget[] links = new TermLinkTapTarget[5];
        private DeckUpgradeGlossarySettings glossarySettings;
        private ResearchViewSettings viewStyle;
        private RectTransform popupParent;
        private TermPopup popup;
        private DeckUpgradeEffectTooltip effectTooltip;
        private string currentUnit;
        private const string AttackSpeedBuffId = "upgrade:chief_attack_speed";
        private const string ProductionId = "upgrade:hacking_production";
        private const string ConsumptionId = "upgrade:hacking_consumption";
        public TermPopup Popup => popup;
        public DeckUpgradeEffectTooltip EffectTooltip => effectTooltip;

        public void Build(ResearchViewSettings style, Transform dialog)
        {
            viewStyle = style;
            glossarySettings = Resources.Load<DeckUpgradeGlossarySettings>("DeckUpgradeGlossarySettings");
            popupParent = (RectTransform)dialog.GetComponentInParent<Canvas>().transform;
            for (int i = 0; i < descriptions.Length; i++)
            {
                var row = transform.Find("LevelBonus_" + ((i + 1) * 3));
                var text = row.Find("BonusDescription").GetComponent<TMP_Text>();
                descriptions[i] = text;
                text.fontStyle = FontStyles.Bold;
                text.enableAutoSizing = true; text.fontSizeMin = 23; text.fontSizeMax = 32;
                text.textWrappingMode = TextWrappingModes.Normal;
                text.rectTransform.sizeDelta = new Vector2(540, 72);
                text.rectTransform.anchoredPosition = new Vector2(150, -14);
                text.color = new Color32(255, 243, 228, 255);
                text.richText = true;
                links[i] = text.gameObject.AddComponent<TermLinkTapTarget>();
                links[i].Configure(null, (target, id) => ShowTerm(target, id), 10);
            }
        }

        public void Refresh(string unitName, UnitData data = null)
        {
            if (currentUnit != unitName) { popup?.HideImmediately(); effectTooltip?.Hide(); }
            currentUnit = unitName;
            for (int i = 0; i < descriptions.Length; i++)
            {
                var presentation=UnitBonusChart.GetPresentation(data!=null?UnitBalanceRuntime.GetUnitKey(data.name):"AlphanChief",(i+1)*3);
                string description = presentation?.Text ?? data?.LevelBonuses?.Find(bonus => bonus.Level == (i + 1) * 3)?.DisplayDescription
                    ?? string.Empty;
                description=Regex.Replace(description.Replace("%p","%").Replace("액티브 스킬", "족장스킬"), @"\s*\([^)]*\)", "");
                // [..]와 {..}는 차트 문구의 표시다. 번역문에도 그대로 있어야 한다.
                string text = presentation==null||presentation.HighlightNumbers?HighlightNumbers(description):description;
                if(presentation==null||presentation.LinkTerms)text=text.Replace("[해킹]", Mark(L10n.Get("deck_term_hack"), "hack_stack"))
                    .Replace("[자폭드론]", Mark(L10n.Get("deck_term_bomb_drone"), "self_destruct_drone"))
                    .Replace("[족장스킬]", Mark(L10n.Get("deck_term_chief_skill"), "chief_skill"));
                if (presentation?.EffectLink=="ChiefAttackSpeed")text=text.Replace("{공격속도효과}", EffectLink(AttackSpeedBuffId, L10n.Get("deck_effect_attack_speed")));
                if (presentation?.EffectLink=="HackingProduction")text=text.Replace(L10n.Get("deck_link_hack_production"), EffectLink(ProductionId, L10n.Get("deck_link_hack_production")));
                if (presentation?.EffectLink=="HackingConsumption")text=text.Replace(L10n.Get("deck_link_hack_consumption"), EffectLink(ConsumptionId, L10n.Get("deck_link_hack_consumption")));
                if (descriptions[i].text == text) continue;
                descriptions[i].text = text; links[i].RefreshHitArea();
            }
        }
        private static string EffectLink(string id, string label) => "<link=\"" + id + "\"><color=#91E6A6>" + label + "</color></link>";
        // Apply to plain copy before inserting links/colors so numeric tag IDs stay intact.
        public static string HighlightNumbers(string text) => Regex.Replace(text,
            @"[+-]?\d+(?:\.\d+)?(?:%p?|초|회|배)?", "<color=#FFA64D>$0</color>");
        private string Mark(string name, string id)
        {
            string label = "<color=#FFDD8F>[" + name + "]</color>";
            return glossarySettings != null && glossarySettings.Glossary != null && glossarySettings.Glossary.TryFind(id, out _)
                ? "<link=\"" + TermLinker.LinkPrefix + id + "\">" + label + "</link>" : label;
        }
        private void ShowTerm(TermLinkTapTarget target, string id)
        {
            if (popup != null && popup.BlocksOwnerInput) return;
            if (id == AttackSpeedBuffId || id == ProductionId || id == ConsumptionId)
            {
                if (effectTooltip == null) effectTooltip = DeckUpgradeEffectTooltip.Create(popupParent, descriptions[0], viewStyle);
                string effect = id == ProductionId ? "HackingProduction" : id == ConsumptionId ? "HackingConsumption" : "ChiefAttackSpeed";
                int level = (System.Array.IndexOf(links, target) + 1) * 3;
                effectTooltip.Show(target, id, effect, level); return;
            }
            if (id.StartsWith(TermLinker.LinkPrefix)) id = id.Substring(TermLinker.LinkPrefix.Length);
            ShowEntry(id);
        }
        private void ShowEntry(string id)
        {
            if (glossarySettings == null || glossarySettings.Glossary == null) return;
            if (!glossarySettings.Glossary.TryFind(id, out var entry)) return;
            if (popup == null)
            {
                popup = TermPopup.Create(popupParent, descriptions[0], viewStyle.RoundedFill, glossarySettings.BlurShader);
                var yellow = new Color32(255, 221, 143, 255);
                popup.ConfigureLinks(new TermLinker(glossarySettings.Glossary, yellow, yellow));
                popup.ConfigureDescriptionMode(new DescriptionModeState());
                popup.SiblingTapped += ShowEntry;
            }
            popup.transform.SetAsLastSibling(); popup.Show(entry, null, id == "chief_skill" ? L10n.Get("deck_term_chief_skill") : null);
        }
        private void OnDisable() { popup?.HideImmediately(); effectTooltip?.Hide(); }
        private void OnDestroy()
        {
            if (popup != null) Destroy(popup.gameObject);
            if (effectTooltip != null) Destroy(effectTooltip.gameObject);
        }
    }
}
