using AssetKits.ParticleImage;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

// ════════════════════════════════════════════════════════
// UIManager — 전투 HUD와 결과 화면을 그린다(MVP의 V).
// 값과 버튼 처리는 BattleHudPresenter, BattleResultPresenter가 맡는다.
// ════════════════════════════════════════════════════════
public class UIManager : MonoBehaviour
{
    /// <summary>소환 버튼을 눌렀다.</summary>
    public event System.Action SummonPressed;
    /// <summary>시작 버튼을 눌렀다.</summary>
    public event System.Action StartPressed;
    /// <summary>결과 화면을 여는 순간. 전투를 멈추는 데 쓴다.</summary>
    public event System.Action ResultShown;
    public event System.Action RetryRequested;
    public event System.Action HomeRequested;
    public event System.Action DamageChartRequested;
    public event System.Action AdRewardRequested;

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
    private CenterToast _navigationToast;

    /// <summary>결과 화면에 넘긴 전투 기록.</summary>
    public ResultScreenData ResultData { get; private set; }
    /// <summary>결과 화면에 실제로 표시한 지급량.</summary>
    public ResultReward[] ShownRewards => _resultScreen != null ? _resultScreen.ShownRewards : null;
    /// <summary>결과 화면이 놓인 캔버스. 딜표를 그 위에 띄운다.</summary>
    public Canvas ResultCanvas => _resultScreen != null ? _resultScreen.GetComponentInParent<Canvas>(true) : null;

    /// <summary>다시하기를 보일지, 보상 더 받기 칸 자리에 로비로 버튼을 둘지.</summary>
    public void SetResultOptions(bool allowRetry, bool lobbyInAdSlot)
    {
        _resultScreen?.SetRetryAvailable(allowRetry);
        _resultScreen?.SetLobbyInAdSlot(lobbyInAdSlot);
    }

    public void SetAdIcon(Sprite icon) => _resultScreen?.SetAdIcon(icon);
    public void SetAdRewardBusy(bool busy) => _resultScreen?.SetAdRewardBusy(busy);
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
        if (summonButton != null)
        {
            summonButton.onClick.AddListener(() => SummonPressed?.Invoke());
            // 연타 체감을 위해 누르는 순간 소환한다. 씬 저작은 바꾸지 않는다.
            if (summonButton.GetComponent<PressToClickButton>() == null)
                summonButton.gameObject.AddComponent<PressToClickButton>();
        }

        if (startButton != null)
            startButton.onClick.AddListener(() => StartPressed?.Invoke());

        if (timerText != null)
        {
            _timerTextBaseScale = timerText.rectTransform.localScale;
            _timerTextBaseFontSize = timerText.fontSize;
            _timerTextBaseFontStyle = timerText.fontStyle;
            _timerTextBaseAutoSize = timerText.enableAutoSizing;
        }
        if (currencyText != null)
        {
            _currencyTextRect = currencyText.rectTransform;
            _currencyTextBaseScale = _currencyTextRect.localScale;
            _currencyTextBaseColor = currencyText.color;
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
            retryButton.onClick.AddListener(RaiseRetry);

        if (homeButton != null)
            homeButton.onClick.AddListener(RaiseHome);

        if (resultPanel != null)
            resultPanel.SetActive(false);
        if (_resultScreen != null)
        {
            _resultScreen.gameObject.SetActive(false);
            _resultScreen.RetryRequested += RaiseRetry;
            _resultScreen.HomeRequested += RaiseHome;
            _resultScreen.DamageChartRequested += RaiseDamageChart;
            _resultScreen.AdRewardRequested += RaiseAdReward;
        }
    }

    private void RaiseRetry() => RetryRequested?.Invoke();
    private void RaiseHome() => HomeRequested?.Invoke();
    private void RaiseDamageChart() => DamageChartRequested?.Invoke();
    private void RaiseAdReward() => AdRewardRequested?.Invoke();

    /// <summary>보스 체력바에 해킹 스택 링을 붙인다. 드론을 쓰는 전투에서만 부른다.</summary>
    public void AttachHackingHud(DroneHackingRuntime hacking)
    {
        if (_bossHpBar == null) return;
        _hackingHud = gameObject.AddComponent<HackingHud>();
        _hackingHud.Initialize(hacking, _bossHpBar);
    }

    /// <summary>다음 소환 비용.</summary>
    public void SetSpawnCost(float cost)
    {
        if (spawnCostText != null) spawnCostText.text = $"{(int)cost}";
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

    /// <summary>보유 식량. animate가 거짓이면 연출 없이 바로 쓴다.</summary>
    public void SetCurrency(float current, bool animate)
    {
        if (currencyText == null) return;

        int target = Mathf.FloorToInt(current);
        if (!animate || target == _displayedCurrency)
        {
            _displayedCurrency = target;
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
        ResultData = data;
        ResultShown?.Invoke();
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

    /// <summary>광고로 한 번 더 받은 보상을 결과 화면에 더한다.</summary>
    public void ApplyAdBonus(int[] extra) => _resultScreen?.ApplyAdBonus(extra);

    /// <summary>다시하기나 이동이 막힌 이유를 알린다.</summary>
    public void ShowWarning(string message)
    {
        if (_navigationToast == null)
            _navigationToast = FindFirstObjectByType<CenterToast>(FindObjectsInactive.Include);
        _navigationToast?.Show(message, CenterToastKind.Warning);
    }

    private void OnDestroy()
    {
        if (_resultScreen != null)
        {
            _resultScreen.RetryRequested -= RaiseRetry;
            _resultScreen.HomeRequested -= RaiseHome;
            _resultScreen.DamageChartRequested -= RaiseDamageChart;
            _resultScreen.AdRewardRequested -= RaiseAdReward;
        }
        if (_endInputShield != null) Destroy(_endInputShield);
    }
}
