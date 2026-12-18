using System;
using System.Threading;
using System.Linq;
using Cysharp.Threading.Tasks;
using GaeGGUL.IAP;
using TMPro;
using UnityEngine;

namespace GaeGGUL.Shop.UI
{
    /// <summary>Lobby shop: binds chart/account products to the authored page and runs purchases.</summary>
    public sealed class AccountShopHost : MonoBehaviour
    {
        public ShopPageView page;
        public ShopCatalogSettings settings;
        public TMP_Text feedback;
        [Tooltip("Optional backdrop shown while a feedback message is visible.")]
        public GameObject feedbackRoot;
        [Tooltip("Seconds a feedback message stays visible.")]
        public float feedbackSeconds = 2.5f;
        private string _feedbackMessage = "";
        private float _feedbackUntil;
        [Tooltip("Optional store status text. Shown only in non-editor debug builds while store prices are missing.")]
        public TMP_Text storeDiagnostics;
        private IAPManager _iap;
        private bool _buying;
        private bool _purchaseUncertain;
        private CancellationTokenSource _visible;
        private float _nextStockRetry;
        private float _nextEconomyRefresh;
        // 상품 차트를 못 받았으면 30초 간격으로 탭을 열 때마다 최대 3회 다시 받는다(비용 규칙 R3).
        private float _nextCatalogRetry;
        private int _catalogRetries;

        private void OnEnable()
        {
            page.PurchaseRequested += Purchase;
            page.RemoveAdsRequested += BuyRemoveAds;
            if (_iap != null) { _iap.ProductsChanged += Refresh; _iap.PayoutGranted += ShowPaidReward; }
            _nextCatalogRetry = 0; _catalogRetries = 0;
            Say("", 0f);
            _visible = new CancellationTokenSource();
            RefreshLoop(_visible.Token).Forget();
            if (settings != null && Player.PlayerData?.IsReady == true && !Player.PlayerData.HasRemoveAds)
                ShopAds.Preload(settings.RewardedAdUnitIdAndroid);
        }
        private void OnDisable()
        {
            page.PurchaseRequested -= Purchase;
            page.RemoveAdsRequested -= BuyRemoveAds;
            _visible?.Cancel(); _visible?.Dispose(); _visible = null;
            if (_iap != null) { _iap.ProductsChanged -= Refresh; _iap.PayoutGranted -= ShowPaidReward; }
        }
        private async UniTaskVoid RefreshLoop(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (Player.PlayerData.IsReady)
                    {
                        if (_iap == null)
                        {
                            _iap = GetComponent<IAPManager>();
                            if (_iap == null) _iap = gameObject.AddComponent<IAPManager>();
                            _iap.ProductsChanged += Refresh;
                            _iap.PayoutGranted += ShowPaidReward;
                        }
                        _iap.CheckPaymentAvailability();
                        // 서버 재화는 로그인과 서버 응답마다 갱신되고 일·주 기간 전환은 화면이 계산한다. 상점은 5분이 지났을 때만 다시 받는다(비용 규칙 R2).
                        // 탭을 다시 열어도 초기화하지 않는다. 패키지는 결제 직전에 따로 다시 받는다.
                        if (EconomyGateway.Enabled && !_buying && Time.realtimeSinceStartup >= _nextEconomyRefresh)
                        {
                            _nextEconomyRefresh = Time.realtimeSinceStartup + 300f;
                            var balances = Player.PlayerData;
                            int generation = balances.SessionGeneration;
                            await EconomyGateway.RefreshAsync(balances);
                            if (!token.IsCancellationRequested && balances.OwnsSession(generation) && !balances.HasEconomySnapshot)
                                Say("서버 재화를 불러오지 못했어요. 연결을 확인해 주세요.");
                        }
                        if (EconomyGateway.Enabled && !_buying && !token.IsCancellationRequested && Player.PlayerData.HasEconomySnapshot
                            && !Table.Shop.Catalog.IsReady && _catalogRetries < 3 && Time.realtimeSinceStartup >= _nextCatalogRetry)
                        {
                            _catalogRetries++;
                            _nextCatalogRetry = Time.realtimeSinceStartup + 30f;
                            await Table.Shop.Catalog.InitializeAsync(refresh: true);
                        }
                        if (!EconomyGateway.Enabled && !_buying && Player.Shop.IsInitialized &&
                            (Time.realtimeSinceStartup >= _nextStockRetry || Player.Shop.Daily.IsReady))
                        {
                            await Player.Shop.Daily.RefreshIfNeededAsync();
                            _nextStockRetry = Time.realtimeSinceStartup + 30f;
                        }
                    }
                    if (token.IsCancellationRequested) return;
                    Refresh();
                    await UniTask.Delay(1000, ignoreTimeScale: true, cancellationToken: token);
                }
            }
            catch (OperationCanceledException) { }
        }
        public void Refresh()
        {
            if (this == null || !isActiveAndEnabled) return;
            RefreshFeedback();
            page.SetSource(new AccountShopProductSource(settings, _iap));
            if (ServerClock.IsSynced) page.SetDailyReset(TimeUntilDailyReset(ServerClock.UtcNow));
            RefreshStoreDiagnostics();
            RefreshRemoveAds();
            bool blockAll = _buying || _purchaseUncertain || Player.PlayerData.Spend.NeedsReload
                || (EconomyGateway.Enabled && !Player.PlayerData.HasEconomySnapshot);
            if (blockAll || (_iap != null && _iap.IsCheckingPayout))
                foreach (var section in page.sections)
                    if (blockAll || section.Kind is ShopSection.Diamond or ShopSection.Package)
                        foreach (var slot in section.Slots) slot.buyButton.interactable = false;
        }

        private void RefreshRemoveAds()
        {
            if (_iap != null && _iap.IsCheckingPayout)
            {
                page.SetRemoveAds("지급 확인 중", false);
                return;
            }
            if (_iap != null && _iap.HasUnconfirmedPayout)
            {
                page.SetRemoveAds("구매 복구", _iap.CanRecoverPurchases && !_buying);
                return;
            }
            if (Player.PlayerData.IsReady && Player.PlayerData.HasRemoveAds) { page.SetRemoveAds("광고 제거됨", false); return; }
            if (_iap != null && !_iap.PaymentReady)
            {
                page.SetRemoveAds("결제 준비 중", false);
                return;
            }
            if (_iap != null && _iap.TryGetProductListing(RemoveAdsIap.ProductId, out string price, out bool available))
                page.SetRemoveAds("광고 제거 " + price, available && !_buying && !_purchaseUncertain);
            else page.SetRemoveAds("광고 제거", true); // Not listed yet: a tap explains it is not ready.
        }

        private void BuyRemoveAds()
        {
            if (_iap != null && _iap.HasUnconfirmedPayout)
            {
                if (_iap.TryRecoverPurchases()) Say("구매 내역 확인 중…");
                return;
            }
            if (!Player.PlayerData.IsReady || Player.PlayerData.HasRemoveAds || _buying || _purchaseUncertain) return;
            if (_iap == null || !_iap.TryGetProductListing(RemoveAdsIap.ProductId, out _, out bool available) || !available) { Say("준비 중이에요"); return; }
            _iap.PurchaseProduct(RemoveAdsIap.ProductId);
        }

        /// <summary>Daily stock resets at 05:00 KST (DailyShopManager.GetPeriodKey).</summary>
        public static TimeSpan TimeUntilDailyReset(DateTime utc)
        {
            var local = utc.AddHours(9 - 5);
            return local.Date.AddDays(1) - local;
        }

        private void RefreshStoreDiagnostics()
        {
            if (storeDiagnostics == null) return;
            string details = Debug.isDebugBuild && !Application.isEditor && _iap != null ? _iap.GetListingDiagnostics() : "";
            storeDiagnostics.gameObject.SetActive(!string.IsNullOrEmpty(details));
            if (storeDiagnostics.text != details) storeDiagnostics.text = details;
        }

        private void Say(string text) => Say(text, feedbackSeconds);
        private void Say(string text, float seconds)
        {
            if (this == null) return;
            _feedbackMessage = text;
            _feedbackUntil = string.IsNullOrEmpty(text) ? 0f : Time.realtimeSinceStartup + seconds;
            RefreshFeedback();
        }

        private void RefreshFeedback()
        {
            if (!_buying && _feedbackUntil > 0f && Time.realtimeSinceStartup >= _feedbackUntil)
            {
                _feedbackMessage = "";
                _feedbackUntil = 0f;
            }
            string text = _feedbackMessage;
            if (_iap != null && _iap.IsCheckingPayout) text = "지급 확인 중";
            else if (string.IsNullOrEmpty(text) && _iap != null && _iap.HasUnconfirmedPayout) text = "지급 확인 대기 · 구매 복구";
            if (feedback != null) feedback.text = text;
            if (feedbackRoot != null) feedbackRoot.SetActive(!string.IsNullOrEmpty(text));
        }

        private void Purchase(ShopSection section, ShopProductSlot slot) => PurchaseAsync(section, slot.product).Forget();
        private async UniTaskVoid PurchaseAsync(ShopSection section, ShopProductViewData product)
        {
            if (product.ComingSoon) { Say("준비 중이에요"); return; }
            if (product.Locked) { Say((product.CostCurrency == CurrencyType.Gold ? "골드" : "다이아") + "가 부족해요"); return; }
            if (_buying || _purchaseUncertain || !Player.PlayerData.IsReady) return;
            int purchaseGeneration = Player.PlayerData.SessionGeneration;
            if (EconomyGateway.Enabled && section is ShopSection.Gold or ShopSection.Essence or ShopSection.Daily)
            {
                if (!Table.Shop.Catalog.IsReady) { Say("상품 정보를 불러오는 중이에요."); return; }
                if (section == ShopSection.Daily && (!ServerClock.IsSynced || string.IsNullOrEmpty(product.CatalogDay)))
                { Say("상점 날짜를 확인 중이에요."); return; }
            }
            // 재화로 사는 상품은 한 번 더 묻는다. 광고·무료 상품은 묻지 않는다.
            if (product.CostCurrency is CurrencyType.Gold or CurrencyType.Diamond
                && section is ShopSection.Gold or ShopSection.Essence or ShopSection.Daily)
            {
                _buying = true;
                Refresh();
                bool agreed;
                try
                {
                    string cost = (product.CostCurrency == CurrencyType.Gold ? "골드 " : "다이아 ") + product.Price;
                    agreed = await AppPopups.ConfirmAsync("알림", $"{cost}로\n{product.Title} {product.Amount}을(를)\n정말 구매하시겠습니까?");
                }
                finally { _buying = false; }
                if (this == null) return;
                if (!agreed || _purchaseUncertain || !Player.PlayerData.IsReady
                    || !Player.PlayerData.OwnsSession(purchaseGeneration)) { Refresh(); return; }
            }
            // 현금 상품은 서버 경제 빌드에서도 Play 결제로 간다. 지급은 IAPManager가 서버 grant로 확정한다.
            if (section == ShopSection.Diamond || section == ShopSection.Package)
            {
                if (section == ShopSection.Package && EconomyGateway.Enabled && !await PackageAvailableOnServerAsync(product.StoreId, purchaseGeneration))
                { Refresh(); return; }
                _iap?.PurchaseProduct(product.StoreId);
                return;
            }
            if (EconomyGateway.Enabled)
            {
                if (!Table.Shop.Catalog.IsReady) { Say("상품 정보를 불러오는 중이에요."); return; }
                bool daily = section == ShopSection.Daily;
                if (!daily && section != ShopSection.Gold && section != ShopSection.Essence) { Say("준비 중이에요"); return; }
                if (daily && (!ServerClock.IsSynced || string.IsNullOrEmpty(product.CatalogDay)))
                { Say("상점 날짜를 확인 중이에요."); return; }
                var balances = Player.PlayerData;
                int generation = balances.SessionGeneration;
                _buying = true;
                bool granted = false;
                try
                {
                    Refresh();
                    // 광고 상품: 시청 완료 후에만 서버에 요청한다. 서버는 하루 한도만 검사한다.
                    if (daily && product.CostCurrency == CurrencyType.Ad && !balances.HasRemoveAds)
                    {
                        Say("광고 불러오는 중…");
                        using var adLoading = AppPopups.Busy();
                        bool watched = await ShopAds.ShowAsync(settings.RewardedAdUnitIdAndroid, this.GetCancellationTokenOnDestroy());
                        if (!balances.OwnsSession(generation)) return;
                        if (!watched) { Say("광고를 끝까지 보면 받을 수 있어요"); return; }
                    }
                    string day = daily ? product.CatalogDay : "";
                    if (balances.Spend.Enabled)
                    {
                        string queued = balances.Spend.Buy(product.ShopId, product.CatalogQuote, day);
                        granted = queued == "queued";
                        Say(queued switch
                        {
                            "queued" => "",
                            "offer_changed" => "새 상품 조건을 확인해 주세요.",
                            "insufficient_balance" => "재화가 부족해요.",
                            "purchase_limit" => "오늘 구매할 수 있는 횟수를 모두 사용했어요.",
                            _ => "지금은 구매할 수 없어요. 잠시 후 다시 시도해 주세요."
                        });
                    }
                    else
                    {
                        using var busy = AppPopups.Busy();
                        Say("구매 확인 중…");
                        string status = await EconomyGateway.BuyShopAsync(balances, product.ShopId, product.CatalogQuote, day);
                        if (!balances.OwnsSession(generation)) return;
                        granted = status == "committed";
                        if (status == "offer_changed")
                        {
                            Say("바뀐 상품 정보를 불러오는 중이에요…");
                            await Table.Shop.Catalog.InitializeAsync(refresh: true);
                            if (!balances.OwnsSession(generation)) return;
                        }
                        Say(status switch
                        {
                            "committed" => "",
                            "offer_changed" => Table.Shop.Catalog.IsReady ? "새 상품 조건을 확인해 주세요." : "상품 정보를 불러오지 못했어요.",
                            "insufficient_balance" => "재화가 부족해요",
                            "purchase_limit" => "오늘 구매할 수 있는 횟수를 모두 사용했어요.",
                            "account_not_ready" => "서버 재화를 불러오지 못했어요",
                            "previous_purchase_checked" => "이전 구매 확인을 마쳤어요. 새 상품을 다시 선택해 주세요.",
                            "previous_purchase_pending" => "이전 구매 결과를 아직 확인 중이에요.",
                            "client_update_required" => "앱을 업데이트한 뒤 다시 시도해 주세요.",
                            _ when EconomyGateway.IsClosed(status) => "지금은 구매할 수 없어요.",
                            _ => "구매 결과 확인 대기 · 같은 상품으로 다시 시도해 주세요"
                        });
                    }
                }
                catch (Exception)
                {
                    if (balances.OwnsSession(generation)) Say("구매 결과를 확인하지 못했어요. 다시 시도해 주세요.");
                }
                finally { _buying = false; if (this != null) Refresh(); }
                if (granted && this != null) await ShowRewardAsync(product, settings);
                return;
            }
            _buying = true; Refresh();
            Say("구매 확인 중…");
            bool localGranted = false;
            var localBusy = AppPopups.Busy();
            try
            {
                bool success;
                if (section == ShopSection.Gold || section == ShopSection.Essence)
                {
                    var category = section == ShopSection.Gold ? ShopCategory.Gold : ShopCategory.Essence;
                    var item = Table.Shop.Catalog.Products(category).FirstOrDefault(p => p.Item.ShopID == product.ShopId);
                    success = item != null && Player.PlayerData.TryPurchaseShopItem(item.Item, "exchange", repeatable: true);
                    if (success)
                    {
                        success = await Player.PlayerData.TrySaveAsync();
                        _purchaseUncertain = !success;
                    }
                }
                else if (section == ShopSection.Daily && product.CostCurrency == CurrencyType.Ad)
                {
                    // Remove-ads owners get the reward without watching; the daily limit still applies.
                    if (!Player.PlayerData.HasRemoveAds)
                    {
                        int generation = Player.PlayerData.SessionGeneration;
                        Say("광고 불러오는 중…");
                        // The reward is granted only after the SDK reports an earned reward.
                        bool watched = await ShopAds.ShowAsync(settings.RewardedAdUnitIdAndroid, this.GetCancellationTokenOnDestroy());
                        if (!Player.PlayerData.IsReady || !Player.PlayerData.OwnsSession(generation)) return;
                        if (!watched) { Say("광고를 끝까지 보면 받을 수 있어요"); return; }
                    }
                    success = await Player.Shop.Daily.BuyItem(product.ShopId);
                }
                else if (section == ShopSection.Daily) success = await Player.Shop.Daily.BuyItem(product.ShopId);
                else success = false;
                bool uncertain = _purchaseUncertain || section == ShopSection.Daily && !Player.Shop.Daily.IsReady;
                localGranted = success;
                Say(success ? "" : uncertain ? "구매 결과를 확인해야 합니다. 재접속해 주세요." : "구매하지 못했어요. 잔액을 확인해 주세요.");
            }
            catch (Exception error)
            {
                Debug.LogWarning("Shop purchase failed: " + error.GetType().Name);
                Say("구매 결과를 확인해야 합니다. 재접속해 주세요.");
            }
            finally { _buying = false; localBusy.Dispose(); if (this != null) Refresh(); }
            if (localGranted && this != null) await ShowRewardAsync(product, settings);
        }

        // 새 결제 직전에 서버 스냅샷을 다시 받아 서버 구매 횟수로 한도를 판정한다.
        private async UniTask<bool> PackageAvailableOnServerAsync(string storeId, int generation)
        {
            var balances = Player.PlayerData;
            _buying = true;
            Refresh();
            bool fresh;
            try { fresh = await EconomyGateway.RefreshSnapshotAsync(balances); }
            finally { _buying = false; }
            if (this == null || !balances.OwnsSession(generation)) return false;
            if (!fresh || balances.Spend.HoldSnapshot || EconomyGateway.PackageImportPending) { Say("구매 내역을 확인하지 못했어요. 잠시 후 다시 시도해 주세요."); return false; }
            var package = System.Linq.Enumerable.FirstOrDefault(Table.Shop.Catalog.Products(ShopCategory.Package), p => p.StoreId == storeId);
            if (package == null) { Say("준비 중이에요"); return false; }
            string period = null;
            if (package.LimitPeriod == "Weekly")
            {
                if (!ServerClock.IsSynced) { Say("상점 날짜를 확인 중이에요."); return false; }
                period = IAPManager.PackagePeriodKey();
            }
            if (balances.ServerPackageCount(storeId, period) >= package.Limit) { Say("이미 구매한 패키지예요."); return false; }
            return true;
        }

        // 현금 결제 지급이 확정되면 그 상품 슬롯의 아이콘·수량으로 보상 팝업을 띄운다.
        private void ShowPaidReward(string storeId)
        {
            if (this == null || page == null) return;
            foreach (var section in page.sections)
                foreach (var slot in section.Slots)
                    if (slot.product != null && slot.product.StoreId == storeId)
                    {
                        ShowRewardAsync(slot.product, settings).Forget();
                        return;
                    }
        }

        private static async UniTask ShowRewardAsync(ShopProductViewData product, ShopCatalogSettings settings)
        {
            var rewards = new System.Collections.Generic.List<(Sprite Icon, int Amount)>();
            // 차트 상품의 Rewards는 기본 보상을 첫 항목으로 포함한다. 비어 있을 때만 Amount를 쓰고, 첫 항목 아이콘은 상품 티어 아트를 쓴다.
            if (product.Rewards.Count == 0 && AppPopups.Amount(product.Amount) > 0) rewards.Add((product.Icon, AppPopups.Amount(product.Amount)));
            for (int i = 0; i < product.Rewards.Count; i++)
                if (AppPopups.Amount(product.Rewards[i].Amount) > 0)
                    rewards.Add((i == 0 ? product.Icon : product.Rewards[i].Icon, AppPopups.Amount(product.Rewards[i].Amount)));
            // 구매가 확정되면 바로 상단 재화 칸으로 날아가고(팝업 위에 그린다), 보상 팝업은 함께 띄운다(2026-12-09 요청).
            if (settings != null)
            {
                var flights = new System.Collections.Generic.List<BattleRewardHandoff.Entry>();
                if (product.Rewards.Count == 0) AddFlight(flights, settings, product.RewardCurrency, AppPopups.Amount(product.Amount));
                for (int i = 0; i < product.Rewards.Count; i++)
                    AddFlight(flights, settings, product.Rewards[i].Currency ?? (i == 0 ? product.RewardCurrency : null),
                        AppPopups.Amount(product.Rewards[i].Amount));
                LobbyRewardFlight.Play(flights);
            }
            await AppPopups.ShowRewardsAsync(rewards);
        }

        private static void AddFlight(System.Collections.Generic.List<BattleRewardHandoff.Entry> flights, ShopCatalogSettings settings,
            CurrencyType? currency, int amount)
        {
            BattleRewardHandoff.Target? target = currency switch
            {
                CurrencyType.Gold => BattleRewardHandoff.Target.Gold,
                CurrencyType.Diamond => BattleRewardHandoff.Target.Diamond,
                CurrencyType.Essence => BattleRewardHandoff.Target.Essence,
                _ => null
            };
            if (target != null && amount > 0) flights.Add(new BattleRewardHandoff.Entry(target.Value, settings.FlyIcon(currency.Value), amount));
        }
    }
}
