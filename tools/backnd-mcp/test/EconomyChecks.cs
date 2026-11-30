using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

internal static class EconomyChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "test-account";
        const string action = "shop_exchange";
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var store = new Store();
        var service = new EconomyService(store);
        var seed = new EconomyPlan("seed-fixture", "google_purchase", "verified-fixture", Diamond: 100,
            Purchase: new GooglePurchaseGrant { ReceiptId = "receipt-fixture" });
        Check((string)(await service.CommitAsync(owner, seed))["status"] == "account_not_ready", "Unseeded account cannot spend or self-import");
        Check((string)(await service.CommitAsync(owner, seed, allowNewAccount: true))["status"] == "committed" && store.Purchases.Count == 1,
            "Verified test grant initializes a snapshot and saves both records");

        var first = new EconomyPlan("exchange-a", action, "gold-offer", Diamond: -70, Gold: 200);
        var second = new EconomyPlan("exchange-b", action, "essence-offer", Diamond: -70, Essence: 10);
        var competing = await Task.WhenAll(service.CommitAsync(owner, first), service.CommitAsync(owner, second));
        Check(competing.Count(x => (string)x["status"] == "committed") == 1, "Only one concurrent overspend succeeds");
        Check(competing.Count(x => (string)x["status"] == "insufficient_balance") == 1, "Competing spend is re-evaluated");
        var state = await store.ReadState(owner);
        Check(state.Diamond == 30 && state.Revision == 2 && (state.Gold == 200) != (state.Essence == 10), "Only the selected reward was granted");
        var winner = competing[0]["status"].ToString() == "committed" ? first : second;
        Check((string)(await service.CommitAsync(owner, winner))["status"] == "committed"
            && (await store.ReadState(owner)).Revision == 2, "Repeat request returns the committed result");
        Check((string)(await service.CommitAsync(owner, winner with { InputHash = "tampered" }))["status"] == "operation_conflict",
            "Same request key is bound to the input");
        Check((string)(await service.CommitAsync("other-account", winner))["status"] == "operation_conflict",
            "Other account cannot replay a stored result");

        var add = new EconomyPlan("item-test", "fixture", "item-42", Items: new Dictionary<int, int> { [42] = 3 });
        store.DropNextResponse = true;
        var replayed = await service.CommitAsync(owner, add);
        Check((string)replayed["status"] == "committed" && (int)replayed["snapshot"]["items"]["42"] == 3,
            "Response loss after a commit preserves the operation identity");
        Check((await store.ReadState(owner)).Revision == 3 && store.Operations.Count == 4, "Unknown result is never applied twice");
        var remove = add with { Key = "item-remove", Items = new Dictionary<int, int> { [42] = -4 } };
        Check((string)(await service.CommitAsync(owner, remove))["status"] == "insufficient_items", "Cannot consume missing items");
        Check((await store.ReadState(owner)).Items == "{\"42\":3}", "Rejected item operation cannot change inventory");
        var corruptPurchase = seed with { Key = "different-operation" };
        Check((string)(await service.CommitAsync(owner, corruptPurchase))["status"] == "retry" && (await store.ReadState(owner)).Diamond == 30,
            "Purchase primary-key failure rolls back state and operation");
        var huge = add with { Key = "overflow", Diamond = int.MaxValue };
        Check((string)(await service.CommitAsync(owner, huge))["status"] == "economy_limit", "Currency overflow is refused");

        var row = JObject.Parse("""
            {"ShopID":"61","Enabled":"1","Price":"5","Amount":"250","Limit":"0","SortOrder":"0",
             "Section":"Gold","CurrencyType":"Diamond","RewardCurrency":"Gold"}
            """);
        Check(ShopExchange.Parse(new JArray(row))[61].Quote == "61:Gold:Diamond:5:Gold:250:0", "Server quote binds the displayed terms");
        var invalidRow = (JObject)row.DeepClone();
        invalidRow["ShopID"] = "62"; invalidRow["Price"] = "-5";
        Check(ShopExchange.Parse(new JArray(row, invalidRow)) == null, "Malformed catalog rejected as a whole");
        Check(ShopExchange.Parse(new JArray(row, row.DeepClone())) == null, "Duplicate catalog entries rejected");
        var off = (JObject)row.DeepClone(); off["Enabled"] = "0";
        Check(ShopExchange.Parse(new JArray(off)).Count == 0, "Disabled offer cannot be purchased");
        var daily = (JObject)row.DeepClone();
        daily["Section"] = "Daily"; daily["Limit"] = "1";
        daily["CurrencyType"] = "Free"; daily["Price"] = "0";
        Check(ShopExchange.Parse(new JArray(daily), daily: true)[61].Limit == 1, "Daily gift cap parsed from the server chart");
        daily["CurrencyType"] = "Ad";
        Check(ShopExchange.Parse(new JArray(daily), daily: true).Count == 0, "Ad offer has no unauthenticated reward path");
        var ids = new HashSet<int>();
        Check(ShopExchange.Parse(new JArray(row), ids: ids) != null
            && ShopExchange.Parse(new JArray(daily), daily: true, ids: ids) == null, "Duplicate IDs across charts halt the catalog");
        var claim = new EconomyPlan("day-free", "shop_daily", "day-a", Gold: 5,
            DailyShop: new DailyShopPurchase("2026-11-29", 61, 1, "Free", 0));
        Check((string)(await service.CommitAsync(owner, claim))["status"] == "committed", "Daily gift is applied with its period counter");
        Check((string)(await service.CommitAsync(owner, claim with { Key = "new-request-id" }))["status"] == "purchase_limit",
            "A new request ID cannot bypass a daily limit");
        var nextDay = claim with { Key = "next-day", DailyShop = claim.DailyShop with { Day = "2026-11-30" } };
        Check((string)(await service.CommitAsync(owner, nextDay))["status"] == "committed", "Next day resets the counter");
        Check((string)(await service.CommitAsync(owner, claim with { Key = "stale-day" }))["status"] == "offer_changed",
            "An old day cannot replace a newer day");
        var sameCurrency = claim with { Key = "pre-balance", Gold = 10,
            DailyShop = new DailyShopPurchase("2026-11-30", 62, 1, "Gold", 300) };
        Check((string)(await service.CommitAsync(owner, sameCurrency))["status"] == "insufficient_balance",
            "Same-currency offer checks the full debit before applying the credit");
        const string changed = "changed-date-in-flight";
        Check((string)(await service.DeclineAsync(owner, changed, action, "original-quote", "offer_changed"))["status"] == "offer_changed",
            "Terminal quote rejection records the operation key");
        Check((string)(await service.CommitAsync(owner, new EconomyPlan(changed, action, "original-quote", Gold: 999)))["status"] == "offer_changed",
            "An earlier write cannot apply after that request was definitively declined");
        Check((string)(await service.DeclineAsync(owner, winner.Key, action, winner.InputHash, "offer_changed"))["status"] == "committed",
            "A committed attempt wins over a stale quote response");
        const string full = "full-wallet";
        var initial = new EconomyPlan("full-seed", "fixture", "full", Diamond: int.MaxValue);
        await service.CommitAsync(full, initial, allowNewAccount: true);
        var paid = new EconomyPlan("full-wallet-paid", "google_purchase", "confirmed-token", Diamond: 1,
            Purchase: new GooglePurchaseGrant { ReceiptId = "waiting-token" });
        Check((string)(await service.CommitAsync(full, paid))["status"] == "economy_limit"
            && await store.ReadOperation(paid.Key) == null, "An account limit does not consume a verified purchase's operation key");
        await service.CommitAsync(full, new EconomyPlan("full-wallet-spend", action, "spend", Diamond: -1));
        Check((string)(await service.CommitAsync(full, paid))["status"] == "committed" && store.Purchases.Contains("waiting-token"),
            "The same verified token is recoverable once there is room");
        Console.WriteLine($"PASS {passed} economy checks");
    }

    private sealed class Store : IEconomyStore
    {
        private readonly object gate = new();
        private readonly Dictionary<string, EconomyState> states = new();
        internal readonly Dictionary<string, EconomyOperation> Operations = new();
        internal readonly HashSet<string> Purchases = new();
        internal bool DropNextResponse;

        public async Task<EconomyState> ReadState(string owner)
        {
            await Task.Yield();
            lock (gate) return states.GetValueOrDefault(owner);
        }

        public async Task<EconomyOperation> ReadOperation(string key)
        {
            await Task.Yield();
            lock (gate) return Operations.GetValueOrDefault(key);
        }

        public async Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, GooglePurchaseGrant purchase)
        {
            await Task.Yield();
            lock (gate)
            {
                if (states.GetValueOrDefault(next.Owner)?.Revision != current?.Revision || Operations.ContainsKey(operation.Key)
                    || (purchase != null && Purchases.Contains(purchase.ReceiptId))) return false;
                states[next.Owner] = next;
                Operations.Add(operation.Key, operation);
                if (purchase != null) Purchases.Add(purchase.ReceiptId);
                if (!DropNextResponse) return true;
                DropNextResponse = false;
                return false;
            }
        }

        public async Task<bool> TryRecordDecline(EconomyOperation operation)
        {
            await Task.Yield();
            lock (gate) return Operations.TryAdd(operation.Key, operation);
        }
    }
}
