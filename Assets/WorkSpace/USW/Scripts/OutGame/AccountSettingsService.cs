using System;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;

/// <summary>Authenticated account information and the explicit Google link request.</summary>
public sealed class AccountSettingsService
{
    private readonly GoogleIdentityAuth _identity;
    /// <summary>Uses the app-owned native Google account selector for explicit linking.</summary>
    public AccountSettingsService(GoogleIdentityAuth identity) => _identity = identity;
    private bool _busy;
    private string _owner;
    /// <summary>Backend member code, distinct from the display nickname.</summary>
    public string MemberCode => Backend.UID ?? "";
    /// <summary>Last confirmed nickname for the current account.</summary>
    public string Nickname => Current ? _nickname : "";
    /// <summary>Last confirmed account subscription type.</summary>
    public string LinkStatus => !Current ? L10n.Get("account_need_check") : _federated ? L10n.Get("account_google_linked") : CanLink ? L10n.Get("account_not_linked") : L10n.Get("account_link_check");
    /// <summary>Backend property group, with no inferred region.</summary>
    public string Server => Current ? _server : L10n.Get("account_need_check");
    /// <summary>Whether the backend reports a federated (Google) login on this account.</summary>
    public bool IsLinked => Current && _federated;
    /// <summary>True only after the backend identifies an unlinked account.</summary>
    public bool CanLink => Current && _subscription == "customSignUp";
    private bool Current => !string.IsNullOrEmpty(_owner) && _owner == Backend.UserInDate;
    private string _nickname = "", _subscription = "", _server = "";
    private bool _federated;

    /// <summary>Reads actual backend profile; stale responses cannot replace another account.</summary>
    public async UniTask<string> RefreshAsync(CancellationToken token)
    {
        string owner = Backend.UserInDate;
        if (string.IsNullOrEmpty(owner)) return L10n.Get("account_login_required");
        try
        {
            var response = await RequestAsync(done => Backend.BMember.GetUserInfoV2(response => done(response)), token);
            if (owner != Backend.UserInDate) return L10n.Get("account_changed");
            if (!response.IsSuccess()) return L10n.Get("account_load_failed");
            var row = response.GetReturnValuetoJSON()["row"];
            _nickname = Read(row, "nickname"); _subscription = Read(row, "subscriptionType");
            // federationId가 비어 오는 연동 계정이 있어 가입 유형(customSignUp = 게스트/커스텀 외)도 함께 본다.
            _federated = !string.IsNullOrEmpty(Read(row, "federationId")) || (_subscription != "" && _subscription != "customSignUp");
            _server = Read(row, "propertyGroup"); if (string.IsNullOrEmpty(_server)) _server = L10n.Get("account_group_default");
            _owner = owner;
            // This account-status request can finish after a profile nickname change.
            // ProfileNicknameGateway owns revision-checked reconciliation of the PlayerData mirror.
            return "";
        }
        catch (Exception) { return L10n.Get("account_load_slow"); }
    }
    /// <summary>Links the current account only after an explicit user action; never switches accounts.</summary>
    public async UniTask<string> LinkGoogleAsync(CancellationToken token)
    {
        if (!_identity.IsAvailable) return L10n.Get("account_google_unsupported");
        if (_busy || !CanLink) return IsLinked ? L10n.Get("account_google_already") : L10n.Get("account_link_check_first");
        _busy = true; string owner = _owner;
        try
        {
            string code = await _identity.RequestIdTokenAsync(true, token);
            if (owner != Backend.UserInDate) return L10n.Get("account_changed");
            if (string.IsNullOrEmpty(code)) return L10n.Get("account_google_auth_failed");
            // The server mutation may finish after this view is destroyed; persist confirmed linking in the callback.
            var linked = new UniTaskCompletionSource<BackendReturnObject>();
            Backend.BMember.ChangeCustomToFederation(code, FederationType.Google, response =>
            {
                if (response.IsSuccess() && owner == Backend.UserInDate)
                { GoogleAccountAuth.RememberIdentityLogin(); Backend.BMember.DeleteGuestInfo(); }
                linked.TrySetResult(response);
            });
            var response = await linked.Task.AttachExternalCancellation(token);
            if (owner != Backend.UserInDate) return L10n.Get("account_changed");
            if (!response.IsSuccess()) return response.StatusCode == 409 ? L10n.Get("account_google_conflict") : L10n.Get("account_google_link_failed");
            // The converted guest can no longer log in as a guest; next start uses the linked Google account.
            await RefreshAsync(token); return L10n.Get("account_google_link_done");
        }
        catch (Exception) { return L10n.Get("account_google_link_recheck"); }
        finally { _busy = false; }
    }
    private static string Read(LitJson.JsonData row, string key) => row.ContainsKey(key) && row[key] != null ? row[key].ToString() : "";
    private static async UniTask<BackendReturnObject> RequestAsync(Action<Action<BackendReturnObject>> request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(15), DelayType.Realtime);
        var completion = new UniTaskCompletionSource<BackendReturnObject>();
        request(response => completion.TrySetResult(response));
        return await completion.Task.AttachExternalCancellation(timeout.Token);
    }
}
