using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using VContainer;

/// <summary>
/// Lobby account center: member code copy, Google link, logout and push consent/OS state.
/// Also surfaces save-sync recovery only while account data has an unsaved or conflicting change.
/// AccountPresenter owns every account action; this view only shows the result.
/// </summary>
public sealed class AccountPopup : UI_Base
{
    private static readonly Color ToggleOn = new(1f, .74f, .26f, 1);
    private static readonly Color ToggleOff = new(.24f, .20f, .36f, 1);
    private static readonly Color ToggleOnLabel = new(.20f, .12f, .02f, 1);
    private static readonly Color ToggleOffLabel = new(.84f, .80f, .95f, 1);
    private const float PanelHeight = 880;
    private const float PanelHeightWithSync = 1000;

    [SerializeField] private RectTransform _panel;
    [SerializeField] private TMP_Text _memberCode;
    [SerializeField] private Button _copy;
    [SerializeField] private Button _google;
    [SerializeField] private TMP_Text _googleLabel;
    [SerializeField] private TMP_Text _googleStatus;
    [SerializeField] private GameObject _googleLinkedMark;
    [SerializeField] private Button _pushToggle;
    [SerializeField] private Image _pushToggleBackground;
    [SerializeField] private TMP_Text _pushToggleLabel;
    [SerializeField] private TMP_Text _pushStatus;
    [SerializeField] private GameObject _syncRow;
    [SerializeField] private TMP_Text _syncStatus;
    [SerializeField] private Button _retrySave;
    [SerializeField] private Button _useServer;
    [SerializeField] private TMP_Text _message;
    [SerializeField] private Button _changeAccount;
    [SerializeField] private Button _deleteAccount;

    private AccountPresenter _presenter;

    [Inject]
    public void Construct(AccountSettingsService account, DeviceSettingsService device, AccountSwitchService accountSwitch) =>
        _presenter = new AccountPresenter(this, account, device, accountSwitch);

    protected override void Awake()
    {
        base.Awake();
        _copy?.onClick.AddListener(_presenter.CopyMemberCode);
        _google?.onClick.AddListener(_presenter.LinkGoogle);
        _pushToggle?.onClick.AddListener(_presenter.TogglePush);
        _retrySave?.onClick.AddListener(_presenter.RetrySave);
        _useServer?.onClick.AddListener(_presenter.UseServerRecord);
        _changeAccount?.onClick.AddListener(_presenter.Logout);
        _presenter.Connect();
    }

    private void OnDestroy() => _presenter?.Disconnect();

    /// <inheritdoc />
    public override void Open()
    {
        base.Open();
        _presenter.Open();
    }

    /// <inheritdoc />
    public override UniTask CloseAsync() => _presenter.CanClose ? base.CloseAsync() : UniTask.CompletedTask;

    // Returning from the OS notification permission dialog or browser updates the shown state.
    private void OnApplicationFocus(bool focus) { if (focus && _canvas != null && _canvas.enabled) _presenter.RefreshPush(); }

    public void ShowMemberCode(string code) { if (_memberCode != null) _memberCode.text = code; }

    public void ShowGoogle(bool linked, bool canLink)
    {
        if (_googleLabel != null) _googleLabel.text = linked ? L10n.Get("account_google_linked") : L10n.Get("account_google_link");
        if (_googleStatus != null) { _googleStatus.text = ""; _googleStatus.gameObject.SetActive(false); }
        if (_googleLinkedMark != null) _googleLinkedMark.SetActive(linked);
        if (_google != null) _google.interactable = canLink;
    }

    /// <summary>로그아웃과 계정 삭제 버튼.</summary>
    public void SetAccountChangeEnabled(bool enabled)
    {
        if (_changeAccount != null) _changeAccount.interactable = enabled;
        if (_deleteAccount != null) _deleteAccount.interactable = enabled;
    }

    public void ShowPush(bool on, string status)
    {
        if (_pushToggleBackground != null) _pushToggleBackground.color = on ? ToggleOn : ToggleOff;
        if (_pushToggleLabel != null) { _pushToggleLabel.text = L10n.Get(on ? "ui_on" : "ui_off"); _pushToggleLabel.color = on ? ToggleOnLabel : ToggleOffLabel; }
        if (_pushStatus != null) _pushStatus.text = status;
    }

    /// <summary>저장이 밀렸거나 충돌했을 때만 복구 줄을 펼친다.</summary>
    public void ShowSync(bool show, string status)
    {
        if (_syncRow != null) _syncRow.SetActive(show);
        if (_panel != null) _panel.sizeDelta = new Vector2(_panel.sizeDelta.x, show ? PanelHeightWithSync : PanelHeight);
        if (show && _syncStatus != null) _syncStatus.text = status;
    }

    public void ShowMessage(string text) { if (_message != null) _message.text = text; }
}
