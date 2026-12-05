using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal static class SpendBatchChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "spend-account";
        var store = new EconomyChecks.Store();
        var economy = new EconomyService(store);
        await economy.CommitAsync(owner, new EconomyPlan("open-spend-test", "open", "open", Diamond: 200), allowNewAccount: true);

        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var now = DateTimeOffset.UtcNow;
        var chart = new JArray(new Dictionary<string, int>
        {
            ["Stamina.StageEntryCost"] = 5, ["Stamina.DefaultMax"] = 30, ["Stamina.RecoveryIntervalSeconds"] = 300,
            ["Stamina.RefillAmount"] = 30, ["Stamina.RefillDiamondCost"] = 50,
            ["Battle.GoldPerBoss"] = 0, ["Battle.EssencePerBoss"] = 0
        }.Select(pair => new JObject { ["Key"] = pair.Key, ["Value"] = pair.Value }));
        var exchange = new ShopExchange.Offer(1, "Gold", 20, 100, "Diamond", "Gold", 0);
        var daily = new ShopExchange.Offer(2, "Daily", 100, 3, "Gold", "Essence", 1);
        var ad = new ShopExchange.Offer(3, "Daily", 0, 2, "Ad", "Diamond", 1);

        static string NewId() => Guid.NewGuid().ToString("N");
        static string Status(JObject response) => (string)response["status"];
        JObject Shop(ShopExchange.Offer offer) => JObject.Parse(new JObject
        {
            ["operation"] = offer.Section == "Daily" ? "buy_daily" : "buy_exchange",
            ["requestId"] = NewId(), ["offerId"] = offer.Id, ["quote"] = offer.Quote,
            ["day"] = DailyShopPurchase.DayAt(now)
        }.ToString(Formatting.None));
        JObject Refill(int cost = 50, int amount = 30) => new()
        {
            ["operation"] = BattleRun.Refill, ["requestId"] = NewId(), ["expectedCost"] = cost, ["expectedAmount"] = amount
        };
        JObject Entry(int cost = 5) => new() { ["operation"] = BattleRun.Entry, ["runId"] = NewId(), ["expectedCost"] = cost };
        Task<JObject> Send(JArray items, bool haveChart = true, bool asText = true, string account = owner) =>
            SpendBatch.ApplyAsync(economy, account,
                new JObject { ["items"] = asText ? new JValue(items.ToString(Formatting.None)) : (JToken)items }, "DEV", now,
                name => haveChart && name == "DEV_OutgameBalance" ? chart : null,
                (_, isDaily) => isDaily ? new() { [daily.Id] = daily, [ad.Id] = ad } : new() { [exchange.Id] = exchange });

        var refill = Refill();
        var entry = Entry();
        var mixed = new JArray(Shop(exchange), Shop(daily), Shop(ad), refill, entry);
        var result = await Send(mixed);
        var state = result["snapshot"];
        Check(Status(result) == "committed" && (int)state["diamond"] == 132 && (int)state["stamina"] == 55
            && (int)state["gold"] == 0 && (int)state["essence"] == 3, "Mixed batch uses server prices and credits earlier steps in order");
        long revision = (long)state["revision"];
        Check((long)(await Send(mixed, asText: false))["snapshot"]["revision"] == revision, "Whole batch replay does not charge twice");

        var denied = new JArray(Shop(exchange), Shop(daily), Entry());
        var refused = await Send(denied);
        Check(Status(refused) == "rejected" && (int)refused["index"] == 1 && (string)refused["reason"] == "purchase_limit"
            && (int)refused["snapshot"]["stamina"] == 55 && (int)refused["snapshot"]["gold"] == 100,
            "Rejection preserves the committed prefix and never runs the suffix");
        Check((long)(await Send(denied))["snapshot"]["revision"] == revision + 1, "Lost rejection response replays the same prefix");

        var interrupted = new JArray(Shop(exchange), Refill(), Entry());
        Check(Status(await Send(interrupted, haveChart: false)) == "retry" && (await store.ReadState(owner)).Gold == 200
            && (await store.ReadState(owner)).Stamina == 55, "An unavailable chart preserves the prefix and pauses the suffix");
        Check(Status(await Send(interrupted)) == "committed" && (await store.ReadState(owner)).Stamina == 80
            && (await store.ReadState(owner)).Gold == 200, "A retry resumes after the already committed exchange");

        var badQuote = await Send(new JArray(Refill(cost: 1), Entry()));
        Check((string)badQuote["reason"] == "offer_changed" && (int)badQuote["index"] == 0
            && (await store.ReadState(owner)).Stamina == 80, "A stale refill quote cannot set the server price");
        Check((string)(await Send(new JArray(Entry(cost: 1))))["reason"] == "offer_changed", "Stale entry cost is rejected");
        Check((string)(await Send(new JArray(new JObject { ["operation"] = "grant" }, Entry())))["reason"] == "invalid_request",
            "An unrelated operation is refused");
        Check((string)(await Send(new JArray(new JObject
            { ["operation"] = "buy_exchange", ["offerId"] = JObject.Parse("{\"n\":99999999999999999999}")["n"], ["requestId"] = NewId() })))["reason"]
            == "invalid_request", "Unrepresentable offer IDs are refused");
        Check(Status(await Send(new JArray())) == "invalid_request"
            && Status(await Send(new JArray(Enumerable.Range(0, 31).Select(_ => Entry())))) == "invalid_request",
            "Empty and oversized batches are refused");
        Check(Status(await Send(new JArray(Entry()), account: "another-account")) == "retry"
            && await store.ReadState("another-account") == null, "Batch does not create or use another wallet");

        Console.WriteLine($"Spend batch checks passed: {passed}");
    }
}
