using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal sealed record GoogleReceipt(string Id, string OrderHash, string ProductId, bool Acknowledged, long PurchaseTimeMs)
{
    internal const string PackageName = "com.GaeGGUL";
    internal string PurchaseToken { get; private init; }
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

    internal static GoogleReceipt Read(string receipt, string owner, RSA key)
    {
        if (string.IsNullOrEmpty(receipt) || receipt.Length > 65536) return null;
        try
        {
            var unified = JObject.Parse(receipt, RejectDuplicates);
            if (String(unified, "Store") != "GooglePlay") return null;
            var payload = JObject.Parse(String(unified, "Payload") ?? "", RejectDuplicates);
            string json = String(payload, "json") ?? "";
            byte[] signature = Convert.FromBase64String(String(payload, "signature") ?? "");
            // Play Billing signs its original JSON. Unity IAP's GooglePlayValidator uses the same algorithm.
            if (!key.VerifyData(Encoding.UTF8.GetBytes(json), signature, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1)) return null;

            var purchase = JObject.Parse(json, RejectDuplicates);
            string token = String(purchase, "purchaseToken");
            string order = String(purchase, "orderId");
            string product = String(purchase, "productId");
            string transaction = String(unified, "TransactionID");
            string ownerHash = Hash(owner);
            string external = String(purchase, "obfuscatedExternalAccountId");
            string obfuscated = String(purchase, "obfuscatedAccountId");
            if (string.IsNullOrWhiteSpace(token) || token.Length > 2048 || string.IsNullOrWhiteSpace(order) || order.Length > 256
                || string.IsNullOrWhiteSpace(product) || product.Length > 120 || (transaction != token && transaction != order)
                || !MatchesSingleProduct(purchase["productIds"], product) || !MatchesSingleProduct(purchase["products"], product)
                || String(purchase, "packageName") != PackageName || !IsInteger(purchase["purchaseState"], 0)
                || (purchase.ContainsKey("quantity") && !IsInteger(purchase["quantity"], 1))
                || (external ?? obfuscated) != ownerHash || (external != null && obfuscated != null && external != obfuscated)
                || purchase["acknowledged"]?.Type != JTokenType.Boolean || purchase["purchaseTime"]?.Type != JTokenType.Integer)
                return null;
            long purchaseTime = (long)purchase["purchaseTime"];
            if (purchaseTime <= 0 || purchaseTime > DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds()) return null;
            return new GoogleReceipt("GooglePlay:" + Hash(token), Hash(order), product, (bool)purchase["acknowledged"], purchaseTime)
                { PurchaseToken = token };
        }
        catch (Exception error) when (error is JsonException or FormatException or CryptographicException or OverflowException)
        {
            return null;
        }
    }

    private static string String(JObject data, string name) => data[name]?.Type == JTokenType.String ? (string)data[name] : null;
    private static bool MatchesSingleProduct(JToken value, string product) => value == null
        || (value is JArray ids && ids.Count == 1 && ids[0].Type == JTokenType.String && (string)ids[0] == product);
    private static bool IsInteger(JToken value, int expected) => value?.Type == JTokenType.Integer && JToken.DeepEquals(value, new JValue(expected));
    internal static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}
