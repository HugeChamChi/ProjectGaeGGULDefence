using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>Server-time attendance flow over the account PlayerData snapshot. Never falls back to the device clock.</summary>
public sealed class AttendanceService
{
    /// <summary>Outcome of one claim attempt.</summary>
    public enum ClaimResult { Claimed, ClaimedSavePending, AlreadyClaimed, NotReady, TimeUnavailable, Invalid, NotComplete, PeriodClosed }

    private readonly PlayerDataController _data;
    private readonly Func<CancellationToken, UniTask<DateTime?>> _serverUtc;
    private readonly bool _usesSharedClock;
    private bool _busy;
    internal AttendanceConfig.Reward[] ServerRewards => _data.ServerAttendanceRewards;

    /// <summary>Authored rewards; null when the Resources asset is missing.</summary>
    public AttendanceConfig Config { get; }
    /// <summary>Last server UTC time and the realtime it was observed at, for countdown display.</summary>
    public DateTime? LastServerUtc { get; private set; }
    private float _observedAt;

    /// <summary>Uses Player.PlayerData and BACKND server time by default; tests supply both.</summary>
    public AttendanceService(AttendanceConfig config, PlayerDataController data = null, Func<CancellationToken, UniTask<DateTime?>> serverUtc = null)
    { Config = config; _data = data ?? Player.PlayerData; _usesSharedClock = serverUtc == null; _serverUtc = serverUtc ?? ServerClock.FetchUtcAsync; }

    /// <summary>Uses the server clock already synchronized by lobby initialization; performs no request or grant.</summary>
    public bool UseSynchronizedClock()
    {
        if (!_usesSharedClock) return LastServerUtc != null && _data.IsReady;
        if (!ServerClock.IsSynced || !_data.IsReady) return false;
        LastServerUtc = ServerClock.UtcNow; _observedAt = Time.realtimeSinceStartup;
        return true;
    }

    /// <summary>Progress currently held in the account snapshot.</summary>
    public AttendanceRules.Status Evaluate()
    {
        if (_data?.Data == null || Config == null || LastServerUtc == null) return default;
        string day = Config.DayKey(EstimatedServerUtc);
        var status = AttendanceRules.Evaluate(_data.Data, day);
        if (!EconomyGateway.Enabled) return status;
        if (ServerRewards == null || _data.Data.AttendanceLastVisitDay != day) return default;
        return status.ClaimableDay == 1 ? new AttendanceRules.Status(0, 1, false) : status;
    }

    internal UniTask<bool> RefreshServerProgressAsync() => EconomyGateway.RefreshAttendanceAsync(_data);

    /// <summary>Server time advanced locally since the last fetch.</summary>
    public DateTime EstimatedServerUtc => (LastServerUtc ?? DateTime.UtcNow).AddSeconds(Time.realtimeSinceStartup - _observedAt);

    /// <summary>Re-reads server time; false when it is unavailable.</summary>
    public async UniTask<bool> RefreshAsync(CancellationToken token)
    {
        var now = await _serverUtc(token);
        if (now == null) return false;
        LastServerUtc = now; _observedAt = Time.realtimeSinceStartup; return true;
    }

    /// <summary>Re-reads the account and server day, then grants today's reward once.</summary>
    public async UniTask<(ClaimResult result, int day)> ClaimAsync(CancellationToken token, string missionKey = null)
    {
        if (_busy) return (ClaimResult.NotReady, 0);
        if (missionKey == null && (Config == null || (!EconomyGateway.Enabled && !Config.IsValid))) return (ClaimResult.Invalid, 0);
        _busy = true;
        try
        {
            if (_data == null || !_data.IsReady) return (ClaimResult.NotReady, 0);
            if (EconomyGateway.Enabled)
            {
                if (missionKey != null)
                {
                    // 서버 대상 ID(이벤트/미션/기간)는 mission_status가 준다. 진행·기간·수령 여부는 서버가 판정한다.
                    string target = _data.ServerMissionTarget(missionKey);
                    if (target == null) return (ClaimResult.NotReady, 0);
                    string claimed = await EconomyGateway.ClaimMissionAsync(_data, target);
                    if (claimed == "committed") return (ClaimResult.Claimed, 1);
                    await EconomyGateway.LoadMissionStatusAsync(_data);
                    return (claimed switch
                    {
                        "mission_not_configured" or "mission_not_supported" or "mission_not_found" => ClaimResult.Invalid,
                        "mission_not_complete" => ClaimResult.NotComplete,
                        "mission_period_closed" => ClaimResult.PeriodClosed,
                        _ => ClaimResult.NotReady
                    }, 0);
                }
                int dayToClaim = Evaluate().ClaimableDay;
                if (dayToClaim == 0) return (ClaimResult.NotReady, 0);
                // 상점처럼 화면에 먼저 반영하고 spend_batch 대기열 순서로 확정한다. 자격·금액은 서버가 다시 판정한다.
                string queued = _data.Spend.ClaimAttendance(_data.Data.AttendanceLastVisitDay);
                if (queued == "queued") return (ClaimResult.Claimed, dayToClaim);
                if (queued != null) return (ClaimResult.NotReady, 0);
                int claimNumber = _data.ServerAttendanceClaims + 1;
                token.ThrowIfCancellationRequested();
                string result = await EconomyGateway.ClaimAttendanceAsync(_data, claimNumber);
                if (result == "committed") return (ClaimResult.Claimed, dayToClaim);
                if (result == "attendance_not_available")
                {
                    await RefreshServerProgressAsync();
                    return (ClaimResult.NotReady, 0);
                }
                return (result == "attendance_not_configured" ? ClaimResult.Invalid : ClaimResult.NotReady, 0);
            }
            int generation = _data.SessionGeneration;
            // Pick up a claim another device already saved before deciding.
            await _data.ResumeAsync();
            token.ThrowIfCancellationRequested();
            if (!_data.IsReady || !_data.OwnsSession(generation)) return (ClaimResult.NotReady, 0);
            bool clockReady = await RefreshAsync(token);
            token.ThrowIfCancellationRequested();
            if (!_data.IsReady || !_data.OwnsSession(generation)) return (ClaimResult.NotReady, 0);
            if (!clockReady) return (ClaimResult.TimeUnavailable, 0);
            if(missionKey!=null){
                var now=new DateTimeOffset(LastServerUtc.Value,TimeSpan.Zero);
                _data.VisitEventMissions(now);
                if(!_data.ClaimEventMission(missionKey,now))return (ClaimResult.AlreadyClaimed,0);
                bool savedMission=await _data.TrySaveAsync();
                if (!_data.OwnsSession(generation)) return (ClaimResult.NotReady, 0);
                return (savedMission?ClaimResult.Claimed:ClaimResult.ClaimedSavePending,1);
            }
            string today = Config.DayKey(LastServerUtc.Value);
            _data.RegisterAttendanceVisit(today);
            if (!AttendanceRules.Evaluate(_data.Data, today).CanClaim) return (ClaimResult.AlreadyClaimed, 0);
            int day = _data.TryClaimAttendance(Config, today);
            if (day == 0) return (ClaimResult.Invalid, 0);
            bool saved = await _data.TrySaveAsync();
            if (!_data.OwnsSession(generation)) return (ClaimResult.NotReady, 0);
            return (saved ? ClaimResult.Claimed : ClaimResult.ClaimedSavePending, day);
        }
        finally { _busy = false; }
    }
}
