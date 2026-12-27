using System;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using GaeGGUL.Tutorial;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_ANDROID && !UNITY_EDITOR
using Google.Play.AppUpdate;
#endif

/// <summary>앱 시작: 업데이트 확인, 로그인, 계정 준비, 로비·튜토리얼 진입과 로비에서 생긴 세션·재화 복구를 진행한다. 덮개 화면은 AppLoadingScreen이 맡는다.</summary>
public sealed class AppStartupPresenter
{
    private readonly SceneChangeManager _scenes;
    private readonly AppInitialization _initialization;
    private readonly AccountSwitchGateway _accountSwitch;
    private readonly AccountSwitchService _logout;
    private readonly IngameTutorialProgress _tutorialProgress;
    private readonly ResearchSaveService _research;
    private AppLoadingScreen _view;
    private bool _loading;
    private bool _updateAvailable;
    private bool _choosingLogin;
    private bool _sessionReplacedShown;
    private AppInitialization.StartLogin _startLogin;
    private bool _recoveringSpend;
    private bool _economyReboot; // 경제 대기열이 멈춰 BootScene으로 돌아온 시작
    private string _failedSpendReloadOwner;
#if UNITY_ANDROID && !UNITY_EDITOR
    private AppUpdateManager _playUpdateManager;
#endif

    public AppStartupPresenter(SceneChangeManager scenes, AppInitialization initialization, AccountSwitchGateway accountSwitch,
        AccountSwitchService logout, IngameTutorialProgress tutorialProgress, ResearchSaveService research)
    {
        _scenes = scenes; _initialization = initialization; _accountSwitch = accountSwitch;
        _logout = logout; _tutorialProgress = tutorialProgress; _research = research;
    }

    public void Bind(AppLoadingScreen view) => _view = view;

    public void Connect()
    {
        if (_view.IsShopTest || SceneManager.GetActiveScene().name == AppLoadingScreen.BootSceneName) BeginStartup();
        // 로그아웃이 BootScene으로 돌아오면 저장된 로그인이 없으므로 로그인 선택부터 다시 시작한다.
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    public void Disconnect() => SceneManager.sceneLoaded -= OnSceneLoaded;

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (_view.IsShopTest || scene.name != AppLoadingScreen.BootSceneName) return;
        _startLogin = AppInitialization.StartLogin.Remembered;
        BeginStartup();
    }

    private void BeginStartup() => LoadStartupAsync().Forget();

    /// <summary>덮개의 큰 버튼. 지금 안내에 따라 스토어, Google 로그인, 다시 시도 중 하나를 한다.</summary>
    public void PressAction()
    {
        if (_updateAvailable)
        {
            OpenStorePage();
            return;
        }
        // 선택 화면에서는 이 버튼이 Google 로그인, 그 외(실패 재시도·다시 접속)는 저장된 로그인으로 다시 시작한다.
        _startLogin = _choosingLogin ? AppInitialization.StartLogin.Google : AppInitialization.StartLogin.Remembered;
        BeginStartup();
    }

    public void PressGuest()
    {
        _startLogin = AppInitialization.StartLogin.Guest;
        BeginStartup();
    }

    public void PressLoginReturn()
    {
        if (_loading) return;
        _initialization.RequireReload();
        ShowLoginChoice();
    }

    private void ShowLoginChoice()
    {
        _choosingLogin = true;
        bool savedGuest = _initialization.HasSavedGuest;
        _view.ShowLoginChoice(_initialization.CanUseGoogle && !savedGuest, _initialization.CanUseGuest,
            L10n.Get(savedGuest ? "account_logout_need_link" : "boot_login_choice"));
    }

    private void ShowRetry(string message)
    {
        _updateAvailable = _choosingLogin = false;
        _view.ShowRetry(message);
    }

    private static void OpenStorePage()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            using var uriClass = new AndroidJavaClass("android.net.Uri");
            using var uri = uriClass.CallStatic<AndroidJavaObject>("parse",
                "market://details?id=" + Application.identifier);
            using var intent = new AndroidJavaObject("android.content.Intent", "android.intent.action.VIEW", uri);
            using var explicitIntent = intent.Call<AndroidJavaObject>("setPackage", "com.android.vending");
            activity.Call("startActivity", explicitIntent);
            return;
        }
        catch (AndroidJavaException)
        {
            // Use the web listing if Google Play cannot handle the intent.
        }
#endif
        Application.OpenURL("https://play.google.com/store/apps/details?id=" + Application.identifier);
    }

    private async UniTask LoadStartupAsync()
    {
        if (_loading) return;
        _loading = true;
        var token = _view.GetCancellationTokenOnDestroy();
        var bootTimer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _updateAvailable = _choosingLogin = false;
            _view.ResetProgress();
            _view.ShowLoginMessage();
            Debug.Log($"[BootTiming] startup begin {Time.realtimeSinceStartup:F2}s since app start");
            // Render the small boot cover before loading/activating the battle scene.
            await UniTask.NextFrame(cancellationToken: token);
            // 로그인과 무관한 정의 에셋을 업데이트 확인·로그인과 함께 받는다. 실패하면 Table 초기화가 다시 받아 보고한다.
            Table.PreloadAssetsAsync().Forget(_ => { });
#if UNITY_ANDROID && !UNITY_EDITOR
            // Google/게스트 선택 화면에 도달하기 전에 이미 업데이트를 확인했다.
            if (!_view.IsShopTest && _startLogin == AppInitialization.StartLogin.Remembered
                && SceneManager.GetActiveScene().name == AppLoadingScreen.BootSceneName)
            {
                var updateAvailable = await HasPlayUpdateAsync(token);
                Debug.Log($"[BootTiming] play update check {bootTimer.ElapsedMilliseconds}ms");
                if (updateAvailable)
                {
                    ShowRetry(L10n.Get("boot_update_available"));
                    _updateAvailable = true;
                    _view.SetActionLabel(L10n.Get("boot_btn_update"));
                    return;
                }
            }
#endif
            // 저장된 로그인이 없는 첫 실행은 사용자가 Google/게스트를 고를 때까지 기다린다.
            if (!_view.IsShopTest && _startLogin == AppInitialization.StartLogin.Remembered
                && SceneManager.GetActiveScene().name == AppLoadingScreen.BootSceneName && _initialization.NeedsLoginChoice())
            {
                ShowLoginChoice();
                return;
            }
            // Restore the existing guest/linked account before consulting its tutorial record.
            // A device-only legacy flag cannot establish completion for the authenticated owner.
            await _initialization.InitializeAsync(token, _startLogin);
            Debug.Log($"[BootTiming] account ready {bootTimer.ElapsedMilliseconds}ms");
            _sessionReplacedShown = false;
            if (_economyReboot)
            {
                // 다시 받은 뒤에도 재화 사용이 확정되지 않으면 자동으로 반복하지 않고 버튼을 기다린다.
                // 전투 정산만 남았으면 그 정산을 보류하고 로비로 들어간다. 기록은 남아 다음 시작 때 다시 보낸다.
                bool stuck = EconomyGateway.Retry.Halted || EconomyGateway.HasUnconfirmedWallet(Player.PlayerData);
                // 끊긴 순간에는 로그도 못 보내므로 다시 로그인한 뒤에 남긴다.
                GameLog.Send("client_error", new Param { { "code", "economy_reboot" }, { "detail", stuck ? "stuck" : "recovered" } });
                if (stuck)
                {
                    EconomyGateway.Retry.Halt(); // 버튼을 누르기 전에는 뒤에서도 보내지 않는다.
                    _initialization.RequireReload();
                    ShowRetry(L10n.Get("boot_spend_unconfirmed"));
                    return;
                }
                EconomyGateway.Retry.ParkBattles();
                _economyReboot = false;
                await UniTask.WaitWhile(() => _scenes.IsTransitioning, cancellationToken: token);
            }
            _view.ReportProgress(_view.InitializedProgress);
            if (_view.IsShopTest || _tutorialProgress.IsCompleted)
            {
                _view.Show(_view.IsShopTest ? "상점 테스트 준비 중…" : L10n.Get("boot_lobby"));
                await _scenes.TransitionToSceneAsync(_view.LobbyScene, afterLoad: () =>
                {
                    Debug.Log($"[BootTiming] lobby loaded {bootTimer.ElapsedMilliseconds}ms");
                    _view.ReportProgress(1f);
                    _view.Hide();
                    return UniTask.CompletedTask;
                }).AttachExternalCancellation(token);
                Debug.Log($"[BootTiming] lobby shown {bootTimer.ElapsedMilliseconds}ms");
                if (!_view.IsShopTest)
                    PreloadResearchAsync(token).ContinueWith(() => Debug.Log($"[BootTiming] research preload {bootTimer.ElapsedMilliseconds}ms")).Forget();
            }
            else
            {
                _view.Show(L10n.Get("boot_tutorial"));
                await _scenes.TransitionToSceneAsync(_view.TutorialScene, afterLoad: async () =>
                {
                    Debug.Log($"[BootTiming] tutorial loaded {bootTimer.ElapsedMilliseconds}ms");
                    _view.ReportProgress(_view.SceneLoadedProgress);
                    var tutorial = UnityEngine.Object.FindFirstObjectByType<IngameTutorialDirector>();
                    if (tutorial == null) throw new InvalidOperationException("Tutorial director missing.");
                    await tutorial.EntryPreparation.AttachExternalCancellation(token);
                    _view.ReportProgress(1f);
                    // Remove the boot cover while the persistent transition is still opaque.
                    _view.Hide();
                }).AttachExternalCancellation(token);
                Debug.Log($"[BootTiming] tutorial shown {bootTimer.ElapsedMilliseconds}ms");
            }
        }
        catch (OperationCanceledException) { }
        catch (EconomyGateway.UpdateRequiredException) when (!Debug.isDebugBuild)
        {
            // 서버가 구형 경제 버전을 막았다(구형 앱 차단일). 다시 시도 대신 스토어로 보낸다.
            // Development 빌드는 배포 순서 실수·서버 되돌림일 수 있어 일반 실패(상태·다시 시도)로 둔다.
            ShowRetry(L10n.Get("boot_update_available"));
            _updateAvailable = true;
            _view.SetActionLabel(L10n.Get("boot_btn_update"));
            Debug.LogWarning("[AppLoadingScreen] Server requires a newer economy version.");
        }
        catch (Exception error)
        {
            // Development 빌드는 기기 로그 없이 원인을 볼 수 있게 실제 오류 문장을 함께 띄운다.
            ShowRetry(_view.IsShopTest ? "상점 테스트 로딩 실패\n" + error.Message
                : Debug.isDebugBuild && error.Message.StartsWith("Google 로그인 실패", StringComparison.Ordinal) ? error.Message
                : Debug.isDebugBuild ? L10n.Get("boot_failed") + "\n" + error.GetType().Name + ": " + error.Message : L10n.Get("boot_failed"));
            if (!_view.IsShopTest && SceneManager.GetActiveScene().name == AppLoadingScreen.BootSceneName
                && (_initialization.CanUseGoogle || _initialization.CanUseGuest))
                _view.ShowLoginReturn();
            Debug.LogWarning("[AppLoadingScreen] Startup preparation failed: " + error.Message);
        }
        finally { _loading = false; }
    }

    // 로비가 열린 뒤 강화 탭에 쓸 진행을 미리 받는다. 먼저 탭을 열면 같은 준비를 기다린다.
    private async UniTask PreloadResearchAsync(CancellationToken token)
    {
        try { await _research.PreloadAsync(token); }
        catch (Exception error) when (!(error is OperationCanceledException))
        { Debug.LogWarning("[AppLoadingScreen] 영구 강화 선로딩 실패: " + error.Message); }
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    private async UniTask<bool> HasPlayUpdateAsync(CancellationToken token)
    {
        try
        {
            _playUpdateManager ??= new AppUpdateManager();
            var operation = _playUpdateManager.GetAppUpdateInfo();
            float deadline = Time.realtimeSinceStartup + 5f;
            await UniTask.WaitUntil(() => operation.IsDone || Time.realtimeSinceStartup >= deadline,
                cancellationToken: token);
            return operation.IsSuccessful && operation.GetResult().UpdateAvailability == UpdateAvailability.UpdateAvailable;
        }
        catch (Exception error) when (!(error is OperationCanceledException))
        {
            Debug.LogWarning("[AppLoadingScreen] Google Play update check failed: " + error.Message);
            return false;
        }
    }
#endif

    /// <summary>매 프레임 세션 끊김과 로비의 재화 복구가 필요한지 확인한다.</summary>
    public void Tick()
    {
        // 다른 기기 로그인으로 세션이 끊기면 어느 씬이든 커버로 막고, 사용자가 누를 때만 다시 로그인한다(자동 재로그인으로 서로 끊는 반복 방지).
        if (_initialization.SessionReplaced && !_sessionReplacedShown && !_loading)
        {
            _sessionReplacedShown = true;
            ShowRetry(L10n.Get("boot_session_replaced"));
            _view.SetActionLabel(L10n.Get("boot_btn_reconnect"));
        }
        if (!_loading && !_recoveringSpend && !_initialization.SessionReplaced && !_scenes.IsTransitioning
            && Player.PlayerData.Spend.NeedsReload && !AppPopups.IsShowing
            && SceneManager.GetActiveScene().name is SceneNames.Lobby or SceneNames.ShopTestLobby)
            RecoverSpendAsync().Forget();
        else if (EconomyGateway.Enabled && EconomyGateway.Retry.Halted && !_loading && !_recoveringSpend && !_initialization.SessionReplaced
            && !AppPopups.IsShowing && !_view.IsShopTest && CanLeaveLobby && !_view.IsCovering)
            RebootForEconomyAsync().Forget();
    }

    /// <summary>앱이 뒤로 가기 전에 모아 둔 재화 사용을 보낸다.</summary>
    public void FlushOnPause()
    {
        if (Player.PlayerData.Spend.Enabled) Player.PlayerData.Spend.FlushAsync().Forget();
    }

    private async UniTaskVoid RecoverSpendAsync()
    {
        _recoveringSpend = true;
        var balances = Player.PlayerData;
        int generation = balances.SessionGeneration;
        string owner = BackEnd.Backend.UserInDate;
        try
        {
            string message = L10n.Get(_failedSpendReloadOwner == owner ? "boot_sync_reload_failed" : "boot_sync_reload");
            if (!await AppPopups.AlertAsync(L10n.Get("boot_sync_title"), message) || !OwnsSpendRecovery()) return;
            // 확인을 누른 뒤에만 남긴다. 창을 못 띄우면 Tick이 매 프레임 다시 들어온다.
            GameLog.Send("client_error", new Param { { "code", "spend_reload" }, { "detail", _failedSpendReloadOwner == owner ? "again" : "first" } });
            await Player.UpdateDirtyDataAsync();
            if (!OwnsSpendRecovery()) return;
            await _accountSwitch.ReloadCurrentLobbyAsync(_view.GetCancellationTokenOnDestroy());
            balances.Spend.CompleteReload(owner);
            _failedSpendReloadOwner = null;
            EconomyGateway.FlushBattlesAsync(balances).Forget();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _failedSpendReloadOwner = owner;
            Debug.LogWarning("[SpendQueue] Lobby reload failed: " + error.GetType().Name);
        }
        finally { _recoveringSpend = false; }

        bool OwnsSpendRecovery() => generation == balances.SessionGeneration && BackEnd.Backend.IsLogin
            && BackEnd.Backend.UserInDate == owner && !_initialization.SessionReplaced;
    }

    // 로그아웃이나 출격이 이미 화면을 바꾸는 중이면 끼어들지 않는다.
    private bool CanLeaveLobby => !_scenes.IsTransitioning && !_logout.IsBusy && SceneManager.GetActiveScene().name == _view.LobbyScene;

    /// <summary>자동 재시도까지 실패한 경제 대기열: 첫 화면으로 돌아가 로그인과 계정 데이터부터 다시 받는다. 대기열 기록은 그대로 둔다.</summary>
    private async UniTaskVoid RebootForEconomyAsync()
    {
        _recoveringSpend = true;
        var balances = Player.PlayerData;
        int generation = balances.SessionGeneration;
        try
        {
            if (!await AppPopups.AlertAsync(L10n.Get("boot_connection_title"), L10n.Get("boot_connection_lost"))
                || generation != balances.SessionGeneration || _initialization.SessionReplaced) return;
            await Player.UpdateDirtyDataAsync();
            if (generation != balances.SessionGeneration || _initialization.SessionReplaced || !CanLeaveLobby) return;
            _economyReboot = true;
            _initialization.RequireReload();
            await _accountSwitch.ReturnToLoginAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Debug.LogWarning("[EconomyRetry] Return to boot failed: " + error.GetType().Name);
            if (_economyReboot) ShowRetry(L10n.Get("boot_failed")); // 로비에 남았으면 버튼으로 같은 절차를 다시 시작한다.
        }
        finally { _recoveringSpend = false; }
    }
}
