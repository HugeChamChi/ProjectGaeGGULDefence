using System;
using System.Linq;
using Cysharp.Threading.Tasks;
using GGD.Events;
using UnityEngine;

/// <summary>출석 보상과 이벤트 미션의 상태를 계산해 칸에 넣고 수령을 처리한다. 칸과 연출은 AttendancePopup이 맡는다.</summary>
public sealed class AttendancePresenter
{
    private const float CountdownRefreshSeconds = 1f;
    // 열려 있는 동안 실패한 서버 진행 조회의 자동 재시도는 최대 3회(비용 규칙 R3). 열 때와 날짜가 바뀔 때 다시 센다.
    private const int MaxAutoProgressRetries = 3;

    private readonly AttendancePopup _view;
    private readonly AttendanceConfig _config;
    private string _eventKey;
    private MissionDefinition[] _missions = Array.Empty<MissionDefinition>();
    private bool _timeReady;
    private bool _claiming;
    private bool _refreshingProgress;
    private string _renderedDay;
    private float _nextCountdown;
    private float _nextProgressSync;
    private int _progressRetries;
    private string _notice;

    public AttendancePresenter(AttendancePopup view, AttendanceConfig config, string eventKey)
    {
        _view = view; _config = config; _eventKey = eventKey;
        Service = new AttendanceService(config);
    }

    /// <summary>Attendance flow; created from the authored config.</summary>
    public AttendanceService Service { get; }
    public string[] BoundMissionKeys => _missions.Select(m => m.MissionKey).ToArray();

    private bool MissionMode => EventMissions.Missions.Length > 0 && (!EconomyGateway.Enabled || !string.IsNullOrEmpty(_eventKey));

    public void BindEvent(string eventKey) { _eventKey = eventKey; Render(); }

    public void Open()
    {
        _notice = null; _timeReady = Service.UseSynchronizedClock(); Render();
        _progressRetries = 0;
        if (EconomyGateway.Enabled && !MissionMode) RefreshServerProgressAsync().Forget();
        if (EconomyGateway.Enabled && MissionMode) RefreshMissionStatusAsync().Forget();
    }

    // 보호 빌드 미션: 서버 진행·수령 대상을 받은 뒤 다시 그린다(조회도 서버 방문으로 출석 진행을 기록한다).
    private UniTaskVoid RefreshMissionStatusAsync() => RefreshFromServerAsync(() => EconomyGateway.LoadMissionStatusAsync(Player.PlayerData));
    private UniTaskVoid RefreshServerProgressAsync() => RefreshFromServerAsync(() => Service.RefreshServerProgressAsync());

    private async UniTaskVoid RefreshFromServerAsync(Func<UniTask> load)
    {
        if (_refreshingProgress) return;
        _refreshingProgress = true;
        _nextProgressSync = Time.unscaledTime + 15f;
        try
        {
            await load();
            if (_view != null && _view.IsShown) Render();
        }
        finally { _refreshingProgress = false; }
    }

    // ── 수령 ───────────────────────────────────────────────────

    /// <summary>칸을 눌렀다. day는 1부터 센다.</summary>
    public void PressSlot(int day)
    {
        if (_claiming) return;
        var current = _view.SlotState(day);
        if (MissionMode)
        {
            if (!_timeReady || day > _missions.Length || current != AttendanceDaySlot.State.Claimable) { _view.PlayRefused(day); return; }
            ClaimAsync(day).Forget(); return;
        }
        var status = CurrentStatus();
        if (!_timeReady || status.ClaimableDay != day)
        {
            _view.PlayRefused(day);
            _notice = !_timeReady ? null
                : current == AttendanceDaySlot.State.Claimed ? L10n.Get("attendance_already_claimed")
                : status.ClaimedToday ? L10n.Get("attendance_claimed_today")
                : L10n.GetFormatted("attendance_not_yet", day);
            Render();
            return;
        }
        ClaimAsync().Forget();
    }

    private async UniTaskVoid ClaimAsync(int missionSlot = 0)
    {
        _claiming = true; _view.SetStatus(L10n.Get("attendance_claiming"));
        try
        {
            var (result, day) = await Service.ClaimAsync(_view.GetCancellationTokenOnDestroy(), missionSlot > 0 ? _missions[missionSlot - 1].MissionKey : null);
            if (missionSlot > 0 && day > 0) day = missionSlot;
            if (_view == null) return;
            _timeReady = Service.LastServerUtc != null;
            _notice = result switch
            {
                AttendanceService.ClaimResult.Claimed => L10n.GetFormatted("attendance_claimed", day, RewardText(day)),
                AttendanceService.ClaimResult.ClaimedSavePending => L10n.GetFormatted("attendance_claimed_saving", day, RewardText(day)),
                AttendanceService.ClaimResult.AlreadyClaimed => L10n.Get("attendance_claimed_today"),
                AttendanceService.ClaimResult.TimeUnavailable => L10n.Get("attendance_time_failed"),
                AttendanceService.ClaimResult.Invalid => L10n.Get("attendance_bad_config"),
                AttendanceService.ClaimResult.NotComplete => L10n.Get("attendance_not_complete"),
                AttendanceService.ClaimResult.PeriodClosed => L10n.Get("attendance_closed"),
                _ => L10n.Get("attendance_account_loading")
            };
            Render();
            if (day > 0) _view.PlayClaimed(day);
        }
        catch (OperationCanceledException) { }
        finally { _claiming = false; }
    }

    private AttendanceRules.Status CurrentStatus() => _timeReady ? Service.Evaluate() : default;

    // ── 표시 ───────────────────────────────────────────────────

    private void Render()
    {
        if (MissionMode) { RenderMissions(); return; }
        _view.SetFooter(L10n.Get("attendance_cycle_footer"));
        var status = CurrentStatus();
        _renderedDay = _timeReady && _config != null ? _config.DayKey(Service.EstimatedServerUtc) : null;
        var rewards = EconomyGateway.Enabled ? Service.ServerRewards : _config?.Rewards;
        for (int i = 0; i < _view.SlotCount; i++)
        {
            var reward = rewards != null && i < rewards.Length ? rewards[i] : null;
            var state = i < status.Claimed ? AttendanceDaySlot.State.Claimed
                : i + 1 == status.ClaimableDay ? AttendanceDaySlot.State.Claimable
                : AttendanceDaySlot.State.Locked;
            if (reward?.Items != null && reward.Items.Length > 0 && _config.RewardCatalog != null)
            {
                var first = _config.RewardCatalog.Find(reward.Items[0].RewardId);
                _view.ShowSlot(i, i + 1, first.Icon != null ? first.Icon : first.Type == RewardType.Currency ? _view.IconFor((MailRewardConfig.Currency)(first.TargetId - 1)) : null,
                    reward.Items[0].Amount, state, DescribeItems(reward.Items));
            }
            else _view.ShowSlot(i, i + 1, reward != null ? _view.IconFor(reward.Currency) : null, reward?.Amount ?? 0, state);
        }
        _view.SetStatus(StatusText(status));
    }

    private void RenderMissions()
    {
        _view.SetFooter(L10n.Get("attendance_footer"));
        if (EconomyGateway.Enabled && !Player.PlayerData.HasServerMissions)
        {
            _renderedDay = _config?.DayKey(Service.EstimatedServerUtc);
            _missions = Array.Empty<MissionDefinition>();
            _view.HideSlotsFrom(0);
            _view.SetStatus(L10n.Get("attendance_mission_loading"));
            return;
        }
        if (!_timeReady) { _view.SetStatus(L10n.Get("attendance_time_loading")); return; }
        var now = new DateTimeOffset(Service.EstimatedServerUtc, TimeSpan.Zero);
        _renderedDay = AttendanceEventRuntime.DayKey(now);
        try { _missions = AttendanceMissionData.Resolve(_eventKey, now, _view.SlotCount); }
        catch (InvalidOperationException error)
        {
            _missions = Array.Empty<MissionDefinition>();
            _view.SetStatus(error.Message);
            _view.HideSlotsFrom(0);
            return;
        }
        for (int i = 0; i < _missions.Length && i < _view.SlotCount; i++)
        {
            var mission = _missions[i];
            var saved = EconomyGateway.Enabled ? Player.PlayerData.ServerMission(mission.MissionKey) : EventMissions.State(Player.PlayerData.Data, mission, now);
            var state = saved?.claimed == true ? AttendanceDaySlot.State.Claimed
                : (saved?.progress ?? 0) >= mission.Target ? AttendanceDaySlot.State.Claimable : AttendanceDaySlot.State.Locked;
            var reward = mission.Rewards[0];
            var currency = reward.itemId == "Gold" ? MailRewardConfig.Currency.Gold
                : reward.itemId == "Diamond" ? MailRewardConfig.Currency.Diamond : MailRewardConfig.Currency.Stamina;
            _view.ShowSlot(i, (int)mission.Target, _view.IconFor(currency), reward.amount, state,
                mission.Rewards.Length > 1 ? string.Join("\n", mission.Rewards.Select(r => $"{MissionRewardName(r.itemId)} {r.amount:N0}")) : null);
        }
        _view.HideSlotsFrom(_missions.Length);
        _view.SetStatus(_notice ?? (_missions.Length == 0 ? L10n.Get("attendance_no_mission") : L10n.Get("attendance_mission_guide")));
    }

    private string StatusText(AttendanceRules.Status status)
    {
        if (_config == null || (!EconomyGateway.Enabled && !_config.IsValid)) return L10n.Get("attendance_bad_config");
        if (EconomyGateway.Enabled && Service.ServerRewards == null) return L10n.Get("attendance_reward_loading");
        if (!_timeReady || Player.PlayerData?.Data == null) return _notice ?? "";
        string prefix = string.IsNullOrEmpty(_notice) ? "" : _notice + "\n";
        if (status.CanClaim) return prefix + L10n.GetFormatted("attendance_claim_guide", status.ClaimableDay);
        if (status.ClaimedToday) return prefix + L10n.GetFormatted("attendance_done_next", Countdown());
        return prefix + L10n.Get("attendance_date_blocked");
    }

    private string Countdown()
    {
        var left = _config.NextReset(Service.EstimatedServerUtc) - Service.EstimatedServerUtc;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        return $"{(int)left.TotalHours:00}:{left.Minutes:00}:{left.Seconds:00}";
    }

    /// <summary>열려 있는 동안 1초마다 남은 시간과 날짜 변경을 확인한다.</summary>
    public void Tick()
    {
        if (_claiming || !_view.IsShown || Time.unscaledTime < _nextCountdown) return;
        _nextCountdown = Time.unscaledTime + CountdownRefreshSeconds;
        bool wasReady = _timeReady;
        _timeReady = Service.UseSynchronizedClock();
        if (!_timeReady) { if (wasReady) Render(); return; }
        if (!wasReady) { Render(); return; }
        // Crossing the reset boundary while open re-evaluates the new day; otherwise only the countdown text changes.
        if (EconomyGateway.Enabled && !MissionMode && _config != null && Time.unscaledTime >= _nextProgressSync
            && _progressRetries < MaxAutoProgressRetries
            && (Service.ServerRewards == null || Player.PlayerData.Data?.AttendanceLastVisitDay != _config.DayKey(Service.EstimatedServerUtc)))
        { _progressRetries++; RefreshServerProgressAsync().Forget(); }
        // 서버 미션 조회가 실패했으면 15초마다 다시 묻는다(최대 3회).
        if (EconomyGateway.Enabled && MissionMode && !Player.PlayerData.HasServerMissions && Time.unscaledTime >= _nextProgressSync
            && _progressRetries < MaxAutoProgressRetries)
        { _progressRetries++; RefreshMissionStatusAsync().Forget(); }
        if (_config != null && _config.DayKey(Service.EstimatedServerUtc) != _renderedDay)
        {
            _notice = null; _progressRetries = 0; Render();
            if (EconomyGateway.Enabled && MissionMode && Time.unscaledTime >= _nextProgressSync) RefreshMissionStatusAsync().Forget();
        }
        else if (CurrentStatus().ClaimedToday) _view.SetStatus(StatusText(CurrentStatus()));
    }

    // ── 보상 문구 ──────────────────────────────────────────────

    private string RewardText(int day)
    {
        if (MissionMode) return string.Join(" + ", _missions[day - 1].Rewards.Select(r => $"{MissionRewardName(r.itemId)} {r.amount:N0}"));
        var reward = (EconomyGateway.Enabled ? Service.ServerRewards : _config.Rewards)?[day - 1];
        if (reward == null) return "";
        if (reward.Items != null && reward.Items.Length > 0) return DescribeItems(reward.Items);
        string name = reward.Currency switch { MailRewardConfig.Currency.Gold => L10n.Get("currency_gold"), MailRewardConfig.Currency.Diamond => L10n.Get("currency_diamond"), _ => L10n.Get("currency_stamina") };
        return $"{name} {reward.Amount:N0}";
    }

    private static string MissionRewardName(string itemId) => itemId switch
    {
        "Gold" => L10n.Get("currency_gold"),
        "Diamond" => L10n.Get("currency_diamond"),
        "Stamina" => L10n.Get("currency_stamina"),
        _ => itemId
    };

    private string DescribeItems(RewardAmount[] items)
    {
        var text = new System.Text.StringBuilder();
        foreach (var item in items)
        {
            if (text.Length > 0) text.Append("\n");
            text.Append(L10n.Get(_config.RewardCatalog.Find(item.RewardId).NameKey)).Append(" x").Append(item.Amount);
        }
        return text.ToString();
    }
}
