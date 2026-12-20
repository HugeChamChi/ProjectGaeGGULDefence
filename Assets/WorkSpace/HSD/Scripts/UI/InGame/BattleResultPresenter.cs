using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.SceneManagement;
using VContainer;
using VContainer.Unity;

/// <summary>전투 결과 화면의 다시하기·로비로·광고 보상·딜표를 처리한다. 출격 비용 예약과 씬 이동도 여기서 정한다. 그리기는 UIManager가 맡는다.</summary>
public sealed class BattleResultPresenter : IPostStartable, IDisposable
{
    private readonly UIManager _view;
    private readonly GameManager _game;
    private readonly TimeScaleService _timeScale;
    private readonly IObjectResolver _resolver;
    private Action _homeRequested;
    private bool _navigationStarted;
    private bool _adRewardBusy;

    public BattleResultPresenter(UIManager view, GameManager game, TimeScaleService timeScale, IObjectResolver resolver)
    {
        _view = view; _game = game; _timeScale = timeScale; _resolver = resolver;
    }

    /// <summary>다시하기가 진행 중이거나 출격 기록을 저장하는 중이면 다른 이동을 막는다.</summary>
    public bool IsNavigationBusy => _navigationStarted || _game.IsSavingBattleStart;

    private static GaeGGUL.Shop.UI.ShopCatalogSettings AdSettings =>
        Resources.Load<BattleCurrencyRewardConfig>(BattleCurrencyRewardConfig.ResourcePath)?.ShopSettings;

    public void PostStart()
    {
        // 결과 화면의 '보상 더 받기'를 누르자마자 보이도록 전투 시작 때 광고를 미리 받아 둔다.
        var ads = AdSettings;
        if (ads != null && Player.PlayerData?.IsReady == true && !Player.PlayerData.HasRemoveAds)
            GaeGGUL.Shop.ShopAds.Preload(ads.RewardedAdUnitIdAndroid);
        _view.SetAdIcon(ads != null ? ads.AdIcon : null);

        _view.ResultShown += PauseBattle;
        _view.RetryRequested += RequestRestart;
        _view.HomeRequested += GoHome;
        _view.DamageChartRequested += OpenDamageChart;
        _view.AdRewardRequested += RequestAdReward;
    }

    public void Dispose()
    {
        _view.ResultShown -= PauseBattle;
        _view.RetryRequested -= RequestRestart;
        _view.HomeRequested -= GoHome;
        _view.DamageChartRequested -= OpenDamageChart;
        _view.AdRewardRequested -= RequestAdReward;
        _timeScale.Release(this);
    }

    /// <summary>튜토리얼처럼 로비로 가는 준비가 따로 있는 씬이 결과 화면의 이동을 바꾼다.
    /// lobbyInAdSlot은 보상 더 받기 칸 자리에 로비로 버튼을 둔다.</summary>
    public void ConfigureNavigation(Action homeRequested, bool allowRetry = true, bool lobbyInAdSlot = false)
    {
        _homeRequested = homeRequested;
        _view.SetResultOptions(allowRetry, lobbyInAdSlot);
    }

    private void PauseBattle() => _timeScale.Pause(this);

    private void OpenDamageChart()
    {
        if (_resolver.TryResolve(out IngameDamageChart chart)) chart.OpenFinal(_view.ResultCanvas);
    }

    // ── 광고 보상 ──────────────────────────────────────────────

    private void RequestAdReward() => WatchAdForBonusAsync().Forget();

    /// <summary>보상 더 받기: 보상형 광고를 끝까지 보면(광고 제거 구매자는 바로) 골드와 정수를 한 번 더 받는다.</summary>
    private async UniTaskVoid WatchAdForBonusAsync()
    {
        if (_adRewardBusy) return;
        string account = BackEnd.Backend.UserInDate;
        if (string.IsNullOrEmpty(account) || Player.PlayerData?.IsReady != true || !_game.CanGrantAdBonusReward) return;
        _adRewardBusy = true;
        _view.SetAdRewardBusy(true);
        try
        {
            if (!Player.PlayerData.HasRemoveAds)
            {
                var ads = AdSettings;
                bool watched = ads != null && await GaeGGUL.Shop.ShopAds.ShowAsync(ads.RewardedAdUnitIdAndroid,
                    _view.GetCancellationTokenOnDestroy());
                if (!watched) return;
            }
            if (_view == null || BackEnd.Backend.UserInDate != account || Player.PlayerData?.IsReady != true
                || !_game.CanGrantAdBonusReward) return;
            _view.ApplyAdBonus(_game.GrantAdBonusReward());
        }
        finally
        {
            _adRewardBusy = false;
            if (_view != null) _view.SetAdRewardBusy(false);
        }
    }

    // ── 다시하기 ───────────────────────────────────────────────

    /// <summary>같은 전투를 다시 시작한다. 결과 화면과 설정 창이 함께 쓴다.</summary>
    public void RequestRestart()
    {
        if (_navigationStarted) return;
        if (_game.IsSavingBattleStart)
        {
            _view.ShowWarning(L10n.Get("sortie_saving"));
            return;
        }
        RetryAsync().Forget();
    }

    private async UniTaskVoid RetryAsync()
    {
        _navigationStarted = true;
        _view.SetResultNavigationBusy(true);
        bool loaded = false;
        var token = _view.GetCancellationTokenOnDestroy();
        try
        {
            string scene = SceneManager.GetActiveScene().name;
            bool paid = (scene == "IngameScene" || scene == "HardIngameScene") && !_game.IsEditorPreview;
            if (paid)
            {
                var config = RM.Load<StaminaConfig>("Data/StaminaConfig");
                if (config == null || config.CurrentStageEntryCost <= 0)
                    throw new InvalidOperationException("출격 비용 설정을 확인해 주세요.");
                var balance = _resolver.Resolve<EndlessBalanceService>();
                var mode = _resolver.Resolve<WaveManager>().EndlessMode;
                await balance.PrepareEntryAsync(token, mode);
                token.ThrowIfCancellationRequested();
                var player = Player.PlayerData;
                if (!await player.ReserveEntryAsync(config.CurrentStageEntryCost, scene == "HardIngameScene" ? "HARD" : "NORMAL"))
                {
                    if (_view != null) _view.ShowWarning(player.IsReady && string.IsNullOrEmpty(player.Data.PendingEntryId) && player.Data.Stamina < config.CurrentStageEntryCost
                        ? L10n.GetFormatted("sortie_no_stamina", player.Data.Stamina, config.CurrentStageEntryCost)
                        : L10n.Get("sortie_restart_wait_save"));
                    return;
                }
                token.ThrowIfCancellationRequested();
            }
            // Keep the result pause until preflight and durable reservation have succeeded.
            if (_game.IsFinished) _game.CancelEndPresentation();
            if (paid)
                await _resolver.Resolve<SceneChangeManager>().TransitionToSceneAsync(scene);
            else
                await Addressables.LoadSceneAsync(scene).ToUniTask();
            loaded = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Debug.LogWarning("다시하기 실패: " + error.Message);
            if (_view != null) _view.ShowWarning(L10n.Get("sortie_restart_failed"));
        }
        finally
        {
            if (_view != null && !loaded)
            {
                _navigationStarted = false;
                _view.SetResultNavigationBusy(false);
            }
        }
    }

    // ── 로비로 ─────────────────────────────────────────────────

    private void GoHome()
    {
        if (_navigationStarted) return;
        if (_homeRequested != null)
        {
            _homeRequested();
            return;
        }
        _navigationStarted = true;
        HandOffRewardsToLobby();
        _game.CancelEndPresentation();
        _timeScale.ReleaseAll();
        // 결과창 → 로딩창 → 로비. 로비는 로딩창이 걷힌 뒤 받은 보상을 상단으로 날린다(LobbyRewardFlight).
        if (_resolver.TryResolve(out SceneChangeManager scenes))
        {
            _resolver.TryResolve(out GlobalUIManager loading);
            scenes.TransitionToSceneAsync("LobbyScene", afterLoad: () => HoldLobbyLoadingAsync(loading)).Forget();
        }
        else
            Addressables.LoadSceneAsync("LobbyScene");
    }

    /// <summary>로비는 금방 불러와져 드론 4기 로딩창이 한순간만 보인다. 결과에서 돌아갈 때는 진행 바가 차오르는 동안 최소 시간 보여 준다.</summary>
    private static async UniTask HoldLobbyLoadingAsync(GlobalUIManager loading)
    {
        const float holdSeconds = 1.4f;
        var token = Application.exitCancellationToken;
        for (float elapsed = 0f; elapsed < holdSeconds; elapsed += Time.unscaledDeltaTime)
        {
            loading?.ReportLoadingProgress(Mathf.Lerp(0.6f, 0.95f, elapsed / holdSeconds), L10n.Get("loading_lobby_preparing"));
            await UniTask.Yield(PlayerLoopTiming.Update, token);
        }
    }

    /// <summary>결과창에 표시한 실제 지급량(골드, 정수, 계정 경험치)을 로비 연출에 넘긴다.</summary>
    private void HandOffRewardsToLobby()
    {
        var shown = _view.ShownRewards;
        if (_view.ResultData == null || shown == null || shown.Length == 0) { BattleRewardHandoff.Set(null); return; }
        int currencyCount = _view.ResultData.Rewards?.Length ?? 0;
        var entries = new List<BattleRewardHandoff.Entry>(shown.Length);
        for (int i = 0; i < shown.Length; i++)
        {
            // GameManager가 골드, 정수 순서로 채우고 결과창이 계정 경험치를 마지막에 붙인다.
            var target = i >= currencyCount ? BattleRewardHandoff.Target.Experience
                : i == 0 ? BattleRewardHandoff.Target.Gold : BattleRewardHandoff.Target.Essence;
            entries.Add(new BattleRewardHandoff.Entry(target, shown[i].Icon, shown[i].Amount));
        }
        BattleRewardHandoff.Set(entries);
    }
}
