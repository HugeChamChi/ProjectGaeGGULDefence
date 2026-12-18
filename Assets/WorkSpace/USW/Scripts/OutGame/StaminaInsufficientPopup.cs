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
            _refillButtonText.text = $"다이아 {_staminaConfig.CurrentDiamondCostForRefill}개로 스태미나 +{_staminaConfig.CurrentRefillAmount}";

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
            _messageText.text = $"스태미나가 부족합니다!\n현재: {currentStamina} / 필요: {requiredStamina}";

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
        if (Player.PlayerData?.Data == null) { _messageText.text = "스태미나 정보를 불러오는 중입니다."; return; }
        _messageText.text = $"스태미나\n{Player.PlayerData.Data.Stamina} / {Player.PlayerData.Data.MaxStamina}";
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
                if (player.IsReady && player.Data.Diamond < cost) { ShowMessage("다이아가 부족합니다."); return; }
                if (!await AppPopups.ConfirmAsync("알림",
                        $"다이아 {cost}개로\n스태미나 +{amount}을(를)\n충전하시겠습니까?") || this == null) return;
            }
            if (!player.OwnsSession(generation)) return;
            if (batch)
            {
                if (!player.Spend.Refill(cost, amount))
                { ShowMessage("지금은 충전할 수 없습니다. 재화와 연결 상태를 확인해 주세요."); return; }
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
                            "insufficient_balance" => "다이아가 부족합니다.",
                            "account_not_ready" => "서버 재화를 불러오지 못했습니다.",
                            "catalog_unavailable" => "충전 정보를 불러오지 못했습니다.",
                            _ => "충전 결과를 확인하지 못했습니다.\n다시 누르면 같은 충전을 확인합니다."
                        });
                        return;
                    }
                    if (retry)
                    {
                        ShowMessage($"이전 충전 결과를 확인했습니다.\n스태미나 {player.Data.Stamina} / {player.Data.MaxStamina}");
                        return;
                    }
                    gained = stamina;
                }
                else
                {
                    if (!retry && !player.TryRefillStamina(_staminaConfig))
                    { ShowMessage(player.IsReady ? "다이아가 부족하거나 충전할 수 없습니다." : player.SaveStatus); return; }
                    bool saved = await player.TrySaveAsync();
                    if (this == null) return;
                    if (!saved) { ShowMessage(player.SaveStatus + "\n다시 누르면 저장만 재시도합니다."); return; }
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
