using System;
using Cysharp.Threading.Tasks;

/// <summary>Explicit logout: save → backend logout → forget remembered login → boot login choice. Owned by the app lifetime.</summary>
public sealed class AccountSwitchService
{
    private readonly AccountSwitchGateway _gateway;
    /// <summary>True while a logout is in progress.</summary>
    public bool IsBusy { get; private set; }
    /// <summary>Uses the backend/session boundary.</summary>
    public AccountSwitchService(AccountSwitchGateway gateway) { _gateway = gateway; }

    /// <summary>Returns an error message, or "" after the boot login choice is shown. Not cancellable by the popup.</summary>
    public async UniTask<string> LogoutAsync()
    {
        if (IsBusy) return L10n.Get("account_logging_out");
        IsBusy = true;
        string stage = "save";
        try
        {
            if (!await _gateway.SaveAsync()) return L10n.Get("account_logout_save_first");
            stage = "logout";
            if (!await _gateway.LogoutAsync()) return L10n.Get("account_logout_failed");
            // 서버 세션이 끝났으므로 여기부터는 실패해도 로그인 선택 화면으로 간다.
            stage = "forget"; _gateway.ForgetLogin();
            stage = "clear";
            try { _gateway.ClearAccount(); }
            // 세션이 이미 끝나 로비에 남을 수 없으므로 실패해도 로그인 화면으로 간다(원인은 로그로 남긴다).
            catch (Exception error) { UnityEngine.Debug.LogWarning("[AccountSwitchService] Clear failed after logout: " + error); }
            stage = "boot"; await _gateway.ReturnToLoginAsync();
            return "";
        }
        catch (Exception error)
        {
            UnityEngine.Debug.LogWarning($"[AccountSwitchService] Logout failed at {stage}: {error}");
            // Development 빌드는 기기 로그 없이 원인을 보도록 단계와 예외 첫 줄을 붙인다.
            return L10n.Get("account_logout_incomplete")
                + (UnityEngine.Debug.isDebugBuild ? $"\n({stage}) {error.GetType().Name}: {error.Message}\n{FirstFrame(error)}" : "");
        }
        finally { IsBusy = false; }
    }

    private static string FirstFrame(Exception error) =>
        error.StackTrace?.Split('\n')[0].Trim() ?? "";
}
