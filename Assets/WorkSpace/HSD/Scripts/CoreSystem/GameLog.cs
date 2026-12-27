using System;
using BackEnd;
using GGD.BackendCharts;
using UnityEngine;

/// <summary>
/// 소프트런칭 분석용 뒤끝 게임 로그(2026-12-27). 종류와 키는 tools/backnd-mcp/GAME-LOG.md 표, node:game-log가 코드와 대조한다.
/// 한 번만 보내고 실패하면 버린다(요금 규칙 R3). 로그인 전에는 보내지 않는다. 메인 스레드에서 부른다.
/// 종류 이름에 차트와 같은 DEV_/LIVE_를 붙인다: 한 뒤끝 프로젝트에서 테스트 로그가 섞이지 않고, 보관 기간도 환경별로 따로 정해진다.
/// </summary>
public static class GameLog
{
    /// <summary>보관 일수. 뒤끝 문서상 종류별 첫 로그의 값으로 고정된다(콘솔 표시는 90이라 실제 적용은 미확인, GAME-LOG.md). 바꾸려면 종류 이름을 바꾼다.</summary>
    private const int ExpirationDays = 60;

    public static void Send(string type, Param param)
    {
        if (!Backend.IsLogin) return;
        // 정산·보상 처리 중간에서 부르므로 로그 실패가 호출한 쪽을 깨지 않게 삼킨다.
        try
        {
            param.Add("app_ver", Application.version);
            Backend.GameLog.InsertLogV2(ChartEnvironment.Prefix + type, param, ExpirationDays, bro =>
            {
                if (!bro.IsSuccess()) Debug.LogWarning($"[GameLog] {type} 실패: {bro.GetStatusCode()} {bro.GetMessage()}");
            });
        }
        catch (Exception error) { Debug.LogWarning($"[GameLog] {type} 보내지 못함: {error.Message}"); }
    }
}
