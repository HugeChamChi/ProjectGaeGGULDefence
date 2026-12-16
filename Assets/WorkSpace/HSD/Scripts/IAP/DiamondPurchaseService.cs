using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GaeGGUL.IAP
{
    public sealed class DiamondPurchaseService
    {
// The current SDK embeds the Function auth key. GGD_SERVER_IAP is set only by the server purchase build menus.
#if GGD_SERVER_IAP && UNITY_ANDROID && !UNITY_EDITOR
        internal static readonly bool ServerEnabled = true;
#else
        internal static readonly bool ServerEnabled = false;
#endif
        // DEV와 LIVE는 같은 뒤끝 프로젝트라 펑션 이름으로 나눈다. 차트 환경(ChartEnvironment)과 같은 조건이다.
#if UNITY_EDITOR || DEVELOPMENT_BUILD || INTERNAL_TEST_BUILD
        private const string ServerFunction = "GgdGooglePurchase";
#else
        private const string ServerFunction = "GgdGooglePurchaseLive";
#endif
        private const int ReceiptVersion = 2;
        private readonly PlayerDataController _balances;
        private readonly Func<string, string, UniTask<bool>> _verify;
        private bool _busy;
        public DiamondPurchaseService(PlayerDataController balances, Func<string, string, UniTask<bool>> verify = null)
        { _balances = balances; _verify = verify ?? ((_, _) => UniTask.FromResult(false)); }

        public static string AccountHash(string account)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(account))).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Check the store, product, purchase state and purchasing game account before verification.</summary>
        public static string GoogleReceiptId(string receipt, string storeProductId, string transactionId, string accountHash, string packageName)
        {
            var unified = JObject.Parse(receipt);
            if ((string)unified["Store"] != "GooglePlay" || string.IsNullOrEmpty(transactionId)
                || (string)unified["TransactionID"] != transactionId) throw new FormatException("Unexpected store transaction.");
            var payload = JObject.Parse((string)unified["Payload"] ?? "");
            var purchase = JObject.Parse((string)payload["json"] ?? "");
            string token = (string)purchase["purchaseToken"];
            if (string.IsNullOrWhiteSpace(token) || (string)purchase["productId"] != storeProductId
                || (string)purchase["packageName"] != packageName
                || (transactionId != token && (string)purchase["orderId"] != transactionId)
                || (int?)purchase["purchaseState"] != 0 || ((int?)purchase["quantity"] ?? 1) != 1
                || string.IsNullOrEmpty(accountHash)
                || (string)(purchase["obfuscatedExternalAccountId"] ?? purchase["obfuscatedAccountId"]) != accountHash)
                throw new FormatException("Receipt does not match this product or account.");
            return "GooglePlay:" + AccountHash(token);
        }

        /// <summary>Confirm the store order only when true is returned. Failed writes retain the durable local grant.</summary>
        public async UniTask<bool> FulfillAsync(string id, string productId, int amount, string receipt)
        {
            if (_busy || !_balances.IsReady || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(productId) || amount <= 0) return false;
            _busy = true;
            var snapshot = _balances.Data;
            try
            {
                var previous = snapshot.DiamondPurchases?.Find(value => value.Id == id);
                if (previous != null)
                {
                    if (previous.ProductId != productId) return false;
                }
                else
                {
                    if (snapshot.Diamond < 0 || snapshot.Diamond > int.MaxValue - amount) return false;
                    if (!await _verify(receipt, productId) || !_balances.IsReady || !ReferenceEquals(snapshot, _balances.Data)) return false;
                    if (!_balances.TryApplyDiamondPurchase(new DiamondPurchaseReceipt { Id = id, ProductId = productId, Diamond = amount })) return false;
                }
                bool saved = await _balances.TrySaveAsync();
                // A save started before our mutation may finish first. Require our revision to be clean as well.
                if (saved && _balances.IsDirty) saved = await _balances.TrySaveAsync();
                return saved && !_balances.IsDirty && _balances.IsReady && ReferenceEquals(snapshot, _balances.Data);
            }
            finally { _busy = false; }
        }

        /// <summary>Same contract as <see cref="FulfillAsync"/> for multi-currency packages.</summary>
        public async UniTask<bool> FulfillPackageAsync(string id, string productId, PackagePayout payout, string period, string receipt)
        {
            if (_busy || !_balances.IsReady || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(productId) || payout == null || payout.Diamond <= 0) return false;
            _busy = true;
            var snapshot = _balances.Data;
            try
            {
                var previous = snapshot.DiamondPurchases?.Find(value => value.Id == id);
                if (previous != null)
                {
                    if (previous.ProductId != productId) return false;
                }
                else
                {
                    if (!await _verify(receipt, productId) || !_balances.IsReady || !ReferenceEquals(snapshot, _balances.Data)) return false;
                    if (!_balances.TryApplyPackagePurchase(new DiamondPurchaseReceipt
                        { Id = id, ProductId = productId, Diamond = payout.Diamond, Gold = payout.Gold, Essence = payout.Essence, Period = period })) return false;
                }
                // TryApplyPackagePurchase replaces the data snapshot; compare against the current one from here.
                snapshot = _balances.Data;
                bool saved = await _balances.TrySaveAsync();
                if (saved && _balances.IsDirty) saved = await _balances.TrySaveAsync();
                return saved && !_balances.IsDirty && _balances.IsReady && ReferenceEquals(snapshot, _balances.Data);
            }
            finally { _busy = false; }
        }

        /// <summary>Records the non-consumable "remove ads" receipt. Confirm the store order only when true is returned.</summary>
        public async UniTask<bool> FulfillRemoveAdsAsync(string id, string receipt)
        {
            if (_busy || !_balances.IsReady || string.IsNullOrWhiteSpace(id)) return false;
            _busy = true;
            var snapshot = _balances.Data;
            try
            {
                var previous = snapshot.DiamondPurchases?.Find(value => value.Id == id);
                if (previous != null)
                {
                    if (!RemoveAdsIap.IsRemoveAds(previous.ProductId)) return false;
                }
                else if (!_balances.HasRemoveAds)
                {
                    if (!await _verify(receipt, RemoveAdsIap.ProductId) || !_balances.IsReady || !ReferenceEquals(snapshot, _balances.Data)) return false;
                    if (!_balances.TryApplyRemoveAdsPurchase(id)) return false;
                }
                snapshot = _balances.Data;
                bool saved = await _balances.TrySaveAsync();
                if (saved && _balances.IsDirty) saved = await _balances.TrySaveAsync();
                return saved && !_balances.IsDirty && _balances.IsReady && ReferenceEquals(snapshot, _balances.Data);
            }
            finally { _busy = false; }
        }

        internal static async UniTask<bool> IsServerReadyAsync()
        {
            if (!ServerEnabled) return false;
            var request = new Param();
            request.Add("operation", "status");
            request.Add("receiptVersion", ReceiptVersion);
            var result = await InvokeServerAsync(request);
            return (string)result?["status"] == "ready" && (int?)result["receiptVersion"] == ReceiptVersion;
        }

        internal UniTask<bool> FulfillOnServerAsync(string id, string productId, string receipt, double pendingAt, bool recovered)
        {
            if (!ServerEnabled) return UniTask.FromResult(false);
            var request = new Param();
            request.Add("operation", "grant");
            request.Add("receiptVersion", ReceiptVersion);
            request.Add("productId", productId);
            request.Add("receipt", receipt);
            if (EconomyGateway.Enabled) return FulfillProtectedReceiptAsync(request, id, productId, pendingAt, recovered);
            return _balances.ApplyServerPurchaseAsync(id, productId, async () =>
            {
                var result = await InvokeServerAsync(request);
                return (string)result?["status"] == "granted" && (string)result?["receiptId"] == id
                    && (string)result?["productId"] == productId;
            });
        }

        private async UniTask<bool> FulfillProtectedReceiptAsync(Param request, string id, string productId, double pendingAt, bool recovered)
        {
            int generation = _balances.SessionGeneration;
            double grantStartedAt = Time.realtimeSinceStartupAsDouble;
            var result = await InvokeServerAsync(request);
            LastGrantStatus = result == null ? "no_response: " + LastInvokeError : (string)result["status"] ?? "no_status";
            double grantFinishedAt = Time.realtimeSinceStartupAsDouble;
            bool applyingWallet = false;
            bool walletApplied = false;
            try
            {
                applyingWallet = (string)result?["status"] == "granted" && (string)result["receiptId"] == id
                    && (string)result["productId"] == productId && !string.IsNullOrEmpty((string)result["operationId"]);
                walletApplied = applyingWallet && _balances.ApplyCashEconomySnapshot(generation, result["snapshot"] as JObject);
                return walletApplied;
            }
            finally
            {
                double finishedAt = Time.realtimeSinceStartupAsDouble;
                string source = recovered ? "recovery" : "play_callback";
                string walletMs = applyingWallet ? ((finishedAt - grantFinishedAt) * 1000).ToString("F0") : "skipped";
                Debug.Log($"[IAPTiming] source={source} pending_to_grant_ms={(grantStartedAt - pendingAt) * 1000:F0} "
                    + $"grant_roundtrip_ms={(grantFinishedAt - grantStartedAt) * 1000:F0} wallet_apply_ms={walletMs} "
                    + $"total_ms={(finishedAt - pendingAt) * 1000:F0} grant_payload_received={result != null} wallet_applied={walletApplied}");
            }
        }

        /// <summary>같은 Play 계정이 보유한 광고 제거를 지금 계정에 복구한다(서버 경제 전용).</summary>
        internal async UniTask<bool> RestoreRemoveAdsAsync(string receipt)
        {
            if (!EconomyGateway.Enabled || string.IsNullOrEmpty(receipt)) return false;
            int generation = _balances.SessionGeneration;
            var request = new Param();
            request.Add("operation", "restore_remove_ads");
            request.Add("receiptVersion", ReceiptVersion);
            request.Add("receipt", receipt);
            var result = await InvokeServerAsync(request);
            LastGrantStatus = result == null ? "no_response: " + LastInvokeError : (string)result["status"] ?? "no_status";
            return (string)result?["status"] == "restored" && _balances.ApplyCashEconomySnapshot(generation, result["snapshot"] as JObject);
        }

        /// <summary>마지막 결제 지급 응답(진단용): 서버 status 또는 호출 실패 사유.</summary>
        internal static string LastGrantStatus { get; private set; }
        /// <summary>마지막 펑션 호출 실패 사유(진단용).</summary>
        internal static string LastInvokeError { get; private set; }

        /// <param name="timeoutSeconds">응답을 기다리는 한도. 지나면 늦게 온 응답은 버리고 null을 돌려준다.</param>
        internal static async UniTask<JObject> InvokeServerAsync(Param request, int timeoutSeconds = 15)
        {
            if (!Backend.IsLogin) { LastInvokeError = "not_logged_in"; return null; }
            string owner = Backend.UserInDate;
            var done = new UniTaskCompletionSource<BackendReturnObject>();
            using var timeout = new CancellationTokenSource();
            using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(timeoutSeconds), DelayType.Realtime);
            try
            {
                Backend.BFunc.InvokeFunction(ServerFunction, request, result => done.TrySetResult(result));
                var response = await done.Task.AttachExternalCancellation(timeout.Token);
                Player.ReportInitializationProgress(); // 로그인 중 밀린 정산이 여러 건이어도 응답이 오는 동안에는 시간 초과로 보지 않는다.
                if (!response.IsSuccess() || owner != Backend.UserInDate)
                {
                    LastInvokeError = response.IsSuccess() ? "owner_changed" : response.GetStatusCode() + " " + response.GetErrorCode() + " " + response.GetMessage();
                    return null;
                }
                // 뒤끝펑션은 반환 객체를 JSON 문자열로 감싸 {"result":"{...}"}로 보낸다.
                var result = JObject.Parse(response.GetReturnValuetoJSON().ToJson())["result"];
                return result?.Type == JTokenType.String ? JObject.Parse((string)result) : result as JObject;
            }
            catch (Exception error)
            {
                LastInvokeError = error is OperationCanceledException ? "timeout_" + timeoutSeconds + "s" : error.GetType().Name;
                // A timed out function may still have written the grant. The account reload reconciles it.
                return null;
            }
        }
    }
}
