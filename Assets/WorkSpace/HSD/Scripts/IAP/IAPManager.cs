using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Purchasing;
using UnityEngine.UI;

namespace GaeGGUL.IAP
{
    public class IAPManager : MonoBehaviour
    {
        [SerializeField] private TextMeshProUGUI statusText;
        [SerializeField] private TextMeshProUGUI diamondText;
        [SerializeField] private TextMeshProUGUI logText;
        [SerializeField] private Transform productListContent;
        [SerializeField] private Button productButtonTemplate;
        [SerializeField] private Button restoreButton;

        private StoreController _store;
        private readonly Dictionary<string, int> _diamondPayouts = new();
        private readonly Dictionary<string, PackagePayout> _packagePayouts = new();
        /// <summary>What the store grants for a package (catalog payouts), for display consistency checks.</summary>
        public bool TryGetPackagePayout(string productId, out PackagePayout payout) => _packagePayouts.TryGetValue(productId, out payout);
        private bool _sellsRemoveAds;
        private bool Sells(string productId) => _diamondPayouts.ContainsKey(productId) || _packagePayouts.ContainsKey(productId)
            || (_sellsRemoveAds && RemoveAdsIap.IsRemoveAds(productId));
        private readonly List<(Button Button, string ProductId)> _spawnedButtons = new();
        private DiamondPurchaseService _purchases;
        private string _owner;
        private int _accountGeneration;
        private bool _busy;
        private readonly Dictionary<string, (PendingOrder Order, bool PayoutApplied)> _pending = new();
        private readonly Dictionary<string, float> _confirming = new();
        private float _recoveryUntil;
        private float _nextPendingRecovery;
        private bool _connected;
        private bool _productsFetched;
        private bool _purchasesLoaded;
        private bool _paymentReady;
        private bool _checkingPayment;
        private float _nextPaymentCheck;
        public bool PaymentReady => _purchasesLoaded && _paymentReady
            && (EditorFakeStore || Time.realtimeSinceStartup < _paymentReadyUntil);
        private float _paymentReadyUntil;
        public bool HasPendingPurchases => _pending.Count != 0;
        public bool HasUnconfirmedPayout => _pending.Values.Any(purchase => !purchase.PayoutApplied);
        // 지급까지 끝나고 Play 확정만 남은 주문은 막지 않는다(그 사이 재구매는 Play가 거절한다).
        private bool HasPendingProduct(string productId) => _pending.Values.Any(purchase => !purchase.PayoutApplied
            && purchase.Order.CartOrdered.Items().Any(item => item.Product.definition.id == productId));
        public bool IsCheckingPayout => _busyProcessing;
        private bool IsPurchaseBusy => _busy || IsCheckingPayout;
        public bool CanRecoverPurchases => _connected && IsCurrentAccount() && !IsPurchaseBusy && Time.realtimeSinceStartup >= _recoveryUntil;
        public event Action ProductsChanged;
        /// <summary>A purchase made in this session was granted for the first time (product ID). Recovered purchases do not raise it.</summary>
        public event Action<string> PayoutGranted;
        /// <summary>상점이 가격 자리에 보여 줄 상태의 문구 키.</summary>
        public string ListingStatus { get; private set; } = "iap_status_waiting_init";
        private string _listingDetails = "IAP 초기화를 기다리고 있습니다.";
        private float _listingStarted;

        private void SetListingStatus(string status, string details)
        {
            ListingStatus = status; _listingDetails = details; _listingStarted = Time.realtimeSinceStartup;
            ProductsChanged?.Invoke();
        }

        public string GetListingDiagnostics()
        {
            var missing = _diamondPayouts.Keys.Where(id =>
            {
                var product = _store?.GetProductById(id);
                return product == null || string.IsNullOrEmpty(product.metadata.localizedPriceString);
            }).ToArray();
            if (_connected && _diamondPayouts.Count > 0 && missing.Length == 0) return "";
            string waiting = ListingStatus == "iap_status_connecting" || ListingStatus == "iap_status_fetching_prices"
                ? $" · {(int)(Time.realtimeSinceStartup - _listingStarted)}초 경과" : "";
            return $"Google Play: {L10n.Get(ListingStatus)}{waiting}\n{_listingDetails}\n패키지: {Application.identifier}" +
                (missing.Length == 0 ? "" : "\n가격 미수신: " + string.Join(", ", missing));
        }

        public string GetMissingPriceLabel(string productId)
        {
            if (!_connected || _store == null || _diamondPayouts.Count == 0) return L10n.Get(ListingStatus);
            if (ListingStatus == "iap_status_fetching_prices") return L10n.Get(ListingStatus);
            return _store.GetProductById(productId) == null ? L10n.Get("iap_label_no_product") : L10n.Get("iap_label_no_price");
        }

        /// <summary>Read-only listing for the shared shop page. Never connects or starts a purchase.</summary>
        public bool TryGetProductListing(string productId, out string price, out bool available)
        {
            price = null; available = false;
            if (!_connected || _store == null || !Sells(productId)) return false;
            var product = _store.GetProductById(productId);
            if (product == null || string.IsNullOrEmpty(product.metadata.localizedPriceString)) return false;
            price = product.metadata.localizedPriceString;
            available = PaymentReady && IsCurrentAccount() && product.availableToPurchase && !IsPurchaseBusy;
            return true;
        }

#if UNITY_EDITOR
        /// <summary>
        /// Editor only: Unity IAP's fake store (purchase dialog, "$0.01" prices) stands in for Google Play so
        /// package, diamond and remove-ads grants can be checked on the DEV_ test account. Receipts are not verified.
        /// </summary>
        private static bool EditorFakeStore => Application.isEditor;
#else
        private static bool EditorFakeStore => false;
#endif

        private void Awake()
        {
            productButtonTemplate?.gameObject.SetActive(false);
            restoreButton?.onClick.AddListener(OnRestoreClicked);
            if (!EditorFakeStore && (Application.platform != RuntimePlatform.Android || Application.isEditor))
            {
                SetListingStatus("iap_status_device_only", "에디터 또는 Android 이외 환경에서는 Google Play 연결을 실행하지 않습니다.");
                SetStatus("Google Play 기기 테스트 필요");
                return;
            }
            if (!Player.PlayerData.IsReady) { SetListingStatus("iap_status_waiting_login", "계정·재화 초기화가 완료되지 않아 스토어 연결을 시작하지 않았습니다."); SetStatus("로그인과 재화 조회 후 이용 가능"); return; }
            try { InitializeStore(); }
            catch (Exception error)
            {
                SetListingStatus("iap_status_init_failed", error.GetType().Name + ": " + error.Message);
                Debug.LogWarning("[IAPManager] " + _listingDetails);
            }
        }

        private void InitializeStore()
        {
            _owner = BackEnd.Backend.UserInDate;
            _rejectedRestores.Clear();
            _accountGeneration = Player.PlayerData.SessionGeneration;
            _paymentReady = EditorFakeStore;
            _purchases = EditorFakeStore
                ? new DiamondPurchaseService(Player.PlayerData, (_, _) => UniTask.FromResult(true))
                : new DiamondPurchaseService(Player.PlayerData);

            _store = UnityIAPServices.StoreController();
            _store.ProcessPendingOrdersOnPurchasesFetched(false);
            _store.GooglePlayStoreExtendedService?.SetObfuscatedAccountId(DiamondPurchaseService.AccountHash(_owner));

            _store.OnStoreConnected += OnStoreConnected;
            _store.OnStoreDisconnected += OnStoreDisconnected;
            _store.OnProductsFetched += OnProductsFetched;
            _store.OnProductsFetchFailed += OnProductsFetchFailed;
            _store.OnPurchasePending += OnPurchasePending;
            _store.OnPurchaseConfirmed += OnPurchaseConfirmed;
            _store.OnPurchaseFailed += OnPurchaseFailed;
            _store.OnPurchaseDeferred += OnPurchaseDeferred;
            _store.OnPurchasesFetched += OnPurchasesFetched;
            _store.OnPurchasesFetchFailed += OnPurchasesFetchFailed;

            RefreshDiamondText();
            SetStatus("Connecting...");
            SetListingStatus("iap_status_connecting", "Google Play Billing 연결 응답 대기");
            Log("스토어 연결 시도...");
            ConnectStoreAsync(this.GetCancellationTokenOnDestroy()).Forget();
        }

        /// <summary>Connects the store; the result arrives through OnStoreConnected/OnStoreDisconnected.</summary>
        private async UniTaskVoid ConnectStoreAsync(CancellationToken token)
        {
            try { await _store.Connect().AsUniTask().AttachExternalCancellation(token); }
            catch (OperationCanceledException) { }
            catch (Exception error) { SetListingStatus("iap_status_connect_failed", error.GetType().Name + ": " + error.Message); SetStatus("스토어 연결 실패"); }
        }

        private void OnStoreConnected()
        {
            _connected = true;
            SetStatus("Connected");
            Log("스토어 연결 성공");

            try
            {
                var catalog = ProductCatalog.LoadDefaultCatalog();
                var definitions = DiamondIapCatalog.Build(catalog, GooglePlay.Name, out var amounts);
                _diamondPayouts.Clear();
                foreach (var entry in amounts) _diamondPayouts.Add(entry.Key, entry.Value);
                definitions.AddRange(PackageIapCatalog.Build(catalog, GooglePlay.Name, out var packages));
                _packagePayouts.Clear();
                foreach (var entry in packages) _packagePayouts.Add(entry.Key, entry.Value);
                var removeAds = catalog.allProducts.FirstOrDefault(p => RemoveAdsIap.IsRemoveAds(p.id));
                _sellsRemoveAds = removeAds != null;
                if (_sellsRemoveAds)
                {
                    if (removeAds.type != ProductType.NonConsumable) throw new InvalidOperationException("remove_ads must be non-consumable.");
                    definitions.Add(new ProductDefinition(removeAds.id, removeAds.GetStoreID(GooglePlay.Name) ?? removeAds.id, ProductType.NonConsumable));
                }
                SetListingStatus("iap_status_fetching_prices", "연결 성공 · Google Play 상품/현지 가격 응답 대기");
                _store.FetchProducts(definitions);
            }
            catch (Exception error) { SetListingStatus("iap_status_config_error", error.GetType().Name + ": " + error.Message); SetStatus("상품 설정 확인 필요"); Debug.LogWarning(error.Message); }
        }

        private void OnStoreDisconnected(StoreConnectionFailureDescription failure)
        {
            _connected = false;
            _productsFetched = false;
            _purchasesLoaded = false;
            _recoveryUntil = 0;
            _paymentReady = EditorFakeStore;
            SetListingStatus("iap_status_connect_failed", $"SDK 오류: {failure.Message}\n재시도 가능: {failure.IsRetryable}");
            RefreshButtons();
            SetStatus("Disconnected");
            Log($"스토어 연결 실패: {failure.Message}");
        }

        private void OnProductsFetched(List<Product> products)
        {
            if (ListingStatus != "iap_status_fetch_failed") SetListingStatus("iap_status_received", $"상품 {products.Count}개 응답 수신");
            Log($"상품 {products.Count}개 로드 완료");
            BuildProductButtons(products);
            _productsFetched = true;
            CheckPaymentAvailability();
        }

        public void CheckPaymentAvailability()
        {
            if (_productsFetched && !_purchasesLoaded) TryRecoverPurchases();
            if (DiamondPurchaseService.ServerEnabled && _purchasesLoaded && HasPendingPurchases
                && Time.realtimeSinceStartup >= _nextPendingRecovery && TryRecoverPurchases())
                _nextPendingRecovery = Time.realtimeSinceStartup + 45f;
            if (!EditorFakeStore && DiamondPurchaseService.ServerEnabled && _connected && !_checkingPayment
                && Time.realtimeSinceStartup >= _nextPaymentCheck)
                CheckPaymentAvailabilityAsync().Forget();
        }

        private async UniTaskVoid CheckPaymentAvailabilityAsync()
        {
            _checkingPayment = true;
            // 결제 서버 준비 확인은 5분마다(비용 규칙 R2). 결과는 6분 유효해 확인 사이에 버튼이 꺼지지 않는다.
            // 준비 안 됨(일시 지연 포함)이면 1분 뒤 다시 확인한다. 상점이 열려 있을 때만 호출된다.
            _nextPaymentCheck = Time.realtimeSinceStartup + 300f;
            try
            {
                bool ready = await DiamondPurchaseService.IsServerReadyAsync();
                if (!ready) _nextPaymentCheck = Time.realtimeSinceStartup + 60f;
                if (_connected && IsCurrentAccount())
                {
                    _paymentReady = ready;
                    _paymentReadyUntil = Time.realtimeSinceStartup + 360f;
                    RefreshButtons();
                }
            }
            finally { _checkingPayment = false; }
        }

        private void OnProductsFetchFailed(ProductFetchFailed failure)
        {
            SetListingStatus("iap_status_fetch_failed", "SDK 오류: " + failure.FailureReason + "\n실패 ID: " +
                string.Join(", ", failure.FailedFetchProducts.Select(p => p.id)));
            Log($"상품 로드 실패: {failure.FailureReason}");
        }

        private void BuildProductButtons(List<Product> products)
        {
            if (productButtonTemplate == null || productListContent == null) { RefreshButtons(); return; }
            foreach (var entry in _spawnedButtons)
            {
                if (entry.Button != null) Destroy(entry.Button.gameObject);
            }
            _spawnedButtons.Clear();

            foreach (var product in products)
            {
                var button = Instantiate(productButtonTemplate, productListContent);
                button.gameObject.SetActive(true);

                var label = button.GetComponentInChildren<TextMeshProUGUI>();
                if (label != null) label.text = _diamondPayouts.TryGetValue(product.definition.id, out int dia)
                    ? $"다이아 {dia:N0}개 - {product.metadata.localizedPriceString}" : $"{product.definition.id} - {product.metadata.localizedPriceString}";

                string productId = product.definition.id;
                button.onClick.AddListener(() => PurchaseProduct(productId));

                _spawnedButtons.Add((button, productId));
            }
            RefreshButtons();
        }

        public void PurchaseProduct(string productId) => PurchaseProductAsync(productId).Forget();

        private async UniTaskVoid PurchaseProductAsync(string productId)
        {
            if (!_connected || !PaymentReady || _store == null || !IsCurrentAccount() || IsPurchaseBusy || !Sells(productId)) return;
            // 미확정 주문이 있는 상품은 새 결제창 대신 그 주문의 지급을 다시 확인한다(Play도 중복 결제를 막는다).
            if (HasPendingProduct(productId))
            {
                TryRecoverPurchases();
                if (!AppPopups.IsShowing) await AppPopups.AlertAsync(L10n.Get("iap_checking_title"), L10n.Get("iap_checking_previous"));
                return;
            }
            var product = _store.GetProductById(productId);
            if (product == null || !product.availableToPurchase)
            {
                Log($"구매 실패: 상품을 찾을 수 없음 ({productId})");
                return;
            }

            _busy = true; RefreshButtons();
            var spend = Player.PlayerData.Spend;
            if (spend.Enabled)
            {
                string status = await spend.FlushAsync();
                if (status != "committed" || !_connected || !PaymentReady || !IsCurrentAccount()
                    || IsCheckingPayout || HasPendingProduct(productId))
                {
                    if (!IsCheckingPayout) _busy = false;
                    if (!IsCurrentAccount()) return;
                    RefreshButtons();
                    if (status != "committed" && !spend.NeedsReload)
                    {
                        SetStatus("재화 사용 확인 대기");
                        if (!AppPopups.IsShowing)
                            await AppPopups.AlertAsync(L10n.Get("iap_pending_title"), L10n.Get("iap_spend_unconfirmed"));
                    }
                    return;
                }
            }
            Log($"구매 시작: {productId}");
            GameLog.Send("iap_flow", new Param { { "product", productId }, { "step", "start" }, { "reason", "" } });
            try { _store.PurchaseProduct(product); }
            catch (Exception) { _busy = false; RefreshButtons(); SetStatus("구매 요청 실패"); }
        }

        private void OnPurchasePending(PendingOrder order)
        {
            HandlePendingAsync(order, recovered: false).Forget();
        }

        private async UniTaskVoid HandlePendingAsync(PendingOrder order, bool recovered)
        {
            double pendingAt = Time.realtimeSinceStartupAsDouble;
            while (_busyProcessing && OwnsStoreSession()) await UniTask.Yield();
            if (!IsCurrentAccount()) return;
            _busyProcessing = true; _busy = true;
            // 결제창이 닫힌 뒤 서버 지급까지 몇 초 걸린다. 그동안 화면을 막고 버퍼링을 보여 준다.
            IDisposable waiting = null;
            string grantedProduct = null;
            try
            {
                waiting = recovered ? null : AppPopups.Busy();
                RefreshButtons();
                var items = order?.CartOrdered?.Items().ToArray();
                if (items == null || items.Length != 1 || items[0].Quantity != 1) throw new InvalidOperationException("Unexpected purchase cart.");
                var product = items[0].Product;
                bool isPackage = _packagePayouts.TryGetValue(product.definition.id, out var package);
                bool isRemoveAds = _sellsRemoveAds && RemoveAdsIap.IsRemoveAds(product.definition.id);
                if (!isPackage && !isRemoveAds && !_diamondPayouts.ContainsKey(product.definition.id)) throw new InvalidOperationException("Unknown store product.");
                string id = EditorFakeStore
                    ? "Editor:" + order.Info.TransactionID
                    : DiamondPurchaseService.GoogleReceiptId(order.Info.Receipt, product.definition.storeSpecificId,
                        order.Info.TransactionID, DiamondPurchaseService.AccountHash(_owner), Application.identifier);
                if (_confirming.TryGetValue(id, out float until) && Time.realtimeSinceStartup < until) return;
                bool payoutPreviouslyApplied = _pending.TryGetValue(id, out var pending) && pending.PayoutApplied;
                _pending[id] = (order, payoutPreviouslyApplied);
                _nextPendingRecovery = Time.realtimeSinceStartup + 45f;
                SetStatus("지급 확인 중");
                // A paid order is always granted, even past a shop display limit; limits are enforced before purchase.
                bool alreadySaved = EditorFakeStore && !Player.PlayerData.IsDirty && Player.PlayerData.Data.DiamondPurchases.Exists(
                    receipt => receipt.Id == id && receipt.ProductId == product.definition.id);
                bool granted = alreadySaved || (!EditorFakeStore
                    ? DiamondPurchaseService.ServerEnabled && await _purchases.FulfillOnServerAsync(id, product.definition.id,
                        order.Info.Receipt, pendingAt, recovered)
                    : isRemoveAds
                    ? await _purchases.FulfillRemoveAdsAsync(id, order.Info.Receipt)
                    : isPackage
                    ? await _purchases.FulfillPackageAsync(id, product.definition.id, package, PackagePeriodKey(), order.Info.Receipt)
                    : await _purchases.FulfillAsync(id, product.definition.id, _diamondPayouts[product.definition.id], order.Info.Receipt));
                // 응답을 못 받았어도 서버는 지급을 끝냈을 수 있다. 버퍼링을 유지한 채 3초 뒤 한 번 더 확인한다(영수증마다 한 번만 지급돼 중복 지급은 없다).
                // 버퍼링을 닫으면 그 사이 상점을 떠나 보상 연출을 놓칠 수 있다.
                if (!granted && !recovered && !EditorFakeStore && EconomyGateway.Enabled && IsCurrentAccount()
                    && DiamondPurchaseService.LastGrantStatus is "retry" or "no_response: timeout_15s")
                {
                    await UniTask.Delay(TimeSpan.FromSeconds(3), DelayType.Realtime);
                    if (IsCurrentAccount())
                        granted = await _purchases.FulfillOnServerAsync(id, product.definition.id, order.Info.Receipt, pendingAt, recovered: true);
                }
                if (!granted || !IsCurrentAccount())
                {
                    SetStatus(payoutPreviouslyApplied ? "스토어 확인 대기 · 구매 복구로 재시도" : "지급 확인 대기 · 구매 복구로 재시도");
                    ShowPurchaseDiagnostic("지급 실패: " + (DiamondPurchaseService.LastGrantStatus ?? "server_disabled")
                        + (IsCurrentAccount() ? "" : " / account_changed"));
                    // 복구 경로(recovered)는 45초마다 다시 들어오므로 남기지 않는다(요금 규칙 R10).
                    if (!recovered)
                        GameLog.Send("iap_flow", new Param { { "product", product.definition.id }, { "step", "grant_fail" }, { "reason", granted ? "account_changed" : DiamondPurchaseService.LastGrantStatus ?? "server_disabled" } });
                    return;
                }
                if (_pending.ContainsKey(id)) _pending[id] = (order, true);
                if (!recovered && !payoutPreviouslyApplied && !alreadySaved) grantedProduct = product.definition.id;
                RefreshDiamondText();
                _confirming[id] = Time.realtimeSinceStartup + 20f;
                SetStatus("지급 저장 완료 · 스토어 확인 중");
                try { _store.ConfirmPurchase(order); }
                catch { _confirming.Remove(id); throw; }
            }
            catch (Exception error) { SetStatus("결제 확인 대기 · 구매 복구로 재시도"); ShowPurchaseDiagnostic("확인 오류: " + error.Message); }
            finally
            {
                _busyProcessing = false; _busy = false; waiting?.Dispose(); RefreshButtons();
                if (grantedProduct != null)
                {
                    GameLog.Send("iap_flow", new Param { { "product", grantedProduct }, { "step", "granted" }, { "reason", "" } });
                    PayoutGranted?.Invoke(grantedProduct);
                }
            }
        }
        private bool _busyProcessing;

        // Development 빌드에서만 지급 실패 사유를 띄운다(기기 로그 없이 원인 확인).
        private static void ShowPurchaseDiagnostic(string reason)
        {
            Debug.LogWarning("[IAPManager] " + reason);
            if (Debug.isDebugBuild && !AppPopups.IsShowing) AppPopups.AlertAsync("결제 진단", reason?.Replace(":", "\n").Replace(",", "\n")).Forget(); // 긴 사유가 한 줄로 잘리지 않게
        }

        /// <summary>Weekly period key stamped on package receipts ("주마다 1회").</summary>
        public static string PackagePeriodKey() => GaeGGUL.Shop.DailyShopManager.GetPeriodKey(ServerClock.UtcNow, weekly: true);

        private void OnPurchaseConfirmed(Order order)
        {
            var keys = _pending.Where(pair => pair.Value.Order.Info.TransactionID == order.Info.TransactionID)
                .Select(pair => pair.Key).ToArray();
            foreach (var key in keys) _confirming.Remove(key);
            switch (order)
            {
                case ConfirmedOrder confirmed:
                    foreach (var key in keys) _pending.Remove(key);
                    SetStatus("구매 확정 완료");
                    string id = confirmed.CartOrdered.Items().FirstOrDefault()?.Product.definition.id;
                    Log($"구매 확정: {id}");
                    break;
                case FailedOrder failed:
                    SetStatus("스토어 확인 대기 · 구매 복구로 재시도");
                    Log($"구매 확정 실패: {failed.FailureReason}");
                    break;
            }
            RefreshButtons();
        }

        private void OnPurchaseFailed(FailedOrder failedOrder)
        {
            _busy = false; RefreshButtons();
            SetStatus("구매 취소 또는 실패");
            GameLog.Send("iap_flow", new Param
            {
                { "product", failedOrder.CartOrdered.Items().FirstOrDefault()?.Product.definition.id ?? "" },
                { "step", "fail" }, { "reason", failedOrder.FailureReason.ToString() }
            });
            // Play가 이미 보유했다고 거절하면 보유 주문을 다시 받아 지금 계정에 복구한다.
            if (failedOrder.FailureReason == PurchaseFailureReason.DuplicateTransaction) TryRecoverPurchases();
        }

        private bool _restoringRemoveAds;
        // 서버가 확정 거절한 복구 영수증. 같은 세션에서 다시 보내지 않는다(요금 규칙).
        private readonly HashSet<string> _rejectedRestores = new();

        // 확정된 광고 제거 주문은 Play 계정 보유분이다. 지금 계정에 없으면 서버에 복구를 요청한다.
        private void RestoreOwnedRemoveAds(IEnumerable<ConfirmedOrder> confirmed)
        {
            if (!_sellsRemoveAds || _restoringRemoveAds || !EconomyGateway.Enabled || !Player.PlayerData.IsReady || Player.PlayerData.HasRemoveAds) return;
            var order = confirmed.FirstOrDefault(o => o.CartOrdered.Items().Any(item => RemoveAdsIap.IsRemoveAds(item.Product.definition.id)));
            if (order != null && !_rejectedRestores.Contains(order.Info.Receipt)) RestoreRemoveAdsAsync(order.Info.Receipt).Forget();
        }

        private async UniTaskVoid RestoreRemoveAdsAsync(string receipt)
        {
            _restoringRemoveAds = true;
            try
            {
                if (await _purchases.RestoreRemoveAdsAsync(receipt)) SetStatus("광고 제거 복구 완료");
                else
                {
                    string status = DiamondPurchaseService.LastGrantStatus ?? "";
                    // 응답 없음·일시 오류만 다음 조회에서 다시 시도한다.
                    if (!(status.StartsWith("no_response") || status is "retry" or "account_not_ready")) _rejectedRestores.Add(receipt);
                    ShowPurchaseDiagnostic("restore_remove_ads: " + status);
                }
            }
            finally { _restoringRemoveAds = false; if (this != null) RefreshButtons(); }
        }

        private void OnPurchaseDeferred(DeferredOrder deferredOrder)
        {
            Log("구매 보류됨 (승인 대기 중, 예: Ask-to-Buy)");
            _busy = false; RefreshButtons();
        }

        private void OnRestoreClicked() => TryRecoverPurchases();

        public bool TryRecoverPurchases()
        {
            if (!CanRecoverPurchases) return false;
            _recoveryUntil = Time.realtimeSinceStartup + 20f;
            try
            {
                _store.FetchPurchases();
                RefreshButtons();
                return true;
            }
            catch (Exception)
            {
                _recoveryUntil = 0;
                return false;
            }
        }

        private void OnPurchasesFetched(Orders orders)
        {
            _recoveryUntil = 0;
            if (!OwnsStoreSession()) return;
            _purchasesLoaded = true;
            foreach (var confirmed in orders.ConfirmedOrders) OnPurchaseConfirmed(confirmed);
            RestoreOwnedRemoveAds(orders.ConfirmedOrders);
            if (Player.PlayerData.IsReady)
            {
                var active = orders.PendingOrders.Select(order => order.Info.TransactionID)
                    .Concat(orders.DeferredOrders.Select(order => order.Info.TransactionID)).ToHashSet();
                // A consumed item can disappear from Play's active orders before its callback arrives.
                // 서버 경제는 로컬 영수증을 쓰지 않으므로 서버 지급 확인(PayoutApplied)으로 판단한다.
                foreach (var entry in _pending.ToArray())
                {
                    if (active.Contains(entry.Value.Order.Info.TransactionID)
                        || (_confirming.TryGetValue(entry.Key, out float until) && Time.realtimeSinceStartup < until)
                        || !(entry.Value.PayoutApplied || (!Player.PlayerData.IsDirty
                            && Player.PlayerData.Data.DiamondPurchases.Exists(receipt => receipt.Id == entry.Key)))) continue;
                    _pending.Remove(entry.Key);
                    _confirming.Remove(entry.Key);
                }
            }
            Log($"기존 구매 {orders.PendingOrders.Count}건 확인");
            foreach (var order in orders.PendingOrders) HandlePendingAsync(order, recovered: true).Forget();
            RefreshButtons();
        }

        private bool OwnsStoreSession() => this != null && !string.IsNullOrEmpty(_owner)
            && _owner == BackEnd.Backend.UserInDate
            && Player.PlayerData.OwnsSession(_accountGeneration);
        private bool IsCurrentAccount() => OwnsStoreSession() && Player.PlayerData.IsReady;

        private void RefreshButtons()
        {
            foreach (var entry in _spawnedButtons)
                if (entry.Button != null)
                    entry.Button.interactable = _connected && PaymentReady && IsCurrentAccount() && !IsPurchaseBusy;
            ProductsChanged?.Invoke();
        }

        private void OnDestroy()
        {
            restoreButton?.onClick.RemoveListener(OnRestoreClicked);
            if (_store == null) return;
            _store.OnStoreConnected -= OnStoreConnected;
            _store.OnStoreDisconnected -= OnStoreDisconnected;
            _store.OnProductsFetched -= OnProductsFetched;
            _store.OnProductsFetchFailed -= OnProductsFetchFailed;
            _store.OnPurchasePending -= OnPurchasePending;
            _store.OnPurchaseConfirmed -= OnPurchaseConfirmed;
            _store.OnPurchaseFailed -= OnPurchaseFailed;
            _store.OnPurchaseDeferred -= OnPurchaseDeferred;
            _store.OnPurchasesFetched -= OnPurchasesFetched;
            _store.OnPurchasesFetchFailed -= OnPurchasesFetchFailed;
        }

        private void OnPurchasesFetchFailed(PurchasesFetchFailureDescription failure)
        {
            _recoveryUntil = _purchasesLoaded ? 0 : Time.realtimeSinceStartup + 10f;
            RefreshButtons();
            Log("구매 내역 조회 실패");
        }

        private void RefreshDiamondText()
        {
            if (diamondText != null) diamondText.text = $"Diamond: {Player.PlayerData.Data.Diamond}";
        }

        private void SetStatus(string status)
        {
            if (statusText != null) statusText.text = $"Store: {status}";
        }

        private void Log(string message)
        {
            Debug.Log($"[IAPManager] {message}");
            if (logText != null) logText.text += message + "\n";
        }
    }
}
