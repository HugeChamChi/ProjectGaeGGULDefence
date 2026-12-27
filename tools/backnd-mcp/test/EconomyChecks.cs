using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BackendFunction;
using LitJson;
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

        Check(BFunc.ReadAuthenticatedOwner(JsonMapper.ToObject("""{"row":{"inDate":"2026-12-22T11:00:00.000Z"}}"""))
            == "2026-12-22T11:00:00.000Z", "Use the owner returned by the authenticated member lookup");
        Check(BFunc.ReadAuthenticatedOwner(null) == null, "A missing member response cannot identify an owner");
        foreach (string missingOwner in new[] { "[]", "{}", """{"row":null}""", """{"row":[]}""", """{"row":{}}""",
            """{"row":{"inDate":null}}""", """{"row":{"inDate":""}}""", """{"row":{"inDate":" "}}""",
            """{"row":{"inDate":123}}""", """{"row":{"inDate":{}}}""" })
        {
            Check(BFunc.ReadAuthenticatedOwner(JsonMapper.ToObject(missingOwner)) == null,
                "Missing or malformed member identity must be rejected: " + missingOwner);
        }

        var store = new Store();
        var service = new EconomyService(store);
        var seed = new EconomyPlan("seed-fixture", "google_purchase", "verified-fixture", Diamond: 100,
            Purchase: store.Verified("receipt-fixture", owner));
        Check((string)(await service.CommitAsync(owner, seed))["status"] == "account_not_ready", "Unseeded account cannot spend or self-import");
        Check((string)(await service.CommitAsync(owner, seed, allowNewAccount: true))["status"] == "committed"
            && store.Purchases["receipt-fixture"].PurchaseState == "granted",
            "Verified test grant initializes a snapshot and marks the purchase granted in the same commit");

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
        var foreignReplay = await service.CommitAsync("other-account", winner);
        Check((string)foreignReplay["status"] == "operation_conflict" && foreignReplay["snapshot"] == null
            && (await store.ReadState(owner)).Revision == state.Revision && await store.ReadState("other-account") == null,
            "Other account cannot read the stored result, change its owner, or open a wallet by replaying it");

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
            "A purchase that is no longer verified rolls back state and operation");
        var huge = add with { Key = "overflow", Diamond = int.MaxValue };
        Check((string)(await service.CommitAsync(owner, huge))["status"] == "economy_limit", "Currency overflow is refused");

        var row = JObject.Parse("""
            {"ShopID":"61","Enabled":"1","Price":"5","Amount":"250","Limit":"0","SortOrder":"0",
             "Section":"Gold","CurrencyType":"Diamond","RewardCurrency":"Gold"}
            """);
        Check(ShopExchange.ChartNames("LIVE") == ("LIVE_ShopDailyList", "LIVE_ShopCatalog")
            && ShopExchange.ChartNames("DEV") == ("DEV_ShopDailyList", "DEV_ShopCatalog"), "LIVE prices come only from LIVE shop charts");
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
        Check(ShopExchange.Parse(new JArray(daily), daily: true)[61] is { Cost: "Ad", Price: 0, Limit: 1 }, "Ad offer is capped by the daily chart limit");
        var ids = new HashSet<int>();
        Check(ShopExchange.Parse(new JArray(row), ids: ids) != null
            && ShopExchange.Parse(new JArray(daily), daily: true, ids: ids) == null, "Duplicate IDs across charts halt the catalog");
        var shopClock = DateTimeOffset.Parse("2026-11-29T19:59:59Z");
        var claim = new EconomyPlan("day-free", "shop_daily", "day-a", Gold: 5,
            DailyShop: new DailyShopPurchase("2026-11-29", 61, 1, "Free", 0, () => shopClock));
        Check((string)(await service.CommitAsync(owner, claim))["status"] == "committed", "Daily gift is applied with its period counter");
        Check((string)(await service.CommitAsync(owner, claim with { Key = "new-request-id" }))["status"] == "purchase_limit",
            "A new request ID cannot bypass a daily limit");
        var beforeReset = await store.ReadState(owner);
        shopClock = shopClock.AddSeconds(1);
        Check((string)(await service.CommitAsync(owner, claim with { Key = "crossed-reset" }))["status"] == "offer_changed"
            && (await store.ReadState(owner)).Revision == beforeReset.Revision,
            "A purchase reaching the commit after reset cannot use the old day even when no new-day purchase exists");
        Check((string)(await service.CommitAsync(owner, claim))["status"] == "committed",
            "A purchase committed before reset can still be recovered after reset");
        var nextDay = claim with { Key = "next-day", DailyShop = claim.DailyShop with { Day = "2026-11-30" } };
        Check((string)(await service.CommitAsync(owner, nextDay))["status"] == "committed", "Next day resets the counter");
        Check((string)(await service.CommitAsync(owner, claim with { Key = "stale-day" }))["status"] == "offer_changed",
            "An old day cannot replace a newer day");
        var sameCurrency = claim with { Key = "pre-balance", Gold = 10,
            DailyShop = new DailyShopPurchase("2026-11-30", 62, 1, "Gold", 300, () => shopClock) };
        Check((string)(await service.CommitAsync(owner, sameCurrency))["status"] == "insufficient_balance",
            "Same-currency offer checks the full debit before applying the credit");
        const string changed = "changed-date-in-flight";
        Check((string)(await service.RecordOutcomeAsync(owner, changed, action, "original-quote", "offer_changed"))["status"] == "offer_changed",
            "Terminal quote rejection records the operation key");
        Check((string)(await service.CommitAsync(owner, new EconomyPlan(changed, action, "original-quote", Gold: 999)))["status"] == "offer_changed",
            "An earlier write cannot apply after that request was definitively declined");
        Check((string)(await service.RecordOutcomeAsync(owner, winner.Key, action, winner.InputHash, "offer_changed"))["status"] == "committed",
            "A committed attempt wins over a stale quote response");
        const string full = "full-wallet";
        var initial = new EconomyPlan("full-seed", "fixture", "full", Diamond: int.MaxValue);
        await service.CommitAsync(full, initial, allowNewAccount: true);
        var paid = new EconomyPlan("full-wallet-paid", "google_purchase", "confirmed-token", Diamond: 1,
            Purchase: store.Verified("waiting-token", full));
        Check((string)(await service.CommitAsync(full, paid))["status"] == "economy_limit"
            && await store.ReadOperation(paid.Key) == null && store.Purchases["waiting-token"].PurchaseState == "verified",
            "An account limit does not consume a verified purchase's operation key");
        await service.CommitAsync(full, new EconomyPlan("full-wallet-spend", action, "spend", Diamond: -1));
        Check((string)(await service.CommitAsync(full, paid))["status"] == "committed" && store.Purchases["waiting-token"].PurchaseState == "granted",
            "The same verified token is recoverable once there is room");
        var foreign = new EconomyPlan("foreign-receipt", "google_purchase", "foreign", Diamond: 1,
            Purchase: store.Verified("foreign-token", "someone-else"));
        Check((string)(await service.CommitAsync(owner, foreign))["status"] == "retry"
            && store.Purchases["foreign-token"].PurchaseState == "verified", "A purchase row owned by another account cannot be granted");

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
        Check((string)(await EconomyAccountOpening.SnapshotAsync(service, openingOwner, allowAutoOpen: false))["status"]
            == "account_not_ready" && await store.ReadState(openingOwner) == null, "Without DEV auto-open a new account stays closed");
        store.DropNextResponse = true;
        var opened = await Task.WhenAll(EconomyAccountOpening.SnapshotAsync(service, openingOwner, true),
            EconomyAccountOpening.SnapshotAsync(service, openingOwner, true));
        Check(opened.All(x => (string)x["status"] == "ready") && (await store.ReadState(openingOwner)).Revision == 1
            && (await store.ReadState(openingOwner)).Diamond == 0, "Concurrent DEV opening and a lost ACK create one empty wallet");
        Check((long)(await EconomyAccountOpening.SnapshotAsync(service, openingOwner, true))["snapshot"]["revision"] == 1,
            "An opened wallet is returned without another write");

        var package = new ShopExchange.PackageOffer("Weekly", 1, new BFunc.Payout(1, 0, 0));
        var boundary = new DateTimeOffset(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);
        Check(package.PeriodKey(boundary.AddSeconds(-1)) == "2026-11-23" && package.PeriodKey(boundary) == "2026-11-30",
            "Weekly limit resets on Monday at 05:00 KST");
        Check((package with { Period = "Account" }).PeriodKey(boundary) == "account", "Account limit has no reset");
        string accountKey = ShopExchange.PackageCountKey("package_first_adventure", "account");
        var firstPackage = new EconomyPlan("package-first", "google_purchase", "package-first", Diamond: 1,
            Purchase: store.Verified("package-receipt-first", openingOwner), PackageLimit: new PackagePurchaseLimit(accountKey, 1));
        Check((string)(await service.CommitAsync(openingOwner, firstPackage))["status"] == "committed"
            && store.Purchases["package-receipt-first"].PurchaseState == "granted", "First package grant records its count in the wallet");
        var freshToken = firstPackage with { Key = "package-fresh", InputHash = "package-fresh",
            Purchase = store.Verified("package-receipt-fresh", openingOwner) };
        Check((string)(await service.CommitAsync(openingOwner, freshToken))["status"] == "purchase_limit"
            && store.Purchases["package-receipt-fresh"].PurchaseState == "verified" && await store.ReadOperation(freshToken.Key) == null,
            "A fresh token cannot bypass an account limit and stays verified for review");
        string weekKey = ShopExchange.PackageCountKey("package_weekly_growth", "2026-11-30");
        var packagePlan = new EconomyPlan("package-a", "google_purchase", "package-a", Diamond: 1,
            Purchase: store.Verified("package-receipt-a", openingOwner, "2026-11-30"), PackageLimit: new PackagePurchaseLimit(weekKey, 1, () => boundary));
        var anotherPackage = packagePlan with { Key = "package-b", InputHash = "package-b",
            Purchase = store.Verified("package-receipt-b", openingOwner, "2026-11-30") };
        var packageResults = await Task.WhenAll(service.CommitAsync(openingOwner, packagePlan), service.CommitAsync(openingOwner, anotherPackage));
        Check(packageResults.Count(x => (string)x["status"] == "committed") == 1 &&
            packageResults.Count(x => (string)x["status"] == "purchase_limit") == 1 &&
            (await store.ReadState(openingOwner)).Diamond == 2, "Concurrent receipts cannot exceed the package limit");
        var settled = (string)packageResults[0]["status"] == "committed" ? packagePlan : anotherPackage;
        int PackageCount(EconomyState wallet, string key) => (int?)JObject.Parse(wallet.PackageCounts)[key] ?? 0;
        Check((string)(await service.CommitAsync(openingOwner, settled))["status"] == "committed"
            && PackageCount(await store.ReadState(openingOwner), weekKey) == 1, "Package replay does not increment the tally");
        Check(store.Purchases[settled.Purchase.ReceiptId].PackagePeriod == "2026-11-30", "Granted package keeps its server-selected period");

        string oldWeek = ShopExchange.PackageCountKey("package_weekly_growth", "2026-09-28");
        string keptWeek = ShopExchange.PackageCountKey("package_weekly_growth", "2026-10-12");
        foreach (var (key, label) in new[] { (oldWeek, "old"), (keptWeek, "kept") })
            await service.CommitAsync(openingOwner, new EconomyPlan("history-" + label, "fixture", label,
                PackageLimit: new PackagePurchaseLimit(key, 9, () => boundary.AddDays(-70))));
        var nextWeek = new EconomyPlan("package-next-week", "fixture", "next-week",
            PackageLimit: new PackagePurchaseLimit(ShopExchange.PackageCountKey("package_weekly_growth", "2026-12-07"), 1,
                () => boundary.AddDays(7)));
        Check((string)(await service.CommitAsync(openingOwner, nextWeek))["status"] == "committed", "Next week's package commits");
        var history = JObject.Parse((await store.ReadState(openingOwner)).PackageCounts);
        Check(history[oldWeek] == null && (int)history[keptWeek] == 1 && (int)history[accountKey] == 1 && (int)history[weekKey] == 1,
            "Weekly counts older than eight weeks are pruned while account limits are kept");
        var stalePackage = new EconomyPlan("package-stale", "google_purchase", "package-stale", Diamond: 1,
            Purchase: store.Verified("package-receipt-stale", openingOwner),
            PackageLimit: new PackagePurchaseLimit(oldWeek, 1, () => boundary.AddDays(7)));
        Check((string)(await service.CommitAsync(openingOwner, stalePackage))["status"] == "review_required"
            && store.Purchases["package-receipt-stale"].PurchaseState == "verified" && await store.ReadOperation(stalePackage.Key) == null,
            "A weekly period older than the kept history goes to review instead of a reset count");

        const string refundOwner = "refund-account";
        var originalGrant = store.Verified("refund-receipt", refundOwner);
        var originalPayment = new EconomyPlan("refund-seed", "google_purchase", "verified", Diamond: 100, Purchase: originalGrant);
        await service.CommitAsync(refundOwner, originalPayment, allowNewAccount: true);
        var refund = new EconomyPlan("refund-operation", "google_refund", originalGrant.ReceiptId, Diamond: -100,
            Purchase: originalGrant, Refund: true);
        store.DropNextResponse = true;
        var refunds = await Task.WhenAll(service.CommitAsync(refundOwner, refund), service.CommitAsync(refundOwner, refund));
        Check(refunds.All(x => (string)x["status"] == "committed") && (await store.ReadState(refundOwner)).Diamond == 0
            && store.Purchases["refund-receipt"].PurchaseState == "revoked",
            "Repeated void processing with a lost ACK reverses the paid grant once and revokes the purchase");
        var spent = new EconomyPlan("refund-spent", "google_refund", "spent-diamond", Diamond: -100, Refund: true);
        // 2026-12-09 결정: 이미 쓴 재화의 환불 회수는 잔액을 마이너스로 남긴다.
        Check((string)(await service.CommitAsync(refundOwner, spent))["status"] == "committed"
            && (await store.ReadState(refundOwner)).Diamond == -100, "An insolvent refund leaves a negative balance");
        string Status(JObject result) => (string)result["status"];
        DateTimeOffset now;

        var rewards = Attendance.ParseRewards(JArray.Parse("""
            [{"currency":"Stamina","amount":10},{"currency":"Gold","amount":500},{"currency":"Diamond","amount":10},
             {"currency":"Stamina","amount":15},{"currency":"Gold","amount":1000},{"currency":"Diamond","amount":20},
             {"currency":"Diamond","amount":50}]
            """));
        Check(rewards?.Length == 7 && Attendance.ParseRewards(new JArray()) == null, "Exactly seven positive server rewards are required");
        const string visitor = "attendance-test-account";
        await service.CommitAsync(visitor, new EconomyPlan("attendance-test-opening", "fixture", "fixture", Stamina: 2), allowNewAccount: true);
        now = DateTimeOffset.Parse("2026-11-30T19:59:59Z");
        async Task<JObject> Visit()
        {
            var wallet = await service.ReadStateAsync(visitor);
            return await Attendance.RecordVisitAsync(service, visitor,
                new JObject { ["status"] = "ready", ["snapshot"] = wallet.Snapshot() }, now, rewards);
        }
        Task<JObject> ClaimDay(int number, Guid? requestId = null) => Attendance.ClaimAsync(service, visitor,
            new JObject { ["claimNumber"] = number, ["requestId"] = (requestId ?? Guid.NewGuid()).ToString("N") }, now, rewards);
        var attendanceRequest = Guid.NewGuid();
        Check(Status(await Attendance.ClaimAsync(service, visitor,
            new JObject { ["claimNumber"] = 1, ["requestId"] = attendanceRequest.ToString("N") }, now, null)) == "attendance_not_configured"
            && await store.ReadOperation(EconomyService.RequestKey(visitor, RequestId.Parse(attendanceRequest.ToString("N"), now))) == null,
            "Unconfigured attendance does not create a retry record");
        Check(Status(await ClaimDay(1, attendanceRequest)) == "attendance_not_available", "Claim requires an observed server visit");
        await Task.WhenAll(Visit(), Visit());
        Check((await service.ReadStateAsync(visitor)).AttendanceVisits == 1, "Two devices count one visit per server day");
        now = now.AddSeconds(1);
        Check(Attendance.Day(now) == "2026-12-01" && Status(await ClaimDay(1)) == "attendance_not_available",
            "KST 05:00 changes the day; the new day requires a visit");
        await Visit();
        now = now.AddDays(5);
        await Visit();
        Check((await service.ReadStateAsync(visitor)).AttendanceVisits == 3, "Skipped dates are not credited and visits accumulate");
        Check(Status(await ClaimDay(2)) == "attendance_not_available", "Claim cannot skip an ordinal");
        store.DropNextResponse = true;
        var dailyClaims = await Task.WhenAll(ClaimDay(1, attendanceRequest), ClaimDay(1));
        var progress = await service.ReadStateAsync(visitor);
        Check(dailyClaims.All(result => Status(result) == "committed") && progress.Stamina == 12 && progress.AttendanceClaims == 1,
            "Concurrent attendance claims and a lost response yield one atomic stamina payout");
        Check(Status(await ClaimDay(2, attendanceRequest)) == "operation_conflict",
            "A retry can recover the same attendance claim but cannot change its ordinal");
        Check(Status(await ClaimDay(2)) == "committed" && Status(await ClaimDay(3)) == "committed"
            && Status(await ClaimDay(4)) == "attendance_not_available", "Banked visits can be used in order");
        for (int number = 4; number <= 8; number++)
        {
            now = now.AddDays(1);
            await Visit();
            Check(Status(await ClaimDay(number)) == "committed", "Attendance ordinal commits: " + number);
        }
        progress = await service.ReadStateAsync(visitor);
        Check(progress.AttendanceClaims == 8 && progress.Stamina == 37 && progress.Gold == 1500 && progress.Diamond == 80,
            "After day seven the server returns to day one with correct state and balances");
        now = now.AddDays(2);
        await Visit();
        string mostRecentDay = Attendance.Day(now);
        now = now.AddSeconds(-1);
        await Visit();
        await Visit();
        progress = await service.ReadStateAsync(visitor);
        Check(progress.AttendanceVisits == 10 && progress.AttendanceVisitDay == mostRecentDay,
            "An in-flight visit before reset counts once even when the later visit commits first");

        Console.WriteLine($"PASS {passed} economy checks");
    }

    internal sealed class Store : IEconomyStore
    {
        private readonly object gate = new();
        private readonly Dictionary<string, EconomyState> states = new();
        internal readonly Dictionary<string, EconomyOperation> Operations = new();
        internal readonly Dictionary<string, IapPurchase> Purchases = new();
        internal bool DropNextResponse;

        // Mirrors Function.cs: a purchase row reaches "verified" before the economy commit.
        internal IapPurchase Verified(string receiptId, string purchaseOwner, string period = null)
        {
            var row = new IapPurchase { ReceiptId = receiptId, Owner = purchaseOwner, PurchaseState = "verified", StoreState = "pending" };
            lock (gate) Purchases.Add(receiptId, row);
            return new IapPurchase { ReceiptId = receiptId, Owner = purchaseOwner, PurchaseState = "verified", PackagePeriod = period };
        }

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

        // Each conditional update must match its row, otherwise the whole transaction is rejected.
        public async Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, IapPurchase purchase, bool refund)
        {
            await Task.Yield();
            lock (gate)
            {
                if (states.GetValueOrDefault(next.Owner)?.Revision != current?.Revision || Operations.ContainsKey(operation.Key)) return false;
                IapPurchase row = null;
                if (purchase != null && (!Purchases.TryGetValue(purchase.ReceiptId, out row) || row.Owner != next.Owner
                    || row.PurchaseState != (refund ? "granted" : "verified"))) return false;
                states[next.Owner] = next;
                Operations.Add(operation.Key, operation);
                if (row != null)
                {
                    row.PurchaseState = refund ? "revoked" : "granted";
                    if (refund) { row.StoreState = "refunded"; row.RevokedAt = operation.CommittedAt; }
                    else { row.GrantedAt = operation.CommittedAt; row.PackagePeriod = purchase.PackagePeriod; }
                }
                if (!DropNextResponse) return true;
                DropNextResponse = false;
                return false;
            }
        }

        public async Task<bool> TryInsertOperation(EconomyOperation operation)
        {
            await Task.Yield();
            lock (gate) return Operations.TryAdd(operation.Key, operation);
        }

        // 실제 저장소와 같은 조건식으로 지운다.
        public async Task<int> DeleteExpiredOperations(string owner, long cutoffUnix)
        {
            await Task.Yield();
            var expired = EconomyService.ExpiredOperation(owner, cutoffUnix).Compile();
            lock (gate)
            {
                var keys = Operations.Values.Where(expired).Select(o => o.Key).ToList();
                foreach (var key in keys) Operations.Remove(key);
                return keys.Count;
            }
        }
    }
}
