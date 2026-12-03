using System;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;

/// <summary>앱 부팅의 게스트/연동 로그인 → Table → Player 순서를 소유한다.</summary>
public sealed class AppInitialization : IDisposable
{
    private readonly BackendGameData _backendData;
    private readonly GoogleIdentityAuth _identity;
    private readonly CancellationTokenSource _lifetime = new();
    private UniTaskCompletionSource _operation;
    private volatile bool _sessionReplaced;
    /// <summary>로그인과 모든 Player 초기화가 성공했을 때만 true.</summary>
    public bool IsReady { get; private set; }

    /// <summary>첫 실행에서 사용자가 고른 로그인 방법. 저장된 로그인이 있으면 Remembered.</summary>
    public enum StartLogin { Remembered, Google, Guest }

    /// <summary>Google 계정 선택을 이 빌드에서 쓸 수 있는지(Android + Play 게임즈 설정).</summary>
    public bool CanUseGoogle => _identity.IsAvailable;

    /// <summary>다른 기기가 같은 계정으로 로그인해 이 기기의 세션이 끊겼는지. 다시 로그인하면 해제된다.</summary>
    public bool SessionReplaced => _sessionReplaced;

    /// <summary>저장된 로그인(Google 연동·게스트·전환 복구)이 없어 첫 실행 선택이 필요한지.</summary>
    public bool NeedsLoginChoice()
    {
        if (GoogleAccountAuth.PrefersIdentityLogin || GoogleAccountAuth.PrefersGoogleLogin || GoogleAccountAuth.SwitchPending) return false;
        // 초기화 실패는 선택 대신 기존 로그인 경로가 오류로 보고한다.
        if (!Backend.IsInitialized && !Backend.Initialize().IsSuccess()) return false;
        return string.IsNullOrEmpty(Backend.BMember.GetGuestID());
    }

    /// <summary>루트 서비스만 의존하며 로비 컴포넌트보다 먼저 Player를 주입한다.</summary>
    public AppInitialization(BackendGameData backendData, GoogleIdentityAuth identity)
    { _backendData = backendData; _identity = identity; Player.Inject(backendData); }

    /// <summary>중복 시작은 합치고 실패 후에는 다시 시도할 수 있다.</summary>
    public async UniTask InitializeAsync(CancellationToken cancellationToken, StartLogin start = StartLogin.Remembered)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsReady && !_sessionReplaced && Backend.IsLogin && Player.PlayerData.Data != null) return;
        IsReady = false;
        var operation = _operation;
        if (operation == null)
        {
            operation = _operation = new UniTaskCompletionSource();
            InitializeCoreAsync(operation, start).Forget();
        }
        await operation.Task.AttachExternalCancellation(cancellationToken);
    }

    private async UniTask InitializeCoreAsync(UniTaskCompletionSource completion, StartLogin start)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(90), DelayType.Realtime);
        var token = timeout.Token;
        try
        {
            var init = Backend.Initialize();
            if (!init.IsSuccess()) throw new InvalidOperationException("서버 초기화 실패: " + init.GetStatusCode());
            var login = new UniTaskCompletionSource<BackendReturnObject>();
            bool identityLogin = GoogleAccountAuth.PrefersIdentityLogin || GoogleAccountAuth.SwitchPending;
            bool recoveringSwitch = GoogleAccountAuth.SwitchPending;
            // 첫 실행 Google 선택: 계정이 없으면 뒤끝이 새로 만들고, 연동된 계정이 있으면 그 계정으로 들어간다.
            bool firstGoogle = start == StartLogin.Google && !identityLogin && !GoogleAccountAuth.PrefersGoogleLogin;
            if (firstGoogle)
            {
                string idToken = await _identity.RequestIdTokenAsync(true, token);
                if (string.IsNullOrEmpty(idToken)) throw new InvalidOperationException("Google 로그인을 완료하지 못했습니다. 다시 시도해 주세요.");
                Backend.BMember.AuthorizeFederation(idToken, FederationType.Google, result => login.TrySetResult(result));
            }
            else if (identityLogin)
            {
                // First restore the SDK-owned Google session without showing an account picker.
                BackendReturnObject restored = null;
                if (!recoveringSwitch)
                {
                    var restore = new UniTaskCompletionSource<BackendReturnObject>();
                    Backend.BMember.LoginWithTheBackendToken(result => restore.TrySetResult(result));
                    restored = await restore.Task.AttachExternalCancellation(token);
                }
                if (restored != null && restored.IsSuccess()) login.TrySetResult(restored);
                else
                {
                    string idToken = await _identity.RequestIdTokenAsync(recoveringSwitch, token);
                    if (string.IsNullOrEmpty(idToken)) throw new InvalidOperationException("Google 로그인을 완료하지 못했습니다. 다시 시도해 주세요.");
                    var exists = new UniTaskCompletionSource<bool>();
                    Backend.BMember.CheckUserInBackend(idToken, FederationType.Google, result => exists.TrySetResult(result.StatusCode == 200));
                    if (!await exists.Task.AttachExternalCancellation(token)) throw new InvalidOperationException("연동된 Google 게임 계정을 확인하지 못했습니다.");
                    Backend.BMember.AuthorizeFederation(idToken, FederationType.Google, result => login.TrySetResult(result));
                }
            }
            else if (GoogleAccountAuth.PrefersGoogleLogin)
            {
                // A linked guest cannot log in as a guest again; never fall back to creating a new guest account.
                string code = await GoogleAccountAuth.RequestServerAuthCodeAsync(token);
                if (string.IsNullOrEmpty(code)) throw new InvalidOperationException("Google 로그인을 완료하지 못했습니다. 다시 시도해 주세요.");
                Backend.BMember.AuthorizeFederation(code, FederationType.GPGS2, result => login.TrySetResult(result));
            }
            else Backend.BMember.GuestLogin(result => login.TrySetResult(result));
            var response = await login.Task.AttachExternalCancellation(token);
            if (!firstGoogle && !identityLogin && !GoogleAccountAuth.PrefersGoogleLogin
                && response.GetStatusCode() == "401"
                && response.GetErrorCode() == "BadUnauthorizedException"
                && response.GetMessage().StartsWith("bad customId", StringComparison.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                UnityEngine.Debug.LogWarning("[Login] 저장된 게스트 ID를 사용할 수 없어 게스트 정보를 초기화하고 한 번 재가입합니다.");
                Backend.BMember.DeleteGuestInfo();
                var retry = new UniTaskCompletionSource<BackendReturnObject>();
                Backend.BMember.GuestLogin(result => retry.TrySetResult(result));
                response = await retry.Task.AttachExternalCancellation(token);
            }
            if (!response.IsSuccess()) throw new InvalidOperationException(DescribeLoginFailure(response));
            if (identityLogin)
            {
                if (!recoveringSwitch && !string.IsNullOrEmpty(GoogleAccountAuth.IdentityOwner) && GoogleAccountAuth.IdentityOwner != Backend.UserInDate)
                    throw new InvalidOperationException("마지막으로 연동한 Google 계정으로 로그인해 주세요.");
                GoogleAccountAuth.RememberIdentityLogin(); GoogleAccountAuth.SetSwitchPending(false);
            }
            if (firstGoogle) GoogleAccountAuth.RememberIdentityLogin();
            // 나중 로그인 우선: 다른 기기가 같은 계정으로 로그인하면 SDK가 이 기기의 토큰을 끊고 알린다.
            // SDK 스레드에서 올 수 있어 플래그만 세우고 화면 처리는 AppLoadingScreen이 메인 스레드에서 한다.
            _sessionReplaced = false;
            Backend.ErrorHandler.OnOtherDeviceLoginDetectedError = () => { _sessionReplaced = true; IsReady = false; };
            // Editor 직접 진입에서 사용했던 계정의 메모리 데이터도 새 게스트에게 넘기지 않는다.
            Player.ClearAll();
            Player.Inject(_backendData);
            await Table.InitializeAsync().AttachExternalCancellation(token);
            await Player.InitializeAsync().AttachExternalCancellation(token);
            if (Player.PlayerData.Data == null) throw new InvalidOperationException("플레이어 데이터를 불러오지 못했습니다.");
            IsReady = true;
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally { _operation = null; }
    }

    /// <summary>Rebuilds only account-owned state after a confirmed account switch, preserving boot order.</summary>
    public async UniTask ReloadAuthenticatedPlayerAsync(CancellationToken token)
    {
        IsReady = false;
        if (!Backend.IsLogin) throw new InvalidOperationException("로그인이 필요합니다.");
        Player.Inject(_backendData);
        await Table.InitializeAsync().AttachExternalCancellation(token);
        await Player.InitializeAsync().AttachExternalCancellation(token);
        if (!Player.PlayerData.IsReady) throw new InvalidOperationException("선택한 계정 데이터를 불러오지 못했습니다.");
        IsReady = true;
    }

    /// <summary>뒤끝 401 등의 사유(해시키·게스트 계정 등)를 구분할 수 있게 오류 코드와 메시지를 함께 남긴다.</summary>
    private static string DescribeLoginFailure(BackendReturnObject response)
    {
        var text = $"로그인 실패: {response.GetStatusCode()} / {response.GetErrorCode()} / {response.GetMessage()}";
#if DEVELOPMENT_BUILD && UNITY_ANDROID && !UNITY_EDITOR
        // 뒤끝 콘솔에 등록된 구글 해시키와 비교하기 위한 개발 빌드 전용 진단.
        text += " / googleHash=" + Backend.Utils.GetGoogleHash();
#endif
        return text;
    }

    /// <summary>앱 종료에서만 진행 중인 부팅 작업을 취소한다.</summary>
    public void Dispose() { _lifetime.Cancel(); _lifetime.Dispose(); UnitBalanceChartLoader.Clear(); }
}
