using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using VContainer;

/// <summary>
/// Lobby account center: member code copy, Google link, logout and push consent/OS state.
/// Also surfaces save-sync recovery only while account data has an unsaved or conflicting change.
/// </summary>
public sealed class AccountPopup : UI_Base
{
    private static readonly Color ToggleOn = new(1f, .74f, .26f, 1);
    private static readonly Color ToggleOff = new(.24f, .20f, .36f, 1);
    private static readonly Color ToggleOnLabel = new(.20f, .12f, .02f, 1);
    private static readonly Color ToggleOffLabel = new(.84f, .80f, .95f, 1);
    private const float PanelHeight = 880;
    private const float PanelHeightWithSync = 1000;

    [Inject] private AccountSettingsService _account;
    [Inject] private DeviceSettingsService _device;
    [Inject] private AccountSwitchService _switch;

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

    private bool _busy;
    private bool _confirmServer;
    private bool _confirmLogout;

    protected override void Awake()
    {
        base.Awake();
        _copy?.onClick.AddListener(CopyMemberCode);
        _google?.onClick.AddListener(() => LinkGoogleAsync().Forget());
        _pushToggle?.onClick.AddListener(TogglePush);
        _retrySave?.onClick.AddListener(() => RetrySaveAsync().Forget());
        _useServer?.onClick.AddListener(UseServerRecord);
        _changeAccount?.onClick.AddListener(Logout);
        if (Player.PlayerData != null) Player.PlayerData.OnSaveStatusChanged += RefreshSync;
    }

    private void OnDestroy()
    {
        if (Player.PlayerData != null) Player.PlayerData.OnSaveStatusChanged -= RefreshSync;
        _changeAccount?.onClick.RemoveListener(Logout);
    }

    /// <inheritdoc />
    public override void Open()
    {
        base.Open();
        _confirmServer = false; _confirmLogout = false; Message("");
        Refresh();
        LoadAsync().Forget();
    }

    private async UniTaskVoid LoadAsync()
    {
        if (_account == null) { Message(L10n.Get("account_load_error")); return; }
        string result = await _account.RefreshAsync(this.GetCancellationTokenOnDestroy());
        if (this == null) return;
        Refresh();
        if (!string.IsNullOrEmpty(result)) Message(result);
    }

    private void Refresh()
    {
        string code = _account?.MemberCode;
        if (_memberCode != null) _memberCode.text = string.IsNullOrEmpty(code) ? L10n.Get("account_login_needed") : code;
        bool linked = _account != null && _account.IsLinked;
        if (_googleLabel != null) _googleLabel.text = linked ? L10n.Get("account_google_linked") : L10n.Get("account_google_link");
        if (_googleStatus != null) { _googleStatus.text = ""; _googleStatus.gameObject.SetActive(false); }
        if (_googleLinkedMark != null) _googleLinkedMark.SetActive(linked);
        if (_google != null) _google.interactable = _account != null && _account.CanLink && !_busy;
        if (_changeAccount != null) _changeAccount.interactable = !_busy && (_switch == null || !_switch.IsBusy);
        if (_deleteAccount != null) _deleteAccount.interactable = !_busy && (_switch == null || !_switch.IsBusy);
        RefreshPush();
        RefreshSync();
    }

    private void RefreshPush()
    {
        if (_device == null) return;
        bool on = _device.PushConsent;
        if (_pushToggleBackground != null) _pushToggleBackground.color = on ? ToggleOn : ToggleOff;
        if (_pushToggleLabel != null) { _pushToggleLabel.text = L10n.Get(on ? "ui_on" : "ui_off"); _pushToggleLabel.color = on ? ToggleOnLabel : ToggleOffLabel; }
        if (_pushStatus != null) _pushStatus.text = _device.PushStatus;
    }

    private void RefreshSync()
    {
        var data = Player.PlayerData;
        bool show = data != null && (data.HasSaveConflict || (data.IsDirty && !string.IsNullOrEmpty(data.SaveStatus)));
        if (_syncRow != null) _syncRow.SetActive(show);
        if (_panel != null) _panel.sizeDelta = new Vector2(_panel.sizeDelta.x, show ? PanelHeightWithSync : PanelHeight);
        if (show && _syncStatus != null) _syncStatus.text = data.HasSaveConflict ? L10n.Get("account_sync_conflict") : L10n.GetFormatted("account_sync_status", data.SaveStatus);
    }

    private void CopyMemberCode()
    {
        string code = _account?.MemberCode;
        if (string.IsNullOrEmpty(code)) { Message(L10n.Get("account_login_needed_notice")); return; }
        GUIUtility.systemCopyBuffer = code; Message(L10n.Get("account_code_copied"));
    }

    private async UniTaskVoid LinkGoogleAsync()
    {
        if (_busy || _account == null) return;
        _busy = true; Refresh(); Message(L10n.Get("account_google_linking"));
        try
        {
            string result = await _account.LinkGoogleAsync(this.GetCancellationTokenOnDestroy());
            if (this == null) return;
            Refresh(); Message(result);
        }
        finally { _busy = false; if (this != null) Refresh(); }
    }

    /// <inheritdoc />
    public override UniTask CloseAsync() => _busy || (_switch != null && _switch.IsBusy) ? UniTask.CompletedTask : base.CloseAsync();

    private void Logout()
    {
        if (_busy || _switch == null || _account == null) return;
        // 게스트는 로그아웃하면 다시 들어올 방법이 없어 연동된 계정만 허용한다.
        if (!_account.IsLinked)
        { Message(_account.CanLink ? L10n.Get("account_logout_need_link") : L10n.Get("account_loading")); return; }
        if (!_confirmLogout) { _confirmLogout = true; Message(L10n.Get("account_logout_confirm")); return; }
        _confirmLogout = false; LogoutAsync().Forget();
    }
    private async UniTaskVoid LogoutAsync()
    {
        _busy = true; Refresh(); Message(L10n.Get("account_logging_out_wait"));
        try
        {
            // 성공하면 씬이 바뀌며 이 팝업은 사라진다.
            string result = await _switch.LogoutAsync();
            if (this != null) Message(result);
        }
        finally { _busy = false; if (this != null) Refresh(); }
    }

    private void TogglePush()
    {
        if (_device == null) return;
        _device.SetPushConsent(!_device.PushConsent);
        RefreshPush();
        Message(_device.PushConsent ? L10n.Get("account_push_agreed") : L10n.Get("account_push_declined"));
    }

    private async UniTaskVoid RetrySaveAsync()
    {
        if (Player.PlayerData == null) return;
        Message(L10n.Get("save_saving"));
        bool saved = await Player.PlayerData.TrySaveAsync();
        if (this == null) return;
        RefreshSync(); Message(saved ? L10n.Get("account_saved") : Player.PlayerData.SaveStatus);
    }

    private void UseServerRecord()
    {
        var data = Player.PlayerData;
        if (data == null || !data.HasSaveConflict) { Message(L10n.Get("account_no_conflict")); return; }
        if (!_confirmServer) { _confirmServer = true; Message(L10n.Get("account_use_server_confirm")); return; }
        _confirmServer = false;
        bool applied = data.AcceptServerAfterConflict();
        RefreshSync();
        Message(applied ? L10n.Get("account_server_applied") : L10n.Get("save_reconnect_first"));
    }

    // Returning from the OS notification permission dialog or browser updates the shown state.
    private void OnApplicationFocus(bool focus) { if (focus && _canvas != null && _canvas.enabled) RefreshPush(); }

    private void Message(string text) { if (_message != null) _message.text = text; }
}
