using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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

        var add = new EconomyPlan("item-test", "fixture", "item-42", Items: new Dictionary<string, int> { ["unit:42"] = 3 });
        store.DropNextResponse = true;
        var replayed = await service.CommitAsync(owner, add);
        Check((string)replayed["status"] == "committed" && (int)replayed["snapshot"]["items"]["unit:42"] == 3,
            "Response loss after a commit preserves the operation identity");
        Check((await store.ReadState(owner)).Revision == 3 && store.Operations.Count == 4, "Unknown result is never applied twice");
        var remove = add with { Key = "item-remove", Items = new Dictionary<string, int> { ["unit:42"] = -4 } };
        Check((string)(await service.CommitAsync(owner, remove))["status"] == "insufficient_items", "Cannot consume missing items");
        Check((await store.ReadState(owner)).Items == "{\"unit:42\":3}", "Rejected item operation cannot change inventory");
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
        var packageRow = JObject.Parse("""
            {"ShopID":"70","Enabled":"1","Price":"5","Amount":"250","Limit":"1","SortOrder":"0",
             "Section":"Package","CurrencyType":"Cash","RewardCurrency":"Diamond","LimitPeriod":"Account",
             "Tag":"test","ExtraRewards":"Diamond:250;Gold:20000"}
            """);
        var configuredPackage = (JObject)packageRow.DeepClone();
        configuredPackage["ShopID"] = "71";
        configuredPackage["StoreID"] = "package_first_adventure";
        var packageOffers = new Dictionary<string, ShopExchange.PackageOffer>();
        Check(ShopExchange.Parse(new JArray(row, packageRow, configuredPackage), packages: packageOffers)?.ContainsKey(61) == true
            && packageOffers.Count == 1 && packageOffers["package_first_adventure"].Payout == new BFunc.Payout(500, 20000, 0),
            "A SKU-less placeholder does not disable other offers and duplicate currencies are summed");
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

        var many = Enumerable.Range(1, 315).ToDictionary(id => "unit:" + id, _ => 1);
        var largePlan = add with { Key = "many-items", Items = many };
        var largeReply = await service.CommitAsync(owner, largePlan);
        Check((string)largeReply["status"] == "committed" && store.Operations[largePlan.Key].Result == "{}",
            "Large inventory is stored once and never serialized to the operation result");
        Check(Encoding.UTF8.GetByteCount(largeReply["snapshot"].ToString(Newtonsoft.Json.Formatting.None)) > 4000,
            "Fixture has a snapshot too large for the configured database string budget");
        var oversized = largePlan with { Key = "too-many-items", Items = new Dictionary<string, int> { ["chief:9000"] = int.MaxValue } };
        Check((string)(await service.CommitAsync(owner, oversized))["status"] == "inventory_limit", "Inventory limit has a terminal outcome");
        var oldOperation = store.Operations[winner.Key];
        oldOperation.Result = "{\"oldSnapshot\":true}";
        Check((long)(await service.CommitAsync(owner, winner))["snapshot"]["revision"] == (await store.ReadState(owner)).Revision,
            "Old ledger rows replay the latest protected state");
        oldOperation.Revision = long.MaxValue;
        Check((string)(await service.CommitAsync(owner, winner))["status"] == "retry", "Stale state read keeps the transaction pending");

        const string openingOwner = "opening-account";
        var approved = new EconomyOpeningBalance { Owner = openingOwner, Version = 1, Gold = 123, Items = "{\"chief:3\":1}",
            PackageCounts = "{\"package_first_adventure:account\":1}" };
        var opening = EconomyAccountOpening.MakePlan(openingOwner, approved);
        Check(opening != null && EconomyAccountOpening.MakePlan(owner, approved) == null, "Opening requires an approval for the authenticated account");
        store.DropNextResponse = true;
        var opened = await Task.WhenAll(service.CommitAsync(openingOwner, opening, allowNewAccount: true),
            service.CommitAsync(openingOwner, opening, allowNewAccount: true));
        Check(opened.All(x => (string)x["status"] == "committed") && (await store.ReadState(openingOwner)).Gold == 123
            && (await store.ReadState(openingOwner)).MigrationVersion == 1, "Concurrent initialization and lost ACK credit exactly once");
        string importedCountKey = ShopExchange.PackageCountKey(openingOwner, "package_first_adventure", "account");
        Check((await store.ReadPackageCount(importedCountKey)).Count == 1, "Approved package history opens with the wallet");
        approved.Gold = 999;
        Check((string)(await service.CommitAsync(openingOwner, EconomyAccountOpening.MakePlan(openingOwner, approved), allowNewAccount: true))["status"]
            == "operation_conflict", "A changed approval cannot reseed a wallet");
        approved.Items = "{\"chief:3\":1,\"chief:3\":2}";
        Check(EconomyAccountOpening.MakePlan(openingOwner, approved) == null, "Duplicate item keys are rejected");

        var package = new ShopExchange.PackageOffer("Weekly", 1, new BFunc.Payout(1, 0, 0));
        var boundary = new DateTimeOffset(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);
        Check(package.PeriodKey(boundary.AddSeconds(-1)) == "2026-11-23" && package.PeriodKey(boundary) == "2026-11-30",
            "Weekly limit resets on Monday at 05:00 KST");
        Check((package with { Period = "Account" }).PeriodKey(boundary) == "account", "Account limit has no reset");
        var packagePlan = new EconomyPlan("package-a", "google_purchase", "package-a", Diamond: 1,
            Purchase: new GooglePurchaseGrant { ReceiptId = "package-receipt-a" }, PackageLimit: new PackagePurchaseLimit("opening-week", 1));
        var anotherPackage = packagePlan with { Key = "package-b", InputHash = "package-b",
            Purchase = new GooglePurchaseGrant { ReceiptId = "package-receipt-b" } };
        var legacyPackage = packagePlan with { Key = "package-imported-limit", PackageLimit = new PackagePurchaseLimit(importedCountKey, 1) };
        Check((string)(await service.CommitAsync(openingOwner, legacyPackage))["status"] == "purchase_limit",
            "A fresh token cannot bypass an imported account limit");
        var packageResults = await Task.WhenAll(service.CommitAsync(openingOwner, packagePlan), service.CommitAsync(openingOwner, anotherPackage));
        Check(packageResults.Count(x => (string)x["status"] == "committed") == 1 &&
            packageResults.Count(x => (string)x["status"] == "purchase_limit") == 1 &&
            (await store.ReadState(openingOwner)).Diamond == 1, "Concurrent receipts cannot exceed the package limit");
        var settled = (string)packageResults[0]["status"] == "committed" ? packagePlan : anotherPackage;
        Check((string)(await service.CommitAsync(openingOwner, settled))["status"] == "committed"
            && (await store.ReadPackageCount("opening-week")).Count == 1, "Package replay does not increment the tally");

        const string refundOwner = "refund-account";
        var originalGrant = new GooglePurchaseGrant { ReceiptId = "refund-receipt", ProductId = "diamond_100", Diamond = 100 };
        var originalPayment = new EconomyPlan("refund-seed", "google_purchase", "verified", Diamond: 100, Purchase: originalGrant);
        await service.CommitAsync(refundOwner, originalPayment, allowNewAccount: true);
        var refund = BFunc.MakeRefundPlan(originalGrant);
        store.DropNextResponse = true;
        var refunds = await Task.WhenAll(service.CommitAsync(refundOwner, refund), service.CommitAsync(refundOwner, refund));
        Check(refunds.All(x => (string)x["status"] == "committed") && (await store.ReadState(refundOwner)).Diamond == 0,
            "Repeated void processing with a lost ACK reverses the paid grant once");
        var spent = BFunc.MakeRefundPlan(new GooglePurchaseGrant { ReceiptId = "spent-diamond", ProductId = "diamond_100", Diamond = 100 });
        Check((string)(await service.CommitAsync(refundOwner, spent))["status"] == "insufficient_balance"
            && await store.ReadOperation(spent.Key) == null, "An insolvent refund keeps the wallet intact and available for review");
        Console.WriteLine($"PASS {passed} economy checks");
    }

    private sealed class Store : IEconomyStore
    {
        private readonly object gate = new();
        private readonly Dictionary<string, EconomyState> states = new();
        private readonly Dictionary<string, EconomyPackagePurchaseCount> packageCounts = new();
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

        public Task<EconomyPackagePurchaseCount> ReadPackageCount(string key)
        {
            lock (gate) return Task.FromResult(packageCounts.GetValueOrDefault(key));
        }

        public async Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, GooglePurchaseGrant purchase,
            string packageKey, int? packageCount, IReadOnlyDictionary<string, int> openingPackageCounts)
        {
            await Task.Yield();
            lock (gate)
            {
                if (states.GetValueOrDefault(next.Owner)?.Revision != current?.Revision || Operations.ContainsKey(operation.Key)
                    || (purchase != null && Purchases.Contains(purchase.ReceiptId))
                    || (packageKey != null && packageCounts.GetValueOrDefault(packageKey)?.Count != packageCount)
                    || (openingPackageCounts != null && openingPackageCounts.Keys.Any(packageCounts.ContainsKey))) return false;
                states[next.Owner] = next;
                Operations.Add(operation.Key, operation);
                if (purchase != null) Purchases.Add(purchase.ReceiptId);
                if (packageKey != null)
                    packageCounts[packageKey] = new EconomyPackagePurchaseCount { Key = packageKey, Count = (packageCount ?? 0) + 1 };
                if (openingPackageCounts != null)
                    foreach (var openingCount in openingPackageCounts)
                        packageCounts.Add(openingCount.Key, new EconomyPackagePurchaseCount { Key = openingCount.Key, Count = openingCount.Value });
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
