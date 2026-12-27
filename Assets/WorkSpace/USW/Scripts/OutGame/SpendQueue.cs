using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BackEnd;
using Cysharp.Threading.Tasks;
using GaeGGUL.IAP;
using GaeGGUL.Shop;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>Per-account journal of displayed spends awaiting server confirmation.</summary>
internal sealed class SpendQueue
{
    private const int MaxItems = 30;
    private const double FlushSeconds = 60;
    internal const string AttendanceClaim = "attendance_claim";
    internal const string RoundRewardClaim = "round_reward_claim";
    internal const string MissionClaim = "mission_claim";
    // 보상 수령 행동: 서버가 대상 키를 읽는 필드와, 다음 Tick에 바로 보낼지(미션은 이벤트가 끝나면 수령 자체가 막힌다).
    // 서버에 배포된 수령 행동은 여기 한 줄과 Claim 호출만 더하면 앱 빌드만으로 즉시 표시·묶음 확정·재시도가 붙는다.
    private static readonly Dictionary<string, (string Field, bool Soon)> Claims = new()
    {
        [RoundRewardClaim] = ("rewardKey", false),
        [MissionClaim] = ("claimTargetId", true)
    };
    private const string LegacyWallet = "legacy_wallet";
    private readonly PlayerDataController _balances;
    private Session _session;

    internal SpendQueue(PlayerDataController balances) => _balances = balances;

    [Serializable]
    internal sealed class Item
    {
        public string Operation, Id, Day, Quote, Mode, RewardKey;
        public int OfferId, Diamond, Gold, Essence, Stamina, Cost, Amount, Claim;
        public long StaminaAt;
        public bool LegacyEntry;

        internal JObject Request()
        {
            var item = new JObject { ["operation"] = Operation };
            if (Operation == "entry_reserve")
            {
                item["runId"] = Id;
                if (!LegacyEntry) item["expectedCost"] = Cost;
                if (!string.IsNullOrEmpty(Mode)) item["mode"] = Mode;
            }
            else
            {
                item["requestId"] = Id;
                if (Operation == AttendanceClaim)
                {
                    item["claimNumber"] = Claim;
                    item["day"] = Day;
                }
                else if (Claims.TryGetValue(Operation, out var claim)) item[claim.Field] = RewardKey;
                else if (Operation == "stamina_refill")
                {
                    item["expectedCost"] = Cost;
                    item["expectedAmount"] = Amount;
                }
                else
                {
                    item["offerId"] = OfferId;
                    item["quote"] = Quote;
                    if (Operation == "buy_daily") item["day"] = Day;
                }
            }
            return item;
        }
    }

    [Serializable]
    private sealed class Journal
    {
        public List<Item> InFlight = new();
        public List<Item> Queued = new();
        public string KeptEntry, Rejection;
    }

    private sealed class Session
    {
        internal readonly string Owner;
        internal readonly int Generation;
        internal readonly Journal Journal;
        internal bool Supported, AttendanceSupported, ProjectsInFlight, TriedRestore;
        // 서버가 spend_batch로 받는 행동. 처음 다섯은 목록(spendBatchActions)을 보내지 않는 이전 펑션도 받는다.
        internal readonly HashSet<string> Batched = new() { "buy_exchange", "buy_daily", "stamina_refill", "entry_reserve", AttendanceClaim };
        // 확정된 보상 수령. 수령은 취소되지 않으므로 세션 동안 늘기만 한다. 확정 전에 떠난 조회 응답이 늦게 와도 받은 보상이 다시 열리지 않는다.
        internal readonly HashSet<(string Operation, string Key)> Claimed = new();
        internal double NextFlush;
        internal UniTaskCompletionSource<string> Flush;

        internal Session(string owner, int generation)
        {
            Owner = owner;
            Generation = generation;
            Journal = Load(owner);
            NextFlush = Time.realtimeSinceStartupAsDouble + FlushSeconds;
        }
    }

    private Session Current
    {
        get
        {
            if (!EconomyGateway.Enabled || !Backend.IsLogin) return null;
            string owner = Backend.UserInDate;
            int generation = _balances.SessionGeneration;
            if (_session == null || _session.Owner != owner || _session.Generation != generation)
                _session = new Session(owner, generation);
            return _session;
        }
    }

    internal void SetSupported(bool supported, bool attendance, JArray actions)
    {
        if (Current is not { } session) return;
        session.Supported |= supported;
        session.AttendanceSupported |= supported && attendance;
        if (actions != null) session.Batched.UnionWith(actions.Values<string>());
    }

    internal bool Enabled => Current is { } session && (session.Supported || HasWork(session)
        || !string.IsNullOrEmpty(session.Journal.KeptEntry) || !string.IsNullOrEmpty(session.Journal.Rejection));
    internal bool NeedsReload => !string.IsNullOrEmpty(Current?.Journal.Rejection);
    internal bool HasPending => Current is { } session && HasWork(session);
    internal bool HoldSnapshot => Current is { ProjectsInFlight: true } session && session.Journal.InFlight.Count != 0;
    private static bool HasWork(Session session) => session.Journal.InFlight.Count != 0 || session.Journal.Queued.Count != 0;

    internal void SuspendInFlightProjection()
    {
        if (Current is { } session) session.ProjectsInFlight = false;
    }

    internal IEnumerable<Item> Projected
    {
        get
        {
            var session = Current;
            if (session == null) yield break;
            if (session.ProjectsInFlight)
                foreach (var item in session.Journal.InFlight) yield return item;
            foreach (var item in session.Journal.Queued) yield return item;
        }
    }

    /// <summary>이미 받은 보상인지. 전송 결과를 아직 모르는 수령도 포함해, 잔액 투영이 멈춰도 누른 보상이 다시 열리지 않는다.</summary>
    internal bool HasClaim(string operation, string key) => Current is { } session && (session.Claimed.Contains((operation, key))
        || session.Journal.InFlight.Concat(session.Journal.Queued).Any(item => item.Operation == operation && item.RewardKey == key));

    /// <summary>서버 조회가 알려 준 확정 수령을 더한다.</summary>
    internal void AddClaimed(string operation, IEnumerable<string> keys)
    {
        if (Current is not { } session) return;
        foreach (string key in keys) session.Claimed.Add((operation, key));
    }

    private bool CanQueue(Session session) => session != null && session.Supported && _balances.HasEconomySnapshot
        && string.IsNullOrEmpty(session.Journal.Rejection)
        && (session.ProjectsInFlight || session.Journal.InFlight.Count == 0)
        && !EconomyGateway.HasLegacyWalletRequest(session.Owner);

    internal string Buy(int offerId, string quote, string day)
    {
        var session = Current;
        if (!CanQueue(session)) return "account_not_ready";
        var fields = quote?.Split(':');
        if (offerId <= 0 || fields == null || fields.Length != 7
            || !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out int price)
            || !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out int amount) || amount <= 0
            || !int.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out int limit))
            return "invalid_request";
        bool daily = !string.IsNullOrEmpty(day);
        if (daily && (!ServerClock.IsSynced || day != DailyShopManager.GetPeriodKey(ServerClock.UtcNow, weekly: false))) return "offer_changed";
        if (daily && _balances.EconomyShopCount(day, offerId) >= limit) return "purchase_limit";

        var data = _balances.Data;
        string cost = fields[2], reward = fields[4];
        if ((cost == "Diamond" && data.Diamond < price) || (cost == "Gold" && data.Gold < price)) return "insufficient_balance";
        int Delta(string currency) => (reward == currency ? amount : 0) - (cost == currency ? price : 0);
        var item = new Item
        {
            Operation = daily ? "buy_daily" : "buy_exchange", Id = NewId(), OfferId = offerId, Day = day, Quote = quote,
            Diamond = Delta("Diamond"), Gold = Delta("Gold"), Essence = Delta("Essence")
        };
        if ((long)data.Diamond + item.Diamond > int.MaxValue || (long)data.Gold + item.Gold > int.MaxValue
            || (long)_balances.DisplayedEssence + item.Essence > int.MaxValue)
            return "economy_limit";
        Enqueue(session, item);
        return "queued";
    }

    /// <summary>
    /// Shows the next attendance reward from the server table and queues the claim behind earlier spends.
    /// The server re-judges eligibility and amount.
    /// </summary>
    internal string ClaimAttendance(string day)
    {
        var session = Current;
        var rewards = _balances.ServerAttendanceRewards;
        if (!CanQueue(session) || !session.AttendanceSupported || rewards == null || string.IsNullOrEmpty(day)) return "account_not_ready";
        int number = _balances.ServerAttendanceClaims + 1 + Projected.Count(item => item.Operation == AttendanceClaim);
        var reward = rewards[(number - 1) % AttendanceConfig.CycleDays];
        var item = new Item { Operation = AttendanceClaim, Claim = number, Day = day,
            Id = EconomyGateway.ClaimRequestId(AttendanceClaim, number.ToString(CultureInfo.InvariantCulture)) };
        if (reward.Currency == MailRewardConfig.Currency.Gold) item.Gold = reward.Amount;
        else if (reward.Currency == MailRewardConfig.Currency.Diamond) item.Diamond = reward.Amount;
        else item.Stamina = reward.Amount;
        var data = _balances.Data;
        if ((long)data.Diamond + item.Diamond > int.MaxValue || (long)data.Gold + item.Gold > int.MaxValue
            || (long)data.Stamina + item.Stamina > int.MaxValue)
            return "economy_limit";
        Enqueue(session, item);
        return "queued";
    }

    /// <summary>보상을 바로 보여 주고 수령을 대기열에 넣는다. 자격과 금액은 서버가 자기 기록과 차트로 다시 판정한다.</summary>
    internal bool Claim(string operation, string key, int gold, int diamond, int stamina = 0)
    {
        var claim = Claims[operation]; // 표에 없는 행동은 저널에 넣기 전에 드러낸다.
        var session = Current;
        if (!CanQueue(session) || string.IsNullOrEmpty(key) || HasClaim(operation, key)) return false;
        var data = _balances.Data;
        if ((long)data.Diamond + diamond > int.MaxValue || (long)data.Gold + gold > int.MaxValue
            || (long)data.Stamina + stamina > int.MaxValue) return false;
        Enqueue(session, new Item
        {
            Operation = operation, Id = EconomyGateway.ClaimRequestId(operation, key), RewardKey = key,
            Gold = gold, Diamond = diamond, Stamina = stamina, StaminaAt = TrustedNow
        });
        if (claim.Soon) session.NextFlush = 0; // 재시도 대기(CanSend)는 그대로 지킨다.
        return true;
    }

    internal bool Refill(int cost, int amount)
    {
        var session = Current;
        if (!CanQueue(session) || cost < 0 || amount <= 0 || _balances.Data.Diamond < cost
            || (long)_balances.Data.Stamina + amount > int.MaxValue) return false;
        Enqueue(session, new Item
        {
            Operation = "stamina_refill", Id = NewId(), Cost = cost, Amount = amount,
            Diamond = -cost, Stamina = amount, StaminaAt = TrustedNow
        });
        return true;
    }

    /// <param name="mode">NORMAL/HARD. 서버가 예약에 남겨 모드별 전투 미션에 쓴다.</param>
    internal string ReserveEntry(int cost, string mode)
    {
        var session = Current;
        if (!CanQueue(session) || cost <= 0) return null;
        // 기한(발급 영업일 + 30일)이 하루 안으로 남은 예약은 정산을 기한 안에 보내지 못할 수 있어 버린다. 이미 차감한 스태미나는 돌려주지 않는다.
        if (!string.IsNullOrEmpty(session.Journal.KeptEntry) && !EconomyRequestId.IsFresh(session.Journal.KeptEntry, ServerClock.LastKnownUtcNow))
            ForgetEntry(session.Journal.KeptEntry);
        if (!string.IsNullOrEmpty(session.Journal.KeptEntry))
        {
            SetEntryMode(session.Journal.KeptEntry, mode);
            return session.Journal.KeptEntry;
        }
        string legacyRun = EconomyGateway.GetKeptEntry();
        if (legacyRun != null && !EconomyRequestId.IsFresh(legacyRun, ServerClock.LastKnownUtcNow))
        {
            EconomyGateway.ForgetEntry(legacyRun);
            legacyRun = null;
        }
        if (legacyRun == null && _balances.Data.Stamina < cost) return null;
        string runId = legacyRun ?? NewId();
        session.Journal.KeptEntry = runId;
        Enqueue(session, new Item
        {
            Operation = "entry_reserve", Id = runId, Cost = cost, Mode = mode, LegacyEntry = legacyRun != null,
            Stamina = legacyRun == null ? -cost : 0, StaminaAt = TrustedNow
        });
        if (legacyRun != null) EconomyGateway.ForgetEntry(legacyRun);
        return runId;
    }

    /// <summary>시작하지 못한 예약을 다른 모드로 다시 쓸 때. 이미 보낸 예약은 처음 모드로 남고 그 판은 모드별 미션에서만 빠진다.</summary>
    internal void SetEntryMode(string runId, string mode)
    {
        if (Current is not { } session) return;
        var entry = session.Journal.Queued.Find(item => item.Operation == "entry_reserve" && item.Id == runId);
        if (entry == null || entry.Mode == mode) return;
        entry.Mode = mode;
        Save(session);
    }

    internal void KeepEntry(string runId)
    {
        if (Current is not { } session || !string.IsNullOrEmpty(session.Journal.Rejection)) return;
        session.Journal.KeptEntry = runId;
        Save(session);
    }

    internal void ForgetEntry(string runId)
    {
        if (Current is not { } session || session.Journal.KeptEntry != runId) return;
        session.Journal.KeptEntry = "";
        Save(session);
        EconomyGateway.ForgetEntry(runId);
    }

    private void Enqueue(Session session, Item item)
    {
        if (!HasWork(session)) session.NextFlush = Time.realtimeSinceStartupAsDouble + FlushSeconds;
        session.Journal.Queued.Add(item);
        Save(session);
        _balances.RefreshUI(_balances.Data);
    }

    internal void Tick()
    {
        if (EconomyGateway.Retry.Halted || Current is not { } session || session.Flush != null
            || Time.realtimeSinceStartupAsDouble < session.NextFlush
            || !HasWork(session) && (!session.Supported || !EconomyGateway.HasLegacyWalletRequest(session.Owner))) return;
        FlushAsync().Forget();
    }

    internal UniTask RestoreAsync()
    {
        if (Current is not { } session || session.TriedRestore) return UniTask.CompletedTask;
        session.TriedRestore = true;
        return HasWork(session) ? FlushAsync().AsUniTask() : UniTask.CompletedTask;
    }

    internal UniTask<string> FlushAsync()
    {
        var session = Current;
        if (session == null || !_balances.IsReady) return UniTask.FromResult("account_not_ready");
        if (!string.IsNullOrEmpty(session.Journal.Rejection)) return UniTask.FromResult("rejected");
        if (EconomyGateway.Retry.Halted) return UniTask.FromResult("retry"); // BootScene에서 다시 받은 뒤 이어서 보낸다.
        if (session.Flush != null) return session.Flush.Task;
        if (!HasWork(session) && (!session.Supported || !EconomyGateway.HasLegacyWalletRequest(session.Owner)))
            return UniTask.FromResult("committed");
        var completion = session.Flush = new UniTaskCompletionSource<string>();
        FlushCoreAsync(session, completion).Forget();
        return completion.Task;
    }

    private async UniTaskVoid FlushCoreAsync(Session session, UniTaskCompletionSource<string> completion)
    {
        string outcome = "retry";
        string sendId = null; // 보냈지만 아직 결과를 모르는 요청
        try
        {
            while (ResearchUpgradeQueue.IsFlushing && Current == session) await UniTask.Yield();
            if (Current != session) return;
            if (session.Supported && EconomyGateway.HasLegacyWalletRequest(session.Owner))
            {
                if (!EconomyGateway.Retry.CanSend(LegacyWallet, Time.realtimeSinceStartupAsDouble)) return;
                sendId = LegacyWallet;
                if (!await EconomyGateway.FlushLegacyWalletAsync(_balances)) return;
                EconomyGateway.Retry.Resolved(sendId);
                sendId = null;
            }
            var journal = session.Journal;
            while (Current == session)
            {
                if (journal.InFlight.Count == 0)
                {
                    if (journal.Queued.Count == 0) { outcome = "committed"; return; }
                    int count = SpendSendPlan.Take(journal.Queued.ConvertAll(item => item.Operation), session.Batched, MaxItems);
                    journal.InFlight = journal.Queued.GetRange(0, count);
                    journal.Queued.RemoveRange(0, count);
                    session.ProjectsInFlight = true;
                    Save(session);
                }
                string batch = "spend:" + journal.InFlight[0].Id;
                if (!EconomyGateway.Retry.CanSend(batch, Time.realtimeSinceStartupAsDouble)) return;
                sendId = batch;
                bool alone = journal.InFlight.Count == 1 && !session.Batched.Contains(journal.InFlight[0].Operation);
                var request = EconomyGateway.Request(alone ? journal.InFlight[0].Operation : "spend_batch");
                if (alone)
                    foreach (var field in journal.InFlight[0].Request().Properties().Where(field => field.Name != "operation"))
                        request.Add(field.Name, ((JValue)field.Value).Value);
                else request.Add("items", new JArray(journal.InFlight.Select(item => item.Request())).ToString(Formatting.None));
                var response = await DiamondPurchaseService.InvokeServerAsync(request);
                if (Current != session) return;
                string status = (string)response?["status"];
                var snapshot = response?["snapshot"] as JObject;
                if (status == "committed")
                {
                    if (!_balances.ApplyEconomySnapshot(session.Generation, snapshot, fromSpendBatch: true)) return;
                    MarkClaimed(session, journal.InFlight.Count);
                    journal.InFlight.Clear();
                }
                // An explicit refusal never commits on retry: drop the queue and reload.
                else if (SpendSendPlan.RefusedAt(status, (int?)response?["index"], journal.InFlight.Count) is int index)
                {
                    foreach (var entry in journal.InFlight.Skip(index).Concat(journal.Queued).Where(item => item.Operation == "entry_reserve"))
                    {
                        if (journal.KeptEntry == entry.Id) journal.KeptEntry = "";
                        EconomyGateway.ForgetEntry(entry.Id);
                        // An already-started scene transition still needs its in-memory run ID until GameManager consumes it.
                    }
                    MarkClaimed(session, index); // 거절된 항목 앞은 이미 확정됐다.
                    journal.Rejection = (string)response["reason"] ?? status;
                    journal.InFlight.Clear();
                    journal.Queued.Clear();
                    if (snapshot != null) _balances.ApplyEconomySnapshot(session.Generation, snapshot, fromSpendBatch: true);
                    if (journal.Rejection == "offer_changed") Table.Shop.Catalog.Invalidate();
                    // 차트에서 빠진 보상이 재로드 뒤 다시 열리지 않게 새 차트를 받는다.
                    if (journal.Rejection is "reward_not_found" or "mission_not_found") GGD.BackendCharts.BackendChartReader.RequestRefresh();
                    outcome = "rejected";
                }
                else return;
                EconomyGateway.Retry.Resolved(sendId);
                sendId = null;
                Save(session);
                _balances.PublishSpendSnapshot();
                if (outcome == "rejected") return;
            }
        }
        catch (Exception error) { Debug.LogWarning("[SpendQueue] " + error.GetType().Name); }
        finally
        {
            if (sendId != null && Current == session) EconomyGateway.Retry.Failed(sendId, Time.realtimeSinceStartupAsDouble, FlushSeconds);
            session.NextFlush = Time.realtimeSinceStartupAsDouble + FlushSeconds;
            session.Flush = null;
            completion.TrySetResult(outcome);
        }
    }

    // 스냅샷에는 수령 목록이 없으므로, 투영을 지우기 전에 확정된 보상 키를 남긴다.
    private static void MarkClaimed(Session session, int count)
    {
        foreach (var item in session.Journal.InFlight.Take(count))
            if (Claims.ContainsKey(item.Operation)) session.Claimed.Add((item.Operation, item.RewardKey));
    }

    internal void CompleteReload(string owner)
    {
        if (Current is not { } session || session.Owner != owner) return;
        session.Journal.Rejection = "";
        Save(session);
    }

    private static string NewId() => EconomyRequestId.New(ServerClock.LastKnownUtcNow);
    private static long TrustedNow => ServerClock.IsSynced ? ServerClock.UtcNowSeconds : 0;
    private static string Key(string owner) =>
        "GGD.Economy.Spend." + GGD.BackendCharts.ChartEnvironment.Prefix + DiamondPurchaseService.AccountHash(owner);

    private static Journal Load(string owner)
    {
        string json = SignedPrefs.GetString(Key(owner));
        if (string.IsNullOrEmpty(json)) return new Journal();
        try
        {
            var journal = JsonUtility.FromJson<Journal>(json);
            return journal?.InFlight != null && journal.Queued != null ? journal : new Journal();
        }
        catch (ArgumentException) { return new Journal(); }
    }

    private static void Save(Session session)
    {
        var journal = session.Journal;
        string key = Key(session.Owner);
        if (!HasWork(session) && string.IsNullOrEmpty(journal.KeptEntry) && string.IsNullOrEmpty(journal.Rejection))
            SignedPrefs.DeleteKey(key);
        else SignedPrefs.SetString(key, JsonUtility.ToJson(journal));
        PlayerPrefs.Save();
    }
}
