using System;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;

/// <summary>Backend and root initialization boundary for explicit logout and current-account reload.</summary>
public class AccountSwitchGateway
{
    private readonly AppInitialization _initialization;
    private readonly SceneChangeManager _scenes;
    /// <summary>Receives root services; isolated checks override all mutations.</summary>
    public AccountSwitchGateway(AppInitialization initialization = null, SceneChangeManager scenes = null)
    { _initialization = initialization; _scenes = scenes; }
    /// <summary>Currently authenticated owner.</summary>
    public virtual string Owner => Backend.UserInDate;
    /// <summary>Whether current data is loaded and has no conflict or pending reward.</summary>
    public virtual bool CanLeave => !Player.Characters.IsLocked && Backend.IsLogin && Player.PlayerData.IsReady && !Player.Mail.IsBusy && !Player.Mail.HasRecoverableClaim;
    /// <summary>Saves every existing Player manager before any session mutation.</summary>
    [VContainer.Inject] public ResearchSaveService ResearchSaves { get; set; }
    public virtual async UniTask<bool> SaveAsync()
    {
        if (!CanLeave) return false;
        if (ResearchSaves != null && !await ResearchSaves.FlushAllAsync()) return false;
        await Player.UpdateDirtyDataAsync();
        Global.IClearable[] managers = { Player.PlayerData, Player.Profile, Player.Mail, Player.Character, Player.Chief,
            Player.Shop, Player.Daily, Player.Tutorial, Player.RoundRecords, Player.Characters, Player.LobbyProgress, Player.DailyData, Player.WeeklyData };
        foreach (var manager in managers) if (manager.IsDirty) return false;
        return CanLeave;
    }
    /// <summary>Ends the old backend session. A late result still owns the transition.</summary>
    public virtual UniTask<bool> LogoutAsync()
    {
        var completion = new UniTaskCompletionSource<bool>();
        Backend.BMember.Logout(result => completion.TrySetResult(result.IsSuccess()));
        return completion.Task;
    }
    /// <summary>Invalidates old account caches, callbacks and local reminders.</summary>
    public virtual void ClearAccount() { Player.ClearAll(); ServerClock.Invalidate(); }
    /// <summary>Forgets the remembered Google/guest login so the boot scene asks how to start.</summary>
    public virtual void ForgetLogin() { Backend.BMember.DeleteGuestInfo(); GoogleAccountAuth.ForgetGoogleLogin(); }
    /// <summary>Loads the boot scene; AppLoadingScreen shows the login choice there.</summary>
    public virtual UniTask ReturnToLoginAsync() => _scenes.TransitionToSceneAsync(AppLoadingScreen.BootSceneName);

    internal UniTask ReloadCurrentLobbyAsync(CancellationToken token) =>
        _scenes.TransitionToSceneAsync(SceneNames.Lobby, beforeLoad: () =>
        {
            token.ThrowIfCancellationRequested();
            ClearAccount();
            return _initialization.ReloadAuthenticatedPlayerAsync(token);
        });
}
