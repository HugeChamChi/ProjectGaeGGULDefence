using System;
using System.Threading.Tasks;

// 강화·소비·정산 대기열의 재시도 상한(EconomyRetryGate)과 요청 ID(EconomyRequestId). 대기열 본체는 뒤끝 SDK에 묶여 있어 판정만 검사한다.
internal static class QueueRetryChecks
{
    internal static Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var gate = new EconomyRetryGate();
        Check(gate.CanSend("upgrade:a", 0) && !gate.Halted, "A new request can be sent at once");
        gate.Failed("upgrade:a", 100, 15);
        Check(!gate.Halted && !gate.CanSend("upgrade:a", 100) && gate.Wait("upgrade:a", 105) == 10, "The first failure waits for the retry interval");
        Check(!gate.CanSend("upgrade:a", 114.9), "A direct flush cannot send before the interval ends");
        Check(gate.CanSend("upgrade:a", 115), "One automatic retry is allowed after the interval");
        Check(gate.CanSend("spend:b", 100), "Another request is not delayed by this failure");
        gate.Failed("upgrade:a", 115, 15);
        Check(gate.Halted && gate.Wait("upgrade:a", 1000) == null, "The second failure stops the request for good");
        Check(!gate.CanSend("spend:b", 1000) && !gate.CanSend("settle:c", 1000), "The second failure stops every queue");
        gate.Resolved("upgrade:a");
        Check(gate.Halted, "A late response does not resume stopped queues");
        gate.Reset();
        Check(!gate.Halted && gate.CanSend("upgrade:a", 115), "Reloading the account starts a new count");

        gate = new EconomyRetryGate();
        gate.Failed("spend:a", 0, 60);
        gate.Resolved("spend:a");
        gate.Failed("spend:a", 60, 60);
        Check(!gate.Halted, "A confirmed request clears its own failures");

        gate = new EconomyRetryGate();
        gate.Failed("upgrade:a", 0, 15);
        gate.Failed("spend:b", 0, 60);
        gate.Failed("settle:r", 0, 60);
        gate.Failed("ad:r", 0, 60);
        Check(!gate.Halted, "Failures of different requests are not added together, including settle and ad of one run");
        gate.Resolved("spend:b");
        gate.Failed("settle:r", 60, 60);
        Check(gate.Halted, "Another request's success does not clear this request's failure");

        Check(EconomyRetryGate.CanRepeatRead(null, "408 Request Timeout") && EconomyRetryGate.CanRepeatRead("retry", "timeout_45s"), "A failed or retry login read is sent once more");
        Check(!EconomyRetryGate.CanRepeatRead("ready", null) && !EconomyRetryGate.CanRepeatRead("client_update_required", null) && !EconomyRetryGate.CanRepeatRead("account_required", null),
            "A final login answer is not sent again");
        Check(!EconomyRetryGate.CanRepeatRead(null, "timeout_45s"), "A login read that used the whole wait is not sent again");

        gate = new EconomyRetryGate();
        gate.Halt();
        Check(gate.Halted && !gate.CanSend("upgrade:a", 0), "Maintenance stops sending without counting");

        gate = new EconomyRetryGate();
        gate.Failed("settle:r", 0, 60);
        gate.Failed("legacy_wallet", 0, 60);
        gate.ParkBattles();
        Check(!gate.Halted && gate.Wait("settle:r", 1000) == null, "A settlement that still fails after the reload is parked");
        Check(gate.CanSend("upgrade:a", 1000) && gate.CanSend("settle:other", 1000), "Parking one settlement keeps the other queues working");
        Check(gate.CanSend("legacy_wallet", 60), "A wallet request is never parked: parking it would lock the shop and entries");
        gate.Failed("legacy_wallet", 60, 60);
        Check(gate.Halted, "A wallet request keeps its failure count while battles are parked");
        gate.Reset();
        Check(gate.CanSend("settle:r", 1000), "The parked settlement is sent again after the next reload");

        // 이전 펑션은 목록에 없는 round_reward_claim을 단건으로 받는다: 순서는 지키고 앞뒤 묶음은 그대로 묶는다.
        var old = new[] { "buy_exchange", "attendance_claim" };
        Check(SpendSendPlan.Take(new[] { "buy_exchange", "attendance_claim", "round_reward_claim", "buy_exchange" }, old, 30) == 2,
            "A batch stops before an action the server does not batch");
        Check(SpendSendPlan.Take(new[] { "round_reward_claim", "round_reward_claim", "buy_exchange" }, old, 30) == 1,
            "An unbatched action is sent alone");
        Check(SpendSendPlan.Take(new[] { "round_reward_claim", "buy_exchange" }, new[] { "buy_exchange", "round_reward_claim" }, 30) == 2,
            "A listed action joins the batch");
        Check(SpendSendPlan.Take(new[] { "buy_exchange", "buy_exchange", "buy_exchange" }, old, 2) == 2 && SpendSendPlan.Take(Array.Empty<string>(), old, 30) == 0,
            "The batch size is capped and an empty queue sends nothing");
        // 거절 사유를 앱에 적어 두지 않아도 최종 거절로 끝난다. 다시 보내는 답만 정해 둔다.
        foreach (string status in new[] { "round_not_reached", "mission_period_closed", "client_update_required", "invalid_request", "a_reason_added_later" })
            Check(!EconomyRetryGate.IsUnconfirmed(status) && SpendSendPlan.RefusedAt(status, null, 3) == 0, "An explicit refusal drops the request: " + status);
        foreach (string status in new[] { null, "", "retry", "catalog_unavailable", "account_not_ready", "account_required" })
            Check(EconomyRetryGate.IsUnconfirmed(status) && SpendSendPlan.RefusedAt(status, null, 3) == null, "An unknown outcome keeps the request: " + status);
        Check(SpendSendPlan.RefusedAt("committed", null, 3) == null, "A commit is not a refusal");
        Check(SpendSendPlan.RefusedAt("rejected", 2, 3) == 2, "A rejected batch keeps the items confirmed before the refusal");
        Check(SpendSendPlan.RefusedAt("rejected", null, 3) == null && SpendSendPlan.RefusedAt("rejected", 3, 3) == null
            && SpendSendPlan.RefusedAt("rejected", -1, 3) == null, "A rejection without a valid position is sent again instead of dropping confirmed items");
        Check(SpendSendPlan.RefusedAt("request_expired", null, 1) == 0 && !EconomyRetryGate.IsUnconfirmed("request_expired"),
            "An expired request is a final refusal, never retried");

        // 앱 영업일(BusinessDay: 일일 초기화·상점·출석·미션·요청 ID 공통)은 서버 Attendance.Day와 같다. KST 05시·월말·윤년 경계.
        foreach (var utc in new[] { new DateTime(2026, 12, 26, 19, 59, 59, DateTimeKind.Utc), new DateTime(2026, 12, 26, 20, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc), new DateTime(2028, 2, 28, 20, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 1, 3, 0, 0, DateTimeKind.Utc) })
            Check(BusinessDay.Key(utc) == BackendFunction.Attendance.Day(new DateTimeOffset(utc)), "The app business day matches the server at " + utc.ToString("O"));
        Check(BusinessDay.WeekKey(new DateTime(2026, 11, 1, 19, 59, 59, DateTimeKind.Utc)) == "2026-10-26" && BusinessDay.WeekKey(new DateTime(2026, 11, 1, 20, 0, 0, DateTimeKind.Utc)) == "2026-11-02",
            "The week starts at Monday 05:00 KST");
        var weekly = new BackendFunction.MissionClaim.Mission(false, "", "m", "d", "Weekly", 1, 0, 0, 0);
        foreach (var utc in new[] { new DateTime(2026, 11, 1, 19, 59, 59, DateTimeKind.Utc), new DateTime(2026, 11, 1, 20, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 30, 3, 0, 0, DateTimeKind.Utc) })
            Check(BusinessDay.WeekKey(utc) == BackendFunction.MissionClaim.Period(weekly, new DateTimeOffset(utc)), "The app week key matches the server mission week at " + utc.ToString("O"));
        Check(BusinessDay.NextStartUtc(new DateTime(2026, 12, 26, 19, 59, 59, DateTimeKind.Utc)) == new DateTime(2026, 12, 26, 20, 0, 0)
            && BusinessDay.NextStartUtc(new DateTime(2026, 12, 26, 20, 0, 0, DateTimeKind.Utc)) == new DateTime(2026, 12, 27, 20, 0, 0)
            && BusinessDay.StartUtc(new DateTime(2026, 12, 27)) == new DateTime(2026, 12, 26, 20, 0, 0), "Business day start and next reset in UTC");
        var deviceCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // 태국어 기기는 기본 달력이 불기라 문화권을 따르는 날짜 문자열의 연도가 달라진다.
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH");
            Check(BusinessDay.Key(new DateTime(2026, 12, 27, 3, 0, 0, DateTimeKind.Utc)) == "2026-12-27"
                && BusinessDay.WeekKey(new DateTime(2026, 12, 27, 3, 0, 0, DateTimeKind.Utc)) == "2026-12-21", "Business day keys ignore the device calendar");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = deviceCulture; }

        // 앱이 만든 v2 ID(EconomyRequestId)를 서버(RequestId.Parse)가 같은 영업일·기한으로 읽는다. KST 05시 전후를 본다.
        foreach (var utc in new[] { new DateTime(2026, 12, 26, 19, 59, 59, DateTimeKind.Utc), new DateTime(2026, 12, 26, 20, 0, 0, DateTimeKind.Utc) })
        {
            string id = EconomyRequestId.New(utc);
            var server = BackendFunction.RequestId.Parse(id, new DateTimeOffset(utc));
            Check(EconomyRequestId.TryRead(id, out var deadline) && server != null && server.Text == id
                && BusinessDay.Key(utc) == BackendFunction.Attendance.Day(new DateTimeOffset(utc))
                && deadline == server.Deadline?.UtcDateTime, "The server reads an app ID with the same business day and deadline at " + utc.ToString("O"));
        }
        string hex = Guid.NewGuid().ToString("N");
        var issued = new DateTime(2026, 12, 26, 3, 0, 0, DateTimeKind.Utc);
        string claim = EconomyRequestId.From(hex, issued);
        Check(claim == "v2.2026-12-26." + hex && BackendFunction.RequestId.Parse(claim, new DateTimeOffset(issued)) != null,
            "A dated claim hash is a valid server request ID");
        Check(EconomyRequestId.IsValid(hex) && EconomyRequestId.IsFresh(hex, DateTime.MaxValue.AddDays(-2)) && !EconomyRequestId.IsValid("v2.2026-12-26." + hex[..31])
            && !EconomyRequestId.IsValid(null), "Old GUID IDs stay valid and fresh; malformed IDs are not valid");
        var deadlineAt = new DateTime(2027, 1, 24, 20, 0, 0, DateTimeKind.Utc);
        Check(EconomyRequestId.IsFresh(claim, deadlineAt.AddDays(-1).AddSeconds(-1)) && !EconomyRequestId.IsFresh(claim, deadlineAt.AddDays(-1)),
            "A kept entry is reused only while more than a day is left before its deadline");

        Console.WriteLine($"PASS {passed} queue retry checks");
        return Task.CompletedTask;
    }
}
