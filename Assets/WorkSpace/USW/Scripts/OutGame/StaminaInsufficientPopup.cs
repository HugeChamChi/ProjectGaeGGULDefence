using UnityEngine;
using UnityEngine.UI;
using TMPro;
using DG.Tweening;
using Cysharp.Threading.Tasks;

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

    private void Awake()
    {
        if (_closeButton != null)
            _closeButton.onClick.AddListener(Hide);

        if (_backgroundButton != null)
            _backgroundButton.onClick.AddListener(Hide);

        if (_refillButton != null)
            _refillButton.onClick.AddListener(OnRefillClicked);

        if (_refillButtonText != null && _staminaConfig != null)
            _refillButtonText.text = L10n.GetFormatted("stamina_refill_button", _staminaConfig.CurrentDiamondCostForRefill, _staminaConfig.CurrentRefillAmount);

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
            _refillButton.onClick.RemoveListener(OnRefillClicked);
    }

    /// <summary>
    /// 스태미나 부족으로 진입 실패했을 때 표시 (필요량 대비 안내)
    /// </summary>
    public void Show(int currentStamina, int requiredStamina)
    {
        if (_messageText != null)
            _messageText.text = L10n.GetFormatted("stamina_insufficient", currentStamina, requiredStamina);

        Open();
    }

    /// <summary>
    /// 에너지 아이콘을 직접 눌러서 현재 상태 확인 + 즉시회복 용도로 열 때 사용
    /// </summary>
    public void ShowStatus()
    {
        gameObject.SetActive(true);
        RefreshStatusMessage();
        Open();
    }

    private void RefreshStatusMessage()
    {
        if (_messageText == null) return;
        if (Player.PlayerData?.Data == null) { _messageText.text = L10n.Get("stamina_loading"); return; }
        _messageText.text = L10n.GetFormatted("stamina_current", Player.PlayerData.Data.Stamina, Player.PlayerData.Data.MaxStamina);
    }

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

    private void OnRefillClicked()
    {
        RefillAsync().Forget();
    }
    private bool _refilling;
    private async UniTaskVoid RefillAsync()
    {
        if (_refilling || _staminaConfig == null) return;
        _refilling = true;
        if (_refillButton != null) _refillButton.interactable = false;
        try
        {
            var player = Player.PlayerData;
            int generation = player.SessionGeneration;
            int cost = _staminaConfig.CurrentDiamondCostForRefill;
            int amount = _staminaConfig.CurrentRefillAmount;
            bool batch = player.Spend.Enabled;
            // A retry confirms the previous snapshot; it must not charge for another refill.
            // 서버 경제: 응답을 못 받은 충전이 남아 있으면 새로 사지 않고 그 충전부터 확인한다.
            bool retry = !batch && (EconomyGateway.Enabled ? EconomyGateway.HasPendingRefill : player.IsDirty);
            if (!retry)
            {
                if (player.IsReady && player.Data.Diamond < cost) { ShowMessage(L10n.Get("stamina_no_diamond")); return; }
                if (!await AppPopups.ConfirmAsync(L10n.Get("ui_title_notice"),
                        L10n.GetFormatted("stamina_refill_confirm", cost, amount)) || this == null) return;
            }
            if (!player.OwnsSession(generation)) return;
            if (batch)
            {
                if (!player.Spend.Refill(cost, amount))
                { ShowMessage(L10n.Get("stamina_refill_unavailable")); return; }
                RefreshStatusMessage();
                await AppPopups.ShowRewardsAsync(new[] { (AppPopups.StaminaIcon, amount) });
                return;
            }
            int gained;
            using (AppPopups.Busy())
            {
                if (EconomyGateway.Enabled)
                {
                    // 서버가 차트 가격으로 다이아를 차감하고 스태미나를 더한다. 같은 요청 ID로 재시도하므로 두 번 차감되지 않는다.
                    var (status, stamina) = await EconomyGateway.RefillStaminaAsync(player);
                    if (this == null) return;
                    if (status != "committed")
                    {
                        ShowMessage(status switch
                        {
                            "insufficient_balance" => L10n.Get("stamina_no_diamond"),
                            "account_not_ready" => L10n.Get("stamina_wallet_failed"),
                            "catalog_unavailable" => L10n.Get("stamina_catalog_failed"),
                            _ => L10n.Get("stamina_result_unknown")
                        });
                        return;
                    }
                    if (retry)
                    {
                        ShowMessage(L10n.GetFormatted("stamina_previous_done", player.Data.Stamina, player.Data.MaxStamina));
                        return;
                    }
                    gained = stamina;
                }
                else
                {
                    if (!retry && !player.TryRefillStamina(_staminaConfig))
                    { ShowMessage(player.IsReady ? L10n.Get("stamina_refill_rejected") : player.SaveStatus); return; }
                    bool saved = await player.TrySaveAsync();
                    if (this == null) return;
                    if (!saved) { ShowMessage(L10n.GetFormatted("stamina_save_retry", player.SaveStatus)); return; }
                    gained = retry ? 0 : _staminaConfig.CurrentRefillAmount;
                }
            }
            RefreshStatusMessage();
            if (gained > 0) await AppPopups.ShowRewardsAsync(new[] { (AppPopups.StaminaIcon, gained) });
        }
        finally { _refilling = false; if (this != null && _refillButton != null) _refillButton.interactable = true; }
    }
    /// <summary>Displays a recoverable loading/save/entry failure through the existing popup.</summary>
    public void ShowMessage(string message) { if (_messageText != null) _messageText.text = message; Open(); }
}
