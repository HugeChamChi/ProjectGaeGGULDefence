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

    /// <summary>단건으로 보낸 행동의 최종 거절. 목록에 없는 응답은 재시도하다가 전송을 멈추므로, 새 행동의 거절 사유를 꼭 더한다(서버 SpendBatch와 같게).</summary>
    internal static bool IsFinalRefusal(string status) => status is "invalid_request" or "operation_conflict" or "economy_limit"
        or "round_not_reached" or "reward_not_found" or "round_reward_not_configured"
        or "mission_not_complete" or "mission_not_found" or "mission_not_supported" or "mission_not_configured" or "mission_period_closed";
}
