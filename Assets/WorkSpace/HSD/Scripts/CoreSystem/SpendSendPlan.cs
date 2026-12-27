using System;
using System.Collections.Generic;

/// <summary>
/// 소비 대기열(SpendQueue)의 전송 판정. Unity에 의존하지 않아 run-tests.mjs의 cs:queue-retry로 검사한다.
/// 서버가 묶음으로 받는다고 알린 행동만 spend_batch로 묶고, 나머지는 서버에 이미 있는 단건 행동으로 하나씩 보낸다.
/// 그래서 이미 배포된 행동을 즉시 표시로 바꿀 때는 앱 빌드만 있으면 된다(2026-12-20 사용자 결정).
/// </summary>
internal static class SpendSendPlan
{
    /// <summary>앞에서부터 한 요청으로 보낼 개수. 순서를 지키려고 묶을 수 없는 행동을 만나면 거기서 끊는다.</summary>
    internal static int Take(IReadOnlyList<string> operations, ICollection<string> batched, int max)
    {
        int count = 0;
        while (count < operations.Count && count < max && batched.Contains(operations[count])) count++;
        return count == 0 ? Math.Min(operations.Count, 1) : count;
    }

    /// <summary>최종 거절이면 그 앞에서 확정된 항목 수, 아니면 null. 묶음 전체를 읽기 전에 거절된 답(닫힌 펑션, 잘못된 요청)과 단건 거절은 0이다.
    /// 거절 위치가 없거나 범위를 벗어난 rejected는 어디까지 확정됐는지 모르므로 거절로 보지 않고 같은 요청을 다시 보낸다.</summary>
    internal static int? RefusedAt(string status, int? index, int count)
    {
        if (status == "rejected") return index >= 0 && index < count ? index : null;
        return status == "committed" || EconomyRetryGate.IsUnconfirmed(status) ? null : 0;
    }
}
