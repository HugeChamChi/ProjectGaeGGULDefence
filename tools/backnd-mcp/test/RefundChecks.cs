using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

internal static class RefundChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "refund-account", env = "DEV";
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        string orderA = "GPA.1111", orderB = "GPA.2222", orderC = "GPA.3333";
        IapPurchase Grantable(string id, string order, int diamond, bool ads)
        {
            store.Verified(id, owner);
            var row = store.Purchases[id];
            row.OrderHash = GoogleReceipt.Hash(order); row.ProductId = "p-" + id;
            row.GrantPayload = IapPurchase.SerializeGrantPayload(diamond, 0, 0, ads);
            return new IapPurchase { ReceiptId = id, Owner = owner, PurchaseState = "verified", OrderHash = row.OrderHash,
                ProductId = row.ProductId, GrantPayload = row.GrantPayload };
        }
        var a = Grantable("receipt-a", orderA, 500, false);
        var b = Grantable("receipt-b", orderB, 0, true);
        Check((string)(await service.CommitAsync(owner, new EconomyPlan("grant-a", "google_purchase", "a", Diamond: 500, Purchase: a), true))["status"] == "committed", "seed a");
        Check((string)(await service.CommitAsync(owner, new EconomyPlan("grant-b", "google_purchase", "b", UnlockRemoveAds: true, Purchase: b)))["status"] == "committed", "seed b");
        // 다이아 400을 써서 100만 남긴다.
        Check((string)(await service.CommitAsync(owner, new EconomyPlan("spend", "shop_exchange", "s", Diamond: -400)))["status"] == "committed", "spend");
        // 지급 전 환불(verified) 행.
        Grantable("receipt-c", orderC, 300, false);

        string Detail(string id, string who = owner, string e = env) => new JObject
            { ["ggdReceipt"] = id, ["ggdOwner"] = GoogleReceipt.Hash(who), ["ggdEnvironment"] = e }.ToString();
        var list = new JObject { ["rows"] = new JArray(
            new JObject { ["orderID"] = orderA, ["orderStatus"] = "REFUNDED", ["details"] = Detail("receipt-a") },
            new JObject { ["orderID"] = orderB, ["orderStatus"] = "NOTIFICATION_SENT", ["details"] = Detail("receipt-b") },
            new JObject { ["orderID"] = orderC, ["orderStatus"] = "REFUNDED", ["details"] = Detail("receipt-c") },
            new JObject { ["orderID"] = "GPA.9", ["orderStatus"] = "REFUND_COMPLETED", ["details"] = Detail("receipt-a") },
            new JObject { ["orderID"] = orderA, ["orderStatus"] = "REFUNDED", ["details"] = Detail("receipt-a", "someone-else") },
            new JObject { ["orderID"] = "GPA.forged", ["orderStatus"] = "REFUNDED", ["details"] = Detail("receipt-a") },
            new JObject { ["orderID"] = orderA, ["orderStatus"] = "REFUNDED", ["details"] = Detail("receipt-a", owner, "LIVE") },
            new JObject { ["orderID"] = "GPA.other", ["orderStatus"] = "REFUNDED", ["details"] = "{\"itemId\":\"x\"}" }) };
        var refundRows = IapRefund.ReadRefundRows(list);
        Check(refundRows.Count == 7 && refundRows.Count(row => row.Pending) == 6,
            "Refunded rows with our details are read whatever their handling status; six still need the completed mark");

        var completed = new List<string>();
        Task<int> Sync() => IapRefund.SyncAsync(service, owner, env,
            id => Task.FromResult(store.Purchases.GetValueOrDefault(id)),
            id => Task.FromResult(store.Purchases.Values.Any(x => x.ReceiptId != id && x.PurchaseState == "granted"
                && IapPurchase.TryParseGrantPayload(x.GrantPayload, out _, out _, out _, out bool ads) && ads)),
            (id, state) =>
            {
                var row = store.Purchases[id];
                if (row.PurchaseState != state) return Task.FromResult(false);
                row.PurchaseState = "voided"; return Task.FromResult(true);
            },
            (limit, offset) => offset == 0 ? list : new JObject { ["rows"] = new JArray() },
            completed.Add);

        Check(await Sync() == 3, "Three refunds handled");
        var state = await store.ReadState(owner);
        Check(state.Diamond == -400, "Spent diamonds stay as a negative balance");
        Check(!state.RemoveAds, "Refunded remove-ads is revoked");
        Check(store.Purchases["receipt-a"].PurchaseState == "revoked" && store.Purchases["receipt-c"].PurchaseState == "voided",
            "Granted and ungranted refunded rows are revoked");
        Check(completed.SequenceEqual(new[] { orderA, orderB, orderC }), "Only owned, matching orders are marked completed");

        completed.Clear();
        Check(await Sync() == 3 && (await store.ReadState(owner)).Diamond == -400, "A repeated list never revokes twice");

        // 마이너스 잔액: 차감은 막고 지급은 받는다.
        Check((string)(await service.CommitAsync(owner, new EconomyPlan("spend-2", "shop_exchange", "s2", Diamond: -1)))["status"] == "insufficient_balance",
            "Negative balance blocks spending");
        Check((string)(await service.CommitAsync(owner, new EconomyPlan("gold-spend", "shop_exchange", "g", Gold: 0, Diamond: 0, Essence: 0, Items: null, Stamina: 0)))["status"] == "committed",
            "Unrelated actions still commit while diamonds are negative");
        Check((string)(await service.CommitAsync(owner, new EconomyPlan("refill", "attendance", "r", Diamond: 50)))["status"] == "committed"
            && (await store.ReadState(owner)).Diamond == -350, "Grants pay back the debt");

        // 다른 결제가 광고 제거를 주고 있으면 유지한다.
        var store2 = new EconomyChecks.Store();
        var service2 = new EconomyService(store2);
        var p1 = new IapPurchase { ReceiptId = "x1", Owner = owner, PurchaseState = "granted", GrantPayload = IapPurchase.SerializeGrantPayload(0, 0, 0, true) };
        Check(IapRefund.Plan(p1, env, otherRemoveAds: true).RevokeRemoveAds == false
            && IapRefund.Plan(p1, env, otherRemoveAds: false).RevokeRemoveAds, "Remove-ads kept when another payment still grants it");
        Check(IapRefund.Plan(new IapPurchase { ReceiptId = "bad", GrantPayload = "{}" }, env, false) == null, "Unreadable payload is not revoked");
        var odd = new JObject { ["rows"] = new JArray(
            new JObject { ["orderID"] = "GPA.x", ["orderStatus"] = "REFUNDED", ["details"] = new JObject { ["ggdReceipt"] = new JObject() }.ToString() },
            new JObject { ["orderID"] = new JArray(), ["orderStatus"] = "REFUNDED", ["details"] = "{}" },
            new JObject { ["orderID"] = "GPA.y", ["orderStatus"] = "REFUNDED", ["details"] = "not json" }) };
        Check(IapRefund.ReadRefundRows(odd).Count == 0, "Malformed rows are skipped without failing the snapshot");

        // 지급 전 환불을 막으려는 사이 지급이 끝나면 다시 읽어 회수한다.
        var store3 = new EconomyChecks.Store();
        var service3 = new EconomyService(store3);
        store3.Verified("race", owner);
        var race = store3.Purchases["race"];
        race.OrderHash = GoogleReceipt.Hash("GPA.race"); race.ProductId = "p"; race.GrantPayload = IapPurchase.SerializeGrantPayload(70, 0, 0, false);
        bool flipped = false;
        int raced = await IapRefund.SyncAsync(service3, owner, env,
            // 실제 DB처럼 읽은 시점의 사본을 돌려준다.
            id => Task.FromResult(store3.Purchases.TryGetValue(id, out var r) ? new IapPurchase { ReceiptId = r.ReceiptId, Owner = r.Owner,
                PurchaseState = r.PurchaseState, OrderHash = r.OrderHash, ProductId = r.ProductId, GrantPayload = r.GrantPayload } : null),
            id => Task.FromResult(false),
            async (id, state) =>
            {
                if (flipped) return false;
                flipped = true;
                // 다른 호출이 먼저 지급을 끝냈다.
                await service3.CommitAsync(owner, new EconomyPlan("grant-race", "google_purchase", "r", Diamond: 70,
                    Purchase: new IapPurchase { ReceiptId = "race", Owner = owner }), true);
                return false;
            },
            (limit, offset) => offset == 0 ? new JObject { ["rows"] = new JArray(new JObject { ["orderID"] = "GPA.race", ["orderStatus"] = "REFUNDED",
                ["details"] = Detail("race") }) } : null,
            _ => { });
        Check(raced == 1 && store3.Purchases["race"].PurchaseState == "revoked" && (await store3.ReadState(owner)).Diamond == 0,
            "A grant racing the void is revoked on the re-read");
        // 다른 게임 계정에서 복구한 광고 제거: 원구매 환불(다른 계정이 이미 완료 표시)이면 회수, 남은 복구 영수증이 있으면 유지.
        const string restorer = "restore-account";
        var store4 = new EconomyChecks.Store();
        var service4 = new EconomyService(store4);
        Check((string)(await service4.CommitAsync(restorer, new EconomyPlan("open", "open", "o"), true))["status"] == "committed", "seed restorer");
        Check((string)(await service4.CommitAsync(restorer, new EconomyPlan("restore-r", "remove_ads_restore", "r", UnlockRemoveAds: true)))["status"] == "committed",
            "seed restore");
        var refundedR = new JObject { ["rows"] = new JArray(new JObject { ["orderID"] = "GPA.r", ["orderStatus"] = "REFUND_COMPLETED",
            ["details"] = Detail("receipt-r", "original-buyer") }) };
        Task<int> SyncRestorer(params string[] restored) => IapRefund.SyncAsync(service4, restorer, env,
            id => Task.FromResult<IapPurchase>(null), id => Task.FromResult(false), (id, state) => Task.FromResult(false),
            (limit, offset) => offset == 0 ? refundedR : null, _ => { },
            () => Task.FromResult<IReadOnlyCollection<string>>(restored));
        Check(IapRefund.ReadRefundedReceipts(refundedR, env).SequenceEqual(new[] { "receipt-r" }) && !IapRefund.ReadRefundedReceipts(refundedR, "LIVE").Any(),
            "Completed refunds are read for restored accounts in the same environment");
        await SyncRestorer("receipt-r", "receipt-s");
        Check((await store4.ReadState(restorer)).RemoveAds, "Another unrefunded restore keeps remove-ads");
        await SyncRestorer("receipt-r");
        Check(!(await store4.ReadState(restorer)).RemoveAds, "Restore from a refunded receipt is revoked");

        // 유저는 자기 환불 행을 직접 완료·제외·기타로 바꿀 수 있다(Backend.Refund.UpdateRefundStatus). 처리 상태와 관계없이 회수한다.
        var store5 = new EconomyChecks.Store();
        var service5 = new EconomyService(store5);
        IapPurchase Seed5(string id, string order, int diamond)
        {
            store5.Verified(id, owner);
            var row = store5.Purchases[id];
            row.OrderHash = GoogleReceipt.Hash(order); row.ProductId = "p-" + id;
            row.GrantPayload = IapPurchase.SerializeGrantPayload(diamond, 0, 0, false);
            return new IapPurchase { ReceiptId = id, Owner = owner, PurchaseState = "verified", OrderHash = row.OrderHash,
                ProductId = row.ProductId, GrantPayload = row.GrantPayload };
        }
        foreach (var (id, order, diamond) in new[] { ("u-done", "GPA.u1", 100), ("u-excl", "GPA.u2", 200), ("u-other", "GPA.u3", 300), ("u-kept", "GPA.u4", 400), ("u-flip", "GPA.u5", 500),
            ("u-block", "GPA.u6", 600), ("u-block-refunded", "GPA.u7", 700) })
            Check((string)(await service5.CommitAsync(owner, new EconomyPlan("grant-" + id, "google_purchase", id, Diamond: diamond,
                Purchase: Seed5(id, order, diamond)), true))["status"] == "committed", "seed " + id);
        var selfMarked = new JObject { ["rows"] = new JArray(
            new JObject { ["orderID"] = "GPA.u1", ["orderStatus"] = "REFUND_COMPLETED", ["details"] = Detail("u-done") },
            new JObject { ["orderID"] = "GPA.u2", ["orderStatus"] = "REFUND_EXCLUDED", ["details"] = Detail("u-excl") },
            new JObject { ["orderID"] = "GPA.u3", ["orderStatus"] = "OTHER", ["details"] = Detail("u-other") },
            new JObject { ["orderID"] = "GPA.u4", ["orderStatus"] = "PURCHASED", ["details"] = Detail("u-kept") },
            // 문서상 SDK로는 PURCHASED로 못 바꾸지만, 바뀌어도 환불 발생 시각(refundAt)이 남으면 환불로 본다.
            new JObject { ["orderID"] = "GPA.u5", ["orderStatus"] = "PURCHASED", ["refundAt"] = "2026-12-17T01:02:03.000Z", ["details"] = Detail("u-flip") },
            // 운영자는 환불 전에 정상 결제를 차단 제외로 미리 등록할 수 있다(콘솔 가이드). 환불 시각이 없으면 정상 결제다.
            new JObject { ["orderID"] = "GPA.u6", ["orderStatus"] = "BLOCKING_EXCLUDED", ["details"] = Detail("u-block") },
            new JObject { ["orderID"] = "GPA.u7", ["orderStatus"] = "BLOCKING_EXCLUDED", ["refundAt"] = "2026-12-17T01:02:03.000Z", ["details"] = Detail("u-block-refunded") }) };
        var marked5 = new List<string>();
        Task<int> Sync5() => IapRefund.SyncAsync(service5, owner, env,
            id => Task.FromResult(store5.Purchases.GetValueOrDefault(id)), id => Task.FromResult(false),
            (id, state) => Task.FromResult(false), (limit, offset) => offset == 0 ? selfMarked : null, marked5.Add);
        await Sync5();
        var state5 = await store5.ReadState(owner);
        Check(state5.Diamond == 1000 && store5.Purchases["u-done"].PurchaseState == "revoked" && store5.Purchases["u-excl"].PurchaseState == "revoked"
            && store5.Purchases["u-other"].PurchaseState == "revoked" && store5.Purchases["u-kept"].PurchaseState == "granted"
            && store5.Purchases["u-flip"].PurchaseState == "revoked" && store5.Purchases["u-block"].PurchaseState == "granted"
            && store5.Purchases["u-block-refunded"].PurchaseState == "revoked",
            "Refunds the user already marked completed, excluded or other are still revoked; purchased or pre-registered block-excluded rows are kept unless they carry a refund time");
        Check(marked5.Count == 0, "Rows that are no longer pending are not marked again");
        await Sync5();
        Check((await store5.ReadState(owner)).Diamond == 1000, "Self-marked refunds are revoked only once");

        // 환불 목록은 유저 단위라 복구 계정의 목록에는 원구매 계정의 환불이 오지 않는다. 원구매 결제 행이 회수·무효면 복구분도 회수한다.
        const string restorer6 = "restore-account-6";
        var store6 = new EconomyChecks.Store();
        var service6 = new EconomyService(store6);
        Check((string)(await service6.CommitAsync(restorer6, new EconomyPlan("open", "open", "o"), true))["status"] == "committed", "seed restorer 6");
        Check((string)(await service6.CommitAsync(restorer6, new EconomyPlan("restore-6", "remove_ads_restore", "r", UnlockRemoveAds: true)))["status"] == "committed",
            "seed restore 6");
        var buyerRows = new Dictionary<string, IapPurchase>
        {
            ["receipt-live"] = new IapPurchase { ReceiptId = "receipt-live", Owner = "original-buyer", PurchaseState = "granted" },
            ["receipt-gone"] = new IapPurchase { ReceiptId = "receipt-gone", Owner = "original-buyer", PurchaseState = "revoked" },
        };
        Task<int> Sync6(params string[] restored) => IapRefund.SyncAsync(service6, restorer6, env,
            id => Task.FromResult(buyerRows.GetValueOrDefault(id)), id => Task.FromResult(false), (id, state) => Task.FromResult(false),
            (limit, offset) => new JObject { ["rows"] = new JArray() }, _ => { },
            () => Task.FromResult<IReadOnlyCollection<string>>(restored));
        await Sync6("receipt-live");
        Check((await store6.ReadState(restorer6)).RemoveAds, "A restore whose original payment is still granted keeps remove-ads");
        await Sync6("receipt-gone", "receipt-live");
        Check((await store6.ReadState(restorer6)).RemoveAds, "Another restore that is still granted keeps remove-ads");
        await Sync6("receipt-gone");
        Check(!(await store6.ReadState(restorer6)).RemoveAds, "A restore whose original payment was revoked is revoked without a refund row in this user's list");

        // 하루 1회 확인 문: 앱 플래그와 무관하게 서버가 계정·KST 05시 날짜마다 한 번 연다.
        var gateStore = new EconomyChecks.Store();
        var gate = new EconomyService(gateStore);
        var before5 = DateTimeOffset.Parse("2026-12-17T19:59:59Z"); // KST 12-18 04:59:59 → 12-17 기간
        var after5 = DateTimeOffset.Parse("2026-12-17T20:00:00Z");  // KST 12-18 05:00:00 → 12-18 기간
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", before5) == null && gateStore.Operations.Count == 0,
            "No wallet: the gate stays closed and writes nothing, so the first wallet visit that day still checks");
        Check((string)(await gate.CommitAsync("gate-a", new EconomyPlan("open-a", "open", "o"), true))["status"] == "committed", "seed gate-a");
        Check((string)(await gate.CommitAsync("gate-b", new EconomyPlan("open-b", "open", "o"), true))["status"] == "committed", "seed gate-b");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", before5) != null, "The first call of the day opens the check");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", before5.AddHours(-3)) == null, "A second call in the same 05:00 day does not");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-b", before5) != null, "Accounts have separate gates");
        Check(await IapRefund.OpenDailyCheckAsync(gate, "gate-a", after5) != null, "05:00 KST starts a new day");
        var marker = gateStore.Operations[EconomyService.HashParts(IapRefund.CheckAction, "gate-a", "2026-12-18")];
        Check(marker.Owner == "gate-a" && marker.Action == IapRefund.CheckAction && marker.Outcome == "checked"
            && !string.IsNullOrEmpty(marker.InputHash) && marker.Result == "{}" && !string.IsNullOrEmpty(marker.CommittedAt),
            "The gate row fills every NOT NULL column and is never a committed economy result");
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => IapRefund.OpenDailyCheckAsync(gate, "gate-b", after5)));
        Check(concurrent.Count(state => state != null) == 1, "Concurrent calls open the day's check once");
        var refusing = new EconomyService(new RefusingInserts(gateStore));
        Check(await IapRefund.OpenDailyCheckAsync(refusing, "gate-a", after5.AddDays(1)) == null,
            "If the gate row cannot be written the check is skipped instead of running unguarded");

        var guarded = new[] { "spend_batch", "upgrade_batch", "character_upgrade", "buy_exchange", "buy_daily", "stamina_refill" };
        var unguarded = new[] { "economy_snapshot", "entry_reserve", "battle_settle", "battle_ad_bonus", "attendance_claim", "mail_list", "mail_claim",
            "coupon_list", "coupon_claim", "mission_status", "mission_claim", "round_reward_status", "round_reward_claim", "restore_remove_ads",
            "status", "grant", "qa_status", "qa_grant", null };
        Check(guarded.All(IapRefund.GuardsSpend) && !unguarded.Any(IapRefund.GuardsSpend),
            "Exactly the actions that can spend diamonds check refunds first");
        Console.WriteLine($"PASS {passed} refund checks");
    }

    // 원장 표시 행 삽입이 늘 실패하는 저장소(키 충돌·DB 거절).
    internal sealed class RefusingInserts(EconomyChecks.Store inner) : IEconomyStore
    {
        public Task<EconomyState> ReadState(string owner) => inner.ReadState(owner);
        public Task<EconomyOperation> ReadOperation(string key) => inner.ReadOperation(key);
        public Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, IapPurchase purchase, bool refund) =>
            inner.TryCommit(current, next, operation, purchase, refund);
        public Task<bool> TryInsertOperation(EconomyOperation operation) => Task.FromResult(false);
        public Task<int> DeleteExpiredOperations(string owner, long cutoffUnix) => inner.DeleteExpiredOperations(owner, cutoffUnix);
    }
}
