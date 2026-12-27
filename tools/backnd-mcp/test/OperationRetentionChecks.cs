using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// 원장 보존 1단계: 날짜 표시 행(환불 확인 문·출석 방문·미션 방문)만 만료 시각을 갖는다.
// 2단계(2026-12-26): v2 요청 ID의 요청·최종 거절·수령 바인딩·전투 행도 그 ID의 보존 시각을 갖는다. v1 행과 수령·결제 근거는 영구(0)다.
internal static class OperationRetentionChecks
{
    internal static async Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        // KST 05시 날짜 2026-12-18은 2026-12-18T20:00Z에 끝나고, 7일 뒤부터 지울 수 있다.
        long dayExpiry = EconomyService.DayMarkerExpiry("2026-12-18");
        Check(dayExpiry == DateTimeOffset.Parse("2026-12-25T20:00:00Z").ToUnixTimeSeconds(), "Day markers expire 7 days after the 05:00 KST day ends");

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        const string owner = "retention-a", other = "retention-b";
        await service.CommitAsync(owner, new EconomyPlan("retention-open-a", "open", "o", Diamond: 10), allowNewAccount: true);
        await service.CommitAsync(other, new EconomyPlan("retention-open-b", "open", "o"), allowNewAccount: true);
        Check(store.Operations["retention-open-a"].ExpiresAt == 0, "Ordinary commits are permanent");
        await service.CommitAsync(owner, new EconomyPlan("retention-spend", "shop_exchange", "s", Diamond: -100));
        Check(store.Operations["retention-spend"].ExpiresAt == 0, "Final rejections of plans without request expiry are permanent");
        await service.BindClaimRequestAsync(owner, RequestId.Parse(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow), "coupon_claim", "f");
        var bindings = store.Operations.Values.Where(o => o.Outcome == "request_bound").ToList();
        Check(bindings.Count == 1 && bindings[0].ExpiresAt == 0, "v1 request bindings are permanent");

        var now = DateTimeOffset.Parse("2026-12-18T03:00:00Z"); // KST 12-18 12:00 → 12-18 기간
        Check(await IapRefund.OpenDailyCheckAsync(service, owner, now) != null, "seed gate");
        Check(store.Operations[EconomyService.HashParts(IapRefund.CheckAction, owner, "2026-12-18")].ExpiresAt == dayExpiry,
            "The daily refund gate expires with its day");
        Check(await service.TryInsertMarkerAsync(owner, "retention-slot", "remove_ads_restore_slot", "f", "reserved")
            && store.Operations["retention-slot"].ExpiresAt == 0, "Restore slots stay permanent");

        var rewards = Attendance.ParseRewards(JArray.Parse("""
            [{"currency":"Gold","amount":1},{"currency":"Gold","amount":1},{"currency":"Gold","amount":1},
             {"currency":"Gold","amount":1},{"currency":"Gold","amount":1},{"currency":"Gold","amount":1},
             {"currency":"Diamond","amount":1}]
            """));
        await Attendance.RecordVisitAsync(service, owner, new JObject { ["status"] = "ready", ["snapshot"] = (await store.ReadState(owner)).Snapshot() }, now, rewards);
        var visit = store.Operations.Values.Single(o => o.Owner == owner && o.Action == "attendance_visit");
        Check(visit.Outcome == "committed" && visit.ExpiresAt == dayExpiry, "Attendance visits expire with their day");
        Check((string)(await Attendance.ClaimAsync(service, owner, new JObject { ["claimNumber"] = 1, ["requestId"] = Guid.NewGuid().ToString("N") }, now, rewards))["status"] == "committed"
            && store.Operations.Values.Where(o => o.Action == Attendance.Claim).All(o => o.ExpiresAt == 0), "Attendance claims and their bindings stay permanent");

        // 지울 행: 같은 계정, 0 < 만료 ≤ 지금. 경계값은 지우고 1초 뒤는 남긴다.
        long cutoff = now.ToUnixTimeSeconds();
        void Seed(string key, string who, long expires) => store.Operations[key] = new EconomyOperation
        { Key = key, Owner = who, Action = "attendance_visit", InputHash = "h", Outcome = "committed", Result = "{}", CommittedAt = "t", ExpiresAt = expires };
        Seed("old-at-cutoff", owner, cutoff);
        Seed("old-later", owner, cutoff + 1);
        Seed("other-owner", other, cutoff);
        int before = store.Operations.Count;
        Check(await service.DeleteExpiredOperationsAsync(owner, now) == 1, "Exactly one expired row of this account is deleted");
        Check(!store.Operations.ContainsKey("old-at-cutoff") && store.Operations.ContainsKey("old-later") && store.Operations.ContainsKey("other-owner")
            && store.Operations.Count == before - 1, "Boundary row goes, the later row and the other account's row stay");
        Check(store.Operations.ContainsKey("retention-open-a") && store.Operations.ContainsKey("retention-slot")
            && store.Operations.Values.Any(o => o.Action == Attendance.Claim), "Permanent rows are never deleted");
        Check(await service.DeleteExpiredOperationsAsync(owner, now) == 0, "A second cleanup finds nothing");

        var failing = new EconomyService(new Cleanup(store, () => throw new InvalidOperationException("delete refused")));
        Check(await failing.DeleteExpiredOperationsAsync(owner, now) == -1, "A failed cleanup reports -1 instead of throwing");
        // 정리는 경제 요청 경로에 있다. 끝나지 않는 삭제도 상한 뒤 -2로 돌아온다.
        var hanging = new EconomyService(new Cleanup(store, () => new TaskCompletionSource<int>().Task));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Check(await hanging.DeleteExpiredOperationsAsync(owner, now, limitMs: 100) == -2 && watch.ElapsedMilliseconds < 2000,
            "A cleanup that never finishes stops waiting at the limit and reports -2");

        passed += await RequestExpiryAsync(rewards);
        Console.WriteLine($"PASS {passed} operation retention checks");
    }

    // 2단계: v2 ID는 발급 영업일(KST 05시)부터 30일 동안만 새로 실행하고, 원장 행은 하루 더 둔 뒤 지운다.
    private static async Task<int> RequestExpiryAsync(AttendanceReward[] rewards)
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        static string Guid32() => Guid.NewGuid().ToString("N");
        static string V2(string day) => "v2." + day + "." + Guid32();
        static string Status(JObject response) => (string)response["status"];

        // 발급 영업일 2026-12-26은 12-25T20:00Z(KST 05시)에 시작하고, 30일 뒤 2027-01-24T20:00Z부터 새로 실행하지 않는다.
        var now = DateTimeOffset.Parse("2026-12-26T03:00:00Z");
        var deadline = DateTimeOffset.Parse("2027-01-24T20:00:00Z");
        string guid = Guid32();
        var v2 = RequestId.Parse("v2.2026-12-26." + guid.ToUpperInvariant(), now);
        Check(v2 != null && v2.Text == "v2.2026-12-26." + guid && v2.Deadline == deadline && v2.ExpiresAt == deadline.AddDays(1).ToUnixTimeSeconds(),
            "v2 IDs normalize, end 30 days after the 05:00 KST issue day and keep their rows one more day");
        Check(!v2.ExpiredAt(deadline.AddSeconds(-1)) && v2.ExpiredAt(deadline), "The deadline itself is expired, one second before is not");
        var v1 = RequestId.Parse(guid.ToUpperInvariant(), now);
        Check(v1 != null && v1.Text == guid && v1.Deadline == null && v1.ExpiresAt == 0 && !v1.ExpiredAt(DateTimeOffset.MaxValue),
            "v1 GUIDs keep their old key and never expire without a switch date");
        Check(EconomyService.RequestKey("o", v1) == EconomyService.HashParts("request", "o", guid), "v1 request keys use the pre-v2 formula");
        var switchDate = DateTimeOffset.Parse("2027-03-01T00:00:00Z");
        var v1Late = RequestId.Parse(guid, now, switchDate.AddDays(30));
        Check(v1Late.ExpiresAt == 0 && !v1Late.ExpiredAt(switchDate.AddDays(30).AddSeconds(-1)) && v1Late.ExpiredAt(switchDate.AddDays(30)),
            "After the switch date v1 IDs expire 30 days later while their rows stay permanent");
        Check(RequestId.Parse("v2.2026-12-27." + guid, now) != null && RequestId.Parse("v2.2026-12-28." + guid, now) == null,
            "The next business day is accepted for clock skew, the day after is not");
        foreach (string bad in new[] { null, "", guid[..31], guid + "0", "v2.2026-02-30." + guid, "v2.2025-12-26." + guid,
            "v3.2026-12-26." + guid, "v2.2026-12-26-" + guid, "v2.26-12-2026." + guid, "v2.2026-12-26." + Guid.Empty.ToString("N"),
            Guid.Empty.ToString("N"), "v2.2026-12-26." + guid + "0", "v2.0001-01-01." + guid })
            Check(RequestId.Parse(bad, now) == null, "Rejects malformed request ID " + bad);
        Check(RequestId.AcceptsClient(1, now, null) && RequestId.AcceptsClient(2, now, null) && RequestId.AcceptsClient(1, switchDate.AddSeconds(-1), switchDate)
            && !RequestId.AcceptsClient(1, switchDate, switchDate) && RequestId.AcceptsClient(2, switchDate, switchDate)
            && !RequestId.AcceptsClient(null, now, null) && !RequestId.AcceptsClient(3, now, null),
            "Version 2 apps are always accepted, version 1 only before the switch date");
        // 전환일 형식: 배포 확인(functions.mjs economySwitchDate)과 같은 사례 목록을 읽는다.
        string cases = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../tools/backnd-mcp/test/switch-date-cases.json"));
        // 런타임 파일처럼 날짜 자동 변환 없이 읽는다(Function.cs의 DateParseHandling.None).
        using var caseReader = new JsonTextReader(new StringReader(File.ReadAllText(cases))) { DateParseHandling = DateParseHandling.None };
        foreach (var pair in JArray.Load(caseReader).Cast<JArray>())
        {
            string text = pair[0].Type == JTokenType.Null ? null : (string)pair[0], expected = (string)pair[1];
            bool parsed = RequestId.TryParseSwitch(text, out var until);
            Check(parsed == (expected != null) && (!parsed || until.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") == expected),
                "Switch date " + (text ?? "null") + " parses like the deploy check");
        }

        var store = new EconomyChecks.Store();
        var clock = now;
        var service = new EconomyService(store, clock: () => clock);
        var keep = DateTimeOffset.FromUnixTimeSeconds(v2.ExpiresAt);

        // 상점: 성공과 기록되는 최종 거절은 요청과 함께 지워지고, 기한 뒤에는 원장이 있으면 재생, 없으면 행 없이 거절한다.
        const string buyer = "expiry-shop";
        await service.CommitAsync(buyer, new EconomyPlan("expiry-open-shop", "open", "o", Diamond: 1000), allowNewAccount: true);
        var gold = new ShopExchange.Offer(1, "Gold", 20, 100, "Diamond", "Gold", 0);
        Dictionary<int, ShopExchange.Offer> Offers(string environment, bool daily) => new() { [gold.Id] = gold };
        Task<JObject> Buy(string id, string quote = null) => ShopExchange.BuyAsync(service, buyer,
            new JObject { ["requestId"] = id, ["offerId"] = gold.Id, ["quote"] = quote ?? gold.Quote }, false, "DEV", Offers);
        EconomyOperation Row(string owner, string id) => store.Operations.GetValueOrDefault(EconomyService.RequestKey(owner, RequestId.Parse(id, now)));
        async Task<int> Diamond(string owner) => (await store.ReadState(owner)).Diamond;

        string bought = V2("2026-12-26"), changed = V2("2026-12-26"), legacy = Guid32();
        Check(Status(await Buy(bought)) == "committed" && Row(buyer, bought).ExpiresAt == v2.ExpiresAt, "A v2 purchase row expires with its request");
        Check(Status(await Buy(changed, "stale")) == "offer_changed" && Row(buyer, changed).ExpiresAt == v2.ExpiresAt,
            "A recorded final refusal expires with its request");
        Check(Status(await Buy(legacy)) == "committed" && Row(buyer, legacy).ExpiresAt == 0, "v1 purchases stay permanent");
        Check(Status(await Buy(V2("2026-12-28"))) == "invalid_request", "A request dated after the next business day is malformed");
        clock = deadline;
        int rows = store.Operations.Count, diamond = await Diamond(buyer);
        Check(Status(await Buy(bought)) == "committed" && Status(await Buy(changed, "stale")) == "offer_changed" && await Diamond(buyer) == diamond,
            "Expired requests with a ledger row replay without a second charge");
        Check(Status(await Buy(V2("2026-12-26"))) == "request_expired" && store.Operations.Count == rows && await Diamond(buyer) == diamond,
            "An expired request without a ledger row is refused without a row or a charge");
        Check(Status(await Buy(Guid32())) == "committed" && Status(await Buy(V2("2027-01-25"))) == "committed",
            "v1 requests without a switch date and new v2 requests keep working");
        Check(await service.DeleteExpiredOperationsAsync(buyer, keep.AddSeconds(-1)) == 0, "Nothing expires one second before the keep time");
        Check(await service.DeleteExpiredOperationsAsync(buyer, keep) == 2 && Row(buyer, bought) == null && Row(buyer, changed) == null
            && Row(buyer, legacy) != null, "Cleanup at the keep time removes the expired v2 rows only");
        clock = keep;
        diamond = await Diamond(buyer);
        Check(Status(await Buy(bought)) == "request_expired" && await Diamond(buyer) == diamond, "A request whose row was cleaned up is refused, never charged twice");

        // v1 기한(전환일 C + 30일)이 지나면 원장에 없는 v1 요청도 거절한다. 남은 원장은 재생한다.
        var switched = new EconomyService(store, clock: () => clock, v1Deadline: clock);
        Task<JObject> BuyV1(string id) => ShopExchange.BuyAsync(switched, buyer,
            new JObject { ["requestId"] = id, ["offerId"] = gold.Id, ["quote"] = gold.Quote }, false, "DEV", Offers);
        Check(Status(await BuyV1(legacy)) == "committed" && Status(await BuyV1(Guid32())) == "request_expired",
            "After the v1 deadline old IDs only replay");

        // 묶음: 기한이 지난 항목에서 멈추고 그 앞은 확정된다.
        var batch = await SpendBatch.ApplyAsync(service, buyer, new JObject
        {
            ["items"] = new JArray(new JObject { ["operation"] = "buy_exchange", ["requestId"] = V2("2027-01-26"), ["offerId"] = gold.Id, ["quote"] = gold.Quote },
                new JObject { ["operation"] = "buy_exchange", ["requestId"] = V2("2026-12-26"), ["offerId"] = gold.Id, ["quote"] = gold.Quote }).ToString(Formatting.None)
        }, "DEV", clock, _ => null, Offers);
        Check(Status(batch) == "rejected" && (int)batch["index"] == 1 && (string)batch["reason"] == "request_expired"
            && (int)batch["snapshot"]["diamond"] == diamond - 20, "A batch stops at its expired item after committing the items before it");

        // 전투: 출격·정산·광고 행은 출격 ID 하나로 함께 지워진다. 기한 뒤 미정산 판은 출격 행이 남아 있어도 정산하지 않는다.
        var outgame = new JArray(new[] { ("Stamina.StageEntryCost", "5"), ("Stamina.DefaultMax", "30"), ("Stamina.RecoveryIntervalSeconds", "300"),
            ("Battle.GoldPerBoss", "158"), ("Battle.EssencePerBoss", "15.1"), ("Account.RequiredExperience", "100|200|300|0"),
            ("Account.WinBossExperience", "100"), ("Account.LoseBossExperience", "100") }.Select(cell => new JObject { ["Key"] = cell.Item1, ["Value"] = cell.Item2 }));
        JArray Charts(string name) => name.EndsWith("OutgameBalance") ? outgame : name.EndsWith("ResearchBalance") ? new JArray() : null;
        var runtime = new JObject { ["battleMaxBossProgress"] = new JObject { ["NORMAL"] = 10, ["HARD"] = 20 } };
        const string fighter = "expiry-battle";
        clock = now;
        await service.CommitAsync(fighter, EconomyAccountOpening.MakeDevOpenPlan(fighter), allowNewAccount: true);
        Task<JObject> Reserve(string run) => BattleRun.ReserveAsync(service, fighter, new JObject { ["runId"] = run }, "DEV", clock, Charts);
        Task<JObject> Settle(string run) => BattleRun.SettleAsync(service, fighter,
            new JObject { ["runId"] = run, ["mode"] = "NORMAL", ["progress"] = "1" }, "DEV", runtime, Charts);
        Task<JObject> Ad(string run) => BattleRun.ClaimAdBonusAsync(service, fighter, new JObject { ["runId"] = run });
        string run = V2("2026-12-26"), unsettled = V2("2026-12-26");
        var reserved = await Reserve(run);
        Check(Status(reserved) == "committed" && (string)reserved["runId"] == run && Status(await Settle(run)) == "committed"
            && Status(await Ad(run)) == "committed" && Status(await Reserve(unsettled)) == "committed", "v2 runs reserve, settle and claim their ad");
        var battleRows = store.Operations.Values.Where(o => o.Owner == fighter && o.Action is BattleRun.Entry or BattleRun.Settle or BattleRun.AdBonus).ToList();
        Check(battleRows.Count == 4 && battleRows.All(o => o.ExpiresAt == v2.ExpiresAt), "Entry, settlement and ad rows share their run's expiry");
        clock = deadline;
        Check(Status(await Settle(run)) == "committed" && Status(await Ad(run)) == "committed", "An expired run with its rows still replays");
        Check(Status(await Settle(unsettled)) == "request_expired", "An expired unsettled run is refused although its entry row remains");
        Check(Status(await Ad(unsettled)) == "request_expired", "An expired run's ad bonus is refused before looking for its settlement");
        Check(Status(await Reserve(V2("2026-12-26"))) == "request_expired", "An expired run ID cannot reserve a new entry");
        Check(Status(await Settle(Guid32())) == "run_not_found", "v1 runs without a switch date still report a missing entry");
        string oldRun = Guid32();
        Check(Status(await Reserve(oldRun)) == "committed" && store.Operations[EconomyService.HashParts(BattleRun.Entry, fighter, oldRun)].ExpiresAt == 0
            && store.Operations.ContainsKey(EconomyService.HashParts(BattleRun.Entry, fighter, run)), "Battle rows keep the pre-v2 key formula on the full run ID, v1 rows stay permanent");

        // 수령: 자연키는 영구, 재시도 바인딩만 요청과 함께 지운다. 바인딩이 지워진 뒤에도 자연키로 재생하고 바인딩을 다시 만들지 않는다.
        const string visitor = "expiry-claim";
        clock = now;
        await service.CommitAsync(visitor, new EconomyPlan("expiry-open-claim", "open", "o"), allowNewAccount: true);
        await Attendance.RecordVisitAsync(service, visitor, new JObject { ["status"] = "ready", ["snapshot"] = (await store.ReadState(visitor)).Snapshot() },
            now, rewards);
        Task<JObject> Claim(int number, string id) => Attendance.ClaimAsync(service, visitor,
            new JObject { ["claimNumber"] = number, ["requestId"] = id }, clock, rewards);
        string claimId = V2("2026-12-26");
        Check(Status(await Claim(1, claimId)) == "committed", "A v2 attendance claim commits");
        var natural = store.Operations[EconomyService.HashParts(Attendance.Claim, visitor, "1")];
        var bound = Row(visitor, claimId);
        Check(natural.ExpiresAt == 0 && bound.Outcome == "request_bound" && bound.ExpiresAt == v2.ExpiresAt,
            "The claim row stays permanent and its retry binding expires with the request");
        clock = keep;
        await service.DeleteExpiredOperationsAsync(visitor, keep);
        Check(Row(visitor, claimId) == null && Status(await Claim(1, claimId)) == "committed" && Row(visitor, claimId) == null,
            "After its binding is cleaned up an expired claim replays from the permanent claim row without a new binding");
        rows = store.Operations.Count;
        Check(Status(await Claim(2, V2("2026-12-26"))) == "request_expired" && store.Operations.Count == rows,
            "An expired claim that never landed is refused without rows");
        // 나머지 수령·충전도 원장에 없는 기한 지난 요청은 기능 확인 뒤 차트·우편함을 읽기 전에 거절하고 행을 남기지 않는다.
        JArray NoChart(string _) => throw new InvalidOperationException("chart read after expiry");
        string stale = V2("2026-12-26");
        Check(Status(await RoundReward.ClaimAsync(service, visitor, new JObject { ["rewardKey"] = "r1", ["requestId"] = stale }, "DEV",
                new JObject { ["battleMaxRound"] = new JObject { ["NORMAL"] = 10 } }, NoChart)) == "request_expired"
            && Status(await MissionClaim.ClaimAsync(service, visitor, new JObject { ["claimTargetId"] = "daily/2026-12-26/m1", ["requestId"] = stale }, clock,
                new JObject { [MissionClaim.EnabledKey] = true }, "DEV", NoChart)) == "request_expired"
            && Status(await AdminMail.ClaimAsync(service, visitor, new JObject { ["postId"] = Guid32(), ["requestId"] = stale }, true, "DEV", clock, NoChart,
                _ => throw new InvalidOperationException("mail read after expiry"))) == "request_expired"
            && Status(await CouponClaim.ClaimAsync(service, visitor, new JObject { ["postId"] = "2026-12-26T03:00:00.123Z", ["requestId"] = stale }, true, "DEV",
                null, clock, NoChart, null)) == "request_expired"
            && Status(await BattleRun.RefillAsync(service, visitor, new JObject { ["requestId"] = stale }, "DEV", clock, NoChart)) == "request_expired"
            && store.Operations.Count == rows, "Expired round, mission, mail, coupon and refill requests are refused before any read, without rows");

        // 강화 묶음: v2 ID 전체가 확정 묶음 ID로 남는다(앱이 응답을 잃은 묶음의 확정 여부를 이 값으로 안다).
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../"));
        var research = JArray.Parse(File.ReadAllText(Path.Combine(root, "Assets/WorkSpace/USW/Resources/ResearchBalance.json")));
        const string upgrader = "expiry-upgrade";
        clock = now;
        await service.CommitAsync(upgrader, new EconomyPlan("expiry-open-upgrade", "open", "o", Gold: 10_000), allowNewAccount: true);
        string batchId = V2("2026-12-26");
        var upgraded = await ResearchUpgrade.ApplyAsync(service, upgrader, new JObject
        {
            ["batchId"] = batchId, ["steps"] = new JArray(new JObject { ["op"] = "up", ["tree"] = "BASIC", ["node"] = "1-1" })
        }, "DEV", _ => research);
        Check(Status(upgraded) == "committed" && (string)upgraded["snapshot"]["upgradeBatchId"] == batchId
            && Row(upgrader, batchId).ExpiresAt == v2.ExpiresAt, "An upgrade batch keeps its full v2 ID as the confirmed batch and expires with it");
        return passed;
    }

    private sealed class Cleanup(EconomyChecks.Store inner, Func<Task<int>> delete) : IEconomyStore
    {
        public Task<EconomyState> ReadState(string owner) => inner.ReadState(owner);
        public Task<EconomyOperation> ReadOperation(string key) => inner.ReadOperation(key);
        public Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, IapPurchase purchase, bool refund) =>
            inner.TryCommit(current, next, operation, purchase, refund);
        public Task<bool> TryInsertOperation(EconomyOperation operation) => inner.TryInsertOperation(operation);
        public Task<int> DeleteExpiredOperations(string owner, long cutoffUnix) => delete();
    }
}
