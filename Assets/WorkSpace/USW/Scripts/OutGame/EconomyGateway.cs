using System;
using System.Globalization;
using BackEnd;
using Cysharp.Threading.Tasks;
using GaeGGUL.IAP;
using Newtonsoft.Json.Linq;
using UnityEngine;

internal static class EconomyGateway
{
// GGD_SERVER_ECONOMY는 서버 경제 빌드 메뉴만 지정한다. 차트·펑션 환경은 빌드 종류(DEV/LIVE)를 따른다.
#if GGD_SERVER_ECONOMY && UNITY_ANDROID && !UNITY_EDITOR
    internal static readonly bool Enabled = true;
#else
    internal static readonly bool Enabled = false;
#endif

    /// <summary>강화·소비·정산 대기열이 함께 쓰는 재시도 판정. 계정 데이터를 비울 때 초기화한다.</summary>
    internal static readonly EconomyRetryGate Retry = new();

    /// <summary>잔액에 걸린 강화·소비가 아직 서버에서 확정되지 않았는지. 거절된 소비는 로비의 재화 동기화 안내가 따로 처리한다.</summary>
    internal static bool HasUnconfirmedWallet(PlayerDataController balances) => Enabled && !balances.Spend.NeedsReload
        && (balances.Spend.HasPending || ResearchUpgradeQueue.HasPending || Backend.IsLogin && HasLegacyWalletRequest(Backend.UserInDate));

    // 이전 앱이 단건으로 보내고 결과를 모르는 교환. 새로 만들지 않고 남은 것만 확정한다(FlushLegacyWalletAsync).
    [Serializable]
    private sealed class PendingExchange
    {
        public int OfferId;
        public string Day;
        public string Quote;
        public string RequestId;
    }

    internal static string Quote(int id, string section, CurrencyType cost, int price, CurrencyType reward, int amount, int limit) =>
        string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}:{4}:{5}:{6}", id, section, cost, price, reward, amount, limit);

    internal static UniTask<(string Status, JArray Posts, bool CleanupPending)> LoadAdminMailAsync(PlayerDataController balances) =>
        LoadMailAsync(balances, "mail_list");

    internal static UniTask<(string Status, JArray Posts, bool CleanupPending)> LoadCouponMailAsync(PlayerDataController balances) =>
        LoadMailAsync(balances, "coupon_list");

    private static async UniTask<(string Status, JArray Posts, bool CleanupPending)> LoadMailAsync(
        PlayerDataController balances, string operation)
    {
        int generation = balances.SessionGeneration;
        var result = await DiamondPurchaseService.InvokeServerAsync(Request(operation));
        if (!balances.OwnsSession(generation)) return ("retry", null, false);
        string status = (string)result?["status"] ?? "retry";
        if (status != "ready") return (status, null, false);
        return result["posts"] is JArray posts && balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject)
            ? (status, posts, (bool?)result["cleanupPending"] == true) : ("retry", null, false);
    }

    internal static UniTask<(string Status, bool CleanupPending)> ClaimAdminMailAsync(PlayerDataController balances, string postId) =>
        ClaimMailAsync(balances, "mail_claim", postId);

    internal static UniTask<(string Status, bool CleanupPending)> ClaimCouponMailAsync(PlayerDataController balances, string postId) =>
        ClaimMailAsync(balances, "coupon_claim", postId);

    private static async UniTask<(string Status, bool CleanupPending)> ClaimMailAsync(
        PlayerDataController balances, string operation, string postId)
    {
        int generation = balances.SessionGeneration;
        var request = Request(operation);
        request.Add("postId", postId);
        // A restart or another tap can recover the same action without generating a new request ID.
        string identity = GGD.BackendCharts.ChartEnvironment.Prefix + operation + ":" + Backend.UserInDate + ":" + postId;
        request.Add("requestId", EconomyRequestId.From(DiamondPurchaseService.AccountHash(identity).Substring(0, 32), ServerClock.LastKnownUtcNow));
        var result = await DiamondPurchaseService.InvokeServerAsync(request);
        if (!balances.OwnsSession(generation)) return ("retry", false);
        string status = (string)result?["status"] ?? "retry";
        if (status != "committed") return (status, false);
        return balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject)
            ? (status, (bool?)result["cleanupPending"] == true) : ("retry", false);
    }

    internal static async UniTask RefreshAsync(PlayerDataController balances)
    {
        LastSnapshotStatus = null; // 이전 시도의 결과(업데이트 필요 등)가 이번 실패 사유로 읽히지 않게 한다.
        if (!Enabled || !Backend.IsLogin) return;
        int generation = balances.SessionGeneration;
        // 스냅샷도 못 받으면 대기열을 보내도 실패한다. 재시도 횟수만 쓰므로 여기서 멈춘다.
        if (!await RefreshSnapshotAsync(balances) || !balances.OwnsSession(generation)) return;
        if (HasLegacyWalletRequest(Backend.UserInDate))
        {
            if (balances.Spend.Enabled) await balances.Spend.FlushAsync(); // 재시도 횟수를 함께 센다.
            else await FlushLegacyWalletAsync(balances);
            if (!balances.OwnsSession(generation)) return;
        }
        await balances.Spend.RestoreAsync();
        if (balances.OwnsSession(generation)) await ResearchUpgradeQueue.FlushAsync(balances);
        if (balances.OwnsSession(generation)) await FlushBattlesAsync(balances);
    }

    /// <summary>이전 앱이 단건으로 보낸 뒤 결과를 모르는 교환·스태미나 충전을 저장된 요청 ID로 확정한다. 새 요청은 만들지 않는다.</summary>
    internal static async UniTask<bool> FlushLegacyWalletAsync(PlayerDataController balances)
    {
        int generation = balances.SessionGeneration;
        string owner = Backend.UserInDate;
        string key = PendingKey(owner);
        if (SignedPrefs.HasKey(key))
        {
            Param request = null;
            if (ReadPending(key) is { } pending)
            {
                request = Request(string.IsNullOrEmpty(pending.Day) ? "buy_exchange" : "buy_daily");
                request.Add("offerId", pending.OfferId);
                if (!string.IsNullOrEmpty(pending.Day)) request.Add("day", pending.Day);
                request.Add("quote", pending.Quote);
                request.Add("requestId", pending.RequestId);
            }
            await ConfirmLegacyAsync(balances, generation, key, request);
        }
        if (!balances.OwnsSession(generation)) return false;
        key = RefillKey(owner);
        if (SignedPrefs.HasKey(key))
        {
            Param request = null;
            string requestId = SignedPrefs.GetString(key);
            if (Guid.TryParseExact(requestId, "N", out _))
            {
                request = Request("stamina_refill");
                request.Add("requestId", requestId);
            }
            await ConfirmLegacyAsync(balances, generation, key, request);
        }
        return balances.OwnsSession(generation) && !HasLegacyWalletRequest(owner);
    }

    // request가 null이면 읽을 수 없는 기록이라 다시 보낼 수 없다. 확정되거나 최종 거절된 기록만 지운다.
    private static async UniTask ConfirmLegacyAsync(PlayerDataController balances, int generation, string key, Param request)
    {
        if (request != null)
        {
            var response = await DiamondPurchaseService.InvokeServerAsync(request);
            if (!balances.OwnsSession(generation)) return;
            string status = (string)response?["status"];
            if (EconomyRetryGate.IsUnconfirmed(status)) return;
            if (status == "committed" && !balances.ApplyEconomySnapshot(generation, response["snapshot"] as JObject)) return;
            if (status == "offer_changed") Table.Shop.Catalog.Invalidate();
        }
        SignedPrefs.DeleteKey(key);
        PlayerPrefs.Save();
    }

    [Serializable]
    private sealed class PendingEntry
    {
        public string RunId;
    }

    internal static string GetKeptEntry() => ReadEntry(EntryKey(Backend.UserInDate))?.RunId;

    /// <summary>The battle started with this run; a later entry needs a new reservation.</summary>
    internal static void ForgetEntry(string runId)
    {
        if (!Enabled || !Backend.IsLogin) return;
        string key = EntryKey(Backend.UserInDate);
        if (!SignedPrefs.HasKey(key) || ReadEntry(key)?.RunId != runId) return;
        SignedPrefs.DeleteKey(key);
        PlayerPrefs.Save();
    }

    /// <summary>A battle that never started gives its reservation back for the next entry.</summary>
    internal static void KeepEntry(string runId)
    {
        if (!Enabled || !Backend.IsLogin || !EconomyRequestId.IsValid(runId)) return;
        SignedPrefs.SetString(EntryKey(Backend.UserInDate), JsonUtility.ToJson(new PendingEntry { RunId = runId }));
        PlayerPrefs.Save();
    }

    [Serializable]
    private sealed class PendingBattle
    {
        public string RunId;
        public string Mode;
        public string Progress;
        /// <summary>Reached round, sent since 2026-12-07; 0 in older queues keeps their original request.</summary>
        public int Round;
        public bool Settled;
        public bool AdBonus;
        public bool AdBonusSent;
    }

    [Serializable]
    private sealed class PendingBattles
    {
        public System.Collections.Generic.List<PendingBattle> Items = new();
    }

    /// <summary>Stores the finished run before sending, so settlement survives a lost response or app exit.</summary>
    internal static void QueueSettlement(PlayerDataController balances, string runId, string mode, decimal progress, int round)
    {
        if (!Enabled || !Backend.IsLogin || !EconomyRequestId.IsValid(runId)) return;
        string key = BattleKey(Backend.UserInDate);
        var queue = ReadBattles(key);
        if (queue.Items.Exists(item => item.RunId == runId)) return;
        queue.Items.Add(new PendingBattle
        {
            RunId = runId, Mode = mode,
            Progress = decimal.Round(Math.Max(0m, progress), 6).ToString(CultureInfo.InvariantCulture),
            Round = Math.Max(0, round)
        });
        WriteBattles(key, queue);
        FlushBattlesAsync(balances).Forget();
    }

    /// <summary>Requests the advertisement bonus of a run; it is sent after the run's settlement.</summary>
    internal static void QueueAdBonus(PlayerDataController balances, string runId)
    {
        if (!Enabled || !Backend.IsLogin || !EconomyRequestId.IsValid(runId)) return;
        string key = BattleKey(Backend.UserInDate);
        var queue = ReadBattles(key);
        var item = queue.Items.Find(entry => entry.RunId == runId);
        // A run missing from the queue has already been settled and removed.
        if (item == null) queue.Items.Add(item = new PendingBattle { RunId = runId, Settled = true });
        if (item.AdBonus) return;
        item.AdBonus = true;
        WriteBattles(key, queue);
        FlushBattlesAsync(balances).Forget();
    }

    private static bool _flushingBattles;
    private static double _nextBattleRetry;
    private const double BattleRetrySeconds = 60, BattleFlushSeconds = 20;

    /// <summary>Called every second by the balance loop; retries a waiting settlement once a minute.</summary>
    internal static void RetryBattlesIfDue(PlayerDataController balances)
    {
        if (!Enabled || Retry.Halted || _flushingBattles || !Backend.IsLogin || Time.realtimeSinceStartupAsDouble < _nextBattleRetry) return;
        _nextBattleRetry = Time.realtimeSinceStartupAsDouble + BattleRetrySeconds;
        if (SignedPrefs.HasKey(BattleKey(Backend.UserInDate))) FlushBattlesAsync(balances).Forget();
    }

    // Re-reads the queue after every request, so work queued meanwhile is picked up by the same flush.
    // Each request is tried once per flush: a run waiting on the server does not hold back the runs after it.
    internal static async UniTask FlushBattlesAsync(PlayerDataController balances)
    {
        if (!Enabled || !Backend.IsLogin || _flushingBattles || Retry.Halted) return;
        string key = BattleKey(Backend.UserInDate);
        if (!SignedPrefs.HasKey(key)) return;
        _flushingBattles = true;
        var tried = new System.Collections.Generic.HashSet<string>();
        int generation = balances.SessionGeneration;
        string sendId = null; // 보냈지만 아직 결과를 모르는 요청
        bool failed = false;
        double startedAt = Time.realtimeSinceStartupAsDouble;
        try
        {
            if (balances.Spend.Enabled && await balances.Spend.FlushAsync() != "committed") return;
            while (balances.OwnsSession(generation))
            {
                var queue = ReadBattles(key);
                queue.Items.RemoveAll(item => item.Settled && (!item.AdBonus || item.AdBonusSent));
                WriteBattles(key, queue);
                var next = queue.Items.Find(item => !tried.Contains(BattleSendId(item))
                    && Retry.CanSend(BattleSendId(item), Time.realtimeSinceStartupAsDouble));
                if (next == null) return;
                // 느린 실패가 이어지면 로그인 제한 시간을 다 쓴다. 나머지는 다음 주기에 보낸다.
                if (failed && Time.realtimeSinceStartupAsDouble - startedAt > BattleFlushSeconds) return;
                bool settle = !next.Settled;
                sendId = BattleSendId(next);
                tried.Add(sendId);
                var request = Request(settle ? "battle_settle" : "battle_ad_bonus");
                request.Add("runId", next.RunId);
                if (settle)
                {
                    request.Add("mode", next.Mode);
                    request.Add("progress", next.Progress);
                    if (next.Round > 0) request.Add("round", next.Round);
                }
                string status = await SendBattleAsync(balances, generation, request);
                if (!balances.OwnsSession(generation)) return;
                // 응답 자체가 없으면 다음 정산도 같은 시간을 기다린다. 로그인 제한 시간을 쓰지 않게 이번 전송은 여기서 끝낸다.
                if (status == "no_response") return;
                if (status == "retry")
                {
                    Retry.Failed(sendId, Time.realtimeSinceStartupAsDouble, BattleRetrySeconds);
                    sendId = null;
                    failed = true;
                    if (Retry.Halted) return;
                    continue;
                }
                Retry.Resolved(sendId);
                sendId = null;
                queue = ReadBattles(key);
                var item = queue.Items.Find(entry => entry.RunId == next.RunId);
                if (item == null) continue;
                if (!settle) item.AdBonusSent = true;
                else if (status == "committed") item.Settled = true;
                // A refused settlement has nothing to repeat for its bonus.
                else item.Settled = item.AdBonusSent = true;
                WriteBattles(key, queue);
            }
        }
        catch (Exception error) { Debug.LogWarning("[EconomyGateway] battle flush: " + error.GetType().Name); }
        finally
        {
            if (sendId != null && balances.OwnsSession(generation))
                Retry.Failed(sendId, Time.realtimeSinceStartupAsDouble, BattleRetrySeconds);
            _flushingBattles = false;
        }
    }

    private static string BattleSendId(PendingBattle item) => (item.Settled ? "ad:" : "settle:") + item.RunId;

    private static async UniTask<string> SendBattleAsync(PlayerDataController balances, int generation, Param request)
    {
        var response = await DiamondPurchaseService.InvokeServerAsync(request);
        if (!balances.OwnsSession(generation)) return "retry";
        if (response == null) return "no_response";
        string status = (string)response["status"] ?? "retry";
        if (status == "committed")
            return balances.ApplyEconomySnapshot(generation, response["snapshot"] as JObject) ? status : "retry";
        // Final refusals leave the queue; anything else (network, chart, configuration) is retried later.
        // request_expired: 출격 ID 발급 영업일부터 30일이 지나 서버가 정산·광고를 새로 받지 않는다(원장 보존 2단계).
        if (status is "run_not_found" or "run_not_settled" or "invalid_request" or "operation_conflict" or "economy_limit"
            or "account_progress_invalid" or "account_progress_limit" or "request_expired")
        {
            Debug.LogWarning("[EconomyGateway] battle refused: " + status);
            return status;
        }
        if (status != "retry") Debug.LogWarning("[EconomyGateway] battle pending: " + status);
        return "retry";
    }

    private static PendingEntry ReadEntry(string key)
    {
        try
        {
            var entry = JsonUtility.FromJson<PendingEntry>(SignedPrefs.GetString(key));
            return entry != null && EconomyRequestId.IsValid(entry.RunId) ? entry : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static PendingBattles ReadBattles(string key)
    {
        if (!SignedPrefs.HasKey(key)) return new PendingBattles();
        try { return JsonUtility.FromJson<PendingBattles>(SignedPrefs.GetString(key)) ?? new PendingBattles(); }
        catch (ArgumentException) { return new PendingBattles(); }
    }

    private static void WriteBattles(string key, PendingBattles queue)
    {
        if (queue.Items.Count == 0) { if (SignedPrefs.HasKey(key)) SignedPrefs.DeleteKey(key); }
        else SignedPrefs.SetString(key, JsonUtility.ToJson(queue));
        PlayerPrefs.Save();
    }

    private static string EntryKey(string owner) => "GGD.Economy.Entry." + DiamondPurchaseService.AccountHash(owner);
    private static string BattleKey(string owner) => "GGD.Economy.Battle." + DiamondPurchaseService.AccountHash(owner);

    internal static async UniTask<bool> RefreshAttendanceAsync(PlayerDataController balances)
        => await RefreshSnapshotAsync(balances) && balances.ServerAttendanceRewards != null;

    private static int _refundCheckedGeneration = -1;
    /// <summary>마지막 economy_snapshot 결과(진단용): 서버 status, 응답 없음, 반영 실패.</summary>
    internal static string LastSnapshotStatus { get; private set; }

    /// <summary>서버가 이 앱의 경제 버전을 더 받지 않아 스냅샷을 거절했다(client_update_required). 다시 시도로는 풀리지 않는다.</summary>
    internal sealed class UpdateRequiredException : InvalidOperationException
    {
        internal UpdateRequiredException() : base("client_update_required") { }
    }

    /// <summary>전환 전 패키지 구매가 아직 서버 한도로 옮겨지지 않았다. 끝날 때까지 패키지 결제를 시작하지 않는다. 이전 펑션이면 항상 false.</summary>
    internal static bool PackageImportPending { get; private set; }

    /// <summary>지갑 스냅샷 반영 여부만 돌려준다. 출석 보상 미설정은 실패로 보지 않는다.</summary>
    internal static async UniTask<bool> RefreshSnapshotAsync(PlayerDataController balances)
    {
        int generation = balances.SessionGeneration;
        var request = Request("economy_snapshot");
        // 환불 회수 확인은 세션 첫 스냅샷에서 한 번만 서버에 맡긴다(뒤끝 요금 규칙 R2).
        // 보낸 순간 표시해 겹친 요청이 중복으로 붙이지 않는다. 실패해도 서버가 그날 첫 방문에 다시 확인한다.
        if (_refundCheckedGeneration != generation) { _refundCheckedGeneration = generation; request.Add("refundCheck", 1); }
        // 로그인의 첫 스냅샷은 환불·이전 구매·방문 확인까지 겹쳐 가장 느리고, 응답을 버리면 로그인이 실패한다. 이후에는 버튼이 기다리므로 짧게 둔다.
        bool first = !balances.HasEconomySnapshot;
        var response = await DiamondPurchaseService.InvokeServerAsync(request, first ? AppInitialization.SlowResponseSeconds : 15);
        // 쉬던 펑션은 첫 응답에 7초쯤 걸린다. 그날 첫 방문 처리까지 겹치면 펑션 실행 제한 10초에 끊긴다.
        // 같은 조회를 한 번만 더 보낸다. 그때는 펑션이 깨어 있고, 앞에서 끝낸 처리는 원장에 남아 되풀이되지 않는다.
        if (first && EconomyRetryGate.CanRepeatRead((string)response?["status"], DiamondPurchaseService.LastInvokeError) && !Retry.Halted && Backend.IsLogin && balances.OwnsSession(generation))
        {
            Debug.LogWarning("[Economy] 첫 스냅샷 재시도: " + (response == null ? DiamondPurchaseService.LastInvokeError : "retry"));
            response = await DiamondPurchaseService.InvokeServerAsync(Request("economy_snapshot"), AppInitialization.SlowResponseSeconds);
        }
        LastSnapshotStatus = response == null ? "no_response: " + DiamondPurchaseService.LastInvokeError : (string)response["status"] ?? "no_status";
        if ((string)response?["status"] != "ready" || !balances.OwnsSession(generation)) return false;
        balances.Spend.SetSupported((int?)response["spendBatchVersion"] == 1, (int?)response["spendBatchAttendance"] == 1,
            response["spendBatchActions"] as JArray);
        ResearchUpgradeQueue.CharactersSupported = (int?)response["upgradeBatchCharacters"] == 1;
        PackageImportPending = (int?)response["packageImportPending"] == 1;
        if (!balances.ApplyEconomySnapshot(generation, response["snapshot"] as JObject)) { LastSnapshotStatus = "apply_failed"; return false; }
        balances.ApplyAttendanceRewards(generation, response["attendanceRewards"] as JArray);
        return true;
    }

    /// <summary>로비 라운드 보상: 서버 최고 기록(스냅샷)과 현재 차트 키별 수령 여부를 받는다. 취소된 조회의 늦은 응답은 버린다.</summary>
    internal static async UniTask<string> LoadRoundRewardStatusAsync(PlayerDataController balances, System.Threading.CancellationToken token)
    {
        if (!Enabled || !Backend.IsLogin) return "account_not_ready";
        int generation = balances.SessionGeneration;
        var result = await DiamondPurchaseService.InvokeServerAsync(Request("round_reward_status"), AppInitialization.SlowResponseSeconds);
        if (token.IsCancellationRequested || !balances.OwnsSession(generation)) return "retry";
        string status = (string)result?["status"] ?? "retry";
        if (status != "ready") return status;
        return balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject)
            && balances.ApplyRoundRewardClaims(generation, result["claimed"] as JArray) ? status : "retry";
    }

    /// <summary>
    /// 계정·행동·보상 키 해시에 발급 영업일을 붙인다(v2). 대기열에 넣은 수령은 저장된 ID로 다시 보내고, 날짜가 바뀐 새 수령은
    /// 다른 ID가 되지만 서버가 보상 키 자연키로 한 번만 지급한다.
    /// </summary>
    internal static string ClaimRequestId(string operation, string key) => EconomyRequestId.From(DiamondPurchaseService.AccountHash(
        operation + ":" + Backend.UserInDate + ":" + key).Substring(0, 32), ServerClock.LastKnownUtcNow);

    /// <summary>이벤트 미션·퀘스트: 서버 진행·수령 대상 ID·수령 여부를 받는다(조회도 서버 방문으로 출석 진행을 기록한다).</summary>
    internal static async UniTask<string> LoadMissionStatusAsync(PlayerDataController balances)
    {
        if (!Enabled || !Backend.IsLogin) return "account_not_ready";
        int generation = balances.SessionGeneration;
        var result = await DiamondPurchaseService.InvokeServerAsync(Request("mission_status"));
        if (!balances.OwnsSession(generation)) return "retry";
        string status = (string)result?["status"] ?? "retry";
        if (status != "ready") return status;
        return balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject)
            && balances.ApplyMissionStatus(generation, result["missions"] as JArray) ? status : "retry";
    }

    internal static bool HasLegacyWalletRequest(string owner) =>
        SignedPrefs.HasKey(PendingKey(owner)) || SignedPrefs.HasKey(RefillKey(owner));

    private static string RefillKey(string owner) => "GGD.Economy.Refill." + DiamondPurchaseService.AccountHash(owner);

    internal static Param Request(string operation)
    {
        var request = new Param();
        request.Add("operation", operation);
        // 2: v2 요청 ID를 만들고 request_expired를 최종 거절로 처리하는 앱(2026-12-26). 서버는 전환일 C부터 1을 받지 않는다.
        request.Add("economyVersion", 2);
        return request;
    }

    private static PendingExchange ReadPending(string key)
    {
        try
        {
            var pending = JsonUtility.FromJson<PendingExchange>(SignedPrefs.GetString(key));
            return pending != null && pending.OfferId > 0 && !string.IsNullOrEmpty(pending.Quote)
                && Guid.TryParseExact(pending.RequestId, "N", out _) ? pending : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static string PendingKey(string owner) => "GGD.Economy.Exchange." + DiamondPurchaseService.AccountHash(owner);
}
