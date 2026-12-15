using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

// 서버 경제 이전 패키지 구매 기록(PlayerData.DiamondPurchases)을 packagecounts로 옮기는 LegacyPackages.
internal static class PackageMigrationChecks
{
    internal static async Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        // 2026-12-15는 화요일, 이번 주 월요일은 12-14.
        var now = new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero);
        static string Row(string id, string product, string period) =>
            new JObject { ["Id"] = id, ["ProductId"] = product, ["Diamond"] = 10, ["Period"] = period }.ToString(Newtonsoft.Json.Formatting.None);
        static string Rows(params string[] rows) => "[" + string.Join(",", rows) + "]";

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        int reads = 0;
        async Task<JObject> Open(string owner)
        {
            await service.CommitAsync(owner, new EconomyPlan("seed-" + owner, "open_account_dev", "seed", Diamond: 500, Gold: 700), allowNewAccount: true);
            return await Snapshot(owner);
        }
        async Task<JObject> Snapshot(string owner) =>
            new() { ["status"] = "ready", ["snapshot"] = (await store.ReadState(owner)).Snapshot() };
        Task<JObject> Import(string owner, JObject snapshot, string history, params string[] serverReceipts) =>
            LegacyPackages.ImportAsync(service, owner, snapshot, now, () => { reads++; return history; },
                id => Task.FromResult(serverReceipts.Contains(id)));
        async Task<JObject> Counts(string owner) => JObject.Parse((await store.ReadState(owner)).PackageCounts is { Length: > 0 } json ? json : "{}");
        Task<JObject> Buy(string owner, string key, int limit) => service.CommitAsync(owner,
            new EconomyPlan(Guid.NewGuid().ToString("N"), "purchase", "p", PackageLimit: new PackagePurchaseLimit(key, limit, () => now), RetryableRejection: true));

        // 계정당 1회 상품도 예전 앱은 주간 키로 저장했다.
        string history = Rows(Row("GPA.1", "package_first_adventure", "2026-11-30"), Row("GPA.2", "package_weekly_growth", "2026-12-14"),
            Row("GPA.2", "package_weekly_growth", "2026-12-14"), Row("GPA.3", "diamond_100", "2026-12-14"), Row("GPA.4", "package_weekly_growth", "2026-12-07"));
        var moved = await Import("a", await Open("a"), history, "GPA.4");
        var counts = await Counts("a");
        var state = await store.ReadState("a");
        Check((string)moved["status"] == "ready" && (int)moved["snapshot"]["revision"] == 2, "Import returns the updated snapshot");
        Check((int)counts["package_first_adventure:account"] == 1, "An account package saved with a weekly key counts for the account");
        Check((int)counts["package_weekly_growth:2026-12-14"] == 1, "A repeated receipt ID is counted once");
        Check(counts["package_weekly_growth:2026-12-07"] == null, "A receipt the server already recorded is not counted again");
        Check(counts.Properties().All(p => !p.Name.StartsWith("diamond_", StringComparison.Ordinal)), "Diamond products are not package counts");
        Check(state.Diamond == 500 && state.Gold == 700 && state.Essence == 0 && !state.RemoveAds, "Import never changes balances");
        Check((string)(await Buy("a", "package_first_adventure:account", 1))["status"] == "purchase_limit", "An imported account package cannot be bought again");
        Check((string)(await Buy("a", "package_weekly_growth:2026-12-14", 1))["status"] == "purchase_limit", "An imported weekly package is blocked this week");
        Check((string)(await Buy("a", "package_weekly_growth:2026-12-21", 1))["status"] == "committed"
            && LegacyPackages.IsDone(await Counts("a")), "The next week opens and keeps the done mark");

        reads = 0;
        long revision = (await store.ReadState("a")).Revision;
        await Import("a", await Snapshot("a"), history);
        Check(reads == 0 && (await store.ReadState("a")).Revision == revision, "An imported account is not read or written again");

        // 빈 기록은 완료, 읽지 못한 기록은 다음에 다시.
        foreach (string none in new[] { "", "[]", "null" })
        {
            string owner = "empty" + none;
            await Import(owner, await Open(owner), none);
            Check(LegacyPackages.IsDone(await Counts(owner)) && (await Counts(owner)).Count == 1, "An empty history is finished once: '" + none + "'");
        }
        foreach (string bad in new[] { null, "{", "{}", "[1]", "[{\"Id\":\"x\"}]", Rows(Row("x", "package_a:b", "")) })
        {
            string owner = "bad" + bad;
            var kept = await Import(owner, await Open(owner), bad);
            Check((string)kept["status"] == "ready" && !LegacyPackages.IsDone(await Counts(owner)) && (await store.ReadState(owner)).Revision == 1,
                "An unreadable history keeps the snapshot and stays pending: " + (bad ?? "null"));
        }
        Check((string)(await Import("missing", EconomyService.Status("account_not_ready"), history))["status"] == "account_not_ready", "A missing account is not opened");

        // 주간 키: 형식이 틀리거나 월요일이 아니거나 8주보다 오래되면 주간으로 세지 않는다.
        var weeks = LegacyPackages.Count(new[] { ("p", "2026-10-19"), ("p", "2026-10-12"), ("p", "2026-12-15"), ("p", "soon"), ("p", null) }, now);
        Check(weeks.Count == 2 && weeks["p:account"] == 5 && weeks["p:2026-10-19"] == 1, "Only valid Mondays within eight weeks get a weekly count");

        // 전환 뒤 서버에서 산 기록 위에 더한다.
        await Open("mixed");
        await Buy("mixed", "package_weekly_growth:2026-12-14", 3);
        await Import("mixed", await Snapshot("mixed"), Rows(Row("old", "package_weekly_growth", "2026-12-14")));
        Check((int)(await Counts("mixed"))["package_weekly_growth:2026-12-14"] == 2, "Old purchases are added to server purchases");

        // 지급 직전 확인: 이관을 먼저 끝내고, 읽지 못하면 지급을 미룬다.
        Task<bool> Ensure(string owner, string history) =>
            LegacyPackages.EnsureAsync(service, owner, now, () => { reads++; return history; }, _ => Task.FromResult(false));
        await Open("grant");
        Check(!await Ensure("grant", null) && !await Ensure("grant", "{"), "A package grant waits while the old history cannot be read");
        Check(await Ensure("grant", history) && (string)(await Buy("grant", "package_first_adventure:account", 1))["status"] == "purchase_limit",
            "A package grant imports the old purchase first, so the limit already holds");
        reads = 0;
        Check(await Ensure("grant", null) && reads == 0, "Later grants do not read the old history again");
        Check(await Ensure("missing", null), "A missing account is left to the commit");
        await Open("race");
        await Task.WhenAll(Ensure("race", history), Ensure("race", history));
        Check((int)(await Counts("race"))["package_first_adventure:account"] == 1, "A login and a grant at once import one time");

        // 서로 다른 시점의 스냅샷을 든 두 로그인, 그리고 운영자가 한도를 초기화한 계정.
        var stale = await Open("stale");
        await Buy("stale", "package_weekly_growth:2026-12-14", 3);
        await Import("stale", await Snapshot("stale"), history);
        var late = await Import("stale", stale, history);
        Check((int)(await Counts("stale"))["package_first_adventure:account"] == 1 && LegacyPackages.IsDone((JObject)late["snapshot"]["packageCounts"]),
            "A login holding an older snapshot does not import a second time");
        (await store.ReadState("stale")).PackageCounts = "{}";
        Check(await Ensure("stale", history) && (int)(await Counts("stale"))["package_first_adventure:account"] == 1,
            "An account whose counts were reset imports again instead of blocking package grants");
        (await store.ReadState("stale")).PackageCounts = "{\"legacyImported\":1}";
        Check(await Ensure("stale", history) && (string)(await Buy("stale", "package_first_adventure:account", 1))["status"] == "committed",
            "Resetting to the done mark alone opens the limit for a test purchase");

        // 동시 로그인과 응답 유실.
        var opened = await Open("twice");
        await Task.WhenAll(Import("twice", (JObject)opened.DeepClone(), history), Import("twice", (JObject)opened.DeepClone(), history));
        Check((int)(await Counts("twice"))["package_first_adventure:account"] == 1, "Two logins at once import one time");
        var lost = await Open("lost");
        store.DropNextResponse = true;
        var recovered = await Import("lost", lost, history);
        Check((int)(await Counts("lost"))["package_first_adventure:account"] == 1 && LegacyPackages.IsDone((JObject)recovered["snapshot"]["packageCounts"]),
            "A lost commit response imports one time and returns the new snapshot");

        Console.WriteLine($"PASS {passed} package migration checks");
    }
}
