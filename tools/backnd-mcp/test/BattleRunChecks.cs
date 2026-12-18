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
            Row("Stamina.RefillAmount", "30"), Row("Stamina.RefillDiamondCost", "50"), Row("Battle.GoldPerBoss", "158"), Row("Battle.EssencePerBoss", "15.1"),
            Row("Account.RequiredExperience", "100|200|300|0"), Row("Account.WinBossExperience", "100"), Row("Account.LoseBossExperience", "100"));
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

        // Account EXP and the server NORMAL best round, committed with the settlement (2026-12-07).
        const string xp = "battle-exp-account";
        await service.CommitAsync(xp, EconomyAccountOpening.MakeDevOpenPlan(xp), allowNewAccount: true);
        var roundRuntime = new JObject
        {
            ["battleMaxBossProgress"] = new JObject { ["NORMAL"] = 10, ["HARD"] = 20 },
            ["battleMaxRound"] = new JObject { ["NORMAL"] = 50, ["HARD"] = 50 }
        };
        async Task<string> NewRun(string who = xp)
        {
            (await store.ReadState(who)).Stamina = 30;
            string id = Guid.NewGuid().ToString("N");
            await Reserve(id, at, who);
            return id;
        }
        Task<JObject> SettleRound(string runId, string mode, string progress, JToken round, string who = xp, JObject config = null)
        {
            var request = new JObject { ["runId"] = runId, ["mode"] = mode, ["progress"] = progress };
            if (round != null) request["round"] = round;
            return BattleRun.SettleAsync(service, who, request, "DEV", config ?? roundRuntime, Charts);
        }
        JObject Progress(JObject response) => (JObject)response["snapshot"]["accountProgress"];

        var opened = await BattleRun.SettleAsync(service, xp, new JObject(), "DEV", roundRuntime, Charts);
        Check((string)opened["status"] == "invalid_request", "Settlement needs a run");
        var first = await SettleRound(await NewRun(), "NORMAL", "1.239", 12);
        Check((string)first["status"] == "committed" && (int)first["result"]["exp"] == 123 && (int)first["result"]["level"] == 2
            && (int)Progress(first)["level"] == 2 && (int)Progress(first)["exp"] == 23, "EXP floors once (123) and carries over a level");
        Check((int)Progress(first)["bestRoundNormal"] == 12 && (int)first["result"]["round"] == 12, "NORMAL settlement records the reached round");
        var multi = await SettleRound(await NewRun(), "NORMAL", "5", 8);
        Check((int)multi["result"]["exp"] == 477 && (int)Progress(multi)["level"] == 4 && (int)Progress(multi)["exp"] == 0,
            "Several levels at once; EXP above the max level is cut and not reported");
        Check((int)Progress(multi)["bestRoundNormal"] == 12, "A lower round keeps the best record");
        var atMax = await SettleRound(await NewRun(), "HARD", "1", 40);
        Check((string)atMax["status"] == "committed" && (int)atMax["result"]["exp"] == 0 && (int)Progress(atMax)["level"] == 4,
            "No EXP at the max level, gold still settles");
        Check((int)Progress(atMax)["bestRoundNormal"] == 12 && atMax["result"]["round"] == null, "HARD rounds never raise the NORMAL record");
        var capRound = await SettleRound(await NewRun(), "NORMAL", "0", 999);
        Check((int)Progress(capRound)["bestRoundNormal"] == 50, "Reported round is capped per run by the runtime battleMaxRound");
        var noCap = await SettleRound(await NewRun(), "NORMAL", "0", 60, config: runtime);
        Check((string)noCap["status"] == "committed" && (int)Progress(noCap)["bestRoundNormal"] == 50,
            "Without battleMaxRound the round is not recorded");
        Check((string)(await SettleRound(await NewRun(), "NORMAL", "1", "12"))["status"] == "invalid_request"
            && (string)(await SettleRound(await NewRun(), "NORMAL", "1", 0))["status"] == "invalid_request", "Round must be a positive integer");
        Check((string)(await BattleRun.SettleAsync(service, xp, new JObject { ["runId"] = await NewRun(), ["mode"] = "NORMAL", ["progress"] = "1" },
            "DEV", roundRuntime, name => name.EndsWith("OutgameBalance") ? new JArray(outgame.Where(r => !((string)r["Key"]).StartsWith("Account."))) : Charts(name)))
            ["status"] == "catalog_unavailable", "No account curve, no settlement");

        // Replay: the same request returns the first result; an old request without a round keeps its old input hash.
        string replayRun = await NewRun();
        var oldStyle = await SettleRound(replayRun, "NORMAL", "1", null);
        var oldReplay = await SettleRound(replayRun, "NORMAL", "1", null);
        Check((string)oldReplay["status"] == "committed" && (int)oldReplay["result"]["gold"] == (int)oldStyle["result"]["gold"]
            && (int)oldReplay["result"]["exp"] == 0, "A request without a round settles and replays");
        Check((string)(await SettleRound(replayRun, "NORMAL", "1", 5))["status"] == "operation_conflict", "Adding a round later conflicts");
        // A settlement committed by the previous function (no round in its input, no EXP in its result) replays unchanged.
        string legacyRun = await NewRun();
        string legacyKey = EconomyService.HashParts(BattleRun.Settle, xp, legacyRun);
        store.Operations[legacyKey] = new EconomyOperation
        {
            Key = legacyKey, Owner = xp, Action = BattleRun.Settle, InputHash = EconomyService.HashParts(legacyRun, "NORMAL", "2"),
            Outcome = "committed", Result = "{\"gold\":316,\"essence\":30,\"progress\":2}", CommittedAt = "2026-12-06T00:00:00Z", Revision = 1
        };
        var legacyReplay = await SettleRound(legacyRun, "NORMAL", "2", null);
        Check((string)legacyReplay["status"] == "committed" && (int)legacyReplay["result"]["gold"] == 316 && legacyReplay["result"]["exp"] == null,
            "An older settlement replays its stored result");
        Check((int)(await Ad(legacyRun, xp))["result"]["gold"] == 316, "Its advertisement bonus still uses the stored amounts");

        // Different runs settled at the same time both count; a lost response is applied once.
        const string race = "battle-race-account";
        await service.CommitAsync(race, EconomyAccountOpening.MakeDevOpenPlan(race), allowNewAccount: true);
        string runA = await NewRun(race), runB = await NewRun(race);
        var both = await Task.WhenAll(SettleRound(runA, "NORMAL", "0.6", 3, race), SettleRound(runB, "NORMAL", "0.6", 7, race));
        var raced = AccountProgression.Snapshot((await store.ReadState(race)).AccountProgress);
        Check(both.All(r => (string)r["status"] == "committed") && (int)raced["level"] == 2 && (int)raced["exp"] == 20
            && (int)raced["bestRoundNormal"] == 7, "Concurrent settlements of different runs accumulate EXP and keep the best round");
        string lostRun = await NewRun(race);
        store.DropNextResponse = true;
        var lost = await SettleRound(lostRun, "NORMAL", "0.5", 9, race);
        var afterLost = AccountProgression.Snapshot((await store.ReadState(race)).AccountProgress);
        Check((string)lost["status"] == "committed" && (int)lost["result"]["exp"] == 50 && (int)afterLost["exp"] == 70,
            "A lost commit response replays the committed EXP once");
        Check((int)(await SettleRound(lostRun, "NORMAL", "0.5", 9, race))["result"]["exp"] == 50
            && (int)AccountProgression.Snapshot((await store.ReadState(race)).AccountProgress)["exp"] == 70, "Retry after the lost response grants nothing more");
        var ad = await Ad(lostRun, race);
        Check((string)ad["status"] == "committed" && ad["result"]["exp"] == null
            && (int)AccountProgression.Snapshot((await store.ReadState(race)).AccountProgress)["exp"] == 70, "Advertisement bonus does not double EXP");

        Check(AccountProgression.ReadBossExperience(new JArray(Row("Account.WinBossExperience", "150"), Row("Account.LoseBossExperience", "100"))) == 100,
            "Different win/lose coefficients use the smaller one (server does not verify the result)");
        Check(AccountProgression.ReadCurve(new JArray(Row("Account.RequiredExperience", "100|0|0"))) == null
            && AccountProgression.ReadCurve(new JArray(Row("Account.RequiredExperience", "100|200"))) == null, "Malformed curves are refused");
        var keep = new EconomyState { AccountProgress = "{\"level\":2,\"exp\":5,\"future\":1}" };
        Check(AccountProgression.Apply(keep, new BattleProgress(10, new[] { 100, 200, 0 }, 0)) == null
            && JObject.Parse(keep.AccountProgress)["future"] != null && (int)JObject.Parse(keep.AccountProgress)["exp"] == 15,
            "Unknown accountprogress fields are kept");
        Check(AccountProgression.Snapshot(null)["level"].Value<int>() == 1 && AccountProgression.Snapshot("{}")["bestRoundNormal"].Value<int>() == 0,
            "Missing accountprogress reads as level 1, EXP 0, no record");

        // 탐지 근거: 진행량은 앱 보고값이라 서버가 막을 수 없다. 출격 확정부터 정산까지 걸린 시간과 상한을 넘은 보고값을 원장 결과에 남긴다.
        const string spy = "detect-account";
        await service.CommitAsync(spy, EconomyAccountOpening.MakeDevOpenPlan(spy), allowNewAccount: true);
        Task<DateTimeOffset> EntryAt(string runId) => Task.FromResult(DateTimeOffset.Parse(
            store.Operations[EconomyService.HashParts(BattleRun.Entry, spy, runId)].CommittedAt, null, System.Globalization.DateTimeStyles.RoundtripKind));
        Task<JObject> SettleAt(string runId, string progress, DateTimeOffset? now) =>
            BattleRun.SettleAsync(service, spy, new JObject { ["runId"] = runId, ["mode"] = "NORMAL", ["progress"] = progress }, "DEV", runtime, Charts, now);
        string over = Guid.NewGuid().ToString("N");
        await Reserve(over, start, spy);
        var overAt = await EntryAt(over);
        var overCap = await SettleAt(over, "25.5", overAt.AddSeconds(125.7));
        Check((string)overCap["status"] == "committed" && (decimal)overCap["result"]["progress"] == 10m && (decimal)overCap["result"]["reported"] == 25.5m
            && (long)overCap["result"]["elapsedSeconds"] == 125, "An over-cap report keeps the reported value and the seconds since the entry commit");
        var overCapReplay = await SettleAt(over, "25.5", overAt.AddHours(3));
        Check((long)overCapReplay["result"]["elapsedSeconds"] == 125 && (decimal)overCapReplay["result"]["reported"] == 25.5m,
            "A replay returns the recorded evidence, not a new measurement");
        var overAd = await Ad(over, spy);
        Check((int)overAd["result"]["gold"] == (int)overCap["result"]["gold"] && (int)overAd["result"]["essence"] == (int)overCap["result"]["essence"],
            "The advertisement bonus still repeats only the settled amounts");
        string under = Guid.NewGuid().ToString("N");
        await Reserve(under, start, spy);
        var underResult = await SettleAt(under, "4", (await EntryAt(under)).AddSeconds(-30));
        Check(underResult["result"]["reported"] == null && (long)underResult["result"]["elapsedSeconds"] == 0,
            "An in-cap report records no reported value; a clock behind the entry counts as zero seconds");
        string noClock = Guid.NewGuid().ToString("N");
        await Reserve(noClock, start, spy);
        Check((await SettleAt(noClock, "1", null))["result"]["elapsedSeconds"] == null, "Without a request time no elapsed value is invented");

        Console.WriteLine($"PASS {passed} battle run checks");
    }

    private static JObject Row(string key, string value) => new() { ["Key"] = key, ["Value"] = value, ["Note"] = "" };
}
