using System;
using System.Collections.Generic;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>KHJ 강화 시안의 고정 정보판. 추천 강화와 선택한 노드 강화를 각각 제공한다.</summary>
public sealed class ResearchInfoPanel
{
    private const float IconSize = 216f;
    private const float ButtonHeight = 104f;
    private const float ButtonBottom = 8f;
    private const float ButtonMargin = 34f;
    private const float ContentLeft = 330f;
    private const float ContentRight = 54f;
    private const float ContentPadding = 28f;
    // Card artwork: the contrasting content area spans y203..324 in the 443px source.
    private const float ContentCenterY = 263.5f;
    private const float ContentLineHeight = 90f;
    private const float TitleFont = 56f;
    private const float StatFont = 48f;
    private const float ButtonFont = 46f;
    private const float DotSize = 12f;
    private const float DotGap = 5f;
    private readonly ResearchViewSettings _s;
    private readonly RectTransform _iconSlot;
    private readonly Image _icon;
    private readonly RectTransform _dotRow;
    private readonly List<Image> _dots = new();
    private readonly TextMeshProUGUI _title;
    private readonly TextMeshProUGUI _statName;
    private readonly TextMeshProUGUI _value;
    private readonly TextMeshProUGUI _currentValue;
    private readonly RectTransform _valueArrow;
    private readonly Button _recommend;
    private readonly Button _main;
    private readonly TextMeshProUGUI _recommendText;
    private readonly TextMeshProUGUI _mainText;
    private readonly TextMeshProUGUI _recommendCost;
    private readonly TextMeshProUGUI _mainCost;
    private ResearchProgress _progress;
    private ResearchNodeData _node;
    private RectTransform _pressedButton;

    /// <summary>선택한 노드를 한 단계 강화하는 요청.</summary>
    public event Action<ResearchNodeData> OnUpgradeClicked;
    /// <summary>추천 노드를 선택하고 한 단계 강화하는 요청.</summary>
    public event Action OnRecommendClicked;
    /// <summary>택1에서 다른 선택을 되돌리는 요청.</summary>
    public event Action<ResearchNodeData> OnChangeChoiceClicked;

    /// <summary>공용 SO에 연결된 KHJ 카드·프레임·버튼 아트를 배치한다.</summary>
    public ResearchInfoPanel(RectTransform panel, ResearchViewSettings settings)
    {
        _s = settings;
        if (panel.TryGetComponent<Image>(out var background))
        {
            background.sprite = settings.CardBackground;
            background.type = Image.Type.Simple;
            background.color = Color.white;
            background.raycastTarget = true;
        }
        _iconSlot = ResearchUi.Place(ResearchUi.NewRect(panel, "IconSlot"), new Vector2(0f, 1f),
            new Vector2(0.5f, 0.5f), new Vector2(172f, -202f), Vector2.one * IconSize);
        var frame = ResearchUi.NewImage(_iconSlot, "Frame", settings.IconFrameSprite, Vector2.zero, Vector2.zero);
        ResearchUi.Stretch(frame.rectTransform);
        frame.preserveAspect = true;
        _icon = ResearchUi.NewImage(_iconSlot, "Icon", null, Vector2.zero, Vector2.zero);
        ResearchUi.Stretch(_icon.rectTransform, 38f, 48f, 38f, 32f);
        _icon.preserveAspect = true;
        _dotRow = ResearchUi.Place(ResearchUi.NewRect(_iconSlot, "LevelDots"), new Vector2(0.5f, 0f),
            new Vector2(0.5f, 0.5f), new Vector2(0f, 33f), new Vector2(IconSize - 40f, DotSize));
        _title = Text(panel, "Title", TitleFont, TextAlignmentOptions.Left, 356f, 54f, 94f, 181f);
        _statName = Text(panel, "StatName", StatFont, TextAlignmentOptions.MidlineLeft, ContentLeft + ContentPadding, ContentRight + ContentPadding, ContentCenterY - ContentLineHeight * 0.5f, ContentCenterY + ContentLineHeight * 0.5f);
        _statName.textWrappingMode = TextWrappingModes.Normal;
        _currentValue = Text(panel, "CurrentValue", StatFont, TextAlignmentOptions.MidlineRight, ContentLeft, ContentRight, ContentCenterY - ContentLineHeight * 0.5f, ContentCenterY + ContentLineHeight * 0.5f);
        _currentValue.color = new Color32(218, 228, 235, 255);
        _valueArrow = ResearchUi.NewRect(panel, "ValueArrowSlot");
        _valueArrow.anchorMin = new Vector2(0f, 1f);
        _valueArrow.anchorMax = Vector2.one;
        _valueArrow.offsetMin = new Vector2(690f, -300f);
        _valueArrow.offsetMax = new Vector2(-340f, -266f);
        var valueArrow = _valueArrow.gameObject.AddComponent<ResearchValueArrow>();
        valueArrow.color = new Color32(235, 216, 132, 255);
        valueArrow.raycastTarget = false;
        _value = Text(panel, "Value", StatFont, TextAlignmentOptions.MidlineRight, ContentLeft, ContentRight, ContentCenterY - ContentLineHeight * 0.5f, ContentCenterY + ContentLineHeight * 0.5f);
        _value.color = settings.InfoValueColor;
        var row = ResearchUi.NewRect(panel, "ActionRow");
        row.anchorMin = Vector2.zero; row.anchorMax = new Vector2(1f, 0f); row.pivot = new Vector2(0.5f, 0f);
        row.offsetMin = new Vector2(ButtonMargin, ButtonBottom);
        row.offsetMax = new Vector2(-ButtonMargin, ButtonBottom + ButtonHeight);
        _recommend = BuildButton(row, "RecommendButton", 0, settings.MaxLabelSprite, L10n.Get("research_btn_recommend"), out _recommendText);
        _main = BuildButton(row, "MainButton0", 1, settings.UpgradeButtonSprite, L10n.Get("research_btn_upgrade"), out _mainText);
        _recommendCost = BuildCost(_recommend);
        _mainCost = BuildCost(_main);
        var arrow = ResearchUi.NewRect(_recommend.transform, "UpgradeArrow");
        ResearchUi.Place(arrow, new Vector2(1f, 1f), new Vector2(0.5f, 0.5f), new Vector2(-14f, 4f), new Vector2(48f, 54f));
        arrow.gameObject.AddComponent<ResearchRecommendationArrow>().raycastTarget = false;
        arrow.DOAnchorPosY(10f, 0.8f).SetEase(Ease.InOutSine).SetLoops(-1, LoopType.Yoyo).SetUpdate(true).SetLink(arrow.gameObject);
        ResearchUi.Stretch(_recommendText.rectTransform, 14f, 0f, 14f, 0f);
        _recommendText.fontSize = _recommendText.fontSizeMax = 40f;
        _recommendText.fontSizeMin = 20f;
        _recommendText.textWrappingMode = TextWrappingModes.Normal;
        _recommendText.lineSpacing = -30f;
        _recommend.onClick.AddListener(() =>
        {
            _pressedButton = (RectTransform)_recommend.transform;
            OnRecommendClicked?.Invoke();
        });
        _main.onClick.AddListener(OnMainClicked);
    }

    /// <summary>표시할 트리의 진행 상황을 연결한다.</summary>
    public void SetProgress(ResearchProgress progress) => _progress = progress;

    /// <summary>선택한 노드의 아이콘과 설명을 표시한다.</summary>
    public void Show(ResearchNodeData node)
    {
        _node = node;
        _icon.sprite = node != null ? node.Icon : null;
        _iconSlot.gameObject.SetActive(node != null);
        Refresh();
    }

    /// <summary>최신 SO 수치·진행으로 표시와 버튼 상태를 갱신한다.</summary>
    public void Refresh()
    {
        var recommended = _progress?.GetRecommended();
        // 골드가 부족해도 누를 수 있게 두고, 누르면 부족 안내를 띄운다.
        _recommend.interactable = recommended != null;
        _recommendText.text = L10n.Get("research_btn_recommend");
        bool maxed = _node != null && _progress != null && _progress.GetState(_node) == ResearchNodeState.Maxed;
        SetActionLayout(maxed);
        RefreshCost(_recommend, _recommendText, _recommendCost, recommended);
        RefreshCost(_main, _mainText, _mainCost, _node != null && _progress != null
            && _progress.GetState(_node) != ResearchNodeState.Blocked && !maxed ? _node : null);
        if (_node == null || _progress == null)
        {
            _title.text = _statName.text = _value.text = _currentValue.text = string.Empty;
            _valueArrow.gameObject.SetActive(false);
            _currentValue.gameObject.SetActive(false);
            _main.interactable = false;
            _mainText.text = L10n.Get("research_btn_locked");
            return;
        }
        int level = _progress.GetLevel(_node);
        var state = _progress.GetState(_node);
        _title.text = L10n.GetFormatted("research_node_title", _node.Id);
        _statName.text = _s.GetDisplayName(_progress.Tree, _node);
        int shownLevel = state == ResearchNodeState.Maxed ? level : Mathf.Min(level + 1, _node.MaxLevel);
        _currentValue.text = _s.FormatDisplayValue(_progress.Tree, _node, level);
        _value.text = _s.FormatDisplayValue(_progress.Tree, _node, shownLevel);
        _currentValue.gameObject.SetActive(!maxed);
        _valueArrow.gameObject.SetActive(!maxed);
        LayoutValues(maxed);
        _mainText.text = L10n.Get(state == ResearchNodeState.Maxed ? "research_btn_max"
            : state == ResearchNodeState.Blocked ? "research_btn_change_choice"
            : state == ResearchNodeState.Available ? "research_btn_upgrade" : "research_btn_locked");
        _main.interactable = state == ResearchNodeState.Blocked || state == ResearchNodeState.Available;
        RefreshDots(level);
    }

    private void SetActionLayout(bool maxed)
    {
        _recommend.gameObject.SetActive(true);
        _main.GetComponent<Image>().enabled = !maxed;
        _mainText.fontSize = maxed ? 88f : ButtonFont;
        _mainText.fontSizeMax = maxed ? 88f : ButtonFont;
    }

    private TextMeshProUGUI BuildCost(Button button)
    {
        var row = ResearchUi.NewRect(button.transform, "Cost");
        ResearchUi.Place(row, new Vector2(.5f, 0f), new Vector2(.5f, 0f), new Vector2(0f, 8f), new Vector2(160f, 40f));
        var icon = ResearchUi.NewImage(row, "CurrencyIcon", _s.GoldIcon, new Vector2(34f, 34f), Vector2.zero);
        icon.preserveAspect = true;
        var text = ResearchUi.NewText(row, "Amount", string.Empty, 32f, _s.FontBold, TextAlignmentOptions.Center, _s.FontMaterial);
        return text;
    }

    private void RefreshCost(Button button, TextMeshProUGUI label, TextMeshProUGUI cost, ResearchNodeData node)
    {
        var row = (RectTransform)cost.transform.parent;
        bool visible = node != null && _progress != null && node.CostItemId == "Gold" && node.BaseCost > 0;
        row.gameObject.SetActive(visible);
        ResearchUi.Stretch(label.rectTransform, 14f, visible ? 44f : 0f, 14f, visible ? 2f : 0f);
        if (!visible) return;
        cost.text = _progress.GetUpgradeCost(node).ToString("N0");
        cost.color = _progress.CanAfford(node) ? Color.white : new Color32(255, 120, 120, 255);
        cost.fontSize = 32f;
        float width = cost.GetPreferredValues(cost.text).x + 4f;
        float available = ((RectTransform)button.transform).rect.width - 28f;
        if (width + 42f > available)
        {
            cost.fontSize = Mathf.Max(24f, 32f * (available - 42f) / width);
            width = cost.GetPreferredValues(cost.text).x + 4f;
        }
        row.sizeDelta = new Vector2(width + 42f, 40f);
        var icon = (RectTransform)row.Find("CurrencyIcon");
        icon.anchoredPosition = new Vector2(-width * .5f - 4f, 0f);
        ResearchUi.Place(cost.rectTransform, new Vector2(.5f, .5f), new Vector2(.5f, .5f), new Vector2(21f, 0f), new Vector2(width, 40f));
    }

    /// <summary>실제 누른 버튼과 선택 아이콘에 강화 완료 탄력을 적용한다.</summary>
    public void Punch(bool completed = false)
    {
        if (completed)
        {
            Complete(_iconSlot);
            Complete(_pressedButton != null ? _pressedButton : (RectTransform)_main.transform);
        }
        else
        {
            Bounce(_iconSlot);
            if (_pressedButton != null) Bounce(_pressedButton);
        }
        _pressedButton = null;
    }

    private void LayoutValues(bool maxed)
    {
        float nextWidth = _value.GetPreferredValues(_value.text).x + 4f;
        float currentWidth = _currentValue.GetPreferredValues(_currentValue.text).x + 4f;
        PlaceValue((RectTransform)_value.transform.parent, ContentRight + ContentPadding, nextWidth);
        PlaceValue((RectTransform)_currentValue.transform.parent, ContentRight + ContentPadding + nextWidth + 58f, currentWidth);
        _valueArrow.anchorMin = _valueArrow.anchorMax = Vector2.one;
        _valueArrow.pivot = Vector2.one;
        _valueArrow.anchoredPosition = new Vector2(-ContentRight - ContentPadding - nextWidth - 12f, -ContentCenterY + 17f);
        _valueArrow.sizeDelta = new Vector2(34f, 34f);
        var nameRect = (RectTransform)_statName.transform.parent;
        nameRect.offsetMax = new Vector2(-(ContentRight + ContentPadding + nextWidth + (maxed ? 0f : currentWidth + 58f) + 20f), -ContentCenterY + ContentLineHeight * 0.5f);
    }

    private static void PlaceValue(RectTransform rect, float right, float width)
    {
        rect.anchorMin = rect.anchorMax = Vector2.one;
        rect.pivot = Vector2.one;
        rect.anchoredPosition = new Vector2(-right, -ContentCenterY + ContentLineHeight * 0.5f);
        rect.sizeDelta = new Vector2(width, ContentLineHeight);
    }

    private void Complete(RectTransform rect)
    {
        rect.DOKill(); rect.localScale = Vector3.one;
        var impact = rect.GetComponent<ResearchCompletionImpact>();
        if (impact == null) { impact = rect.gameObject.AddComponent<ResearchCompletionImpact>(); impact.Initialize(_s); }
        impact.Play();
    }

    private void OnMainClicked()
    {
        if (_node == null || _progress == null) return;
        _pressedButton = (RectTransform)_main.transform;
        if (_progress.GetState(_node) == ResearchNodeState.Blocked) OnChangeChoiceClicked?.Invoke(_node);
        else OnUpgradeClicked?.Invoke(_node);
    }

    private void RefreshDots(int level)
    {
        while (_dots.Count < _node.MaxLevel)
            _dots.Add(ResearchUi.NewImage(_dotRow, "Dot" + _dots.Count, _s.CircleFill, Vector2.one * DotSize, Vector2.zero));
        float width = _node.MaxLevel * DotSize + Mathf.Max(0, _node.MaxLevel - 1) * DotGap;
        for (int i = 0; i < _dots.Count; i++)
        {
            _dots[i].gameObject.SetActive(i < _node.MaxLevel);
            _dots[i].rectTransform.anchoredPosition = new Vector2(-width * 0.5f + DotSize * 0.5f + i * (DotSize + DotGap), 0f);
            _dots[i].color = i < level ? Color.white : _s.InfoEmptyDotColor;
        }
    }

    private TextMeshProUGUI Text(RectTransform panel, string name, float size, TextAlignmentOptions alignment,
        float left, float right, float top, float bottom)
    {
        var rect = ResearchUi.NewRect(panel, name);
        rect.anchorMin = new Vector2(0f, 1f); rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0.5f, 1f);
        rect.offsetMin = new Vector2(left, -bottom); rect.offsetMax = new Vector2(-right, -top);
        var text = ResearchUi.NewText(rect, "Text", string.Empty, size, _s.FontBold, alignment, _s.FontMaterial);
        text.enableAutoSizing = true; text.fontSizeMin = UiTypography.AutoSizeMinimum; text.fontSizeMax = Mathf.Max(UiTypography.BodySize, size);
        return text;
    }

    private Button BuildButton(RectTransform row, string name, int index, Sprite sprite, string label, out TextMeshProUGUI text)
    {
        var button = ResearchUi.NewButton(row, name, sprite, Color.white, label, ButtonFont, _s.FontBold, out var image, out text, _s.FontMaterial);
        image.type = Image.Type.Sliced;
        var rect = (RectTransform)button.transform;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = new Vector2(index == 0 ? 0f : 1f, 1f);
        rect.offsetMin = new Vector2(index == 0 ? 12f : ContentLeft - ButtonMargin, 0f);
        rect.offsetMax = new Vector2(index == 0 ? 264f : ButtonMargin - ContentRight, 0f);
        text.enableAutoSizing = true; text.fontSizeMin = UiTypography.AutoSizeMinimum; text.fontSizeMax = ButtonFont;
        button.transition = Selectable.Transition.None;
        return button;
    }

    private static void Bounce(RectTransform rect)
    {
        rect.DOKill(); rect.localScale = Vector3.one;
        DOTween.Sequence().Append(rect.DOScale(0.92f, 0.09f).SetEase(Ease.InQuad))
            .Append(rect.DOScale(1f, 0.35f).SetEase(Ease.OutBack))
            .SetTarget(rect).SetUpdate(true).SetLink(rect.gameObject);
    }
}
