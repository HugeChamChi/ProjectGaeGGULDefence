using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal static class SpendBatch
{
    internal const string Action = "spend_batch";
    internal const int MaxItems = 30;
    // 묶음으로 받는 행동. 우편·쿠폰(즉시 확정)과 전투 정산·강화(별도 대기열)는 넣지 않는다.
    internal static readonly string[] Actions =
    {
        "buy_exchange", "buy_daily", Attendance.Claim, BattleRun.Refill, BattleRun.Entry, RoundReward.Claim, MissionClaim.Action
    };

    internal static async Task<JObject> ApplyAsync(EconomyService economy, string owner, JObject request, string environment,
        DateTimeOffset now, Func<string, JArray> readChart,
        Func<string, bool, Dictionary<int, ShopExchange.Offer>> readOffers = null, AttendanceReward[] attendanceRewards = null,
        JObject runtime = null)
    {
        var items = ReadItems(request["items"]);
        if (items == null || items.Count is < 1 or > MaxItems) return EconomyService.Status("invalid_request");

        JObject snapshot = null;
        for (int index = 0; index < items.Count; index++)
        {
            var result = await ApplyItemAsync(economy, owner, items[index] as JObject, environment, now, readChart, readOffers,
                attendanceRewards, runtime);
            string status = (string)result?["status"];
            if (status == "committed")
            {
                snapshot = result["snapshot"] as JObject;
                if (snapshot == null) return EconomyService.Status("retry");
                continue;
            }
            if (status is not ("invalid_request" or "operation_conflict" or "offer_changed" or "insufficient_balance"
                or "insufficient_stamina" or "purchase_limit" or "economy_limit" or "inventory_limit"
                or "purchase_history_limit" or "run_finished" or "attendance_not_available" or "attendance_not_configured"
                or "round_not_reached" or "reward_not_found" or "round_reward_not_configured"
                or "mission_not_complete" or "mission_not_found" or "mission_not_supported" or "mission_not_configured" or "mission_period_closed"))
                return EconomyService.Status("retry");

            var current = await economy.ReadStateAsync(owner);
            return new JObject { ["status"] = "rejected", ["index"] = index, ["reason"] = status, ["snapshot"] = current?.Snapshot() };
        }
        return new JObject { ["status"] = "committed", ["snapshot"] = snapshot };
    }

    private static JArray ReadItems(JToken value)
    {
        if (value is JArray items) return items;
        // The Unity SDK sends arrays in a JSON string in Param.
        if (value?.Type != JTokenType.String || ((string)value).Length > MaxItems * 512) return null;
        try { return JArray.Parse((string)value); }
        catch (JsonException) { return null; }
    }

    private static Task<JObject> ApplyItemAsync(EconomyService economy, string owner, JObject item, string environment,
        DateTimeOffset now, Func<string, JArray> readChart,
        Func<string, bool, Dictionary<int, ShopExchange.Offer>> readOffers, AttendanceReward[] attendanceRewards, JObject runtime)
    {
        string operation = item?["operation"]?.Type == JTokenType.String ? (string)item["operation"] : null;
        if (operation is "buy_exchange" or "buy_daily"
            && item["offerId"] is JValue { Type: JTokenType.Integer, Value: long }
            && item["requestId"]?.Type == JTokenType.String
            && (operation == "buy_exchange" || item["day"]?.Type == JTokenType.String))
            return ShopExchange.BuyAsync(economy, owner, item, operation == "buy_daily", environment, readOffers);
        if (operation == Attendance.Claim && item["requestId"]?.Type == JTokenType.String && item["day"]?.Type == JTokenType.String)
            return Attendance.ClaimAsync(economy, owner, item, now, attendanceRewards, (string)item["day"]);
        if (operation == RoundReward.Claim && item["requestId"]?.Type == JTokenType.String)
            return RoundReward.ClaimAsync(economy, owner, item, environment, runtime, readChart);
        if (operation == MissionClaim.Action)
            return MissionClaim.ClaimAsync(economy, owner, item, now, runtime, environment, readChart);
        if (operation == BattleRun.Refill && item["requestId"]?.Type == JTokenType.String
            && TryQuote(item, "expectedCost", out int? refillCost) && TryQuote(item, "expectedAmount", out int? refillAmount))
            return BattleRun.RefillAsync(economy, owner, item, environment, now, readChart, refillCost, refillAmount);
        if (operation == BattleRun.Entry && item["runId"]?.Type == JTokenType.String && TryQuote(item, "expectedCost", out int? entryCost))
            return BattleRun.ReserveAsync(economy, owner, item, environment, now, readChart, entryCost, replayFinished: true);
        return Task.FromResult(EconomyService.Status("invalid_request"));
    }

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
