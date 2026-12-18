using System;
using System.Linq;
using GGD.Events;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;

/// <summary>
/// 7-day attendance popup: days 1-6 in a 2x3 grid and a featured day 7 on the right.
/// Tapping an eligible card claims the next attendance reward.
/// </summary>
public sealed class AttendancePopup : UI_Base
{
    private const float CountdownRefreshSeconds = 1f;

    [SerializeField] private AttendanceConfig _config;
    [SerializeField] private TMP_Text _title;
    [SerializeField] private TMP_Text _status;
    [SerializeField] private TMP_Text _footer;
    [SerializeField] private AttendanceDaySlot[] _slots = new AttendanceDaySlot[AttendanceConfig.CycleDays];
    [SerializeField] private Sprite _goldIcon;
    [SerializeField] private Sprite _diamondIcon;
    [SerializeField] private Sprite _staminaIcon;

    private AttendanceService _service;
    private bool _timeReady;
    private bool _claiming;
    private bool _refreshingProgress;
    private string _renderedDay;
    private float _nextCountdown;
    private float _nextProgressSync;
    // 열려 있는 동안 실패한 서버 진행 조회의 자동 재시도는 최대 3회(비용 규칙 R3). 열 때와 날짜가 바뀔 때 다시 센다.
    private const int MaxAutoProgressRetries = 3;
    private int _progressRetries;
    private string _notice;
    [SerializeField] private string _eventKey;
    private MissionDefinition[] _missions=Array.Empty<MissionDefinition>();
    private bool MissionMode => EventMissions.Missions.Length > 0 && (!EconomyGateway.Enabled || !string.IsNullOrEmpty(_eventKey));
    public string[] BoundMissionKeys => _missions.Select(m=>m.MissionKey).ToArray();
    public void BindEvent(string eventKey){_eventKey=eventKey;Render();}


    /// <summary>Raised after a successful grant so the lobby can refresh badges.</summary>
    public event Action OnClaimed;
    /// <summary>Attendance flow; created from the authored config.</summary>
    public AttendanceService Service => _service ??= new AttendanceService(_config);

    protected override void Awake()
    {
        base.Awake();
        for (int i = 0; i < _slots.Length; i++)
        {
            int day = i + 1;
            if (_slots[i] != null && _slots[i].Button != null) _slots[i].Button.onClick.AddListener(() => OnSlotPressed(day));
        }
        if (_title != null) _title.text = L10n.Get("attendance_title");
        if (_footer != null) _footer.text = L10n.Get("attendance_cycle_footer");
    }

    /// <inheritdoc />
    public override void Open()
    {
        base.Open();
        _notice = null; _timeReady = Service.UseSynchronizedClock(); Render();
        _progressRetries = 0;
        if (EconomyGateway.Enabled && !MissionMode) RefreshServerProgressAsync().Forget();
        if (EconomyGateway.Enabled && MissionMode) RefreshMissionStatusAsync().Forget();
    }

    // 보호 빌드 미션: 서버 진행·수령 대상을 받은 뒤 다시 그린다(조회도 서버 방문으로 출석 진행을 기록한다).
    private async UniTaskVoid RefreshMissionStatusAsync()
    {
        if (_refreshingProgress) return;
        _refreshingProgress = true;
        _nextProgressSync = Time.unscaledTime + 15f;
        try
        {
            await EconomyGateway.LoadMissionStatusAsync(Player.PlayerData);
            if (this != null && (_canvas == null || _canvas.enabled)) Render();
        }
        finally { _refreshingProgress = false; }
    }

    private async UniTaskVoid RefreshServerProgressAsync()
    {
        if (_refreshingProgress) return;
        _refreshingProgress = true;
        _nextProgressSync = Time.unscaledTime + 15f;
        try
        {
            await Service.RefreshServerProgressAsync();
            if (this != null && (_canvas == null || _canvas.enabled)) Render();
        }
        finally { _refreshingProgress = false; }
    }

    /// <inheritdoc />
    public override async UniTask CloseAsync()
    {
        await base.CloseAsync();
        foreach (var slot in _slots) slot?.StopEffects();
    }

    private void OnSlotPressed(int day)
    {
        if (_claiming) return;
        var slot = _slots[day - 1];
        if(MissionMode){
            if(!_timeReady||day>_missions.Length||slot.Current!=AttendanceDaySlot.State.Claimable){slot.PlayRefused();return;}
            ClaimAsync(day).Forget();return;
        }
        var status = CurrentStatus();
        if (!_timeReady || status.ClaimableDay != day)
        {
            slot.PlayRefused();
            _notice = !_timeReady ? null
                : slot.Current == AttendanceDaySlot.State.Claimed ? L10n.Get("attendance_already_claimed")
                : status.ClaimedToday ? L10n.Get("attendance_claimed_today")
                : L10n.GetFormatted("attendance_not_yet", day);
            Render();
            return;
        }
        ClaimAsync().Forget();
    }

    private async UniTaskVoid ClaimAsync(int missionSlot=0)
    {
        _claiming = true; SetStatus(L10n.Get("attendance_claiming"));
        try
        {
            var (result, day) = await Service.ClaimAsync(this.GetCancellationTokenOnDestroy(), missionSlot>0?_missions[missionSlot-1].MissionKey:null);
            if(missionSlot>0&&day>0)day=missionSlot;
            if (this == null) return;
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
            if (day > 0) { _slots[day - 1].PlayClaimed(); OnClaimed?.Invoke(); }
        }
        catch (OperationCanceledException) { }
        finally { _claiming = false; }
    }

    private AttendanceRules.Status CurrentStatus() => _timeReady ? Service.Evaluate() : default;

    private void Render()
    {
        if(MissionMode){RenderMissions();return;}
        if (_footer != null) _footer.text = L10n.Get("attendance_cycle_footer");
        var status = CurrentStatus();
        _renderedDay = _timeReady && _config != null ? _config.DayKey(Service.EstimatedServerUtc) : null;
        var rewards = EconomyGateway.Enabled ? Service.ServerRewards : _config?.Rewards;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i] == null) continue;
            if (EconomyGateway.Enabled) _slots[i].gameObject.SetActive(true);
            var reward = rewards != null && i < rewards.Length ? rewards[i] : null;
            var state = i < status.Claimed ? AttendanceDaySlot.State.Claimed
                : i + 1 == status.ClaimableDay ? AttendanceDaySlot.State.Claimable
                : AttendanceDaySlot.State.Locked;
            _slots[i].Bind(i + 1, reward != null ? IconFor(reward.Currency) : null, reward?.Amount ?? 0, state);
            if (reward?.Items != null && reward.Items.Length > 0 && _config.RewardCatalog != null) {
                var first = _config.RewardCatalog.Find(reward.Items[0].RewardId);
                _slots[i].Bind(i + 1, first.Icon != null ? first.Icon : first.Type == RewardType.Currency ? IconFor((MailRewardConfig.Currency)(first.TargetId - 1)) : null, reward.Items[0].Amount, state);
                _slots[i].SetRewardText(DescribeItems(reward.Items));
            }
        }
        SetStatus(StatusText(status));
    }

    private void RenderMissions()
    {
        if (_footer != null) _footer.text = L10n.Get("attendance_footer");
        if (EconomyGateway.Enabled && !Player.PlayerData.HasServerMissions)
        {
            _renderedDay = _config?.DayKey(Service.EstimatedServerUtc);
            _missions = Array.Empty<MissionDefinition>();
            foreach (var slot in _slots) if (slot != null) slot.gameObject.SetActive(false);
            SetStatus(L10n.Get("attendance_mission_loading"));
            return;
        }
        if(!_timeReady){SetStatus(L10n.Get("attendance_time_loading"));return;}
        var now=new DateTimeOffset(Service.EstimatedServerUtc,TimeSpan.Zero);
        _renderedDay=AttendanceEventRuntime.DayKey(now);
        try{_missions=AttendanceMissionData.Resolve(_eventKey,now,_slots.Length);}
        catch(InvalidOperationException error){_missions=Array.Empty<MissionDefinition>();SetStatus(error.Message);foreach(var slot in _slots)slot?.gameObject.SetActive(false);return;}
        for(int i=0;i<_slots.Length;i++){
            var slot=_slots[i];if(slot==null)continue;slot.gameObject.SetActive(i<_missions.Length);if(i>=_missions.Length)continue;
            var m=_missions[i];var saved=EconomyGateway.Enabled?Player.PlayerData.ServerMission(m.MissionKey):EventMissions.State(Player.PlayerData.Data,m,now);
            var state=saved?.claimed==true?AttendanceDaySlot.State.Claimed:(saved?.progress??0)>=m.Target?AttendanceDaySlot.State.Claimable:AttendanceDaySlot.State.Locked;
            var reward=m.Rewards[0];var currency=reward.itemId=="Gold"?MailRewardConfig.Currency.Gold:reward.itemId=="Diamond"?MailRewardConfig.Currency.Diamond:MailRewardConfig.Currency.Stamina;
            slot.Bind((int)m.Target,IconFor(currency),reward.amount,state);
            if (m.Rewards.Length > 1)
                slot.SetRewardText(string.Join("\n", m.Rewards.Select(r => $"{MissionRewardName(r.itemId)} {r.amount:N0}")));
        }
        SetStatus(_notice??(_missions.Length==0?L10n.Get("attendance_no_mission"):L10n.Get("attendance_mission_guide")));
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

    private void Update()
    {
        if (_claiming || (_canvas != null && !_canvas.enabled) || Time.unscaledTime < _nextCountdown) return;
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
        else if (CurrentStatus().ClaimedToday) SetStatus(StatusText(CurrentStatus()));
    }

    private string RewardText(int day)
    {
        if(MissionMode)return string.Join(" + ",_missions[day-1].Rewards.Select(r=>$"{MissionRewardName(r.itemId)} {r.amount:N0}"));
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
        foreach (var item in items) {
            if (text.Length > 0) text.Append("\n");
            text.Append(L10n.Get(_config.RewardCatalog.Find(item.RewardId).NameKey)).Append(" x").Append(item.Amount);
        }
        return text.ToString();
    }

    private Sprite IconFor(MailRewardConfig.Currency currency) => currency switch
    {
        MailRewardConfig.Currency.Gold => _goldIcon,
        MailRewardConfig.Currency.Diamond => _diamondIcon,
        _ => _staminaIcon
    };

    private void SetStatus(string text) { if (_status != null) _status.text = text; }
}
