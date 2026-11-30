using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using BACKND.Database;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

[Table("EconomyOpeningBalance", TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class EconomyOpeningBalance : BaseModel
{
    [PrimaryKey, Column] public string Owner { get; set; }
    [Column] public int Version { get; set; }
    [Column] public int Diamond { get; set; }
    [Column] public int Gold { get; set; }
    [Column] public int Essence { get; set; }
    [Column] public bool RemoveAds { get; set; }
    [Column] public string Items { get; set; }
    [Column] public string PackageCounts { get; set; }
}

[Table("EconomyImportedPurchase", TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class EconomyImportedPurchase : BaseModel
{
    [PrimaryKey, Column] public string ReceiptId { get; set; }
    [Column] public string Owner { get; set; }
    [Column] public string ProductId { get; set; }
    [Column] public string OrderHash { get; set; }
}

internal static class EconomyAccountOpening
{
    private static readonly JsonLoadSettings RejectDuplicates = new() { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
    // A BACKND transaction allows ten operations. Wallet and opening journal use two of them.
    private const int MaxOpeningPackageCounts = 8;
    internal static async Task<JObject> SnapshotAsync(EconomyService economy, Client db, string owner)
    {
        if (await economy.ReadStateAsync(owner) is { } existing)
            return new JObject { ["status"] = "ready", ["snapshot"] = existing.Snapshot() };

        var opening = await db.From<EconomyOpeningBalance>().Where(x => x.Owner == owner).FirstOrDefault();
        if (opening == null) return EconomyService.Status("account_not_ready");
        var plan = MakePlan(owner, opening);
        if (plan == null) return EconomyService.Status("opening_data_invalid");
        var result = await economy.CommitAsync(owner, plan, allowNewAccount: true);
        if ((string)result["status"] == "committed")
            return new JObject { ["status"] = "ready", ["snapshot"] = result["snapshot"] };
        return result;
    }

    internal static EconomyPlan MakePlan(string owner, EconomyOpeningBalance row)
    {
        if (row.Owner != owner || row.Version != 1 || row.Diamond < 0 || row.Gold < 0 || row.Essence < 0
            || row.Items == null || row.PackageCounts == null || Encoding.UTF8.GetByteCount(row.Items) > EconomyService.StringColumnByteLimit
            || Encoding.UTF8.GetByteCount(row.PackageCounts) > EconomyService.StringColumnByteLimit)
            return null;
        var items = ParseCounts(row.Items);
        var counts = ParseCounts(row.PackageCounts);
        if (items == null || counts == null || counts.Count > MaxOpeningPackageCounts) return null;
        foreach (string itemKey in items.Keys)
            if (!EconomyService.IsItemKey(itemKey)) return null;
        var packageCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var count in counts)
        {
            var parts = count.Key.Split(':');
            if (parts.Length != 2 || !parts[0].StartsWith("package_", StringComparison.Ordinal) ||
                BFunc.FindPayout(parts[0]) == null || (parts[1] != "account" &&
                (!DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var week)
                    || week.DayOfWeek != DayOfWeek.Monday))) return null;
            packageCounts.Add(ShopExchange.PackageCountKey(owner, parts[0], parts[1]), count.Value);
        }
        string key = EconomyService.HashParts("open_account", owner);
        string input = EconomyService.HashParts(row.Version.ToString(CultureInfo.InvariantCulture),
            row.Diamond.ToString(CultureInfo.InvariantCulture), row.Gold.ToString(CultureInfo.InvariantCulture),
            row.Essence.ToString(CultureInfo.InvariantCulture), row.RemoveAds ? "1" : "0", JsonConvert.SerializeObject(items),
            JsonConvert.SerializeObject(counts));
        return new EconomyPlan(key, "open_account", input, row.Diamond, row.Gold, row.Essence, row.RemoveAds, items,
            OpeningVersion: row.Version, OpeningPackageCounts: packageCounts);
    }

    private static SortedDictionary<string, int> ParseCounts(string json)
    {
        JObject source;
        try { source = JObject.Parse(json, RejectDuplicates); }
        catch (JsonException) { return null; }
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in source.Properties())
        {
            if (item.Value.Type != JTokenType.Integer
                || !int.TryParse(item.Value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count <= 0)
                return null;
            counts.Add(item.Name, count);
        }
        return counts;
    }
}
