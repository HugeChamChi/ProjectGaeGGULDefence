using System;
using System.Collections.Generic;

/// <summary>
/// 경제 확정 대기열(강화·소비·전투 정산)이 함께 쓰는 재시도 판정. Unity에 의존하지 않아 run-tests.mjs의 cs:queue-retry로 검사한다.
/// 요청 하나(묶음·정산·광고 보너스)는 최초 전송과 자동 재시도 1회까지만 보낸다. 그래도 확정되지 않으면 Halted가 되어
/// 모든 대기열이 멈추고, 로비에서 BootScene으로 돌아가 계정 데이터부터 다시 받는다(2026-12-15 사용자 결정).
/// 저널과 요청 ID는 여기서 바꾸지 않는다. 같은 ID는 서버 원장이 한 번만 반영한다.
/// </summary>
internal sealed class EconomyRetryGate
{
    internal const int MaxSends = 2;

    private readonly Dictionary<string, (int Count, double NextAt)> _failures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _parked = new(StringComparer.Ordinal);
    private volatile bool _halted; // SDK 콜백 스레드에서도 켠다.

    /// <summary>자동 전송이 모두 멈춘 상태. 계정 데이터를 다시 받으면(Reset) 풀린다.</summary>
    internal bool Halted => _halted;

    /// <summary>이 요청을 보내기까지 남은 초. 0이면 지금 보낼 수 있고, null이면 다시 받기 전까지 보내지 않는다.</summary>
    internal double? Wait(string id, double now)
    {
        if (_halted || _parked.Contains(id)) return null;
        return _failures.TryGetValue(id, out var failure) ? Math.Max(0, failure.NextAt - now) : 0;
    }

    internal bool CanSend(string id, double now) => Wait(id, now) == 0;

    /// <summary>실제로 보낸 요청이 확정도 거절도 받지 못했을 때만 부른다. 순서 대기·세션 변경은 실패가 아니다.</summary>
    internal void Failed(string id, double now, double retryAfter)
    {
        int count = _failures.TryGetValue(id, out var failure) ? failure.Count + 1 : 1;
        _failures[id] = (count, now + retryAfter);
        if (count >= MaxSends) _halted = true;
    }

    /// <summary>서버가 확정하거나 최종 거절한 요청. 다른 요청의 실패 횟수는 그대로 둔다.</summary>
    internal void Resolved(string id) => _failures.Remove(id);

    /// <summary>점검·과다 호출처럼 재시도가 의미 없을 때 횟수와 관계없이 멈춘다.</summary>
    internal void Halt() => _halted = true;

    /// <summary>
    /// 다시 받은 뒤에도 실패한 전투 정산·광고 보너스를 이번 세션 동안 보류해, 정산 한 건 때문에 로비 진입이 막히거나 안내가 반복되지 않게 한다.
    /// 재화 사용(강화·소비) 요청은 보류하면 상점과 출격이 잠기므로 대상이 아니다.
    /// </summary>
    internal void ParkBattles()
    {
        foreach (string id in _failures.Keys)
            if (id.StartsWith("settle:", StringComparison.Ordinal) || id.StartsWith("ad:", StringComparison.Ordinal)) _parked.Add(id);
        foreach (string id in _parked) _failures.Remove(id);
    }

    /// <summary>서버가 확정도 거절도 하지 않은 답. 같은 요청 ID로 다시 보낸다. committed와 이것을 뺀 명시적 답은 모두 최종 거절이다.
    /// 거절 사유는 행동마다 늘어나므로 적지 않는다. 다시 보낼 답이 늘 때만 서버 SpendBatch.IsUnconfirmed와 함께 고친다.</summary>
    internal static bool IsUnconfirmed(string status) =>
        string.IsNullOrEmpty(status) || status is "retry" or "catalog_unavailable" or "account_not_ready" or "account_required";

    /// <summary>로그인 첫 조회를 한 번 더 보낼 실패인지. 서버가 retry를 답했거나 호출이 오류로 끝났을 때만이다.
    /// 다른 status는 다시 보내도 같고, 기다림 한도를 다 쓴 실패(timeout_)는 안내가 더 늦어지기만 한다.</summary>
    internal static bool CanRepeatRead(string status, string invokeError) =>
        status == "retry" || status == null && invokeError?.StartsWith("timeout_", StringComparison.Ordinal) != true;

    /// <summary>계정 데이터를 비우거나 새로 받을 때.</summary>
    internal void Reset()
    {
        _failures.Clear();
        _parked.Clear();
        _halted = false;
    }
}
