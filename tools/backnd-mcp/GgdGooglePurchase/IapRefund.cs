using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace BackendFunction;

/// <summary>
/// 환불 회수 공통 경로(일일 확인 문, 회수 계획·커밋, 복구분)와 Google Play 무효 구매 목록(<see cref="GooglePlayVoided"/>) 전역 대조.
/// 회수액은 지급 기록(<c>grant_payload</c>) 그대로이며 잔액이 모자라면 마이너스로 남긴다. 광고 제거도 회수한다.
/// Google 목록은 앱 전체 단위라 환경마다 하루 한 번 끝까지 대조하고, 회수는 결제 소유 계정으로 커밋한다(원구매자가 접속하지 않아도 회수).
/// 뒤끝 환불 관리 목록으로 찾는 경로는 <see cref="BackndRefund"/>. 어느 쪽을 쓸지는 <see cref="RefundSources"/>.
/// </summary>
internal static class IapRefund
{
    internal const string Action = "google_refund";
    internal const string CheckAction = "refund_check";

    /// <summary>
    /// 환불 확인을 계정·KST 05시 날짜마다 한 번만 연다. 지갑이 있고 원장 문 행을 이 호출이 처음 삽입했을 때만 상태를 돌려준다.
    /// 앱이 보내는 값과 관계없이 서버가 정한다(변조 앱이 확인을 건너뛰거나 연타로 조회를 늘리지 못하게).
    /// </summary>
    internal static async Task<EconomyState> OpenDailyCheckAsync(EconomyService economy, string owner, DateTimeOffset now)
    {
        string day = Attendance.Day(now);
        string key = EconomyService.HashParts(CheckAction, owner, day);
        if (await economy.ReadOperationAsync(key) != null) return null;
        var state = await economy.ReadStateAsync(owner);
        if (state == null) return null;
        return await economy.TryInsertMarkerAsync(owner, key, CheckAction, EconomyService.HashParts(day), "checked",
            EconomyService.DayMarkerExpiry(day)) ? state : null;
    }

    /// <summary>다이아를 차감할 수 있는 행동. 스냅샷을 부르지 않는 클라이언트도 환불 뒤 다이아를 계속 쓰지 못하게 이 앞에서 확인한다.</summary>
    internal static bool GuardsSpend(string operation) => operation is SpendBatch.Action or ResearchUpgrade.Action or CharacterUpgrade.Action
        or "buy_exchange" or "buy_daily" or BattleRun.Refill;

    internal const string RestoreRevokeAction = "remove_ads_restore_refund";

    /// <summary>
    /// 다른 게임 계정에서 복구한 광고 제거: 원구매 결제 행이 회수·무효면 회수한다. 복구한 다른 영수증이나 지급 결제가 남아 있으면 유지.
    /// 원구매 결제가 회수된 뒤(google 소스는 전역 대조가 소유 계정으로, backnd 소스는 원구매 계정이 접속했을 때) 복구 계정의 다음 일일 확인 때 반영된다.
    /// </summary>
    internal static async Task RevokeRestoredAsync(EconomyService economy, string owner, string environment, IReadOnlyCollection<string> restored,
        Func<string, Task<IapPurchase>> find, Func<string, string, Task<bool>> otherRemoveAds)
    {
        var revoked = new List<string>();
        foreach (string receiptId in restored)
            if ((await find(receiptId))?.PurchaseState is "revoked" or "voided") revoked.Add(receiptId);
        if (revoked.Count == 0) return;
        // 유지할 때는 기록하지 않는다(키를 쓰면 나중에 남은 근거가 환불돼도 회수하지 못한다).
        if (restored.Count > revoked.Count || await otherRemoveAds(owner, null)) return;
        foreach (string receiptId in revoked)
            await economy.CommitAsync(owner, new EconomyPlan(EconomyService.HashParts(RestoreRevokeAction, owner, receiptId), RestoreRevokeAction,
                EconomyService.HashParts(environment, receiptId), RevokeRemoveAds: true, RetryableRejection: true));
    }

    /// <summary>회수 계획. 다른 지급 결제가 광고 제거를 주고 있으면 광고 제거는 유지한다.</summary>
    internal static EconomyPlan Plan(IapPurchase purchase, string environment, bool otherRemoveAds)
    {
        if (!IapPurchase.TryParseGrantPayload(purchase.GrantPayload, out int diamond, out int gold, out int essence, out bool removeAds))
            return null;
        return new EconomyPlan(EconomyService.HashParts(Action, purchase.ReceiptId), Action,
            EconomyService.HashParts(environment, purchase.ProductId, purchase.ReceiptId, purchase.OrderHash),
            -diamond, -gold, -essence, Purchase: purchase, Refund: true, RevokeRemoveAds: removeAds && !otherRemoveAds);
    }

    /// <summary>회수에 쓰는 결제 조회. 계정은 호출자가 아니라 결제 행의 소유자로 정한다.</summary>
    /// <param name="OtherRemoveAds">(소유 계정, 제외할 영수증) 그 계정의 다른 지급 결제가 광고 제거를 주는지.</param>
    /// <param name="VoidUngranted">reserved·verified 행을 상태 조건부로 voided로 바꾼다. 바꿨으면 true.</param>
    internal sealed record PurchaseAccess(Func<string, Task<IapPurchase>> Find, Func<string, string, Task<bool>> OtherRemoveAds,
        Func<IapPurchase, Task<bool>> VoidUngranted);

    /// <summary>
    /// 무효 구매 한 건 처리: revoked(회수 커밋), voided(지급 전 환불), done(이미 처리), missing(이 환경 결제 아님),
    /// mismatch(주문·소유자 불일치·지급 기록 손상, 자동 회수 안 함), failed(다음에 다시).
    /// </summary>
    /// <param name="expectedOwner">결제 행 소유자가 이 계정일 때만 처리한다(뒤끝 목록은 호출 계정 단위). null이면 결제 행 소유자로 회수.</param>
    internal static async Task<string> RevokeAsync(EconomyService economy, string environment, PurchaseAccess access, GooglePlayVoided.Entry entry,
        string expectedOwner = null)
    {
        // 지급 전 환불을 막는 사이 지급이 끝났으면 다시 읽어 회수한다.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var purchase = await access.Find(entry.ReceiptId);
            if (purchase == null) return "missing";
            if (purchase.OrderHash != entry.OrderHash || string.IsNullOrEmpty(purchase.Owner)) return "mismatch";
            if (expectedOwner != null && purchase.Owner != expectedOwner) return "mismatch";
            switch (purchase.PurchaseState)
            {
                case "granted":
                    // 다른 결제의 광고 제거 조회는 이 결제가 광고 제거를 줬을 때만 한다.
                    bool keepAds = IapPurchase.TryParseGrantPayload(purchase.GrantPayload, out _, out _, out _, out bool grantedAds)
                        && grantedAds && await access.OtherRemoveAds(purchase.Owner, purchase.ReceiptId);
                    var plan = Plan(purchase, environment, keepAds);
                    if (plan == null) return "mismatch";
                    // 지갑이 없는 계정(행 삭제 등)은 자동 회수하지 않고 운영 검토로 남긴다. 그 밖의 거절은 다음에 다시.
                    string status = (string)(await economy.CommitAsync(purchase.Owner, plan))["status"];
                    return status == "committed" ? "revoked" : status == "account_not_ready" ? "mismatch" : "failed";
                case "reserved":
                case "verified":
                    if (await access.VoidUngranted(purchase)) return "voided";
                    continue;
                case "revoked":
                case "voided":
                    return "done";
                default:
                    return "mismatch";
            }
        }
        return "failed";
    }

    // ── 전역 동기화 ──────────────────────────────────────────────

    internal const string SyncAction = "google_void_sync";
    /// <summary>진행 행의 소유자. 실제 계정 inDate와 겹치지 않는 예약값이며 지갑이 없다.</summary>
    internal const string SyncOwner = "system:google_void_sync";
    internal static string SyncKey(string environment) => EconomyService.HashParts(SyncAction, environment, GoogleReceipt.PackageName);
    /// <summary>한 요청이 대조에 쓰는 시간. 넘으면 위치를 저장하고 다음 요청이 이어 간다(펑션 1회 10초 제한).
    /// 목록을 받으면 첫 항목은 시간과 무관하게 처리해 매번 조금이라도 나아간다.</summary>
    internal static readonly TimeSpan SyncBudget = TimeSpan.FromSeconds(2);
    /// <summary>목록 한 쪽 조회(토큰 포함) 상한. 남은 예산이 이보다 적으면 다음 쪽은 다음 요청이 받는다.</summary>
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(1.5);
    private const long Minute = 60_000, Day = 24 * 60 * Minute;
    // Google은 최근 30일만 돌려준다. 평소에는 지난 대조 끝에서 3일 겹쳐 묻고(목록 반영이 늦은 환불을 놓치지 않으면서 목록을 작게 유지),
    // 처음·오래 멈춘 뒤·전체 대조 뒤 7일이 지나면 28일 전체를 묻는다(겹침 밖으로 밀린 건을 다시 잡는 안전망).
    // 시작 시각은 첫 쪽에만 쓰이고 쪽 토큰이 있으면 무시된다. 끝 시각은 시계 차이로 거절되지 않게 1분 앞으로 잡는다.
    private const long WindowMs = 28 * Day, OverlapMs = 3 * Day, FullEveryMs = 7 * Day, MaxStartAgeMs = 29 * Day,
        LeaseMs = Minute / 2, ResumeMs = Minute, EndLagMs = Minute;

    /// <summary>진행 행 <c>result</c>에 저장하는 상태. 원본 구매 토큰·주문 번호는 남기지 않는다.</summary>
    internal sealed class SyncState
    {
        /// <summary>마지막으로 끝까지 대조한 영업일(KST 05시 기준).</summary>
        public string Done { get; set; }
        /// <summary>진행 중인 조회 구간(UTC ms). 0이면 진행 중인 구간이 없다. 구간을 고정해야 이어 받을 때 순서가 같다.</summary>
        public long Start { get; set; }
        public long End { get; set; }
        /// <summary>진행 중인 쪽 토큰(null = 첫 쪽)과 그 쪽에서 처리한 항목 수.</summary>
        public string Page { get; set; }
        public int Index { get; set; }
        /// <summary>이 시각(UTC ms) 전에는 다시 시도하지 않는다.</summary>
        public long Next { get; set; }
        /// <summary>이 시각(UTC ms)까지 다른 요청이 처리 중이다. 펑션이 강제 종료돼도 지나면 다시 잡는다.</summary>
        public long Lease { get; set; }
        public int Fails { get; set; }
        /// <summary>이 구간에서 회수 커밋이 실패한 항목이 있었다. 끝까지 가도 그날을 완료로 쓰지 않는다.</summary>
        public bool Failed { get; set; }
        /// <summary>마지막으로 끝까지 대조한 구간의 끝(UTC ms). 다음 구간은 여기서 겹쳐 시작한다.</summary>
        public long Since { get; set; }
        /// <summary>진행 중인 구간이 28일 전체 대조다.</summary>
        public bool Full { get; set; }
        /// <summary>마지막 28일 전체 대조를 끝낸 구간의 끝(UTC ms).</summary>
        public long FullAt { get; set; }
    }

    internal static SyncState ReadState(string result)
    {
        try { return string.IsNullOrEmpty(result) ? new SyncState() : JsonConvert.DeserializeObject<SyncState>(result) ?? new SyncState(); }
        catch (JsonException) { return new SyncState(); }
    }

    /// <summary>진행 행 저장소. Update는 (기대 리비전, 새 행)으로 리비전이 같을 때만 바꾼다.</summary>
    internal sealed record SyncStorage(Func<Task<EconomyOperation>> Read, Func<EconomyOperation, Task<bool>> Insert,
        Func<long, EconomyOperation, Task<bool>> Update);

    /// <param name="Review">mismatch·failed 영수증 ID(토큰 SHA-256, 최대 10개). 운영자가 결제 행을 찾는 데 쓴다.</param>
    internal sealed record SyncReport(string Status, int Seen = 0, int Revoked = 0, int Voided = 0, int Missing = 0, int Mismatch = 0,
        int Skipped = 0, int Failed = 0, string Review = null);

    /// <summary>실패 뒤 다시 시도할 때까지의 시간. 권한 문제는 운영자가 고칠 때까지 자주 부르지 않는다.</summary>
    internal static long RetryDelayMs(string status, int fails) => status switch
    {
        "auth" => 6 * 60 * Minute,
        "throttled" => 60 * Minute,
        _ => Math.Min(60 * Minute, 5 * Minute * (long)Math.Pow(3, Math.Max(0, fails - 1)))
    };

    /// <summary>
    /// 환경마다 하루 한 번 Google 무효 구매 목록을 끝까지 대조해 회수한다. 진행 행 하나로 동시 실행을 막고(리비전 조건부 선점),
    /// 시간이 모자라면 위치를 저장해 다음 요청이 이어 간다. 끝까지 대조해야 그날을 완료로 기록한다.
    /// </summary>
    internal static async Task<SyncReport> SyncAsync(EconomyService economy, string environment, PurchaseAccess access, SyncStorage storage,
        Func<long, long, string, Task<GooglePlayVoided.Fetch>> fetch, Func<DateTimeOffset> clock)
    {
        var started = clock();
        long now = started.ToUnixTimeMilliseconds();
        string day = Attendance.Day(started);
        var row = await storage.Read();
        var state = ReadState(row?.Result);
        if (state.Start == 0 && state.Done == day) return new SyncReport("done_today");
        if (state.Next > now) return new SyncReport("waiting");
        if (state.Lease > now) return new SyncReport("busy");

        // 첫 쪽을 다시 받아야 하는데 시작 시각이 너무 오래됐으면 구간을 새로 잡는다(처리는 멱등이라 다시 대조해도 두 번 회수하지 않는다).
        if (state.Start == 0 || (state.Page == null && now - state.Start > MaxStartAgeMs))
        {
            // 하루 안에 끝내지 못한 전체 대조는 7일 뒤로 미루고 증분 대조를 이어 간다(전체 대조가 증분까지 막지 않게).
            if (state.Start != 0 && state.Full) state.FullAt = now;
            state.Full = now - state.FullAt >= FullEveryMs || state.Since - OverlapMs <= now - WindowMs;
            state.End = now - EndLagMs; state.Start = state.Full ? now - WindowMs : state.Since - OverlapMs;
            state.Page = null; state.Index = 0; state.Failed = false;
        }
        state.Lease = now + LeaseMs;
        long revision = row == null ? 0 : row.Revision + 1;
        bool acquired = row == null ? await storage.Insert(Row(environment, state, revision, "running"))
            : await storage.Update(row.Revision, Row(environment, state, revision, "running"));
        if (!acquired) return new SyncReport("busy");

        int seen = 0, revoked = 0, voided = 0, missing = 0, mismatch = 0, skipped = 0, failed = 0;
        var review = new List<string>();
        SyncReport Report(string status) => new(status, seen, revoked, voided, missing, mismatch, skipped, failed,
            review.Count == 0 ? null : string.Join(",", review));
        async Task<SyncReport> Save(string status, string outcome)
        {
            state.Lease = 0;
            state.Failed |= failed > 0;
            // 다른 요청이 선점 만료 뒤 넘겨받았으면 그 진행을 덮지 않는다.
            return await storage.Update(revision, Row(environment, state, revision + 1, outcome)) ? Report(status) : Report("lost");
        }
        async Task<SyncReport> Fail(string status)
        {
            state.Fails++;
            state.Next = now + RetryDelayMs(status, state.Fails);
            // 위치는 그대로 두고 이어 간다. 쪽 토큰·시작 시각이 거절됐을 때만 다음에 구간을 새로 잡는다.
            if (status == "invalid") state.Start = 0;
            return await Save(status, "failed");
        }
        TimeSpan Elapsed() => clock() - started;
        // 진행 행 조회·선점만으로 예산을 넘겼으면 목록을 부르지 않는다.
        if (Elapsed() > SyncBudget)
        {
            state.Next = now + ResumeMs;
            return await Save("partial", "pending");
        }

        try
        {
            while (true)
            {
                var fetched = await fetch(state.Start, state.End, state.Page);
                if (fetched?.Status != "ok" || fetched.Page == null) return await Fail(fetched?.Status is null or "ok" ? "retry" : fetched.Status);
                if (state.Index == 0) skipped += fetched.Page.Skipped;
                var entries = fetched.Page.Entries;
                for (int done = 0; state.Index < entries.Count; state.Index++, done++)
                {
                    if (done > 0 && Elapsed() > SyncBudget)
                    {
                        state.Next = now + ResumeMs;
                        return await Save("partial", "pending");
                    }
                    seen++;
                    var entry = entries[state.Index];
                    string result;
                    // 한 건의 예외(손상된 계정 행 등)가 뒤 항목을 막지 않게 실패로 세고 넘어간다. 그날은 끝내지 않고 다음에 다시 대조한다.
                    try { result = await RevokeAsync(economy, environment, access, entry); }
                    catch (Exception) { result = "failed"; }
                    switch (result)
                    {
                        case "revoked": revoked++; break;
                        case "voided": voided++; break;
                        case "missing": missing++; break;
                        case "mismatch": mismatch++; break;
                        case "failed": failed++; break;
                    }
                    if (result is "mismatch" or "failed" && review.Count < 10) review.Add(entry.ReceiptId);
                }
                if (string.IsNullOrEmpty(fetched.Page.NextPageToken)) break;
                // 같은 쪽 토큰을 되풀이해 주면 나아가지 못하므로 거절된 토큰처럼 구간을 새로 잡는다.
                if (fetched.Page.NextPageToken == state.Page) return await Fail("invalid");
                state.Page = fetched.Page.NextPageToken; state.Index = 0;
                if (Elapsed() > SyncBudget - FetchTimeout)
                {
                    state.Next = now + ResumeMs;
                    return await Save("partial", "pending");
                }
            }
        }
        catch (Exception) { return await Fail("error"); }

        // 이 구간에서 회수 커밋이 하나라도 실패했으면(앞선 요청 포함) 그날을 끝내지 않고 같은 시작점부터 다시 대조한다.
        if (state.Failed || failed > 0) { state.Start = 0; return await Fail("retry"); }
        state.Done = day; state.Since = state.End;
        if (state.Full) state.FullAt = state.End;
        state.Start = 0; state.End = 0; state.Page = null; state.Index = 0; state.Next = 0; state.Fails = 0;
        return await Save("done", "done");
    }

    private static EconomyOperation Row(string environment, SyncState state, long revision, string outcome) => new()
    {
        Key = SyncKey(environment), Owner = SyncOwner, Action = SyncAction,
        InputHash = EconomyService.HashParts(environment, GoogleReceipt.PackageName, "v1"), Outcome = outcome,
        Result = JsonConvert.SerializeObject(state), Revision = revision,
        CommittedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ExpiresAt = 0
    };
}
