using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

// 확정된 지급·차감을 남기는 EconomyLog와 EconomyService의 기록 시점.
internal static class EconomyLogChecks
{
    internal static async Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        var store = new EconomyChecks.Store();
        var logs = new List<JObject>();
        var service = new EconomyService(store, logs.Add);
        JObject Changes() => (JObject)logs[^1]["changes"];
        async Task<string> Commit(EconomyPlan plan, EconomyService target = null) =>
            (string)(await (target ?? service).CommitAsync("log", plan, allowNewAccount: true))["status"];

        Check(await Commit(new EconomyPlan("open", "open_account_dev", "open", Diamond: 500, Gold: 700)) == "committed" && logs.Count == 1
            && (int)Changes()["diamond"] == 500 && (int)Changes()["gold"] == 700, "The first wallet is logged as gained amounts");

        Check(await Commit(new EconomyPlan("buy", "shop_exchange", "buy", Diamond: -50,
            Items: new Dictionary<string, int> { ["unit:1000"] = 2 })) == "committed", "Purchase commits");
        var log = logs[^1];
        Check(logs.Count == 2 && (string)log["action"] == "shop_exchange" && (string)log["operationId"] == "buy" && (long)log["revision"] == 2,
            "A transaction names its action and ledger row");
        Check((int)Changes()["diamond"] == -50 && (int)Changes()["unit:1000"] == 2 && Changes().Count == 2, "Only changed values are listed");
        Check((int)log["balance"]["diamond"] == 450, "The balance after the change is included");
        var (actions, count, transactions) = EconomyLog.Combine(new[] { logs[0], logs[1], logs[1] });
        Check(actions == "open_account_dev,shop_exchange" && count == 3 && JArray.Parse(transactions).Count == 3
            && (int)JArray.Parse(transactions)[1]["changes"]["diamond"] == -50, "One request is written as one log line");

        Check(await Commit(new EconomyPlan("buy", "shop_exchange", "buy", Diamond: -50,
            Items: new Dictionary<string, int> { ["unit:1000"] = 2 })) == "committed" && logs.Count == 2, "A replay is not logged again");
        Check(await Commit(new EconomyPlan("poor", "shop_exchange", "poor", Diamond: -9999)) == "insufficient_balance" && logs.Count == 2,
            "A rejection is not logged");

        store.DropNextResponse = true;
        Check(await Commit(new EconomyPlan("lost", "mission_claim", "lost", Gold: 30)) == "committed" && logs.Count == 3
            && (int)Changes()["gold"] == 30 && (string)logs[^1]["operationId"] == "lost", "A commit whose response was lost is logged once");
        Check(await Commit(new EconomyPlan("lost", "mission_claim", "lost", Gold: 30)) == "committed" && logs.Count == 3, "Its later replay is not logged");

        long now = 1_765_800_000;
        Check(await Commit(new EconomyPlan("fill", "stamina_refill", "fill", Diamond: -10, Entry: new StaminaEntry(-20, 30, 300, now))) == "committed"
            && logs.Count == 4 && (int)Changes()["stamina"] == 20 && (int)Changes()["diamond"] == -10, "A refill logs the purchased stamina only");
        Check(await Commit(new EconomyPlan("enter", "battle_entry", "enter", Entry: new StaminaEntry(5, 30, 300, now))) == "committed" && logs.Count == 4,
            "Battle entry stamina alone is not logged");
        Check(await Commit(new EconomyPlan("ads", "remove_ads_restore", "ads", UnlockRemoveAds: true)) == "committed" && logs.Count == 5
            && (int)Changes()["removeAds"] == 1, "Remove-ads is logged");
        var settleLog = EconomyLog.Describe(new EconomyState { Owner = "x", Revision = 1, Upgrades = "{}", Characters = "{}" },
            new EconomyState { Owner = "x", Revision = 2, Gold = 70, Upgrades = "{}", Characters = "{}" },
            new EconomyPlan("settle", BattleRun.Settle, "settle", Gold: 70),
            new EconomyOperation { Key = "settle", Action = BattleRun.Settle,
                Result = "{\"gold\":70,\"essence\":0,\"progress\":10,\"reported\":25.5,\"elapsedSeconds\":125}" });
        Check((decimal)settleLog["result"]["reported"] == 25.5m && (long)settleLog["result"]["elapsedSeconds"] == 125,
            "A battle settlement log carries its settled result so cheats can be reviewed");
        Check(logs[^1]["result"] == null, "Other actions do not copy their ledger result into the log");

        var before = new EconomyState { Owner = "x", Revision = 1, Gold = 100, Upgrades = "{\"tree\":{\"a\":1},\"$batch\":\"old\"}", Characters = "{}" };
        var after = new EconomyState { Owner = "x", Revision = 2, Gold = 40, Upgrades = "{\"tree\":{\"a\":3,\"b\":1},\"$batch\":\"new\"}", Characters = "{\"unit:1000\":{\"level\":2}}" };
        var upgraded = (JObject)EconomyLog.Describe(before, after, new EconomyPlan("u", "upgrade_batch", "u"),
            new EconomyOperation { Key = "u", Action = "upgrade_batch" })["changes"];
        Check((int)upgraded["research/tree.a"] == 2 && (int)upgraded["research/tree.b"] == 1 && (int)upgraded["upgrade/unit:1000.level"] == 2
            && (int)upgraded["gold"] == -60 && upgraded.Count == 4, "Upgrade levels are logged without the batch marker");

        var slow = new LateLedger(store);
        var late = new EconomyService(slow, logs.Add);
        int known = logs.Count;
        Check(await Commit(new EconomyPlan("late", "mission_claim", "late", Gold: 5), late) == "committed" && logs.Count == known + 1
            && (int)Changes()["gold"] == 5, "A commit the ledger shows only after the second attempt is still logged once");

        int spendable = (await service.ReadStateAsync("log")).Diamond;
        known = logs.Count;
        Check(await Commit(new EconomyPlan("once", "shop_exchange", "once", Diamond: -spendable), new EconomyService(new LateLedger(store), logs.Add)) == "committed"
            && logs.Count == known + 1 && (int)Changes()["diamond"] == -spendable, "A lost commit is logged even when the retry no longer has the balance");

        var broken = new EconomyService(store, _ => throw new InvalidOperationException("log down"));
        Check(await Commit(new EconomyPlan("down", "mission_claim", "down", Gold: 5), broken) == "committed"
            && (await service.ReadStateAsync("log")).Gold == 740, "A failed log does not change the payout");

        Console.WriteLine($"PASS {passed} economy log checks");
    }

    // 첫 커밋은 저장되지만 응답이 유실되고, 그다음 원장 조회도 아직 그 행을 못 본다.
    private sealed class LateLedger(EconomyChecks.Store store) : IEconomyStore
    {
        private int reads, commits;
        public Task<EconomyState> ReadState(string owner) => store.ReadState(owner);
        public Task<EconomyOperation> ReadOperation(string key) => ++reads == 2 ? Task.FromResult<EconomyOperation>(null) : store.ReadOperation(key);
        public Task<bool> TryInsertOperation(EconomyOperation operation) => store.TryInsertOperation(operation);
        public Task<int> DeleteExpiredOperations(string owner, long cutoffUnix) => store.DeleteExpiredOperations(owner, cutoffUnix);
        public async Task<bool> TryCommit(EconomyState current, EconomyState next, EconomyOperation operation, IapPurchase purchase, bool refund) =>
            await store.TryCommit(current, next, operation, purchase, refund) && ++commits > 1;
    }
}
