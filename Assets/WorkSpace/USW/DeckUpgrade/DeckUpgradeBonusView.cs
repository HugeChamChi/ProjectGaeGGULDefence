using System.Collections.Generic;
using TMPro;
using UnityEngine;
using System.Text.RegularExpressions;

namespace GaeGGUL.DeckUpgrade
{
    // Presentation only. Combat bonuses are not applied by this preview UI.
    public sealed class DeckUpgradeBonusView : MonoBehaviour
    {
        /// <summary>Rows the screen has room for. Levels and texts come from the bonus chart.</summary>
        public const int RowCount = 5;
        private readonly GameObject[] rows = new GameObject[RowCount];
        private readonly TMP_Text[] levelLabels = new TMP_Text[RowCount];
        private readonly TMP_Text[] descriptions = new TMP_Text[RowCount];
        private readonly TermLinkTapTarget[] links = new TermLinkTapTarget[RowCount];
        private List<int> levels = new();
        private DeckUpgradeGlossarySettings glossarySettings;
        private ResearchViewSettings viewStyle;
        private RectTransform popupParent;
        private TermPopup popup;
        private DeckUpgradeEffectTooltip effectTooltip;
        private string currentUnit;
        private const string AttackSpeedBuffId = "upgrade:chief_attack_speed";
        private const string ProductionId = "upgrade:hacking_production";
        private const string ConsumptionId = "upgrade:hacking_consumption";
        /// <summary>Required level of each shown row.</summary>
        public IReadOnlyList<int> Levels => levels;
        public TermPopup Popup => popup;
        public DeckUpgradeEffectTooltip EffectTooltip => effectTooltip;

        public void Build(ResearchViewSettings style, Transform dialog)
        {
            viewStyle = style;
            glossarySettings = Resources.Load<DeckUpgradeGlossarySettings>("DeckUpgradeGlossarySettings");
            popupParent = (RectTransform)dialog.GetComponentInParent<Canvas>().transform;
            for (int i = 0; i < descriptions.Length; i++)
            {
                var row = transform.Find("LevelBonus_" + i);
                rows[i] = row.gameObject;
                levelLabels[i] = row.Find("RequiredLevel/LevelLabel").GetComponent<TMP_Text>();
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
            string key = data != null ? UnitBalanceRuntime.GetUnitKey(data.name) : "AlphanChief";
            levels = UnitBonusChart.Levels(key, data != null ? data.LevelBonuses : new List<UnitLevelBonusDefinition>());
            if (levels.Count > RowCount)
            {
                Debug.LogWarning($"[DeckUpgrade] {key}: 레벨 보너스 {levels.Count}개 중 화면 줄 수만큼 {RowCount}개만 보여 줍니다.");
                levels.RemoveRange(RowCount, levels.Count - RowCount);
            }
            for (int i = 0; i < RowCount; i++)
            {
                rows[i].SetActive(i < levels.Count);
                if (i >= levels.Count) continue;
                int level = levels[i];
                levelLabels[i].text = L10n.GetFormatted("ui_level", level);
                var presentation=UnitBonusChart.GetPresentation(key,level);
                string description = presentation?.Text ?? data?.LevelBonuses?.Find(bonus => bonus.Level == level)?.DisplayDescription
                    ?? string.Empty;
                description=Regex.Replace(description.Replace("%p","%").Replace("액티브 스킬", "족장스킬"), @"\s*\([^)]*\)", "");
                // [..]와 {..}는 차트 문구의 표시다. 번역문에도 그대로 있어야 한다.
                string text = presentation==null||presentation.HighlightNumbers?HighlightNumbers(description):description;
                if(presentation==null||presentation.LinkTerms)text=text.Replace("[해킹]", Mark(L10n.Get("deck_term_hack"), "hack_stack"))
                    .Replace("[자폭드론]", Mark(L10n.Get("deck_term_bomb_drone"), "self_destruct_drone"))
                    .Replace("[족장스킬]", Mark(L10n.Get("deck_term_chief_skill"), "chief_skill"));
                if (presentation?.EffectLink=="ChiefAttackSpeed")text=text.Replace("{공격속도효과}", EffectLink(AttackSpeedBuffId, L10n.Get("deck_effect_attack_speed")));
                if (presentation?.EffectLink=="HackingProduction")text=LinkWord(text, "deck_link_hack_production", ProductionId);
                if (presentation?.EffectLink=="HackingConsumption")text=LinkWord(text, "deck_link_hack_consumption", ConsumptionId);
                if (descriptions[i].text == text) continue;
                descriptions[i].text = text; links[i].RefreshHitArea();
            }
        }
        // 설명의 번역이 아직 없으면 설명만 한국어로 나온다. 그때는 한국어 낱말에 건다.
        private static string LinkWord(string text, string key, string id)
        {
            string word = L10n.Get(key);
            if (!text.Contains(word)) word = L10n.GetSource(key);
            return text.Replace(word, EffectLink(id, word));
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
                effectTooltip.Show(target, id, effect, levels[System.Array.IndexOf(links, target)]); return;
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
