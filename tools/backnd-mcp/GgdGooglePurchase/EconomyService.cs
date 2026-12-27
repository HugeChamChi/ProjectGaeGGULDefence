using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BACKND.Database;
using BACKND.Database.Exceptions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

[Table(DbTables.EconomyState, TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class EconomyState : BaseModel
{
    [PrimaryKey, Column("owner")] public string Owner { get; set; }
    [Column("revision")] public long Revision { get; set; }
    [Column("diamond")] public int Diamond { get; set; }
    [Column("gold")] public int Gold { get; set; }
    [Column("essence")] public int Essence { get; set; }
    [Column("stamina")] public int Stamina { get; set; }
    [Column("removeads")] public bool RemoveAds { get; set; }
    [Column("items")] public string Items { get; set; }
    [Column("dailyshopday")] public string DailyShopDay { get; set; }
    [Column("dailyshoppurchases")] public string DailyShopPurchases { get; set; }
    [Column("packagecounts")] public string PackageCounts { get; set; }
    [Column("attendancevisitday")] public string AttendanceVisitDay { get; set; }
    [Column("attendanceclaimday")] public string AttendanceClaimDay { get; set; }
    [Column("attendancevisits")] public int AttendanceVisits { get; set; }
    [Column("attendanceclaims")] public int AttendanceClaims { get; set; }
    [Column("upgrades")] public string Upgrades { get; set; }
    [Column("staminaat")] public long StaminaAt { get; set; }
    [Column("characters")] public string Characters { get; set; }
    [Column("accountprogress")] public string AccountProgress { get; set; }
    [Column("missionprogress")] public string MissionProgress { get; set; }

    internal JObject Snapshot()
    {
        var (upgrades, upgradeBatch) = ResearchUpgrade.ReadUpgrades(Upgrades);
        return new JObject
        {
            ["revision"] = Revision,
            ["diamond"] = Diamond,
            ["gold"] = Gold,
            ["essence"] = Essence,
            ["removeAds"] = RemoveAds,
            ["items"] = JObject.Parse(string.IsNullOrEmpty(Items) ? "{}" : Items),
            ["dailyShopDay"] = DailyShopDay ?? "",
            ["dailyShopPurchases"] = JObject.Parse(string.IsNullOrEmpty(DailyShopPurchases) ? "{}" : DailyShopPurchases),
            ["packageCounts"] = JObject.Parse(string.IsNullOrEmpty(PackageCounts) ? "{}" : PackageCounts),
            ["stamina"] = Stamina,
            ["staminaAt"] = StaminaAt,
            ["attendanceVisitDay"] = AttendanceVisitDay ?? "",
            ["attendanceClaimDay"] = AttendanceClaimDay ?? "",
            ["attendanceVisits"] = AttendanceVisits,
            ["attendanceClaims"] = AttendanceClaims,
            ["upgrades"] = upgrades,
            ["upgradeBatchId"] = upgradeBatch,
            ["characters"] = JObject.Parse(string.IsNullOrEmpty(Characters) ? "{}" : Characters),
            ["accountProgress"] = AccountProgression.Snapshot(AccountProgress)
        };
    }
}

[Table(DbTables.EconomyOperation, TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class EconomyOperation : BaseModel
{
    [PrimaryKey, Column("operation_key")] public string Key { get; set; }
    [Column("owner")] public string Owner { get; set; }
    [Column("action")] public string Action { get; set; }
    [Column("inputhash")] public string InputHash { get; set; }
    [Column("outcome")] public string Outcome { get; set; }
    [Column("result")] public string Result { get; set; }
    [Column("committedat")] public string CommittedAt { get; set; }
    [Column("revision")] public long Revision { get; set; }
    // 지워도 되는 UTC Unix 초. 0은 영구(재전송 방지·수령 근거).
    [Column("expiresat")] public long ExpiresAt { get; set; }
}

// Only authenticated action handlers construct this plan. Client requests carry action inputs.
internal sealed record DailyShopPurchase(string Day, int OfferId, int Limit, string Cost, int Price, Func<DateTimeOffset> Now)
{
    internal static string DayAt(DateTimeOffset time) => time.UtcDateTime.AddHours(4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal bool IsCurrent() => Day == DayAt(Now());
}

internal sealed record PackagePurchaseLimit(string Key, int Limit, Func<DateTimeOffset> Now = null);

/// <summary>
/// 앱이 만든 요청·묶음·출격 ID(원장 보존 2단계, 2026-12-26). v1은 GUID(N), v2는 "v2.&lt;발급 영업일 yyyy-MM-dd&gt;.&lt;GUID N&gt;".
/// Text는 작업 키·입력 해시에 넣는 정규화 값이다(v1은 기존 값 그대로라 이전 원장이 그대로 재생된다).
/// Deadline부터는 원장에 없는 요청을 새로 실행하지 않는다(null은 기한 없음). ExpiresAt은 이 요청이 남기는 원장 행의
/// expiresat(UTC Unix 초, 0은 영구)이다. v2는 기한 하루 뒤라, 기한 직전에 시작한 요청과 지난 행 정리가 겹치지 않는다.
/// </summary>
internal sealed record RequestId(string Text, DateTimeOffset? Deadline, long ExpiresAt)
{
    internal const int ValidDays = 30;
    private const string V2 = "v2.";

    /// <summary>형식이 틀리면 null. 기기·서버 시각 오차로 다음 영업일까지는 받고, 그보다 앞선 발급일은 null이다.</summary>
    internal static RequestId Parse(string text, DateTimeOffset now, DateTimeOffset? v1Deadline = null)
    {
        if (text?.Length == 32)
            return Guid.TryParseExact(text, "N", out var v1) && v1 != Guid.Empty ? new RequestId(v1.ToString("N"), v1Deadline, 0) : null;
        if (text?.Length != 46 || !text.StartsWith(V2, StringComparison.Ordinal) || text[13] != '.'
            || !DateTime.TryParseExact(text.Substring(3, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || day.Year < 2026 || !Guid.TryParseExact(text.Substring(14), "N", out var id) || id == Guid.Empty) return null;
        // 영업일은 KST 05시(UTC 전날 20시)에 시작한다(Attendance.Day와 같다). 발급일을 첫째 날로 30일.
        var start = new DateTimeOffset(day, TimeSpan.Zero).AddHours(-4);
        if (start > now.AddDays(1)) return null;
        var deadline = start.AddDays(ValidDays);
        return new RequestId(V2 + text.Substring(3, 10) + "." + id.ToString("N"), deadline, deadline.AddDays(1).ToUnixTimeSeconds());
    }

    /// <summary>
    /// 경제 버전. 2는 v2 ID를 만들고 request_expired를 아는 앱(2026-12-26). v1Until(런타임 economyV1Until, 전환일 C)부터
    /// 구형 앱(1)의 요청은 받지 않는다. 정하지 않았으면 1도 받는다.
    /// </summary>
    // 전환일 C(런타임 economyV1Until)는 오프셋을 적은 ISO 시각만 받는다. 날짜만·문화권 형식은 해석이 갈려 거절한다(functions.mjs economySwitchDate와 같은 규칙).
    private static readonly string[] SwitchFormats = { "yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'" };
    // zzz는 +0900·+9:00도 받으므로 끝을 따로 확인한다. 검사 사례는 test/switch-date-cases.json을 JS와 함께 쓴다.
    internal static bool TryParseSwitch(string text, out DateTimeOffset until)
    {
        until = default;
        return text != null && System.Text.RegularExpressions.Regex.IsMatch(text, @"(?:Z|[+-][0-9]{2}:[0-9]{2})\z")
            && DateTimeOffset.TryParseExact(text, SwitchFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out until)
            && until.Year >= 2026 && until.Year < 9000;
    }
    internal static bool AcceptsClient(int? version, DateTimeOffset now, DateTimeOffset? v1Until) =>
        version == 2 || (version == 1 && (v1Until == null || now < v1Until));

    internal bool ExpiredAt(DateTimeOffset now) => Deadline is { } deadline && now >= deadline;
}

internal sealed record EconomyPlan(string Key, string Action, string InputHash, int Diamond = 0, int Gold = 0,
    int Essence = 0, bool UnlockRemoveAds = false, IReadOnlyDictionary<string, int> Items = null,
    IapPurchase Purchase = null, DailyShopPurchase DailyShop = null,
    PackagePurchaseLimit PackageLimit = null, bool Refund = false,
    int Stamina = 0, AttendanceChange Attendance = null, ResearchBatch Research = null,
    StaminaEntry Entry = null, string Result = null, CharacterLevelUp CharacterLevel = null,
    IReadOnlyCollection<string> Ownership = null, BattleProgress Battle = null, RoundRewardClaim RoundReward = null,
    MissionChange Missions = null, IReadOnlyDictionary<string, int> LegacyPackages = null,
    bool RetryableRejection = false, bool RevokeRemoveAds = false, long ExpiresAt = 0);

internal interface IEconomyStore
{
    Task<EconomyState> ReadState(string owner);
    Task<EconomyOperation> ReadOperation(string key);
    Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, IapPurchase purchase, bool refund);
    Task<bool> TryInsertOperation(EconomyOperation operation);
    Task<int> DeleteExpiredOperations(string owner, long cutoffUnix);
}

internal sealed class BackndEconomyStore(Client db) : IEconomyStore
{
    public Task<EconomyState> ReadState(string owner) =>
        db.From<EconomyState>().Where(x => x.Owner == owner).FirstOrDefault();

    public Task<EconomyOperation> ReadOperation(string key) =>
        db.From<EconomyOperation>().Where(x => x.Key == key).FirstOrDefault();

    // DEV diagnostics only: the last database refusal, without request data.
    internal string LastFailure { get; private set; }

    public Task<bool> TryInsertOperation(EconomyOperation operation) =>
        CommitAsync(db.Transaction().From<EconomyOperation>().Insert(operation));

    public async Task<int> DeleteExpiredOperations(string owner, long cutoffUnix) =>
        (await db.From<EconomyOperation>().Where(EconomyService.ExpiredOperation(owner, cutoffUnix)).Delete()).AffectedRows;

    /// <summary>전역 환불 대조 진행 행(시스템 소유, 재화 없음)만 리비전 조건부로 바꾼다. 계정의 경제 원장 행은 이 경로로 바꾸지 못한다.</summary>
    internal async Task<bool> TryUpdateRefundSync(long expectedRevision, EconomyOperation row)
    {
        string key = row.Key, owner = IapRefund.SyncOwner;
        if (row.Owner != owner) return false;
        var saved = await db.From<EconomyOperation>().Where(x => x.Key == key && x.Owner == owner && x.Revision == expectedRevision)
            .Set(x => x.Outcome, row.Outcome).Set(x => x.Result, row.Result).Set(x => x.Revision, row.Revision)
            .Set(x => x.CommittedAt, row.CommittedAt).Update();
        return saved.AffectedRows == 1;
    }

    private async Task<bool> CommitAsync(TransactionBuilder transaction)
    {
        try
        {
            var result = await transaction.Commit();
            if (!result.Success)
                LastFailure = $"commit:{result.Error}:{result.Message}:{result.TotalAffectedRows}/{result.OperationCount}";
            return result.Success;
        }
        catch (DatabaseException error)
        {
            LastFailure = $"{error.FailureKind}:{error.TableName}:{error.Operation}:{error.Message}";
            throw;
        }
    }

    // DEV probe: a conditional update that matches no row must abort the whole transaction.
    internal async Task<JObject> ProbeStaleRevisionAsync(string owner)
    {
        var state = await ReadState(owner);
        if (state == null) return EconomyService.Status("account_not_ready");
        long revision = state.Revision, stale = state.Revision - 1;
        var probe = new EconomyOperation
        {
            Key = EconomyService.HashParts("qa_cas_probe", owner, Guid.NewGuid().ToString("N")), Owner = owner,
            Action = "qa_cas_probe", InputHash = "probe", Outcome = "probe", Result = "{}",
            CommittedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), Revision = 0
        };
        var transaction = db.Transaction();
        transaction.From<EconomyState>().Where(x => x.Owner == owner && x.Revision == stale)
            .Set(x => x.Revision, revision + 1).Update();
        TransactionResult result = null;
        string error = null;
        try { result = await transaction.From<EconomyOperation>().Insert(probe).Commit(); }
        catch (DatabaseException failure) { error = $"{failure.FailureKind}:{failure.Message}"; }
        string key = probe.Key;
        bool leaked = await db.From<EconomyOperation>().Where(x => x.Key == key).FirstOrDefault() != null;
        var after = await ReadState(owner);
        return new JObject
        {
            ["status"] = "qa_probe", ["success"] = result?.Success, ["affectedRows"] = result?.TotalAffectedRows,
            ["operations"] = result?.OperationCount, ["error"] = error ?? result?.Error, ["message"] = result?.Message,
            ["probeRowCommitted"] = leaked, ["revisionUnchanged"] = after?.Revision == revision
        };
    }

    public async Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, IapPurchase purchase, bool refund)
    {
        var transaction = db.Transaction();
        if (current == null)
            transaction.From<EconomyState>().Insert(next);
        else
        {
            string owner = current.Owner;
            long revision = current.Revision;
            transaction.From<EconomyState>().Where(x => x.Owner == owner && x.Revision == revision)
                .Set(x => x.Revision, next.Revision).Set(x => x.Diamond, next.Diamond)
                .Set(x => x.Gold, next.Gold).Set(x => x.Essence, next.Essence)
                .Set(x => x.Stamina, next.Stamina).Set(x => x.AttendanceVisitDay, next.AttendanceVisitDay)
                .Set(x => x.AttendanceClaimDay, next.AttendanceClaimDay).Set(x => x.AttendanceVisits, next.AttendanceVisits)
                .Set(x => x.AttendanceClaims, next.AttendanceClaims)
                .Set(x => x.RemoveAds, next.RemoveAds).Set(x => x.Items, next.Items)
                .Set(x => x.DailyShopDay, next.DailyShopDay).Set(x => x.DailyShopPurchases, next.DailyShopPurchases)
                .Set(x => x.PackageCounts, next.PackageCounts).Set(x => x.Upgrades, next.Upgrades)
                .Set(x => x.StaminaAt, next.StaminaAt).Set(x => x.Characters, next.Characters)
                .Set(x => x.AccountProgress, next.AccountProgress).Set(x => x.MissionProgress, next.MissionProgress).Update();
        }
        if (purchase != null)
        {
            string receiptId = purchase.ReceiptId;
            string purchaseOwner = next.Owner;
            string committedAt = operation.CommittedAt;
            if (refund)
            {
                transaction.From<IapPurchase>()
                    .Where(x => x.ReceiptId == receiptId && x.Owner == purchaseOwner && x.PurchaseState == "granted")
                    .Set(x => x.PurchaseState, "revoked")
                    .Set(x => x.StoreState, "refunded")
                    .Set(x => x.RevokedAt, committedAt)
                    .Update();
            }
            else
            {
                string period = purchase.PackagePeriod;
                transaction.From<IapPurchase>()
                    .Where(x => x.ReceiptId == receiptId && x.Owner == purchaseOwner && x.PurchaseState == "verified")
                    .Set(x => x.PurchaseState, "granted")
                    .Set(x => x.GrantedAt, committedAt)
                    .Set(x => x.PackagePeriod, period)
                    .Update();
            }
        }
        return await CommitAsync(transaction.From<EconomyOperation>().Insert(operation));
    }
}

// log은 확정된 변화 한 건마다 한 번 부른다. 실패해도 확정 결과는 바뀌지 않는다.
// clock·v1Deadline은 요청 ID 기한 판정에만 쓴다(기본은 현재 시각, v1 기한 없음).
internal sealed class EconomyService(IEconomyStore store, Action<JObject> log = null, Func<DateTimeOffset> clock = null,
    DateTimeOffset? v1Deadline = null)
{
    internal const int StringColumnByteLimit = 4000;
    internal const int PackageHistoryRetentionWeeks = 8;
    private const string RequestBound = "request_bound";

    internal static string HashParts(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(parts)))).ToLowerInvariant();

    internal static string RequestKey(string owner, RequestId requestId) => HashParts("request", owner, requestId.Text);

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>요청의 requestId·batchId·runId. 형식이 틀렸거나 발급일이 너무 앞서면 null(invalid_request).</summary>
    internal RequestId ReadRequestId(JToken token) => token?.Type == JTokenType.String ? RequestId.Parse((string)token, Now, v1Deadline) : null;

    /// <summary>
    /// 원장에 없는 요청을 새로 실행할 기한이 지났는지. 처리기는 원장 재생 다음에 확인하고, 지났으면 행을 남기지 않고
    /// request_expired로 끝낸다(지난 원장은 지워졌을 수 있어 다시 실행하면 이중 차감·지급이 된다).
    /// </summary>
    internal bool Expired(RequestId requestId) => requestId.ExpiredAt(Now);

    /// <summary>KST 05시 날짜(Attendance.Day)의 표시 행을 지워도 되는 시각: 그날이 끝나고 7일 뒤(UTC Unix 초).</summary>
    internal static long DayMarkerExpiry(string day) =>
        new DateTimeOffset(DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(1).AddHours(-4), TimeSpan.Zero)
            .AddDays(7).ToUnixTimeSeconds();

    /// <summary>지울 원장 행: 이 계정의, 만료 시각이 있고 지난 행. 실제 저장소와 검사용 저장소가 같은 식을 쓴다.</summary>
    internal static System.Linq.Expressions.Expression<Func<EconomyOperation, bool>> ExpiredOperation(string owner, long cutoffUnix) =>
        x => x.Owner == owner && x.ExpiresAt > 0 && x.ExpiresAt <= cutoffUnix;

    /// <summary>
    /// 만료된 표시 행을 지운다. 경제 요청 경로에 있으므로 실패는 -1, 상한을 넘기면 기다리지 않고 -2(다음 날 다시 지운다).
    /// </summary>
    internal async Task<int> DeleteExpiredOperationsAsync(string owner, DateTimeOffset now, int limitMs = 3000)
    {
        try
        {
            var delete = store.DeleteExpiredOperations(owner, now.ToUnixTimeSeconds());
            if (await Task.WhenAny(delete, Task.Delay(limitMs)) != delete) return -2;
            return await delete;
        }
        catch (Exception) { return -1; }
    }

    internal Task<EconomyOperation> ReadOperationAsync(string key) => store.ReadOperation(key);
    internal Task<EconomyState> ReadStateAsync(string owner) => store.ReadState(owner);

    // Bind the retry ID separately because different devices can claim the same natural key.
    // 기한이 지난 ID는 바인딩을 새로 만들지 않는다. 자연키가 확정됐으면 호출자가 재생하고, 없으면 request_expired로 끝낸다.
    internal async Task<string> BindClaimRequestAsync(string owner, RequestId requestId, string action, string fingerprint, bool register = true)
    {
        string key = RequestKey(owner, requestId);
        var existing = await store.ReadOperation(key);
        if (existing == null && (!register || Expired(requestId))) return null;
        var binding = existing == null
            ? await RecordOutcomeAsync(owner, key, action, fingerprint, RequestBound, requestId.ExpiresAt)
            : await ReplayAsync(existing, owner, action, fingerprint);
        string status = (string)binding["status"];
        return status == RequestBound ? null : status;
    }

    internal async Task<JObject> CommitAsync(string owner, EconomyPlan plan, bool allowNewAccount = false)
    {
        var sent = new List<(string At, JObject Entry)>();
        // 응답을 못 받은 커밋은 원장에 이 호출이 보낸 행이 있을 때만 기록한다(다른 요청이 확정한 행은 그 요청이 기록한다).
        void LogSent(EconomyOperation found)
        {
            if (found.Outcome == "committed" && found.Owner == owner && found.Action == plan.Action && found.InputHash == plan.InputHash)
                WriteLog(sent.FirstOrDefault(attempt => attempt.At == found.CommittedAt).Entry);
        }
        Task<JObject> Replay(EconomyOperation found)
        {
            LogSent(found);
            return ReplayAsync(found, owner, plan.Action, plan.InputHash);
        }
        async Task<JObject> Reject(string status)
        {
            var outcome = await RecordOutcomeAsync(owner, plan.Key, plan.Action, plan.InputHash, status, plan.ExpiresAt);
            // 앞 시도가 이미 확정됐으면 거절 대신 그 결과가 돌아온다. 로그용 조회가 실패해도 결과는 그대로 돌려준다.
            try { if (sent.Count > 0 && await store.ReadOperation(plan.Key) is { } landed) LogSent(landed); }
            catch (Exception) { }
            return outcome;
        }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var existing = await store.ReadOperation(plan.Key);
            if (existing != null) return await Replay(existing);
            var current = await store.ReadState(owner);
            if (current == null && !allowNewAccount) return Status("account_not_ready");
            var (error, next) = Apply(owner, current, plan);
            if (plan.DailyShop is { } daily && !daily.IsCurrent())
                return await Reject("offer_changed");
            if (error != null)
            {
                // Verified Play payments and refunds stay recoverable after a temporary balance limit.
                // Natural-key claims must not consume the key on a temporary rejection.
                if (plan.Purchase != null || plan.Refund || plan.Attendance != null || plan.CharacterLevel != null || plan.RoundReward != null
                    || plan.RetryableRejection)
                {
                    existing = await store.ReadOperation(plan.Key);
                    return existing == null ? Status(error) : await Replay(existing);
                }
                return await Reject(error);
            }

            var operation = new EconomyOperation
            {
                Key = plan.Key,
                Owner = owner,
                Action = plan.Action,
                InputHash = plan.InputHash,
                Revision = next.Revision,
                Outcome = "committed",
                Result = plan.Battle?.Result(plan.Result) ?? plan.Result ?? "{}",
                CommittedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ExpiresAt = plan.ExpiresAt
            };
            var entry = DescribeLog(current, next, plan, operation);
            sent.Add((operation.CommittedAt, entry));
            try
            {
                if (await store.TryCommit(current, next, operation, plan.Purchase, plan.Refund))
                {
                    WriteLog(entry);
                    return Committed(operation, next);
                }
            }
            catch (DatabaseException)
            {
                // A response error can arrive after commit. Look up the same operation before retrying.
            }
        }
        var committed = await store.ReadOperation(plan.Key);
        return committed == null ? Status("retry") : await Replay(committed);
    }

    private JObject DescribeLog(EconomyState before, EconomyState after, EconomyPlan plan, EconomyOperation operation)
    {
        if (log == null) return null;
        try { return EconomyLog.Describe(before, after, plan, operation); }
        catch (Exception) { return null; }
    }

    private void WriteLog(JObject entry)
    {
        if (entry == null) return;
        try { log(entry); }
        catch (Exception) { } // 원장이 근거다. 로그가 빠져도 지급 결과는 그대로 둔다.
    }

    // expiresAt: 요청 ID의 원장 보존 시각(RequestId.ExpiresAt). 최종 거절도 그 요청과 함께 지운다.
    internal async Task<JObject> RecordOutcomeAsync(string owner, string key, string action, string fingerprint, string status, long expiresAt = 0)
    {
        var operation = new EconomyOperation
        {
            Key = key,
            Owner = owner,
            Action = action,
            InputHash = fingerprint,
            Outcome = status,
            Result = "{}",
            CommittedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ExpiresAt = expiresAt
        };
        // The unique key fences conflicting in-flight attempts and later retries.
        try
        {
            if (await store.TryInsertOperation(operation)) return Status(status);
        }
        catch (DatabaseException) { }
        var existing = await store.ReadOperation(key);
        return existing == null ? Status("retry") : await ReplayAsync(existing, owner, action, fingerprint);
    }

    /// <summary>
    /// 재화를 바꾸지 않는 표시 행(하루 1회 확인 문, 복구 자리)을 키가 없을 때만 넣는다. 이 호출이 넣었으면 true.
    /// 키가 이미 있거나 DB 결과를 알 수 없으면 false이므로, 호출자는 행을 다시 읽어 판단한다. 원장 열은 NOT NULL이라 빈 값을 쓰지 않는다.
    /// </summary>
    internal async Task<bool> TryInsertMarkerAsync(string owner, string key, string action, string fingerprint, string outcome, long expiresAt = 0)
    {
        var marker = new EconomyOperation
        {
            Key = key, Owner = owner, Action = action, InputHash = fingerprint, Outcome = outcome, Result = "{}",
            CommittedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ExpiresAt = expiresAt
        };
        try { return await store.TryInsertOperation(marker); }
        catch (DatabaseException) { return false; }
    }

    internal async Task<JObject> ReplayAsync(EconomyOperation operation, string owner, string action, string fingerprint)
    {
        if (operation.Owner != owner || operation.Action != action || operation.InputHash != fingerprint)
            return Status("operation_conflict");
        if (operation.Outcome != "committed") return Status(operation.Outcome);
        // A commit can become visible before its state read catches up. Keep the same request pending.
        var state = await store.ReadState(owner);
        return state == null || state.Revision < operation.Revision ? Status("retry") : Committed(operation, state);
    }

    private static JObject Committed(EconomyOperation operation, EconomyState state)
    {
        var result = new JObject { ["status"] = "committed", ["operationId"] = operation.Key, ["snapshot"] = state.Snapshot() };
        if (!string.IsNullOrEmpty(operation.Result) && operation.Result != "{}") result["result"] = JObject.Parse(operation.Result);
        return result;
    }

    internal static (string Error, EconomyState State) Apply(string owner, EconomyState current, EconomyPlan plan)
    {
        var items = JObject.Parse(string.IsNullOrEmpty(current?.Items) ? "{}" : current.Items);
        string dailyDay = current?.DailyShopDay ?? "";
        string dailyPurchases = string.IsNullOrEmpty(current?.DailyShopPurchases) ? "{}" : current.DailyShopPurchases;
        if (plan.DailyShop is { } daily)
        {
            if (string.CompareOrdinal(daily.Day, dailyDay) < 0) return ("offer_changed", null);
            if ((daily.Cost == "Gold" && (current?.Gold ?? 0) < daily.Price)
                || (daily.Cost == "Diamond" && (current?.Diamond ?? 0) < daily.Price)) return ("insufficient_balance", null);
            var counts = daily.Day == dailyDay ? JObject.Parse(dailyPurchases) : new JObject();
            string offer = daily.OfferId.ToString(CultureInfo.InvariantCulture);
            int count = (int?)counts[offer] ?? 0;
            if (count >= daily.Limit) return ("purchase_limit", null);
            counts[offer] = count + 1;
            dailyDay = daily.Day;
            dailyPurchases = counts.ToString(Formatting.None);
        }
        string packageCounts = string.IsNullOrEmpty(current?.PackageCounts) ? "{}" : current.PackageCounts;
        if (plan.PackageLimit is { } packageLimit)
        {
            var counts = JObject.Parse(packageCounts);
            DateTimeOffset now = (packageLimit.Now ?? (() => DateTimeOffset.UtcNow))();
            DateTime day = now.UtcDateTime.AddHours(4).Date;
            DateTime cutoffWeek = day.AddDays(-((int)day.DayOfWeek + 6) % 7).AddDays(-7 * PackageHistoryRetentionWeeks);
            foreach (var prop in counts.Properties().ToList())
            {
                if (prop.Name == packageLimit.Key) continue;
                int colon = prop.Name.LastIndexOf(':');
                if (colon < 0) continue;
                string periodPart = prop.Name[(colon + 1)..];
                if (periodPart != "account"
                    && DateTime.TryParseExact(periodPart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var weekDate)
                    && weekDate < cutoffWeek)
                {
                    prop.Remove();
                }
            }
            int limitColon = packageLimit.Key.LastIndexOf(':');
            if (limitColon >= 0 && DateTime.TryParseExact(packageLimit.Key[(limitColon + 1)..], "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var limitWeek) && limitWeek < cutoffWeek)
                return ("review_required", null);
            int count = (int?)counts[packageLimit.Key] ?? 0;
            if (count >= packageLimit.Limit) return ("purchase_limit", null);
            counts[packageLimit.Key] = count + 1;
            packageCounts = counts.ToString(Formatting.None);
            if (Encoding.UTF8.GetByteCount(packageCounts) > StringColumnByteLimit) return ("purchase_history_limit", null);
        }
        if (plan.LegacyPackages != null)
        {
            if (LegacyPackages.IsDone(JObject.Parse(packageCounts))) return (LegacyPackages.AlreadyImported, null);
            packageCounts = LegacyPackages.Merge(packageCounts, plan.LegacyPackages);
            if (Encoding.UTF8.GetByteCount(packageCounts) > StringColumnByteLimit) return ("purchase_history_limit", null);
        }
        long diamond = (long)(current?.Diamond ?? 0) + plan.Diamond;
        long gold = (long)(current?.Gold ?? 0) + plan.Gold;
        long essence = (long)(current?.Essence ?? 0) + plan.Essence;
        long stamina = (long)(current?.Stamina ?? 0) + plan.Stamina;
        // 환불 회수는 잔액을 마이너스로 남긴다(2026-12-09 결정). 마이너스 잔액은 지급으로 메울 수 있고 차감은 막는다.
        if (!plan.Refund && ((plan.Diamond < 0 && diamond < 0) || (plan.Gold < 0 && gold < 0)
            || (plan.Essence < 0 && essence < 0) || (plan.Stamina < 0 && stamina < 0)))
            return ("insufficient_balance", null);
        if (stamina < 0 || diamond < int.MinValue || gold < int.MinValue || essence < int.MinValue) return ("economy_limit", null);
        if (diamond > int.MaxValue || gold > int.MaxValue || essence > int.MaxValue || stamina > int.MaxValue || current?.Revision == long.MaxValue)
            return ("economy_limit", null);
        if (plan.Items != null)
        {
            foreach (var item in plan.Items)
            {
                if (!IsItemKey(item.Key) || item.Value == 0) return ("invalid_item", null);
                string key = item.Key;
                long count = (long)((int?)items[key] ?? 0) + item.Value;
                if (count < 0) return ("insufficient_items", null);
                if (count > int.MaxValue) return ("economy_limit", null);
                if (count == 0) items.Remove(key);
                else items[key] = count;
            }
        }
        string inventory = items.ToString(Formatting.None);
        if (Encoding.UTF8.GetByteCount(inventory) > StringColumnByteLimit) return ("inventory_limit", null);
        if (Encoding.UTF8.GetByteCount(dailyPurchases) > StringColumnByteLimit) return ("purchase_history_limit", null);
        var next = new EconomyState
        {
            Owner = owner,
            Revision = (current?.Revision ?? 0) + 1,
            Diamond = (int)diamond,
            Gold = (int)gold,
            Essence = (int)essence,
            Stamina = (int)stamina,
            RemoveAds = (current?.RemoveAds == true && !plan.RevokeRemoveAds) || plan.UnlockRemoveAds,
            Items = inventory,
            DailyShopDay = dailyDay,
            DailyShopPurchases = dailyPurchases,
            PackageCounts = packageCounts,
            AttendanceVisitDay = current?.AttendanceVisitDay ?? "",
            AttendanceClaimDay = current?.AttendanceClaimDay ?? "",
            AttendanceVisits = current?.AttendanceVisits ?? 0,
            AttendanceClaims = current?.AttendanceClaims ?? 0,
            Upgrades = string.IsNullOrEmpty(current?.Upgrades) ? "{}" : current.Upgrades,
            StaminaAt = current?.StaminaAt ?? 0,
            Characters = string.IsNullOrEmpty(current?.Characters) ? "{}" : current.Characters,
            AccountProgress = string.IsNullOrEmpty(current?.AccountProgress) ? "{}" : current.AccountProgress,
            MissionProgress = string.IsNullOrEmpty(current?.MissionProgress) ? "{}" : current.MissionProgress
        };
        string changeError = plan.Attendance == null ? null : Attendance.Apply(next, plan.Attendance);
        if (changeError == null && plan.Research != null) changeError = ResearchUpgrade.Apply(next, plan.Research);
        // A stale request can reach this revision after a newer stamina action. Keep its clock monotonic.
        if (changeError == null && plan.Entry is { } entry)
            changeError = BattleRun.ApplyEntry(next, entry with { Now = Math.Max(entry.Now, next.StaminaAt) });
        if (changeError == null && plan.CharacterLevel != null) changeError = CharacterUpgrade.Apply(next, plan.CharacterLevel);
        if (changeError == null && plan.Ownership != null) changeError = CharacterOwnership.Apply(next, plan.Ownership);
        if (changeError == null && plan.Battle != null) changeError = AccountProgression.Apply(next, plan.Battle);
        if (changeError == null && plan.RoundReward != null) changeError = RoundReward.Apply(next, plan.RoundReward);
        if (changeError == null && plan.Missions != null) changeError = MissionClaim.Apply(next, plan.Missions);
        return changeError == null ? (null, next) : (changeError, null);
    }

    internal static bool IsItemKey(string key)
    {
        if (key == null) return false;
        int separator = key.IndexOf(':');
        return separator > 0 && key[..separator] is ("unit" or "chief" or "deck")
            && int.TryParse(key.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            && id > 0 && key[(separator + 1)..] == id.ToString(CultureInfo.InvariantCulture);
    }

    internal static JObject Status(string status) => new() { ["status"] = status };
}
