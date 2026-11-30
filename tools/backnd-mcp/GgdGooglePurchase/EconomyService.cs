using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BACKND.Database;
using BACKND.Database.Exceptions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

[Table("EconomyState", TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class EconomyState : BaseModel
{
    [PrimaryKey, Column] public string Owner { get; set; }
    [Column] public long Revision { get; set; }
    [Column] public int Diamond { get; set; }
    [Column] public int Gold { get; set; }
    [Column] public int Essence { get; set; }
    [Column] public bool RemoveAds { get; set; }
    [Column] public string Items { get; set; }
    [Column] public string DailyShopDay { get; set; }
    [Column] public string DailyShopPurchases { get; set; }
    [Column] public int MigrationVersion { get; set; }

    internal JObject Snapshot() => new()
    {
        ["revision"] = Revision, ["diamond"] = Diamond, ["gold"] = Gold, ["essence"] = Essence,
        ["removeAds"] = RemoveAds, ["items"] = JObject.Parse(Items), ["dailyShopDay"] = DailyShopDay,
        ["dailyShopPurchases"] = JObject.Parse(DailyShopPurchases)
    };
}

[Table("EconomyOperation", TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class EconomyOperation : BaseModel
{
    [PrimaryKey, Column] public string Key { get; set; }
    [Column] public string Owner { get; set; }
    [Column] public string Action { get; set; }
    [Column] public string InputHash { get; set; }
    [Column] public long Revision { get; set; }
    [Column] public string Outcome { get; set; }
    [Column] public string Result { get; set; }
    [Column] public string CommittedAt { get; set; }
}

// Only authenticated action handlers construct this plan. Client requests carry action inputs.
internal sealed record DailyShopPurchase(string Day, int OfferId, int Limit, string Cost, int Price);
internal sealed record EconomyPlan(string Key, string Action, string InputHash, int Diamond = 0, int Gold = 0,
    int Essence = 0, bool UnlockRemoveAds = false, IReadOnlyDictionary<int, int> Items = null,
    GooglePurchaseGrant Purchase = null, DailyShopPurchase DailyShop = null);

internal interface IEconomyStore
{
    Task<EconomyState> ReadState(string owner);
    Task<EconomyOperation> ReadOperation(string key);
    Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, GooglePurchaseGrant purchase);
    Task<bool> TryRecordDecline(EconomyOperation operation);
}

internal sealed class BackndEconomyStore(Client db) : IEconomyStore
{
    public Task<EconomyState> ReadState(string owner) =>
        db.From<EconomyState>().Where(x => x.Owner == owner).FirstOrDefault();

    public Task<EconomyOperation> ReadOperation(string key) =>
        db.From<EconomyOperation>().Where(x => x.Key == key).FirstOrDefault();

    public async Task<bool> TryRecordDecline(EconomyOperation operation) =>
        (await db.Transaction().From<EconomyOperation>().Insert(operation).Commit()).Success;

    public async Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, GooglePurchaseGrant purchase)
    {
        var transaction = db.Transaction();
        if (current == null)
            transaction.From<EconomyState>().Insert(next);
        else
        {
            string owner = current.Owner;
            long revision = current.Revision;
            transaction.From<EconomyState>().Where(x => x.Owner == owner && x.Revision == revision)
                .Set(x => x.Revision, next.Revision).Set(x => x.Diamond, next.Diamond)
                .Set(x => x.Gold, next.Gold).Set(x => x.Essence, next.Essence)
                .Set(x => x.RemoveAds, next.RemoveAds).Set(x => x.Items, next.Items)
                .Set(x => x.DailyShopDay, next.DailyShopDay).Set(x => x.DailyShopPurchases, next.DailyShopPurchases).Update();
        }
        if (purchase != null) transaction.From<GooglePurchaseGrant>().Insert(purchase);
        return (await transaction.From<EconomyOperation>().Insert(operation).Commit()).Success;
    }
}

internal sealed class EconomyService(IEconomyStore store)
{
    internal static string HashParts(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(parts)))).ToLowerInvariant();

    internal Task<EconomyOperation> ReadOperationAsync(string key) => store.ReadOperation(key);
    internal Task<EconomyState> ReadStateAsync(string owner) => store.ReadState(owner);

    internal async Task<JObject> CommitAsync(string owner, EconomyPlan plan, bool allowNewAccount = false)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var existing = await store.ReadOperation(plan.Key);
            if (existing != null) return Replay(existing, owner, plan.Action, plan.InputHash);
            var current = await store.ReadState(owner);
            if (current == null && !allowNewAccount) return Status("account_not_ready");
            var (error, next) = Apply(owner, current, plan);
            if (error != null)
            {
                // A verified paid token must remain recoverable after a temporary account limit.
                if (plan.Purchase != null)
                {
                    existing = await store.ReadOperation(plan.Key);
                    return existing == null ? Status(error) : Replay(existing, owner, plan.Action, plan.InputHash);
                }
                return await DeclineAsync(owner, plan.Key, plan.Action, plan.InputHash, error);
            }

            var operation = new EconomyOperation
            {
                Key = plan.Key, Owner = owner, Action = plan.Action, InputHash = plan.InputHash,
                Revision = next.Revision, Outcome = "committed", Result = next.Snapshot().ToString(Formatting.None),
                CommittedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
            try
            {
                if (await store.TryCommit(current, next, operation, plan.Purchase))
                    return Replay(operation, owner, plan.Action, plan.InputHash);
            }
            catch (DatabaseException)
            {
                // A response error can arrive after commit. Look up the same operation before retrying.
            }
        }
        var committed = await store.ReadOperation(plan.Key);
        return committed == null ? Status("retry") : Replay(committed, owner, plan.Action, plan.InputHash);
    }

    internal async Task<JObject> DeclineAsync(string owner, string key, string action, string fingerprint, string status)
    {
        var decline = new EconomyOperation
        {
            Key = key, Owner = owner, Action = action, InputHash = fingerprint,
            Outcome = status, Result = "{}", CommittedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
        // The same unique key fences an earlier in-flight attempt as well as later retries.
        try
        {
            if (await store.TryRecordDecline(decline)) return Status(status);
        }
        catch (DatabaseException) { }
        var existing = await store.ReadOperation(key);
        return existing == null ? Status("retry") : Replay(existing, owner, action, fingerprint);
    }

    internal static JObject Replay(EconomyOperation operation, string owner, string action, string fingerprint)
    {
        if (operation.Owner != owner || operation.Action != action || operation.InputHash != fingerprint)
            return Status("operation_conflict");
        return operation.Outcome == "committed"
            ? new JObject { ["status"] = "committed", ["operationId"] = operation.Key, ["snapshot"] = JObject.Parse(operation.Result) }
            : Status(operation.Outcome);
    }

    internal static (string Error, EconomyState State) Apply(string owner, EconomyState current, EconomyPlan plan)
    {
        var items = JObject.Parse(current?.Items ?? "{}");
        string dailyDay = current?.DailyShopDay ?? "";
        string dailyPurchases = current?.DailyShopPurchases ?? "{}";
        if (plan.DailyShop is { } daily)
        {
            if (string.CompareOrdinal(daily.Day, dailyDay) < 0) return ("offer_changed", null);
            if ((daily.Cost == "Gold" && (current?.Gold ?? 0) < daily.Price)
                || (daily.Cost == "Diamond" && (current?.Diamond ?? 0) < daily.Price)) return ("insufficient_balance", null);
            var counts = daily.Day == dailyDay ? JObject.Parse(dailyPurchases) : new JObject();
            string offer = daily.OfferId.ToString(CultureInfo.InvariantCulture);
            int count = (int?)counts[offer] ?? 0;
            if (count >= daily.Limit) return ("purchase_limit", null);
            counts[offer] = count + 1;
            dailyDay = daily.Day;
            dailyPurchases = counts.ToString(Formatting.None);
        }
        long diamond = (long)(current?.Diamond ?? 0) + plan.Diamond;
        long gold = (long)(current?.Gold ?? 0) + plan.Gold;
        long essence = (long)(current?.Essence ?? 0) + plan.Essence;
        if (diamond < 0 || gold < 0 || essence < 0) return ("insufficient_balance", null);
        if (diamond > int.MaxValue || gold > int.MaxValue || essence > int.MaxValue || current?.Revision == long.MaxValue)
            return ("economy_limit", null);
        if (plan.Items != null)
        {
            foreach (var item in plan.Items)
            {
                if (item.Key <= 0 || item.Value == 0) return ("invalid_item", null);
                string key = item.Key.ToString(CultureInfo.InvariantCulture);
                long count = (long)((int?)items[key] ?? 0) + item.Value;
                if (count < 0) return ("insufficient_items", null);
                if (count > int.MaxValue) return ("economy_limit", null);
                if (count == 0) items.Remove(key);
                else items[key] = count;
            }
        }
        string inventory = items.ToString(Formatting.None);
        if (Encoding.UTF8.GetByteCount(inventory) > 8192) return ("inventory_limit", null);
        return (null, new EconomyState
        {
            Owner = owner, Revision = (current?.Revision ?? 0) + 1, Diamond = (int)diamond,
            Gold = (int)gold, Essence = (int)essence, RemoveAds = current?.RemoveAds == true || plan.UnlockRemoveAds,
            Items = inventory, MigrationVersion = current?.MigrationVersion ?? 0,
            DailyShopDay = dailyDay, DailyShopPurchases = dailyPurchases
        });
    }

    internal static JObject Status(string status) => new() { ["status"] = status };
}
