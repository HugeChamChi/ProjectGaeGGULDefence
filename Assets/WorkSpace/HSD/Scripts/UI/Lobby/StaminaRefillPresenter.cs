using Cysharp.Threading.Tasks;

/// <summary>스태미나 팝업의 현재 값 안내와 다이아 충전을 처리한다. 창과 연출은 StaminaInsufficientPopup이 맡는다.</summary>
public sealed class StaminaRefillPresenter
{
    private readonly StaminaInsufficientPopup _view;
    private readonly StaminaConfig _config;
    private bool _refilling;

    public StaminaRefillPresenter(StaminaInsufficientPopup view, StaminaConfig config)
    {
        _view = view; _config = config;
    }

    public void ShowPrice()
    {
        if (_config != null)
            _view.SetRefillLabel(L10n.GetFormatted("stamina_refill_button", _config.CurrentDiamondCostForRefill, _config.CurrentRefillAmount));
    }

    public void RefreshStatus()
    {
        var data = Player.PlayerData?.Data;
        _view.SetMessage(data == null ? L10n.Get("stamina_loading") : L10n.GetFormatted("stamina_current", data.Stamina, data.MaxStamina));
    }

    public void Refill() => RefillAsync().Forget();

    private async UniTaskVoid RefillAsync()
    {
        if (_refilling || _config == null) return;
        _refilling = true;
        _view.SetRefillEnabled(false);
        try
        {
            var player = Player.PlayerData;
            int generation = player.SessionGeneration;
            int cost = _config.CurrentDiamondCostForRefill;
            int amount = _config.CurrentRefillAmount;
            bool batch = player.Spend.Enabled;
            // A retry confirms the previous snapshot; it must not charge for another refill.
            // 서버 경제: 응답을 못 받은 충전이 남아 있으면 새로 사지 않고 그 충전부터 확인한다.
            bool retry = !batch && (EconomyGateway.Enabled ? EconomyGateway.HasPendingRefill : player.IsDirty);
            if (!retry)
            {
                if (player.IsReady && player.Data.Diamond < cost) { _view.ShowMessage(L10n.Get("stamina_no_diamond")); return; }
                if (!await AppPopups.ConfirmAsync(L10n.Get("ui_title_notice"),
                        L10n.GetFormatted("stamina_refill_confirm", cost, amount)) || _view == null) return;
            }
            if (!player.OwnsSession(generation)) return;
            if (batch)
            {
                if (!player.Spend.Refill(cost, amount))
                { _view.ShowMessage(L10n.Get("stamina_refill_unavailable")); return; }
                RefreshStatus();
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
                    if (_view == null) return;
                    if (status != "committed")
                    {
                        _view.ShowMessage(status switch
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
                        _view.ShowMessage(L10n.GetFormatted("stamina_previous_done", player.Data.Stamina, player.Data.MaxStamina));
                        return;
                    }
                    gained = stamina;
                }
                else
                {
                    if (!retry && !player.TryRefillStamina(_config))
                    { _view.ShowMessage(player.IsReady ? L10n.Get("stamina_refill_rejected") : player.SaveStatus); return; }
                    bool saved = await player.TrySaveAsync();
                    if (_view == null) return;
                    if (!saved) { _view.ShowMessage(L10n.GetFormatted("stamina_save_retry", player.SaveStatus)); return; }
                    gained = retry ? 0 : _config.CurrentRefillAmount;
                }
            }
            RefreshStatus();
            if (gained > 0) await AppPopups.ShowRewardsAsync(new[] { (AppPopups.StaminaIcon, gained) });
        }
        finally { _refilling = false; if (_view != null) _view.SetRefillEnabled(true); }
    }
}
