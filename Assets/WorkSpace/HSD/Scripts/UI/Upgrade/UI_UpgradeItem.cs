using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace HSD.UI.Upgrade
{
    /// <summary>강화 카드 한 장에 보여 줄 값.</summary>
    public struct UpgradeItemData
    {
        public string Target;
        public Sprite Icon;
        public int Level;
        /// <summary>다음 단계 비용. 더 강화할 수 없으면 음수.</summary>
        public float Cost;
        public string Description;
        /// <summary>최대 단계에 도달해 더 강화할 수 없는 대상(현재 젤탕만 상한을 가진다).</summary>
        public bool IsMaxLevel;
    }

    /// <summary>
    /// 강화 카드 한 장. 카드 어디를 눌러도(배경·아이콘·텍스트) 강화를 요청한다 — 자식 그래픽의 클릭이 이 루트로 올라온다.
    /// 배치는 프리팹이, 결과 연출은 UI_UpgradeItemFeedback이 담당한다.
    /// </summary>
    public class UI_UpgradeItem : MonoBehaviour, IPointerClickHandler
    {
        [SerializeField] private Image img_Icon;
        [SerializeField] private TextMeshProUGUI txt_Level;
        [SerializeField] private TextMeshProUGUI txt_Description;
        [SerializeField] private TextMeshProUGUI txt_Cost;
        [SerializeField] private Image img_CostIcon;
        [SerializeField] private Button btn_Upgrade;
        [SerializeField] private UI_UpgradeItemFeedback feedback;

        public string UpgradeTarget { get; private set; }
        public int CurrentLevel { get; private set; }
        public float CurrentCost { get; private set; }
        public bool CanUpgrade => CurrentCost >= 0f;

        /// <summary>강화할 수 있는 카드를 눌렀을 때 대상 키를 알린다.</summary>
        public event Action<string> Clicked;

        private void Awake()
        {
            btn_Upgrade.onClick.AddListener(RequestUpgrade);
            feedback.Bind((RectTransform)transform, txt_Level, txt_Cost, img_Icon.rectTransform);
        }

        /// <summary>버튼 밖(카드 배경·아이콘·텍스트)을 눌렀을 때. 버튼 위 클릭은 버튼이 먼저 처리한다.</summary>
        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.button == PointerEventData.InputButton.Left) RequestUpgrade();
        }

        private void RequestUpgrade()
        {
            if (CanUpgrade) Clicked?.Invoke(UpgradeTarget);
        }

        public void Show(UpgradeItemData data)
        {
            UpgradeTarget = data.Target;
            CurrentLevel = data.Level;
            CurrentCost = data.Cost;
            img_Icon.sprite = data.Icon;
            txt_Level.text = L10n.GetFormatted("ui_level", data.Level);
            txt_Description.text = data.Description;
            txt_Cost.text = data.IsMaxLevel ? L10n.Get("ui_max") : CanUpgrade ? FormatCost(data.Cost) : "—";
            img_CostIcon.gameObject.SetActive(CanUpgrade);
            btn_Upgrade.interactable = CanUpgrade;
        }

        /// <summary>강화 결과 연출. 실패는 재화 부족 등이다.</summary>
        public void PlayResult(bool success, float spentCost)
        {
            if (success) feedback.PlaySuccess(spentCost);
            else feedback.PlayRejected();
        }

        /// <summary>큰 비용은 피해 기여 차트와 같은 단위로 줄여 버튼 안에 들어가게 한다.</summary>
        public static string FormatCost(float cost) => cost < 1000000f ? cost.ToString("N0") : DamageContributionRowView.Format(cost);
    }
}
