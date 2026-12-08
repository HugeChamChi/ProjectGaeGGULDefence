using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal sealed record MailRewards(int Gold, int Diamond, int Stamina, HashSet<string> Units)
{
    internal static bool IsCurrency(string id) => id is "Gold" or "Diamond" or "Stamina";

    internal static bool ReadAmount(JToken value, out int amount)
    {
        amount = 0;
        return value?.Type is JTokenType.Integer or JTokenType.String
            && int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out amount) && amount > 0;
    }

    internal static MailRewards Parse(JArray rows, bool allowUnits)
    {
        if (rows is not { Count: > 0 and <= 10 }) return null;
        var amounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var units = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in rows)
        {
            if (node is not JObject row || row["itemId"]?.Type != JTokenType.String
                || !ReadAmount(row["amount"], out int amount)) return null;
            string id = (string)row["itemId"];
            if (IsCurrency(id))
            {
                long total = (long)amounts.GetValueOrDefault(id) + amount;
                if (total > int.MaxValue) return null;
                amounts[id] = (int)total;
            }
            else if (!allowUnits || amount != 1 || !id.StartsWith("unit:", StringComparison.Ordinal)
                || !CharacterOwnership.IsGrantKey(id) || !units.Add(id)) return null;
        }
        return new MailRewards(amounts.GetValueOrDefault("Gold"), amounts.GetValueOrDefault("Diamond"),
            amounts.GetValueOrDefault("Stamina"), units);
    }

    internal JObject Json() => new()
    {
        ["gold"] = Gold, ["diamond"] = Diamond, ["stamina"] = Stamina,
        ["units"] = new JArray(Units.OrderBy(id => id, StringComparer.Ordinal))
    };

    internal async Task<JObject> CommitAsync(EconomyService economy, string owner, string action, string id,
        Guid attempt, string environment, DateTimeOffset now, Func<string, JArray> readChart)
    {
        StaminaEntry staminaGrant = null;
        if (Stamina > 0)
        {
            var settings = BattleRun.ReadSettings(readChart(BattleRun.OutgameChart(environment)), now.ToUnixTimeSeconds());
            if (settings == null) return EconomyService.Status("catalog_unavailable");
            staminaGrant = settings.Entry with { Cost = -Stamina };
        }
        string binding = await economy.BindClaimRequestAsync(owner, attempt, action, Input(id));
        if (binding != null) return EconomyService.Status(binding);
        return await economy.CommitAsync(owner, new EconomyPlan(Key(action, owner, id), action, Input(id),
            Diamond: Diamond, Gold: Gold, Entry: staminaGrant, Ownership: Units.Count == 0 ? null : Units,
            Result: Json().ToString(Formatting.None), RetryableRejection: true));
    }

    internal static string Key(string action, string owner, string id) => EconomyService.HashParts(action, owner, id);
    internal static string Input(string id) => EconomyService.HashParts(id);
    internal static bool RetryId(JObject request, out Guid attempt) =>
        Guid.TryParseExact(Text(request, "requestId"), "N", out attempt) && attempt != Guid.Empty;
    internal static string Text(JObject row, string key) => row?[key]?.Type == JTokenType.String ? (string)row[key] : null;
    internal static bool Enabled(JObject runtime, string key) => runtime[key]?.Type == JTokenType.Boolean && (bool)runtime[key];

    internal static bool WasCommitted(EconomyOperation operation, string owner, string action, string id) =>
        operation?.Outcome == "committed" && operation.Owner == owner && operation.Action == action && operation.InputHash == Input(id);

    internal static JObject Describe(string id, string title, string content, long sentAt, long expiresAt, MailRewards rewards) => new()
    {
        ["id"] = id, ["title"] = title, ["content"] = content, ["sentAt"] = sentAt, ["expiresAt"] = expiresAt,
        ["rewards"] = rewards?.Json()
    };

    internal static JObject ListResult(EconomyState state, JArray posts) => state == null
        ? EconomyService.Status("account_not_ready")
        : new JObject { ["status"] = "ready", ["posts"] = posts, ["snapshot"] = state.Snapshot() };
}
