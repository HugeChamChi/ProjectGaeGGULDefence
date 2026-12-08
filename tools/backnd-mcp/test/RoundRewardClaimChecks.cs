using System;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

// round_reward_claim / round_reward_status: 서버 NORMAL 최고 기록(battle_settle) 기준 수령, 보상 키당 한 번.
internal static class RoundRewardClaimChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "round-account";
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var outgame = new JArray(
            Row("Stamina.StageEntryCost", "5"), Row("Stamina.DefaultMax", "30"), Row("Stamina.RecoveryIntervalSeconds", "300"),
            Row("Battle.GoldPerBoss", "0"), Row("Battle.EssencePerBoss", "0"),
            Row("Account.RequiredExperience", "100|0"), Row("Account.WinBossExperience", "100"), Row("Account.LoseBossExperience", "100"));
        var rewards = new JArray(Reward("r10", 10, "Gold", 500), Reward("r20", 20, "Diamond", 30));
        JArray Charts(string name) => name.EndsWith("OutgameBalance") ? outgame : name.EndsWith("ResearchBalance") ? new JArray()
            : name == "DEV_RoundRewards" ? rewards : null;
        var runtime = new JObject
        {
            ["battleMaxBossProgress"] = new JObject { ["NORMAL"] = 10, ["HARD"] = 10 },
            ["battleMaxRound"] = new JObject { ["NORMAL"] = 100, ["HARD"] = 100 }
        };

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        await service.CommitAsync(owner, EconomyAccountOpening.MakeDevOpenPlan(owner), allowNewAccount: true);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        async Task<JObject> Battle(string mode, int round, string who = owner)
        {
            (await store.ReadState(who)).Stamina = 30;
            string run = Guid.NewGuid().ToString("N");
            await BattleRun.ReserveAsync(service, who, new JObject { ["runId"] = run }, "DEV", now, Charts);
            return await BattleRun.SettleAsync(service, who,
                new JObject { ["runId"] = run, ["mode"] = mode, ["progress"] = "0", ["round"] = round }, "DEV", runtime, Charts);
        }
        Task<JObject> Claim(string key, string requestId = null, string who = owner, JObject config = null, Func<string, JArray> charts = null) =>
            RoundReward.ClaimAsync(service, who, new JObject { ["rewardKey"] = key, ["requestId"] = requestId ?? Guid.NewGuid().ToString("N") },
                "DEV", config ?? runtime, charts ?? Charts);
        Task<JObject> Status(string who = owner, JObject config = null) => RoundReward.StatusAsync(service, who, "DEV", config ?? runtime, Charts);
        string ClaimKey(string key, string who = owner) => EconomyService.HashParts(RoundReward.Claim, who, key);
        async Task<int> Gold(string who = owner) => (await store.ReadState(who)).Gold;

        // No server record yet: refused without consuming the natural key.
        int gold = await Gold();
        Check((string)(await Claim("r10"))["status"] == "round_not_reached" && !store.Operations.ContainsKey(ClaimKey("r10"))
            && await Gold() == gold, "Below the required round: refused, key not consumed");
        var empty = await Status();
        Check((string)empty["status"] == "ready" && (int)empty["bestRound"] == 0 && ((JArray)empty["claimed"]).Count == 0,
            "Status before any record");

        // HARD records are separate from NORMAL.
        await Battle("HARD", 30);
        Check((string)(await Claim("r10"))["status"] == "round_not_reached", "A HARD record does not unlock NORMAL rewards");

        // Reaching the round unlocks the reward exactly once.
        await Battle("NORMAL", 10);
        string request = Guid.NewGuid().ToString("N");
        var claimed = await Claim("r10", request);
        Check((string)claimed["status"] == "committed" && await Gold() == gold + 500 && (string)claimed["result"]["rewardKey"] == "r10"
            && (int)claimed["snapshot"]["accountProgress"]["bestRoundNormal"] == 10, "Claim at the required round grants the chart reward");
        Check((string)(await Claim("r10", request))["status"] == "committed" && await Gold() == gold + 500, "Same request replays without a grant");
        Check((string)(await Claim("r10"))["status"] == "committed" && await Gold() == gold + 500,
            "Another request ID (re-login, another device) replays the committed claim");
        Check((string)(await Claim("r20"))["status"] == "round_not_reached", "Higher reward stays locked");
        var status = await Status();
        Check((int)status["bestRound"] == 10 && status["claimed"].Select(t => (string)t).SequenceEqual(new[] { "r10" }), "Status lists claimed keys");

        // A lost commit response is recovered from the ledger once.
        await Battle("NORMAL", 25);
        int diamond = (await store.ReadState(owner)).Diamond;
        store.DropNextResponse = true;
        var lost = await Claim("r20");
        Check((string)lost["status"] == "committed" && (await store.ReadState(owner)).Diamond == diamond + 30, "Lost response is replayed once");
        Check((string)(await Claim("r20"))["status"] == "committed" && (await store.ReadState(owner)).Diamond == diamond + 30, "Retry grants nothing more");

        // Concurrent claims of the same key from two devices grant once.
        const string other = "round-race";
        await service.CommitAsync(other, EconomyAccountOpening.MakeDevOpenPlan(other), allowNewAccount: true);
        await Battle("NORMAL", 15, other);
        int otherGold = await Gold(other);
        var race = await Task.WhenAll(Claim("r10", who: other), Claim("r10", who: other));
        Check(race.All(r => (string)r["status"] == "committed") && await Gold(other) == otherGold + 500, "Concurrent claims grant once");

        // A changed chart keeps the claimed key closed; a new key is a new reward.
        rewards = new JArray(Reward("r10", 5, "Gold", 9999), Reward("r10b", 6, "Gold", 7));
        int before = await Gold();
        Check((string)(await Claim("r10"))["status"] == "committed" && await Gold() == before, "Chart change cannot re-grant a claimed key");
        Check((string)(await Claim("r10b"))["status"] == "committed" && await Gold() == before + 7, "A new key is a separate reward");

        // Configuration and input checks.
        Check((string)(await Claim("missing"))["status"] == "reward_not_found", "Unknown key is refused");
        Check((string)(await Claim("r10", "bad"))["status"] == "invalid_request"
            && (string)(await RoundReward.ClaimAsync(service, owner, new JObject { ["requestId"] = Guid.NewGuid().ToString("N") }, "DEV", runtime, Charts))["status"]
            == "invalid_request", "Request needs a reward key and a request ID");
        var noRound = new JObject { ["battleMaxBossProgress"] = runtime["battleMaxBossProgress"] };
        Check((string)(await Claim("new-key", config: noRound))["status"] == "round_reward_not_configured"
            && (string)(await Status(config: noRound))["status"] == "round_reward_not_configured", "Without battleMaxRound the path is closed");
        Check((string)(await Claim("r10", config: noRound))["status"] == "committed", "A committed claim still replays after closing");
        Check((string)(await Claim("zzz", charts: _ => null))["status"] == "catalog_unavailable", "No chart, no claim");

        Check(RoundReward.Parse(new JArray(Reward("a", 1, "Gold", 1), Reward("a", 2, "Gold", 1))) == null
            && RoundReward.Parse(new JArray(Reward("a", 1, "Gold", 1), Reward("b", 1, "Gold", 1))) == null
            && RoundReward.Parse(new JArray(Reward("a", 1, "Stamina", 1))) == null
            && RoundReward.Parse(new JArray(Reward("a", 0, "Gold", 1))) == null, "Chart validation matches the client");

        Console.WriteLine($"PASS {passed} round reward claim checks");
    }

    private static JObject Row(string key, string value) => new() { ["Key"] = key, ["Value"] = value };

    private static JObject Reward(string key, int round, string currency, int amount) =>
        new() { ["RewardKey"] = key, ["Round"] = round.ToString(), ["Currency"] = currency, ["Amount"] = amount.ToString() };
}
