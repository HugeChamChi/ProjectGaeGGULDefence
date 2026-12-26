using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal sealed record GoogleReceipt(string Id, string OrderHash, string ProductId, bool Acknowledged, long PurchaseTimeMs)
{
    internal const string PackageName = "com.GaeGGUL";
    internal string PurchaseToken { get; private init; }
    /// <summary>결제 때 앱이 넣은 게임 계정 해시(obfuscatedExternalAccountId 또는 obfuscatedAccountId). 없으면 null.</summary>
    internal string AccountHash { get; private init; }
    private static readonly JsonLoadSettings RejectDuplicates = new() { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };

    internal static RSA ImportPublicKey(string key)
    {
        var rsa = RSA.Create();
        try
        {
            var bytes = Convert.FromBase64String(key);
            rsa.ImportSubjectPublicKeyInfo(bytes, out int read);
            if (read != bytes.Length || rsa.KeySize < 2048) throw new CryptographicException();
            return rsa;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    internal static GoogleReceipt Read(string receipt, string owner, RSA key) => Read(receipt, owner, key, out _);

    /// <summary>reason은 거절한 검사 이름(DEV 진단용). 통과하면 null.</summary>
    /// <summary>requireOwner=false는 광고 제거 구매 복구 전용: 다른 게임 계정이 산 같은 Play 계정 영수증도 받는다.</summary>
    internal static GoogleReceipt Read(string receipt, string owner, RSA key, out string reason, bool requireOwner = true)
    {
        reason = "size";
        if (string.IsNullOrEmpty(receipt) || receipt.Length > 65536) return null;
        try
        {
            var unified = JObject.Parse(receipt, RejectDuplicates);
            reason = "store";
            if (String(unified, "Store") != "GooglePlay") return null;
            var payload = JObject.Parse(String(unified, "Payload") ?? "", RejectDuplicates);
            string json = String(payload, "json") ?? "";
            byte[] signature = Convert.FromBase64String(String(payload, "signature") ?? "");
            // Play Billing signs its original JSON. Unity IAP's GooglePlayValidator uses the same algorithm.
            reason = "signature";
            if (!key.VerifyData(Encoding.UTF8.GetBytes(json), signature, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1)) return null;

            var purchase = JObject.Parse(json, RejectDuplicates);
            string token = String(purchase, "purchaseToken");
            string order = String(purchase, "orderId");
            string product = String(purchase, "productId");
            string transaction = String(unified, "TransactionID");
            string ownerHash = Hash(owner);
            string external = String(purchase, "obfuscatedExternalAccountId");
            string obfuscated = String(purchase, "obfuscatedAccountId");
            reason = string.IsNullOrWhiteSpace(token) || token.Length > 2048 ? "token"
                : string.IsNullOrWhiteSpace(order) || order.Length > 256 ? "order"
                : string.IsNullOrWhiteSpace(product) || product.Length > 120 ? "product"
                : transaction != token && transaction != order ? "transaction"
                : !MatchesSingleProduct(purchase["productIds"], product) ? "product_list:productIds:" + Shape(purchase["productIds"])
                : !MatchesSingleProduct(purchase["products"], product) ? "product_list:products:" + Shape(purchase["products"])
                : String(purchase, "packageName") != PackageName ? "package"
                : !IsInteger(purchase["purchaseState"], 0) ? "purchase_state"
                : purchase.ContainsKey("quantity") && !IsInteger(purchase["quantity"], 1) ? "quantity"
                : requireOwner && (external ?? obfuscated) != ownerHash ? (external ?? obfuscated) == null ? "owner_missing" : "owner"
                : external != null && obfuscated != null && external != obfuscated ? "owner_conflict"
                : purchase["acknowledged"]?.Type != JTokenType.Boolean ? "acknowledged"
                : purchase["purchaseTime"]?.Type != JTokenType.Integer ? "purchase_time" : null;
            if (reason != null) return null;
            long purchaseTime = (long)purchase["purchaseTime"];
            reason = "purchase_time";
            if (purchaseTime <= 0 || purchaseTime > DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds()) return null;
            reason = null;
            return new GoogleReceipt(ReceiptIdForToken(token), Hash(order), product, (bool)purchase["acknowledged"], purchaseTime)
                { PurchaseToken = token, AccountHash = external ?? obfuscated };
        }
        catch (Exception error) when (error is JsonException or FormatException or CryptographicException or OverflowException)
        {
            reason += "_parse";
            return null;
        }
    }

    private static string String(JObject data, string name) => data[name]?.Type == JTokenType.String ? (string)data[name] : null;
    private static bool MatchesSingleProduct(JToken value, string product) => value == null
        || (value is JArray ids && ids.Count == 1 && MatchesProductItem(ids[0], product));
    // 2026-12 Play가 products를 객체 배열로 보내기 시작했다(안쪽 키 productId·quantity는 추정, DEV keys= 진단으로 확인). 문자열 원소도 계속 받는다.
    private static bool MatchesProductItem(JToken item, string product) => item.Type == JTokenType.String
        ? (string)item == product
        : item is JObject line && String(line, "productId") == product && (!line.ContainsKey("quantity") || IsInteger(line["quantity"], 1));
    // DEV 거절 사유용 구조 요약(값은 넣지 않는다). 예: type=Array,count=1,itemType=Object,keys=productId|quantity
    private static string Shape(JToken value) => value is JArray ids
        ? $"type=Array,count={ids.Count},itemType={(ids.Count > 0 ? ids[0].Type.ToString() : "-")}"
            + (ids.Count > 0 && ids[0] is JObject line ? ",keys=" + string.Join("|", line.Properties().Select(p => p.Name)) : "")
        : "type=" + value.Type;
    private static bool IsInteger(JToken value, int expected) => value?.Type == JTokenType.Integer && JToken.DeepEquals(value, new JValue(expected));
    /// <summary>구매 토큰의 영수증 ID(iap_purchase 키). Google 무효 구매 목록 대조에도 같은 식을 쓴다.</summary>
    internal static string ReceiptIdForToken(string token) => "GooglePlay:" + Hash(token);

    internal static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}
