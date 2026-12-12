using System;
using Cysharp.Threading.Tasks;
using GaeGGUL.Tutorial;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using VContainer;
#if UNITY_ANDROID && !UNITY_EDITOR
using System.Threading;
using Google.Play.AppUpdate;
#endif

/// <summary>Root-owned loading cover for the lightweight boot scene and tutorial-to-lobby preparation.</summary>
public sealed class AppLoadingScreen : MonoBehaviour
{
    /// <summary>The lightweight Player entry scene, before any battle resources are loaded.</summary>
    public const string BootSceneName = "BootScene";
    [SerializeField] private GameObject _cover;
    [SerializeField] private TMP_Text _message;
    [SerializeField] private Button _retryButton;
    [SerializeField] private TMP_Text _actionLabel;
    [SerializeField] private string _tutorialScene = "TutorialScene";
    [SerializeField] private string _lobbyScene = "LobbyScene";
    [SerializeField] private string _loginMessage = "계정 확인 중…";
    [SerializeField] private string _startupMessage = "튜토리얼 준비 중…";
    [SerializeField] private string _returningMessage = "로비 준비 중…";
    [SerializeField] private string _failureMessage = "불러오지 못했어요. 다시 시도해 주세요.";
    [Header("Progress Bar")]
    [SerializeField] private GameObject _progressBar;
    [SerializeField] private RectTransform _progressFill;
    [Tooltip("Share of the remaining gap the bar creeps toward until the next stage reports.")]
    [SerializeField, Range(0f, 1f)] private float _progressCreepCap = 0.9f;
    [Tooltip("Exponential easing rate (per second) toward the creep goal.")]
    [SerializeField] private float _progressEaseRate = 0.6f;
    [SerializeField, Range(0f, 1f)] private float _initializedProgress = 0.5f;
    [SerializeField, Range(0f, 1f)] private float _sceneLoadedProgress = 0.85f;
    [Inject] private SceneChangeManager _scenes;
    [Inject] private AppInitialization _initialization;
    [Inject] private AccountSwitchGateway _accountSwitch;
    [Inject] private IngameTutorialProgress _tutorialProgress;
    [Inject] private ResearchSaveService _research;
    [SerializeField] private string _loginChoiceMessage = "시작할 방법을 골라 주세요.";
    [SerializeField] private string _googleLoginLabel = "Google로 로그인";
    [SerializeField] private string _guestLoginLabel = "게스트로 시작";
    [SerializeField] private string _sessionReplacedMessage = "다른 기기에서 같은 계정으로 로그인해서 연결이 끊겼어요.";
    [SerializeField] private string _reconnectLabel = "다시 접속";
    private bool _loading;
    private bool _shopTest;
    private bool _updateAvailable;
    private bool _choosingLogin;
    private bool _sessionReplacedShown;
    private AppInitialization.StartLogin _startLogin;
    private Button _guestButton;
    private string _retryLabel;
    private bool _recoveringSpend;
    private string _failedSpendReloadOwner;
#if UNITY_ANDROID && !UNITY_EDITOR
    private AppUpdateManager _playUpdateManager;
#endif
    private float _progress;
    private float _reportedProgress;

    private void Awake()
    {
        _shopTest = SceneManager.GetActiveScene().name == "ShopTestTitle";
        if (_shopTest)
        {
            _lobbyScene = "ShopTestLobby";
            _startupMessage = _returningMessage = "상점 테스트 준비 중…";
            foreach (var image in _cover.GetComponentsInChildren<Image>(true))
                if (image.name == "LobbyBackground")
                { image.sprite = null; image.color = new Color(.18f, .06f, .32f, 1f); }
            var title = new GameObject("ShopTestBuildLabel", typeof(RectTransform), typeof(TextMeshProUGUI));
            title.transform.SetParent(_cover.transform, false);
            var text = title.GetComponent<TextMeshProUGUI>();
            text.font = _message.font;
            text.text = "SHOP TEST\n" + Application.version;
            text.fontSize = 56;
            text.alignment = TextAlignmentOptions.Center;
            text.raycastTarget = false;
            var rect = title.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(.1f, .7f);
            rect.anchorMax = new Vector2(.9f, .9f);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }
        if (_actionLabel != null) _retryLabel = _actionLabel.text;
        if (_retryButton != null) _retryButton.onClick.AddListener(OnActionClicked);
        if (_shopTest || SceneManager.GetActiveScene().name == BootSceneName) Show(_loginMessage);
        else Hide();
    }

    private void Start()
    {
        if (_shopTest || SceneManager.GetActiveScene().name == BootSceneName) BeginStartup();
        // 로그아웃이 BootScene으로 돌아오면 저장된 로그인이 없으므로 로그인 선택부터 다시 시작한다.
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (_shopTest || scene.name != BootSceneName) return;
        _startLogin = AppInitialization.StartLogin.Remembered;
        BeginStartup();
    }

    private void BeginStartup() => LoadStartupAsync().Forget();

    private void OnActionClicked()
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

    private void OnGuestClicked()
    {
        _startLogin = AppInitialization.StartLogin.Guest;
        BeginStartup();
    }

    /// <summary>첫 실행: Google(가능한 빌드에서만)과 게스트 버튼을 보여 준다. 게스트 버튼은 재시도 버튼을 복제해 같은 모양을 쓴다.</summary>
    private void ShowLoginChoice()
    {
        ShowRetry(_loginChoiceMessage);
        _choosingLogin = true;
        if (_guestButton == null)
        {
            _guestButton = Instantiate(_retryButton, _retryButton.transform.parent);
            _guestButton.name = "GuestLoginButton";
            _guestButton.onClick = new Button.ButtonClickedEvent();
            _guestButton.onClick.AddListener(OnGuestClicked);
            var source = (RectTransform)_retryButton.transform;
            ((RectTransform)_guestButton.transform).anchoredPosition = source.anchoredPosition - new Vector2(0f, source.rect.height + 24f);
            var label = _guestButton.GetComponentInChildren<TMP_Text>(true);
            if (label != null) label.text = _guestLoginLabel;
        }
        _guestButton.gameObject.SetActive(true);
        if (_initialization.CanUseGoogle) { if (_actionLabel != null) _actionLabel.text = _googleLoginLabel; }
        else _retryButton.gameObject.SetActive(false);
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
        var token = this.GetCancellationTokenOnDestroy();
        var bootTimer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ResetProgress();
            Show(_loginMessage);
            Debug.Log($"[BootTiming] startup begin {Time.realtimeSinceStartup:F2}s since app start");
            // Render the small boot cover before loading/activating the battle scene.
            await UniTask.NextFrame(cancellationToken: token);
            // 로그인과 무관한 정의 에셋을 업데이트 확인·로그인과 함께 받는다. 실패하면 Table 초기화가 다시 받아 보고한다.
            Table.PreloadAssetsAsync().Forget(_ => { });
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!_shopTest && SceneManager.GetActiveScene().name == BootSceneName && _retryButton != null
                && await HasPlayUpdateAsync(token))
            {
                ShowRetry("새 버전이 나왔어요. 업데이트해 주세요.");
                _updateAvailable = true;
                if (_actionLabel != null) _actionLabel.text = "업데이트";
                return;
            }
            Debug.Log($"[BootTiming] play update check {bootTimer.ElapsedMilliseconds}ms");
#endif
            // 저장된 로그인이 없는 첫 실행은 사용자가 Google/게스트를 고를 때까지 기다린다.
            if (!_shopTest && _startLogin == AppInitialization.StartLogin.Remembered
                && SceneManager.GetActiveScene().name == BootSceneName && _initialization.NeedsLoginChoice())
            {
                ShowLoginChoice();
                return;
            }
            // Restore the existing guest/linked account before consulting its tutorial record.
            // A device-only legacy flag cannot establish completion for the authenticated owner.
            await _initialization.InitializeAsync(token, _startLogin);
            Debug.Log($"[BootTiming] account ready {bootTimer.ElapsedMilliseconds}ms");
            _sessionReplacedShown = false;
            ReportProgress(_initializedProgress);
            if (_shopTest || _tutorialProgress.IsCompleted)
            {
                Show(_returningMessage);
                // 영구 강화 선로딩은 페이드 인과 함께 진행하고, 로비 씬을 불러오기 전에 끝낸다.
                var research = _shopTest ? UniTask.CompletedTask : PreloadResearchAsync(token)
                    .ContinueWith(() => Debug.Log($"[BootTiming] research preload {bootTimer.ElapsedMilliseconds}ms"));
                await _scenes.TransitionToSceneAsync(_lobbyScene, beforeLoad: () => research, afterLoad: () =>
                {
                    Debug.Log($"[BootTiming] lobby loaded {bootTimer.ElapsedMilliseconds}ms");
                    ReportProgress(1f);
                    Hide();
                    return UniTask.CompletedTask;
                }).AttachExternalCancellation(token);
                Debug.Log($"[BootTiming] lobby shown {bootTimer.ElapsedMilliseconds}ms");
            }
            else
            {
                Show(_startupMessage);
                await _scenes.TransitionToSceneAsync(_tutorialScene, afterLoad: async () =>
                {
                    Debug.Log($"[BootTiming] tutorial loaded {bootTimer.ElapsedMilliseconds}ms");
                    ReportProgress(_sceneLoadedProgress);
                    var tutorial = FindFirstObjectByType<IngameTutorialDirector>();
                    if (tutorial == null) throw new InvalidOperationException("Tutorial director missing.");
                    await tutorial.EntryPreparation.AttachExternalCancellation(token);
                    ReportProgress(1f);
                    // Remove the boot cover while the persistent transition is still opaque.
                    Hide();
                }).AttachExternalCancellation(token);
                Debug.Log($"[BootTiming] tutorial shown {bootTimer.ElapsedMilliseconds}ms");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            // Development 빌드는 기기 로그 없이 원인을 볼 수 있게 실제 오류 문장을 함께 띄운다.
            ShowRetry(_shopTest ? "상점 테스트 로딩 실패\n" + error.Message
                : Debug.isDebugBuild && error.Message.StartsWith("Google 로그인 실패", StringComparison.Ordinal) ? error.Message
                : Debug.isDebugBuild ? _failureMessage + "\n" + error.GetType().Name + ": " + error.Message : _failureMessage);
            Debug.LogWarning("[AppLoadingScreen] Startup preparation failed: " + error.Message);
        }
        finally { _loading = false; }
    }

    // 영구 강화 탭이 열리자마자 그려지도록 진행을 미리 받는다. 실패해도 로비 진입은 막지 않고 탭이 다시 시도한다.
    private async UniTask PreloadResearchAsync(System.Threading.CancellationToken token)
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

    public void ShowRetry(string message)
    {
        Show(message);
        if (_progressBar != null) _progressBar.SetActive(false);
        if (_retryButton != null) _retryButton.gameObject.SetActive(true);
    }

    /// <summary>Shows an opaque, input-blocking cover above scene UI while preparation runs.</summary>
    public void Show(string message)
    {
        _updateAvailable = false;
        _choosingLogin = false;
        if (_guestButton != null) _guestButton.gameObject.SetActive(false);
        if (_actionLabel != null) _actionLabel.text = _retryLabel;
        if (_message != null) _message.text = message;
        if (_retryButton != null) _retryButton.gameObject.SetActive(false);
        if (_progressBar != null) _progressBar.SetActive(true);
        if (_cover != null) _cover.SetActive(true);
    }

    /// <summary>Raises the bar's floor to a completed preparation stage (0-1); it never moves backwards.</summary>
    public void ReportProgress(float progress)
    {
        _reportedProgress = Mathf.Max(_reportedProgress, Mathf.Clamp01(progress));
    }

    /// <summary>Reveals the scene after its required preparation has completed.</summary>
    public void Hide()
    {
        if (_cover != null) _cover.SetActive(false);
    }

    private void Update()
    {
        // 다른 기기 로그인으로 세션이 끊기면 어느 씬이든 커버로 막고, 사용자가 누를 때만 다시 로그인한다(자동 재로그인으로 서로 끊는 반복 방지).
        if (_initialization != null && _initialization.SessionReplaced && !_sessionReplacedShown && !_loading)
        {
            _sessionReplacedShown = true;
            ShowRetry(_sessionReplacedMessage);
            if (_actionLabel != null) _actionLabel.text = _reconnectLabel;
        }
        if (!_loading && !_recoveringSpend && !_initialization.SessionReplaced && !_scenes.IsTransitioning
            && Player.PlayerData.Spend.NeedsReload && !AppPopups.IsShowing
            && SceneManager.GetActiveScene().name is "LobbyScene" or "ShopTestLobby")
            RecoverSpendAsync().Forget();
        if (_progressFill == null || _cover == null || !_cover.activeSelf) return;
        // Ease toward a goal short of the next stage so the bar keeps moving without claiming completion.
        float goal = _reportedProgress + (1f - _reportedProgress) * _progressCreepCap;
        _progress += (goal - _progress) * (1f - Mathf.Exp(-_progressEaseRate * Time.unscaledDeltaTime));
        ApplyProgress();
    }

    private void OnApplicationPause(bool paused)
    {
        if (paused && Player.PlayerData.Spend.Enabled) Player.PlayerData.Spend.FlushAsync().Forget();
    }

    private async UniTaskVoid RecoverSpendAsync()
    {
        _recoveringSpend = true;
        var balances = Player.PlayerData;
        int generation = balances.SessionGeneration;
        string owner = BackEnd.Backend.UserInDate;
        try
        {
            string message = _failedSpendReloadOwner == owner
                ? "서버 데이터를 불러오지 못했어요. 확인을 누르면 다시 시도합니다."
                : "서버에서 재화 사용을 확인하지 못했어요. 확인을 누르면 서버 데이터를 다시 불러와 로비로 이동합니다.";
            if (!await AppPopups.AlertAsync("재화 동기화 오류", message) || !OwnsSpendRecovery()) return;
            await Player.UpdateDirtyDataAsync();
            if (!OwnsSpendRecovery()) return;
            await _accountSwitch.ReloadCurrentLobbyAsync(this.GetCancellationTokenOnDestroy());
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

    private void ResetProgress()
    {
        _progress = 0f;
        _reportedProgress = 0f;
        ApplyProgress();
    }

    private void ApplyProgress()
    {
        if (_progressFill != null) _progressFill.anchorMax = new Vector2(_progress, 1f);
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        if (_retryButton != null) _retryButton.onClick.RemoveListener(OnActionClicked);
    }
}
