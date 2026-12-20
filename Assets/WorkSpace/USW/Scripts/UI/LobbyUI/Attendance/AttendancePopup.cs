using System;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;

/// <summary>
/// 7-day attendance popup: days 1-6 in a 2x3 grid and a featured day 7 on the right.
/// Tapping an eligible card claims the next attendance reward. AttendancePresenter decides every state and text.
/// </summary>
public sealed class AttendancePopup : UI_Base
{
    [SerializeField] private AttendanceConfig _config;
    [SerializeField] private TMP_Text _title;
    [SerializeField] private TMP_Text _status;
    [SerializeField] private TMP_Text _footer;
    [SerializeField] private AttendanceDaySlot[] _slots = new AttendanceDaySlot[AttendanceConfig.CycleDays];
    [SerializeField] private Sprite _goldIcon;
    [SerializeField] private Sprite _diamondIcon;
    [SerializeField] private Sprite _staminaIcon;

    [SerializeField] private string _eventKey;

    private AttendancePresenter _presenterValue;
    // Awake보다 먼저 이벤트를 묶거나 서비스를 물을 수 있다.
    private AttendancePresenter _presenter => _presenterValue ??= new AttendancePresenter(this, _config, _eventKey);

    public string[] BoundMissionKeys => _presenter.BoundMissionKeys;
    public void BindEvent(string eventKey) => _presenter.BindEvent(eventKey);

    /// <summary>Raised after a successful grant so the lobby can refresh badges.</summary>
    public event Action OnClaimed;
    /// <summary>Attendance flow; created from the authored config.</summary>
    public AttendanceService Service => _presenter.Service;

    protected override void Awake()
    {
        base.Awake();
        for (int i = 0; i < _slots.Length; i++)
        {
            int day = i + 1;
            if (_slots[i] != null && _slots[i].Button != null) _slots[i].Button.onClick.AddListener(() => _presenter.PressSlot(day));
        }
        if (_title != null) _title.text = L10n.Get("attendance_title");
        SetFooter(L10n.Get("attendance_cycle_footer"));
    }

    /// <inheritdoc />
    public override void Open()
    {
        base.Open();
        _presenter.Open();
    }

    /// <inheritdoc />
    public override async UniTask CloseAsync()
    {
        await base.CloseAsync();
        foreach (var slot in _slots) slot?.StopEffects();
    }

    private void Update() => _presenter.Tick();

    /// <summary>창이 떠 있는지.</summary>
    public bool IsShown => _canvas == null || _canvas.enabled;
    public int SlotCount => _slots.Length;
    public AttendanceDaySlot.State SlotState(int day) => _slots[day - 1].Current;

    /// <summary>칸 하나를 켜고 채운다. rewardText가 있으면 수량 대신 그 문구를 쓴다.</summary>
    public void ShowSlot(int index, int label, Sprite icon, int amount, AttendanceDaySlot.State state, string rewardText = null)
    {
        var slot = _slots[index];
        if (slot == null) return;
        slot.gameObject.SetActive(true);
        slot.Bind(label, icon, amount, state);
        if (rewardText != null) slot.SetRewardText(rewardText);
    }

    public void HideSlotsFrom(int index)
    {
        for (int i = index; i < _slots.Length; i++) if (_slots[i] != null) _slots[i].gameObject.SetActive(false);
    }

    public void PlayRefused(int day) => _slots[day - 1].PlayRefused();

    public void PlayClaimed(int day)
    {
        _slots[day - 1].PlayClaimed();
        OnClaimed?.Invoke();
    }

    public Sprite IconFor(MailRewardConfig.Currency currency) => currency switch
    {
        MailRewardConfig.Currency.Gold => _goldIcon,
        MailRewardConfig.Currency.Diamond => _diamondIcon,
        _ => _staminaIcon
    };

    public void SetFooter(string text) { if (_footer != null) _footer.text = text; }
    public void SetStatus(string text) { if (_status != null) _status.text = text; }
}
