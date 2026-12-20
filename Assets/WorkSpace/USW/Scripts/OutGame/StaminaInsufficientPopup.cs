using UnityEngine;
using UnityEngine.UI;
using TMPro;
using DG.Tweening;

/// <summary>스태미나 안내·충전 창(MVP의 V). 값과 충전은 StaminaRefillPresenter가 맡는다.</summary>
public class StaminaInsufficientPopup : MonoBehaviour
{
    [Header("UI")]
    [SerializeField] private GameObject _popupPanel;
    [SerializeField] private RectTransform _panelTransform;
    [SerializeField] private TextMeshProUGUI _messageText;
    [SerializeField] private Button _closeButton;
    [SerializeField] private Button _backgroundButton;

    [Header("다이아 즉시 회복")]
    [SerializeField] private Button _refillButton;
    [SerializeField] private TextMeshProUGUI _refillButtonText;
    [SerializeField] private StaminaConfig _staminaConfig;

    private Tween _visibilityTween;
    private StaminaRefillPresenter _presenterValue;
    // 꺼진 채 놓인 팝업은 Awake 전에 열릴 수 있다.
    private StaminaRefillPresenter _presenter => _presenterValue ??= new StaminaRefillPresenter(this, _staminaConfig);

    private void Awake()
    {
        if (_closeButton != null)
            _closeButton.onClick.AddListener(Hide);

        if (_backgroundButton != null)
            _backgroundButton.onClick.AddListener(Hide);

        if (_refillButton != null)
            _refillButton.onClick.AddListener(_presenter.Refill);

        _presenter.ShowPrice();

        _popupPanel.SetActive(false);
    }

    private void OnDestroy()
    {
        _visibilityTween?.Kill();
        if (_closeButton != null)
            _closeButton.onClick.RemoveListener(Hide);

        if (_backgroundButton != null)
            _backgroundButton.onClick.RemoveListener(Hide);

        if (_refillButton != null)
            _refillButton.onClick.RemoveListener(_presenter.Refill);
    }

    /// <summary>
    /// 스태미나 부족으로 진입 실패했을 때 표시 (필요량 대비 안내)
    /// </summary>
    public void Show(int currentStamina, int requiredStamina)
    {
        SetMessage(L10n.GetFormatted("stamina_insufficient", currentStamina, requiredStamina));
        Open();
    }

    /// <summary>
    /// 에너지 아이콘을 직접 눌러서 현재 상태 확인 + 즉시회복 용도로 열 때 사용
    /// </summary>
    public void ShowStatus()
    {
        gameObject.SetActive(true);
        _presenter.RefreshStatus();
        Open();
    }

    public void SetMessage(string message) { if (_messageText != null) _messageText.text = message; }
    public void SetRefillLabel(string label) { if (_refillButtonText != null) _refillButtonText.text = label; }
    public void SetRefillEnabled(bool enabled) { if (_refillButton != null) _refillButton.interactable = enabled; }

    private void Open()
    {
        gameObject.SetActive(true);
        _visibilityTween?.Kill();
        _popupPanel.SetActive(true);
        _panelTransform.localScale = Vector3.zero;
        _visibilityTween = _panelTransform.DOScale(Vector3.one, 0.25f).SetEase(Ease.OutBack).SetUpdate(true);
    }

    public void Hide()
    {
        _visibilityTween?.Kill();
        _visibilityTween = _panelTransform.DOScale(Vector3.zero, 0.2f).SetUpdate(true)
            .SetEase(Ease.InBack)
            .OnComplete(() => _popupPanel.SetActive(false));
    }

    /// <summary>Displays a recoverable loading/save/entry failure through the existing popup.</summary>
    public void ShowMessage(string message) { SetMessage(message); Open(); }
}
