using System;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

// 원장 보존 1단계: 날짜 표시 행(환불 확인 문·출석 방문·미션 방문)만 만료 시각을 갖고, 나머지는 영구(0)다.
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
        Check(store.Operations["retention-spend"].ExpiresAt == 0, "Final rejections are permanent until request expiry exists");
        await service.BindClaimRequestAsync(owner, Guid.NewGuid(), "coupon_claim", "f");
        var bindings = store.Operations.Values.Where(o => o.Outcome == "request_bound").ToList();
        Check(bindings.Count == 1 && bindings[0].ExpiresAt == 0, "Request bindings are permanent until request expiry exists");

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

        Console.WriteLine($"PASS {passed} operation retention checks");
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
