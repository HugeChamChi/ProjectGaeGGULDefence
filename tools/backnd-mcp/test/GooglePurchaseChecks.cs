using System;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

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
edited.Remove("productIds");
edited["purchaseState"] = 4;
Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Signed pending state rejected");
edited["purchaseState"] = 0;
edited["obfuscatedExternalAccountId"] = "different";
Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Conflicting account IDs rejected");
edited.Remove("obfuscatedExternalAccountId");
edited["acknowledged"] = true;
Check(GoogleReceipt.Read(Signed(edited), owner, key)?.Acknowledged == true, "Acknowledged purchase is identified for reconciliation");
edited["purchaseTime"] = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds();
Check(GoogleReceipt.Read(Signed(edited), owner, key) == null, "Future purchase time rejected");
string duplicate = purchase.ToString(Formatting.None).Replace("\"quantity\":1", "\"quantity\":2,\"quantity\":1");
Check(GoogleReceipt.Read(Wrap(duplicate, Sign(duplicate)), owner, key) == null, "Duplicate fields rejected");

var verification = new GooglePurchaseVerification
{
    ReceiptId = receipt.Id, OrderHash = receipt.OrderHash, ProductId = receipt.ProductId,
    Owner = owner, Environment = "DEV", VerificationNonce = "fixture-nonce"
};
Check(verification.Matches(receipt, owner, "DEV") && !verification.Matches(receipt, "other-user", "DEV")
    && !verification.Matches(receipt, owner, "LIVE") && !verification.Matches(receipt with { OrderHash = "other-order" }, owner, "DEV"),
    "Reservation binds owner, environment and order");
var details = new JObject
{
    ["ggdVerification"] = verification.VerificationNonce, ["ggdReceipt"] = verification.ReceiptId,
    ["ggdOrder"] = verification.OrderHash, ["ggdOwner"] = ownerHash,
    ["ggdEnvironment"] = verification.Environment, ["itemId"] = verification.ProductId
};
JObject Used(string detailJson) => JObject.Parse(new JObject
{
    ["errorData"] = new JObject
    {
        ["receiptInfo"] = new JObject { ["inDate"] = validDate, ["details"] = detailJson }
    }
}.ToString(Formatting.None));

Check(BFunc.EvaluateVerification(verification, true, "", JObject.Parse($@"{{""usedDate"":""{validDate}""}}")).Status == null,
    "Official success response accepted");
Check(BFunc.EvaluateVerification(verification, true, "", new JObject()).Status == "retry", "Incomplete success waits for recoverable proof");
Check(BFunc.EvaluateVerification(verification, false, "UsedReceipt", Used(details.ToString(Formatting.None))).Status == null,
    "Recovery after successful verification with a lost response");
foreach (var field in details.Properties())
{
    var mismatch = (JObject)details.DeepClone();
    mismatch[field.Name] = "wrong";
    Check(BFunc.EvaluateVerification(verification, false, "UsedReceipt", Used(mismatch.ToString(Formatting.None))).Status == "review_required",
        "Mismatched UsedReceipt field rejected");
}
Check(BFunc.EvaluateVerification(verification, false, "UsedReceipt", Used("old verification")).Status == "review_required",
    "Unbound UsedReceipt requires manual review");
Check(BFunc.EvaluateVerification(verification, false, "UsedReceipt", new JObject()).Status == "review_required",
    "Missing UsedReceipt details require manual review");
Check(BFunc.EvaluateVerification(verification, false, "AbnormalReceipt", null).Status == "invalid_purchase",
    "Cancellation or refund rejected before grant");
Check(BFunc.EvaluateVerification(verification, false, "BadParameterException", JObject.Parse(
    @"{""errorData"":{""errorType"":""PERMISSION_DENIED""}}")).Status == "play_permission_denied", "Permission failure distinguished");

Check(BFunc.CheckGrant(new JArray(), receipt.Id, receipt.ProductId) == null, "No previous grant detected");
var entry = new JObject { ["Id"] = receipt.Id, ["ProductId"] = receipt.ProductId };
Check(BFunc.CheckGrant(new JArray(entry), receipt.Id, receipt.ProductId) == "granted", "Existing matching grant is idempotent");
Check(BFunc.CheckGrant(new JArray(entry), receipt.Id, "other-product") == "account_data_conflict", "Existing grant product conflict");
Check(BFunc.CheckGrant(new JArray(entry, entry.DeepClone()), receipt.Id, receipt.ProductId) == "account_data_conflict",
    "Duplicate existing grants require review");
verification.Diamond = 100;
var grant = GooglePurchaseGrant.Create(verification);
Check(grant.Matches(receipt, owner, "DEV") && !grant.Matches(receipt, owner, "LIVE") && grant.Diamond == 100
    && grant.Period == "", "Grant identity and amount are copied from the verification row");
verification.ProductId = "package_fixture";
Check(GooglePurchaseGrant.Create(verification, "2026-11-23").Period == "2026-11-23"
    && GooglePurchaseGrant.Create(verification, "account").Period == "account", "Package grant retains the server-selected period");
Check(BFunc.FindPayout("diamond_100") == new BFunc.Payout(100, 0, 0), "Server catalog diamond reward");
Check(BFunc.FindPayout("diamond_550") == new BFunc.Payout(550, 0, 0), "Server catalog 550 diamond reward");
Check(BFunc.FindPayout("diamond_1200") == new BFunc.Payout(1200, 0, 0), "Server catalog 1200 diamond reward");
Check(BFunc.FindPayout("diamond_6500") == new BFunc.Payout(6500, 0, 0), "Server catalog 6500 diamond reward");
Check(BFunc.FindPayout("package_first_adventure") == new BFunc.Payout(500, 20000, 60), "Server catalog first adventure package");
Check(BFunc.FindPayout("package_weekly_growth") == new BFunc.Payout(300, 100000, 30), "Server catalog weekly growth package");
Check(BFunc.FindPayout("remove_ads") == new BFunc.Payout(0, 0, 0), "Remove ads is an entitlement with no currency");
Check(BFunc.FindPayout("unknown-sku") == null, "Unlisted SKU has no payout");

var playOrder = JObject.Parse("""
    {"orderId":"fixture-order", "purchaseStateContext":{"purchaseState":"PURCHASED"},
     "testPurchaseContext":{"fopType":"TEST"}, "purchaseCompletionTime":"2026-11-29T02:30:00.000Z",
     "acknowledgementState":"ACKNOWLEDGEMENT_STATE_PENDING", "productLineItem":[{"productId":"diamond_100",
     "productOfferDetails":{"quantity":1,"refundableQuantity":1,"consumptionState":"CONSUMPTION_STATE_YET_TO_BE_CONSUMED"}}]}
    """);
playOrder["obfuscatedExternalAccountId"] = ownerHash;
var offers = playOrder["productLineItem"][0]["productOfferDetails"];
Check(GooglePlayOrders.Read(playOrder, receipt, owner) is (null, { Voided: false, Consumed: false }),
    "A matching one-unit license test order can be settled");
Check(GooglePlayOrders.Read(playOrder, receipt, "another-owner").Status == "review_required", "Play account must match the login");
var realOrder = (JObject)playOrder.DeepClone();
realOrder.Remove("testPurchaseContext");
Check(GooglePlayOrders.Read(realOrder, receipt, owner).Status == "review_required", "Real Play orders cannot enter the QA flow");
offers["quantity"] = 2;
Check(GooglePlayOrders.Read(playOrder, receipt, owner).Status == "review_required", "Multi-quantity purchases require review");
offers["quantity"] = 1;
offers["refundableQuantity"] = 0;
Check(GooglePlayOrders.Read(playOrder, receipt, owner).Order.Voided, "Fully refunded purchased token is voided");
offers["refundableQuantity"] = 1;
playOrder["purchaseStateContext"]["purchaseState"] = "PENDING";
Check(GooglePlayOrders.Read(playOrder, receipt, owner).Status == "purchase_pending", "Pending Play orders cannot grant");
playOrder["purchaseStateContext"]["purchaseState"] = "CANCELLED";
Check(GooglePlayOrders.Read(playOrder, receipt, owner).Order.Voided, "Canceled orders are never finalized");
playOrder["purchaseStateContext"]["purchaseState"] = "PURCHASED";

var currentPlayOrder = GooglePlayOrders.Read(playOrder, receipt, owner).Order;
int requests = 0;
using var simulated = new HttpClient(new FakePublisher(request =>
{
    requests++;
    Check(request.Headers.Authorization?.Parameter == "local-fixture", "Play request uses server-provided credentials");
    if (request.Method == HttpMethod.Post)
    {
        Check(request.RequestUri.AbsolutePath.EndsWith(":consume"), "Consumable uses Play consume");
        offers["consumptionState"] = "CONSUMPTION_STATE_CONSUMED";
        throw new HttpRequestException("Simulated loss after consumption");
    }
    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(playOrder.ToString()) };
}));
var orders = new GooglePlayOrders(simulated, _ => Task.FromResult("local-fixture"));
Check(await orders.FinalizeAsync(receipt, owner, currentPlayOrder) == "qa_play_finalized" && requests == 2,
    "Lost consume response is resolved by reading the latest order state");
Check(await orders.FinalizeAsync(receipt, owner, GooglePlayOrders.Read(playOrder, receipt, owner).Order)
    == "qa_play_finalized" && requests == 2, "Finalized order skips duplicate consume");
using var ackHttp = new HttpClient(new FakePublisher(request =>
{
    Check(request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith(":acknowledge"),
        "Non-consumable uses Play acknowledgement");
    return new HttpResponseMessage(HttpStatusCode.NoContent);
}));
Check(await new GooglePlayOrders(ackHttp, _ => Task.FromResult("local-fixture")).FinalizeAsync(
    receipt with { ProductId = "remove_ads" }, owner, currentPlayOrder) == "qa_play_finalized", "Play acknowledgement succeeds");
Check(BFunc.MakeRefundPlan(grant)?.Diamond == -100, "Refund uses the durable grant amounts");
grant.ProductId = "remove_ads";
Check(BFunc.MakeRefundPlan(grant) == null, "Advertising entitlement refunds require review");
Console.WriteLine($"PASS {passed} Google Play purchase checks");
await EconomyChecks.RunAsync();

sealed class FakePublisher(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(send(request));
}
