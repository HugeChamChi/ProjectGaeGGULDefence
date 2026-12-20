using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>계정 화면의 구글 연동, 로그아웃, 푸시 동의, 저장 충돌 복구를 처리한다. 글자와 버튼은 AccountPopup이 맡는다.</summary>
public sealed class AccountPresenter
{
    private readonly AccountPopup _view;
    private readonly AccountSettingsService _account;
    private readonly DeviceSettingsService _device;
    private readonly AccountSwitchService _switch;
    private bool _busy;
    private bool _confirmServer;
    private bool _confirmLogout;

    public AccountPresenter(AccountPopup view, AccountSettingsService account, DeviceSettingsService device, AccountSwitchService accountSwitch)
    {
        _view = view; _account = account; _device = device; _switch = accountSwitch;
    }

    /// <summary>연동이나 로그아웃이 진행 중이면 닫지 못한다.</summary>
    public bool CanClose => !_busy && !_switch.IsBusy;

    public void Connect()
    {
        if (Player.PlayerData != null) Player.PlayerData.OnSaveStatusChanged += RefreshSync;
    }

    public void Disconnect()
    {
        if (Player.PlayerData != null) Player.PlayerData.OnSaveStatusChanged -= RefreshSync;
    }

    public void Open()
    {
        _confirmServer = false; _confirmLogout = false; _view.ShowMessage("");
        Refresh();
        LoadAsync().Forget();
    }

    private async UniTaskVoid LoadAsync()
    {
        string result = await _account.RefreshAsync(_view.GetCancellationTokenOnDestroy());
        if (_view == null) return;
        Refresh();
        if (!string.IsNullOrEmpty(result)) _view.ShowMessage(result);
    }

    private void Refresh()
    {
        string code = _account.MemberCode;
        _view.ShowMemberCode(string.IsNullOrEmpty(code) ? L10n.Get("account_login_needed") : code);
        _view.ShowGoogle(_account.IsLinked, _account.CanLink && !_busy);
        _view.SetAccountChangeEnabled(CanClose);
        RefreshPush();
        RefreshSync();
    }

    public void RefreshPush() => _view.ShowPush(_device.PushConsent, _device.PushStatus);

    private void RefreshSync()
    {
        var data = Player.PlayerData;
        bool show = data != null && (data.HasSaveConflict || (data.IsDirty && !string.IsNullOrEmpty(data.SaveStatus)));
        _view.ShowSync(show, !show ? "" : data.HasSaveConflict ? L10n.Get("account_sync_conflict") : L10n.GetFormatted("account_sync_status", data.SaveStatus));
    }

    public void CopyMemberCode()
    {
        string code = _account.MemberCode;
        if (string.IsNullOrEmpty(code)) { _view.ShowMessage(L10n.Get("account_login_needed_notice")); return; }
        GUIUtility.systemCopyBuffer = code; _view.ShowMessage(L10n.Get("account_code_copied"));
    }

    public void LinkGoogle() => LinkGoogleAsync().Forget();

    private async UniTaskVoid LinkGoogleAsync()
    {
        if (_busy) return;
        _busy = true; Refresh(); _view.ShowMessage(L10n.Get("account_google_linking"));
        try
        {
            string result = await _account.LinkGoogleAsync(_view.GetCancellationTokenOnDestroy());
            if (_view == null) return;
            Refresh(); _view.ShowMessage(result);
        }
        finally { _busy = false; if (_view != null) Refresh(); }
    }

    public void Logout()
    {
        if (_busy) return;
        // 게스트는 로그아웃하면 다시 들어올 방법이 없어 연동된 계정만 허용한다.
        if (!_account.IsLinked)
        { _view.ShowMessage(_account.CanLink ? L10n.Get("account_logout_need_link") : L10n.Get("account_loading")); return; }
        if (!_confirmLogout) { _confirmLogout = true; _view.ShowMessage(L10n.Get("account_logout_confirm")); return; }
        _confirmLogout = false; LogoutAsync().Forget();
    }

    private async UniTaskVoid LogoutAsync()
    {
        _busy = true; Refresh(); _view.ShowMessage(L10n.Get("account_logging_out_wait"));
        try
        {
            // 성공하면 씬이 바뀌며 이 팝업은 사라진다.
            string result = await _switch.LogoutAsync();
            if (_view != null) _view.ShowMessage(result);
        }
        finally { _busy = false; if (_view != null) Refresh(); }
    }

    public void TogglePush()
    {
        _device.SetPushConsent(!_device.PushConsent);
        RefreshPush();
        _view.ShowMessage(_device.PushConsent ? L10n.Get("account_push_agreed") : L10n.Get("account_push_declined"));
    }

    public void RetrySave() => RetrySaveAsync().Forget();

    private async UniTaskVoid RetrySaveAsync()
    {
        if (Player.PlayerData == null) return;
        _view.ShowMessage(L10n.Get("save_saving"));
        bool saved = await Player.PlayerData.TrySaveAsync();
        if (_view == null) return;
        RefreshSync(); _view.ShowMessage(saved ? L10n.Get("account_saved") : Player.PlayerData.SaveStatus);
    }

    public void UseServerRecord()
    {
        var data = Player.PlayerData;
        if (data == null || !data.HasSaveConflict) { _view.ShowMessage(L10n.Get("account_no_conflict")); return; }
        if (!_confirmServer) { _confirmServer = true; _view.ShowMessage(L10n.Get("account_use_server_confirm")); return; }
        _confirmServer = false;
        bool applied = data.AcceptServerAfterConflict();
        RefreshSync();
        _view.ShowMessage(applied ? L10n.Get("account_server_applied") : L10n.Get("save_reconnect_first"));
    }
}
