using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BACKND.Database.Exceptions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// 진행 한 칸: 대상(이벤트/미션/기간)에 방문일 1회, 횟수 더하기 또는 최고값을 목표에서 자른다.
internal sealed record MissionCredit(string Target, decimal Cap, string VisitDay = null, decimal Add = 0, decimal Max = 0);

// Credits는 서버 방문·최초 커밋 정산의 진행, Keep은 지난 기간 정리. ClaimTarget이 있으면 수령 판정만 한다.
internal sealed record MissionChange(IReadOnlyList<MissionCredit> Credits, Func<string, bool> Keep,
    string ClaimTarget = null, decimal ClaimNeed = 0);

// 이벤트 미션·퀘스트(P2-b). 정의는 DEV_/LIVE_Events·Missions, 진행은 economystate.missionprogress,
// 수령 여부는 원장 자연키(계정·이벤트·미션·기간). 증빙이 있는 조건 유형만 연다(OpenDataKeys).
internal static class MissionClaim
{
    internal const string Action = "mission_claim";
    internal const string StatusAction = "mission_status";
    internal const string EnabledKey = "missionClaimEnabled";
    private const string Visit = "mission_visit";
    private const int MaxKeyLength = 64;

    // AttendanceDays: 서버 방문일. BattleCount_All: 출격 예약에 묶인 최초 커밋 정산. BestRound_Normal: battle_settle과 같은 상한 적용 라운드.
    // BattleCount_Normal/Hard: 출격 예약에 남긴 모드와 정산 모드가 같은 판만 센다(모드 없이 예약한 이전 앱의 판은 세지 않음).
    // 닫음: PlaySeconds_Normal(검증된 플레이 시간 없음).
    internal static readonly string[] OpenDataKeys =
        { "AttendanceDays", "BattleCount_Normal", "BattleCount_Hard", "BattleCount_All", "BestRound_Normal" };
    private static readonly string[] DataKeys =
        { "AttendanceDays", "BattleCount_Normal", "BattleCount_Hard", "BattleCount_All", "PlaySeconds_Normal", "BestRound_Normal" };

    internal sealed record EventWindow(string Key, bool Enabled, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset ClaimEnd);
    internal sealed record Mission(bool IsEvent, string EventKey, string MissionKey, string DataKey, string Period, decimal Target,
        int Gold, int Diamond, int Stamina)
    {
        internal bool Open => OpenDataKeys.Contains(DataKey);
    }
    internal sealed record Catalog(Dictionary<string, EventWindow> Events, List<Mission> Missions)
    {
        internal bool CanProgress(Mission m, DateTimeOffset at) =>
            !m.IsEvent || (Events[m.EventKey] is { Enabled: true } e && at >= e.Start && at < e.End);

        internal bool CanClaim(Mission m, DateTimeOffset at) =>
            !m.IsEvent || (Events[m.EventKey] is { Enabled: true } e && at >= e.Start && at < e.ClaimEnd);

        // 정리: 정의가 없거나 수령 기간이 끝난 이벤트, 직전 기간보다 오래된 일·주간 진행은 지운다.
        internal bool Keep(string target, DateTimeOffset now)
        {
            var parts = target.Split('/');
            if (parts.Length != 3) return false;
            var m = Missions.FirstOrDefault(x => x.EventKey == parts[0] && x.MissionKey == parts[1]);
            if (m == null || (m.IsEvent && now >= Events[m.EventKey].ClaimEnd)) return false;
            return m.Period is not ("Daily" or "Weekly") || string.CompareOrdinal(parts[2], PreviousPeriod(m, now)) >= 0;
        }
    }

    internal static string EventsChart(string environment) => environment == "LIVE" ? "LIVE_Events" : "DEV_Events";
    internal static string MissionsChart(string environment) => environment == "LIVE" ? "LIVE_Missions" : "DEV_Missions";

    // 클라이언트 EventMissions.Period와 같은 규칙: KST 05시 기준 날짜, 주간은 그 주 월요일, 그 외 "Event".
    internal static string Period(Mission m, DateTimeOffset at)
    {
        DateTime day = at.UtcDateTime.AddHours(4).Date;
        return m.Period == "Daily" ? Date(day) : m.Period == "Weekly" ? Date(day.AddDays(-(((int)day.DayOfWeek + 6) % 7))) : "Event";
    }

    private static string PreviousPeriod(Mission m, DateTimeOffset at) =>
        Period(m, at.AddDays(m.Period == "Weekly" ? -7 : -1));

    private static string Date(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string Target(Mission m, string period) => m.EventKey + "/" + m.MissionKey + "/" + period;

    private static string ClaimKey(string owner, string target) => EconomyService.HashParts(Action, owner, target);

    internal static Catalog Load(JObject runtime, string environment, Func<string, JArray> readChart) =>
        MailRewards.Enabled(runtime, EnabledKey) ? Parse(readChart(EventsChart(environment)), readChart(MissionsChart(environment))) : null;

    // battle_settle의 최초 커밋에만 붙는다(재생은 원장 결과만 돌려준다). 발생 시각은 서버가 기록한 출격 예약 시각.
    internal static MissionChange ForBattle(JObject runtime, string environment, Func<string, JArray> readChart,
        string entryCommittedAt, DateTimeOffset now, int normalRound, string mode)
    {
        if (!DateTimeOffset.TryParse(entryCommittedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)) return null;
        var catalog = Load(runtime, environment, readChart);
        if (catalog == null) return null;
        var credits = new List<MissionCredit>();
        foreach (var m in catalog.Missions.Where(m => m.Open && catalog.CanProgress(m, at)))
        {
            if (m.DataKey == "BattleCount_All" || m.DataKey == (mode == "NORMAL" ? "BattleCount_Normal" : mode == "HARD" ? "BattleCount_Hard" : null)) credits.Add(new MissionCredit(Target(m, Period(m, at)), m.Target, Add: 1));
            else if (m.DataKey == "BestRound_Normal" && normalRound > 0)
                credits.Add(new MissionCredit(Target(m, Period(m, at)), m.Target, Max: normalRound));
        }
        return new MissionChange(credits, target => catalog.Keep(target, now));
    }

    // 서버 방문(economy_snapshot, mission_status): 활성 AttendanceDays 미션마다 하루 한 번. 이벤트가 그날 중간에 시작해도
    // 활성 중 첫 방문을 그날 진행으로 인정한다. 같은 방문 묶음은 같은 키라 동시 요청도 한 번만 커밋된다.
    internal static async Task<JObject> RecordVisitAsync(EconomyService economy, string owner, JObject snapshot,
        DateTimeOffset now, Catalog catalog)
    {
        if ((string)snapshot["status"] != "ready" || catalog == null) return snapshot;
        EconomyState state;
        try { state = await economy.ReadStateAsync(owner); }
        catch (DatabaseException) { return snapshot; }
        var progress = state == null ? null : AccountProgression.Read(state.MissionProgress);
        if (progress == null) return snapshot;
        string day = Attendance.Day(now);
        var credits = catalog.Missions.Where(m => m.Open && m.DataKey == "AttendanceDays" && catalog.CanProgress(m, now))
            .Select(m => new MissionCredit(Target(m, Period(m, now)), m.Target, VisitDay: day))
            .Where(c => (string)progress[c.Target]?["visit"] != day).ToList();
        if (credits.Count == 0) return snapshot;
        string targets = string.Join("|", credits.Select(c => c.Target).OrderBy(t => t, StringComparer.Ordinal));
        // 방문 기록 실패는 이미 읽은 스냅샷 응답을 막지 않는다(다음 방문 때 같은 키로 다시 시도).
        try
        {
            var result = await economy.CommitAsync(owner, new EconomyPlan(EconomyService.HashParts(Visit, owner, day, targets), Visit,
                EconomyService.HashParts(day, targets), Missions: new MissionChange(credits, target => catalog.Keep(target, now)),
                ExpiresAt: EconomyService.DayMarkerExpiry(day)));
            if ((string)result["status"] == "committed") snapshot["snapshot"] = result["snapshot"];
        }
        catch (DatabaseException) { }
        return snapshot;
    }

    internal static async Task<JObject> StatusAsync(EconomyService economy, string owner, DateTimeOffset now,
        JObject runtime, string environment, Func<string, JArray> readChart)
    {
        if (!MailRewards.Enabled(runtime, EnabledKey)) return EconomyService.Status("mission_not_configured");
        var catalog = Load(runtime, environment, readChart);
        if (catalog == null) return EconomyService.Status("catalog_unavailable");
        var state = await economy.ReadStateAsync(owner);
        if (state == null) return EconomyService.Status("account_not_ready");
        await RecordVisitAsync(economy, owner, new JObject { ["status"] = "ready" }, now, catalog);
        state = await economy.ReadStateAsync(owner);
        var progress = AccountProgression.Read(state.MissionProgress) ?? new JObject();
        var missions = new JArray();
        foreach (var m in catalog.Missions.Where(m => m.Open && catalog.CanClaim(m, now)))
        {
            string target = Target(m, Period(m, now));
            var operation = await economy.ReadOperationAsync(ClaimKey(owner, target));
            missions.Add(new JObject
            {
                ["claimTargetId"] = target, ["eventKey"] = m.EventKey, ["missionKey"] = m.MissionKey, ["dataKey"] = m.DataKey,
                ["period"] = Period(m, now), ["progress"] = Read(progress, target), ["target"] = m.Target,
                ["claimed"] = MailRewards.WasCommitted(operation, owner, Action, target),
                ["rewards"] = Rewards(m)
            });
        }
        return new JObject { ["status"] = "ready", ["missions"] = missions, ["snapshot"] = state.Snapshot() };
    }

    // 대상 ID는 mission_status가 준 "이벤트/미션/기간". 재시도 중 05시가 지나도 직전 기간까지는 같은 대상으로 수령한다.
    internal static async Task<JObject> ClaimAsync(EconomyService economy, string owner, JObject request, DateTimeOffset now,
        JObject runtime, string environment, Func<string, JArray> readChart)
    {
        string target = MailRewards.Text(request, "claimTargetId");
        var parts = target?.Split('/');
        var attempt = economy.ReadRequestId(request["requestId"]);
        if (parts is not { Length: 3 } || target.Length > MaxKeyLength * 3 || parts[1].Length == 0 || parts[2].Length == 0
            || attempt == null) return EconomyService.Status("invalid_request");
        string key = ClaimKey(owner, target);
        string input = MailRewards.Input(target);
        var previous = await economy.ReadOperationAsync(key);
        if (previous == null && !MailRewards.Enabled(runtime, EnabledKey)) return EconomyService.Status("mission_not_configured");
        string binding = await economy.BindClaimRequestAsync(owner, attempt, Action, input);
        if (binding != null) return EconomyService.Status(binding);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Action, input);
        if (economy.Expired(attempt)) return EconomyService.Status("request_expired");

        var catalog = Load(runtime, environment, readChart);
        if (catalog == null) return EconomyService.Status("catalog_unavailable");
        var m = catalog.Missions.FirstOrDefault(x => x.EventKey == parts[0] && x.MissionKey == parts[1]);
        if (m == null) return EconomyService.Status("mission_not_found");
        if (!m.Open) return EconomyService.Status("mission_not_supported");
        if (parts[2] != Period(m, now) && parts[2] != PreviousPeriod(m, now)) return EconomyService.Status("mission_period_closed");
        if (!catalog.CanClaim(m, now)) return EconomyService.Status("mission_period_closed");

        StaminaEntry staminaGrant = null;
        if (m.Stamina > 0)
        {
            var settings = BattleRun.ReadSettings(readChart(BattleRun.OutgameChart(environment)), now.ToUnixTimeSeconds());
            if (settings == null) return EconomyService.Status("catalog_unavailable");
            staminaGrant = settings.Entry with { Cost = -m.Stamina };
        }
        var result = new JObject { ["claimTargetId"] = target, ["rewards"] = Rewards(m) };
        // 미달은 커밋 시점 진행으로 판정하고 자연키를 소비하지 않는다.
        return await economy.CommitAsync(owner, new EconomyPlan(key, Action, input, Diamond: m.Diamond, Gold: m.Gold,
            Entry: staminaGrant, Missions: new MissionChange(Array.Empty<MissionCredit>(), _ => true, target, m.Target),
            Result: result.ToString(Formatting.None), RetryableRejection: true));
    }

    // 진행 기록 실패(깨진 JSON·한도 초과)는 전투 정산·방문을 막지 않고 진행만 건너뛴다. 수령 판정은 미달로 본다.
    internal static string Apply(EconomyState state, MissionChange change)
    {
        var progress = AccountProgression.Read(state.MissionProgress);
        if (change.ClaimTarget != null)
            return progress != null && Read(progress, change.ClaimTarget) >= change.ClaimNeed ? null : "mission_not_complete";
        if (progress == null) return null;
        foreach (var credit in change.Credits)
        {
            var entry = progress[credit.Target] as JObject ?? new JObject();
            decimal value = Read(progress, credit.Target);
            if (credit.VisitDay != null)
            {
                if ((string)entry["visit"] == credit.VisitDay) continue;
                entry["visit"] = credit.VisitDay;
                value += 1;
            }
            value = Math.Min(credit.Cap, Math.Max(value + credit.Add, credit.Max));
            entry["progress"] = value;
            progress[credit.Target] = entry;
        }
        foreach (var property in progress.Properties().ToList())
            if (!change.Keep(property.Name)) property.Remove();
        string json = progress.ToString(Formatting.None);
        if (Encoding.UTF8.GetByteCount(json) <= EconomyService.StringColumnByteLimit) state.MissionProgress = json;
        return null;
    }

    private static decimal Read(JObject progress, string target) =>
        progress[target]?["progress"] is JValue { Type: JTokenType.Integer or JTokenType.Float } value ? Math.Max(0, (decimal)value) : 0;

    private static JObject Rewards(Mission m)
    {
        var rewards = new JObject();
        if (m.Gold > 0) rewards["Gold"] = m.Gold;
        if (m.Diamond > 0) rewards["Diamond"] = m.Diamond;
        if (m.Stamina > 0) rewards["Stamina"] = m.Stamina;
        return rewards;
    }

    private static readonly Regex ExplicitOffset = new(@"(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant);

    // 클라이언트 EventMissions.Configure와 같은 검증. 하나라도 틀리면 전체 거절. 날짜는 기기 시간대 차이를 막기 위해 오프셋을 요구한다.
    internal static Catalog Parse(JArray eventRows, JArray missionRows)
    {
        if (eventRows == null || missionRows == null || eventRows.Count > 200 || missionRows.Count > 500
            || eventRows.Any(r => r is not JObject) || missionRows.Any(r => r is not JObject)) return null;
        static string Text(JObject row, string name) =>
            row[name] is JValue { Value: not null } value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture)?.Trim() ?? "" : "";
        static bool Time(string text, out DateTimeOffset at)
        {
            at = default;
            return ExplicitOffset.IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out at);
        }
        var events = new Dictionary<string, EventWindow>(StringComparer.Ordinal);
        foreach (JObject row in eventRows)
        {
            string key = Text(row, "EventKey"), enabled = Text(row, "Enabled"), claimText = Text(row, "ClaimEndAt");
            if (!ValidKey(key) || events.ContainsKey(key) || !Time(Text(row, "StartAt"), out var start) || !Time(Text(row, "EndAt"), out var end)
                || start >= end) return null;
            var claimEnd = end;
            if (claimText.Length > 0 && (!Time(claimText, out claimEnd) || claimEnd < end)) return null;
            events[key] = new EventWindow(key, enabled == "1" || enabled.Equals("true", StringComparison.OrdinalIgnoreCase), start, end, claimEnd);
        }
        var missions = new List<Mission>();
        var missionKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (JObject row in missionRows)
        {
            string type = Text(row, "MissionType"), eventKey = Text(row, "EventKey"), key = Text(row, "MissionKey");
            string data = Text(row, "DataKey"), period = Text(row, "Period");
            if (type.Length == 0) type = eventKey.Length == 0 ? "Normal" : "Event";
            bool isEvent = type == "Event";
            if ((type != "Normal" && !isEvent) || !ValidKey(key) || !missionKeys.Add(key)
                || (isEvent ? !events.ContainsKey(eventKey) : eventKey.Length != 0)
                || !DataKeys.Contains(data) || period is not ("Total" or "Event" or "Daily" or "Weekly")
                || !decimal.TryParse(Text(row, "Target"), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal target)
                || target <= 0 || target > 1_000_000_000 || (data == "AttendanceDays" && target != decimal.Truncate(target))) return null;
            var amounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string token in Text(row, "Rewards").Split(';'))
            {
                var reward = token.Split(':');
                if (reward.Length != 2 || !MailRewards.IsCurrency(reward[0])
                    || !int.TryParse(reward[1], NumberStyles.None, CultureInfo.InvariantCulture, out int amount) || amount <= 0
                    || !amounts.TryAdd(reward[0], amount)) return null;
            }
            missions.Add(new Mission(isEvent, eventKey, key, data, period, target,
                amounts.GetValueOrDefault("Gold"), amounts.GetValueOrDefault("Diamond"), amounts.GetValueOrDefault("Stamina")));
        }
        // 열 한도: 열린 미션이 남길 수 있는 최대 항목(일·주간은 현재+직전 기간)이 4,000바이트 안에 들어가야 한다.
        int bytes = 2 + missions.Where(m => m.Open).Sum(m => (m.Period is "Daily" or "Weekly" ? 2 : 1)
            * (Encoding.UTF8.GetByteCount(m.EventKey + m.MissionKey) + EntryOverhead));
        return bytes <= EconomyService.StringColumnByteLimit ? new Catalog(events, missions) : null;
    }

    // "이벤트/미션/yyyy-MM-dd":{"progress":…,"visit":"yyyy-MM-dd"}, 항목 하나의 키 외 길이 상한(소수 진행 여유 포함).
    internal const int EntryOverhead = 100;

    private static bool ValidKey(string key) => !string.IsNullOrWhiteSpace(key) && key.Length <= MaxKeyLength && !key.Contains('/');
}
