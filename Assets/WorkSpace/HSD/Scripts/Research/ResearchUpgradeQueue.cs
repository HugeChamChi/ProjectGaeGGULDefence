using System;
using System.Collections.Generic;
using System.Linq;
using BackEnd;
using Cysharp.Threading.Tasks;
using GaeGGUL.IAP;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>
/// 서버 경제 모드의 강화 대기열(연구·캐릭터). 누른 강화는 화면에 바로 반영하고, 몇 초 단위로 묶어 upgrade_batch로 확정한다.
/// 서버가 거절하면 대기열을 버리고 서버 값으로 되돌린다. 응답이 없으면 한 번만 다시 보낸다(EconomyRetryGate). 일반 빌드는 이 클래스를 쓰지 않는다.
/// </summary>
internal static class ResearchUpgradeQueue
{
    /// <summary>표시용: 서버 값 + 확정 대기 단계, 대기 중인 통화별 비용.</summary>
    internal sealed class Projection
    {
        internal UpgradeProgressData Research;
        internal Dictionary<string, int> CharacterLevels;
        internal int Gold, Diamond, Essence;
    }

    [Serializable]
    private sealed class State
    {
        public string BatchId = "";
        public List<UpgradeStep> InFlight = new();
        public List<UpgradeStep> Queued = new();
    }

    private const double QuietSeconds = 2, MaxWaitSeconds = 10, RetrySeconds = 15;
    private const int MaxSteps = 200; // 서버 ResearchUpgrade.MaxSteps와 같다.
    private static readonly HashSet<string> Final = new(StringComparer.Ordinal)
    {
        "upgrade_rejected", "insufficient_balance", "operation_conflict", "upgrade_limit", "upgrade_state_invalid",
        "invalid_request", "economy_limit", "character_not_owned", "character_state_invalid",
        // Waiting does not fix these: the server will not take the queued steps, so show the server state again.
        "client_update_required", "live_disabled", "account_not_allowed", "not_configured"
    };
    private static bool _flushing;
    internal static bool IsFlushing => _flushing;
    private static int _schedule;
    private static double _firstQueuedAt = -1;
    /// <summary>economy_snapshot의 upgradeBatchCharacters. 이전 펑션이면 캐릭터 강화는 단건 character_upgrade로 보낸다.</summary>
    internal static bool CharactersSupported { get; set; }

    internal static UpgradeStep Up(string tree, string node, int cost, int level) =>
        new() { Op = "up", Tree = tree, Node = node, Cost = cost, Level = level };

    internal static UpgradeStep Reset(string tree, string node, IEnumerable<string> removed) =>
        new() { Op = "reset", Tree = tree, Node = node, Removed = removed.ToList() };

    internal static UpgradeStep CharacterLevel(string character, int level, string currency, int cost) =>
        new() { Op = "character", Character = character, Level = level, Currency = currency, Cost = cost };

    internal static void Enqueue(PlayerDataController balances, UpgradeStep step)
    {
        string owner = Backend.UserInDate;
        var state = Load(owner);
        state.Queued.Add(step);
        Save(owner, state);
        Schedule(balances);
    }

    /// <summary>서버 연구·캐릭터 레벨 위에 아직 확정되지 않은 단계를 덧씌운 표시용 진행과 대기 중인 비용.</summary>
    internal static Projection Display(JObject server, Dictionary<string, int> serverCharacters, string confirmedBatch)
    {
        var state = Backend.IsLogin ? Load(Backend.UserInDate) : new State();
        var built = UpgradeProjection.Build(server, serverCharacters, confirmedBatch, state.BatchId, state.InFlight, state.Queued);
        var result = new Projection
        {
            CharacterLevels = built.CharacterLevels, Gold = built.Gold, Diamond = built.Diamond, Essence = built.Essence,
            Research = new UpgradeProgressData { AccountSnapshotMigrated = true }
        };
        foreach (var pair in built.Trees) result.Research.Trees.Add(ResearchSaveData.Capture(pair.Key, pair.Value));
        return result;
    }

    /// <summary>서버 확정을 기다리는 강화가 기기에 남아 있는지.</summary>
    internal static bool HasPending
    {
        get
        {
            if (!Backend.IsLogin) return false;
            var state = Load(Backend.UserInDate);
            return state.InFlight.Count != 0 || state.Queued.Count != 0;
        }
    }

    /// <summary>대기 중인 강화를 모두 보낸다. 확정되면 "committed", 서버 거절이면 그 사유, 통신 문제면 "retry"류를 돌려준다.</summary>
    internal static async UniTask<string> FlushAsync(PlayerDataController balances)
    {
        if (!EconomyGateway.Enabled || !Backend.IsLogin || !balances.HasEconomySnapshot) return "account_not_ready";
        if (EconomyGateway.Retry.Halted) return "retry"; // BootScene에서 다시 받은 뒤 이어서 보낸다.
        // 소비 거절 후 재로드 전에는 보내지 않는다. 재로드가 대기열을 다시 깨우지 않으므로 여기서 다시 예약한다(서버 호출 없음).
        if (balances.Spend.NeedsReload) { RetryLater(balances); return "retry"; }
        if (balances.Spend.HasPending) { RetryLater(balances); return "retry"; }
        if (_flushing) return "busy";
        _flushing = true;
        _firstQueuedAt = -1;
        string owner = Backend.UserInDate;
        int generation = balances.SessionGeneration;
        string sendId = null; // 보냈지만 아직 결과를 모르는 묶음
        try
        {
            while (true)
            {
                var state = Load(owner);
                if (state.InFlight.Count == 0)
                {
                    if (state.Queued.Count == 0) return "committed";
                    // 앞 묶음을 보내는 사이 쌓인 소비(상점 지급·출석 등)가 먼저 확정돼야 서버 잔액이 화면 잔액과 같다.
                    if (balances.Spend.HasPending) { RetryLater(balances); return "retry"; }
                    state.InFlight = state.Queued.Take(MaxSteps).ToList();
                    state.Queued = state.Queued.Skip(state.InFlight.Count).ToList();
                    state.BatchId = Guid.NewGuid().ToString("N");
                    Save(owner, state);
                }
                string batch = "upgrade:" + state.BatchId;
                if (EconomyGateway.Retry.Wait(batch, Time.realtimeSinceStartupAsDouble) is not { } wait) return "retry";
                if (wait > 0) { FlushAfterAsync(balances, ++_schedule, wait).Forget(); return "retry"; }
                sendId = batch;
                var request = EconomyGateway.Request("upgrade_batch");
                request.Add("batchId", state.BatchId);
                request.Add("steps", new JArray(state.InFlight.Select(s => s.Op == "character"
                    ? new JObject { ["op"] = s.Op, ["character"] = s.Character, ["level"] = s.Level }
                    : new JObject { ["op"] = s.Op, ["tree"] = s.Tree, ["node"] = s.Node })).ToString(Newtonsoft.Json.Formatting.None));
                var response = await DiamondPurchaseService.InvokeServerAsync(request);
                if (!balances.OwnsSession(generation) || owner != Backend.UserInDate) return "retry";
                string status = (string)response?["status"] ?? "retry";
                state = Load(owner);
                if (status == "committed")
                {
                    // Keep the batch until its snapshot is shown; a later replay of the same ID returns it again.
                    if (!balances.ApplyEconomySnapshot(generation, response["snapshot"] as JObject)) return "retry";
                    EconomyGateway.Retry.Resolved(sendId);
                    sendId = null;
                    state.InFlight.Clear();
                    state.BatchId = "";
                    Save(owner, state);
                    balances.RefreshUI(balances.Data);
                    continue;
                }
                if (Final.Contains(status))
                {
                    // Later steps were built on the rejected ones, so the whole queue goes back to the server state.
                    EconomyGateway.Retry.Resolved(sendId);
                    sendId = null;
                    Save(owner, new State());
                    balances.RefreshUI(balances.Data); // Revert at once so taps in the meantime use the server levels.
                    Debug.LogWarning("[Research] 서버가 강화를 거절해 서버 값으로 되돌립니다: " + status);
                    await EconomyGateway.RefreshAttendanceAsync(balances);
                    if (balances.OwnsSession(generation)) balances.RefreshUI(balances.Data);
                    return status;
                }
                return status;
            }
        }
        catch (Exception error)
        {
            Debug.LogWarning("[Research] " + error.GetType().Name);
            return "retry";
        }
        finally
        {
            _flushing = false;
            if (sendId != null && balances.OwnsSession(generation))
            {
                EconomyGateway.Retry.Failed(sendId, Time.realtimeSinceStartupAsDouble, RetrySeconds);
                RetryLater(balances);
            }
        }
    }

    private static void Schedule(PlayerDataController balances)
    {
        double now = Time.realtimeSinceStartupAsDouble;
        if (_firstQueuedAt < 0) _firstQueuedAt = now;
        double wait = Math.Min(QuietSeconds, Math.Max(0, _firstQueuedAt + MaxWaitSeconds - now));
        FlushAfterAsync(balances, ++_schedule, wait).Forget();
    }

    private static void RetryLater(PlayerDataController balances) => FlushAfterAsync(balances, ++_schedule, RetrySeconds).Forget();

    private static async UniTaskVoid FlushAfterAsync(PlayerDataController balances, int schedule, double seconds)
    {
        if (await UniTask.Delay(TimeSpan.FromSeconds(seconds), DelayType.Realtime, PlayerLoopTiming.Update,
            Application.exitCancellationToken).SuppressCancellationThrow() || schedule != _schedule) return;
        if (await FlushAsync(balances) == "busy") Schedule(balances);
    }

    private static string Key(string owner) => "GGD.Economy.Research." + DiamondPurchaseService.AccountHash(owner);

    private static State Load(string owner)
    {
        string json = SignedPrefs.GetString(Key(owner));
        if (string.IsNullOrEmpty(json)) return new State();
        try
        {
            var state = JsonUtility.FromJson<State>(json);
            return state?.InFlight != null && state.Queued != null ? state : new State();
        }
        catch (ArgumentException) { return new State(); }
    }

    private static void Save(string owner, State state)
    {
        string key = Key(owner);
        if (state.InFlight.Count == 0 && state.Queued.Count == 0) SignedPrefs.DeleteKey(key);
        else SignedPrefs.SetString(key, JsonUtility.ToJson(state));
        PlayerPrefs.Save();
    }
}
