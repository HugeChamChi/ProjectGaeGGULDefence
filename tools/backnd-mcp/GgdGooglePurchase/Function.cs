using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Lambda.Core;
using BackEnd;
using BACKND.Database;
using BACKND.Database.Exceptions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace BackendFunction;

[Table("GooglePurchaseVerification", TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class GooglePurchaseVerification : BaseModel
{
    [PrimaryKey, Column]
    public string ReceiptId { get; set; }
    [Column]
    public string OrderHash { get; set; }
    [Column]
    public string Owner { get; set; }
    [Column]
    public string Environment { get; set; }
    [Column]
    public string ProductId { get; set; }
    [Column]
    public string VerificationNonce { get; set; }
    [Column]
    public string VerifiedAt { get; set; }
    [Column]
    public int Diamond { get; set; }
    [Column]
    public int Gold { get; set; }
    [Column]
    public int Essence { get; set; }

    internal bool Matches(GoogleReceipt receipt, string owner, string environment) =>
        ReceiptId == receipt.Id && OrderHash == receipt.OrderHash && ProductId == receipt.ProductId
        && Owner == owner && Environment == environment;
}

public class BFunc
{
    private const string PlayerTable = "PlayerData";
    private const int ReceiptVersion = 2;

    public Stream Function(Stream stream, ILambdaContext context)
    {
        try
        {
            Backend.Initialize(ref stream);
            var result = RunAsync().GetAwaiter().GetResult();
            string status = (string)result["status"];
            if (status is "review_required" or "account_data_conflict" or "play_permission_denied")
                LogPurchaseError(context, status);
            return Backend.StringToStream(result.ToString(Formatting.None));
        }
        catch (Exception)
        {
            // Request data, receipt tokens and signing credentials must stay out of logs and replies.
            context?.Logger?.LogLine("Google IAP: unhandled_failure");
            return Backend.StringToStream("{\"status\":\"retry\"}");
        }
    }

    private static void LogPurchaseError(ILambdaContext context, string status)
    {
        context?.Logger?.LogLine("Google IAP: " + status);
        try
        {
            var log = new Param();
            log.Add("status", status);
            Backend.GameLog.InsertLogV2("GooglePurchaseError", log);
        }
        catch (Exception)
        {
            // Log delivery does not change the purchase outcome.
        }
    }

    private static async Task<JObject> RunAsync()
    {
        using var runtimeStream = typeof(BFunc).Assembly.GetManifestResourceStream("PurchaseRuntime.json");
        if (runtimeStream == null) return Status("not_configured");
        using var runtimeReader = new StreamReader(runtimeStream);
        var runtime = JObject.Parse(runtimeReader.ReadToEnd());
        string environment = (string)runtime["environment"];
        if (!Guid.TryParse((string)runtime["databaseId"], out Guid database) || (environment != "DEV" && environment != "LIVE"))
            return Status("not_configured");

        var user = Backend.BMember.GetUserInfoV2();
        if (!user.IsSuccess()) return Status("account_required");
        string owner = user.GetReturnValuetoJSON()["row"]["inDate"]?.ToString();
        if (string.IsNullOrEmpty(owner)) return Status("account_required");

        if (environment == "DEV" && string.IsNullOrWhiteSpace((string)runtime["testAccountInDate"]))
            return Status("not_configured");
        if (environment == "DEV" && !string.Equals((string)runtime["testAccountInDate"], owner, StringComparison.Ordinal))
            return Status("account_not_allowed");

        var request = JObject.Parse(Backend.Content.ToJson());
        var db = new Client(database.ToString());
        var economy = new EconomyService(new BackndEconomyStore(db));
        string operation = (string)request["operation"];
        if (operation is "economy_snapshot" or "buy_exchange" or "buy_daily")
        {
            if (environment != "DEV") return Status("live_disabled");
            if ((int?)request["economyVersion"] != 1) return Status("client_update_required");
            if (operation != "economy_snapshot") return await ShopExchange.BuyAsync(economy, owner, request, operation == "buy_daily");
            return await EconomyAccountOpening.SnapshotAsync(economy, db, owner);
        }
        if ((int?)request["receiptVersion"] != ReceiptVersion) return Status("client_update_required");
        string publicKey = (string)runtime["googlePlayPublicKey"];
        if (string.IsNullOrWhiteSpace(publicKey)) return Status("not_configured");
        using var rsa = GoogleReceipt.ImportPublicKey(publicKey);
        if (operation is "status" or "grant")
            return Status(environment == "DEV" ? "purchase_activation_blocked" : "live_disabled");
        bool playQa = operation == "qa_play_grant";
        bool qa = operation is "qa_status" or "qa_grant" || playQa;
        if (qa && environment != "DEV") return Status("live_disabled");
        if (playQa && Environment.GetEnvironmentVariable("GGD_ENABLE_PLAY_ORDER_QA") != "1")
            return Status("purchase_activation_blocked");
        DateTimeOffset qaCutover = default;
        if (qa && !DateTimeOffset.TryParseExact((string)runtime["qaPurchasesFromUtc"], "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out qaCutover)) return Status("not_configured");
        if (operation == "qa_status")
        {
            await FindVerification(db, "schema-probe");
            await economy.ReadStateAsync(owner);
            await economy.ReadOperationAsync("schema-probe");
            await economy.ReadPackageCountAsync("schema-probe");
            await FindGrant(db, "schema-probe");
            await db.From<EconomyOpeningBalance>().Where(x => x.Owner == owner).FirstOrDefault();
            await db.From<EconomyImportedPurchase>().Where(x => x.ReceiptId == "schema-probe").FirstOrDefault();
            return new JObject { ["status"] = "qa_ready", ["receiptVersion"] = ReceiptVersion };
        }
        if (operation != "qa_grant" && !playQa) return Status("invalid_request");

        string rawReceipt = (string)request["receipt"];
        var receipt = GoogleReceipt.Read(rawReceipt, owner, rsa);
        if (receipt == null) return Status("invalid_purchase");
        string productId = (string)request["productId"];
        if (productId != receipt.ProductId) return Status("invalid_purchase");
        string receiptId = receipt.Id;
        if (await db.From<EconomyImportedPurchase>().Where(x => x.ReceiptId == receiptId).FirstOrDefault() != null)
            return Status("review_required");
        using var playBudget = playQa ? new CancellationTokenSource(TimeSpan.FromSeconds(5)) : null;
        GooglePlayOrders play = null;
        GooglePlayOrders.Order order = null;
        if (playQa)
        {
            play = GooglePlayOrders.ForDev(playBudget.Token);
            var (lookupStatus, latest) = await play.GetAsync(receipt, owner);
            if (lookupStatus != null) return Status(lookupStatus);
            order = latest;
        }
        var verification = await FindVerification(db, receiptId);
        if (verification != null && !verification.Matches(receipt, owner, environment)) return Status("review_required");

        var storedGrant = await FindGrant(db, receiptId);
        if (storedGrant != null)
        {
            if (!storedGrant.Matches(receipt, owner, environment)) return Status("review_required");
            var storedOperation = await economy.ReadOperationAsync(storedGrant.OperationKey);
            if (storedOperation == null) return Status("review_required");
            var replay = await economy.ReplayAsync(storedOperation, owner, "google_purchase", PurchaseInput(storedGrant));
            return playQa ? await FinishPlayQaAsync(economy, play, order, replay, storedGrant, receipt, owner)
                : FormatQaGrant(replay, receiptId, productId);
        }
        if (order?.Voided == true) return Status("purchase_voided");
        if (order?.Acknowledged == true || order?.Consumed == true) return Status("review_required");
        if (receipt.Acknowledged || receipt.PurchaseTimeMs < qaCutover.ToUnixTimeMilliseconds()) return Status("review_required");
        if (await economy.ReadStateAsync(owner) == null) return Status("account_not_ready");
        var row = ReadPlayer(out string readFailure);
        if (row == null) return Status(readFailure);
        string previousGrant = CheckGrant(ReadArray(row, "DiamondPurchases"), receiptId, productId);
        if (previousGrant != null) return Status("review_required");
        if (verification == null)
        {
            var payout = FindPayout(receipt.ProductId);
            if (payout == null) return Status("unknown_product");
            verification = await ReserveVerification(db, receipt, owner, environment, payout);
            if (verification == null) return Status("retry");
            if (!verification.Matches(receipt, owner, environment)) return Status("review_required");
        }

        var param = new ReceiptParam("google", rawReceipt)
            .AddDetail("ggdVerification", verification.VerificationNonce)
            .AddDetail("ggdReceipt", receiptId)
            .AddDetail("ggdOrder", verification.OrderHash)
            .AddDetail("ggdOwner", GoogleReceipt.Hash(verification.Owner))
            .AddDetail("ggdEnvironment", verification.Environment)
            .AddDetailItemId(verification.ProductId);
        var validated = Backend.Receipt.ValidateReceipt(param);
        string errorCode = validated.GetErrorCode();
        JObject body = validated.IsSuccess() || errorCode is "UsedReceipt" or "BadParameterException"
            ? JObject.Parse(validated.GetReturnValuetoJSON().ToJson()) : null;
        var (status, verifiedAt) = EvaluateVerification(verification, validated.IsSuccess(), errorCode, body);
        if (status != null) return Status(status);
        if (string.IsNullOrEmpty(verification.VerifiedAt))
        {
            var saved = await db.From<GooglePurchaseVerification>().Where(x => x.ReceiptId == receiptId)
                .Set(x => x.VerifiedAt, verifiedAt).Update();
            if (saved.AffectedRows != 1 && string.IsNullOrEmpty((await FindVerification(db, receiptId))?.VerifiedAt))
                return Status("retry");
        }

        string period = "";
        PackagePurchaseLimit packageLimit = null;
        if (productId.StartsWith("package_", StringComparison.Ordinal))
        {
            var payout = new Payout(verification.Diamond, verification.Gold, verification.Essence);
            var (packageStatus, offer) = ShopExchange.FindPackageOffer(productId, payout);
            if (packageStatus != null) return Status(packageStatus);
            period = offer.PeriodKey(order?.CompletedAt ?? DateTimeOffset.FromUnixTimeMilliseconds(receipt.PurchaseTimeMs));
            packageLimit = new PackagePurchaseLimit(ShopExchange.PackageCountKey(owner, productId, period), offer.Limit);
        }
        var grant = GooglePurchaseGrant.Create(verification, period);
        var plan = new EconomyPlan(grant.OperationKey, "google_purchase", PurchaseInput(grant), verification.Diamond,
            verification.Gold, verification.Essence, grant.ProductId == "remove_ads", Purchase: grant, PackageLimit: packageLimit);
        var committed = await economy.CommitAsync(owner, plan);
        return playQa ? await FinishPlayQaAsync(economy, play, order, committed, grant, receipt, owner)
            : FormatQaGrant(committed, receiptId, productId);
    }

    private static async Task<JObject> FinishPlayQaAsync(EconomyService economy, GooglePlayOrders play, GooglePlayOrders.Order order,
        JObject committed, GooglePurchaseGrant grant, GoogleReceipt receipt, string owner)
    {
        if ((string)committed["status"] != "committed") return committed;
        string status = await play.FinalizeAsync(receipt, owner, order);
        if (status != "purchase_voided")
        {
            var response = FormatQaGrant(committed, grant.ReceiptId, grant.ProductId);
            response["playStatus"] = status;
            return response;
        }

        var plan = MakeRefundPlan(grant);
        if (plan == null) return Status("review_required");
        var refund = await economy.CommitAsync(owner, plan);
        return (string)refund["status"] switch
        {
            "committed" => new JObject { ["status"] = "qa_play_refunded", ["snapshot"] = refund["snapshot"] },
            "insufficient_balance" => Status("review_required"),
            _ => refund
        };
    }

    internal static EconomyPlan MakeRefundPlan(GooglePurchaseGrant grant)
    {
        if (grant.ProductId == "remove_ads" || grant.Diamond is < 1 or > int.MaxValue ||
            grant.Gold is < 0 or > int.MaxValue || grant.Essence is < 0 or > int.MaxValue) return null;
        return new EconomyPlan(EconomyService.HashParts("google_refund", grant.ReceiptId), "google_refund", PurchaseInput(grant),
            Diamond: -(int)grant.Diamond, Gold: -(int)grant.Gold, Essence: -(int)grant.Essence, Refund: true);
    }

    private static JObject ReadPlayer(out string failure)
    {
        var response = Backend.GameData.GetMyData(PlayerTable, new Where());
        failure = "retry";
        if (!response.IsSuccess()) return null;
        var rows = JArray.Parse(response.FlattenRows().ToJson());
        failure = "account_not_ready";
        return rows.Count == 1 ? rows[0] as JObject : null;
    }

    internal static string CheckGrant(JArray ledger, string receiptId, string productId)
    {
        var matches = ledger.OfType<JObject>().Where(entry => (string)entry["Id"] == receiptId).ToArray();
        if (matches.Length == 0) return null;
        return matches.Length == 1 && (string)matches[0]["ProductId"] == productId ? "granted" : "account_data_conflict";
    }

    private static Task<GooglePurchaseVerification> FindVerification(Client db, string receiptId) =>
        db.From<GooglePurchaseVerification>().Where(x => x.ReceiptId == receiptId).FirstOrDefault();

    private static Task<GooglePurchaseGrant> FindGrant(Client db, string receiptId) =>
        db.From<GooglePurchaseGrant>().Where(x => x.ReceiptId == receiptId).FirstOrDefault();

    private static string PurchaseInput(GooglePurchaseGrant grant) =>
        EconomyService.HashParts(grant.Environment, grant.ProductId, grant.ReceiptId, grant.OrderHash);

    private static JObject FormatQaGrant(JObject result, string receiptId, string productId)
    {
        if ((string)result["status"] != "committed") return result;
        result["status"] = "qa_granted";
        result["receiptId"] = receiptId;
        result["productId"] = productId;
        return result;
    }

    private static async Task<GooglePurchaseVerification> ReserveVerification(Client db, GoogleReceipt receipt,
        string owner, string environment, Payout payout)
    {
        var reservation = new GooglePurchaseVerification
        {
            ReceiptId = receipt.Id, OrderHash = receipt.OrderHash, Owner = owner, Environment = environment,
            ProductId = receipt.ProductId, VerificationNonce = Guid.NewGuid().ToString("N"), VerifiedAt = "",
            Diamond = payout.Diamond, Gold = payout.Gold, Essence = payout.Essence,
        };
        try
        {
            var inserted = await db.From<GooglePurchaseVerification>().Insert(reservation);
            if (inserted.AffectedRows == 1) return reservation;
        }
        catch (DatabaseException)
        {
            // A concurrent insert or an ambiguous response can leave the winning reservation in the database.
            var existing = await FindVerification(db, receipt.Id);
            if (existing == null) throw;
            return existing;
        }
        return await FindVerification(db, receipt.Id);
    }

    internal static (string Status, string VerifiedAt) EvaluateVerification(GooglePurchaseVerification verification,
        bool success, string errorCode, JObject body)
    {
        if (success)
        {
            string usedDate = (string)body?["usedDate"];
            return IsVerificationDate(usedDate) ? (null, usedDate) : ("retry", null);
        }
        if (errorCode == "UsedReceipt")
        {
            var info = body?["errorData"]?["receiptInfo"] as JObject;
            string usedDate = (string)info?["inDate"];
            if (!IsVerificationDate(usedDate) || info["details"]?.Type != JTokenType.String)
                return ("review_required", null);
            JObject details;
            try { details = JObject.Parse((string)info["details"]); }
            catch (JsonException) { return ("review_required", null); }

            // Details can be supplied by other BACKND callers. The server-only nonce ties them to our reservation.
            bool matches = (string)details["ggdVerification"] == verification.VerificationNonce
                && (string)details["ggdReceipt"] == verification.ReceiptId
                && (string)details["ggdOrder"] == verification.OrderHash
                && (string)details["ggdOwner"] == GoogleReceipt.Hash(verification.Owner)
                && (string)details["ggdEnvironment"] == verification.Environment
                && (string)details["itemId"] == verification.ProductId;
            return matches ? (null, usedDate) : ("review_required", null);
        }
        if (errorCode == "AbnormalReceipt") return ("invalid_purchase", null);
        return (string)body?["errorData"]?["errorType"] switch
        {
            "INVALID_TOKEN" => ("invalid_purchase", null),
            "PERMISSION_DENIED" => ("play_permission_denied", null),
            _ => ("retry", null)
        };
    }

    private static bool IsVerificationDate(string date) =>
        DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);

    private static JArray ReadArray(JObject row, string key) => JArray.Parse((string)row[key] ?? "[]");
    private static JObject Status(string status) => new() { ["status"] = status };

    internal sealed record Payout(int Diamond, int Gold, int Essence);

    internal static Payout FindPayout(string id)
    {
        using var source = typeof(BFunc).Assembly.GetManifestResourceStream("IapCatalog.json");
        using var reader = new StreamReader(source);
        var product = JObject.Parse(reader.ReadToEnd())["products"].OfType<JObject>().SingleOrDefault(p => (string)p["id"] == id);
        if (product == null) return null;

        // The catalog currently has no store-specific aliases. Reject an unsupported catalog rather than guess.
        if (product["storeIDs"] is not JArray storeIds || storeIds.Count != 0 ||
            product["payouts"] is not JArray payouts) return null;
        var amounts = new Dictionary<string, int>();
        foreach (var row in payouts.OfType<JObject>())
        {
            string kind = (string)row["st"];
            decimal amount = (decimal?)row["q"] ?? 0;
            if ((string)row["t"] != "Currency" || kind is not ("Diamond" or "Gold" or "Essence")
                || amount <= 0 || amount > int.MaxValue || decimal.Truncate(amount) != amount
                || !amounts.TryAdd(kind, (int)amount)) return null;
        }
        int diamonds = amounts.GetValueOrDefault("Diamond");
        bool removeAds = id == "remove_ads";
        if (removeAds ? payouts.Count != 0 || (int?)product["type"] != 1 : diamonds <= 0 || (int?)product["type"] != 0) return null;
        return new Payout(diamonds, amounts.GetValueOrDefault("Gold"), amounts.GetValueOrDefault("Essence"));
    }

}
