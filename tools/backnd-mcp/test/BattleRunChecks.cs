using System;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

internal static class BattleRunChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "battle-account";
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var outgame = new JArray(
            Row("Stamina.StageEntryCost", "5"), Row("Stamina.DefaultMax", "30"), Row("Stamina.RecoveryIntervalSeconds", "300"),
            Row("Stamina.RefillAmount", "30"), Row("Stamina.RefillDiamondCost", "50"), Row("Battle.GoldPerBoss", "158"), Row("Battle.EssencePerBoss", "15.1"));
        var research = new JArray(
            new JObject { ["TreeKey"] = "BASIC", ["NodeId"] = "g", ["Stat"] = "BattleGoldGain", ["ValuePerLevel"] = "0.1", ["MaxLevel"] = "2" },
            new JObject { ["TreeKey"] = "BASIC", ["NodeId"] = "a", ["Stat"] = "AttackPercent", ["ValuePerLevel"] = "0.5", ["MaxLevel"] = "5" });
        var runtime = new JObject { ["battleMaxBossProgress"] = new JObject { ["NORMAL"] = 10, ["HARD"] = 20 } };
        JArray Charts(string name) => name.EndsWith("OutgameBalance") ? outgame : name.EndsWith("ResearchBalance") ? research : null;

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        await service.CommitAsync(owner, EconomyAccountOpening.MakeDevOpenPlan(owner), allowNewAccount: true);
        var start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        Task<JObject> Reserve(string runId, DateTimeOffset now, string who = owner, Func<string, JArray> charts = null) =>
            BattleRun.ReserveAsync(service, who, new JObject { ["runId"] = runId }, "DEV", now, charts ?? Charts);
        Task<JObject> Settle(string runId, string mode, JToken progress, string who = owner, JObject config = null,
            Func<string, JArray> charts = null) =>
            BattleRun.SettleAsync(service, who, new JObject { ["runId"] = runId, ["mode"] = mode, ["progress"] = progress }, "DEV",
                config ?? runtime, charts ?? Charts);
        Task<JObject> Ad(string runId, string who = owner) => BattleRun.ClaimAdBonusAsync(service, who, new JObject { ["runId"] = runId });

        // First entry of a new account starts from full stamina on the server clock.
        string run1 = Guid.NewGuid().ToString("N");
        var reserved = await Reserve(run1, start);
        var state = await store.ReadState(owner);
        Check((string)reserved["status"] == "committed" && (string)reserved["runId"] == run1, "Entry is reserved with its run ID");
        Check(state.Stamina == 25 && state.StaminaAt == start.ToUnixTimeSeconds(), "First entry fills to max, then spends the cost");
        Check((int)reserved["snapshot"]["stamina"] == 25 && (long)reserved["snapshot"]["staminaAt"] == start.ToUnixTimeSeconds(),
            "Snapshot carries stamina and its recovery time");
        Check((string)(await Reserve(run1, start.AddHours(5)))["status"] == "committed" && (await store.ReadState(owner)).Stamina == 25,
            "Retried entry is charged once");
        Check((string)(await Reserve("not-a-guid", start))["status"] == "invalid_request", "Run ID must be a GUID");

        // Recovery uses whole intervals and keeps the partial interval.
        string run2 = Guid.NewGuid().ToString("N");
        await Reserve(run2, start.AddSeconds(1000));
        state = await store.ReadState(owner);
        Check(state.Stamina == 23 && state.StaminaAt == start.ToUnixTimeSeconds() + 900, "Three intervals recovered, remainder kept");
        string run3 = Guid.NewGuid().ToString("N");
        await Reserve(run3, start.AddDays(1));
        state = await store.ReadState(owner);
        Check(state.Stamina == 25 && state.StaminaAt == start.AddDays(1).ToUnixTimeSeconds(),
            "Recovery stops at max and leaving max restarts the interval");
        Check((string)(await Reserve(Guid.NewGuid().ToString("N"), start.AddDays(1), charts: _ => null))["status"] == "catalog_unavailable",
            "No chart, no entry");

        // Drain: 25 -> 0, then the next entry is refused without a charge.
        var at = start.AddDays(1);
        for (int i = 0; i < 5; i++) await Reserve(Guid.NewGuid().ToString("N"), at);
        Check((string)(await Reserve(Guid.NewGuid().ToString("N"), at))["status"] == "insufficient_stamina"
            && (await store.ReadState(owner)).Stamina == 0, "Entry without stamina is refused");

        // Settlement: server chart values, floor once.
        var settled = await Settle(run1, "NORMAL", "3.5");
        state = await store.ReadState(owner);
        Check((string)settled["status"] == "committed" && state.Gold == 553 && state.Essence == 52,
            "Settlement grants floor(158*3.5) gold and floor(15.1*3.5) essence");
        Check((int)settled["result"]["gold"] == 553 && (int)settled["result"]["essence"] == 52, "Settlement returns its amounts");
        var replay = await Settle(run1, "NORMAL", "3.5");
        Check((string)replay["status"] == "committed" && (int)replay["result"]["gold"] == 553 && (await store.ReadState(owner)).Gold == 553,
            "Retried settlement is granted once");
        Check((string)(await Settle(run1, "NORMAL", "9"))["status"] == "operation_conflict", "A run cannot be settled again with other progress");
        Check((string)(await Settle(Guid.NewGuid().ToString("N"), "NORMAL", "1"))["status"] == "run_not_found", "Unreserved run is refused");
        Check((string)(await Settle(run2, "NORMAL", "1", who: "other-account"))["status"] == "run_not_found",
            "Another account cannot settle this run");
        Check((string)(await Settle(run2, "EASY", "1"))["status"] == "invalid_request", "Unknown mode is refused");
        Check((string)(await Settle(run2, "NORMAL", "-1"))["status"] == "invalid_request", "Negative progress is refused");
        Check((string)(await Settle(run2, "NORMAL", 1.5))["status"] == "invalid_request", "Progress must be a decimal string");
        Check((string)(await Settle(run2, "NORMAL", "1", config: new JObject()))["status"] == "battle_not_configured",
            "No cap, no settlement");

        // Cap per mode: reported progress above the cap is paid at the cap.
        var capped = await Settle(run2, "NORMAL", "999");
        Check((string)capped["status"] == "committed" && (int)capped["result"]["gold"] == 1580 && (await store.ReadState(owner)).Gold == 553 + 1580,
            "Progress is capped by the runtime limit");

        // Research gold bonus from the chart and saved levels.
        state = await store.ReadState(owner);
        state.Upgrades = "{\"BASIC\":{\"g\":7,\"a\":5}}";
        int goldBefore = state.Gold;
        var boosted = await Settle(run3, "HARD", "1");
        Check((int)boosted["result"]["gold"] == 189 && (await store.ReadState(owner)).Gold == goldBefore + 189,
            "Battle gold gain applies before the final floor, saved level capped at MaxLevel (158 x 1.2)");
        Check((string)(await Reserve(run1, at))["status"] == "run_finished", "A settled run ID cannot be entered again");

        // Advertisement bonus: only after settlement, the same amounts, once.
        string run4 = Guid.NewGuid().ToString("N");
        var store4 = await store.ReadState(owner);
        store4.Stamina = 30;
        await Reserve(run4, at);
        Check((string)(await Ad(run4))["status"] == "run_not_settled", "Bonus needs a committed settlement");
        await Settle(run4, "NORMAL", "1");
        int gold = (await store.ReadState(owner)).Gold, essence = (await store.ReadState(owner)).Essence;
        var bonus = await Ad(run4);
        state = await store.ReadState(owner);
        Check((string)bonus["status"] == "committed" && state.Gold == gold + 189 && state.Essence == essence + 15,
            "Bonus repeats the settled amounts");
        Check((string)(await Ad(run4))["status"] == "committed" && (await store.ReadState(owner)).Gold == gold + 189, "Bonus is granted once");
        Check((string)(await Ad(run4, "other-account"))["status"] == "run_not_settled", "Another account cannot claim the bonus");

        // Diamond refill: chart price and amount, recovery first, may exceed max, charged once per request ID.
        Task<JObject> Refill(string id, DateTimeOffset now) =>
            BattleRun.RefillAsync(service, owner, new JObject { ["requestId"] = id }, "DEV", now, Charts);
        state = await store.ReadState(owner);
        state.Diamond = 120;
        state.Stamina = 25;
        int beforeStamina = state.Stamina;
        string refillId = Guid.NewGuid().ToString("N");
        var refilled = await Refill(refillId, at);
        state = await store.ReadState(owner);
        Check((string)refilled["status"] == "committed" && state.Diamond == 70 && state.Stamina == beforeStamina + 30,
            "Refill spends the chart price and adds the chart amount above max");
        Check((int)refilled["result"]["stamina"] == 30, "Refill returns its amount");
        Check((string)(await Refill(refillId, at))["status"] == "committed" && (await store.ReadState(owner)).Diamond == 70,
            "Retried refill is charged once");
        await Refill(Guid.NewGuid().ToString("N"), at);
        Check((string)(await Refill(Guid.NewGuid().ToString("N"), at))["status"] == "insufficient_balance"
            && (await store.ReadState(owner)).Diamond == 20, "Refill without diamonds is refused");
        Check((string)(await Refill("bad", at))["status"] == "invalid_request", "Refill needs a request ID");
        var noRefill = new JArray(outgame.Where(row => !((string)row["Key"]).StartsWith("Stamina.Refill")));
        Check(BattleRun.ReadSettings(noRefill, 0) != null, "Entry and settlement do not need refill keys");
        Check((string)(await BattleRun.RefillAsync(service, owner, new JObject { ["requestId"] = Guid.NewGuid().ToString("N") }, "DEV", at,
            name => name.EndsWith("OutgameBalance") ? noRefill : null))["status"] == "catalog_unavailable", "Refill without its keys is refused"); 

        Check(BattleRun.Amount(10.999m, 0) == 10 && BattleRun.Amount(0, 5) == 0, "Amounts floor once and never go negative");

        Console.WriteLine($"PASS {passed} battle run checks");
    }

    private static JObject Row(string key, string value) => new() { ["Key"] = key, ["Value"] = value, ["Note"] = "" };
}
