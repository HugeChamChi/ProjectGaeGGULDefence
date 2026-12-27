using System;
using System.Globalization;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// Batch: a batch claim may use the previous day when a newer visit was recorded before the batch arrived.
internal sealed record AttendanceChange(string Day, int ClaimNumber = 0, bool Batch = false);
internal sealed record AttendanceReward(string Currency, int Amount);

internal static class Attendance
{
    internal const string Claim = "attendance_claim";
    private const string Visit = "attendance_visit";
    private const int CycleDays = 7;

    internal static string Day(DateTimeOffset now) => now.UtcDateTime.AddHours(4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static async Task<JObject> RecordVisitAsync(EconomyService economy, string owner, JObject snapshot,
        DateTimeOffset now, AttendanceReward[] rewards)
    {
        if ((string)snapshot["status"] != "ready" || rewards == null) return snapshot;
        string day = Day(now);
        if (day != (string)snapshot["snapshot"]["attendanceVisitDay"])
        {
            var result = await economy.CommitAsync(owner, new EconomyPlan(EconomyService.HashParts(Visit, owner, day),
                Visit, EconomyService.HashParts(day), Attendance: new AttendanceChange(day), ExpiresAt: EconomyService.DayMarkerExpiry(day)));
            if ((string)result["status"] == "committed") snapshot["snapshot"] = result["snapshot"];
        }
        snapshot["attendanceRewards"] = new JArray(Array.ConvertAll(rewards, reward => (JToken)new JObject
        {
            ["currency"] = reward.Currency, ["amount"] = reward.Amount
        }));
        return snapshot;
    }

    // claimDay: spend_batch claims carry the visit day they were shown on, so a batch sent just after reset still matches it.
    internal static async Task<JObject> ClaimAsync(EconomyService economy, string owner, JObject request,
        DateTimeOffset now, AttendanceReward[] rewards, string claimDay = null)
    {
        var attempt = economy.ReadRequestId(request["requestId"]);
        if (request["claimNumber"]?.Type != JTokenType.Integer || (long?)request["claimNumber"] is not (> 0 and <= int.MaxValue) || attempt == null)
            return EconomyService.Status("invalid_request");
        int number = (int)request["claimNumber"];
        string ordinal = number.ToString(CultureInfo.InvariantCulture);
        string key = EconomyService.HashParts(Claim, owner, ordinal);
        string input = EconomyService.HashParts(ordinal);
        var previous = await economy.ReadOperationAsync(key);
        if (previous == null && rewards == null) return EconomyService.Status("attendance_not_configured");
        string binding = await economy.BindClaimRequestAsync(owner, attempt, Claim, input);
        if (binding != null) return EconomyService.Status(binding);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Claim, input);
        if (economy.Expired(attempt)) return EconomyService.Status("request_expired");
        if (claimDay != null && claimDay != Day(now) && claimDay != Day(now.AddDays(-1)))
            return EconomyService.Status("attendance_not_available");
        var reward = rewards[(number - 1) % CycleDays];
        return await economy.CommitAsync(owner, new EconomyPlan(key, Claim, input,
            Diamond: reward.Currency == "Diamond" ? reward.Amount : 0, Gold: reward.Currency == "Gold" ? reward.Amount : 0,
            Stamina: reward.Currency == "Stamina" ? reward.Amount : 0, Attendance: new AttendanceChange(claimDay ?? Day(now), number, claimDay != null)));
    }

    internal static string Apply(EconomyState state, AttendanceChange change)
    {
        int order = string.CompareOrdinal(change.Day, state.AttendanceVisitDay);
        if (change.ClaimNumber == 0)
        {
            if (state.AttendanceVisits == int.MaxValue) return "economy_limit";
            state.AttendanceVisits++;
            if (order > 0) state.AttendanceVisitDay = change.Day;
        }
        else
        {
            if (order > 0 || (order < 0 && !change.Batch)
                || change.ClaimNumber - 1 != state.AttendanceClaims || change.ClaimNumber > state.AttendanceVisits)
                return "attendance_not_available";
            state.AttendanceClaims++;
            // A late batch claim used the latest visit's turn too, so the claim day follows the visit day.
            state.AttendanceClaimDay = state.AttendanceVisitDay;
        }
        return null;
    }

    internal static AttendanceReward[] ParseRewards(JToken node)
    {
        if (node is not JArray { Count: CycleDays } rows) return null;
        var rewards = new AttendanceReward[CycleDays];
        for (int i = 0; i < CycleDays; i++)
        {
            if (rows[i] is not JObject row || row["currency"]?.Type != JTokenType.String
                || (string)row["currency"] is not ("Gold" or "Diamond" or "Stamina")
                || row["amount"]?.Type != JTokenType.Integer || (long?)row["amount"] is not (> 0 and <= int.MaxValue)) return null;
            rewards[i] = new AttendanceReward((string)row["currency"], (int)row["amount"]);
        }
        return rewards;
    }
}
