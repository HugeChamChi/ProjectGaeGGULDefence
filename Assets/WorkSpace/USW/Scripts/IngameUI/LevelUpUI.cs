using System;
using VContainer;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

// ════════════════════════════════════════════════════════
// LevelUpUI
//
// ─ Scene 구성 ────────────────────────────────────────
//   LevelUpPanel  ← 이 GameObject에 LevelUpUI 컴포넌트 부착
//     ├── CardContainer     ← HorizontalLayoutGroup (Inspector 연결)
//     └── SelectionTimer    ← TMP_Text 카운트다운 표시 (Inspector 연결)
//   카드 클릭 시 즉시 선택+확정되므로 별도 확인 버튼은 없다.
//
// ─ Inspector 연결 ─────────────────────────────────────
//   cardContainer, cardPrefab, selectionTimerText 연결 필요
//
// 카드 뽑기·적용·전투 정지는 LevelUpPresenter가 맡고 여기서는 카드와 연출, 선택 타이머만 다룬다.
// ════════════════════════════════════════════════════════
public class LevelUpUI : MonoBehaviour
{
    private LevelUpPresenter _presenter;
    private DescriptionDisplaySettings _descriptionSettings;
    private DescriptionTermCatalog _descriptionCatalog;
    private DebuffInfoPresenter _descriptionDebuffs;
    private IDescriptionTermResolver _descriptionResolver;
    private IDescriptionPopup _descriptionPopup;
    private Toggle _descriptionToggle;
    private readonly Dictionary<LevelUpCardUI, DescriptionSnapshot> _descriptions = new();
    private bool _descriptionSubscribed;
    private ChoiceGlossaryView _glossaryView;
    private TermLinker _termLinker;
    [SerializeField] private TermGlossary _termGlossary;
    [SerializeField] private Shader _descriptionBlurShader;
    public bool DescriptionBlocksInput => _descriptionPopup?.BlocksOwnerInput == true || _glossaryView != null && _glossaryView.BlocksOwnerInput;
    /// <summary>Visible term video, allowing a tutorial to point without searching the hierarchy.</summary>
    public RectTransform DescriptionVideoArea => _glossaryView != null ? _glossaryView.VideoArea : null;
    /// <summary>Field toggle, card preview and return gestures temporarily block choice input.</summary>
    public bool FieldPreviewBlocksInput => (_fieldView != null && _fieldView.BlocksSelection) || (_peekthrough != null && _peekthrough.BlocksSelection);
    public float SelectionTimeRemaining { get; private set; }

    [SerializeField] private GameObject    obj;
    [SerializeField] private Transform     cardContainer;
    [SerializeField] private LevelUpCardUI cardPrefab;
    [SerializeField] private LevelUpFieldView _fieldView;
    /// <summary>Field-view footer bound to this level-up screen (may live outside its hierarchy).</summary>
    public LevelUpFieldView FieldView => _fieldView;
    private UI_Peekthrough _peekthrough;

    [Header("Selection Timer")]
    [SerializeField] private TMP_Text selectionTimerText;
    [SerializeField] private float    selectionSeconds = 30f;
    [SerializeField] private bool _disableSelectionTimer;
    [SerializeField] private GaeGGUL.Tutorial.IngameTutorialSettings _tutorialSettings;

    private readonly List<LevelUpCardUI> _spawnedCards = new();
    private          LevelUpCardUI       _selectedCard;
    private          CancellationTokenSource _selectionCts;

    // 연출 컴포넌트 (IngameUI/LevelUpPresentation) — 모두 선택 사항. 없으면 즉시 표시/즉시 정지.
    private LevelUpRevealSequence _reveal;
    private LevelUpSelectSequence _select;
    private LevelUpPeekHighlighter _peek;
    private LevelUpTimeDirector _time;
    private CanvasGroup _panelGroup;
    private LayoutGroup _cardLayout;
    private bool _closingNormally;
    /// <summary>True after the choice entrance animation permits selection.</summary>
    public bool IsReadyForSelection { get; private set; }
    /// <summary>Raised before showing choices so scene-owned information can be dismissed.</summary>
    public event Action Opening;
    /// <summary>Choice area used by scene-owned interaction guides.</summary>
    public RectTransform ChoiceArea => cardContainer as RectTransform;
    /// <summary>Tutorials need one applicable unit card to teach hold-to-preview.</summary>
    public bool RequireUnitPreview { get; set; }
    /// <summary>Hides the "필드 보기" footer while a tutorial explanation owns the choice screen.</summary>
    public bool HideFieldViewFooter { get; set; }

    /// <summary>튜토리얼 고정 카드. 없으면 뽑기로 정한다.</summary>
    public GaeGGUL.Tutorial.IngameTutorialSettings TutorialSettings => _tutorialSettings;
    /// <summary>슬로우모션 연출. 없으면 즉시 멈추고 즉시 재개한다.</summary>
    public LevelUpTimeDirector TimeDirector => _time;

    [Inject]
    public void Construct(LevelUpPresenter presenter, DescriptionDisplaySettings descriptionSettings,
        DescriptionTermCatalog descriptionCatalog, DebuffInfoPresenter descriptionDebuffs)
    {
        _presenter = presenter; _descriptionSettings = descriptionSettings;
        _descriptionCatalog = descriptionCatalog; _descriptionDebuffs = descriptionDebuffs;
        _presenter.Bind(this);
    }

    private void Awake()
    {
        _reveal = GetComponent<LevelUpRevealSequence>();
        _select = GetComponent<LevelUpSelectSequence>();
        _peek   = GetComponent<LevelUpPeekHighlighter>();
        _time   = GetComponent<LevelUpTimeDirector>();
        _peekthrough = obj != null ? obj.GetComponentInChildren<UI_Peekthrough>(true) : null;
        _peekthrough?.SetBackgroundPeekEnabled(false);
        if (_reveal != null && obj != null)
        {
            _panelGroup = obj.GetComponent<CanvasGroup>();
            if (_panelGroup == null) _panelGroup = obj.AddComponent<CanvasGroup>();
        }
    }

    // ── 열기 ───────────────────────────────────────────────────

    /// <summary>새 카드를 뽑아 선택 화면을 연다.</summary>
    public void Show() => _presenter.Show();

    /// <summary>새 카드를 올리기 전에 이전 카드와 타이머를 정리한다.</summary>
    public void BeginOpening()
    {
        Opening?.Invoke();
        IsReadyForSelection = false;
        StopSelectionTimer();
        _cardLayout = cardContainer.GetComponent<LayoutGroup>();
        if (_cardLayout != null) _cardLayout.enabled = true;

        ClearCards();
        _selectedCard = null;
    }

    /// <summary>뽑힌 카드를 만들고 화면을 켠다.</summary>
    public void ShowCards(IReadOnlyList<LevelUpData> choices, IReadOnlyList<DescriptionSnapshot> descriptions, bool[] recommended, bool fromGauge)
    {
        for (int i = 0; i < choices.Count; i++)
        {
            var data = choices[i];
            var card = Instantiate(cardPrefab, cardContainer);
            card.ConfigurePeek(_peekthrough);
            EnsureDescriptions(card.DescriptionText);
            _descriptions.Add(card, descriptions[i]);
            card.Setup(data, OnCardClicked, FormatDescription(descriptions[i], data));
            card.ConfigureDescription(id => OpenDescriptionTerm(card, id), () => !IsReadyForSelection || DescriptionBlocksInput || FieldPreviewBlocksInput ||
                _spawnedCards.Any(other => other != null && other != card && other.HasActivePress));
            if (i < recommended.Length) card.SetRecommended(recommended[i]);
            _spawnedCards.Add(card);
        }

        if (_reveal != null) _reveal.Prepare(_spawnedCards, _panelGroup, fromGauge);

        obj.SetActive(true);
        gameObject.SetActive(true);
        _fieldView?.BeginSession();
    }

    /// <summary>등장 연출을 시작한다. 끝나면 고를 수 있다.</summary>
    public void PlayOpening(bool fromGauge) => OpenAsync(_cardLayout, fromGauge).Forget();

    /// <summary>레이아웃 확정 → 등장 연출 → 입력 허용 → 선택 타이머 순으로 진행한다.</summary>
    private async UniTaskVoid OpenAsync(LayoutGroup layout, bool fromGauge)
    {
        StopSelectionTimer();
        _selectionCts = CancellationTokenSource.CreateLinkedTokenSource(this.GetCancellationTokenOnDestroy());
        var token = _selectionCts.Token;
        var cards = new List<LevelUpCardUI>(_spawnedCards);
        SetCardsInteractable(cards, false);
        if (selectionTimerText != null)
            selectionTimerText.text = _disableSelectionTimer ? string.Empty : $"{Mathf.CeilToInt(selectionSeconds)}";

        try
        {
            await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate, token);
            if (layout != null) layout.enabled = false;

            if (_reveal != null)
                await _reveal.PlayAsync(cards, _panelGroup, fromGauge, token);

            SetCardsInteractable(cards, true);
            IsReadyForSelection = true;
            await RunSelectionTimerAsync(token);
        }
        catch (OperationCanceledException) { }
    }

    private static void SetCardsInteractable(List<LevelUpCardUI> cards, bool interactable)
    {
        foreach (var card in cards)
        {
            if (card == null) continue;
            var group = card.GetComponent<CanvasGroup>();
            if (group == null) group = card.gameObject.AddComponent<CanvasGroup>();
            group.blocksRaycasts = interactable;
        }
    }

    // ── 카드 클릭 ──────────────────────────────────────────────

    private void OnCardClicked(LevelUpCardUI clicked)
    {
        if (DescriptionBlocksInput || FieldPreviewBlocksInput) return;
        IsReadyForSelection = false;
        _fieldView?.StopInteraction();
        if (!_spawnedCards.Contains(clicked)) return;
        if (_selectedCard == clicked) return;
        _selectedCard?.Deselect();
        _selectedCard = clicked;
        _selectedCard.Select();

        if (_select != null) ConfirmAfterSelectAsync(clicked).Forget();
        else OnConfirmClicked();
    }

    /// <summary>선택 연출(선택 카드 강조, 나머지 퇴장, 패널 페이드 아웃)을 보여준 뒤 확정한다.</summary>
    private async UniTaskVoid ConfirmAfterSelectAsync(LevelUpCardUI selected)
    {
        StopSelectionTimer();
        _selectionCts = CancellationTokenSource.CreateLinkedTokenSource(this.GetCancellationTokenOnDestroy());
        var token = _selectionCts.Token;
        var cards = new List<LevelUpCardUI>(_spawnedCards);
        SetCardsInteractable(cards, false);

        // 리롤 카드는 곧바로 새 카드가 나오므로 패널을 닫지 않는다.
        bool reroll = _presenter.RequestsReroll(selected.GetData());
        try
        {
            await _select.PlayAsync(selected, cards, reroll ? null : _panelGroup, !reroll, token);
            OnConfirmClicked();
        }
        catch (OperationCanceledException) { }
    }

    // ── 확인 버튼 ──────────────────────────────────────────────

    public void OnConfirmClicked()
    {
        if (_selectedCard == null) return;

        _presenter.Confirm(_selectedCard.GetData());
    }

    // ── 선택 타이머 ────────────────────────────────────────────

    private async UniTask RunSelectionTimerAsync(CancellationToken token)
    {
        if (_disableSelectionTimer)
        {
            if (selectionTimerText != null) selectionTimerText.text = string.Empty;
            return;
        }
        SelectionTimeRemaining = selectionSeconds;
        while (SelectionTimeRemaining > 0f || DescriptionBlocksInput || FieldPreviewBlocksInput)
        {
            if (selectionTimerText != null)
                selectionTimerText.text = $"{Mathf.CeilToInt(SelectionTimeRemaining)}";

            bool blocked = DescriptionBlocksInput || FieldPreviewBlocksInput;
            float started = Time.unscaledTime;
            await UniTask.Yield(PlayerLoopTiming.Update, token);
            if (!blocked && !DescriptionBlocksInput && !FieldPreviewBlocksInput) SelectionTimeRemaining = Mathf.Max(0, SelectionTimeRemaining - (Time.unscaledTime - started));
        }

        // 시간 초과 — 첫 번째 카드 자동 선택 및 확인
        if (!DescriptionBlocksInput && _spawnedCards.Count > 0)
        {
            OnCardClicked(_spawnedCards[0]);
        }
    }

    private void StopSelectionTimer()
    {
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
        _selectionCts = null;
    }

    private void OnDisable()
    {
        _descriptionPopup?.HideImmediately();
        if (_closingNormally) return;
        ReleaseForcedPause();
    }

    private void OnDestroy()
    {
        ReleaseForcedPause();
        if (_descriptionSubscribed) _descriptionSettings.Changed -= RefreshDescriptions;
        if (_descriptionPopup is DebuffInfoPopup popup && popup != null) Destroy(popup.gameObject);
    }

    /// <summary>Run-end cleanup invalidates entrance, selection and timers without applying a card.</summary>
    public void CancelPendingSelection()
    {
        // StopRun can be raised by WaveManager.OnDestroy after this UI has been destroyed.
        if (this == null) return;
        ReleaseForcedPause();
        _peek?.Clear();
        ClearCards();
        if (obj != null) obj.SetActive(false);
        gameObject.SetActive(false);
    }

    private void ReleaseForcedPause()
    {
        _glossaryView?.HideImmediately();
        _descriptionPopup?.HideImmediately();
        StopSelectionTimer();
        IsReadyForSelection = false;
        _fieldView?.EndSession(false);
        _presenter?.ReleasePause();
    }

    // ── 닫기 ───────────────────────────────────────────────────

    /// <summary>카드를 치우고 화면을 끈다. 전투 재개는 LevelUpPresenter가 정한다.</summary>
    public void CloseCards()
    {
        IsReadyForSelection = false;
        StopSelectionTimer();
        if (_peek != null) _peek.Clear();
        if (_panelGroup != null) { _panelGroup.DOKill(); _panelGroup.alpha = 1f; }
        ClearCards();
        _closingNormally = true;
        try { obj.SetActive(false); gameObject.SetActive(false); }
        finally { _closingNormally = false; }
    }

    /// <summary>선택을 마쳐 필드 보기를 끝낸다.</summary>
    public void EndFieldSession() => _fieldView?.EndSession(true);

    // ── 유틸 ───────────────────────────────────────────────────

    private void ClearCards()
    {
        _glossaryView?.HideImmediately();
        _descriptionPopup?.HideImmediately();
        _descriptions.Clear();
        foreach (var card in _spawnedCards)
            if (card != null) Destroy(card.gameObject);

        _spawnedCards.Clear();
        _selectedCard = null;
    }

    private void EnsureDescriptions(TMP_Text source)
    {
        if (_descriptionResolver == null) _descriptionResolver = new DescriptionTermResolver(_descriptionCatalog, _descriptionDebuffs);
        if (_descriptionPopup == null) _descriptionPopup = DebuffInfoPopup.Create(this, obj, source);
        if (_glossaryView == null && _termGlossary != null)
        {
            _termLinker = new TermLinker(_termGlossary, new Color(0.18f, 0.6f, 0.8f), new Color(1f, 0.62f, 0.1f));
            _glossaryView = ChoiceGlossaryView.Create(obj.transform, source, cardContainer as RectTransform,
                _termGlossary, _descriptionBlurShader, _descriptionSettings, _termLinker);
        }
        if (_descriptionToggle == null) _descriptionToggle = DescriptionToggleView.Create(obj.transform, source, value =>
        {
            if (CanChangeDescriptionMode()) _descriptionSettings.SetDetailed(value);
            else _descriptionToggle.SetIsOnWithoutNotify(_descriptionSettings.Detailed);
        });
        _descriptionToggle.SetIsOnWithoutNotify(_descriptionSettings.Detailed);
        if (_glossaryView != null) _glossaryView.transform.SetAsLastSibling();
        if (!_descriptionSubscribed) { _descriptionSettings.Changed += RefreshDescriptions; _descriptionSubscribed = true; }
    }
    private void RefreshDescriptions()
    {
        if (_descriptionToggle != null) _descriptionToggle.SetIsOnWithoutNotify(_descriptionSettings.Detailed);
        foreach (var pair in _descriptions)
            if (pair.Key != null) pair.Key.SetDescription(FormatDescription(pair.Value, pair.Key.GetData()));
    }
    private string FormatDescription(DescriptionSnapshot snapshot, LevelUpData data)
    {
        var text = DescriptionFormatter.Format(snapshot, _descriptionSettings.Detailed, _descriptionResolver, true);
        return _termLinker == null ? text : _termLinker.AddLinks(text, data.DescriptionTerms);
    }
    private void OpenDescriptionTerm(LevelUpCardUI source, string id)
    {
        if (DescriptionBlocksInput || !IsReadyForSelection) return;
        foreach (var card in _spawnedCards) if (card != null) card.CancelDescriptionPress();
        if (id.StartsWith(TermLinker.LinkPrefix, StringComparison.Ordinal) && _glossaryView != null &&
            _glossaryView.Show(source, id.Substring(TermLinker.LinkPrefix.Length))) return;
        if (!_descriptionResolver.TryResolve(id, out var term)) return;
        _descriptionPopup.Show(term.DisplayName, term.Body);
    }
    private void Update()
    {
        if (obj != null && !obj.activeInHierarchy) { _descriptionPopup?.HideImmediately(); _glossaryView?.HideImmediately(); }
        if (_descriptionToggle == null) return;
        _descriptionToggle.interactable = CanChangeDescriptionMode();
    }
    private bool CanChangeDescriptionMode()
    {
        return IsReadyForSelection && !DescriptionBlocksInput && !FieldPreviewBlocksInput &&
            !_spawnedCards.Any(card => card != null && (card.HasActivePress || card.TutorialPreviewOnly));
    }
}
