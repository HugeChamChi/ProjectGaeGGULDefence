using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using Cysharp.Threading.Tasks;

namespace HSD.UI.Upgrade
{
    /// <summary>강화창 화면. 받은 값을 보여 주고 눌린 카드를 알린다. 여는 조건과 강화는 UpgradePresenter가 맡는다.</summary>
    public class UI_UpgradePanel : UI_Base
    {
        [Header("Currency")]
        [SerializeField] private TextMeshProUGUI txt_Gold;

        [Header("Upgrade List")]
        [SerializeField] private Transform itemContainer;
        [SerializeField] private UI_UpgradeItem itemPrefab;

        private readonly Dictionary<string, UI_UpgradeItem> _items = new();

        /// <summary>강화할 수 있는 카드를 눌렀을 때 대상 키를 알린다.</summary>
        public event Action<string> UpgradeClicked;

        /// <summary>Matches UI_Base's Canvas-based visibility instead of GameObject activity.</summary>
        public bool IsOpen => gameObject.activeInHierarchy && (_canvas == null || _canvas.enabled);

        public override UniTask OpenAsync()
        {
            // 처음 열 때와 Hide 다음에는 오브젝트가 꺼져 있다.
            gameObject.SetActive(true);
            return base.OpenAsync();
        }

        /// <summary>닫는 연출 없이 바로 감춘다.</summary>
        public void Hide()
        {
            gameObject.SetActive(false);
            if (btn_BackgroundClose != null) btn_BackgroundClose.gameObject.SetActive(false);
        }

        public void SetCurrency(float amount)
        {
            if (txt_Gold != null) txt_Gold.text = amount.ToString("N0");
        }

        /// <summary>대상마다 카드 한 장을 보여 준다. 이미 있는 카드는 값만 바꾼다.</summary>
        public void ShowItems(IReadOnlyList<UpgradeItemData> items)
        {
            foreach (var data in items)
            {
                if (!_items.TryGetValue(data.Target, out var item))
                {
                    item = Instantiate(itemPrefab, itemContainer);
                    item.Clicked += target => UpgradeClicked?.Invoke(target);
                    _items.Add(data.Target, item);
                }
                item.Show(data);
            }
        }

        /// <summary>해당 카드에 강화 결과 연출을 재생한다.</summary>
        public void PlayUpgradeResult(string target, bool success, float spentCost)
        {
            if (_items.TryGetValue(target, out var item)) item.PlayResult(success, spentCost);
        }
    }
}
