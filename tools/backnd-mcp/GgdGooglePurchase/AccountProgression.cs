using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// battle_settle가 같은 커밋에서 바꾸는 계정 진행. Experience는 상한을 적용한 진행량 × 보스당 EXP를 내린 값,
// NormalRound는 NORMAL 검증 정산의 상한 적용 도달 라운드(그 외 0). Granted·Level은 커밋 시점 상태로 Apply가 채운다.
internal sealed class BattleProgress(int experience, int[] curve, int normalRound)
{
    internal int Experience { get; } = experience;
    internal int[] Curve { get; } = curve;
    internal int NormalRound { get; } = normalRound;
    internal int Granted { get; set; }
    internal int Level { get; set; }

    // 리비전 경합으로 재시도하면 Apply가 다시 계산하므로 커밋하는 시도의 값이 원장 result에 남는다.
    internal string Result(string amounts)
    {
        var result = JObject.Parse(string.IsNullOrEmpty(amounts) ? "{}" : amounts);
        result["exp"] = Granted;
        result["level"] = Level;
        return result.ToString(Formatting.None);
    }
}

// economystate.accountprogress: {"level":3,"exp":120,"bestRoundNormal":25}. 없는 필드는 기본값(레벨 1, EXP 0, 기록 0).
// 쓰는 쪽은 자기 필드만 바꾸고 모르는 필드는 그대로 둔다(DB-SCHEMA.md JSON 열 확장 규칙).
internal static class AccountProgression
{
    internal const string WinBossKey = "Account.WinBossExperience";
    internal const string LoseBossKey = "Account.LoseBossExperience";
    internal const string CurveKey = "Account.RequiredExperience";

    internal static JObject Read(string json)
    {
        try { return JObject.Parse(string.IsNullOrEmpty(json) ? "{}" : json); }
        catch (JsonException) { return null; }
    }

    internal static JObject Snapshot(string json)
    {
        var progress = JObject.Parse(string.IsNullOrEmpty(json) ? "{}" : json);
        progress["level"] = Level(progress, int.MaxValue);
        progress["exp"] = Experience(progress);
        progress["bestRoundNormal"] = BestRoundNormal(progress);
        return progress;
    }

    internal static int BestRoundNormal(JObject progress) =>
        progress?["bestRoundNormal"] is JValue { Type: JTokenType.Integer } value ? (int)Math.Clamp((long)value, 0, int.MaxValue) : 0;

    private static int Level(JObject progress, int max) =>
        progress["level"] is JValue { Type: JTokenType.Integer } value ? (int)Math.Clamp((long)value, 1, max) : 1;

    private static int Experience(JObject progress) =>
        progress["exp"] is JValue { Type: JTokenType.Integer } value ? (int)Math.Clamp((long)value, 0, int.MaxValue) : 0;

    internal static string Apply(EconomyState state, BattleProgress change)
    {
        var progress = Read(state.AccountProgress);
        if (progress == null) return "account_progress_invalid";
        int level = Level(progress, change.Curve.Length), exp = Experience(progress);
        change.Granted = Grant(change.Curve, level, exp, change.Experience, out int nextLevel, out int nextExp);
        change.Level = nextLevel;
        progress["level"] = nextLevel;
        progress["exp"] = nextExp;
        if (change.NormalRound > BestRoundNormal(progress)) progress["bestRoundNormal"] = change.NormalRound;
        string json = progress.ToString(Formatting.None);
        if (Encoding.UTF8.GetByteCount(json) > EconomyService.StringColumnByteLimit) return "account_progress_limit";
        state.AccountProgress = json;
        return null;
    }

    // 클라이언트 AccountProgressionConfig.Apply와 같은 규칙: 여러 단계 상승, 최대 레벨에서 EXP 0, 잘린 양은 지급에서 뺀다.
    internal static int Grant(int[] curve, int level, int experience, int grant, out int nextLevel, out int nextExperience)
    {
        nextLevel = level;
        long remaining = (long)experience + grant, consumed = 0;
        while (nextLevel < curve.Length && remaining >= curve[nextLevel - 1])
        {
            remaining -= curve[nextLevel - 1];
            consumed += curve[nextLevel - 1];
            nextLevel++;
        }
        nextExperience = nextLevel == curve.Length ? 0 : (int)Math.Min(remaining, int.MaxValue);
        return (int)Math.Max(0, Math.Min(grant, consumed + nextExperience - experience));
    }

    // Account.RequiredExperience: "500|600|...|0". 클라이언트 OutgameBalance.CheckAccountCurve와 같은 형식만 받는다.
    internal static int[] ReadCurve(JArray rows)
    {
        string text = Cell(rows, CurveKey);
        if (text == null) return null;
        var parts = text.Split('|');
        if (parts.Length < 2) return null;
        var curve = new int[parts.Length];
        long total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (!decimal.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value)
                || value != decimal.Truncate(value) || value < 0 || value > 10_000_000) return null;
            curve[i] = (int)value;
            if (i < parts.Length - 1 && curve[i] <= 0) return null;
            total += curve[i];
        }
        return curve[^1] == 0 && total <= int.MaxValue ? curve : null;
    }

    // 승패 계수가 같으면 그 값. 다르면 서버가 승패를 검증하지 않으므로 작은 값을 쓴다.
    internal static decimal? ReadBossExperience(JArray rows)
    {
        decimal? Whole(string key) =>
            decimal.TryParse(Cell(rows, key), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value)
            && value >= 0 && value <= 10_000_000 && value == decimal.Truncate(value) ? value : null;
        decimal? win = Whole(WinBossKey), lose = Whole(LoseBossKey);
        return win == null || lose == null ? null : Math.Min(win.Value, lose.Value);
    }

    internal static int Experience(decimal progress, decimal perBoss)
    {
        decimal total = decimal.Floor(progress * perBoss);
        return total <= 0 ? 0 : total >= int.MaxValue ? int.MaxValue : (int)total;
    }

    private static string Cell(JArray rows, string key)
    {
        var row = rows?.OfType<JObject>().FirstOrDefault(r => ((string)r["Key"])?.Trim() == key);
        return row?["Value"] is JValue value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture)?.Trim() : null;
    }
}
