using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// 확정된 지급·차감 내역을 뒤끝 게임 로그로 남긴다(콘솔 로그에서 유저별 조회). 중복 방지는 economyoperation 원장이 하고, 로그는 판정에 쓰지 않는다.
internal static class EconomyLog
{
    internal const string LogType = "EconomyTransaction";
    internal const int RetentionDays = 30; // 비용 규칙 R10: 보관 기간을 지정하지 않으면 90일

    /// <summary>확정 전후 차이. 재화·아이템·강화 변화가 없거나 출격 스태미나만 쓴 커밋은 null(로그 쓰기 절약).</summary>
    internal static JObject Describe(EconomyState before, EconomyState after, EconomyPlan plan, EconomyOperation operation)
    {
        var changes = new JObject();
        Add(changes, "gold", (long)after.Gold - (before?.Gold ?? 0));
        Add(changes, "diamond", (long)after.Diamond - (before?.Diamond ?? 0));
        Add(changes, "essence", (long)after.Essence - (before?.Essence ?? 0));
        Add(changes, "removeAds", (after.RemoveAds ? 1 : 0) - (before?.RemoveAds == true ? 1 : 0));
        AddDifferences(changes, "", Parse(before?.Items), Parse(after.Items));
        AddDifferences(changes, "upgrade/", Parse(before?.Characters), Parse(after.Characters));
        AddDifferences(changes, "research/", ResearchUpgrade.ReadUpgrades(before?.Upgrades).Trees, ResearchUpgrade.ReadUpgrades(after.Upgrades).Trees);
        // 잔량 차이에는 자연 회복이 섞이므로 이 커밋이 준 양과 쓴 양만 적는다.
        long stamina = (long)plan.Stamina - (plan.Entry?.Cost ?? 0);
        if (changes.Count == 0 && stamina <= 0) return null;
        Add(changes, "stamina", stamina);

        var log = new JObject
        {
            ["action"] = operation.Action, ["operationId"] = operation.Key, ["revision"] = after.Revision, ["changes"] = changes,
            ["balance"] = new JObject { ["gold"] = after.Gold, ["diamond"] = after.Diamond, ["essence"] = after.Essence, ["stamina"] = after.Stamina }
        };
        if (plan.Purchase?.ProductId is { Length: > 0 } product) log["product"] = product;
        // 전투 정산은 앱 보고 진행량에 기대므로 정산 결과(진행량·보고값·경과 초)를 함께 남겨 부정 조사에 쓴다.
        if (operation.Action == BattleRun.Settle) log["result"] = JObject.Parse(string.IsNullOrEmpty(operation.Result) ? "{}" : operation.Result);
        return log;
    }

    /// <summary>요청 하나의 내역을 로그 한 줄로 묶는다. 묶음 소비(최대 30건)마다 로그를 따로 보내면 앱의 응답 대기 시간을 넘긴다.</summary>
    internal static (string Actions, int Count, string Transactions) Combine(IReadOnlyCollection<JObject> entries) =>
        (string.Join(",", entries.Select(entry => (string)entry["action"]).Distinct()), entries.Count,
            new JArray(entries).ToString(Formatting.None));

    private static JObject Parse(string json) => JObject.Parse(string.IsNullOrEmpty(json) ? "{}" : json);

    private static void Add(JObject changes, string key, long amount)
    {
        if (amount != 0) changes[key] = amount;
    }

    // 정수 값만 비교한다. 강화 상태처럼 한 단계 안쪽에 있는 값은 "키.필드"로 적는다.
    private static void AddDifferences(JObject changes, string prefix, JObject before, JObject after)
    {
        foreach (string key in before.Properties().Concat(after.Properties()).Select(p => p.Name).Distinct())
        {
            if (before[key] is JObject || after[key] is JObject)
                AddDifferences(changes, prefix + key + ".", before[key] as JObject ?? new JObject(), after[key] as JObject ?? new JObject());
            else Add(changes, prefix + key, Integer(after[key]) - Integer(before[key]));
        }
    }

    private static long Integer(JToken value) => value is JValue { Type: JTokenType.Integer } number ? (long)number : 0;
}
