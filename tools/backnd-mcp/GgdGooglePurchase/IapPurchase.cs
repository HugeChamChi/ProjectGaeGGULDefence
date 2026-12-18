using System;
using BACKND.Database;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

[Table(DbTables.IapPurchase, TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class IapPurchase : BaseModel
{
    private static readonly JsonLoadSettings RejectDuplicates = new() { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };

    [PrimaryKey, Column("receipt_id")] public string ReceiptId { get; set; }
    [Column("owner")] public string Owner { get; set; }
    [Column("product_id")] public string ProductId { get; set; }
    [Column("order_hash")] public string OrderHash { get; set; }
    [Column("verification_nonce")] public string VerificationNonce { get; set; }
    [Column("purchase_state")] public string PurchaseState { get; set; }
    [Column("store_state")] public string StoreState { get; set; }
    [Column("grant_payload")] public string GrantPayload { get; set; }
    [Column("package_period")] public string PackagePeriod { get; set; }
    [Column("verified_at")] public string VerifiedAt { get; set; }
    [Column("granted_at")] public string GrantedAt { get; set; }
    [Column("revoked_at")] public string RevokedAt { get; set; }

    internal string OperationKey => EconomyService.HashParts("google_purchase", ReceiptId);

    internal bool Matches(GoogleReceipt receipt, string owner) =>
        ReceiptId == receipt.Id && OrderHash == receipt.OrderHash && ProductId == receipt.ProductId && Owner == owner;

    internal static string SerializeGrantPayload(int diamond, int gold, int essence, bool removeAds) =>
        new JObject
        {
            ["diamond"] = diamond,
            ["gold"] = gold,
            ["essence"] = essence,
            ["removeAds"] = removeAds
        }.ToString(Formatting.None);

    internal static bool TryParseGrantPayload(string json, out int diamond, out int gold, out int essence, out bool removeAds)
    {
        diamond = 0;
        gold = 0;
        essence = 0;
        removeAds = false;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var payload = JObject.Parse(json, RejectDuplicates);
            if (!TryReadNonNegativeInt(payload["diamond"], out diamond)
                || !TryReadNonNegativeInt(payload["gold"], out gold)
                || !TryReadNonNegativeInt(payload["essence"], out essence)
                || payload["removeAds"]?.Type != JTokenType.Boolean)
                return false;
            removeAds = (bool)payload["removeAds"];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadNonNegativeInt(JToken token, out int value)
    {
        value = 0;
        if (token?.Type != JTokenType.Integer) return false;
        long raw = (long)token;
        if (raw < 0 || raw > int.MaxValue) return false;
        value = (int)raw;
        return true;
    }
}
