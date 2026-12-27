using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal sealed record RoundRewardClaim(int Round);

// NORMAL 라운드 도달 보상. 판정 근거는 battle_settle이 accountprogress.bestRoundNormal에 남긴 서버 최고 기록이다.
// 보상 키당 한 번(자연키). 런타임 battleMaxRound가 없으면 서버 기록이 쌓이지 않으므로 수령도 닫는다.
internal static class RoundReward
{
    internal const string Claim = "round_reward_claim";
    internal const string StatusAction = "round_reward_status";
    private const int MaxKeyLength = 64;

    internal sealed record Definition(string Key, int Round, string Currency, int Amount);

    internal static string ChartName(string environment) => environment == "LIVE" ? "LIVE_RoundRewards" : "DEV_RoundRewards";

    private static string ClaimKey(string owner, string rewardKey) => EconomyService.HashParts(Claim, owner, rewardKey);

    internal static bool Enabled(JObject runtime) => BattleRun.ReadCap(runtime?["battleMaxRound"], "NORMAL") != null;

    internal static async Task<JObject> ClaimAsync(EconomyService economy, string owner, JObject request, string environment,
        JObject runtime, Func<string, JArray> readChart)
    {
        string rewardKey = (string)request["rewardKey"];
        var attempt = economy.ReadRequestId(request["requestId"]);
        if (request["rewardKey"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(rewardKey) || rewardKey.Length > MaxKeyLength
            || attempt == null)
            return EconomyService.Status("invalid_request");
        string key = ClaimKey(owner, rewardKey);
        string input = EconomyService.HashParts(rewardKey);
        var previous = await economy.ReadOperationAsync(key);
        if (previous == null && !Enabled(runtime)) return EconomyService.Status("round_reward_not_configured");
        string binding = await economy.BindClaimRequestAsync(owner, attempt, Claim, input);
        if (binding != null) return EconomyService.Status(binding);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Claim, input);
        if (economy.Expired(attempt)) return EconomyService.Status("request_expired");

        var rewards = Parse(readChart(ChartName(environment)));
        if (rewards == null) return EconomyService.Status("catalog_unavailable");
        var reward = rewards.FirstOrDefault(r => r.Key == rewardKey);
        if (reward == null) return EconomyService.Status("reward_not_found");
        var result = new JObject { ["rewardKey"] = reward.Key, ["currency"] = reward.Currency, ["amount"] = reward.Amount };
        // 자격 미달은 커밋 시점 상태로 Apply가 판정하고, 자연키를 소비하지 않는다(EconomyService.CommitAsync).
        return await economy.CommitAsync(owner, new EconomyPlan(key, Claim, input,
            Diamond: reward.Currency == "Diamond" ? reward.Amount : 0, Gold: reward.Currency == "Gold" ? reward.Amount : 0,
            RoundReward: new RoundRewardClaim(reward.Round), Result: result.ToString(Formatting.None)));
    }

    // 로비 표시용: 서버 최고 기록과 현재 차트 키별 수령 여부(원장 자연키 조회).
    internal static async Task<JObject> StatusAsync(EconomyService economy, string owner, string environment,
        JObject runtime, Func<string, JArray> readChart)
    {
        if (!Enabled(runtime)) return EconomyService.Status("round_reward_not_configured");
        var rewards = Parse(readChart(ChartName(environment)));
        if (rewards == null) return EconomyService.Status("catalog_unavailable");
        var state = await economy.ReadStateAsync(owner);
        if (state == null) return EconomyService.Status("account_not_ready");
        var claimed = new JArray();
        foreach (var reward in rewards)
        {
            var operation = await economy.ReadOperationAsync(ClaimKey(owner, reward.Key));
            if (operation is { Outcome: "committed", Action: Claim } && operation.Owner == owner) claimed.Add(reward.Key);
        }
        return new JObject
        {
            ["status"] = "ready",
            ["bestRound"] = AccountProgression.BestRoundNormal(AccountProgression.Read(state.AccountProgress)),
            ["claimed"] = claimed,
            ["snapshot"] = state.Snapshot()
        };
    }

    internal static string Apply(EconomyState state, RoundRewardClaim claim)
    {
        var progress = AccountProgression.Read(state.AccountProgress);
        if (progress == null) return "account_progress_invalid";
        return AccountProgression.BestRoundNormal(progress) >= claim.Round ? null : "round_not_reached";
    }

    // DEV_/LIVE_RoundRewards: RewardKey / Round / Currency / Amount. 클라이언트 RoundReachRewards.Parse와 같은 검증, 하나라도 틀리면 전체 거절.
    internal static List<Definition> Parse(JArray rows)
    {
        if (rows == null || rows.Count > 1000 || rows.Any(r => r is not JObject)) return null;
        var result = new List<Definition>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var rounds = new HashSet<int>();
        foreach (JObject row in rows)
        {
            // 키는 클라이언트처럼 다듬지 않는다(수령 키가 화면의 키와 같아야 한다).
            string Text(string name) => row[name] is JValue value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture) : null;
            string key = Text("RewardKey"), currency = Text("Currency");
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength || !keys.Add(key)
                || !int.TryParse(Text("Round"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int round) || round < 1 || !rounds.Add(round)
                || !int.TryParse(Text("Amount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) || amount < 1
                || currency is not ("Gold" or "Diamond")) return null;
            result.Add(new Definition(key, round, currency, amount));
        }
        return result;
    }
}
