using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BACKND.Database;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

[Table(DbTables.AdminMail, TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class AdminMailPost : BaseModel
{
    [PrimaryKey, Column("postid")] public string PostId { get; set; }
    [Column("owner")] public string Owner { get; set; }
    [Column("sentat")] public long SentAt { get; set; }
    [Column("expiresat")] public long ExpiresAt { get; set; }
    [Column("title")] public string Title { get; set; }
    [Column("content")] public string Content { get; set; }
    [Column("rewards")] public string Rewards { get; set; }
}

internal static class AdminMail
{
    internal const string ListAction = "mail_list";
    internal const string Action = "mail_claim";
    internal const string EnabledKey = "adminMailEnabled";
    private const int PageSize = 25;
    private const int MailboxLimit = 100;

    internal static async Task<JObject> ListAsync(Client db, EconomyService economy, string owner, bool enabled,
        string environment, DateTimeOffset now, Func<string, JArray> readChart)
    {
        if (!enabled) return EconomyService.Status("mail_disabled");
        long time = now.ToUnixTimeSeconds();
        var knownUnits = KnownUnits(environment, readChart);
        var posts = new JArray();
        // Already-claimed source rows do not use up the visible mailbox limit.
        for (int offset = 0; posts.Count < MailboxLimit; offset += PageSize)
        {
            var page = await db.From<AdminMailPost>()
                .Where(row => row.Owner == owner && row.SentAt <= time && row.ExpiresAt > time)
                .OrderByDescending(row => row.SentAt).OrderBy(row => row.PostId)
                .Skip(offset).Take(PageSize).ToList();
            var pending = await PendingAsync(economy, owner, time, page, knownUnits);
            foreach (var post in pending.Take(MailboxLimit - posts.Count)) posts.Add(post);
            if (page.Count < PageSize) break;
        }
        var result = MailRewards.ListResult(await economy.ReadStateAsync(owner), posts);
        if (knownUnits.IsValueCreated && knownUnits.Value == null) result["refreshPending"] = true;
        return result;
    }

    internal static async Task<JObject[]> PendingAsync(EconomyService economy, string owner, long now,
        IEnumerable<AdminMailPost> rows, Lazy<HashSet<string>> knownUnits)
    {
        var pending = await Task.WhenAll(rows.Where(row => Availability(row, owner, now) == null).Select(async row =>
        {
            var operation = await economy.ReadOperationAsync(MailRewards.Key(Action, owner, row.PostId));
            if (MailRewards.WasCommitted(operation, owner, Action, row.PostId)) return null;
            var rewards = ParseRewards(row, knownUnits, out string failure);
            var post = MailRewards.Describe(row.PostId, row.Title, row.Content, row.SentAt, row.ExpiresAt, rewards);
            if (failure == "catalog_unavailable") post["rewardStatus"] = failure;
            return post;
        }));
        return pending.Where(post => post != null).ToArray();
    }

    internal static async Task<JObject> ClaimAsync(EconomyService economy, string owner, JObject request, bool enabled,
        string environment, DateTimeOffset now, Func<string, JArray> readChart, Func<string, Task<AdminMailPost>> findPost)
    {
        string id = MailRewards.Text(request, "postId");
        var attempt = economy.ReadRequestId(request["requestId"]);
        if (!ValidId(id) || attempt == null)
            return EconomyService.Status(enabled ? "invalid_request" : "mail_disabled");
        string input = MailRewards.Input(id);
        var previous = await economy.ReadOperationAsync(MailRewards.Key(Action, owner, id));
        if (previous == null && !enabled) return EconomyService.Status("mail_disabled");
        string binding = await economy.BindClaimRequestAsync(owner, attempt, Action, input, register: previous != null);
        if (binding != null) return EconomyService.Status(binding);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Action, input);
        if (economy.Expired(attempt)) return EconomyService.Status("request_expired");

        var row = await findPost(id);
        if (row?.PostId != id) return EconomyService.Status("mail_not_found");
        string availability = Availability(row, owner, now.ToUnixTimeSeconds());
        if (availability != null) return EconomyService.Status(availability);
        var rewards = ParseRewards(row, KnownUnits(environment, readChart), out string failure);
        return rewards == null ? EconomyService.Status(failure)
            : await rewards.CommitAsync(economy, owner, Action, id, attempt, environment, now, readChart);
    }

    private static bool ValidId(string id) => Guid.TryParseExact(id, "N", out var guid) && guid != Guid.Empty
        && guid.ToString("N") == id;

    private static string Availability(AdminMailPost post, string owner, long now)
    {
        if (post.Owner != owner || !ValidId(post.PostId) || post.SentAt <= 0 || post.SentAt > now
            || post.ExpiresAt <= post.SentAt) return "mail_not_found";
        return post.ExpiresAt <= now ? "mail_expired" : null;
    }

    private static Lazy<HashSet<string>> KnownUnits(string environment, Func<string, JArray> readChart) =>
        new(() =>
        {
            var rows = readChart(CharacterUpgrade.ChartName(environment));
            return rows == null ? null : CharacterOwnership.KnownIds(rows);
        });

    private static MailRewards ParseRewards(AdminMailPost post, Lazy<HashSet<string>> knownUnits, out string failure)
    {
        failure = "invalid_reward";
        MailRewards rewards;
        try { rewards = MailRewards.Parse(JArray.Parse(post.Rewards ?? "[]"), allowUnits: true); }
        catch (JsonException) { return null; }
        if (rewards == null || rewards.Units.Count == 0) return rewards;
        if (knownUnits.Value == null) { failure = "catalog_unavailable"; return null; }
        return rewards.Units.IsSubsetOf(knownUnits.Value) ? rewards : null;
    }
}
