using System;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

// mission_status / mission_claim: 서버 방문·최초 커밋 정산 진행, 기간(KST 05시·월요일), 이벤트 창, 자연키 1회 수령.
internal static class MissionClaimChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "mission-account";
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        static DateTimeOffset Kst(string text) => DateTimeOffset.Parse(text + "+09:00");

        var outgame = new JArray(
            Row("Stamina.StageEntryCost", "5"), Row("Stamina.DefaultMax", "30"), Row("Stamina.RecoveryIntervalSeconds", "300"),
            Row("Battle.GoldPerBoss", "0"), Row("Battle.EssencePerBoss", "0"),
            Row("Account.RequiredExperience", "100|0"), Row("Account.WinBossExperience", "100"), Row("Account.LoseBossExperience", "100"));
        var events = new JArray(
            Event("ev1", "2026-12-07T05:00:00+09:00", "2026-12-10T05:00:00+09:00", "2026-12-11T05:00:00+09:00"),
            Event("ev2", "2026-12-08T12:00:00+09:00", "2026-12-20T05:00:00+09:00", ""),
            Event("off", "2026-12-01T05:00:00+09:00", "2026-12-30T05:00:00+09:00", "", enabled: "0"));
        var missions = new JArray(
            Mission("att3", "ev1", "AttendanceDays", "Event", "3", "Gold:100"),
            Mission("att_ev2", "ev2", "AttendanceDays", "Event", "1", "Diamond:5"),
            Mission("att_off", "off", "AttendanceDays", "Event", "1", "Diamond:500"),
            Mission("daily_battle", "", "BattleCount_All", "Daily", "2", "Stamina:10"),
            Mission("weekly_battle", "", "BattleCount_All", "Weekly", "3", "Gold:7"),
            Mission("round", "ev1", "BestRound_Normal", "Event", "20", "Diamond:3;Gold:1"),
            Mission("hard_count", "ev1", "BattleCount_Hard", "Event", "1", "Gold:1"),
            Mission("seconds", "", "PlaySeconds_Normal", "Total", "60", "Gold:1"));
        JArray Charts(string name) => name.EndsWith("OutgameBalance") ? outgame : name.EndsWith("ResearchBalance") ? new JArray()
            : name == "DEV_Events" ? events : name == "DEV_Missions" ? missions : null;
        var runtime = new JObject
        {
            ["missionClaimEnabled"] = true,
            ["battleMaxBossProgress"] = new JObject { ["NORMAL"] = 10, ["HARD"] = 10 },
            ["battleMaxRound"] = new JObject { ["NORMAL"] = 30, ["HARD"] = 30 }
        };

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        await service.CommitAsync(owner, EconomyAccountOpening.MakeDevOpenPlan(owner), allowNewAccount: true);

        Task Visit(DateTimeOffset now, string who = owner) => MissionClaim.RecordVisitAsync(service, who,
            new JObject { ["status"] = "ready" }, now, MissionClaim.Load(runtime, "DEV", Charts));
        Task<JObject> Status(DateTimeOffset now, string who = owner, JObject config = null) =>
            MissionClaim.StatusAsync(service, who, now, config ?? runtime, "DEV", Charts);
        Task<JObject> Claim(string target, DateTimeOffset now, string requestId = null, string who = owner, JObject config = null) =>
            MissionClaim.ClaimAsync(service, who, new JObject { ["claimTargetId"] = target, ["requestId"] = requestId ?? Guid.NewGuid().ToString("N") },
                now, config ?? runtime, "DEV", Charts);
        async Task<JObject> Battle(string mode, int round, DateTimeOffset enteredAt, DateTimeOffset settledAt, string who = owner,
            string run = null, string reserved = null)
        {
            (await store.ReadState(who)).Stamina = 30;
            run ??= Guid.NewGuid().ToString("N");
            var entry = new JObject { ["runId"] = run };
            if (reserved != null) entry["mode"] = reserved;
            await BattleRun.ReserveAsync(service, who, entry, "DEV", enteredAt, Charts);
            store.Operations[EconomyService.HashParts(BattleRun.Entry, who, run)].CommittedAt = enteredAt.UtcDateTime.ToString("O");
            return await BattleRun.SettleAsync(service, who,
                new JObject { ["runId"] = run, ["mode"] = mode, ["progress"] = "0", ["round"] = round }, "DEV", runtime, Charts, settledAt);
        }
        async Task<decimal> Progress(string missionKey, DateTimeOffset now, string who = owner) =>
            (decimal?)((await Status(now, who))["missions"] as JArray)?.FirstOrDefault(m => (string)m["missionKey"] == missionKey)?["progress"] ?? -1;
        string ClaimKey(string target, string who = owner) => EconomyService.HashParts(MissionClaim.Action, who, target);
        async Task<EconomyState> State(string who = owner) => await store.ReadState(who);

        // Attendance days: one per server day (KST 05:00), several visits the same day count once.
        await Visit(Kst("2026-12-07T04:59:00"));
        Check(await Progress("att3", Kst("2026-12-07T06:00:00")) == 1, "Visit before the event start does not count; status visit at 06:00 counts");
        await Visit(Kst("2026-12-07T09:00:00"));
        await Visit(Kst("2026-12-08T04:59:59"));
        Check(await Progress("att3", Kst("2026-12-08T04:59:59")) == 1, "Same server day before 05:00 counts once");
        await Visit(Kst("2026-12-08T05:00:00"));
        Check(await Progress("att3", Kst("2026-12-08T05:30:00")) == 2, "Next day after 05:00 counts");
        Check(store.Operations.Values.Where(o => o.Action == "mission_visit").Select(o => o.ExpiresAt).Distinct().OrderBy(x => x)
            .SequenceEqual(new[] { EconomyService.DayMarkerExpiry("2026-12-07"), EconomyService.DayMarkerExpiry("2026-12-08") }),
            "Mission visits expire with the server day they credited");

        // An event that starts mid-day: the first visit while it is active counts that day.
        Check(await Progress("att_ev2", Kst("2026-12-08T11:00:00")) == -1, "Not yet started: not listed");
        await Visit(Kst("2026-12-08T12:30:00"));
        Check(await Progress("att_ev2", Kst("2026-12-08T13:00:00")) == 1, "First visit after a mid-day start counts");
        var status = await Status(Kst("2026-12-08T13:00:00"));
        Check(status["missions"].All(m => (string)m["missionKey"] is not ("seconds" or "att_off")),
            "Closed condition types and disabled events are not listed");

        // Claim below target: refused without consuming the natural key.
        string att3 = "ev1/att3/Event";
        int gold = (await State()).Gold;
        Check((string)(await Claim(att3, Kst("2026-12-08T13:00:00")))["status"] == "mission_not_complete"
            && !store.Operations.ContainsKey(ClaimKey(att3)) && (await State()).Gold == gold, "Below target: refused, key not consumed");
        await Visit(Kst("2026-12-09T06:00:00"));
        string request = Guid.NewGuid().ToString("N");
        var claimed = await Claim(att3, Kst("2026-12-09T06:00:00"), request);
        Check((string)claimed["status"] == "committed" && (await State()).Gold == gold + 100 && (int)claimed["result"]["rewards"]["Gold"] == 100,
            "Reaching the target grants once");
        Check((string)(await Claim(att3, Kst("2026-12-09T06:00:00"), request))["status"] == "committed" && (await State()).Gold == gold + 100,
            "Same request replays without a grant");
        Check((string)(await Claim(att3, Kst("2026-12-09T07:00:00")))["status"] == "committed" && (await State()).Gold == gold + 100,
            "Another request ID (re-login, another device) replays");
        Check((bool)(await Status(Kst("2026-12-09T07:00:00")))["missions"].First(m => (string)m["missionKey"] == "att3")["claimed"],
            "Status shows the claimed mission");
        await Visit(Kst("2026-12-09T23:00:00"));
        Check(await Progress("att3", Kst("2026-12-09T23:00:00")) == 3, "Progress stays capped at the target");

        // Event end and claim grace: no progress after the end, claims until ClaimEndAt, then closed.
        Check((string)(await Claim("ev2/att_ev2/Event", Kst("2026-12-09T06:00:00")))["status"] == "committed", "Second event claims separately");
        const string late = "mission-late";
        await service.CommitAsync(late, EconomyAccountOpening.MakeDevOpenPlan(late), allowNewAccount: true);
        await Visit(Kst("2026-12-07T06:00:00"), late);
        await Visit(Kst("2026-12-08T06:00:00"), late);
        await Visit(Kst("2026-12-10T06:00:00"), late);
        Check(await Progress("att3", Kst("2026-12-10T06:00:00"), late) == 2, "Visits after the event end do not count");
        Check((string)(await Claim(att3, Kst("2026-12-10T07:00:00"), who: late))["status"] == "mission_not_complete", "Grace period still checks progress");
        await Battle("NORMAL", 25, Kst("2026-12-09T20:00:00"), Kst("2026-12-10T20:00:00"), late);
        Check((string)(await Claim("ev1/round/Event", Kst("2026-12-10T21:00:00"), who: late))["status"] == "committed",
            "A late settlement uses the verified entry time inside the event; claim during grace");
        Check((string)(await Claim("ev1/round/Event", Kst("2026-12-11T05:00:00")))["status"] == "mission_period_closed",
            "After ClaimEndAt the claim is closed");

        // Battles: BattleCount_All counts each first commit once; BestRound_Normal keeps the period maximum; HARD gives no round.
        const string fighter = "mission-battle";
        await service.CommitAsync(fighter, EconomyAccountOpening.MakeDevOpenPlan(fighter), allowNewAccount: true);
        var day = Kst("2026-12-08T10:00:00");
        string run = Guid.NewGuid().ToString("N");
        await Battle("NORMAL", 12, day, day, fighter, run);
        var replay = await BattleRun.SettleAsync(service, fighter,
            new JObject { ["runId"] = run, ["mode"] = "NORMAL", ["progress"] = "0", ["round"] = 12 }, "DEV", runtime, Charts, day);
        Check((string)replay["status"] == "committed" && await Progress("daily_battle", day, fighter) == 1,
            "A replayed settlement does not count again");
        await Battle("HARD", 29, day, day, fighter);
        Check(await Progress("daily_battle", day, fighter) == 2 && await Progress("round", day, fighter) == 12,
            "HARD counts as a battle but not as a NORMAL round");
        await Battle("NORMAL", 8, day, day, fighter);
        Check(await Progress("round", day, fighter) == 12, "Round progress keeps the maximum");
        await Battle("NORMAL", 500, day, day, fighter);
        Check(await Progress("round", day, fighter) == 20, "Round is cut by battleMaxRound and the target");

        // Mode missions count only a run whose reservation named the same mode.
        Check(await Progress("hard_count", day, fighter) == 0, "A run reserved without a mode does not count for a mode mission");
        await Battle("HARD", 5, day, day, fighter, reserved: "NORMAL");
        Check(await Progress("hard_count", day, fighter) == 0, "A run reserved for another mode does not count for the settled mode");
        await Battle("NORMAL", 15, day, day, fighter, reserved: "HARD");
        Check(await Progress("round", day, fighter) == 20 && await Progress("hard_count", day, fighter) == 0,
            "A kept HARD reservation replayed as NORMAL adds no mode count");
        const string switched = "mission-switched";
        await service.CommitAsync(switched, EconomyAccountOpening.MakeDevOpenPlan(switched), allowNewAccount: true);
        await Battle("NORMAL", 15, day, day, switched, reserved: "HARD");
        Check(await Progress("round", day, switched) == 15, "A kept HARD reservation played as NORMAL still records the NORMAL round");
        string hard = Guid.NewGuid().ToString("N");
        await Battle("HARD", 5, day, day, fighter, hard, "HARD");
        Check(await Progress("hard_count", day, fighter) == 1, "A run reserved and settled as HARD counts once");
        var rebound = await BattleRun.ReserveAsync(service, fighter, new JObject { ["runId"] = hard, ["mode"] = "NORMAL" }, "DEV", day, Charts, replayFinished: true);
        Check((string)rebound["status"] == "committed" && (string)rebound["result"]["mode"] == "HARD", "A replayed reservation keeps its first mode");
        Check((string)(await BattleRun.ReserveAsync(service, fighter, new JObject { ["runId"] = Guid.NewGuid().ToString("N"), ["mode"] = "EASY" },
            "DEV", day, Charts))["status"] == "invalid_request", "An unknown mode is refused");

        // Lost response and concurrent claims grant once.
        int diamond = (await State(fighter)).Diamond;
        store.DropNextResponse = true;
        Check((string)(await Claim("ev1/round/Event", Kst("2026-12-09T06:00:00"), who: fighter))["status"] == "committed"
            && (await State(fighter)).Diamond == diamond + 3, "A lost response is replayed once");
        Check((string)(await Claim("ev1/round/Event", Kst("2026-12-09T06:00:00"), who: fighter))["status"] == "committed"
            && (await State(fighter)).Diamond == diamond + 3, "Retry grants nothing more");
        const string racer = "mission-race";
        await service.CommitAsync(racer, EconomyAccountOpening.MakeDevOpenPlan(racer), allowNewAccount: true);
        await Visit(Kst("2026-12-08T13:00:00"), racer);
        int racerDiamond = (await State(racer)).Diamond;
        var race = await Task.WhenAll(Claim("ev2/att_ev2/Event", Kst("2026-12-08T13:00:00"), who: racer),
            Claim("ev2/att_ev2/Event", Kst("2026-12-08T13:00:00"), who: racer));
        Check(race.All(r => (string)r["status"] == "committed") && (await State(racer)).Diamond == racerDiamond + 5, "Concurrent claims grant once");

        // Daily/weekly boundaries and retry across 05:00: the target period stays claimable for one period.
        Check(await Progress("daily_battle", Kst("2026-12-09T05:00:00"), fighter) == 0, "Daily progress resets at 05:00");
        var stamina = (await Claim("/daily_battle/2026-12-08", Kst("2026-12-09T05:00:01"), who: fighter));
        Check((string)stamina["status"] == "committed" && (int)stamina["result"]["rewards"]["Stamina"] == 10
            && (await State(fighter)).Stamina >= 40, "A retry just after 05:00 claims the previous daily period (stamina after recovery)");
        await Battle("NORMAL", 1, Kst("2026-12-10T10:00:00"), Kst("2026-12-10T10:00:00"), fighter);
        await Battle("NORMAL", 1, Kst("2026-12-10T10:00:00"), Kst("2026-12-10T10:00:00"), fighter);
        Check((string)(await Claim("/daily_battle/2026-12-10", Kst("2026-12-12T06:00:00"), who: fighter))["status"] == "mission_period_closed",
            "Two periods later the daily target is closed");
        Check(!(await State(fighter)).MissionProgress.Contains("2026-12-08"), "Old daily entries are pruned");
        await Battle("NORMAL", 1, Kst("2026-12-12T04:59:00"), Kst("2026-12-12T05:30:00"), fighter);
        Check(await Progress("daily_battle", Kst("2026-12-12T05:30:00"), fighter) == 0
            && await Progress("daily_battle", Kst("2026-12-12T04:59:30"), fighter) == 1,
            "A battle entered before 05:00 counts for the day it was entered");
        Check(await Progress("weekly_battle", Kst("2026-12-13T23:00:00"), fighter) == 3, "Weekly progress is capped at its target");
        Check(await Progress("weekly_battle", Kst("2026-12-14T05:00:00"), fighter) == 0, "Weekly progress resets Monday 05:00");
        Check((string)(await Claim("/weekly_battle/2026-12-07", Kst("2026-12-14T05:01:00"), who: fighter))["status"] == "committed",
            "A retry after Monday 05:00 claims the previous week");

        // Isolation: accounts and events do not share progress; closed types and unknown targets are refused.
        Check(await Progress("att3", Kst("2026-12-08T13:00:00"), racer) == 1 && await Progress("att3", Kst("2026-12-08T13:00:00"), "mission-none") == -1,
            "Other accounts keep their own progress");
        Check((string)(await Claim("/seconds/Event", Kst("2026-12-08T13:00:00")))["status"] == "mission_not_supported",
            "Closed condition types cannot be claimed");
        Check((string)(await Claim("ev2/att3/Event", Kst("2026-12-08T13:00:00")))["status"] == "mission_not_found", "A mission under another event is not found");
        Check((string)(await Claim("off/att_off/Event", Kst("2026-12-08T13:00:00")))["status"] == "mission_period_closed", "Disabled event is closed");
        Check((string)(await Claim("ev1/att3", Kst("2026-12-08T13:00:00")))["status"] == "invalid_request"
            && (string)(await Claim(att3, Kst("2026-12-08T13:00:00"), "bad"))["status"] == "invalid_request", "Request needs a target and a request ID");

        // Configuration: the flag closes new claims and progress; committed claims still replay.
        var off = new JObject { ["battleMaxBossProgress"] = runtime["battleMaxBossProgress"] };
        Check((string)(await Status(Kst("2026-12-09T06:00:00"), config: off))["status"] == "mission_not_configured"
            && (string)(await Claim("ev1/att_new/Event", Kst("2026-12-09T06:00:00"), config: off))["status"] == "mission_not_configured",
            "Without missionClaimEnabled the path is closed");
        Check((string)(await Claim(att3, Kst("2026-12-09T06:00:00"), config: off))["status"] == "committed", "A committed claim replays after closing");
        string before = (await State(fighter)).MissionProgress;
        var plain = await BattleRun.SettleAsync(service, fighter, new JObject(), "DEV", off, Charts, day);
        await Battle("NORMAL", 3, day, day, fighter);
        Check((await State(fighter)).MissionProgress != before, "Enabled settlement records progress");
        before = (await State(fighter)).MissionProgress;
        (await State(fighter)).Stamina = 30;
        string offRun = Guid.NewGuid().ToString("N");
        await BattleRun.ReserveAsync(service, fighter, new JObject { ["runId"] = offRun }, "DEV", day, Charts);
        await BattleRun.SettleAsync(service, fighter, new JObject { ["runId"] = offRun, ["mode"] = "NORMAL", ["progress"] = "0", ["round"] = 3 },
            "DEV", off, Charts, day);
        Check((string)plain["status"] == "invalid_request" && (await State(fighter)).MissionProgress == before, "Disabled settlement records no progress");
        var brokenCharts = new Func<string, JArray>(name => name == "DEV_Missions" ? null : Charts(name));
        string brokenRun = Guid.NewGuid().ToString("N");
        await BattleRun.ReserveAsync(service, fighter, new JObject { ["runId"] = brokenRun }, "DEV", day, Charts);
        Check((string)(await BattleRun.SettleAsync(service, fighter, new JObject { ["runId"] = brokenRun, ["mode"] = "NORMAL", ["progress"] = "0" },
            "DEV", runtime, brokenCharts, day))["status"] == "committed", "Missing mission charts do not block settlement");

        // Chart validation matches the client; dates need an explicit offset.
        Check(MissionClaim.Parse(new JArray(Event("e", "2026-12-07T05:00:00", "2026-12-10T05:00:00", "")), new JArray()) == null,
            "Dates without an offset are refused");
        Check(MissionClaim.Parse(events, new JArray(Mission("a", "ev1", "AttendanceDays", "Event", "1.5", "Gold:1"))) == null
            && MissionClaim.Parse(events, new JArray(Mission("a", "ev1", "Unknown", "Event", "1", "Gold:1"))) == null
            && MissionClaim.Parse(events, new JArray(Mission("a", "ev1", "AttendanceDays", "Event", "1", "Gold:1;Gold:2"))) == null
            && MissionClaim.Parse(events, new JArray(Mission("a", "ev1", "AttendanceDays", "Event", "1", "Essence:1"))) == null
            && MissionClaim.Parse(events, new JArray(Mission("a", "", "AttendanceDays", "Event", "1", "Gold:1"),
                Mission("a", "", "AttendanceDays", "Event", "1", "Gold:1"))) == null
            && MissionClaim.Parse(events, new JArray(Mission("a", "nope", "AttendanceDays", "Event", "1", "Gold:1"))) == null,
            "Invalid mission rows reject the whole chart");
        var many = new JArray(Enumerable.Range(0, 40).Select(i => (JToken)Mission("daily_" + i, "", "BattleCount_All", "Daily", "1", "Gold:1")));
        var closedMany = new JArray(Enumerable.Range(0, 40).Select(i => (JToken)Mission("hard_" + i, "", "PlaySeconds_Normal", "Daily", "1", "Gold:1")));
        Check(MissionClaim.Parse(events, many) == null && MissionClaim.Parse(events, closedMany) != null
            && MissionClaim.Parse(events, missions) != null, "Open missions that could exceed the 4,000-byte column are refused");

        // spend_batch runs the same handler: refused below target, then paid once even when the batch is sent again.
        const string batcher = "mission-batch";
        await service.CommitAsync(batcher, EconomyAccountOpening.MakeDevOpenPlan(batcher), allowNewAccount: true);
        await Visit(Kst("2026-12-08T12:30:00"), batcher);
        Task<JObject> Batch(string target, string requestId) => SpendBatch.ApplyAsync(service, batcher, new JObject { ["items"] = new JArray(new JObject
            { ["operation"] = MissionClaim.Action, ["claimTargetId"] = target, ["requestId"] = requestId }) }, "DEV", Kst("2026-12-08T13:00:00"), Charts, runtime: runtime);
        var early = await Batch("ev1/att3/Event", Guid.NewGuid().ToString("N"));
        Check((string)early["status"] == "rejected" && (string)early["reason"] == "mission_not_complete", "A batched mission below target is a final refusal");
        int batchDiamond = (await store.ReadState(batcher)).Diamond;
        string batchId = Guid.NewGuid().ToString("N");
        Check((string)(await Batch("ev2/att_ev2/Event", batchId))["status"] == "committed"
            && (string)(await Batch("ev2/att_ev2/Event", batchId))["status"] == "committed"
            && (await store.ReadState(batcher)).Diamond == batchDiamond + 5, "A batched mission is paid once");

        Console.WriteLine($"PASS {passed} mission claim checks");
    }

    private static JObject Row(string key, string value) => new() { ["Key"] = key, ["Value"] = value };

    private static JObject Event(string key, string start, string end, string claimEnd, string enabled = "1") => new()
    {
        ["EventKey"] = key, ["Name"] = key, ["StartAt"] = start, ["EndAt"] = end, ["ClaimEndAt"] = claimEnd, ["Enabled"] = enabled
    };

    private static JObject Mission(string key, string eventKey, string data, string period, string target, string rewards) => new()
    {
        ["MissionKey"] = key, ["EventKey"] = eventKey, ["Name"] = key, ["DataKey"] = data, ["Period"] = period,
        ["Target"] = target, ["Rewards"] = rewards
    };
}
