using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace GaeGGUL.IAP
{
    public sealed class DiamondPurchaseService
    {
// The current SDK embeds the Function auth key. Enable only in controlled Android tests.
#if GGD_SERVER_IAP && UNITY_ANDROID && !UNITY_EDITOR && (DEVELOPMENT_BUILD || INTERNAL_TEST_BUILD)
        internal const bool ServerEnabled = true;
#else
        internal const bool ServerEnabled = false;
#endif
        private const string ServerFunction = "GgdGooglePurchaseDev";
        private readonly PlayerDataController _balances;
        private readonly Func<string, string, UniTask<bool>> _verify;
        private bool _busy;
        public DiamondPurchaseService(PlayerDataController balances, Func<string, string, UniTask<bool>> verify = null)
        { _balances = balances; _verify = verify ?? VerifyGoogleAsync; }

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

        private static async UniTask<bool> VerifyGoogleAsync(string receipt, string productId)
        {
            if (!Backend.IsLogin) return false;
            string owner = Backend.UserInDate;
            var done = new UniTaskCompletionSource<BackendReturnObject>();
            Backend.Receipt.IsValidateGooglePurchase(receipt, "Diamond:" + productId, false, response => done.TrySetResult(response));
            using var timeout = new CancellationTokenSource();
            using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(15), DelayType.Realtime);
            var result = await done.Task.AttachExternalCancellation(timeout.Token);
            // UsedReceipt without a matching durable grant is ambiguous; never manufacture a reward or confirm it.
            return owner == Backend.UserInDate && result.IsSuccess();
        }

        internal static async UniTask<bool> IsServerReadyAsync()
        {
            if (!ServerEnabled) return false;
            var request = new Param(); request.Add("operation", "status");
            var result = await InvokeServerAsync(request);
            return (string)result?["status"] == "ready";
        }

        internal UniTask<bool> FulfillOnServerAsync(string id, string productId, string receipt)
        {
            var unified = JObject.Parse(receipt);
            var payload = JObject.Parse((string)unified["Payload"]);
            var purchase = JObject.Parse((string)payload["json"]);
            var request = new Param();
            request.Add("operation", "grant");
            request.Add("productId", productId);
            request.Add("purchaseToken", (string)purchase["purchaseToken"]);
            return _balances.ApplyServerPurchaseAsync(id, productId, async () =>
            {
                var result = await InvokeServerAsync(request);
                return (string)result?["status"] == "granted" && (string)result?["receiptId"] == id
                    && (string)result?["productId"] == productId;
            });
        }

        private static async UniTask<JObject> InvokeServerAsync(Param request)
        {
            if (!Backend.IsLogin) return null;
            string owner = Backend.UserInDate;
            var done = new UniTaskCompletionSource<BackendReturnObject>();
            using var timeout = new CancellationTokenSource();
            using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(15), DelayType.Realtime);
            try
            {
                Backend.BFunc.InvokeFunction(ServerFunction, request, result => done.TrySetResult(result));
                var response = await done.Task.AttachExternalCancellation(timeout.Token);
                if (!response.IsSuccess() || owner != Backend.UserInDate) return null;
                return JObject.Parse(response.GetReturnValuetoJSON().ToJson())["result"] as JObject;
            }
            catch (Exception)
            {
                // A timed out function may still have written the grant. The account reload reconciles it.
                return null;
            }
        }
    }
}
