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

    /// <summary>로그인 단계와 로비 첫 조회가 서버 응답 하나를 기다리는 한도(초). 늦게 온 응답도 받아 로그인이 실패하지 않게 한다.
    /// 버튼을 막고 기다리는 구매·소비·수령은 기본 15초를 쓴다.</summary>
    internal const int SlowResponseSeconds = 45;

    /// <summary>로그인과 모든 Player 초기화가 성공했을 때만 true.</summary>
    public bool IsReady { get; private set; }

    /// <summary>첫 실행에서 사용자가 고른 로그인 방법. 저장된 로그인이 있으면 Remembered.</summary>
    public enum StartLogin { Remembered, Google, Guest }

    /// <summary>Google 계정 선택을 이 빌드에서 쓸 수 있는지(Android + Play 게임즈 설정).</summary>
    public bool CanUseGoogle => _identity.IsAvailable;
    /// <summary>기기에 남은 미연동 게스트는 로비에서 Google 연동 후에만 계정을 바꿀 수 있다.</summary>
    public bool HasSavedGuest => CanUseGuest && Backend.IsInitialized && !string.IsNullOrEmpty(Backend.BMember.GetGuestID());
    public bool CanUseGuest => !GoogleAccountAuth.PrefersIdentityLogin && !GoogleAccountAuth.PrefersGoogleLogin && !GoogleAccountAuth.SwitchPending;

    /// <summary>다른 기기가 같은 계정으로 로그인해 이 기기의 세션이 끊겼는지. 다시 로그인하면 해제된다.</summary>
    public bool SessionReplaced => _sessionReplaced;

    /// <summary>저장된 로그인(Google 연동·게스트·전환 복구)이 없어 첫 실행 선택이 필요한지.</summary>
    public bool NeedsLoginChoice()
    {
        if (!CanUseGuest) return false;
        // 초기화 실패는 선택 대신 기존 로그인 경로가 오류로 보고한다.
        if (!Backend.IsInitialized && !Backend.Initialize().IsSuccess()) return false;
        return string.IsNullOrEmpty(Backend.BMember.GetGuestID());
    }

    /// <summary>루트 서비스만 의존하며 로비 컴포넌트보다 먼저 Player를 주입한다.</summary>
    public AppInitialization(BackendGameData backendData, GoogleIdentityAuth identity)
    { _backendData = backendData; _identity = identity; Player.Inject(backendData); }

    /// <summary>다음 InitializeAsync가 로그인과 계정 데이터를 처음부터 다시 받게 한다.</summary>
    internal void RequireReload() => IsReady = false;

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

    // 지금 뒤끝 세션이 마지막으로 연동한 계정인지. 기록이 없으면 통과시킨다.
    private static bool IsRememberedOwner =>
        string.IsNullOrEmpty(GoogleAccountAuth.IdentityOwner) || GoogleAccountAuth.IdentityOwner == Backend.UserInDate;

    // 토큰이 없거나(400) 끊기거나(401, 다른 기기 로그인 등) 만료된(410) 경우. 같은 코드로 오는 점검과 통신 실패는 뺀다.
    private static bool IsSessionGone(BackendReturnObject response) =>
        response.StatusCode == 410
        || response.StatusCode == 401 && !response.IsMaintenanceError()
        || response.StatusCode == 400 && !response.IsClientRequestFailError();

    // Development 빌드는 Credential Manager 실패 사유를 함께 띄운다(기기 로그 없이 원인 확인).
    private static string GoogleSignInFailed()
    {
        string reason = GoogleIdentityAuth.LastError;
        if (!UnityEngine.Debug.isDebugBuild || reason == null) return "Google 로그인을 완료하지 못했습니다. 다시 시도해 주세요.";
        // 화면에서 잘리지 않게 긴 패키지 접두어를 떼고 유형과 메시지를 줄을 나눠 보인다.
        reason = reason.Replace("android.credentials.GetCredentialException.", "").Replace("androidx.credentials.", "");
        return "Google 로그인 실패\n" + reason.Replace(": ", "\n");
    }

    private async UniTask InitializeCoreAsync(UniTaskCompletionSource completion, StartLogin start)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        // 전체 시간이 아니라 무응답 시간을 잰다. 응답이나 단계가 하나 끝날 때마다 다시 세어, 느린 응답이 이어져도 도착하는 동안에는 실패로 보지 않는다.
        var limit = TimeSpan.FromSeconds(2 * SlowResponseSeconds);
        var timer = timeout.CancelAfterSlim(limit, DelayType.Realtime);
        void RestartLimit()
        {
            if (timeout.IsCancellationRequested) return;
            timer.Dispose();
            timer = timeout.CancelAfterSlim(limit, DelayType.Realtime);
        }
        var token = timeout.Token;
        var bootTimer = System.Diagnostics.Stopwatch.StartNew();
        // 제한 시간에 걸려도 그 전에 끝난 Table/Player 분기의 오류를 진단에 남긴다.
        var branchErrors = new Exception[2];
        string loginOwner = null;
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
                if (!string.IsNullOrEmpty(Backend.BMember.GetGuestID()))
                    throw new InvalidOperationException(L10n.Get("account_logout_need_link"));
                string idToken = await _identity.RequestIdTokenAsync(true, token);
                RestartLimit();
                if (string.IsNullOrEmpty(idToken)) throw new InvalidOperationException(GoogleSignInFailed());
                Backend.BMember.AuthorizeFederation(idToken, FederationType.Google, result => login.TrySetResult(result));
            }
            else if (identityLogin)
            {
                // First restore the SDK-owned Google session without showing an account picker.
                BackendReturnObject restored = null;
                if (!recoveringSwitch && start != StartLogin.Google)
                {
                    var restore = new UniTaskCompletionSource<BackendReturnObject>();
                    Backend.BMember.LoginWithTheBackendToken(result => restore.TrySetResult(result));
                    restored = await restore.Task.AttachExternalCancellation(token);
                    RestartLimit();
                }
                bool restoredSession = restored != null && restored.IsSuccess();
                if (restoredSession && IsRememberedOwner) login.TrySetResult(restored);
                else
                {
                    if (restored != null && !restoredSession)
                    {
                        UnityEngine.Debug.LogWarning($"[Login] 저장된 Google 세션을 복원하지 못했습니다: {restored.GetStatusCode()} / {restored.GetErrorCode()}");
                        if (!IsSessionGone(restored)) throw new InvalidOperationException(DescribeLoginFailure(restored));
                    }
                    // 자동 인증은 NoCredential로 끝나면 재시도해도 같다. 실패하거나 게임 계정이 없으면 계정 선택창으로 한 번만 더 받는다.
                    string idToken;
                    bool linked = false;
                    for (bool pick = recoveringSwitch || restoredSession || start == StartLogin.Google; ; pick = true)
                    {
                        idToken = await _identity.RequestIdTokenAsync(pick, token);
                        RestartLimit();
                        if (!string.IsNullOrEmpty(idToken))
                        {
                            var exists = new UniTaskCompletionSource<BackendReturnObject>();
                            Backend.BMember.CheckUserInBackend(idToken, FederationType.Google, result => exists.TrySetResult(result));
                            var found = await exists.Task.AttachExternalCancellation(token);
                            RestartLimit();
                            linked = found.StatusCode == 200;
                            if (!linked && found.StatusCode != 204) throw new InvalidOperationException(DescribeLoginFailure(found)); // 204: 미가입
                        }
                        if (linked || pick) break;
                    }
                    if (string.IsNullOrEmpty(idToken)) throw new InvalidOperationException(GoogleSignInFailed());
                    if (!linked) throw new InvalidOperationException("연동된 Google 게임 계정을 확인하지 못했습니다.");
                    Backend.BMember.AuthorizeFederation(idToken, FederationType.Google, result => login.TrySetResult(result));
                }
            }
            else if (GoogleAccountAuth.PrefersGoogleLogin)
            {
                // A linked guest cannot log in as a guest again; never fall back to creating a new guest account.
                string code = await GoogleAccountAuth.RequestServerAuthCodeAsync(token);
                RestartLimit();
                if (string.IsNullOrEmpty(code)) throw new InvalidOperationException("Google 로그인을 완료하지 못했습니다. 다시 시도해 주세요.");
                Backend.BMember.AuthorizeFederation(code, FederationType.GPGS2, result => login.TrySetResult(result));
            }
            else Backend.BMember.GuestLogin(result => login.TrySetResult(result));
            var response = await login.Task.AttachExternalCancellation(token);
            RestartLimit();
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
                if (!recoveringSwitch && !IsRememberedOwner)
                    throw new InvalidOperationException("마지막으로 연동한 Google 계정으로 로그인해 주세요.");
                GoogleAccountAuth.RememberIdentityLogin(); GoogleAccountAuth.SetSwitchPending(false);
            }
            if (firstGoogle) GoogleAccountAuth.RememberIdentityLogin();
            // 나중 로그인 우선: 다른 기기가 같은 계정으로 로그인하면 SDK가 이 기기의 토큰을 끊고 알린다.
            // SDK 스레드에서 올 수 있어 플래그만 세우고 화면 처리는 AppLoadingScreen이 메인 스레드에서 한다.
            _sessionReplaced = false;
            Backend.ErrorHandler.OnOtherDeviceLoginDetectedError = () => { _sessionReplaced = true; IsReady = false; };
            // 점검·과다 호출은 대기열을 다시 보내도 실패한다. 바로 멈추고 로비에서 첫 화면으로 안내한다(뒤끝 요금 규칙 R1).
            Backend.ErrorHandler.OnMaintenanceError = EconomyGateway.Retry.Halt;
            Backend.ErrorHandler.OnTooManyRequestError = EconomyGateway.Retry.Halt;
            limit = TimeSpan.FromSeconds(4 * SlowResponseSeconds); // 여기부터는 요청마다 제한이 있다. 그 제한이 먼저 걸리도록 넉넉히 둔다.
            RestartLimit();
            // Editor 직접 진입에서 사용했던 계정의 메모리 데이터도 새 게스트에게 넘기지 않는다.
            loginOwner = Backend.UserInDate;
            Player.ClearAll();
            Player.Inject(_backendData);
            UnityEngine.Debug.Log($"[BootTiming] login {bootTimer.ElapsedMilliseconds}ms");
            // 필수 OutgameBalance가 첫 CDN 갱신을 맡는다. 이후 Table·Player는 채워진 차트 캐시를 읽는다.
            using (var outgame = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (outgame.CancelAfterSlim(TimeSpan.FromSeconds(SlowResponseSeconds), DelayType.Realtime))
                await GGD.BackendCharts.OutgameBalance.Chart.LoadAsync(outgame.Token);
            UnityEngine.Debug.Log($"[BootTiming] outgame chart {bootTimer.ElapsedMilliseconds}ms");
            // Table(에셋·상점 차트)은 계정 데이터 로드와 함께 받는다. Player는 Table을 읽는 단계 직전에 기다린다.
            // 두 곳이 기다리므로 다중 대기를 지원하는 AsyncLazy로 공유한다.
            var tables = Table.InitializeAsync().ToAsyncLazy();
            // 한쪽이 실패해도 다른 쪽이 끝난 뒤 보고해 재시도가 이전 시도의 작업과 겹치지 않게 한다.
            var tablesTimed = tables.Task.ContinueWith(() => UnityEngine.Debug.Log($"[BootTiming] tables {bootTimer.ElapsedMilliseconds}ms"));
            await UniTask.WhenAll(CaptureAsync(tablesTimed, branchErrors, 0), CaptureAsync(Player.InitializeAsync(tables.Task, RestartLimit), branchErrors, 1))
                .AttachExternalCancellation(token);
            var failure = branchErrors[0] ?? branchErrors[1];
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            if (Player.PlayerData.Data == null) throw new InvalidOperationException("플레이어 데이터를 불러오지 못했습니다.");
            UnityEngine.Debug.Log($"[BootTiming] table+player {bootTimer.ElapsedMilliseconds}ms");
            IsReady = true;
            completion.TrySetResult();
        }
        // 화면 파괴가 아닌 취소는 로딩 화면이 재시도 버튼을 띄우도록 오류로 바꾼다.
        // 실제 제한 시간 만료만 타임아웃으로, 계정 교체·세션 끊김으로 인한 취소는 별도 사유로 남긴다.
        catch (OperationCanceledException error) when (!_lifetime.IsCancellationRequested)
        {
            bool accountChanged = loginOwner != null && (_sessionReplaced || !Backend.IsLogin || Backend.UserInDate != loginOwner);
            if (!accountChanged && error.CancellationToken.IsCancellationRequested)
                completion.TrySetException(new TimeoutException("서버 응답이 늦어 불러오지 못했습니다. 다시 시도해 주세요.", branchErrors[0] ?? branchErrors[1] ?? error));
            else
                completion.TrySetException(new InvalidOperationException("계정 상태가 바뀌어 불러오기를 중단했습니다. 다시 시도해 주세요.", error));
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally { timer.Dispose(); _operation = null; }
    }

    private static async UniTask CaptureAsync(UniTask task, Exception[] errors, int index)
    {
        try { await task; }
        catch (Exception error) { errors[index] = error; }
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
