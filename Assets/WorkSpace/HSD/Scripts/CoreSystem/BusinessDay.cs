using System;
using System.Globalization;

/// <summary>
/// KST 05시에 바뀌는 영업일. 일일 초기화·상점·출석·미션·경제 요청 ID가 모두 이것을 쓰고, 서버 Attendance.Day와 같아야 한다(cs:queue-retry).
/// 날짜 문자열은 기기 언어와 관계없이 그레고리력 yyyy-MM-dd다.
/// </summary>
public static class BusinessDay
{
    public const int ResetHourKst = 5;
    private const int KstOffsetHours = 9;

    /// <summary>영업일 날짜(0시).</summary>
    public static DateTime Date(DateTime utc) => utc.AddHours(KstOffsetHours - ResetHourKst).Date;

    public static string Key(DateTime utc) => Format(Date(utc));

    /// <summary>영업일이 속한 주의 월요일(주간 초기화 = 월요일 05시).</summary>
    public static string WeekKey(DateTime utc)
    {
        var day = Date(utc);
        return Format(day.AddDays(-(((int)day.DayOfWeek + 6) % 7)));
    }

    /// <summary>영업일 날짜가 시작하는 UTC 시각.</summary>
    public static DateTime StartUtc(DateTime day) => DateTime.SpecifyKind(day.Date, DateTimeKind.Utc).AddHours(ResetHourKst - KstOffsetHours);

    /// <summary>다음 영업일이 시작하는 UTC 시각.</summary>
    public static DateTime NextStartUtc(DateTime utc) => StartUtc(Date(utc).AddDays(1));

    private static string Format(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
