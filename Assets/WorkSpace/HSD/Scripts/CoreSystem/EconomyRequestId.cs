using System;
using System.Globalization;

/// <summary>
/// 서버 경제 요청·묶음·출격 ID(원장 보존 2단계, 2026-12-26). Unity에 의존하지 않아 run-tests.mjs의 cs:queue-retry로 검사한다.
/// 새 ID는 "v2.&lt;발급 영업일 yyyy-MM-dd&gt;.&lt;32자 hex&gt;"이고, 서버는 발급 영업일(KST 05시) 시작부터 30일 동안만 처음 실행한다(RequestId.Parse).
/// 이전 앱이 저장한 GUID(N) ID는 바꾸지 않고 그대로 다시 보낸다. 바꾸면 이미 확정된 요청이 새 요청이 되어 다시 차감된다.
/// </summary>
internal static class EconomyRequestId
{
    internal const int ValidDays = 30;

    /// <summary>KST 05시에 바뀌는 영업일. 서버 Attendance.Day, DailyShopManager.GetPeriodKey(일간)와 같다.</summary>
    internal static string Day(DateTime utc) => utc.AddHours(4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>새 ID. utc는 서버 시각 추정값(ServerClock.LastKnownUtcNow)이다. 서버는 다음 영업일까지의 오차를 받는다.</summary>
    internal static string New(DateTime utc) => From(Guid.NewGuid().ToString("N"), utc);

    /// <summary>재시도마다 같은 32자 hex(수령 해시)에 발급 영업일을 붙인다.</summary>
    internal static string From(string hex, DateTime utc) => "v2." + Day(utc) + "." + hex;

    /// <summary>보낼 수 있는 형식(v1 GUID 또는 v2)인지. v2면 서버가 새로 실행하지 않기 시작하는 시각(UTC)을, v1이면 null을 준다.</summary>
    internal static bool TryRead(string id, out DateTime? deadline)
    {
        deadline = null;
        if (id?.Length == 32) return Guid.TryParseExact(id, "N", out var v1) && v1 != Guid.Empty;
        if (id?.Length != 46 || !id.StartsWith("v2.", StringComparison.Ordinal) || id[13] != '.'
            || !DateTime.TryParseExact(id.Substring(3, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || day.Year < 2026 || day.Year > 9000 || !Guid.TryParseExact(id.Substring(14), "N", out var hex) || hex == Guid.Empty) return false;
        deadline = DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(-4).AddDays(ValidDays);
        return true;
    }

    internal static bool IsValid(string id) => TryRead(id, out _);

    /// <summary>
    /// 보관한 출격 예약을 새 전투에 다시 써도 되는지. 기한까지 하루 넘게 남아야 정산·광고까지 기한 안에 보낸다.
    /// v1은 앱이 기한을 모르므로(전환일 C 전에는 기한 없음) 그대로 쓴다.
    /// </summary>
    internal static bool IsFresh(string id, DateTime utcNow) =>
        TryRead(id, out var deadline) && (deadline == null || deadline.Value - utcNow > TimeSpan.FromDays(1));
}
