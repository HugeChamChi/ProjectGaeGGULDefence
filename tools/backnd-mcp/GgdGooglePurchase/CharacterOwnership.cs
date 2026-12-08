using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// 유닛·족장 보유권(items의 unit:<id>, chief:<id>)은 0/1이다. 지급은 덧셈이 아니라 보유 표시라 이미 있으면 그대로 둔다.
// 지급 출처(계정 개설·우편·상점)는 EconomyPlan.Ownership에 키를 넣어 같은 커밋에서 적용한다.
internal static class CharacterOwnership
{
    // 시작 소지: 드론 덱(Dron_Party) 유닛 5종의 normal ID(델탕·젤탕·감망·베탕·디시그망). 튜토리얼은 자체 파티라 로비에서 처음 보인다.
    // 족장은 chief:0(알팡)만 기본 보유이고 items에 쓰지 않는다(CharacterUpgrade.IsOwned, PlayerCharacterManager.GetChiefCount).
    internal static readonly IReadOnlyCollection<string> Starter = new[] { "unit:1000", "unit:1004", "unit:1008", "unit:1012", "unit:1100" };

    // unit:<id>/chief:<id>, id>0 정규형. chief:0은 기본 보유이고, 클라이언트 TryReadEconomyItems가 id 0을 받지 않는다.
    internal static bool IsGrantKey(string key) => EconomyService.IsItemKey(key) && !key.StartsWith("deck:", StringComparison.Ordinal);

    // DEV_/LIVE_UnitBaseStats의 강화 비용 행이 있는 캐릭터만 게임에 있는 ID로 본다. 차트를 못 읽으면 null.
    internal static HashSet<string> KnownIds(JArray unitBaseStatsRows) =>
        CharacterUpgrade.ParsePrices(unitBaseStatsRows)?.Keys.Select(key => key[..key.IndexOf('/')]).ToHashSet(StringComparer.Ordinal);

    // 커밋 시점 상태에 보유권을 더한다. 성공하면 null. 이미 보유한 키는 값 그대로, 모르는 items 키도 그대로 둔다.
    internal static string Apply(EconomyState state, IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0) return null;
        JObject items;
        try { items = JObject.Parse(string.IsNullOrEmpty(state.Items) ? "{}" : state.Items); }
        catch (JsonException) { return "inventory_invalid"; }
        foreach (string key in keys)
        {
            if (!IsGrantKey(key)) return "invalid_item";
            if (items[key] is JValue { Type: JTokenType.Integer } owned && (long)owned > 0) continue;
            items[key] = 1;
        }
        string json = items.ToString(Formatting.None);
        if (Encoding.UTF8.GetByteCount(json) > EconomyService.StringColumnByteLimit) return "inventory_limit";
        state.Items = json;
        return null;
    }
}
