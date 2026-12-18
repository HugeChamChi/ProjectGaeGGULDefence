using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using VContainer;
using GaeGGUL.UI;
using GaeGGUL.UI.Totem;

/// <summary>
/// 보스 처치 토템 보상 화면 (design/test_1~4 스케치 기반).
///
/// 흐름: 화면 어두워짐 → 사선 띠 3개가 좌우에서 번갈아 등장(개요) → 띠 터치 → 상세
///       (큰 아이콘 · 이름 · 설명 · 미니 그리드 범위 · 확정) → 확정 시 인벤토리에 넣고 닫힘.
///       상세에서 확정 버튼이 아닌 곳을 누르면 개요로 돌아간다. 시간 제한과 자동 선택은 없다.
///
/// 열려 있는 동안 게임 속도 0 · 보스 타이머 정지 · 유닛 루프 정지.
/// 인벤토리가 가득 차면 fallbackFood 만큼 식량으로 바뀐다 (안내는 튜토리얼 담당).
/// 화면 요소는 처음 열 때 코드로 만든다 — 이 컴포넌트가 붙은 오브젝트에 Canvas가 있어야 한다.
/// 모든 연출은 실제 시간(SetUpdate(true))으로 재생된다.
/// </summary>
[DefaultExecutionOrder(300)]
public class TotemRewardUI : MonoBehaviour
{
    [VContainer.Inject] private ExpManager _expManager;
    [Inject] private GameManager _gameManager;
    private const int ChoiceCount = 3;
    [VContainer.Inject] private EndlessRunService _runPenalties;
    private const float TextBlockWidth = 0.55f;
    private const float DetailBlockWidth = 0.84f;
    private const float GrowthDetailFontScale = 0.8f;
    private const float GrowthDetailIconScale = 0.75f;
    private const float GrowthDetailIconHeight = 0.84f;
    private const float BackArrowSize = 110f;
    private const float DotSize = 22f;
    private const float RangeBoxPadding = 5f;  // 정보창 Grid_List와 같은 값
    private const float RangeBoxSpacing = 3f;
    // FxLab_TotemChoice / 01 DIAGONAL SLASH, at the 1080px reference width.
    private const float SlashReferenceWidth = 1080f;
    private const float SlashDistance = 1250f;
    private const float SlashSlope = 0.414f;
    private const float SlashOvershoot = 24f;
    private const float SlashSettleSeconds = 0.095f;
    private const float SlashFadeSeconds = 0.035f;
    private const float SlashIconDelay = 0.10f;
    private const float SlashIconSeconds = 0.23f;
    private const float SlashCopyDelay = 0.065f;
    private const float SlashCopySeconds = 0.22f;
    private const float SlashCopyOffset = 95f;
    private const float DetailDescriptionMinimumSize = UiTypography.BodySize;
    private const float DetailRangeGap = 24f;
    private static readonly Vector2 ConfirmSize = new Vector2(740f, 150f);
    private static readonly Color ConfirmColor = new Color(1f, 0.72f, 0.17f, 1f);
    private static readonly Color TextDark = new Color(0.08f, 0.08f, 0.08f, 1f);
    private static readonly Color PanelDark = new Color(0f, 0f, 0f, 0.5f);

    [Inject] private TimerController _timerManager;
    [Inject] private TimeScaleService _timeScale;
    [Inject] private GridManager _gridManager;
    [Inject] private FieldPauseVisuals _fieldPause;
    [Inject] private CurrencyManager _currencyManager;
    [Inject] private TotemInventory _inventory;
    [Inject] private WaveManager _waveManager;

    [SerializeField] private TotemRewardSettings _settings;
    [SerializeField] private GaeGGUL.Tutorial.IngameTutorialSettings _tutorialSettings;
    [Header("토템 풀 (랜덤 3개 대상)")]
    [SerializeField] private TotemData[] _totemPool;
    /// <summary>Authored reward pool, also used by the debug menu's totem catalog.</summary>
    public IReadOnlyList<TotemData> TotemPool => LevelTotemCatalog.All;
    [Header("인벤토리 가득 찼을 때 대체 식량")]
    [SerializeField] private float _fallbackFood = 500f;

    /// <summary>개요 띠에 설명을 표시할지 (다음에 열 때 반영).</summary>
    public bool ShowDescriptionOnOverview { get; set; }
    /// <summary>상세 화면 좌우 밀기 허용 (다음에 열 때 반영).</summary>
    public bool AllowDetailSwipe { get; set; }
    /// <summary>띠 색을 등급 색으로 (다음에 열 때 반영).</summary>
    public bool UseTierColors { get; set; }
    /// <summary>보상 화면이 열려 있는지.</summary>
    public bool IsOpen => _isOpen;
    /// <summary>Raised for every reward opening, including queued and tutorial rewards.</summary>
    public event Action Opening;
    /// <summary>True when the overview has finished its entrance.</summary>
    public bool IsReadyForSelection => _isOpen && !_busy && _overview != null && _overview.gameObject.activeInHierarchy;
    /// <summary>Overview target for a non-interactive tutorial highlight.</summary>
    public RectTransform ChoiceArea => _overview;
    public RectTransform RequiredChoiceArea => _bands[_choices.IndexOf(_tutorialSettings.RequiredTotem)].Icon.rectTransform;
    public RectTransform RequiredChoiceDescriptionArea => _bands[_choices.IndexOf(_tutorialSettings.RequiredTotem)].TextBlock;
    public bool IsReadyForConfirmation => _isOpen && !_busy && _detail != null && _detail.gameObject.activeInHierarchy;
    public RectTransform ConfirmationArea => _confirmationArea;
    /// <summary>Current settled detail, used by the tutorial's real swipe lesson.</summary>
    public TotemData DetailChoice => IsReadyForConfirmation ? _choices[_detailIndex] : null;
    /// <summary>Background receiving horizontal detail swipes.</summary>
    public RectTransform DetailSwipeArea => _detailBackground != null ? _detailBackground.rectTransform : null;
    /// <summary>Actual rotation badge shown beside the current detail range.</summary>
    public RectTransform DetailRotationBadge => _rangeGrid != null
        ? _rangeGrid.GetComponentInChildren<TotemRotateBadgeView>()?.transform as RectTransform : null;
    /// <summary>Enables the final required reward only after the browsing lesson.</summary>
    public bool AllowTutorialConfirmation { get; set; }
    /// <summary>Enables returning to overview when the tutorial asks for a second selection.</summary>
    public bool AllowTutorialBack { get; set; }
    private bool _tutorialBrowsing;

    /// <summary>Allows real swipes while retaining the authored required reward for confirmation.</summary>
    public void SetTutorialBrowsing(bool enabled)
    {
        _tutorialBrowsing = enabled;
        RefreshSwipePermission();
    }

    private void RefreshSwipePermission()
    {
        if (_swipeArea == null) return;
        _swipeArea.SwipeEnabled = (HasRequiredChoice ? _tutorialBrowsing : AllowDetailSwipe) && _choices.Count > 1;
        _swipeHint.gameObject.SetActive(_swipeArea.SwipeEnabled);
        foreach (var dot in _dots) dot.gameObject.SetActive(_swipeArea.SwipeEnabled);
    }
    private RectTransform _confirmationArea;
    private bool HasRequiredChoice => _tutorialSettings != null && _tutorialSettings.RequiredTotem != null && _tutorialSettings.RequiredTotem.IsLevelTotem;

    private sealed class BandView
    {
        public RectTransform Root;
        public UIPolygonGraphic Shape;
        public Image Icon;
        public TotemRotateBadgeView RotateBadge;
        public TextMeshProUGUI Name;
        public GameObject DescriptionPanel;
        public TextMeshProUGUI Description;
        public UI_TotemRangeGrid Range;
        public LayoutElement RangeLayout;
        public RectTransform TextBlock;
        public CanvasGroup Group;
        public CanvasGroup SpeedLines;
        public Vector2 CopyHome;
        public Vector2[] Points;
    }

    private readonly List<TotemData> _choices = new List<TotemData>();
    private readonly HashSet<int> _chosenTotems = new HashSet<int>();
    private readonly Queue<Action> _pending = new Queue<Action>();
    private readonly BandView[] _bands = new BandView[ChoiceCount];
    private readonly List<Image> _dots = new List<Image>();

    private RectTransform _root;
    private CanvasGroup _rootGroup;
    private RectTransform _container;
    private Image _dim;
    private RectTransform _overview;
    private CanvasGroup _overviewGroup;
    private FullScreenUiBackdrop _overviewFrame;
    private Vector2 _overviewSize;
    private RectTransform _detail;
    private CanvasGroup _detailGroup;
    private Image _detailBackground;
    private TotemRewardSwipeArea _swipeArea;
    private RectTransform _detailContent;
    private CanvasGroup _detailContentGroup;
    private Image _detailIcon;
    private TextMeshProUGUI _detailName;
    private TextMeshProUGUI _detailDescription;
    private Toggle _descriptionToggle;
    private bool _showDetailedDescription;
    private UI_TotemRangeGrid _rangeGrid;
    private TextMeshProUGUI _swipeHint;

    private Action _onChoiceMade;
    private bool _isOpen;
    private bool _busy;
    private int _detailIndex = -1;
    private CancellationTokenSource _selectionCts;
    private readonly object _tweenOwner = new object();
    private RectTransform _retryPanel;
    private bool _rewardGranted;

    private void Start()
    {
        if (_waveManager != null) _waveManager.OnRunStopped += CancelPendingRewards;
    }

    private void Awake()
    {
        if (_settings != null)
        {
            ShowDescriptionOnOverview = _settings.ShowDescriptionOnOverview;
            AllowDetailSwipe = _settings.AllowDetailSwipe;
            UseTierColors = _settings.UseTierColors;
        }
    }

    // ── 열기 ───────────────────────────────────────────────────

    /// <summary>보상 선택을 연다. 이미 열려 있으면 닫힌 뒤 이어서 연다. 선택이 끝나면 onChoiceMade를 부른다.</summary>
    public void Show(Action onChoiceMade)
    {
        if (!isActiveAndEnabled || _gameManager == null || _gameManager.IsFinished) return;
        if (_isOpen) { _pending.Enqueue(onChoiceMade); return; }
        ShowAsync(onChoiceMade).Forget();
    }

    private async UniTaskVoid ShowAsync(Action onChoiceMade)
    {
        if (_settings == null)
        {
            Debug.LogError("[TotemRewardUI] TotemRewardSettings 미연결");
            onChoiceMade?.Invoke();
            return;
        }

        var choices = _tutorialSettings != null && _tutorialSettings.RequiredTotem != null && _tutorialSettings.RequiredTotem.IsLevelTotem
            ? new List<TotemData>(_tutorialSettings.TotemChoices)
            : TotemChoiceRoller.Roll(_totemPool, _chosenTotems, _runPenalties?.GetChoiceCount(ChoiceCount) ?? ChoiceCount);
        if (choices.Count == 0)
        {
            Debug.LogWarning("[TotemRewardUI] 뽑을 토템이 없음");
            onChoiceMade?.Invoke();
            return;
        }

        _selectionCts = CancellationTokenSource.CreateLinkedTokenSource(this.GetCancellationTokenOnDestroy());
        var token = _selectionCts.Token;
        _isOpen = true;
        _busy = true;
        _onChoiceMade = onChoiceMade;
        _rewardGranted = false;
        _choices.Clear();
        _choices.AddRange(choices);
        Opening?.Invoke();
        PauseGame(token);

        await LoadChoicesAsync(token);
    }

    private async UniTask LoadChoicesAsync(CancellationToken token)
    {
        _busy = true;
        if (_retryPanel != null) _retryPanel.gameObject.SetActive(false);

        try
        {
            var loads = new List<UniTask>();
            foreach (var data in _choices) loads.Add(data.LoadAssetsAsync());
            await UniTask.WhenAll(loads).AttachExternalCancellation(token);
            token.ThrowIfCancellationRequested();

            EnsureBuilt();
            PopulateOverview();
            await PlayEntranceAsync(token);
        }
        catch (OperationCanceledException)
        {
            if (OwnsSelection(token) && !token.IsCancellationRequested) ShowRetry();
        }
        catch (Exception error)
        {
            if (OwnsSelection(token)) ShowRetry();
            Debug.LogWarning($"[TotemRewardUI] 보상 표시 실패, 같은 후보로 재시도 가능: {error.Message}", this);
        }
        finally { if (OwnsSelection(token)) _busy = false; }
    }

    private void ShowRetry()
    {
        if (_gameManager == null || _gameManager.IsFinished) { CancelPendingRewards(); return; }
        DOTween.Kill(_tweenOwner, false);
        if (_container != null) _container.gameObject.SetActive(false);
        if (_retryPanel == null)
        {
            var backdrop = NewImage("RewardRetry", transform, Color.black);
            _retryPanel = backdrop.rectTransform;
            Stretch(_retryPanel);
            var button = backdrop.gameObject.AddComponent<Button>();
            button.onClick.AddListener(RetryReward);
            var label = NewText("RetryLabel", _retryPanel, UiTypography.BodySize, Color.white, TextAlignmentOptions.Center);
            Stretch(label.rectTransform);
            label.text = L10n.Get("totem_reward_failed");
        }
        if (_rootGroup != null) { _rootGroup.alpha = 1f; _rootGroup.blocksRaycasts = true; }
        _retryPanel.SetAsLastSibling();
        _retryPanel.gameObject.SetActive(true);
    }

    private void RetryReward()
    {
        if (_busy || !_isOpen || !isActiveAndEnabled) return;
        if (_gameManager == null || _gameManager.IsFinished) { CancelPendingRewards(); return; }
        if (_selectionCts == null)
        {
            _selectionCts = CancellationTokenSource.CreateLinkedTokenSource(this.GetCancellationTokenOnDestroy());
            PauseGame(_selectionCts.Token);
        }
        if (_rewardGranted) CloseAsync(_selectionCts.Token).Forget();
        else LoadChoicesAsync(_selectionCts.Token).Forget();
    }

    // ── 연출 ───────────────────────────────────────────────────

    private UniTask PlayEntranceAsync(CancellationToken token)
    {
        _container.gameObject.SetActive(true);
        _rootGroup.alpha = 1f;
        _rootGroup.blocksRaycasts = true;
        _detail.gameObject.SetActive(false);
        _overview.gameObject.SetActive(true);
        _overviewGroup.alpha = 1f;
        _dim.color = new Color(0f, 0f, 0f, _settings.DimAlpha);
        for (int i = 0; i < _bands.Length; i++)
        {
            var band = _bands[i];
            band.Root.gameObject.SetActive(i < _choices.Count);
            band.Root.anchoredPosition = Vector2.zero;
            band.Root.localScale = Vector3.one;
            band.Group.alpha = 1f;
            band.SpeedLines.alpha = 0f;
            band.Icon.transform.localScale = Vector3.one;
            band.TextBlock.anchoredPosition = band.CopyHome;
        }
        return UniTask.CompletedTask;
    }

    private UniTask SlideBandInAsync(BandView band, int slot, CancellationToken token)
    {
        var sequence = DOTween.Sequence().SetUpdate(true).SetDelay(slot * _settings.BandStaggerSeconds);
        sequence.Insert(0f, band.Group.DOFade(1f, SlashFadeSeconds));
        sequence.Insert(0f, band.Root.DOAnchorPos(-SlashDirection(slot) * SlashOvershoot * SlashScale,
            _settings.BandSlideSeconds).SetEase(Ease.OutQuart));
        sequence.Insert(_settings.BandSlideSeconds, band.Root.DOAnchorPos(Vector2.zero, SlashSettleSeconds).SetEase(Ease.OutQuad));
        sequence.Insert(SlashIconDelay, band.Icon.transform.DOScale(1f, SlashIconSeconds).SetEase(Ease.OutBack, 2f));
        sequence.Insert(SlashCopyDelay, band.TextBlock.DOAnchorPos(band.CopyHome, SlashCopySeconds).SetEase(Ease.OutQuart));
        sequence.Insert(SlashIconDelay, band.SpeedLines.DOFade(0.85f, SlashFadeSeconds));
        sequence.Insert(SlashIconDelay + SlashFadeSeconds, band.SpeedLines.DOFade(0f, 0.15f));
        return AwaitTween(sequence, token);
    }

    private float SlashScale => _overview.rect.width / SlashReferenceWidth;
    private static Vector2 SlashDirection(int slot) => new Vector2(SlideSign(slot), SlideSign(slot) * SlashSlope);

    /// <summary>위 · 아래 띠는 왼쪽에서, 가운데 띠는 오른쪽에서 들어온다 (아이콘 쪽과 같은 방향).</summary>
    private static float SlideSign(int slot) => slot % 2 == 0 ? -1f : 1f;

    // ── 개요 (사선 띠) ─────────────────────────────────────────

    private void PopulateOverview()
    {
        _overviewFrame.Refresh();
        LayoutOverview();
        for (int i = 0; i < _choices.Count; i++)
        {
            var data = _choices[i];
            var band = _bands[i];
            band.Shape.color = BandColor(i);
            band.Icon.sprite = data.icon;
            band.Icon.enabled = data.icon != null;
            band.RotateBadge?.SetData(data);
            band.Name.text = data.DisplayName;
            band.Description.text = data.GetDisplayDescription(detailed: false);
            band.DescriptionPanel.SetActive(!string.IsNullOrWhiteSpace(band.Description.text));
            LayoutRebuilder.ForceRebuildLayoutImmediate(band.TextBlock);
            band.Range?.SetData(data);
        }
    }

    private Color BandColor(int slot) =>
        _settings.GetBandColor(slot, _choices[slot].tier, UseTierColors);

    private void OnBandClicked(int slot)
    {
        if (_busy || !_isOpen || slot < 0 || slot >= _choices.Count) return;
        if (HasRequiredChoice && _choices[slot] != _tutorialSettings.RequiredTotem) return;
        _bands[slot].Root.DOKill(true);
        _bands[slot].Icon.transform.DOKill(true);
        OpenDetailAsync(slot, _selectionCts.Token).Forget();
    }

    // ── 상세 ───────────────────────────────────────────────────

    private async UniTaskVoid OpenDetailAsync(int slot, CancellationToken token)
    {
        _busy = true;
        try
        {
            _overview.gameObject.SetActive(false);
            _detail.gameObject.SetActive(true);
            _detailGroup.alpha = 1f;
            RefreshSwipePermission();
            _swipeArea.Threshold = _settings.SwipeThreshold;
            _swipeHint.gameObject.SetActive(_swipeArea.SwipeEnabled);
            foreach (var dot in _dots) dot.gameObject.SetActive(_swipeArea.SwipeEnabled);

            ShowDetail(slot);
            _detailBackground.color = BandColor(slot);
            _detailContent.anchoredPosition = Vector2.zero;
            _detailContentGroup.alpha = 1f;
            _detailIcon.transform.localScale = Vector3.one;
        }
        catch (OperationCanceledException) { }
        finally { if (OwnsSelection(token)) _busy = false; }
    }

    private void ShowDetail(int slot)
    {
        _detailIndex = slot;
        var data = _choices[slot];
        _detailIcon.sprite = data.icon;
        _detailIcon.enabled = data.icon != null;
        _detailName.text = data.DisplayName;
        _showDetailedDescription = false;
        RefreshDetailDescription();
        _detailDescription.transform.parent.gameObject.SetActive(!string.IsNullOrWhiteSpace(_detailDescription.text));
        _rangeGrid?.SetData(data);
        for (int i = 0; i < _dots.Count; i++)
        {
            _dots[i].gameObject.SetActive(_swipeArea.SwipeEnabled && i < _choices.Count);
            _dots[i].color = i == slot ? Color.white : new Color(1f, 1f, 1f, 0.35f);
        }
        LayoutRebuilder.ForceRebuildLayoutImmediate(_detailContent);
    }

    private void ToggleDescription(bool detailed)
    {
        if (!_isOpen || _busy || _detailIndex < 0 || !_detail.gameObject.activeSelf)
        {
            _descriptionToggle.SetIsOnWithoutNotify(_showDetailedDescription);
            return;
        }
        _showDetailedDescription = detailed;
        RefreshDetailDescription();
    }

    private void RefreshDetailDescription()
    {
        if (_detailIndex < 0 || _detailIndex >= _choices.Count) return;
        var data = _choices[_detailIndex];
        bool growthDetails = _showDetailedDescription && data.GrowthStages != null && data.GrowthStages.Count > 0;
        _detailDescription.alignment = growthDetails ? TextAlignmentOptions.Left : TextAlignmentOptions.Center;
        _detailDescription.fontSize = _settings.DetailDescriptionSize * (growthDetails ? GrowthDetailFontScale : 1f);
        float iconSize = _settings.DetailIconSize * (growthDetails ? GrowthDetailIconScale : 1f);
        float iconY = _root.rect.height * (growthDetails ? GrowthDetailIconHeight : 0.77f);
        _detailIcon.rectTransform.sizeDelta = Vector2.one * iconSize;
        _detailIcon.rectTransform.anchoredPosition = new Vector2(_root.rect.width * 0.5f, iconY);
        var block = (RectTransform)_detailDescription.transform.parent.parent;
        block.anchoredPosition = new Vector2(_root.rect.width * 0.5f, iconY - iconSize * 0.55f);
        _detailDescription.text = data.GetDisplayDescription(_showDetailedDescription);
        _detailDescription.transform.parent.gameObject.SetActive(!string.IsNullOrWhiteSpace(_detailDescription.text));
        _descriptionToggle.SetIsOnWithoutNotify(_showDetailedDescription);
        FitDetailDescription();
    }

    private void FitDetailDescription()
    {
        var block = (RectTransform)_detailDescription.transform.parent.parent;
        float lowerEdge = _rangeGrid != null
            ? _root.rect.height * 0.31f + _settings.RangeBoxSize.y * _settings.RangeBoxScale * 0.5f
            : _root.rect.height * 0.175f;
        float availableHeight = Mathf.Max(1f, block.anchoredPosition.y - lowerEdge - DetailRangeGap);
        _detailDescription.fontSize = _settings.DetailDescriptionSize;
        block.localScale = Vector3.one;
        LayoutRebuilder.ForceRebuildLayoutImmediate(block);
        while (LayoutUtility.GetPreferredHeight(block) > availableHeight && _detailDescription.fontSize > DetailDescriptionMinimumSize)
        {
            _detailDescription.fontSize -= 1f;
            LayoutRebuilder.ForceRebuildLayoutImmediate(block);
        }
        // Long authored copy stays above the range preview even at the minimum font size.
        float height = LayoutUtility.GetPreferredHeight(block);
        if (height > availableHeight) block.localScale = Vector3.one * (availableHeight / height);
    }

    private void OnDetailSwipe(int direction)
    {
        if (!_isOpen || _busy || _detailIndex < 0 || _choices.Count < 2) return;
        if (_swipeArea == null || !_swipeArea.SwipeEnabled) return;
        int next = (_detailIndex + direction + _choices.Count) % _choices.Count;
        SwitchDetailAsync(next, direction, _selectionCts.Token).Forget();
    }

    private async UniTaskVoid SwitchDetailAsync(int next, int direction, CancellationToken token)
    {
        _busy = true;
        try
        {
            float shift = _root.rect.width * 0.35f;
            float half = _settings.SwitchSeconds * 0.5f;
            var outSeq = DOTween.Sequence().SetUpdate(true)
                .Join(_detailContent.DOAnchorPosX(-direction * shift, half).SetEase(Ease.InCubic))
                .Join(_detailContentGroup.DOFade(0f, half));
            await AwaitTween(outSeq, token);

            ShowDetail(next);
            _detailContent.anchoredPosition = new Vector2(direction * shift, 0f);
            var inSeq = DOTween.Sequence().SetUpdate(true)
                .Join(_detailContent.DOAnchorPosX(0f, half).SetEase(Ease.OutCubic))
                .Join(_detailContentGroup.DOFade(1f, half))
                .Join(_detailBackground.DOColor(BandColor(next), _settings.SwitchSeconds));
            await AwaitTween(inSeq, token);
        }
        catch (OperationCanceledException) { }
        finally { if (OwnsSelection(token)) _busy = false; }
    }

    private void BackToOverview()
    {
        if (!_isOpen || _busy || _detail == null || !_detail.gameObject.activeSelf) return;
        if (HasRequiredChoice && !AllowTutorialBack) return;
        BackToOverviewAsync(_selectionCts.Token).Forget();
    }

    /// <summary>
    /// 개요(띠)를 먼저 온전히 깔아 둔 뒤 그 위의 상세를 걷어낸다.
    /// 개요를 투명에서 올리면 그 사이 뒤의 인게임 화면이 비치므로, 항상 불투명한 층이 한 겹 남도록 쌓는다.
    /// </summary>
    private async UniTaskVoid BackToOverviewAsync(CancellationToken token)
    {
        _busy = true;
        try
        {
            _overview.gameObject.SetActive(true);
            _overviewGroup.alpha = 1f;
            for (int i = 0; i < _choices.Count; i++)
            {
                _bands[i].Root.anchoredPosition = Vector2.zero;
                _bands[i].Group.alpha = 1f;
            }
            await AwaitTween(_detailGroup.DOFade(0f, _settings.SwitchSeconds).SetUpdate(true), token);
        }
        catch (OperationCanceledException) { return; }
        finally { if (OwnsSelection(token)) _busy = false; }

        _detail.gameObject.SetActive(false);
        _detailGroup.alpha = 1f;
        _detailIndex = -1;
    }

    // ── 확정 · 닫기 ────────────────────────────────────────────

    /// <summary>Confirms the settled required reward after the tutorial explanation through the normal grant path.</summary>
    public bool ConfirmTutorialChoice()
    {
        if (!HasRequiredChoice || !IsReadyForConfirmation || DetailChoice != _tutorialSettings.RequiredTotem)
            return false;
        AllowTutorialConfirmation = true;
        OnConfirmClicked();
        AllowTutorialConfirmation = false;
        return true;
    }

    private void OnConfirmClicked()
    {
        if (!isActiveAndEnabled || _selectionCts == null || _gameManager == null || _gameManager.IsFinished || !IsReadyForConfirmation) return;
        if (!_isOpen || _busy || _detailIndex < 0 || _detailIndex >= _choices.Count) return;
        if (HasRequiredChoice && (!AllowTutorialConfirmation || _choices[_detailIndex] != _tutorialSettings.RequiredTotem)) return;
        _busy = true; // Inventory listeners can synchronously reenter selection or stop the run.
        var token = _selectionCts.Token;
        var data = _choices[_detailIndex];
        _rewardGranted = true;
        _chosenTotems.Add(data.totemId);
        if (_inventory == null || !_inventory.TryAdd(data))
        {
            float food = GGD.BackendCharts.RunBalance.Number(GGD.BackendCharts.RunBalance.TotemFullInventoryFood, _fallbackFood);
            Debug.Log($"[TotemRewardUI] 토템 인벤토리 가득 참 — 식량 {food} 지급");
            _currencyManager?.AddCurrency(food);
        }
        if (OwnsSelection(token)) CloseAsync(token).Forget();
    }

    private async UniTaskVoid CloseAsync(CancellationToken token)
    {
        _busy = true;
        try
        {
            _rootGroup.blocksRaycasts = false;
            await AwaitTween(_rootGroup.DOFade(0f, _settings.SwitchSeconds).SetUpdate(true), token);
        }
        catch (OperationCanceledException) { return; }
        finally { if (OwnsSelection(token)) _busy = false; }

        _container.gameObject.SetActive(false);
        _detailIndex = -1;
        _isOpen = false;
        EndSelection();
        ResumeGame();

        var callback = _onChoiceMade;
        _onChoiceMade = null;
        callback?.Invoke();

        if (!_isOpen && _pending.Count > 0) Show(_pending.Dequeue());
    }

    // 새 공격(유닛·드론·보스 패턴)과 타이머는 즉시 멈추고, 이미 날아가던 투사체가 도착할 유예 뒤에 게임을 정지한다.
    private void PauseGame(CancellationToken token)
    {
        bool freezeImmediately = _fieldPause?.MustFreezeImmediately == true;
        _fieldPause?.HoldAttacks(this);
        if (freezeImmediately)
        {
            _timeScale?.Pause(this);
            _fieldPause?.Enter(this);
            return;
        }
        FreezeAfterGraceAsync(token).Forget();
    }

    private async UniTaskVoid FreezeAfterGraceAsync(CancellationToken token)
    {
        float grace = _settings != null ? _settings.ProjectileGraceSeconds : 0f;
        if (grace > 0f && await UniTask.Delay(TimeSpan.FromSeconds(grace), DelayType.UnscaledDeltaTime, cancellationToken: token)
                .SuppressCancellationThrow()) return;
        _timeScale?.Pause(this);
        _fieldPause?.Enter(this); // 전투는 멈추고 화면(대기 모션·보스 대기·이펙트)은 살아 있게
    }

    private void ResumeGame()
    {
        // 토템 선택은 GameState.Playing을 유지한다. EXP 보류를 다음 선택으로 넘긴 뒤 기존 owner를 닫는다.
        _expManager?.FlushPendingLevelUp();
        _timeScale?.Release(this);
        _fieldPause?.Exit(this);
    }

    /// <summary>Cancel pending choices without granting rewards, resuming combat, or completing old callbacks.</summary>
    public void CancelPendingRewards()
    {
        _onChoiceMade = null;
        _pending.Clear();
        _isOpen = false;
        _busy = false;
        _detailIndex = -1;
        EndSelection();
        _choices.Clear();
        _rewardGranted = false;
        if (_retryPanel != null) _retryPanel.gameObject.SetActive(false);
        if (_rootGroup != null) _rootGroup.blocksRaycasts = false;
        if (_container != null) _container.gameObject.SetActive(false);
        _timeScale?.Release(this);
        _fieldPause?.Exit(this, resumeCombat: false);
    }

    private bool OwnsSelection(CancellationToken token) => _selectionCts != null && _selectionCts.Token == token;

    private Tween OwnTween(Tween tween) => tween.SetId(_tweenOwner).SetLink(gameObject);

    private UniTask AwaitTween(Tween tween, CancellationToken token) => OwnTween(tween)
        .ToUniTask(TweenCancelBehaviour.KillAndCancelAwait, token);

    private void EndSelection()
    {
        var cts = _selectionCts;
        _selectionCts = null;
        cts?.Cancel();
        cts?.Dispose();
        DOTween.Kill(_tweenOwner, false);
    }

    private void OnDisable()
    {
        if (!_isOpen || _gameManager == null || _gameManager.IsFinished)
        { CancelPendingRewards(); return; }
        // A temporary UI disable keeps the reward and pause ownership until re-enabled.
        EndSelection();
        _busy = false;
    }

    private void OnEnable()
    {
        if (_isOpen) RetryReward();
    }

    private void OnDestroy()
    {
        if (_waveManager != null) _waveManager.OnRunStopped -= CancelPendingRewards;
        CancelPendingRewards();
    }

    // ── 화면 구성 (최초 1회) ───────────────────────────────────

    private void EnsureBuilt()
    {
        if (_container != null) return;

        _root = (RectTransform)transform;
        _rootGroup = gameObject.GetComponent<CanvasGroup>();
        if (_rootGroup == null) _rootGroup = gameObject.AddComponent<CanvasGroup>();

        _root = NewRect("SafeContent", _root);
        var safeFrame = _root.gameObject.AddComponent<SafeAreaContentFrame>();
        Canvas.ForceUpdateCanvases();
        safeFrame.UseFixedHeight();

        _container = NewRect("Container", _root);
        Stretch(_container);

        _dim = NewImage("Dim", _container, Color.black);
        Stretch(_dim.rectTransform);
        _dim.gameObject.AddComponent<FullScreenUiBackdrop>();

        _overview = NewRect("Overview", _container);
        Stretch(_overview);
        _overviewFrame = _overview.gameObject.AddComponent<FullScreenUiBackdrop>();
        _overviewFrame.Refresh();
        _overviewGroup = _overview.gameObject.AddComponent<CanvasGroup>();
        _overview.gameObject.AddComponent<RectMask2D>();
        for (int i = 0; i < ChoiceCount; i++) _bands[i] = BuildBand(i);

        BuildDetail();
        _container.gameObject.SetActive(false);
    }

    private BandView BuildBand(int slot)
    {
        var band = new BandView();
        band.Root = NewRect($"Band_{slot}", _overview);
        Stretch(band.Root);
        band.Group = band.Root.gameObject.AddComponent<CanvasGroup>();

        band.Shape = band.Root.gameObject.AddComponent<UIPolygonGraphic>();
        var u = _settings.UpperBoundary;
        var l = _settings.LowerBoundary;
        Vector2[] points;
        int[] edges;
        switch (slot)
        {
            case 0:
                points = new[] { new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 1f - u.y), new Vector2(0f, 1f - u.x) };
                edges = new[] { 2 };
                break;
            case 1:
                points = new[] { new Vector2(0f, 1f - u.x), new Vector2(1f, 1f - u.y), new Vector2(1f, 1f - l.y), new Vector2(0f, 1f - l.x) };
                edges = new[] { 0, 2 };
                break;
            default:
                points = new[] { new Vector2(0f, 1f - l.x), new Vector2(1f, 1f - l.y), new Vector2(1f, 0f), new Vector2(0f, 0f) };
                edges = new[] { 0 };
                break;
        }
        band.Shape.SetShape(points, edges, _settings.EdgeColor, _settings.EdgeWidth);
        band.Points = points;
        var button = band.Root.gameObject.AddComponent<Button>();
        button.transition = Selectable.Transition.None;
        button.targetGraphic = band.Shape;
        int captured = slot;
        button.onClick.AddListener(() => OnBandClicked(captured));

        // 아이콘 쪽: 위·아래 띠는 왼쪽, 가운데 띠는 오른쪽 (스케치 test_3)
        bool iconLeft = slot % 2 == 0;
        float iconX = iconLeft ? 0.22f : 0.78f;
        float textX = iconLeft ? 0.675f : 0.325f;
        var size = _overview.rect.size;

        band.Icon = NewImage("Icon", band.Root, Color.white);
        band.Icon.preserveAspect = true;
        band.Icon.raycastTarget = false;
        band.RotateBadge = TotemRotateBadgeView.Create(band.Icon.rectTransform, _settings.RotateBadge,
            _settings.RotateBadge != null ? _settings.RotateBadge.OverviewDiameter : 0f);
        PlaceAt(band.Icon.rectTransform, new Vector2(iconX * size.x, BandMidY(points, iconX) * size.y),
            Vector2.one * _settings.OverviewIconSize);

        band.TextBlock = NewRect("TextBlock", band.Root);
        PlaceAt(band.TextBlock, new Vector2(textX * size.x, BandMidY(points, textX) * size.y),
            new Vector2(TextBlockWidth * size.x, 0f));
        var layout = band.TextBlock.gameObject.AddComponent<VerticalLayoutGroup>();
        layout.childAlignment = TextAnchor.MiddleCenter;
        layout.childControlWidth = true; layout.childControlHeight = true;
        layout.childForceExpandWidth = true; layout.childForceExpandHeight = false;
        layout.spacing = 14f;
        band.TextBlock.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var align = TextAlignmentOptions.Center;
        band.Name = NewText("Name", band.TextBlock, _settings.OverviewNameSize, Color.white, align);
        band.Name.fontStyle = FontStyles.Bold;
        band.Name.outlineWidth = 0.25f;
        band.Name.outlineColor = Color.black;

        band.Description = NewPanelText(band.TextBlock, _settings.OverviewDescriptionSize, align, out band.DescriptionPanel);
        band.DescriptionPanel.GetComponent<Image>().color = new Color(0f, 0f, 0f, .19f);
        if (_settings.RangeDisplaySettings != null && _settings.RangeCellPrefab != null)
        {
            var holder = NewRect("OverviewRange", band.TextBlock);
            band.RangeLayout = holder.gameObject.AddComponent<LayoutElement>();
            band.RangeLayout.preferredHeight = 210f;
            holder.gameObject.AddComponent<CanvasGroup>().blocksRaycasts = false;
            var box = NewImage("Grid_List", holder, new Color(0f, 0f, 0f, .19f));
            box.raycastTarget = false;
            Stretch(box.rectTransform);
            var rangeLayout = box.gameObject.AddComponent<UIGridLayout>();
            rangeLayout.paddingLeft = rangeLayout.paddingRight = rangeLayout.paddingTop = rangeLayout.paddingBottom = RangeBoxPadding;
            rangeLayout.spacing = Vector2.one * RangeBoxSpacing;
            band.Range = holder.gameObject.AddComponent<UI_TotemRangeGrid>();
            band.Range.Configure(_settings.RangeDisplaySettings, _settings.RangeCellPrefab, rangeLayout);
        }
        band.CopyHome = band.TextBlock.anchoredPosition;
        var lines = NewRect("Impact Speed Lines", band.Root);
        Stretch(lines);
        band.SpeedLines = lines.gameObject.AddComponent<CanvasGroup>();
        band.SpeedLines.blocksRaycasts = false;
        band.SpeedLines.interactable = false;
        band.SpeedLines.alpha = 0f;
        for (int j = 0; j < 5; j++)
        {
            var line = NewImage($"Streak_{j}", lines, Color.white);
            line.raycastTarget = false;
            PlaceAt(line.rectTransform, new Vector2(size.x * 0.5f + (j % 2 == 0 ? -430f : 430f) * SlashScale,
                band.Icon.rectTransform.anchoredPosition.y + (j - 2) * 65f * SlashScale),
                new Vector2(140f + j * 19f, 7f + j % 2 * 4f) * SlashScale);
            line.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 18f);
        }
        return band;
    }

    private void LateUpdate()
    {
        if (_overview == null || !_isOpen || _busy || _overviewSize == _overview.rect.size) return;
        LayoutOverview();
    }

    private void LayoutOverview()
    {
        _overviewSize = _overview.rect.size;
        // Match the lab's 1080x1900 board while letting the colored bands fill every aspect ratio.
        float contentScale = Mathf.Min(_overviewSize.x / 1080f, _overviewSize.y / 1900f);
        for (int i = 0; i < _bands.Length; i++)
        {
            var band = _bands[i];
            bool left = i % 2 == 0;
            float iconX = left ? 230f / 1080f : 840f / 1080f;
            float textX = left ? 720f / 1080f : 350f / 1080f;
            float iconY = i == 0 ? 1550f / 1900f : i == 1 ? 1070f / 1900f : 350f / 1900f;
            float textY = i == 0 ? 1620f / 1900f : i == 1 ? 915f / 1900f : 460f / 1900f;
            band.Icon.rectTransform.anchoredPosition = new Vector2(iconX * _overviewSize.x, iconY * _overviewSize.y);
            band.Icon.rectTransform.sizeDelta = Vector2.one * _settings.OverviewIconSize * contentScale;
            band.Name.fontSize = Mathf.Max(UiTypography.BodySize, _settings.OverviewNameSize * contentScale);
            band.Description.fontSize = Mathf.Max(UiTypography.BodySize, _settings.OverviewDescriptionSize * contentScale);
            if (band.RangeLayout != null) band.RangeLayout.preferredHeight = 210f * contentScale;
            band.CopyHome = new Vector2(textX * _overviewSize.x, textY * _overviewSize.y);
            band.TextBlock.anchoredPosition = band.CopyHome;
            band.TextBlock.sizeDelta = new Vector2(TextBlockWidth * _overviewSize.x, 0f);
            LayoutRebuilder.ForceRebuildLayoutImmediate(band.TextBlock);
            for (int j = 0; j < band.SpeedLines.transform.childCount; j++)
                PlaceAt((RectTransform)band.SpeedLines.transform.GetChild(j),
                    new Vector2(_overviewSize.x * 0.5f + (j % 2 == 0 ? -430f : 430f) * SlashScale,
                        band.Icon.rectTransform.anchoredPosition.y + (j - 2) * 65f * SlashScale),
                    new Vector2(140f + j * 19f, 7f + j % 2 * 4f) * SlashScale);
        }
    }

    /// <summary>다각형 윗변과 아랫변의 x 위치 높이 평균 (정규화). 꼭짓점 순서: 좌상, 우상, 우하, 좌하.</summary>
    private static float BandMidY(Vector2[] p, float x)
    {
        float top = Mathf.Lerp(p[0].y, p[1].y, x);
        float bottom = Mathf.Lerp(p[3].y, p[2].y, x);
        return (top + bottom) * 0.5f;
    }

    private void BuildDetail()
    {
        var size = _root.rect.size;
        _detail = NewRect("Detail", _container);
        Stretch(_detail);
        _detailGroup = _detail.gameObject.AddComponent<CanvasGroup>();

        _detailBackground = NewImage("Background", _detail, Color.white);
        Stretch(_detailBackground.rectTransform);
        _detailBackground.gameObject.AddComponent<FullScreenUiBackdrop>();
        _swipeArea = _detailBackground.gameObject.AddComponent<TotemRewardSwipeArea>();
        _swipeArea.OnTap += BackToOverview;
        _swipeArea.OnSwipe += OnDetailSwipe;

        // 뒤로가기: 설정의 아이콘 스프라이트(흰색 + 그림자), 없으면 삼각형으로 대체
        Graphic backGraphic;
        if (_settings.BackIcon != null)
        {
            var icon = NewImage("Back", _detail, Color.white);
            icon.sprite = _settings.BackIcon;
            icon.preserveAspect = true;
            var shadow = icon.gameObject.AddComponent<Shadow>();
            shadow.effectColor = new Color(0f, 0f, 0f, 0.45f);
            shadow.effectDistance = new Vector2(3f, -4f);
            backGraphic = icon;
        }
        else
        {
            var arrow = NewRect("Back", _detail).gameObject.AddComponent<UIPolygonGraphic>();
            arrow.color = Color.white;
            arrow.SetShape(new[] { new Vector2(0.1f, 0.5f), new Vector2(0.9f, 0.95f), new Vector2(0.9f, 0.05f) },
                new[] { 0, 1, 2 }, TextDark, 10f);
            backGraphic = arrow;
        }
        PlaceAt(backGraphic.rectTransform, new Vector2(90f, size.y - 110f), Vector2.one * BackArrowSize);
        var backButton = backGraphic.gameObject.AddComponent<Button>();
        backButton.targetGraphic = backGraphic;
        backButton.onClick.AddListener(BackToOverview);

        _detailContent = NewRect("Content", _detail);
        Stretch(_detailContent);
        _detailContentGroup = _detailContent.gameObject.AddComponent<CanvasGroup>();
        _detailContentGroup.blocksRaycasts = false; // 내용은 터치를 막지 않는다 — 배경 탭 = 돌아가기

        _detailIcon = NewImage("Icon", _detailContent, Color.white);
        _detailIcon.preserveAspect = true;
        _detailIcon.raycastTarget = false;
        PlaceAt(_detailIcon.rectTransform, new Vector2(size.x * 0.5f, size.y * 0.77f), Vector2.one * _settings.DetailIconSize);

        var block = NewRect("TextBlock", _detailContent);
        block.anchorMin = block.anchorMax = Vector2.zero;
        block.pivot = new Vector2(0.5f, 1f);
        block.anchoredPosition = new Vector2(size.x * 0.5f, size.y * 0.77f - _settings.DetailIconSize * 0.55f);
        block.sizeDelta = new Vector2(size.x * DetailBlockWidth, 0f);
        var layout = block.gameObject.AddComponent<VerticalLayoutGroup>();
        layout.childAlignment = TextAnchor.UpperCenter;
        layout.childControlWidth = true; layout.childControlHeight = true;
        layout.childForceExpandWidth = true; layout.childForceExpandHeight = false;
        layout.spacing = 18f;
        block.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        _detailName = NewText("Name", block, _settings.DetailNameSize, Color.white, TextAlignmentOptions.Center);
        _detailName.fontStyle = FontStyles.Bold;
        _detailName.outlineWidth = 0.25f;
        _detailName.outlineColor = Color.black;
        _detailDescription = NewPanelText(block, _settings.DetailDescriptionSize, TextAlignmentOptions.Center, out _);

        BuildRangeGrid(size);

        _swipeHint = NewText("SwipeHint", _detailContent, 30f, Color.white, TextAlignmentOptions.Center);
        _swipeHint.outlineWidth = 0.25f;
        _swipeHint.outlineColor = Color.black;
        _swipeHint.text = L10n.Get("totem_reward_swipe_hint");
        PlaceAt(_swipeHint.rectTransform, new Vector2(size.x * 0.5f, size.y * 0.175f), new Vector2(size.x * 0.8f, 44f));
        for (int i = 0; i < ChoiceCount; i++)
        {
            var dot = NewImage($"Dot_{i}", _detailContent, Color.white);
            dot.raycastTarget = false;
            PlaceAt(dot.rectTransform, new Vector2(size.x * 0.5f + (i - (ChoiceCount - 1) * 0.5f) * DotSize * 2.2f, size.y * 0.145f),
                Vector2.one * DotSize);
            dot.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 45f);
            _dots.Add(dot);
        }

        // 상세 내용과 독립된 버튼으로 배경 탭/좌우 밀기와 충돌하지 않는다.
        _descriptionToggle = DescriptionToggleView.Create(_detail, _detailDescription, ToggleDescription);
        _descriptionToggle.SetIsOnWithoutNotify(false);

        // 확정 버튼은 Content(터치 통과) 밖에 둔다
        var confirm = NewImage("Confirm", _detail, ConfirmColor);
        _confirmationArea = confirm.rectTransform;
        PlaceAt(confirm.rectTransform, new Vector2(size.x * 0.5f, size.y * 0.075f), ConfirmSize);
        var confirmButton = confirm.gameObject.AddComponent<Button>();
        confirmButton.targetGraphic = confirm;
        confirmButton.onClick.AddListener(OnConfirmClicked);
        var border = confirm.gameObject.AddComponent<Outline>(); // 노란 배경 위에서도 버튼 경계가 보이도록
        border.effectColor = TextDark;
        border.effectDistance = new Vector2(6f, -6f);
        var label = NewText("Label", confirm.rectTransform, 64f, Color.white, TextAlignmentOptions.Center);
        label.outlineWidth = 0.25f;
        label.outlineColor = Color.black;
        label.text = L10n.Get("totem_reward_confirm");
        label.fontStyle = FontStyles.Bold;
        Stretch(label.rectTransform);

        _detail.gameObject.SetActive(false);
    }

    /// <summary>
    /// 토템 정보창과 같은 범위 그리드 (명일방주식: 범위 칸 + 토템 칸만, "적용 범위" 캡션, 범위 없으면 "범위 없음").
    /// 정보창의 UI_TotemRangeGrid · 칸 프리팹 · 표시 설정 · 박스 스프라이트를 그대로 써서 모양을 통일한다.
    /// </summary>
    private void BuildRangeGrid(Vector2 screen)
    {
        if (_settings.RangeDisplaySettings == null || _settings.RangeCellPrefab == null)
        {
            Debug.LogWarning("[TotemRewardUI] 범위 그리드 설정(표시 설정/칸 프리팹) 미연결 — 범위 표시 생략");
            return;
        }

        var holder = NewRect("RangeGrid", _detailContent);
        PlaceAt(holder, new Vector2(screen.x * 0.5f, screen.y * 0.31f), _settings.RangeBoxSize);
        holder.localScale = Vector3.one * _settings.RangeBoxScale;

        var box = NewImage("Grid_List", holder, Color.white);
        box.sprite = _settings.RangeBoxSprite;
        box.raycastTarget = false;
        Stretch(box.rectTransform);
        var layout = box.gameObject.AddComponent<UIGridLayout>();
        layout.paddingLeft = layout.paddingRight = layout.paddingTop = layout.paddingBottom = RangeBoxPadding;
        layout.spacing = Vector2.one * RangeBoxSpacing;

        _rangeGrid = holder.gameObject.AddComponent<UI_TotemRangeGrid>();
        _rangeGrid.Configure(_settings.RangeDisplaySettings, _settings.RangeCellPrefab, layout);
        _rangeGrid.ConfigureRotateBadge(_settings.RotateBadge, holder, detail: true);
        _rangeGrid.BlinkRangeCells = true; // 적용 범위 칸 깜빡임으로 범위 강조
    }

    // ── UI 생성 헬퍼 ───────────────────────────────────────────

    private static RectTransform NewRect(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return (RectTransform)go.transform;
    }

    private static Image NewImage(string name, Transform parent, Color color)
    {
        var rt = NewRect(name, parent);
        var image = rt.gameObject.AddComponent<Image>();
        image.color = color;
        return image;
    }

    private TextMeshProUGUI NewText(string name, Transform parent, float fontSize, Color color, TextAlignmentOptions align)
    {
        var rt = NewRect(name, parent);
        var text = rt.gameObject.AddComponent<TextMeshProUGUI>();
        if (_settings.Font != null) text.font = _settings.Font;
        text.fontSize = Mathf.Max(UiTypography.BodySize, fontSize);
        text.color = color;
        text.alignment = align;
        text.raycastTarget = false;
        text.textWrappingMode = TextWrappingModes.Normal;
        text.richText = true;
        return text;
    }

    /// <summary>반투명 검은 판 위의 흰 글자 (띠 색 위에서도 효과 색 글자가 읽히도록).</summary>
    private TextMeshProUGUI NewPanelText(Transform parent, float fontSize, TextAlignmentOptions align, out GameObject panel)
    {
        var bg = NewImage("DescriptionPanel", parent, PanelDark);
        bg.raycastTarget = false;
        var layout = bg.gameObject.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(24, 24, 16, 16);
        layout.childControlWidth = true; layout.childControlHeight = true;
        layout.childForceExpandWidth = true; layout.childForceExpandHeight = false;
        panel = bg.gameObject;
        return NewText("Text", bg.rectTransform, fontSize, Color.white, align);
    }

    private static void Stretch(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
    }

    private static void PlaceAt(RectTransform rt, Vector2 position, Vector2 size)
    {
        rt.anchorMin = rt.anchorMax = Vector2.zero;
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = position;
        rt.sizeDelta = size;
    }

}
