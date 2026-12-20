using System.Collections.Generic;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using VContainer;

/// <summary>
/// 로비 강화 패널과 단독 OutgameUpgrade 씬에서 공유하는 영구 강화 화면.
/// Start에서 트리 데이터와 화면 설정을 읽어 화면 전체를 코드로 만든다:
/// 배경, 스크롤 트리(구성이 2개 이상이면 테스트 버튼으로 전환), 하단 정보 패널, 강화 알림. 탭은 없다 (특별 노드도 한 트리 안).
/// 처음 해 보는 사람을 위해 화면을 열면 추천 노드로 이동하고 그 노드를 선택해 둔다.
/// 하단은 KHJ 아트의 고정 [추천 강화] / [강화] 두 버튼을 사용한다.
/// 추천 강화는 추천 노드를, 강화는 현재 선택한 노드를 올린다.
/// 계정 강화는 재화와 함께 PlayerData의 로컬 저널에 기록하고 기존 배치 저장으로 전송한다.
/// 불러오기·강화·저장은 ResearchPresenter가 맡고 여기서는 화면만 만든다.
/// </summary>
public sealed class ResearchScreen : MonoBehaviour
{
    private const float TopBarHeight = 130f;
    private const float TopButtonWidth = 330f;
    private const float TopButtonHeight = 84f;
    private const float TopButtonFont = 34f;
    private const float Margin = 24f;
    private const float ToastWidth = 760f;
    private const float ToastHeight = 110f;
    private const float ToastFont = 38f;
    private const float ToastRise = 40f;
    private const float ToastFadeSeconds = 0.2f;
    private const float DividerHeight = 2f;

    [Tooltip("구성별 트리. 테스트 버튼을 누를 때마다 다음 구성으로 바뀐다")]
    [SerializeField] private ResearchTreeData[] _trees;
    [SerializeField] private ResearchViewSettings _settings;
    [Tooltip("로비 강화 탭 안에서 표시한다. 로비의 공용 상단/하단 메뉴를 사용한다")]
    [SerializeField] private bool _embeddedInLobby;
    [Tooltip("기존 무버전 PlayerPrefs 저장 이관에만 사용하는 접두사")]
    [SerializeField] private string _saveKeyPrefix = "OutgameUpgrade.";
    [Tooltip("테스트용 [구성 전환] [초기화] 버튼 표시")]
    [SerializeField] private bool _showTestButtons = false;
    // 서버 경제 빌드의 강화 레벨은 서버 원본이라 로컬 초기화를 노출하지 않는다.
    private bool ShowTestButtons => _showTestButtons && !EconomyGateway.Enabled;

    private ResearchPresenter _presenter;
    private ResearchTreeView[] _views;
    private int _current;
    private ResearchInfoPanel _info;
    private TextMeshProUGUI _layoutLabel;
    private RectTransform _toast;
    private CanvasGroup _toastGroup;
    private TextMeshProUGUI _toastText;
    private RectTransform _content;
    private TextMeshProUGUI _status;
    private Button _retry;
    private Button _back;
    private TextMeshProUGUI _goldBalance;
    /// <summary>루트에 등록된 저장 서비스·계정·전투와 공유하는 트리를 사용한다.</summary>
    [Inject]
    public void Construct(ResearchSaveService saveService, ResearchAccountContext account, SceneChangeManager scenes,
        ResearchTreeData runTree = null)
    {
        // Player builds can include a separate copy in the lobby bundle and the root prefab.
        // The save session and battle bonuses must use the same app-owned definition.
        for (int i = 0; runTree != null && i < (_trees?.Length ?? 0); i++)
            if (_trees[i] != null && _trees[i].TreeKey == runTree.TreeKey) _trees[i] = runTree;
        _presenter = new ResearchPresenter(this, saveService, account, scenes, _trees, _saveKeyPrefix);
    }

    /// <summary>지금 보이는 구성의 진행 상황 (검증·연동용).</summary>
    public ResearchProgress Progress => _presenter?.Progress;
    /// <summary>현재 선택된 노드.</summary>
    public ResearchNodeData Selected => _presenter?.Selected;

    /// <summary>로비의 공용 메뉴 사이에 표시하는 화면인가.</summary>
    public bool IsEmbeddedInLobby => _embeddedInLobby;

    /// <summary>트리의 배경 표현만 교체한다.</summary>
    public void SetBackgroundSettings(ResearchViewSettings settings)
    {
        if (_views == null) return;
        foreach (var view in _views) view.SetBackgroundSettings(settings);
    }

    private ResearchTreeView View => _views[_current];

    private void Start()
    {
        if (_presenter == null)
        { Debug.LogError("[ResearchScreen] ResearchLifetimeScope의 DI 주입이 필요합니다.", this); return; }
        if (_trees == null || _trees.Length == 0 || _settings == null)
        { Debug.LogError("[ResearchScreen] 트리 데이터 또는 화면 설정 미연결", this); return; }
        var bar = ResearchUi.NewRect(transform, "SaveStatus");
        ResearchUi.Place(bar, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -Margin), new Vector2(650f, TopBarHeight));
        _status = ResearchUi.NewText(bar, "Message", string.Empty, 26f, _settings.FontRegular, TextAlignmentOptions.Center, _settings.FontMaterial);
        _status.color = _settings.Ink;
        _retry = ResearchUi.NewButton(bar, "Retry", _settings.RoundedFill, _settings.Soft, L10n.Get("ui_btn_retry"),
            26f, _settings.FontBold, out _, out _, _settings.FontMaterial);
        ResearchUi.Place((RectTransform)_retry.transform, new Vector2(0.5f, 0f), new Vector2(0.5f, 1f), Vector2.zero, new Vector2(180f, 60f));
        _retry.onClick.AddListener(_presenter.Retry);
        if (!_embeddedInLobby)
        {
            _back = ResearchUi.NewButton(transform, "BackToLobby", _settings.RoundedFill, _settings.Soft, L10n.Get("result_to_lobby"),
                TopButtonFont, _settings.FontBold, out _, out _, _settings.FontMaterial);
            ResearchUi.Place((RectTransform)_back.transform, new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(Margin, -Margin), new Vector2(180f, TopButtonHeight));
            _back.onClick.AddListener(ReturnToLobby);
        }
        _presenter.Connect();
    }

    private void OnEnable() => _presenter?.Refresh();

    /// <summary>불러오기·저장 안내와 다시 시도 버튼.</summary>
    public void ShowStatus(string message, bool canRetry)
    {
        if (_status == null || _retry == null) return;
        _status.text = message;
        _retry.gameObject.SetActive(canRetry);
    }

    /// <summary>트리와 패널을 치운다. 새 계정을 불러오기 전과 화면이 사라질 때 부른다.</summary>
    public void ClearScreen()
    {
        if (_views != null) foreach (var view in _views) view?.Dispose();
        _views = null;
        _current = 0;
        if (_content != null) { _content.gameObject.SetActive(false); Destroy(_content.gameObject); }
        _content = null;
    }

    private void OnDestroy() => _presenter?.Disconnect();

    /// <summary>저장을 확인한 뒤 로비로 돌아간다. 실패하면 원본 화면에서 재시도한다.</summary>
    public void ReturnToLobby() => _presenter.ReturnToLobby();

    /// <summary>불러온 진행으로 트리와 패널을 만든다.</summary>
    public void BuildScreen(IReadOnlyList<ResearchProgress> progresses)
    {
        var s = _settings;
        var root = _content = ResearchUi.Stretch(ResearchUi.NewRect(transform, "Content"));
        _status.transform.parent.SetAsLastSibling();
        if (_back != null) _back.transform.SetAsLastSibling();
        var bg = ResearchUi.NewImage(root, "PanelBg", null, Vector2.zero, Vector2.zero);
        ResearchUi.Stretch(bg.rectTransform);
        bg.color = s.UnfinishedBackground;
        var topBar = ResearchUi.NewImage(root, "TopBar", s.TopBarSprite, Vector2.zero, Vector2.zero);
        topBar.color = s.TopBarSprite != null ? Color.white : s.Surface;
        topBar.rectTransform.anchorMin = new Vector2(0f, 1f);
        topBar.rectTransform.anchorMax = Vector2.one;
        topBar.rectTransform.pivot = new Vector2(0.5f, 1f);
        topBar.rectTransform.sizeDelta = new Vector2(0f, TopBarHeight);
        var title = ResearchUi.NewText(topBar.transform, "Title", L10n.Get("research_title"), TopButtonFont, s.FontBold, TextAlignmentOptions.Center, s.FontMaterial);
        title.color = s.Ink;

        var wallet = ResearchUi.NewImage(topBar.transform, "GoldBalance", s.RoundedFill, Vector2.zero, Vector2.zero);
        wallet.type = Image.Type.Sliced;
        wallet.color = new Color32(0x00, 0x50, 0x60, 0xFF);
        ResearchUi.Place(wallet.rectTransform, Vector2.one, Vector2.one,
            new Vector2(-Margin, -Margin), new Vector2(260f, 72f));
        _goldBalance = ResearchUi.NewText(wallet.transform, "Amount", string.Empty, 34f, s.FontBold, TextAlignmentOptions.Center, s.FontMaterial);
        ResearchUi.Stretch(_goldBalance.rectTransform);
        topBar.gameObject.SetActive(!_embeddedInLobby);

        float testBarHeight = ShowTestButtons ? Margin * 2f + TopButtonHeight : 0f;
        float headerHeight = _embeddedInLobby ? 0f : TopBarHeight;
        float panelBodyHeight = Mathf.Max(0f, s.PanelHeight - s.PanelTreeOverlap);
        var treeArea = ResearchUi.Stretch(ResearchUi.NewRect(root, "TreeArea"), 0f, panelBodyHeight, 0f, headerHeight + testBarHeight);

        _views = new ResearchTreeView[_trees.Length];
        for (int i = 0; i < _trees.Length; i++)
        {
            _views[i] = new ResearchTreeView(treeArea, _trees[i], s, progresses[i]);
            _views[i].OnNodeClicked += _presenter.Select;
        }

        var panel = ResearchUi.NewImage(root, "InfoPanel", s.CardBackground, Vector2.zero, Vector2.zero);
        panel.color = s.CardBackground != null ? Color.white : s.Surface;
        var panelRect = panel.rectTransform;
        panelRect.anchorMin = Vector2.zero;
        panelRect.anchorMax = new Vector2(1f, 0f);
        panelRect.pivot = new Vector2(0.5f, 0f);
        panelRect.anchoredPosition = Vector2.zero;
        panelRect.sizeDelta = new Vector2(0f, s.PanelHeight);
        // 트리와 패널 사이 가는 구분선.
        var divider = ResearchUi.NewImage(panelRect, "Divider", null, Vector2.zero, Vector2.zero);
        divider.color = s.CardBackground != null ? Color.clear : s.Faint;
        var dividerRect = divider.rectTransform;
        dividerRect.anchorMin = new Vector2(0f, 1f);
        dividerRect.anchorMax = new Vector2(1f, 1f);
        dividerRect.pivot = new Vector2(0.5f, 1f);
        dividerRect.sizeDelta = new Vector2(0f, DividerHeight);
        _info = new ResearchInfoPanel(panelRect, s);
        _info.OnUpgradeClicked += _presenter.Upgrade;
        _info.OnRecommendClicked += _presenter.UpgradeRecommended;
        _info.OnChangeChoiceClicked += _presenter.ChangeChoice;

        if (ShowTestButtons) BuildTestButtons(root);
        BuildToast(root);
    }

    /// <summary>노드를 선택한다 (검증 도구용).</summary>
    public void Select(ResearchNodeData node) => _presenter.Select(node);
    /// <summary>노드를 한 단계 올린다 (검증 도구용).</summary>
    public void Upgrade(ResearchNodeData node) => _presenter.Upgrade(node);
    /// <summary>추천 노드를 한 단계 올린다 (검증 도구용).</summary>
    public void UpgradeRecommended() => _presenter.UpgradeRecommended();
    /// <summary>다음 구성으로 바꾼다 (검증 도구용).</summary>
    public void NextLayout() => _presenter.NextLayout();

    /// <summary>고른 노드를 트리에 표시하고 하단 패널에 보여준다.</summary>
    public void ShowNode(ResearchNodeData node)
    {
        View.Select(node);
        _info.Show(node);
    }

    public void ScrollTo(ResearchNodeData node, bool animate = false) => View.ScrollTo(node, animate);

    /// <summary>구성 하나만 보인다.</summary>
    public void ShowTree(int index, ResearchProgress progress)
    {
        _current = index;
        for (int i = 0; i < _views.Length; i++) _views[i].Root.SetActive(i == index);
        _info.SetProgress(progress);
        if (_layoutLabel != null)
            _layoutLabel.text = string.Format(_settings.LayoutButtonFormat, _trees[index].DisplayName);
    }

    public void Refresh(string gold)
    {
        _goldBalance.text = gold;
        View.Refresh();
        _info.Refresh();
    }

    /// <summary>강화에 성공한 노드를 튕기고 "공격력 증폭 Lv.2  +4%" 알림을 띄운다.</summary>
    public void PlayUpgraded(ResearchTreeData tree, ResearchNodeData node, int level, bool completed)
    {
        View.Punch(node, completed);
        _info.Punch(completed);
        ShowToast(L10n.GetFormatted("research_upgraded", _settings.GetDisplayName(tree, node), level,
            _settings.FormatDisplayValue(tree, node, level)));
    }

    private void BuildTestButtons(RectTransform root)
    {
        var s = _settings;
        if (_trees.Length > 1)
        {
            var layout = ResearchUi.NewButton(root, "LayoutButton", s.RoundedFill, s.Soft, string.Empty,
                TopButtonFont, s.FontBold, out var layoutImage, out _layoutLabel, s.FontMaterial);
            layoutImage.pixelsPerUnitMultiplier = s.RoundedCornerScale;
            _layoutLabel.color = s.Ink;
            ResearchUi.Place((RectTransform)layout.transform, new Vector2(0f, 1f), new Vector2(0f, 1f),
            new Vector2(Margin, -TopBarHeight - Margin), new Vector2(TopButtonWidth * 1.4f, TopButtonHeight));
            layout.onClick.AddListener(_presenter.NextLayout);
        }

        var reset = ResearchUi.NewButton(root, "ResetButton", s.RoundedFill, s.Soft, s.ResetLabel,
            TopButtonFont, s.FontBold, out var resetImage, out var resetText, s.FontMaterial);
        resetImage.pixelsPerUnitMultiplier = s.RoundedCornerScale;
        resetText.color = s.Muted;
        ResearchUi.Place((RectTransform)reset.transform, Vector2.one, Vector2.one, new Vector2(-Margin, -TopBarHeight - Margin),
            new Vector2(TopButtonWidth * 0.6f, TopButtonHeight));
        reset.onClick.AddListener(_presenter.ResetAll);
    }

    private void BuildToast(RectTransform root)
    {
        var s = _settings;
        var bg = ResearchUi.NewImage(root, "Toast", s.RoundedFill, new Vector2(ToastWidth, ToastHeight), Vector2.zero);
        bg.type = Image.Type.Sliced;
        bg.pixelsPerUnitMultiplier = s.RoundedCornerScale;
        bg.color = s.Soft;
        _toast = bg.rectTransform;
        _toast.anchorMin = _toast.anchorMax = new Vector2(0.5f, 1f);
        _toast.pivot = new Vector2(0.5f, 1f);
        _toastGroup = bg.gameObject.AddComponent<CanvasGroup>();
        _toastGroup.blocksRaycasts = false;
        _toastText = ResearchUi.NewText(bg.transform, "Text", string.Empty, ToastFont, s.FontBold, TextAlignmentOptions.Center, s.FontMaterial);
        _toastText.color = s.Ink;
        _toast.gameObject.SetActive(false);
    }

    /// <summary>상단 알림으로 안내 문구를 잠시 보여준다. 위에서 살짝 내려왔다가 사라진다.</summary>
    public void ShowToast(string message)
    {
        var s = _settings;
        _toastText.text = message;
        _toast.DOKill();
        _toastGroup.DOKill();
        _toast.gameObject.SetActive(true);
        float y = -TopBarHeight - Margin;
        _toast.anchoredPosition = new Vector2(0f, y + ToastRise);
        _toastGroup.alpha = 0f;
        DOTween.Sequence()
            .Append(_toast.DOAnchorPosY(y, ToastFadeSeconds).SetEase(Ease.OutBack))
            .Join(_toastGroup.DOFade(1f, ToastFadeSeconds))
            .AppendInterval(s.ToastSeconds)
            .Append(_toastGroup.DOFade(0f, ToastFadeSeconds))
            .OnComplete(() => _toast.gameObject.SetActive(false))
            .SetLink(_toast.gameObject)
            .SetTarget(_toast);
    }
}
