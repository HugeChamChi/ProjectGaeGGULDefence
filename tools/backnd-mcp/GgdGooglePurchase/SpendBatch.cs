using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal static class SpendBatch
{
    internal const string Action = "spend_batch";
    internal const int MaxItems = 30;

    private sealed record Call(EconomyService Economy, string Owner, string Environment, DateTimeOffset Now, Func<string, JArray> ReadChart,
        Func<string, bool, Dictionary<int, ShopExchange.Offer>> ReadOffers, AttendanceReward[] AttendanceRewards, JObject Runtime);

    // 묶음으로 받는 행동과 처리기. 새 행동은 여기 한 줄만 더하면 앱에 알리는 목록(Actions)에도 들어간다.
    // 처리기는 항목 형식을 검사하고 그 행동의 검증 함수를 부른다. 형식이 틀리면 null.
    // 우편·쿠폰(즉시 확정)과 전투 정산·강화(별도 대기열)는 넣지 않는다.
    private static readonly Dictionary<string, Func<Call, JObject, Task<JObject>>> Handlers = new(StringComparer.Ordinal)
    {
        ["buy_exchange"] = (call, item) => Buy(call, item, daily: false),
        ["buy_daily"] = (call, item) => Buy(call, item, daily: true),
        [Attendance.Claim] = (call, item) => IsText(item, "requestId") && IsText(item, "day")
            ? Attendance.ClaimAsync(call.Economy, call.Owner, item, call.Now, call.AttendanceRewards, (string)item["day"]) : null,
        [RoundReward.Claim] = (call, item) => IsText(item, "requestId")
            ? RoundReward.ClaimAsync(call.Economy, call.Owner, item, call.Environment, call.Runtime, call.ReadChart) : null,
        [MissionClaim.Action] = (call, item) =>
            MissionClaim.ClaimAsync(call.Economy, call.Owner, item, call.Now, call.Runtime, call.Environment, call.ReadChart),
        [BattleRun.Refill] = (call, item) => IsText(item, "requestId")
            && TryQuote(item, "expectedCost", out int? cost) && TryQuote(item, "expectedAmount", out int? amount)
            ? BattleRun.RefillAsync(call.Economy, call.Owner, item, call.Environment, call.Now, call.ReadChart, cost, amount) : null,
        [BattleRun.Entry] = (call, item) => IsText(item, "runId") && TryQuote(item, "expectedCost", out int? cost)
            ? BattleRun.ReserveAsync(call.Economy, call.Owner, item, call.Environment, call.Now, call.ReadChart, cost, replayFinished: true) : null,
    };
    internal static readonly string[] Actions = Handlers.Keys.ToArray();

    internal static async Task<JObject> ApplyAsync(EconomyService economy, string owner, JObject request, string environment,
        DateTimeOffset now, Func<string, JArray> readChart,
        Func<string, bool, Dictionary<int, ShopExchange.Offer>> readOffers = null, AttendanceReward[] attendanceRewards = null,
        JObject runtime = null)
    {
        var items = ReadItems(request["items"]);
        if (items == null || items.Count is < 1 or > MaxItems) return EconomyService.Status("invalid_request");

        var call = new Call(economy, owner, environment, now, readChart, readOffers, attendanceRewards, runtime);
        JObject snapshot = null;
        for (int index = 0; index < items.Count; index++)
        {
            var result = await ApplyItemAsync(call, items[index] as JObject);
            string status = (string)result?["status"];
            if (status == "committed")
            {
                snapshot = result["snapshot"] as JObject;
                if (snapshot == null) return EconomyService.Status("retry");
                continue;
            }
            if (IsUnconfirmed(status)) return EconomyService.Status("retry");

            var current = await economy.ReadStateAsync(owner);
            return new JObject { ["status"] = "rejected", ["index"] = index, ["reason"] = status, ["snapshot"] = current?.Snapshot() };
        }
        return new JObject { ["status"] = "committed", ["snapshot"] = snapshot };
    }

    // 앱의 EconomyRetryGate.IsUnconfirmed와 같다. 그 밖의 답은 다시 보내도 같으므로 사유를 적어 최종 거절로 끝낸다.
    internal static bool IsUnconfirmed(string status) =>
        string.IsNullOrEmpty(status) || status is "retry" or "catalog_unavailable" or "account_not_ready" or "account_required";

    private static JArray ReadItems(JToken value)
    {
        if (value is JArray items) return items;
        // The Unity SDK sends arrays in a JSON string in Param.
        if (value?.Type != JTokenType.String || ((string)value).Length > MaxItems * 512) return null;
        try { return JArray.Parse((string)value); }
        catch (JsonException) { return null; }
    }

    private static Task<JObject> ApplyItemAsync(Call call, JObject item) =>
        (IsText(item, "operation") && Handlers.TryGetValue((string)item["operation"], out var handler) ? handler(call, item) : null)
        ?? Task.FromResult(EconomyService.Status("invalid_request"));

    private static Task<JObject> Buy(Call call, JObject item, bool daily) =>
        item["offerId"] is JValue { Type: JTokenType.Integer, Value: long } && IsText(item, "requestId") && (!daily || IsText(item, "day"))
            ? ShopExchange.BuyAsync(call.Economy, call.Owner, item, daily, call.Environment, call.ReadOffers) : null;

    private static bool IsText(JObject item, string key) => item?[key]?.Type == JTokenType.String;

    private static bool TryQuote(JObject item, string key, out int? value)
    {
        value = null;
        if (item[key] == null) return true; // Pending requests created by the previous client have no quote.
        if (item[key] is not JValue { Type: JTokenType.Integer } integer
            || !int.TryParse(integer.ToString(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int number))
            return false;
        value = (int)number;
        return true;
    }
}
