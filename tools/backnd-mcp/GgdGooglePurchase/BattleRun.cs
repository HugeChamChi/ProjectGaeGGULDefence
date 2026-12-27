using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// Stamina is recovered on the server clock before it changes. StaminaAt 0 means the account never entered.
// A negative cost adds stamina (diamond refill); purchased stamina may exceed the maximum.
internal sealed record StaminaEntry(int Cost, int Max, int IntervalSeconds, long Now);

internal sealed record BattleSettings(StaminaEntry Entry, decimal GoldPerBoss, decimal EssencePerBoss, int RefillAmount, int RefillCost);

// Battle entry and settlement. The client reports only the boss progress of a run the server reserved;
// rewards come from the applied OutgameBalance/ResearchBalance charts and are capped per mode by the runtime file.
internal static class BattleRun
{
    internal const string Entry = "entry_reserve";
    internal const string Settle = "battle_settle";
    internal const string AdBonus = "battle_ad_bonus";
    internal const string Refill = "stamina_refill";
    private const string GoldGainStat = "BattleGoldGain";
    private const string EssenceGainStat = "BattleUpgradeTokenGain";

    internal static string OutgameChart(string environment) => environment == "LIVE" ? "LIVE_OutgameBalance" : "DEV_OutgameBalance";

    // 세 행 모두 출격 ID 하나에서 키와 보존 시각(RequestId.ExpiresAt)을 얻어 함께 지워진다.
    private static string EntryKey(string owner, RequestId run) => EconomyService.HashParts(Entry, owner, run.Text);
    private static string SettleKey(string owner, RequestId run) => EconomyService.HashParts(Settle, owner, run.Text);
    private static string AdBonusKey(string owner, RequestId run) => EconomyService.HashParts(AdBonus, owner, run.Text);

    internal static async Task<JObject> ReserveAsync(EconomyService economy, string owner, JObject request, string environment,
        DateTimeOffset now, Func<string, JArray> readChart, int? expectedCost = null, bool replayFinished = false)
    {
        var run = economy.ReadRequestId(request["runId"]);
        // mode는 2026-12-15 추가. 예약 원장의 결과에만 남기고 입력 해시에는 넣지 않아, 이전 펑션에 보냈던 예약도 그대로 재생된다.
        var mode = request["mode"];
        if (run == null || (mode != null && (mode.Type != JTokenType.String || (string)mode is not ("NORMAL" or "HARD"))))
            return EconomyService.Status("invalid_request");
        string key = EntryKey(owner, run);
        string input = EconomyService.HashParts(run.Text);
        var previous = await economy.ReadOperationAsync(key);
        if (previous != null)
        {
            // A settled run cannot be entered again: the client asks for a new run ID.
            if (!replayFinished && await economy.ReadOperationAsync(SettleKey(owner, run)) != null)
                return EconomyService.Status("run_finished");
            return WithRun(await economy.ReplayAsync(previous, owner, Entry, input), run.Text);
        }
        if (economy.Expired(run)) return EconomyService.Status("request_expired");
        var settings = ReadSettings(readChart(OutgameChart(environment)), now.ToUnixTimeSeconds());
        if (settings == null) return EconomyService.Status("catalog_unavailable");
        if (expectedCost.HasValue && expectedCost.Value != settings.Entry.Cost)
            return await economy.RecordOutcomeAsync(owner, key, Entry, input, "offer_changed", run.ExpiresAt);
        return WithRun(await economy.CommitAsync(owner, new EconomyPlan(key, Entry, input, Entry: settings.Entry,
            Result: mode == null ? null : new JObject { ["mode"] = mode }.ToString(Formatting.None), ExpiresAt: run.ExpiresAt)), run.Text);
    }

    // Diamond refill: the chart sets price and amount; the client sends only a retry ID.
    internal static async Task<JObject> RefillAsync(EconomyService economy, string owner, JObject request, string environment,
        DateTimeOffset now, Func<string, JArray> readChart, int? expectedCost = null, int? expectedAmount = null)
    {
        var id = economy.ReadRequestId(request["requestId"]);
        if (id == null) return EconomyService.Status("invalid_request");
        string key = EconomyService.HashParts(Refill, owner, id.Text);
        string input = EconomyService.HashParts(id.Text);
        var previous = await economy.ReadOperationAsync(key);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Refill, input);
        if (economy.Expired(id)) return EconomyService.Status("request_expired");
        var settings = ReadSettings(readChart(OutgameChart(environment)), now.ToUnixTimeSeconds());
        if (settings == null || settings.RefillAmount <= 0) return EconomyService.Status("catalog_unavailable");
        if ((expectedCost.HasValue && expectedCost.Value != settings.RefillCost)
            || (expectedAmount.HasValue && expectedAmount.Value != settings.RefillAmount))
            return await economy.RecordOutcomeAsync(owner, key, Refill, input, "offer_changed", id.ExpiresAt);
        var result = new JObject { ["stamina"] = settings.RefillAmount, ["diamond"] = settings.RefillCost };
        return await economy.CommitAsync(owner, new EconomyPlan(key, Refill, input, Diamond: -settings.RefillCost,
            Entry: settings.Entry with { Cost = -settings.RefillAmount }, Result: result.ToString(Formatting.None), ExpiresAt: id.ExpiresAt));
    }

    internal static async Task<JObject> SettleAsync(EconomyService economy, string owner, JObject request, string environment,
        JObject runtime, Func<string, JArray> readChart, DateTimeOffset? now = null)
    {
        var run = economy.ReadRequestId(request["runId"]);
        string mode = (string)request["mode"];
        decimal? reported = ReadProgress(request["progress"]);
        // round(도달 라운드)는 2026-12-07 추가. 없는 구형 요청은 기존 입력 해시 그대로 재생된다.
        int? round = request["round"] == null ? null
            : request["round"] is JValue { Type: JTokenType.Integer } roundValue && (long)roundValue is >= 1 and <= 1_000_000 ? (int)roundValue : -1;
        if (run == null || mode is not ("NORMAL" or "HARD") || reported == null || round == -1) return EconomyService.Status("invalid_request");
        string progressText = reported.Value.ToString(CultureInfo.InvariantCulture);
        string key = SettleKey(owner, run);
        string input = round == null ? EconomyService.HashParts(run.Text, mode, progressText)
            : EconomyService.HashParts(run.Text, mode, progressText, round.Value.ToString(CultureInfo.InvariantCulture));
        var previous = await economy.ReadOperationAsync(key);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Settle, input);
        // 기한 확인을 출격 행 조회보다 먼저 해, 정리 뒤에도 run_not_found와 request_expired를 구분한다.
        if (economy.Expired(run)) return EconomyService.Status("request_expired");

        var entry = await economy.ReadOperationAsync(EntryKey(owner, run));
        if (entry == null || entry.Owner != owner || entry.Action != Entry || entry.Outcome != "committed")
            return EconomyService.Status("run_not_found");
        decimal? cap = ReadCap(runtime?["battleMaxBossProgress"], mode);
        if (cap == null) return EconomyService.Status("battle_not_configured");
        var outgame = readChart(OutgameChart(environment));
        var settings = ReadSettings(outgame, 0);
        var research = readChart(ResearchUpgrade.ChartName(environment));
        var curve = AccountProgression.ReadCurve(outgame);
        decimal? perBoss = AccountProgression.ReadBossExperience(outgame);
        if (settings == null || research == null || curve == null || perBoss == null) return EconomyService.Status("catalog_unavailable");
        var state = await economy.ReadStateAsync(owner);
        if (state == null) return EconomyService.Status("account_not_ready");
        var bonus = ResearchBonuses(research, state.Upgrades);
        if (bonus == null) return EconomyService.Status("catalog_unavailable");

        decimal progress = Math.Min(reported.Value, cap.Value);
        int gold = Amount(settings.GoldPerBoss * progress, bonus.GetValueOrDefault(GoldGainStat));
        int essence = Amount(settings.EssencePerBoss * progress, bonus.GetValueOrDefault(EssenceGainStat));
        // 계정 EXP는 같은 상한 진행량으로 계산하고 광고 보너스에는 넣지 않는다. 최고 라운드는 NORMAL만, 런타임 판당 상한까지만 인정한다.
        int experience = AccountProgression.Experience(progress, perBoss.Value);
        decimal? roundCap = mode == "NORMAL" && round != null ? ReadCap(runtime?["battleMaxRound"], mode) : null;
        int normalRound = roundCap == null ? 0 : (int)Math.Min(round.Value, decimal.Floor(roundCap.Value));
        var result = new JObject { ["gold"] = gold, ["essence"] = essence, ["progress"] = progress };
        if (normalRound > 0) result["round"] = normalRound;
        // 탐지 근거(2026-12-17). 진행량은 앱 보고값이라 서버가 판정할 수 없다. 운영자가 의심 계정을 찾도록 상한을 넘은 보고값과
        // 출격 확정(서버 시각)부터 정산까지의 초를 남긴다. 입력 해시에는 넣지 않아 재생·광고 보너스는 그대로다.
        if (reported.Value > cap.Value) result["reported"] = reported.Value;
        if (now != null && DateTimeOffset.TryParse(entry.CommittedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var enteredAt))
            result["elapsedSeconds"] = Math.Max(0L, (long)(now.Value - enteredAt).TotalSeconds);
        // 미션 진행은 최초 커밋에만 붙는다(재생은 위에서 끝난다). 미션 차트를 못 읽으면 진행 없이 정산한다.
        var missions = now == null ? null : MissionClaim.ForBattle(runtime, environment, readChart, entry.CommittedAt, now.Value, normalRound,
            ReadMode(entry) == mode ? mode : null);
        return await economy.CommitAsync(owner, new EconomyPlan(key, Settle, input, Gold: gold, Essence: essence,
            Result: result.ToString(Formatting.None), Battle: new BattleProgress(experience, curve, normalRound), Missions: missions,
            ExpiresAt: run.ExpiresAt));
    }

    // Rewarded advertisement: the same amounts as the committed settlement, once per run.
    internal static async Task<JObject> ClaimAdBonusAsync(EconomyService economy, string owner, JObject request)
    {
        var run = economy.ReadRequestId(request["runId"]);
        if (run == null) return EconomyService.Status("invalid_request");
        string key = AdBonusKey(owner, run);
        string input = EconomyService.HashParts(run.Text);
        var previous = await economy.ReadOperationAsync(key);
        if (previous != null) return await economy.ReplayAsync(previous, owner, AdBonus, input);
        if (economy.Expired(run)) return EconomyService.Status("request_expired");
        var settled = await economy.ReadOperationAsync(SettleKey(owner, run));
        if (settled == null || settled.Owner != owner || settled.Action != Settle || settled.Outcome != "committed")
            return EconomyService.Status("run_not_settled");
        JObject amounts;
        try { amounts = JObject.Parse(settled.Result ?? "{}"); }
        catch (JsonException) { return EconomyService.Status("review_required"); }
        int gold = (int?)amounts["gold"] ?? -1, essence = (int?)amounts["essence"] ?? -1;
        if (gold < 0 || essence < 0) return EconomyService.Status("review_required");
        var result = new JObject { ["gold"] = gold, ["essence"] = essence };
        return await economy.CommitAsync(owner, new EconomyPlan(key, AdBonus, input, Gold: gold, Essence: essence,
            Result: result.ToString(Formatting.None), ExpiresAt: run.ExpiresAt));
    }

    // Recovers on the server clock, then spends. Leaving full capacity starts a fresh recovery interval.
    internal static string ApplyEntry(EconomyState state, StaminaEntry entry)
    {
        long stamina = state.Stamina;
        long at = state.StaminaAt;
        if (at <= 0)
        {
            stamina = Math.Max(stamina, entry.Max);
            at = entry.Now;
        }
        else if (stamina < entry.Max && entry.Now > at)
        {
            long recovered = Math.Min((entry.Now - at) / entry.IntervalSeconds, entry.Max - stamina);
            stamina += recovered;
            at += recovered * entry.IntervalSeconds;
        }
        if (stamina >= entry.Max) at = entry.Now;
        if (stamina < entry.Cost) return "insufficient_stamina";
        if (stamina - entry.Cost > int.MaxValue) return "economy_limit";
        state.Stamina = (int)(stamina - entry.Cost);
        state.StaminaAt = at;
        return null;
    }

    private static JObject WithRun(JObject result, string runId)
    {
        if ((string)result["status"] == "committed") result["runId"] = runId;
        return result;
    }

    // 예약할 때 정한 모드. 모드 없이 예약한 이전 앱이면 null.
    private static string ReadMode(EconomyOperation entry)
    {
        try { return (string)JObject.Parse(entry.Result ?? "{}")["mode"]; }
        catch (JsonException) { return null; }
    }

    // The Unity SDK Param carries the progress as an invariant decimal string.
    internal static decimal? ReadProgress(JToken token)
    {
        if (token?.Type != JTokenType.String
            || !decimal.TryParse((string)token, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value)
            || value < 0 || value > 1_000_000) return null;
        return decimal.Round(value, 6);
    }

    internal static decimal? ReadCap(JToken caps, string mode)
    {
        if (caps is not JObject table || table[mode] is not JValue { Type: JTokenType.Integer or JTokenType.Float } value) return null;
        decimal cap = (decimal)value;
        return cap >= 0 ? cap : null;
    }

    // Final amount: floor once after the research bonus, as the economy design specifies.
    internal static int Amount(decimal baseAmount, decimal bonus)
    {
        decimal total = decimal.Floor(baseAmount * (1 + bonus));
        return total <= 0 ? 0 : total >= int.MaxValue ? int.MaxValue : (int)total;
    }

    // OutgameBalance rows are Key/Value cells; any key this server needs must be present and in range.
    internal static BattleSettings ReadSettings(JArray rows, long now)
    {
        if (rows == null) return null;
        var values = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in rows.OfType<JObject>())
        {
            string key = (string)row["Key"];
            if (string.IsNullOrWhiteSpace(key)) continue;
            string text = row["Value"] is JValue value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture)?.Trim() : null;
            if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
                values[key.Trim()] = number;
        }
        bool Whole(string key, decimal min, out int result)
        {
            result = 0;
            if (!values.TryGetValue(key, out decimal value) || value < min || value > 1_000_000 || value != decimal.Truncate(value)) return false;
            result = (int)value;
            return true;
        }
        if (!Whole("Stamina.StageEntryCost", 1, out int cost) || !Whole("Stamina.DefaultMax", 1, out int max)
            || !Whole("Stamina.RecoveryIntervalSeconds", 1, out int interval)
            || !values.TryGetValue("Battle.GoldPerBoss", out decimal gold) || gold is < 0 or > 10_000_000
            || !values.TryGetValue("Battle.EssencePerBoss", out decimal essence) || essence is < 0 or > 10_000_000) return null;
        // Refill keys are optional so a chart without them still allows entry and settlement; refill then reports catalog_unavailable.
        if (!Whole("Stamina.RefillAmount", 1, out int refillAmount) || !Whole("Stamina.RefillDiamondCost", 0, out int refillCost))
            refillAmount = refillCost = 0;
        return new BattleSettings(new StaminaEntry(cost, max, interval, now), gold, essence, refillAmount, refillCost);
    }

    // Battle reward bonuses: ValuePerLevel x saved level for nodes whose Stat is a battle gain. Null if a row is unreadable.
    internal static Dictionary<string, decimal> ResearchBonuses(JArray rows, string upgrades)
    {
        JObject levels;
        try { levels = JObject.Parse(string.IsNullOrEmpty(upgrades) ? "{}" : upgrades); }
        catch (JsonException) { return null; }
        var totals = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in rows.OfType<JObject>())
        {
            if (row["RecordType"] is JValue type && (string)type != "Node") continue;
            string stat = (string)row["Stat"];
            if (stat is not (GoldGainStat or EssenceGainStat)) continue;
            string text = row["ValuePerLevel"] is JValue cell ? Convert.ToString(cell.Value, CultureInfo.InvariantCulture) : null;
            if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal perLevel)) return null;
            string maxText = row["MaxLevel"] is JValue maxCell ? Convert.ToString(maxCell.Value, CultureInfo.InvariantCulture) : null;
            if (!int.TryParse(maxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int max) || max < 0) return null;
            // Same as the client: saved levels above the chart maximum count as the maximum.
            int level = levels[(string)row["TreeKey"] ?? ""]?[(string)row["NodeId"] ?? ""] is JValue { Type: JTokenType.Integer } saved
                ? (int)Math.Clamp((long)saved, 0, max) : 0;
            totals[stat] = totals.GetValueOrDefault(stat) + perLevel * level;
        }
        return totals;
    }
}
