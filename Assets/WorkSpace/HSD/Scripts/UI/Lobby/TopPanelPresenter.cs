using BackEnd;
using Cysharp.Threading.Tasks;

/// <summary>로비 상단바에 계정 값을 넣고, 앱이 멈추거나 꺼질 때 저장을 맡긴다. 글자와 게이지는 TopPanelSystem이 맡는다.</summary>
public sealed class TopPanelPresenter
{
    private readonly TopPanelSystem _view;

    public TopPanelPresenter(TopPanelSystem view) => _view = view;

    public void Connect()
    {
        _view.SetNickname(Backend.UserNickName ?? L10n.Get("profile_default_user"));
        if (Player.PlayerData == null) return;
        Player.PlayerData.OnUpdateUI += _view.UpdateTopPanelUI;
        Player.PlayerData.OnStaminaRecoveryTimer += _view.UpdateStaminaTimer;
        if (Player.PlayerData.Data != null) _view.UpdateTopPanelUI(Player.PlayerData.Data);
    }

    public void Disconnect()
    {
        if (Player.PlayerData == null) return;
        Player.PlayerData.OnUpdateUI -= _view.UpdateTopPanelUI;
        Player.PlayerData.OnStaminaRecoveryTimer -= _view.UpdateStaminaTimer;
    }

    public void OpenProfile()
    {
        if (Player.PlayerData != null) _view.ShowProfile(Player.PlayerData.Data);
    }

    public void SetPaused(bool paused) => Player.SetApplicationPaused(paused);

    public void SaveBeforeQuit() => Player.UpdateDirtyDataAsync().Forget();
}
