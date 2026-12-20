using System;
using System.Collections.Generic;
using UnityEngine;
using VContainer.Unity;

namespace HSD.UI.Upgrade
{
    /// <summary>강화창을 언제 열고 무엇을 보여 줄지 정한다. 강화 상태와 결제는 UpgradeManager, 화면은 UI_UpgradePanel이 맡는다.</summary>
    public sealed class UpgradePresenter : IInitializable, IDisposable
    {
        private readonly UI_UpgradePanel _view;
        private readonly UpgradeDisplaySettings _display;
        private readonly UpgradeManager _upgrades;
        private readonly CurrencyManager _currency;
        private readonly TimerController _timer;

        /// <summary>강화창이 없는 실험 씬도 있어 화면은 목록으로 받는다.</summary>
        public UpgradePresenter(IEnumerable<UI_UpgradePanel> views, UpgradeDisplaySettings display,
            UpgradeManager upgrades, CurrencyManager currency, TimerController timer)
        {
            foreach (var view in views) { _view = view; break; }
            _display = display;
            _upgrades = upgrades;
            _currency = currency;
            _timer = timer;
        }

        public void Initialize()
        {
            if (_view == null) return;
            _view.UpgradeClicked += HandleUpgradeClicked;
            _upgrades.OnCostChanged += RefreshItems;
            _currency.OnCurrencyChanged += RefreshCurrency;
            _timer.OnTimeVaultChanged += HandleTimeVaultChanged;
        }

        /// <summary>강화창을 연다. 마지막 유예(시간 금고) 중에는 열지 않는다.</summary>
        public void Open()
        {
            if (_view == null)
            {
                Debug.LogWarning("[Upgrade] UI_UpgradePanel을 씬에서 찾을 수 없습니다.");
                return;
            }
            if (_timer.TimeVaultActive) return;
            _view.ShowItems(CreateItems());
            _view.SetCurrency(_currency.Currency);
            _view.Open();
        }

        private void HandleUpgradeClicked(string target)
        {
            // 성공하면 다음 단계 비용으로 바뀌므로 이번에 쓸 비용을 먼저 읽는다.
            float cost = _upgrades.GetUpgradeCost(target);
            _view.PlayUpgradeResult(target, _upgrades.TryUpgrade(target), cost);
        }

        private void RefreshItems()
        {
            if (_view.IsOpen) _view.ShowItems(CreateItems());
        }

        private void RefreshCurrency(float amount)
        {
            if (_view.IsOpen) _view.SetCurrency(amount);
        }

        private void HandleTimeVaultChanged(bool active)
        {
            if (active) _view.Hide();
        }

        private List<UpgradeItemData> CreateItems()
        {
            var items = new List<UpgradeItemData>();
            foreach (var entry in _display.Entries)
                items.Add(new UpgradeItemData
                {
                    Target = entry.targetKey,
                    Icon = entry.icon,
                    Level = _upgrades.GetUpgradeLevel(entry.targetKey),
                    Cost = _upgrades.GetUpgradeCost(entry.targetKey),
                    Description = _upgrades.GetUpgradeDescription(entry.targetKey),
                    IsMaxLevel = _upgrades.IsMaxLevel(entry.targetKey)
                });
            return items;
        }

        public void Dispose()
        {
            if (_view == null) return;
            _view.UpgradeClicked -= HandleUpgradeClicked;
            _upgrades.OnCostChanged -= RefreshItems;
            _currency.OnCurrencyChanged -= RefreshCurrency;
            _timer.OnTimeVaultChanged -= HandleTimeVaultChanged;
        }
    }
}
