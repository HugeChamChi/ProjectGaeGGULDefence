using System;
using System.Security.Cryptography;
using System.Text;
using BackendFunction;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Threading.Tasks;

// Google Play 영수증·지급 검사. 실행은 TestRunner가 단위별로 한다.
internal static class GooglePurchaseChecks
{
    internal static Task RunAsync()
    {
        const string owner = "qa-player";
        const string validDate = "2026-11-29T02:30:00.000Z";
        int passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            passed++;
        }

        using var signer = RSA.Create(2048);
        using var key = GoogleReceipt.ImportPublicKey(Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()));
        string ownerHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner))).ToLowerInvariant();
        var purchase = new JObject
        {
            ["packageName"] = "com.GaeGGUL", ["orderId"] = "fixture-order", ["productId"] = "diamond_100",
            ["purchaseToken"] = "fixture-token", ["purchaseState"] = 0, ["quantity"] = 1,
            ["obfuscatedAccountId"] = ownerHash, ["acknowledged"] = false,
            ["purchaseTime"] = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds()
        };

        string Wrap(string json, string signature, string transaction = "fixture-token") => new JObject
        {
            ["Store"] = "GooglePlay", ["TransactionID"] = transaction,
            ["Payload"] = new JObject { ["json"] = json, ["signature"] = signature }.ToString(Formatting.None)
        }.ToString(Formatting.None);
        string Sign(string json) => Convert.ToBase64String(signer.SignData(Encoding.UTF8.GetBytes(json),
            HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1));
        string Signed(JObject payload, string transaction = "fixture-token")
        {
            string json = payload.ToString(Formatting.None);
            return Wrap(json, Sign(json), transaction);
        }

        var receipt = GoogleReceipt.Read(Signed(purchase), owner, key);
        Check(receipt?.ProductId == "diamond_100" && receipt.Id.StartsWith("GooglePlay:") && !receipt.Acknowledged,
            "Valid IAP envelope returns signed product and stable receipt identity");
        Check(GoogleReceipt.Read(Signed(purchase, "fixture-order"), owner, key) == receipt, "Order ID aliases the same signed token");
        Check(GoogleReceipt.Read(Signed(purchase, "wrong-order"), owner, key) == null, "Wrong outer transaction rejected");
        Check(GoogleReceipt.Read(Signed(purchase), "other-user", key) == null, "Signed account binding rejects other users");

        var edited = (JObject)purchase.DeepClone();
        edited["productId"] = "diamond_500";
        Check(GoogleReceipt.Read(Wrap(edited.ToString(Formatting.None), Sign(purchase.ToString(Formatting.None))), owner, key) == null,
            "Signed product replacement rejected");
        edited = (JObject)purchase.DeepClone();
        edited["purchaseToken"] = "other-token";
        Check(GoogleReceipt.Read(Wrap(edited.ToString(Formatting.None), Sign(purchase.ToString(Formatting.None)), "other-token"), owner, key) == null,
            "Signed token replacement rejected");
        edited = (JObject)purchase.DeepClone();
        edited["quantity"] = 2;
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Signed multi-quantity rejected");
        edited["quantity"] = "1";
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Non-integer quantity rejected");
        edited.Remove("quantity");
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == receipt, "Single-quantity Billing format can omit quantity");
        edited["productIds"] = new JArray("diamond_100", "diamond_500");
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Multi-product replay rejected");
        edited["productIds"] = new JArray("diamond_100");
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == receipt, "Single productIds array accepted");
        edited.Remove("productIds");
        edited["products"] = new JArray(new JObject { ["productId"] = "diamond_100", ["quantity"] = 1 });
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == receipt, "Single products object line accepted");
        edited["products"] = new JArray(new JObject { ["productId"] = "diamond_500", ["quantity"] = 1 });
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Products object for another item rejected");
        edited["products"] = new JArray(new JObject { ["sku"] = "diamond_100" });
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Products object without productId rejected");
        edited["products"] = new JArray(new JObject { ["productId"] = "diamond_100", ["quantity"] = 2 });
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Products object multi-quantity rejected");
        edited["products"] = new JArray(new JObject { ["productId"] = "diamond_100" }, new JObject { ["productId"] = "diamond_100" });
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Multiple products object lines rejected");
        edited.Remove("products");
        edited["purchaseState"] = 4;
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Signed pending state rejected");
        edited["purchaseState"] = 0;
        edited["obfuscatedExternalAccountId"] = "different";
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Conflicting account IDs rejected");
        Check(GoogleReceipt.Read(Signed(edited), owner, key, out _, requireOwner: false) == null, "Restore still rejects conflicting account IDs");
        Check(GoogleReceipt.Read(Signed(purchase), "another-owner", key) == null, "Other game account receipt rejected for grants");
        Check(GoogleReceipt.Read(Signed(purchase), "another-owner", key, out _, requireOwner: false) == receipt, "Restore accepts same Play account receipt from another game account");
        Check(GoogleReceipt.Read(Signed(purchase), "another-owner", key, out _, requireOwner: false).AccountHash == GoogleReceipt.Hash(owner),
            "Restore keeps the buying game account hash so the buyer does not use a restore slot");
        edited.Remove("obfuscatedExternalAccountId");
        edited["acknowledged"] = true;
        Check(GoogleReceipt.Read(Signed(edited), owner, key)?.Acknowledged == true, "Acknowledged purchase is identified for reconciliation");
        edited["purchaseTime"] = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds();
        Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Future purchase time rejected");
        string duplicate = purchase.ToString(Formatting.None).Replace("\"quantity\":1", "\"quantity\":2,\"quantity\":1");
        Check(GoogleReceipt.Read(Wrap(duplicate, Sign(duplicate)), owner, key) == null, "Duplicate fields rejected");

        var verification = new IapPurchase
        {
            ReceiptId = receipt.Id, OrderHash = receipt.OrderHash, ProductId = receipt.ProductId,
            Owner = owner, VerificationNonce = "fixture-nonce", PurchaseState = "reserved"
        };
        Check(verification.Matches(receipt, owner) && !verification.Matches(receipt, "other-user")
            && !verification.Matches(receipt with { OrderHash = "other-order" }, owner)
            && !verification.Matches(receipt with { ProductId = "diamond_500" }, owner),
            "Reservation binds owner, product and order");
        var details = new JObject
        {
            ["ggdVerification"] = verification.VerificationNonce, ["ggdReceipt"] = verification.ReceiptId,
            ["ggdOrder"] = verification.OrderHash, ["ggdOwner"] = ownerHash,
            ["ggdEnvironment"] = "DEV", ["itemId"] = verification.ProductId
        };
        JObject Used(string detailJson) => JObject.Parse(new JObject
        {
            ["errorData"] = new JObject
            {
                ["receiptInfo"] = new JObject { ["inDate"] = validDate, ["details"] = detailJson }
            }
        }.ToString(Formatting.None));

        Check(BFunc.EvaluateVerification(verification, "DEV", true, "", JObject.Parse($@"{{""usedDate"":""{validDate}""}}")).Status == null,
            "Official success response accepted");
        Check(BFunc.EvaluateVerification(verification, "DEV", true, "", new JObject()).Status == "retry", "Incomplete success waits for recoverable proof");
        Check(BFunc.EvaluateVerification(verification, "DEV", false, "UsedReceipt", Used(details.ToString(Formatting.None))).Status == null,
            "Recovery after successful verification with a lost response");
        foreach (var field in details.Properties())
        {
            var mismatch = (JObject)details.DeepClone();
            mismatch[field.Name] = "wrong";
            Check(BFunc.EvaluateVerification(verification, "DEV", false, "UsedReceipt", Used(mismatch.ToString(Formatting.None))).Status == "review_required",
                "Mismatched UsedReceipt field rejected");
        }
        Check(BFunc.EvaluateVerification(verification, "DEV", false, "UsedReceipt", Used("old verification")).Status == "review_required",
            "Unbound UsedReceipt requires manual review");
        Check(BFunc.EvaluateVerification(verification, "DEV", false, "UsedReceipt", new JObject()).Status == "review_required",
            "Missing UsedReceipt details require manual review");
        Check(BFunc.EvaluateVerification(verification, "DEV", false, "AbnormalReceipt", null).Status == "invalid_purchase",
            "Cancellation or refund rejected before grant");
        Check(BFunc.EvaluateVerification(verification, "DEV", false, "BadParameterException", JObject.Parse(
            @"{""errorData"":{""errorType"":""PERMISSION_DENIED""}}")).Status == "play_permission_denied", "Permission failure distinguished");

        Check(BFunc.CheckGrant(new JArray(), receipt.Id, receipt.ProductId) == null, "No previous grant detected");
        var entry = new JObject { ["Id"] = receipt.Id, ["ProductId"] = receipt.ProductId };
        Check(BFunc.CheckGrant(new JArray(entry), receipt.Id, receipt.ProductId) == "granted", "Existing matching grant is idempotent");
        Check(BFunc.CheckGrant(new JArray(entry), receipt.Id, "other-product") == "account_data_conflict", "Existing grant product conflict");
        Check(BFunc.CheckGrant(new JArray(entry, entry.DeepClone()), receipt.Id, receipt.ProductId) == "account_data_conflict",
            "Duplicate existing grants require review");
        Check(BFunc.EvaluateVerification(verification, "LIVE", false, "UsedReceipt", Used(details.ToString(Formatting.None))).Status
            == "review_required", "A verification recorded for another environment is not reused");
        string payload = IapPurchase.SerializeGrantPayload(500, 20000, 60, false);
        Check(IapPurchase.TryParseGrantPayload(payload, out int diamond, out int gold, out int essence, out bool removeAds)
            && (diamond, gold, essence, removeAds) == (500, 20000, 60, false), "Reserved grant payload round-trips");
        Check(IapPurchase.TryParseGrantPayload(IapPurchase.SerializeGrantPayload(0, 0, 0, true), out _, out _, out _, out removeAds) && removeAds,
            "Remove-ads entitlement survives the reservation");
        foreach (string bad in new[] { "", "{}", "not json", @"{""diamond"":-1,""gold"":0,""essence"":0,""removeAds"":false}",
            @"{""diamond"":1,""diamond"":2,""gold"":0,""essence"":0,""removeAds"":false}",
            @"{""diamond"":""1"",""gold"":0,""essence"":0,""removeAds"":false}",
            @"{""diamond"":2147483648,""gold"":0,""essence"":0,""removeAds"":false}",
            @"{""diamond"":1,""gold"":0,""essence"":0,""removeAds"":""false""}" })
            Check(!IapPurchase.TryParseGrantPayload(bad, out _, out _, out _, out _), "Malformed grant payload requires review: " + bad);
        Check(BFunc.FindPayout("diamond_100") == new BFunc.Payout(100, 0, 0), "Server catalog diamond reward");
        Check(BFunc.FindPayout("diamond_550") == new BFunc.Payout(550, 0, 0), "Server catalog 550 diamond reward");
        Check(BFunc.FindPayout("diamond_1200") == new BFunc.Payout(1200, 0, 0), "Server catalog 1200 diamond reward");
        Check(BFunc.FindPayout("diamond_6500") == new BFunc.Payout(6500, 0, 0), "Server catalog 6500 diamond reward");
        Check(BFunc.FindPayout("package_first_adventure") == new BFunc.Payout(500, 20000, 60), "Server catalog first adventure package");
        Check(BFunc.FindPayout("package_weekly_growth") == new BFunc.Payout(300, 100000, 30), "Server catalog weekly growth package");
        Check(BFunc.FindPayout("remove_ads") == new BFunc.Payout(0, 0, 0), "Remove ads is an entitlement with no currency");
        Check(BFunc.FindPayout("unknown-sku") == null, "Unlisted SKU has no payout");

        Console.WriteLine($"PASS {passed} Google Play purchase checks");
        return Task.CompletedTask;
    }
}
