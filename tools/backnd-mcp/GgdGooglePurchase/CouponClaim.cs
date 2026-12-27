using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BackEnd;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal interface ICouponInbox
{
    JArray List();
    bool MarkReceived(string sdkId);
}

internal sealed class BackndCouponInbox : ICouponInbox
{
    public JArray List()
    {
        var response = Backend.UPost.GetPostList(PostType.Coupon, 100);
        if (!response.IsSuccess()) return null;
        using var reader = new JsonTextReader(new StringReader(response.GetReturnValuetoJSON().ToJson()))
        {
            DateParseHandling = DateParseHandling.None
        };
        return JObject.Load(reader)["postList"] as JArray;
    }

    public bool MarkReceived(string sdkId) => Backend.UPost.ReceivePostItem(PostType.Coupon, sdkId).IsSuccess();
}

internal static class CouponClaim
{
    internal const string ListAction = "coupon_list";
    internal const string Action = "coupon_claim";
    internal const string EnabledKey = "couponClaimEnabled";
    internal const string CampaignsKey = "couponCampaigns";
    internal const string RewardChart = "COMMON_RewardItems";
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'";
    private const int CleanupPerList = 3;

    private sealed record CouponPost(string Id, string SdkId, DateTimeOffset SentAt, string Title, JArray Items);

    internal static async Task<JObject> ListAsync(EconomyService economy, string owner, bool enabled, string environment,
        JToken campaigns, DateTimeOffset now, Func<string, JArray> readChart, ICouponInbox inbox)
    {
        if (!enabled) return EconomyService.Status("coupon_disabled");
        var allowed = ReadCampaigns(environment, campaigns);
        if (allowed == null) return EconomyService.Status("coupon_not_configured");
        var catalog = ReadCatalog(readChart(RewardChart));
        if (catalog == null) return EconomyService.Status("catalog_unavailable");
        var rows = ReadInbox(inbox, out _);
        if (rows == null) return EconomyService.Status("retry");

        var eligible = rows.Where(post => post.Title.StartsWith(environment + "_", StringComparison.Ordinal)).ToArray();
        var posts = new JArray();
        int cleanupAttempts = 0;
        bool cleanupPending = false;
        foreach (var group in eligible.Chunk(10))
        {
            var operations = await Task.WhenAll(group.Select(post => economy.ReadOperationAsync(MailRewards.Key(Action, owner, post.Id))));
            for (int i = 0; i < group.Length; i++)
            {
                var post = group[i];
                if (MailRewards.WasCommitted(operations[i], owner, Action, post.Id))
                {
                    if (cleanupAttempts++ >= CleanupPerList || !TryMarkReceived(inbox, post.SdkId)) cleanupPending = true;
                    continue;
                }
                if (IsAllowed(post, allowed, now))
                    posts.Add(MailRewards.Describe(post.SdkId, post.Title, "", post.SentAt.ToUnixTimeSeconds(), 0,
                        ParseRewards(post.Items, catalog)));
            }
        }
        var result = MailRewards.ListResult(await economy.ReadStateAsync(owner), posts);
        if (cleanupPending) result["cleanupPending"] = true;
        return result;
    }

    internal static async Task<JObject> ClaimAsync(EconomyService economy, string owner, JObject request, bool enabled,
        string environment, JToken campaigns, DateTimeOffset now, Func<string, JArray> readChart, ICouponInbox inbox)
    {
        string id = CanonicalId(MailRewards.Text(request, "postId"), out _);
        var attempt = economy.ReadRequestId(request["requestId"]);
        if (id == null || attempt == null)
            return EconomyService.Status(enabled ? "invalid_request" : "coupon_disabled");
        string input = MailRewards.Input(id);
        var previous = await economy.ReadOperationAsync(MailRewards.Key(Action, owner, id));
        if (previous == null && !enabled) return EconomyService.Status("coupon_disabled");
        string binding = await economy.BindClaimRequestAsync(owner, attempt, Action, input, register: previous != null);
        if (binding != null) return EconomyService.Status(binding);
        if (previous != null)
        {
            var replay = await economy.ReplayAsync(previous, owner, Action, input);
            if (enabled && (string)replay["status"] == "committed")
            {
                var rows = ReadInbox(inbox, out var ambiguous);
                var pending = rows?.SingleOrDefault(post => post.Id == id);
                if (rows == null || ambiguous.Contains(id) || (pending != null && !TryMarkReceived(inbox, pending.SdkId)))
                    replay["cleanupPending"] = true;
            }
            return replay;
        }
        if (economy.Expired(attempt)) return EconomyService.Status("request_expired");

        var allowed = ReadCampaigns(environment, campaigns);
        if (allowed == null) return EconomyService.Status("coupon_not_configured");
        var available = ReadInbox(inbox, out var duplicateIds);
        if (available == null) return EconomyService.Status("retry");
        if (duplicateIds.Contains(id)) return EconomyService.Status("invalid_reward");
        var row = available.SingleOrDefault(post => post.Id == id && IsAllowed(post, allowed, now));
        if (row == null)
        {
            // Another device may have committed and removed the SDK mail since our first ledger read.
            previous = await economy.ReadOperationAsync(MailRewards.Key(Action, owner, id));
            if (previous == null) return EconomyService.Status("mail_not_found");
            binding = await economy.BindClaimRequestAsync(owner, attempt, Action, input);
            return binding == null ? await economy.ReplayAsync(previous, owner, Action, input) : EconomyService.Status(binding);
        }

        var catalog = ReadCatalog(readChart(RewardChart));
        if (catalog == null) return EconomyService.Status("catalog_unavailable");
        var rewards = ParseRewards(row.Items, catalog);
        if (rewards == null) return EconomyService.Status("invalid_reward");
        var result = await rewards.CommitAsync(economy, owner, Action, id, attempt, environment, now, readChart);

        // BACKND removes the mail when this succeeds. The payout and its ledger must already be durable.
        if ((string)result["status"] == "committed" && !TryMarkReceived(inbox, row.SdkId)) result["cleanupPending"] = true;
        return result;
    }

    private static CouponPost[] ReadInbox(ICouponInbox inbox, out HashSet<string> ambiguous)
    {
        ambiguous = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var list = inbox.List();
            if (list == null) return null;
            var posts = new List<CouponPost>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in list)
            {
                if (node is not JObject row) continue;
                string sdkId = MailRewards.Text(row, "inDate");
                string id = CanonicalId(sdkId, out var sentAt);
                if (id == null) continue;
                if (!ids.Add(id)) ambiguous.Add(id);
                string title = MailRewards.Text(row, "title");
                if (title != null) posts.Add(new CouponPost(id, sdkId, sentAt, title, row["items"] as JArray));
            }
            // An ambiguous SDK identity cannot be granted or removed. Keep the remaining inbox usable.
            var ambiguousIds = ambiguous;
            posts.RemoveAll(post => ambiguousIds.Contains(post.Id));
            return posts.ToArray();
        }
        catch (Exception) { return null; } // Failed SDK reads must not prevent a committed claim from replaying.
    }

    private static bool TryMarkReceived(ICouponInbox inbox, string sdkId)
    {
        try { return inbox.MarkReceived(sdkId); }
        catch (Exception) { return false; } // Retried from the committed ledger on the next list or claim.
    }

    private static bool IsAllowed(CouponPost post, Dictionary<string, DateTimeOffset> campaigns, DateTimeOffset now) =>
        campaigns.TryGetValue(post.Title, out var start) && post.SentAt >= start && post.SentAt <= now;

    private static Dictionary<string, DateTimeOffset> ReadCampaigns(string environment, JToken config)
    {
        if (config is not JObject rows || !rows.HasValues) return null;
        var allowed = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        string prefix = environment + "_";
        foreach (var row in rows.Properties())
        {
            if (!row.Name.StartsWith(prefix, StringComparison.Ordinal) || row.Name.Length == prefix.Length
                || row.Value.Type != JTokenType.String || CanonicalId((string)row.Value, out var start) == null) return null;
            allowed.Add(row.Name, start);
        }
        return allowed;
    }

    private static string CanonicalId(string text, out DateTimeOffset time) =>
        DateTimeOffset.TryParseExact(text, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time)
            ? time.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture) : null;

    private static HashSet<string> ReadCatalog(JArray rows)
    {
        if (rows is not { Count: > 0 }) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in rows)
        {
            if (node is not JObject row) return null;
            string id = MailRewards.Text(row, "itemID");
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) return null;
        }
        return ids;
    }

    private static MailRewards ParseRewards(JArray items, HashSet<string> catalog)
    {
        if (items is not { Count: > 0 and <= 10 }) return null;
        var rewards = new JArray();
        foreach (var node in items)
        {
            if (node is not JObject entry || MailRewards.Text(entry, "chartName") != RewardChart
                || entry["item"] is not JObject item) return null;
            string id = MailRewards.Text(item, "itemID");
            if (!MailRewards.IsCurrency(id) || !catalog.Contains(id) || !MailRewards.ReadAmount(entry["itemCount"], out int amount)) return null;
            rewards.Add(new JObject { ["itemId"] = id, ["amount"] = amount });
        }
        return MailRewards.Parse(rewards, allowUnits: false);
    }
}
