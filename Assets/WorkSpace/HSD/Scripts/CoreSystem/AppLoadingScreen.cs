using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using VContainer;

/// <summary>Root-owned loading cover for the lightweight boot scene and tutorial-to-lobby preparation. AppStartupPresenter runs the startup flow.</summary>
public sealed class AppLoadingScreen : MonoBehaviour
{
    /// <summary>The lightweight Player entry scene, before any battle resources are loaded.</summary>
    public const string BootSceneName = SceneNames.Boot;
    [SerializeField] private GameObject _cover;
    [SerializeField] private TMP_Text _message;
    [SerializeField] private Button _retryButton;
    [SerializeField] private TMP_Text _actionLabel;
    [SerializeField] private string _tutorialScene = "TutorialScene";
    [SerializeField] private string _lobbyScene = "LobbyScene";
    [Header("Progress Bar")]
    [SerializeField] private GameObject _progressBar;
    [SerializeField] private RectTransform _progressFill;
    [Tooltip("Share of the remaining gap the bar creeps toward until the next stage reports.")]
    [SerializeField, Range(0f, 1f)] private float _progressCreepCap = 0.9f;
    [Tooltip("Exponential easing rate (per second) toward the creep goal.")]
    [SerializeField] private float _progressEaseRate = 0.6f;
    [SerializeField, Range(0f, 1f)] private float _initializedProgress = 0.5f;
    [SerializeField, Range(0f, 1f)] private float _sceneLoadedProgress = 0.85f;
    private AppStartupPresenter _presenter;
    private bool _shopTest;
    private Button _secondaryButton;
    private string _loginMessage;
    private float _progress;
    private float _reportedProgress;

    public bool IsShopTest => _shopTest;
    public string TutorialScene => _tutorialScene;
    public string LobbyScene => _lobbyScene;
    public float InitializedProgress => _initializedProgress;
    public float SceneLoadedProgress => _sceneLoadedProgress;
    /// <summary>덮개가 화면을 가리고 있는지.</summary>
    public bool IsCovering => _cover != null && _cover.activeSelf;

    [Inject]
    public void Construct(AppStartupPresenter presenter) => (_presenter = presenter).Bind(this);

    private void Awake()
    {
        _shopTest = SceneManager.GetActiveScene().name == SceneNames.ShopTestTitle;
        if (_shopTest)
        {
            _lobbyScene = SceneNames.ShopTestLobby;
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
        if (_retryButton != null) _retryButton.onClick.AddListener(_presenter.PressAction);
        if (_shopTest || SceneManager.GetActiveScene().name == BootSceneName) ShowLoginMessage();
        else Hide();
        L10n.OnLocaleChanged += OnLocaleChanged;
    }

    public void ShowLoginMessage() => Show(_loginMessage = L10n.Get("boot_login"));

    // 첫 문구는 저장된 언어의 표를 받기 전에 뜬다. 아직 떠 있으면 새 언어로 다시 쓴다.
    private void OnLocaleChanged(string locale)
    {
        if (_message != null && _message.text == _loginMessage) _message.text = _loginMessage = L10n.Get("boot_login");
    }

    private void Start() => _presenter.Connect();

    public void ShowLoginChoice(bool canUseGoogle, bool canUseGuest, string message)
    {
        ShowRetry(message);
        if (canUseGuest) ShowSecondaryButton("boot_btn_guest", _presenter.PressGuest);
        if (canUseGoogle) SetActionLabel(L10n.Get("boot_btn_google"));
        else _retryButton.gameObject.SetActive(false);
    }

    public void ShowLoginReturn() => ShowSecondaryButton("boot_btn_login", _presenter.PressLoginReturn);

    private void ShowSecondaryButton(string key, UnityEngine.Events.UnityAction action)
    {
        if (_secondaryButton == null)
        {
            _secondaryButton = Instantiate(_retryButton, _retryButton.transform.parent);
            _secondaryButton.name = "SecondaryLoginButton";
            var source = (RectTransform)_retryButton.transform;
            ((RectTransform)_secondaryButton.transform).anchoredPosition = source.anchoredPosition - new Vector2(0f, source.rect.height + 24f);
        }
        _secondaryButton.onClick = new Button.ButtonClickedEvent();
        _secondaryButton.onClick.AddListener(action);
        _secondaryButton.GetComponentInChildren<TMP_Text>(true).text = L10n.Get(key);
        _secondaryButton.gameObject.SetActive(true);
    }

    /// <summary>큰 버튼의 글자. 기본은 다시 시도다.</summary>
    public void SetActionLabel(string label)
    {
        if (_actionLabel != null) _actionLabel.text = label;
    }

    public void ShowRetry(string message)
    {
        Show(message);
        if (_progressBar != null) _progressBar.SetActive(false);
        if (_retryButton != null) _retryButton.gameObject.SetActive(true);
    }

    /// <summary>Shows an opaque, input-blocking cover above scene UI while preparation runs.</summary>
    public void Show(string message)
    {
        if (_secondaryButton != null) _secondaryButton.gameObject.SetActive(false);
        SetActionLabel(L10n.Get("ui_btn_retry"));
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
        _presenter.Tick();
        if (_progressFill == null || !IsCovering) return;
        // Ease toward a goal short of the next stage so the bar keeps moving without claiming completion.
        float goal = _reportedProgress + (1f - _reportedProgress) * _progressCreepCap;
        _progress += (goal - _progress) * (1f - Mathf.Exp(-_progressEaseRate * Time.unscaledDeltaTime));
        ApplyProgress();
    }

    private void OnApplicationPause(bool paused)
    {
        if (paused) _presenter.FlushOnPause();
    }

    public void ResetProgress()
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
        _presenter.Disconnect();
        L10n.OnLocaleChanged -= OnLocaleChanged;
        if (_retryButton != null) _retryButton.onClick.RemoveListener(_presenter.PressAction);
    }
}
