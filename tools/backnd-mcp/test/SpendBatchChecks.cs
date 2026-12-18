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

        // Attendance claims share the batch order: the claimed gold can pay for the next item in the same batch.
        var rewards = Attendance.ParseRewards(JArray.Parse("""
            [{"currency":"Gold","amount":100},{"currency":"Diamond","amount":10},{"currency":"Stamina","amount":5},
             {"currency":"Gold","amount":200},{"currency":"Gold","amount":300},{"currency":"Diamond","amount":20},
             {"currency":"Diamond","amount":50}]
            """));
        Task<JObject> SendAt(JArray items, string account, DateTimeOffset time) => SpendBatch.ApplyAsync(economy, account,
            new JObject { ["items"] = items.ToString(Formatting.None) }, "DEV", time,
            name => name == "DEV_OutgameBalance" ? chart : null,
            (_, isDaily) => isDaily ? new() { [daily.Id] = daily } : new() { [exchange.Id] = exchange }, rewards);
        async Task Visit(string account, DateTimeOffset time) => await Attendance.RecordVisitAsync(economy, account,
            new JObject { ["status"] = "ready", ["snapshot"] = (await store.ReadState(account)).Snapshot() }, time, rewards);
        static JObject Claim(int number, string day, string requestId = null) => new()
        {
            ["operation"] = Attendance.Claim, ["requestId"] = requestId ?? NewId(), ["claimNumber"] = number, ["day"] = day
        };

        const string attendee = "spend-attendance-account";
        await economy.CommitAsync(attendee, new EconomyPlan("open-spend-attendance", "open", "open", Diamond: 1), allowNewAccount: true);
        await Visit(attendee, now);
        string today = Attendance.Day(now);
        Check(Status(await SendAt(new JArray(Shop(daily), Claim(1, today)), attendee, now)) == "rejected"
            && (await store.ReadState(attendee)).AttendanceClaims == 0, "A purchase queued before the claim cannot use its gold");
        var claimFirst = new JArray(Claim(1, today), Shop(daily));
        var claimed = await SendAt(claimFirst, attendee, now);
        Check(Status(claimed) == "committed" && (int)claimed["snapshot"]["gold"] == 0 && (int)claimed["snapshot"]["essence"] == 3
            && (int)claimed["snapshot"]["attendanceClaims"] == 1, "Claim then purchase in one batch commits in queue order");
        long attended = (long)claimed["snapshot"]["revision"];
        Check((long)(await SendAt(claimFirst, attendee, now))["snapshot"]["revision"] == attended,
            "Resending the batch replays the claim and the purchase once");
        var again = await SendAt(new JArray(Claim(1, today)), attendee, now);
        Check(Status(again) == "committed" && (long)again["snapshot"]["revision"] == attended
            && (await store.ReadState(attendee)).Gold == 0, "A second device claiming the same ordinal is paid once");
        var refusedClaim = await SendAt(new JArray(Claim(2, today), Shop(exchange)), attendee, now);
        Check(Status(refusedClaim) == "rejected" && (int)refusedClaim["index"] == 0
            && (string)refusedClaim["reason"] == "attendance_not_available" && (int)refusedClaim["snapshot"]["attendanceClaims"] == 1
            && (int)refusedClaim["snapshot"]["diamond"] == 1, "An already-claimed day is refused with the server snapshot and stops the suffix");
        Check((string)(await SendAt(new JArray(Claim(2, today)), attendee, now))["reason"] == "attendance_not_available"
            && (await store.ReadState(attendee)).AttendanceClaims == 1, "The refused claim stays refused on retransmission");

        const string lateAttendee = "spend-attendance-boundary";
        await economy.CommitAsync(lateAttendee, new EconomyPlan("open-spend-boundary", "open", "open", Diamond: 1), allowNewAccount: true);
        var beforeReset = DateTimeOffset.Parse("2026-11-30T19:59:30Z");
        await Visit(lateAttendee, beforeReset);
        string shownDay = Attendance.Day(beforeReset);
        var afterReset = beforeReset.AddSeconds(40);
        Check(Attendance.Day(afterReset) != shownDay
            && (string)(await SendAt(new JArray(Claim(1, Attendance.Day(afterReset))), lateAttendee, afterReset))["reason"]
                == "attendance_not_available", "The new day still requires a server visit");
        Check((string)(await SendAt(new JArray(Claim(1, shownDay)), lateAttendee, afterReset.AddDays(1)))["reason"]
            == "attendance_not_available", "A claim older than the previous server day is refused");
        string lateId = NewId();
        var late = await SendAt(new JArray(Claim(1, shownDay, lateId)), lateAttendee, afterReset);
        Check(Status(late) == "committed" && (int)late["snapshot"]["gold"] == 100
            && (string)late["snapshot"]["attendanceClaimDay"] == shownDay, "A claim shown before reset commits when the batch arrives after it");
        Check(Status(await SendAt(new JArray(Claim(1, shownDay, lateId)), lateAttendee, afterReset.AddDays(3))) == "committed"
            && (await store.ReadState(lateAttendee)).Gold == 100, "A committed claim replays even after its day window closed");
        // The popup or a restart can record the new visit before the queued claim from the previous day arrives.
        string retryId = NewId();
        Check((string)(await SendAt(new JArray(Claim(2, shownDay, retryId)), lateAttendee, afterReset))["reason"]
            == "attendance_not_available", "A previous-day claim still needs an unclaimed visit");
        await Visit(lateAttendee, afterReset);
        var afterVisit = await SendAt(new JArray(Claim(2, shownDay, retryId)), lateAttendee, afterReset);
        Check(Status(afterVisit) == "committed" && (int)afterVisit["snapshot"]["attendanceClaims"] == 2
            && (int)afterVisit["snapshot"]["diamond"] == 11 && (string)afterVisit["snapshot"]["attendanceVisitDay"] == Attendance.Day(afterReset)
            && (string)afterVisit["snapshot"]["attendanceClaimDay"] == Attendance.Day(afterReset),
            "A refused request ID succeeds later, and a previous-day claim commits after a newer visit");
        Check((string)(await SendAt(new JArray(Claim(3, Attendance.Day(afterReset))), lateAttendee, afterReset))["reason"]
            == "attendance_not_available", "Claims never exceed recorded visits");
        Check(Status(await Attendance.ClaimAsync(economy, lateAttendee,
                new JObject { ["claimNumber"] = 3, ["requestId"] = retryId }, afterReset, rewards)) == "operation_conflict",
            "A request ID stays bound to its ordinal");
        await Visit(lateAttendee, afterReset.AddDays(1));
        string singleId = NewId();
        var single = await Attendance.ClaimAsync(economy, lateAttendee,
            new JObject { ["claimNumber"] = 3, ["requestId"] = singleId }, afterReset.AddDays(1), rewards);
        Check(Status(single) == "committed" && (long)(await SendAt(new JArray(Claim(3, Attendance.Day(afterReset.AddDays(1)), singleId)),
                lateAttendee, afterReset.AddDays(1)))["snapshot"]["revision"] == (long)single["snapshot"]["revision"],
            "A batch resend of a single-path claim with the same request ID replays it");
        Check(Status(await Attendance.ClaimAsync(economy, lateAttendee,
                new JObject { ["claimNumber"] = 4, ["requestId"] = NewId() }, afterReset.AddDays(2), rewards)) == "attendance_not_available",
            "The single path still requires today's visit");
        Check((string)(await SpendBatch.ApplyAsync(economy, lateAttendee,
                new JObject { ["items"] = new JArray(Claim(4, Attendance.Day(afterReset))).ToString(Formatting.None) }, "DEV", afterReset,
                _ => chart))["reason"] == "attendance_not_configured", "Batch attendance needs the server reward table");

        Console.WriteLine($"Spend batch checks passed: {passed}");
    }
}
