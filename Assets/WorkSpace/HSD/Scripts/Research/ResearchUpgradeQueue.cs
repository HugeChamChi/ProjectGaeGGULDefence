using System;
using System.Collections.Generic;
using System.Linq;
using BackEnd;
using Cysharp.Threading.Tasks;
using GaeGGUL.IAP;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>
/// 서버 경제 모드의 영구 강화 대기열. 누른 강화는 화면에 바로 반영하고, 몇 초 단위로 묶어 upgrade_batch로 확정한다.
/// 서버가 거절하면 대기열을 버리고 서버 값으로 되돌린다. 일반 빌드는 이 클래스를 쓰지 않는다.
/// </summary>
internal static class ResearchUpgradeQueue
{
    [Serializable]
    internal sealed class Step
    {
        public string Op;
        public string Tree;
        public string Node;
        public int Cost;
        public int Level;
        public List<string> Removed = new();
    }

    [Serializable]
    private sealed class State
    {
        public string BatchId = "";
        public List<Step> InFlight = new();
        public List<Step> Queued = new();
    }

    private const double QuietSeconds = 2, MaxWaitSeconds = 10, RetrySeconds = 15;
    private const int MaxSteps = 200; // 서버 ResearchUpgrade.MaxSteps와 같다.
    private static readonly HashSet<string> Final = new(StringComparer.Ordinal)
    {
        "upgrade_rejected", "insufficient_balance", "operation_conflict", "upgrade_limit", "upgrade_state_invalid",
        "invalid_request", "economy_limit",
        // Waiting does not fix these: the server will not take the queued steps, so show the server state again.
        "client_update_required", "live_disabled", "account_not_allowed", "not_configured"
    };
    private static bool _flushing;
    internal static bool IsFlushing => _flushing;
    private static int _schedule;
    private static double _firstQueuedAt = -1;

    internal static Step Up(string tree, string node, int cost, int level) =>
        new() { Op = "up", Tree = tree, Node = node, Cost = cost, Level = level };

    internal static Step Reset(string tree, string node, IEnumerable<string> removed) =>
        new() { Op = "reset", Tree = tree, Node = node, Removed = removed.ToList() };

    internal static void Enqueue(PlayerDataController balances, Step step)
    {
        string owner = Backend.UserInDate;
        var state = Load(owner);
        state.Queued.Add(step);
        Save(owner, state);
        Schedule(balances);
    }

    /// <summary>서버 레벨 위에 아직 확정되지 않은 단계를 덧씌운 표시용 진행과 대기 중인 비용.</summary>
    internal static UpgradeProgressData Display(JObject server, out int pendingCost)
    {
        var trees = new SortedDictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        if (server != null)
            foreach (var tree in server.Properties())
            {
                if (tree.Value is not JObject levels) continue;
                var values = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var node in levels.Properties())
                    if (node.Value.Type == JTokenType.Integer && (long)node.Value is > 0 and <= int.MaxValue) values[node.Name] = (int)node.Value;
                trees[tree.Name] = values;
            }
        pendingCost = 0;
        if (Backend.IsLogin)
        {
            var state = Load(Backend.UserInDate);
            foreach (var step in state.InFlight.Concat(state.Queued))
            {
                if (!trees.TryGetValue(step.Tree, out var levels)) trees[step.Tree] = levels = new Dictionary<string, int>(StringComparer.Ordinal);
                if (step.Op == "up") { levels[step.Node] = step.Level; pendingCost += step.Cost; }
                else foreach (string id in step.Removed) levels.Remove(id);
            }
        }
        var result = new UpgradeProgressData { AccountSnapshotMigrated = true };
        foreach (var pair in trees) result.Trees.Add(ResearchSaveData.Capture(pair.Key, pair.Value));
        return result;
    }

    /// <summary>대기 중인 강화를 모두 보낸다. 확정되면 "committed", 서버 거절이면 그 사유, 통신 문제면 "retry"류를 돌려준다.</summary>
    internal static async UniTask<string> FlushAsync(PlayerDataController balances)
    {
        if (!EconomyGateway.Enabled || !Backend.IsLogin || !balances.HasEconomySnapshot) return "account_not_ready";
        if (balances.Spend.NeedsReload) return "retry";
        if (balances.Spend.HasPending) { RetryLater(balances); return "retry"; }
        if (_flushing) return "busy";
        _flushing = true;
        _firstQueuedAt = -1;
        string owner = Backend.UserInDate;
        int generation = balances.SessionGeneration;
        try
        {
            while (true)
            {
                var state = Load(owner);
                if (state.InFlight.Count == 0)
                {
                    if (state.Queued.Count == 0) return "committed";
                    state.InFlight = state.Queued.Take(MaxSteps).ToList();
                    state.Queued = state.Queued.Skip(state.InFlight.Count).ToList();
                    state.BatchId = Guid.NewGuid().ToString("N");
                    Save(owner, state);
                }
                var request = EconomyGateway.Request("upgrade_batch");
                request.Add("batchId", state.BatchId);
                request.Add("steps", new JArray(state.InFlight.Select(s => new JObject
                    { ["op"] = s.Op, ["tree"] = s.Tree, ["node"] = s.Node })).ToString(Newtonsoft.Json.Formatting.None));
                var response = await DiamondPurchaseService.InvokeServerAsync(request);
                if (!balances.OwnsSession(generation) || owner != Backend.UserInDate) return "retry";
                string status = (string)response?["status"] ?? "retry";
                state = Load(owner);
                if (status == "committed")
                {
                    // Keep the batch until its snapshot is shown; a later replay of the same ID returns it again.
                    if (!balances.ApplyEconomySnapshot(generation, response["snapshot"] as JObject))
                    {
                        RetryLater(balances);
                        return "retry";
                    }
                    state.InFlight.Clear();
                    state.BatchId = "";
                    Save(owner, state);
                    balances.RefreshUI(balances.Data);
                    continue;
                }
                if (Final.Contains(status))
                {
                    // Later steps were built on the rejected ones, so the whole queue goes back to the server state.
                    Save(owner, new State());
                    balances.RefreshUI(balances.Data); // Revert at once so taps in the meantime use the server levels.
                    Debug.LogWarning("[Research] 서버가 강화를 거절해 서버 값으로 되돌립니다: " + status);
                    await EconomyGateway.RefreshAttendanceAsync(balances);
                    if (balances.OwnsSession(generation)) balances.RefreshUI(balances.Data);
                    return status;
                }
                RetryLater(balances);
                return status;
            }
        }
        finally { _flushing = false; }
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
