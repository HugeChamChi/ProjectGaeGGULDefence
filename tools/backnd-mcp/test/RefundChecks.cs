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
        Check(IapRefund.ReadPending(list).Count == 6, "Only pending rows with our details are read");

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
        Check(IapRefund.ReadPending(odd).Count == 0, "Malformed rows are skipped without failing the snapshot");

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
        Console.WriteLine($"PASS {passed} refund checks");
    }
}
