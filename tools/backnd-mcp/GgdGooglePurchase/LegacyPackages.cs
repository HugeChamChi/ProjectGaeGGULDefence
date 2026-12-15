using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// 서버 경제 이전의 패키지 구매는 게임 정보 PlayerData.DiamondPurchases에만 있어 서버 한도(packagecounts)가 다시 열린다.
// 계정당 한 번 packagecounts로 옮긴다. 클라이언트가 쓸 수 있던 기록이지만 구매 횟수만 늘리고 재화는 지급하지 않는다(2026-12-15 결정).
internal static class LegacyPackages
{
    internal const string Action = "legacy_package_import";
    // packagecounts에 함께 두는 완료 표시. 상품 키(product:period)와 달리 콜론이 없어 기간 정리와 앱 조회에 걸리지 않는다.
    internal const string DoneKey = "legacyImported";
    internal const string AlreadyImported = "already_imported";

    internal static bool IsDone(JObject packageCounts) => packageCounts?[DoneKey] != null;

    /// <summary>
    /// 스냅샷을 돌려주기 전에 부른다. 이미 옮긴 계정은 추가 조회가 없다. 기록을 읽지 못하면 옮기지 않고 받은 스냅샷을 그대로 돌려주며,
    /// 다음 스냅샷에서 다시 시도한다(이관 실패가 로그인과 결제 지급을 막지 않는다).
    /// </summary>
    /// <param name="readHistory">DiamondPurchases JSON 문자열. 열이 비었으면 "", 조회 실패나 행이 하나가 아니면 null.</param>
    /// <param name="isServerPurchase">iap_purchase에 있는 영수증인지. 서버가 이미 세었거나 판정한 구매라 제외한다.</param>
    internal static async Task<JObject> ImportAsync(EconomyService economy, string owner, JObject snapshot, DateTimeOffset now,
        Func<string> readHistory, Func<string, Task<bool>> isServerPurchase)
    {
        if ((string)snapshot["status"] != "ready" || IsDone(snapshot["snapshot"]?["packageCounts"] as JObject)) return snapshot;
        var purchases = Parse(readHistory());
        if (purchases == null) return snapshot;
        var kept = new List<(string Product, string Week)>();
        foreach (var purchase in purchases)
            if (!await isServerPurchase(purchase.Id)) kept.Add((purchase.Product, purchase.Week));
        // 한 번만 옮기는 것은 packagecounts의 완료 표시가 보장한다(Apply가 같은 커밋에서 확인). 키에 리비전을 넣어
        // 운영자가 packagecounts를 초기화한 계정도 다시 옮길 수 있게 한다. 계정만으로 만든 키면 원장 재생에 막혀 패키지 지급이 영구히 멈춘다.
        string revision = ((long)snapshot["snapshot"]["revision"]).ToString(CultureInfo.InvariantCulture);
        var result = await economy.CommitAsync(owner, new EconomyPlan(EconomyService.HashParts(Action, owner, revision), Action,
            EconomyService.HashParts(owner), LegacyPackages: Count(kept, now), RetryableRejection: true));
        string status = (string)result["status"];
        if (status == "committed") snapshot["snapshot"] = result["snapshot"];
        else if (status == AlreadyImported) snapshot["snapshot"] = (await economy.ReadStateAsync(owner)).Snapshot();
        return snapshot;
    }

    /// <summary>패키지 지급 직전 확인. 이관이 끝나지 않으면 한도가 비어 보이므로 false면 지급하지 않고 같은 영수증으로 다시 시도하게 한다.</summary>
    internal static async Task<bool> EnsureAsync(EconomyService economy, string owner, DateTimeOffset now,
        Func<string> readHistory, Func<string, Task<bool>> isServerPurchase)
    {
        var state = await economy.ReadStateAsync(owner);
        if (state == null) return true; // 커밋이 account_not_ready로 답한다.
        var snapshot = await ImportAsync(economy, owner, new JObject { ["status"] = "ready", ["snapshot"] = state.Snapshot() },
            now, readHistory, isServerPurchase);
        return IsDone(snapshot["snapshot"]["packageCounts"] as JObject);
    }

    /// <summary>패키지 구매만 골라낸다. 형식이 틀리면 null(빈 기록으로 보지 않는다).</summary>
    internal static List<(string Id, string Product, string Week)> Parse(string json)
    {
        if (json == null) return null;
        JArray rows;
        try { rows = string.IsNullOrWhiteSpace(json) || json.Trim() == "null" ? new JArray() : ReadArray(json); }
        catch (JsonException) { return null; }
        var result = new List<(string Id, string Product, string Week)>();
        foreach (var node in rows)
        {
            string Text(string name) => node is JObject row && row[name]?.Type == JTokenType.String ? (string)row[name] : null;
            string id = Text("Id"), product = Text("ProductId");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(product)) return null;
            if (!product.StartsWith("package_", StringComparison.Ordinal)) continue;
            if (product.Contains(':')) return null;
            if (result.All(entry => entry.Id != id)) result.Add((id, product, Text("Period")));
        }
        return result;
    }

    /// <summary>
    /// 예전 앱은 계정당 1회 상품에도 주간 키를 저장해 기록만으로 한도 종류를 알 수 없다. 두 키로 모두 센다.
    /// 판정과 화면은 상품의 현재 한도 종류에 맞는 키 하나만 읽으므로 나머지 키는 영향이 없다.
    /// </summary>
    internal static Dictionary<string, int> Count(IEnumerable<(string Product, string Week)> purchases, DateTimeOffset now)
    {
        DateTime day = now.UtcDateTime.AddHours(4).Date;
        DateTime oldest = day.AddDays(-((int)day.DayOfWeek + 6) % 7).AddDays(-7 * EconomyService.PackageHistoryRetentionWeeks);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        void Add(string key) => counts[key] = counts.GetValueOrDefault(key) + 1;
        foreach (var (product, week) in purchases)
        {
            Add(ShopExchange.PackageCountKey(product, "account"));
            if (DateTime.TryParseExact(week, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var monday)
                && monday.DayOfWeek == DayOfWeek.Monday && monday >= oldest) Add(ShopExchange.PackageCountKey(product, week));
        }
        return counts;
    }

    internal static string Merge(string packageCounts, IReadOnlyDictionary<string, int> legacy)
    {
        var counts = JObject.Parse(packageCounts);
        foreach (var pair in legacy) counts[pair.Key] = ((int?)counts[pair.Key] ?? 0) + pair.Value;
        counts[DoneKey] = 1;
        return counts.ToString(Formatting.None);
    }

    private static JArray ReadArray(string json)
    {
        using var reader = new JsonTextReader(new System.IO.StringReader(json)) { DateParseHandling = DateParseHandling.None };
        return JArray.Load(reader);
    }
}
