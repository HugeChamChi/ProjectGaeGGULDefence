using AssetKits.ParticleImage;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.AddressableAssets;
using Cysharp.Threading.Tasks;

// ════════════════════════════════════════════════════════
// UIManager — InGameSingleton 교체 + Manager 접근 통일
// ════════════════════════════════════════════════════════
public class UIManager : MonoBehaviour
{
    [VContainer.Inject] private UnitSpawner _unitSpawner;
    [VContainer.Inject] private GameManager _gameManager;
    [VContainer.Inject] private TimerController _timerController;
    [VContainer.Inject] private CurrencyManager _currencyManager;
    [VContainer.Inject] private TimeScaleService _timeScale;
    private DroneManager _droneManager;
    [VContainer.Inject] private VContainer.IObjectResolver _resolver;

    [Header("Buttons")]
    [SerializeField] private Button summonButton;
    [SerializeField] private Button startButton;

    [Header("Display")]
    [SerializeField] private HealthBarSettingsSO healthBarSettings;
    [SerializeField] private TMP_Text timerText;
    [SerializeField] private TMP_Text currencyText;
    /// <summary>HUD food counter; the conversion stone counter is laid out next to it.</summary>
    public TMP_Text CurrencyText => currencyText;
    [SerializeField] private TMP_Text spawnCostText;
    [SerializeField] private TMP_Text bossHpText;
    [SerializeField] private Slider   currentLineSlider;
    [SerializeField] private Slider   nextLineSlider;
    [Tooltip("줄 수/전체 비율을 표시하는 실제 보스 HP 바. 연결 시 이 바가 HP 표시를 담당합니다.")]
    [SerializeField] private UI_BossHpBar _bossHpBar;

    [Header("Slider Tween")]
    [SerializeField] private float sliderTweenDuration = 0.4f;
    [SerializeField] private float bossBarShakePower = 15f;
    [SerializeField] private int   bossBarShakeVibrato = 25;

    [Header("Currency Tween")]
    [SerializeField] private float currencyTweenDuration = 0.18f;
    [SerializeField] private float currencyPunchScale = 0.12f;
    [SerializeField] private Color currencyFlashColor = new Color(1f, 0.86f, 0.35f);

    [Header("Effect")]
    [SerializeField] private ParticleImage hitEffectPrefab;   // 보스 피격 시 생성될 ParticleImage 프리팹
    [SerializeField] private Transform particleTarget;

    private decimal _displayedHp;
    private decimal _displayedHpMax;
    private int _displayedCurrency;
    private RectTransform _currencyTextRect;
    private Vector3 _currencyTextBaseScale = Vector3.one;
    private Color _currencyTextBaseColor = Color.white;

    private Image _currentLineImage;
    private Image _nextLineImage;

    private Vector3 _timerTextBaseScale = Vector3.one;
    private float _timerTextBaseFontSize;
    private FontStyles _timerTextBaseFontStyle;
    private bool _timerTextBaseAutoSize;
    private int _lastTimerSec = -1;

    [Header("Panels")]
    [SerializeField] private GameObject startPanel;

    [Header("Result")]
    [SerializeField] private GameObject resultPanel;
    [SerializeField] private Button     retryButton;
    [SerializeField] private Button     homeButton;
    [SerializeField] private ResultScreenView _resultScreen;
    private GameObject _endInputShield;
    private bool _resultShown;
    private HackingHud _hackingHud;
    private bool _navigationStarted;
    private System.Action _resultHomeRequested;
    private ResultScreenData _resultData;
    private CenterToast _navigationToast;

    /// <summary>Uses scene-specific lobby preparation without replacing the shared battle result.
    /// lobbyInAdSlot은 보상 더 받기 칸 자리에 로비로 버튼을 둔다.</summary>
    public void ConfigureResultNavigation(System.Action homeRequested, bool allowRetry = true, bool lobbyInAdSlot = false)
    {
        _resultHomeRequested = homeRequested;
        _resultScreen?.SetRetryAvailable(allowRetry);
        _resultScreen?.SetLobbyInAdSlot(lobbyInAdSlot);
    }

    /// <summary>Updates result navigation while its scene prepares or retries a lobby connection.</summary>
    public void SetResultNavigationBusy(bool busy, bool failed = false) => _resultScreen?.SetNavigationBusy(busy, failed);

    protected void Awake()
    {
        _bossHpBar?.UseRuntimeData();
        if (gameObject.scene.name == "IngameScene" || gameObject.scene.name == "HardIngameScene") HideStartButton();
    }

    /// <summary>Wires the boss status HUD after container injection has completed.</summary>
    public void ConfigureBossDebuffs(BossManager bossManager, DebuffSettings settings)
    {
        _bossHpBar?.ConfigureDebuffs(bossManager, settings);
    }

    private void Start()
    {
        // DroneManager → BossManager → UIManager 순환을 피하도록 기존 Start 시점에만 조회한다.
        VContainer.IObjectResolverExtensions.TryResolve(_resolver, out _droneManager);
        if (_droneManager != null && _bossHpBar != null)
        {
            _hackingHud = gameObject.AddComponent<HackingHud>();
            _hackingHud.Initialize(_droneManager.Hacking, _bossHpBar);
        }

        if (summonButton != null)
        {
            summonButton.onClick.AddListener(_unitSpawner.OnSpawnButtonPressed);
            // 연타 체감을 위해 누르는 순간 소환한다. 씬 저작은 바꾸지 않는다.
            if (summonButton.GetComponent<PressToClickButton>() == null)
                summonButton.gameObject.AddComponent<PressToClickButton>();
        }

        if (startButton != null)
            startButton.onClick.AddListener(_gameManager.OnStartButtonPressed);

        // 결과 화면의 '보상 더 받기'를 누르자마자 보이도록 전투 시작 때 광고를 미리 받아 둔다.
        if (Player.PlayerData?.IsReady == true && !Player.PlayerData.HasRemoveAds)
        {
            var adSettings = Resources.Load<BattleCurrencyRewardConfig>(BattleCurrencyRewardConfig.ResourcePath)?.ShopSettings;
            if (adSettings != null) GaeGGUL.Shop.ShopAds.Preload(adSettings.RewardedAdUnitIdAndroid);
        }

        if (timerText != null)
        {
            _timerTextBaseScale = timerText.rectTransform.localScale;
            _timerTextBaseFontSize = timerText.fontSize;
            _timerTextBaseFontStyle = timerText.fontStyle;
            _timerTextBaseAutoSize = timerText.enableAutoSizing;
            _timerController.OnTimerTick += t => UpdateTimerUI(t, false);
        }
        if (currencyText != null)
        {
            _currencyTextRect = currencyText.rectTransform;
            _currencyTextBaseScale = _currencyTextRect.localScale;
            _currencyTextBaseColor = currencyText.color;
            _displayedCurrency = Mathf.FloorToInt(_currencyManager.Currency);
            currencyText.text = _displayedCurrency.ToString();
            _currencyManager.OnCurrencyChanged += UpdateCurrencyDisplay;
        }

        // 소환 비용 텍스트 초기값 + 변경 구독
        if (spawnCostText != null)
        {
            spawnCostText.text = $"{(int)_unitSpawner.CurrentCost}";
            _unitSpawner.OnCostChanged += cost => spawnCostText.text = $"{(int)cost}";
        }

        if (currentLineSlider != null)
        {
            currentLineSlider.interactable = false;
            currentLineSlider.minValue     = 0f;
            currentLineSlider.maxValue     = 1f;
            currentLineSlider.value        = 1f;
            if (currentLineSlider.fillRect != null)
                _currentLineImage = currentLineSlider.fillRect.GetComponent<Image>();
        }
        
        if (nextLineSlider != null)
        {
            nextLineSlider.interactable = false;
            nextLineSlider.minValue     = 0f;
            nextLineSlider.maxValue     = 1f;
            nextLineSlider.value        = 1f;
            if (nextLineSlider.fillRect != null)
                _nextLineImage = nextLineSlider.fillRect.GetComponent<Image>();
        }

        if (retryButton != null)
            retryButton.onClick.AddListener(OnRetryButtonPressed);

        if (homeButton != null)
            homeButton.onClick.AddListener(OnHomeButtonPressed);

        if (resultPanel != null)
            resultPanel.SetActive(false);
        if (_resultScreen != null)
        {
            _resultScreen.gameObject.SetActive(false);
            _resultScreen.RetryRequested += OnRetryButtonPressed;
            _resultScreen.HomeRequested += OnHomeButtonPressed;
            _resultScreen.DamageChartRequested += OnResultDamageChartRequested;
            _resultScreen.AdRewardRequested += OnResultAdRewardRequested;
            _resultScreen.SetAdIcon(Resources.Load<BattleCurrencyRewardConfig>(BattleCurrencyRewardConfig.ResourcePath)?.ShopSettings?.AdIcon);
        }
    }

    /// <summary>새 보스의 체력과 줄 수를 설정하고 이전 보스의 연출을 초기화한다.
    /// lineCount를 생략하면(0) UI_BossHpBar가 자신의 hpPerLine 설정으로 max에서 자동 계산한다.</summary>
    public void BeginBossHp(decimal current, decimal max, int lineCount = 0, decimal hpPerLine = 0m)
    {
        if (_bossHpBar != null)
        {
            _bossHpBar.BeginBoss(current, max, lineCount, hpPerLine);
            _displayedHp = current;
            _displayedHpMax = max;
            return;
        }
        _displayedHp = current;
        UpdateBossHp(current, max);
    }

    /// <summary>실제 보스 보호막 변경을 현재 체력바에 반영한다.</summary>
    public void UpdateBossShield(decimal shield, decimal max) => _bossHpBar?.SetShieldExact(shield, max);

    /// <summary>실제 보스 HP 변경을 현재 체력바에 반영한다.</summary>
    public void UpdateBossHp(decimal current, decimal max)
    {
        if (max <= 0) return;

        if (_bossHpBar != null)
        {
            _bossHpBar.SetHpExact(current, max);
            _displayedHp = current;
            _displayedHpMax = max;
            return;
        }

        _displayedHpMax = max;

        // 데미지를 입었을 때만 이펙트 재생 (현재 HP가 이전 HP보다 작을 때)
        if (current < _displayedHp && hitEffectPrefab != null && particleTarget != null)
        {
            var particle = RM.Instantiate(hitEffectPrefab, particleTarget.position, hitEffectPrefab.transform.rotation, particleTarget, true);
            if (particle != null)
            {
                particle.Play();
                RM.Destroy(particle, particle.duration + 0.5f);
            }
        }

        if (currentLineSlider != null)
        {
            currentLineSlider.DOKill();
            BossHpShakeAnimation();
        }

        if (bossHpText != null)
        {
            DOTween.Kill(bossHpText);
        }

        if (nextLineSlider != null)
        {
            nextLineSlider.value = 1f; // 다음 줄은 꽉 차있는 상태
        }

        decimal hpPerLine = healthBarSettings != null && healthBarSettings.healthPerLine > 0 ? healthBarSettings.healthPerLine : max;
        decimal from = _displayedHp;
        float progress = 0;

        DOTween.To(() => progress, value =>
        {
            progress = value;
            decimal x = decimal.Round(from + (current - from) * (decimal)value, 4);
            _displayedHp = x;

            decimal currentLine = decimal.Ceiling(x / hpPerLine);
            if (x <= 0) currentLine = 0;

            decimal currentLineHp = x - (currentLine - 1) * hpPerLine;
            if (x <= 0) currentLineHp = 0;

            if (currentLineSlider != null)
            {
                currentLineSlider.value = (float)(currentLineHp / hpPerLine);
            }

            if (healthBarSettings != null && healthBarSettings.lineColors != null && healthBarSettings.lineColors.Length > 0)
            {
                int colorLen = healthBarSettings.lineColors.Length;
                
                int currentColorIndex = currentLine > 0 ? (int)((currentLine - 1) % colorLen) : 0;
                int nextColorIndex = currentLine > 1 ? (int)((currentLine - 2) % colorLen) : -1;

                Color currentColor = currentLine > 0 ? healthBarSettings.lineColors[currentColorIndex] : Color.clear;
                Color nextColor = nextColorIndex >= 0 ? healthBarSettings.lineColors[nextColorIndex] : Color.clear;

                if (_currentLineImage != null)
                {
                    _currentLineImage.color = currentColor;
                }

                if (_nextLineImage != null)
                {
                    _nextLineImage.color = nextColor;
                }
            }

            if (bossHpText != null)
            {
                bossHpText.text = $"{x:0.####} / {_displayedHpMax:0.####}";
            }

        }, 1f, sliderTweenDuration)
        .SetEase(Ease.OutCubic)
        .SetLink(gameObject)
        .SetTarget(bossHpText);

        _displayedHp = current;
    }

    private void UpdateCurrencyDisplay(float current)
    {
        if (currencyText == null) return;

        int target = Mathf.FloorToInt(current);
        if (target == _displayedCurrency)
        {
            currencyText.text = target.ToString();
            return;
        }

        DOTween.Kill(currencyText);
        DOTween.To(() => _displayedCurrency, value =>
        {
            _displayedCurrency = value;
            currencyText.text = value.ToString();
        }, target, currencyTweenDuration).SetEase(Ease.OutCubic).SetUpdate(true).SetTarget(currencyText)
            .SetLink(currencyText.gameObject);

        if (_currencyTextRect == null) return;

        _currencyTextRect.DOKill(true);
        _currencyTextRect.localScale = _currencyTextBaseScale;
        currencyText.color = _currencyTextBaseColor;

        _currencyTextRect
            .DOPunchScale(Vector3.one * currencyPunchScale, currencyTweenDuration, 6, 0.6f)
            .SetLink(currencyText.gameObject)
            .SetEase(Ease.OutCubic).SetUpdate(true);

        currencyText
            .DOColor(currencyFlashColor, currencyTweenDuration * 0.45f)
            .SetLink(currencyText.gameObject)
            .SetLoops(2, LoopType.Yoyo)
            .SetUpdate(true)
            .OnComplete(() => currencyText.color = _currencyTextBaseColor);
    }

    private bool _wasWaitTime = false;
    /// <summary>Owns timer text while the real added time is visually merged.</summary>
    public bool TimerPresentationActive { get; set; }

    public void UpdateTimerUI(float remaining, bool isWaitTime = false)
    {
        if (timerText == null) return;
        if (TimerPresentationActive && !isWaitTime) return;
        
        if (isWaitTime)
        {
            // 대기 시간: 볼드체, 소수점 없음, 둥둥 애니메이션 (크기는 기본 타이머 크기 — 더 키우면 아래 보스 HP바와 겹친다)
            if (!_wasWaitTime)
            {
                timerText.enableAutoSizing = false;
                timerText.fontSize = _timerTextBaseFontSize;
                timerText.fontStyle = FontStyles.Bold;
                _wasWaitTime = true;
            }

            int sec = Mathf.CeilToInt(remaining);
            if (sec != _lastTimerSec)
            {
                _lastTimerSec = sec;
                timerText.text = sec.ToString();
                
                timerText.rectTransform.DOKill(true);
                timerText.rectTransform.localScale = _timerTextBaseScale;
                timerText.rectTransform.DOPunchScale(Vector3.one * 0.3f, 0.2f, 2, 0.5f).SetEase(Ease.OutCubic)
                    .SetLink(timerText.gameObject);
            }
        }
        else
        {
            // 웨이브(보스) 시간: 원래 크기, 원래 스타일, 소수점 2자리, 애니메이션 없음
            if (_wasWaitTime)
            {
                timerText.enableAutoSizing = _timerTextBaseAutoSize;
                if (!_timerTextBaseAutoSize)
                    timerText.fontSize = _timerTextBaseFontSize;
                timerText.fontStyle = _timerTextBaseFontStyle;
                
                timerText.rectTransform.DOKill(true);
                timerText.rectTransform.localScale = _timerTextBaseScale;
                _wasWaitTime = false;
            }
            
            // 매 프레임 업데이트되므로 부드럽게 소수점 표시
            timerText.text = remaining.ToString("F2");
        }
    }

    private void BossHpShakeAnimation()
    {
        if (currentLineSlider == null) return;

        RectTransform target = currentLineSlider.transform as RectTransform;
        if (target == null) return;
        
        // 이전 위치 트윈 제거 및 위치 초기화
        target.DOKill(true);

        // UI 요소이므로 DOShakeAnchorPos 사용
        PresentationRandom.CreateTween(() => target.DOShakeAnchorPos(0.2f, bossBarShakePower, bossBarShakeVibrato, 90, false, true))
            .SetLink(target.gameObject);
    }

    /// <summary>Consumes input during the committed end transition while remaining visuals run.</summary>
    public void BlockGameplayInput()
    {
        if (_endInputShield != null) return;
        _endInputShield = new GameObject("GameEndInputShield", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
        var canvas = _endInputShield.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 2000;
        var graphic = new GameObject("Shield", typeof(RectTransform), typeof(Image));
        graphic.transform.SetParent(_endInputShield.transform, false);
        var rect = (RectTransform)graphic.transform;
        rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        graphic.GetComponent<Image>().color = Color.clear;
    }

    /// <summary>Shows the imported result once with the committed run snapshot and a full gameplay pause.</summary>
    public void ShowResult(bool isWin, ResultScreenData data = null)
    {
        if (_resultShown) return;
        _resultShown = true;
        _resultData = data;
        _timeScale.Pause(this);
        // 해킹 스택 링은 전투 HUD라 결과 화면 위에 남기지 않는다.
        _hackingHud?.Hide();
        if (_endInputShield != null) _endInputShield.SetActive(false);
        if (_resultScreen != null && data != null)
        {
            _resultScreen.UseUnscaledTime = true;
            _resultScreen.Show(data, ResultScreenTone.Plain, true, isWin);
        }
        else if (resultPanel != null) resultPanel.SetActive(true);
    }

    public void HideStartButton()
    {
        if (startButton != null) startButton.gameObject.SetActive(false);
        if (startPanel  != null) startPanel.SetActive(false);
    }

    private void OnResultDamageChartRequested()
    {
        if (VContainer.IObjectResolverExtensions.TryResolve(_resolver, out IngameDamageChart chart))
            chart.OpenFinal(_resultScreen.GetComponentInParent<Canvas>(true));
    }

    private bool _adRewardBusy;

    private void OnResultAdRewardRequested() => WatchAdForBonusAsync().Forget();

    /// <summary>보상 더 받기: 보상형 광고를 끝까지 보면(광고 제거 구매자는 바로) 골드와 정수를 한 번 더 받는다.</summary>
    private async UniTaskVoid WatchAdForBonusAsync()
    {
        if (_adRewardBusy || _gameManager == null || _resultScreen == null) return;
        string account = BackEnd.Backend.UserInDate;
        if (string.IsNullOrEmpty(account) || Player.PlayerData?.IsReady != true || !_gameManager.CanGrantAdBonusReward) return;
        _adRewardBusy = true;
        _resultScreen.SetAdRewardBusy(true);
        try
        {
            if (!Player.PlayerData.HasRemoveAds)
            {
                var settings = Resources.Load<BattleCurrencyRewardConfig>(BattleCurrencyRewardConfig.ResourcePath)?.ShopSettings;
                bool watched = settings != null && await GaeGGUL.Shop.ShopAds.ShowAsync(settings.RewardedAdUnitIdAndroid,
                    this.GetCancellationTokenOnDestroy());
                if (!watched) return;
            }
            if (this == null || BackEnd.Backend.UserInDate != account || Player.PlayerData?.IsReady != true
                || !_gameManager.CanGrantAdBonusReward) return;
            _resultScreen.ApplyAdBonus(_gameManager.GrantAdBonusReward());
        }
        finally
        {
            _adRewardBusy = false;
            if (this != null && _resultScreen != null) _resultScreen.SetAdRewardBusy(false);
        }
    }

    private void OnRetryButtonPressed() => RequestBattleRestart();

    public bool IsBattleNavigationBusy => _navigationStarted || _gameManager.IsSavingBattleStart;

    public void RequestBattleRestart()
    {
        if (_navigationStarted) return;
        if (_gameManager.IsSavingBattleStart)
        {
            ShowNavigationFailure(L10n.Get("sortie_saving"));
            return;
        }
        RetryAsync().Forget();
    }

    private async UniTaskVoid RetryAsync()
    {
        _navigationStarted = true;
        SetResultNavigationBusy(true);
        bool loaded = false;
        var token = this.GetCancellationTokenOnDestroy();
        try
        {
            string scene = SceneManager.GetActiveScene().name;
            bool paid = (scene == "IngameScene" || scene == "HardIngameScene") && !_gameManager.IsEditorPreview;
            if (paid)
            {
                var config = RM.Load<StaminaConfig>("Data/StaminaConfig");
                if (config == null || config.CurrentStageEntryCost <= 0)
                    throw new System.InvalidOperationException("출격 비용 설정을 확인해 주세요.");
                var balance = VContainer.IObjectResolverExtensions.Resolve<EndlessBalanceService>(_resolver);
                var mode = VContainer.IObjectResolverExtensions.Resolve<WaveManager>(_resolver).EndlessMode;
                await balance.PrepareEntryAsync(token, mode);
                token.ThrowIfCancellationRequested();
                var player = Player.PlayerData;
                if (!await player.ReserveEntryAsync(config.CurrentStageEntryCost, scene == "HardIngameScene" ? "HARD" : "NORMAL"))
                {
                    ShowNavigationFailure(player.IsReady && string.IsNullOrEmpty(player.Data.PendingEntryId) && player.Data.Stamina < config.CurrentStageEntryCost
                        ? L10n.GetFormatted("sortie_no_stamina", player.Data.Stamina, config.CurrentStageEntryCost)
                        : L10n.Get("sortie_restart_wait_save"));
                    return;
                }
                token.ThrowIfCancellationRequested();
            }
            // Keep the result pause until preflight and durable reservation have succeeded.
            if (_gameManager.IsFinished) _gameManager.CancelEndPresentation();
            if (paid)
                await VContainer.IObjectResolverExtensions.Resolve<SceneChangeManager>(_resolver).TransitionToSceneAsync(scene);
            else
                await Addressables.LoadSceneAsync(scene).ToUniTask();
            loaded = true;
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception error)
        {
            Debug.LogWarning("다시하기 실패: " + error.Message);
            if (this != null) ShowNavigationFailure(L10n.Get("sortie_restart_failed"));
        }
        finally
        {
            if (this != null && !loaded)
            {
                _navigationStarted = false;
                SetResultNavigationBusy(false);
            }
        }
    }

    private void ShowNavigationFailure(string message)
    {
        if (_navigationToast == null)
            _navigationToast = FindFirstObjectByType<CenterToast>(FindObjectsInactive.Include);
        _navigationToast?.Show(message, CenterToastKind.Warning);
    }

    private void OnHomeButtonPressed()
    {
        if (_navigationStarted) return;
        if (_resultHomeRequested != null)
        {
            _resultHomeRequested();
            return;
        }
        _navigationStarted = true;
        HandOffRewardsToLobby();
        _gameManager.CancelEndPresentation();
        _timeScale.ReleaseAll();
        // 결과창 → 로딩창 → 로비. 로비는 로딩창이 걷힌 뒤 받은 보상을 상단으로 날린다(LobbyRewardFlight).
        if (VContainer.IObjectResolverExtensions.TryResolve(_resolver, out SceneChangeManager scenes))
        {
            VContainer.IObjectResolverExtensions.TryResolve(_resolver, out GlobalUIManager loading);
            scenes.TransitionToSceneAsync("LobbyScene", afterLoad: () => HoldLobbyLoadingAsync(loading)).Forget();
        }
        else
            Addressables.LoadSceneAsync("LobbyScene");
    }

    /// <summary>로비는 금방 불러와져 드론 4기 로딩창이 한순간만 보인다. 결과에서 돌아갈 때는 진행 바가 차오르는 동안 최소 시간 보여 준다.</summary>
    private static async UniTask HoldLobbyLoadingAsync(GlobalUIManager loading)
    {
        const float holdSeconds = 1.4f;
        var token = Application.exitCancellationToken;
        for (float elapsed = 0f; elapsed < holdSeconds; elapsed += Time.unscaledDeltaTime)
        {
            loading?.ReportLoadingProgress(Mathf.Lerp(0.6f, 0.95f, elapsed / holdSeconds), L10n.Get("loading_lobby_preparing"));
            await UniTask.Yield(PlayerLoopTiming.Update, token);
        }
    }

    /// <summary>결과창에 표시한 실제 지급량(골드, 정수, 계정 경험치)을 로비 연출에 넘긴다.</summary>
    private void HandOffRewardsToLobby()
    {
        var shown = _resultScreen != null ? _resultScreen.ShownRewards : null;
        if (_resultData == null || shown == null || shown.Length == 0) { BattleRewardHandoff.Set(null); return; }
        int currencyCount = _resultData.Rewards?.Length ?? 0;
        var entries = new System.Collections.Generic.List<BattleRewardHandoff.Entry>(shown.Length);
        for (int i = 0; i < shown.Length; i++)
        {
            // GameManager가 골드, 정수 순서로 채우고 결과창이 계정 경험치를 마지막에 붙인다.
            var target = i >= currencyCount ? BattleRewardHandoff.Target.Experience
                : i == 0 ? BattleRewardHandoff.Target.Gold : BattleRewardHandoff.Target.Essence;
            entries.Add(new BattleRewardHandoff.Entry(target, shown[i].Icon, shown[i].Amount));
        }
        BattleRewardHandoff.Set(entries);
    }

    private void OnDestroy()
    {
        if (_resultScreen != null)
        {
            _resultScreen.RetryRequested -= OnRetryButtonPressed;
            _resultScreen.HomeRequested -= OnHomeButtonPressed;
            _resultScreen.DamageChartRequested -= OnResultDamageChartRequested;
            _resultScreen.AdRewardRequested -= OnResultAdRewardRequested;
        }
        if (_endInputShield != null) Destroy(_endInputShield);
        _timeScale?.Release(this);
    }
}
