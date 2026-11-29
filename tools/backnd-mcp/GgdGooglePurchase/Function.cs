using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Amazon.Lambda.Core;
using BackEnd;
using BACKND.Database;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.Json.JsonSerializer))]

namespace BackendFunction;

[Table("PurchaseSettings", TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class PurchaseSettings : BaseModel
{
    [PrimaryKey, Column]
    public string Id { get; set; }
    [Column]
    public string ServiceAccountEmail { get; set; }
    [Column]
    public string ServiceAccountPrivateKey { get; set; }
    [Column]
    public string TestAccountInDate { get; set; }
}

public class BFunc
{
    private const string PackageName = "com.GaeGGUL";
    private const string PlayerTable = "PlayerData";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    public Stream Function(Stream stream, ILambdaContext context)
    {
        try
        {
            Backend.Initialize(ref stream);
            return Backend.StringToStream(RunAsync().GetAwaiter().GetResult().ToString(Formatting.None));
        }
        catch (Exception)
        {
            // Request data, receipt tokens and signing credentials must stay out of logs and replies.
            return Backend.StringToStream("{\"status\":\"retry\"}");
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

        var db = new Client(database.ToString());
        var settings = await db.From<PurchaseSettings>().Where(x => x.Id == environment).FirstOrDefault();
        if (settings == null || string.IsNullOrWhiteSpace(settings.ServiceAccountEmail)
            || string.IsNullOrWhiteSpace(settings.ServiceAccountPrivateKey)) return Status("not_configured");
        if (environment == "DEV" && !string.Equals(settings.TestAccountInDate, owner, StringComparison.Ordinal))
            return Status("account_not_allowed");

        var request = JObject.Parse(Backend.Content.ToJson());
        string operation = (string)request["operation"];
        if (operation == "status")
        {
            string access = await GetAccessTokenAsync(settings);
            using var listing = await PlayGetAsync(access, "/oneTimeProducts/diamond_100");
            return Status(listing.IsSuccessStatusCode ? "ready" : "play_unavailable");
        }
        if (operation != "grant") return Status("invalid_request");

        string token = (string)request["purchaseToken"];
        string productId = (string)request["productId"];
        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048 || string.IsNullOrWhiteSpace(productId) || productId.Length > 120)
            return Status("invalid_request");
        var payout = FindPayout(productId);
        if (payout == null) return Status("unknown_product");

        var purchase = await ReadPurchaseAsync(token, settings);
        if (purchase == null) return Status("invalid_purchase");
        bool testPurchase = purchase["testPurchaseContext"] is JObject;
        if (testPurchase != (environment == "DEV")) return Status("wrong_environment");
        if (!JToken.DeepEquals(purchase["obfuscatedExternalAccountId"], new JValue(Hash(owner)))
            || (string)purchase["purchaseStateContext"]?["purchaseState"] != "PURCHASED"
            || purchase["productLineItem"] is not JArray lines || lines.Count != 1
            || (string)lines[0]["productId"] != payout.StoreId
            || (int?)lines[0]["productOfferDetails"]?["quantity"] != 1)
            return Status("invalid_purchase");

        string receiptId = "GooglePlay:" + Hash(token);
        var response = Backend.GameData.GetMyData(PlayerTable, new Where());
        if (!response.IsSuccess()) return Status("retry");
        var rows = JArray.Parse(response.FlattenRows().ToJson());
        if (rows.Count != 1 || rows[0] is not JObject row) return Status("account_not_ready");

        string version = (string)row["PlayerSaveId"];
        if (string.IsNullOrWhiteSpace(version)) return Status("account_not_ready");
        var ledger = ReadArray(row, "DiamondPurchases");
        var existing = ledger.OfType<JObject>().Where(entry => (string)entry["Id"] == receiptId).ToArray();
        if (existing.Length != 0)
        {
            return existing.Length == 1 && (string)existing[0]["ProductId"] == payout.Id
                ? Granted(receiptId, payout.Id) : Status("account_data_conflict");
        }

        // A previously consumed order without an account receipt requires reconciliation.
        if ((int?)lines[0]["productOfferDetails"]?["refundableQuantity"] == 0
            || (string)lines[0]["productOfferDetails"]?["consumptionState"] == "CONSUMPTION_STATE_CONSUMED"
            || (string)purchase["acknowledgementState"] == "ACKNOWLEDGEMENT_STATE_ACKNOWLEDGED")
            return Status("review_required");

        var change = new Param();
        if (payout.Diamond > 0) change.Add("Diamond", AddBalance(row, "Diamond", payout.Diamond));
        if (payout.Gold > 0) change.Add("Gold", AddBalance(row, "Gold", payout.Gold));
        if (payout.Essence > 0) change.Add("RewardInventory", AddEssence(row, payout.Essence));
        DateTime period = DateTime.UtcNow.AddHours(4).Date;
        period = period.AddDays(-((int)period.DayOfWeek + 6) % 7);
        ledger.Add(new JObject
        {
            ["Id"] = receiptId, ["ProductId"] = payout.Id, ["Diamond"] = payout.Diamond,
            ["Gold"] = payout.Gold, ["Essence"] = payout.Essence,
            ["Period"] = payout.Id.StartsWith("package_", StringComparison.Ordinal)
                ? period.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "",
        });
        change.Add("DiamondPurchases", ledger.ToString(Formatting.None));
        change.Add("PlayerSaveId", Guid.NewGuid().ToString("N"));

        var where = new Where();
        where.Equal("PlayerSaveId", version);
        var written = Backend.GameData.Update(PlayerTable, where, change);
        return written.IsSuccess() ? Granted(receiptId, payout.Id) : Status("retry");
    }

    private static int AddBalance(JObject row, string name, int amount)
    {
        int balance = (int?)row[name] ?? throw new InvalidDataException("Missing balance.");
        if (balance < 0) throw new InvalidDataException("Invalid balance.");
        return checked(balance + amount);
    }

    private static string AddEssence(JObject row, int amount)
    {
        var inventory = JObject.Parse((string)row["RewardInventory"] ?? throw new InvalidDataException("Missing inventory."));
        if (inventory["Owned"] is not JArray items) throw new InvalidDataException("Missing inventory entries.");
        var essence = items.OfType<JObject>().SingleOrDefault(item => (int?)item["Type"] == 1 && (int?)item["TargetId"] == 4);
        if (essence == null)
        {
            essence = new JObject { ["Type"] = 1, ["TargetId"] = 4, ["Count"] = 0 };
            items.Add(essence);
        }
        essence["Count"] = AddBalance(essence, "Count", amount);
        return inventory.ToString(Formatting.None);
    }

    private static JArray ReadArray(JObject row, string key) => JArray.Parse((string)row[key] ?? "[]");
    private static JObject Status(string status) => new() { ["status"] = status };
    private static JObject Granted(string receiptId, string productId) =>
        new() { ["status"] = "granted", ["receiptId"] = receiptId, ["productId"] = productId };

    private record Payout(string Id, string StoreId, int Diamond, int Gold, int Essence);

    private static Payout FindPayout(string id)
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
        return new Payout(id, id, diamonds, amounts.GetValueOrDefault("Gold"), amounts.GetValueOrDefault("Essence"));
    }

    private static async Task<JObject> ReadPurchaseAsync(string token, PurchaseSettings settings)
    {
        string accessToken = await GetAccessTokenAsync(settings);
        using var response = await PlayGetAsync(accessToken, "/purchases/productsv2/tokens/" + Uri.EscapeDataString(token));
        if ((int)response.StatusCode is 400 or 404 or 410) return null;
        response.EnsureSuccessStatusCode();
        return JObject.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> GetAccessTokenAsync(PurchaseSettings settings)
    {
        const string oauth = "https://oauth2.googleapis.com/token";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
        var claims = new JObject { ["iss"] = settings.ServiceAccountEmail, ["aud"] = oauth,
            ["scope"] = "https://www.googleapis.com/auth/androidpublisher", ["iat"] = now, ["exp"] = now + 300 };
        string assertion = header + "." + Base64Url(Encoding.UTF8.GetBytes(claims.ToString(Formatting.None)));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(settings.ServiceAccountPrivateKey);
        assertion += "." + Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(assertion), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = assertion,
        });
        using var auth = await Http.PostAsync(oauth, body);
        auth.EnsureSuccessStatusCode();
        return (string)JObject.Parse(await auth.Content.ReadAsStringAsync())["access_token"]
            ?? throw new InvalidDataException("Missing access token.");
    }

    private static async Task<HttpResponseMessage> PlayGetAsync(string accessToken, string endpoint)
    {
        const string publisher = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications/";
        using var request = new HttpRequestMessage(HttpMethod.Get, publisher + PackageName + endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await Http.SendAsync(request);
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}
