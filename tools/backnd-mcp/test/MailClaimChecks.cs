using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

internal static class MailClaimChecks
{
    private const string Owner = "mail-owner";
    private const string Other = "another-mail-owner";
    private const string CouponId = "2026-12-07T02:03:04.120Z";
    private const string Campaign = "DEV_Winter";
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 3, 0, 0, TimeSpan.Zero);
    private static readonly JObject Campaigns = new() { [Campaign] = "2026-12-07T00:00:00Z" };

    internal static async Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var store = new EconomyChecks.Store();
        var economy = new EconomyService(store);
        foreach (string owner in new[] { Owner, Other })
            await economy.CommitAsync(owner, new EconomyPlan("open-" + owner, "seed", "fixture"), allowNewAccount: true);
        var inbox = new Inbox();
        var inboxByOwner = new Dictionary<string, Inbox> { [Owner] = inbox, [Other] = new Inbox() };
        inbox.Posts.Add(Coupon(CouponId, Campaign, SdkItem("Gold", 7), SdkItem("Gold", 2), SdkItem("Diamond", 3), SdkItem("Stamina", 5)));
        Task<JObject> CouponList(string owner = Owner, bool enabled = true, string env = "DEV", JObject campaigns = null) =>
            CouponClaim.ListAsync(economy, owner, enabled, env, campaigns ?? Campaigns, Now, Charts, inboxByOwner[owner]);
        Task<JObject> ClaimCoupon(JObject request, string owner = Owner, bool enabled = true, string env = "DEV", JObject campaigns = null) =>
            CouponClaim.ClaimAsync(economy, owner, request, enabled, env, campaigns ?? Campaigns, Now, Charts, inboxByOwner[owner]);
        var first = Request(CouponId);
        string couponKey = MailRewards.Key(CouponClaim.Action, Owner, "2026-12-07T02:03:04.12Z");

        Check(!MailRewards.Enabled(new JObject(), AdminMail.EnabledKey)
            && !MailRewards.Enabled(new JObject { [CouponClaim.EnabledKey] = "true" }, CouponClaim.EnabledKey)
            && MailRewards.Enabled(new JObject { [CouponClaim.EnabledKey] = true }, CouponClaim.EnabledKey), "Flags require an explicit boolean true");
        Check(Status(await CouponList(enabled: false)) == "coupon_disabled" && Status(await ClaimCoupon(first, enabled: false)) == "coupon_disabled"
            && inbox.ListCalls == 0 && store.Operations.Count == 2, "Default-off coupon cannot list or start a payout");
        Check(Status(await CouponList(env: "LIVE")) == "coupon_not_configured", "The other environment's allowlist is rejected");
        Check(Count(await CouponList(env: "LIVE", campaigns: new JObject { ["LIVE_Winter"] = "2026-12-07T00:00:00Z" })) == 0
            && Status(await ClaimCoupon(first, env: "LIVE", campaigns: new JObject { ["LIVE_Winter"] = "2026-12-07T00:00:00Z" })) == "mail_not_found",
            "LIVE cannot list or claim a DEV coupon by ID even with both configurations present");
        Check(Count(await CouponList(Other)) == 0 && Status(await ClaimCoupon(first, Other)) == "mail_not_found", "Coupon evidence is account-scoped");
        var listed = await CouponList();
        Check(Count(listed) == 1 && (int)listed["posts"][0]["rewards"]["gold"] == 9 && (int)listed["snapshot"]["gold"] == 0,
            "List derives all attachments from SDK and catalog without granting");
        first["amount"] = 9000;
        first["owner"] = Other;
        inbox.FailMark = true;
        inbox.Committed = () => store.ReadOperation(couponKey).GetAwaiter().GetResult()?.Outcome == "committed";
        store.DropNextResponse = true;
        var results = await Task.WhenAll(ClaimCoupon(first), ClaimCoupon(Request("2026-12-07T02:03:04.12Z")));
        Check(!inbox.MarkedBeforeCommit && results.All(r => Status(r) == "committed" && (bool)r["cleanupPending"])
            && (await store.ReadState(Owner)) is { Gold: 9, Diamond: 3, Stamina: 35, Revision: 2, StaminaAt: > 0 },
            "Concurrent claim, equivalent timestamp, dropped commit response and cleanup failure pay once");
        Check(Count(await CouponList()) == 0 && inbox.Posts.Count == 1, "Already paid SDK mail is hidden while cleanup is retried");
        inbox.FailMark = false;
        Check(Count(await CouponList()) == 0 && inbox.Posts.Count == 0, "List retries and completes pending SDK cleanup");
        inbox.Committed = null;
        await economy.CommitAsync(Owner, new EconomyPlan("extra", "seed", "fixture", Gold: 1));
        var replay = await ClaimCoupon(first, enabled: false);
        Check(Status(replay) == "committed" && (int)replay["result"]["gold"] == 9 && (int)replay["snapshot"]["gold"] == 10,
            "Replay after SDK removal and feature shutdown returns original result and current wallet");
        Check(Status(await ClaimCoupon(new JObject { ["postId"] = "2026-12-07T02:05:00Z", ["requestId"] = first["requestId"] })) == "operation_conflict",
            "Retry ID cannot move to another coupon");

        string[] invalidDates = { "2026-12-07T02:00:00Z", "2026-12-07T02:00:01Z", "2026-12-07T02:00:02Z",
            "2026-12-07T02:00:03Z", "2026-12-07T02:00:04Z", "2026-12-07T02:00:05Z" };
        inbox.Posts.Add(Coupon(invalidDates[0], Campaign));
        inbox.Posts.Add(Coupon(invalidDates[1], Campaign, SdkItem("Diamond", 2), SdkItem("unit:1000", 1)));
        inbox.Posts.Add(Coupon(invalidDates[2], Campaign, SdkItem("Gold", 0)));
        inbox.Posts.Add(Coupon(invalidDates[3], Campaign, SdkItem("Gold", int.MaxValue), SdkItem("Gold", 1)));
        inbox.Posts.Add(Coupon(invalidDates[4], Campaign, SdkItem("Gold", 1, "RewardItems")));
        inbox.Posts.Add(Coupon(invalidDates[5], Campaign, SdkItem("Unknown", 1)));
        foreach (string id in invalidDates)
            Check(Status(await ClaimCoupon(Request(id))) == "invalid_reward" && inbox.Posts.Count == invalidDates.Length,
                "Malformed, empty, unknown, legacy or overflowing coupon attachments do not pay or consume mail");
        Check(Status(await ClaimCoupon(Request(invalidDates[0]),
                campaigns: new JObject { [Campaign] = "2026-12-07T02:01:00Z" })) == "mail_not_found"
            && (await store.ReadState(Owner)).Gold == 10, "Coupon sent before an active campaign's cutover cannot pay");
        Check(Status(await ClaimCoupon(Request("not-an-id"))) == "invalid_request", "Invalid coupon ID is rejected");
        const string duplicate = "2026-12-07T02:00:07.100Z";
        const string independent = "2026-12-07T02:00:08Z";
        inbox.Posts.Add(Coupon(duplicate, Campaign, SdkItem("Stamina", 4)));
        inbox.Posts.Add(Coupon("2026-12-07T02:00:07.1Z", Campaign, SdkItem("Stamina", 4)));
        inbox.Posts.Add(Coupon(independent, Campaign, SdkItem("Stamina", 1)));
        Check((await CouponList())["posts"].All(post => (string)post["id"] != duplicate)
            && Status(await ClaimCoupon(Request(duplicate))) == "invalid_reward", "An ambiguous SDK ID is isolated from the mailbox");
        long futureClock = Now.AddSeconds(1).ToUnixTimeSeconds();
        await economy.CommitAsync(Owner, new EconomyPlan("newer-stamina", "seed", "fixture", Entry: new StaminaEntry(-1, 30, 300, futureClock)));
        Check(Status(await ClaimCoupon(Request(independent))) == "committed"
            && (await store.ReadState(Owner)) is { Stamina: 37 } stateAfterMail && stateAfterMail.StaminaAt == futureClock,
            "Independent mail can pay without rewinding the clock from a newer stamina action");

        AdminMailPost MakeMail(string reward, string owner = Owner, long expiryOffset = 60) => new()
        {
            PostId = Guid.NewGuid().ToString("N"), Owner = owner, SentAt = Now.ToUnixTimeSeconds() - 60,
            ExpiresAt = Now.ToUnixTimeSeconds() + expiryOffset, Title = "Gift", Content = "Attachments", Rewards = reward
        };
        var valid = MakeMail("[{\"itemId\":\"Gold\",\"amount\":13},{\"itemId\":\"unit:1000\",\"amount\":1}]");
        var bad = MakeMail("[{\"itemId\":\"Diamond\",\"amount\":2},{\"itemId\":\"unit:9999\",\"amount\":1}]");
        var foreign = MakeMail("[{\"itemId\":\"Gold\",\"amount\":5}]", Other);
        var expired = MakeMail("[{\"itemId\":\"Gold\",\"amount\":5}]", expiryOffset: 0);
        var goodAfterError = MakeMail("[{\"itemId\":\"Diamond\",\"amount\":4}]");
        var rows = new[] { valid, bad, foreign, expired, goodAfterError };
        Task<JObject> ClaimAdmin(JObject request, bool enabled = true, DateTimeOffset? at = null) =>
            AdminMail.ClaimAsync(economy, Owner, request, enabled, "DEV", at ?? Now, Charts,
                id => Task.FromResult(rows.SingleOrDefault(row => row.PostId == id)));
        var pending = await AdminMail.PendingAsync(economy, Owner, Now.ToUnixTimeSeconds(), rows,
            new Lazy<HashSet<string>>(() => CharacterOwnership.KnownIds(Charts("DEV_UnitBaseStats"))));
        Check(pending.Length == 3 && pending.Single(p => (string)p["id"] == bad.PostId)["rewards"].Type == JTokenType.Null,
            "Admin list filters owner and expiry and displays invalid attachments as unavailable");
        var adminAttempt = Request(valid.PostId);
        Check(Status(await ClaimAdmin(adminAttempt, enabled: false)) == "mail_disabled", "Admin mail starts disabled");
        Check(Status(await ClaimAdmin(Request(foreign.PostId))) == "mail_not_found"
            && Status(await ClaimAdmin(Request(expired.PostId))) == "mail_expired", "Admin owner and expiry are enforced on claim");
        Check(Status(await ClaimAdmin(Request(bad.PostId))) == "invalid_reward" && (await store.ReadState(Owner)).Diamond == 3,
            "An unknown unit rejects all attachments atomically");
        Check(Status(await ClaimAdmin(Request(goodAfterError.PostId))) == "committed", "Other mail can be received after an invalid attachment");
        store.DropNextResponse = true;
        var adminResults = await Task.WhenAll(ClaimAdmin(adminAttempt), ClaimAdmin(Request(valid.PostId)));
        Check(adminResults.All(r => Status(r) == "committed")
            && (await store.ReadState(Owner)) is { Gold: 23, Diamond: 7 }
            && (int)adminResults[0]["snapshot"]["items"]["unit:1000"] == 1, "Admin wallet and unit ownership commit together once");
        Check(Status(await ClaimAdmin(adminAttempt, enabled: false, at: Now.AddHours(1))) == "committed",
            "Admin replay survives expiry and feature shutdown");
        Check(Status(await ClaimAdmin(new JObject { ["postId"] = bad.PostId, ["requestId"] = adminAttempt["requestId"] })) == "operation_conflict",
            "Admin request ID is bound to its original target");
        pending = await AdminMail.PendingAsync(economy, Owner, Now.ToUnixTimeSeconds(), rows,
            new Lazy<HashSet<string>>(() => CharacterOwnership.KnownIds(Charts("DEV_UnitBaseStats"))));
        Check(pending.Length == 1 && (string)pending[0]["id"] == bad.PostId, "Admin list reconciles the committed ledger");

        goodAfterError = MakeMail("[{\"itemId\":\"Gold\",\"amount\":2147483647}]");
        rows = new[] { goodAfterError };
        var limit = Request(goodAfterError.PostId);
        Check(Status(await ClaimAdmin(limit)) == "economy_limit"
            && !store.Operations.ContainsKey(MailRewards.Key(AdminMail.Action, Owner, goodAfterError.PostId)), "A wallet limit does not burn a mail natural key");
        await economy.CommitAsync(Owner, new EconomyPlan("spend-down", "seed", "fixture", Gold: -23));
        Check(Status(await ClaimAdmin(limit)) == "committed" && (await store.ReadState(Owner)).Gold == int.MaxValue,
            "The same mail can be retried after releasing the wallet limit");
        Console.WriteLine($"PASS {passed} coupon and admin mail checks");
    }

    private static int Count(JObject result) => ((JArray)result["posts"]).Count;
    private static string Status(JObject result) => (string)result["status"];
    private static JObject Request(string id) => new() { ["postId"] = id, ["requestId"] = Guid.NewGuid().ToString("N") };
    private static JObject Coupon(string id, string title, params JObject[] items) =>
        new() { ["inDate"] = id, ["title"] = title, ["items"] = new JArray(items) };
    private static JObject SdkItem(string id, int amount, string chart = CouponClaim.RewardChart) =>
        new() { ["item"] = new JObject { ["itemID"] = id }, ["chartName"] = chart, ["itemCount"] = amount };
    private static JObject Value(string key, int value) => new() { ["Key"] = key, ["Value"] = value };
    private static JArray Charts(string name) => name switch
    {
        CouponClaim.RewardChart => new JArray(new[] { "Gold", "Diamond", "Stamina" }.Select(id => new JObject { ["itemID"] = id })),
        "DEV_OutgameBalance" => new JArray(Value("Stamina.StageEntryCost", 5), Value("Stamina.DefaultMax", 30),
            Value("Stamina.RecoveryIntervalSeconds", 300), Value("Battle.GoldPerBoss", 1), Value("Battle.EssencePerBoss", 1)),
        "DEV_UnitBaseStats" => new JArray(new JObject { ["RecordType"] = "UpgradeCost", ["CharacterKey"] = "unit:1000",
            ["TargetLevel"] = "2", ["ItemKey"] = "Gold", ["Amount"] = "5" }),
        _ => null
    };

    private sealed class Inbox : ICouponInbox
    {
        internal readonly List<JObject> Posts = new();
        internal bool FailMark;
        internal int ListCalls;
        internal Func<bool> Committed;
        internal bool MarkedBeforeCommit;
        public JArray List()
        {
            lock (Posts) { ListCalls++; return new JArray(Posts.Select(p => p.DeepClone())); }
        }
        public bool MarkReceived(string sdkId)
        {
            lock (Posts)
            {
                if (Committed?.Invoke() == false) MarkedBeforeCommit = true;
                return !FailMark && Posts.RemoveAll(p => (string)p["inDate"] == sdkId) == 1;
            }
        }
    }
}
