using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal sealed record CharacterPrice(string Currency, int Amount);

// 캐릭터 한 단계 강화. 클라이언트는 캐릭터 ID와 목표 레벨만 보내고, 비용·최대 레벨·보유 여부는 서버가 판정한다.
internal sealed record CharacterLevelUp(string Id, int TargetLevel, int MaxLevel, CharacterPrice Price);

internal static class CharacterUpgrade
{
    internal const string Action = "character_upgrade";
    private const int DefaultMaxLevel = 20; // DeckUpgradeProgress.MaxLevel

    internal static string ChartName(string environment) => environment == "LIVE" ? "LIVE_UnitBaseStats" : "DEV_UnitBaseStats";

    internal static async Task<JObject> ApplyAsync(EconomyService economy, string owner, JObject request, string environment,
        Func<string, JArray> readChart)
    {
        string id = (string)request["characterId"];
        if (!IsCharacterId(id) || request["targetLevel"]?.Type != JTokenType.Integer
            || (long?)request["targetLevel"] is not (>= 2 and <= 1000)) return EconomyService.Status("invalid_request");
        int target = (int)request["targetLevel"];
        // 같은 캐릭터·같은 목표 레벨은 한 번만 확정되는 자연키라 재시도는 이전 결과를 돌려준다.
        string key = EconomyService.HashParts(Action, owner, id, target.ToString(CultureInfo.InvariantCulture));
        string input = EconomyService.HashParts(id, target.ToString(CultureInfo.InvariantCulture));
        var previous = await economy.ReadOperationAsync(key);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Action, input);

        var prices = ParsePrices(readChart(ChartName(environment)));
        int? max = ReadMaxLevel(readChart(BattleRun.OutgameChart(environment)));
        if (prices == null || max == null) return EconomyService.Status("catalog_unavailable");
        if (!prices.TryGetValue(id + "/" + target, out var price)) return EconomyService.Status("upgrade_rejected");
        return await economy.CommitAsync(owner, new EconomyPlan(key, Action, input,
            CharacterLevel: new CharacterLevelUp(id, target, max.Value, price)));
    }

    // 계정 캐릭터 ID: unit:1000, chief:0 (UnitBalanceSnapshot 비용 행과 같은 형식).
    internal static bool IsCharacterId(string id)
    {
        if (id == null || id.Length > 32) return false;
        int separator = id.IndexOf(':');
        return separator > 0 && id[..separator] is "unit" or "chief"
            && int.TryParse(id.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            && number >= 0 && id[(separator + 1)..] == number.ToString(CultureInfo.InvariantCulture);
    }

    // 보유·현재 레벨·잔액을 커밋 시점 상태로 다시 확인한다. 성공하면 null.
    internal static string Apply(EconomyState state, CharacterLevelUp change)
    {
        if (!IsOwned(state, change.Id)) return "character_not_owned";
        // characters: {"unit:1000":{"level":3}}. 캐릭터마다 객체라 필드를 더해도 열·이관이 필요 없다.
        // 없는 필드는 기본값으로 읽고, 여기서 건드리지 않는 필드는 그대로 둔다.
        JObject characters;
        try { characters = JObject.Parse(string.IsNullOrEmpty(state.Characters) ? "{}" : state.Characters); }
        catch (JsonException) { return "character_state_invalid"; }
        if (characters[change.Id] is { } existing && existing.Type != JTokenType.Object) return "character_state_invalid";
        var entry = characters[change.Id] as JObject ?? new JObject();
        int current = entry["level"] is JValue { Type: JTokenType.Integer } value ? (int)Math.Max(1, (long)value) : 1;
        if (change.TargetLevel != current + 1 || change.TargetLevel > change.MaxLevel) return "upgrade_rejected";
        switch (change.Price.Currency)
        {
            case "Gold": if (state.Gold < change.Price.Amount) return "insufficient_balance"; state.Gold -= change.Price.Amount; break;
            case "Diamond": if (state.Diamond < change.Price.Amount) return "insufficient_balance"; state.Diamond -= change.Price.Amount; break;
            case "UpgradeTokenA": if (state.Essence < change.Price.Amount) return "insufficient_balance"; state.Essence -= change.Price.Amount; break;
            default: return "catalog_unavailable";
        }
        entry["level"] = change.TargetLevel;
        characters[change.Id] = entry;
        string json = characters.ToString(Formatting.None);
        if (Encoding.UTF8.GetByteCount(json) > EconomyService.StringColumnByteLimit) return "upgrade_limit";
        state.Characters = json;
        return null;
    }

    // 기본 족장(chief:0)은 항상 보유한다. 나머지는 items의 보유권.
    private static bool IsOwned(EconomyState state, string id)
    {
        if (id == "chief:0") return true;
        try { return JObject.Parse(string.IsNullOrEmpty(state.Items) ? "{}" : state.Items)[id] is JValue { Type: JTokenType.Integer } v && (long)v > 0; }
        catch (JsonException) { return false; }
    }

    internal static int? ReadMaxLevel(JArray rows)
    {
        if (rows == null) return null;
        foreach (var row in rows.OfType<JObject>())
        {
            if (((string)row["Key"])?.Trim() != "DeckUpgrade.MaxLevel") continue;
            string text = row["Value"] is JValue value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture)?.Trim() : null;
            // 잘못된 값은 클라이언트 OutgameBalance.Integer와 같이 앱 기본값으로 본다.
            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal level)
                && level is >= 1 and <= 1000 && level == decimal.Truncate(level) ? (int)level : DefaultMaxLevel;
        }
        return DefaultMaxLevel; // 키가 없으면 클라이언트와 같이 앱 기본값
    }

    // DEV_/LIVE_UnitBaseStats: 분할 Payload 행 또는 읽기용 행(RecordType=UpgradeCost). 클라이언트 ChartSnapshotPayload와 같은 규칙.
    internal static Dictionary<string, CharacterPrice> ParsePrices(JArray rows)
    {
        if (rows == null || rows.Count is 0 or > 4096 || rows.Any(r => r is not JObject)) return null;
        var prices = new Dictionary<string, CharacterPrice>(StringComparer.Ordinal);
        bool Add(string id, string level, string item, string amount)
        {
            if (!IsCharacterId(id) || !int.TryParse(level, NumberStyles.Integer, CultureInfo.InvariantCulture, out int target) || target < 2
                || !int.TryParse(amount, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cost) || cost <= 0
                || item is not ("Gold" or "Diamond" or "UpgradeTokenA")) return false;
            return prices.TryAdd(id + "/" + target, new CharacterPrice(item, cost));
        }
        static string Cell(JToken row, string name) => row[name] is JValue value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture) : null;

        if (rows[0]["Payload"] == null)
        {
            foreach (var row in rows)
                if (Cell(row, "RecordType") == "UpgradeCost"
                    && !Add(Cell(row, "CharacterKey"), Cell(row, "TargetLevel"), Cell(row, "ItemKey"), Cell(row, "Amount"))) return null;
            return prices.Count > 0 ? prices : null;
        }
        string json = DecodePayload(rows);
        if (json == null) return null;
        try
        {
            if (JObject.Parse(json)["UpgradeCosts"] is not JArray costs) return null;
            foreach (var cost in costs)
                if (!Add(Cell(cost, "Id"), Cell(cost, "TargetLevel"), Cell(cost, "ItemId"), Cell(cost, "Amount"))) return null;
        }
        catch (JsonException) { return null; }
        return prices.Count > 0 ? prices : null;
    }

    private static string DecodePayload(JArray rows)
    {
        var parts = new string[rows.Count];
        string release = null, digest = null, encoding = null;
        foreach (var row in rows)
        {
            string Cell(string name) => row[name] is JValue value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture) : null;
            string format = Cell("Encoding") ?? "Base64";
            if (Cell("SchemaVersion") != "1" || Cell("PartCount") != rows.Count.ToString(CultureInfo.InvariantCulture)
                || format is not ("Base64" or "Json") || (encoding != null && encoding != format)) return null;
            string key = Cell("ReleaseKey"), hash = Cell("Sha256");
            if (string.IsNullOrWhiteSpace(key) || (release != null && release != key) || (digest != null && digest != hash)) return null;
            encoding = format; release = key; digest = hash;
            if (!int.TryParse(Cell("PartIndex"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
                || index < 0 || index >= parts.Length || parts[index] != null) return null;
            parts[index] = Cell("Payload");
            if (string.IsNullOrEmpty(parts[index]) || parts[index].Length > 2000) return null;
        }
        try
        {
            byte[] bytes = encoding == "Json" ? new UTF8Encoding(false, true).GetBytes(string.Concat(parts)) : Convert.FromBase64String(string.Concat(parts));
            string actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return actual == digest ? new UTF8Encoding(false, true).GetString(bytes) : null;
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException) { return null; }
    }
}
