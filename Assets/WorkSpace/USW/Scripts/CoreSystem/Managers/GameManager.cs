using UnityEngine;
using VContainer;
using System;
using Cysharp.Threading.Tasks;
using System.Threading;
using BackEnd;

// ════════════════════════════════════════════════════════
// GameManager — InGameSingleton 교체
// ════════════════════════════════════════════════════════
public class GameManager : MonoBehaviour
{
 
    public void Init()
    {

        
    }

    [Inject] private IObjectResolver _resolver;
    [Inject] private EndlessRunService _run;
    [Inject] private TimeScaleService _timeScale;
    [Inject] private DefeatPresentation _defeat;
    [Inject] private ResearchRunBonuses _research;
    [Inject] private AccountExperienceRun _accountExperience;
    private CancellationTokenSource _endingCts;
    private readonly object _applicationPauseOwner = new object();
    private int _applicationPauseVersion;
    private ResultScreenData _resultSnapshot;
    private float _survivalSeconds;
    private int _bossKills;
    private string _recordAccount;
    private string _recordMode;
    private string _eventRunKey;
    private AccountExperienceTicket _battleTicket;
    private bool _savingStart;
    private bool _battleLogged; // battle_start를 보낸 판만 battle_end를 보낸다. end 없는 run = 앱이 강제 종료됨.
    private LevelUpManager _choices; // 씬 해제 중(quit)에는 컨테이너를 부르지 않도록 시작 때 잡아 둔다.
    public bool IsSavingBattleStart => _savingStart;
    /// <summary>Committed terminal state; late combat, reward and production callbacks must not mutate a run.</summary>
    public bool IsFinished => CurrentState == GameState.Win || CurrentState == GameState.Lose || CurrentState == GameState.Faulted;
    /// <summary>마지막 유예 동안 딜표와 설정 외 플레이어 조작을 차단하는 공통 상태.</summary>
    public bool IsTimeVaultActive => _timerManager != null && _timerManager.TimeVaultActive;
    /// <summary>Snapshot captured before StopRun resets progression values.</summary>
    public ResultScreenData ResultSnapshot => _resultSnapshot;
    /// <summary>True only for direct Editor preview play; always false in Player builds.</summary>
    public bool IsEditorPreview
    {
        get
        {
#if UNITY_EDITOR
            return _isEditorPreview;
#else
            return false;
#endif
        }
    }
#if UNITY_EDITOR
    private bool _isEditorPreview;
    /// <summary>Marks a development-only run before gameplay starts.</summary>
    public void EnableEditorPreview() => _isEditorPreview = true;
#endif
    /// <summary>Last preparation or run failure, suitable for an input rejection notice.</summary>
    public string FailureReason { get; private set; }
    private bool IsProductionBattle => !IsEditorPreview &&
        SceneNames.IsBattle(gameObject.scene.name);

    private UIManager _uiManager;
    private WaveManager _waveManager;
    private TimerController _timerManager;
    private CurrencyManager _currencyManager;
    private ExpManager _expManager;
    private GridManager _gridManager;

    private void Start()
    {
        _uiManager = _resolver.Resolve<UIManager>();
        _waveManager = _resolver.Resolve<WaveManager>();
        _timerManager = _resolver.Resolve<TimerController>();
        _currencyManager = _resolver.Resolve<CurrencyManager>();
        _expManager = _resolver.Resolve<ExpManager>();
        _gridManager = _resolver.Resolve<GridManager>();
        _run.OnFailed += HandleRunFailed;
        _waveManager.OnBossDefeated += HandleBossKilled;
        _waveManager.OnRunStopped += CancelUnfinishedAccountRun;
    }

    public event Action OnLevelUpStateEntered;
    public event Action OnGameStart;

    public enum GameState { Idle, Playing, LevelUp, Win, Lose, Faulted }
    /// <summary>Configuration/numeric faults are separate from gameplay win/lose results.</summary>
    public event Action<string> OnRunFailed;
    public GameState CurrentState { get; private set; } = GameState.Idle;

    [SerializeField] private GameConfig config;
    public GameConfig Config => config;

    [Tooltip("체크 시 레벨업 상태로 전환하지 않고 Playing 상태를 유지합니다 (스킬 테스트 씬 등에서 사용).")]
    [SerializeField] private bool disableLevelUp = false;

    public void OnStartButtonPressed()
    {
        StartGame(true);
    }

    /// <summary>Starts gameplay; tutorial scenes can reveal the first wave after the first summon.</summary>
    public void StartGame(bool startWave) => StartGameAsync(startWave).Forget();

    private async UniTaskVoid StartGameAsync(bool startWave)
    {
        if (CurrentState != GameState.Idle) return;
        if (_research?.IsReady != true) return;
        if (config == null) { Debug.LogError("GameManager: config 미연결"); return; }
        if (IsProductionBattle && (Player.PlayerData?.IsReady != true
            || string.IsNullOrEmpty(Player.PlayerData.Data.PendingEntryId)))
        {
            FailPreparation(L10n.Get("battle_no_reservation"));
            return;
        }
        if (!_waveManager.TryPrepareRun(out string error))
        {
            Debug.LogError($"[GameManager] Cannot start run: {error}");
            FailPreparation(error);
            return;
        }

        CurrentState = GameState.Playing;
        _eventRunKey = IsProductionBattle ? Player.PlayerData.Data.PendingEntryId : null;
        // Only production endless battles contribute. Capture ownership before callbacks can outlive login.
        _recordAccount = IsProductionBattle && Player.RoundRecords.OwnsAccount ? Player.RoundRecords.Account : null;
        _recordMode = IsProductionBattle ? (gameObject.scene.name == SceneNames.HardIngame ? "HARD" : "NORMAL") : null;
        _battleTicket = _accountExperience.Begin(IsProductionBattle);

        if (IsProductionBattle)
        {
            if (_battleTicket == null)
            {
                FailPreparation(L10n.Get("battle_start_failed"));
                return;
            }
            var player = Player.PlayerData;
            int entryCost = player.Data.PendingEntryCost;
            _savingStart = true;
            Player.BeginBattle();
            player.ConsumeEntryReservation();
            try { await Player.UpdateDirtyDataAsync(); }
            catch (Exception saveError) { Debug.LogException(saveError); }
            bool readyToStart = this != null && CurrentState == GameState.Playing && player.IsReady
                && !player.IsDirty && player.OwnsAccountExperienceRun(_battleTicket);
            if (!readyToStart)
                player.RestoreEntryReservation(_eventRunKey, entryCost, _battleTicket);
            if (this == null) return;
            _savingStart = false;
            if (!readyToStart)
            {
                FailPreparation(L10n.Get("battle_start_save_failed"));
                return;
            }
        }

        _uiManager.HideStartButton();

        _timerManager.OnTimeUp += HandleTimeUp;

        _currencyManager.AddCurrency(GGD.BackendCharts.RunBalance.Number(GGD.BackendCharts.RunBalance.EconomyStartingFood, config.startingFood) + _research.Get(ResearchStat.StartFood));
        _expManager.OnLevelUp += HandleLevelUp;

        if (startWave) _waveManager.StartWave();
        if (CurrentState == GameState.Faulted) return;
        if (IsProductionBattle)
        {
            var party = GlobalData.SelectedParty;
            _resolver.TryResolve(out _choices);
            GameLog.Send("battle_start", new Param
            {
                { "run", _eventRunKey }, { "mode", _recordMode }, { "deck", party != null ? party.DeckId : -1 }, // 기본 덱과 알판 족장의 id가 0이라 없음은 -1
                { "chief", party != null && party.Chieftain != null ? party.Chieftain.ChieftainId : -1 }
            });
            _battleLogged = true;
        }
        OnGameStart?.Invoke();
    }

    private void HandleLevelUp()
    {
        if (IsTimeVaultActive) return;
        if (CurrentState != GameState.Playing) return;
        if (disableLevelUp) return; // 레벨은 오르되 선택 UI는 띄우지 않고 Playing 상태를 유지한다.

        CurrentState = GameState.LevelUp;
        OnLevelUpStateEntered?.Invoke();
    }

    public void OnLevelUpChoiceMade()
    {
        if (CurrentState != GameState.LevelUp) return;
        CurrentState = GameState.Playing;
        _expManager.FlushPendingLevelUp();
    }

    public void OnAllWavesCleared()
    {
        if (CurrentState != GameState.Playing && CurrentState != GameState.LevelUp) return;
        CurrentState = GameState.Win;
        EndGame(true);
    }

    private void HandleBossKilled()
    {
        if (!IsFinished) _bossKills++;
    }
    private void HandleTimeUp()
    {
        if (CurrentState != GameState.Playing && CurrentState != GameState.LevelUp) return;
        CurrentState = GameState.Lose;
        EndGame(false);
    }

    private void EndGame(bool isWin)
    {
        // Terminal state is already committed. Drain earned rewards before result/owner cleanup;
        // settlement updates EXP/level only and cannot reopen a choice or restart combat.
        if (_resolver.TryResolve<ExpEffectController>(out var expEffects))
            _expManager?.SettlePendingExp(expEffects.TakePendingExp());
        _timerManager?.CancelTimeVault();
        if (_resolver.TryResolve<DamageContributionLedger>(out var damageLedger)) damageLedger.FinalizeRun();
        _resultSnapshot = CaptureResult();
        SendBattleEnd(isWin ? "win" : "lose");
        if (IsProductionBattle && _recordAccount == Player.RoundRecords.Account
            && Player.PlayerData.OwnsAccountExperienceRun(_battleTicket))
        {
            try
            {
                GGD.Events.EventDataBridge.BattleCompleted(_recordAccount, _eventRunKey,
                    gameObject.scene.name == SceneNames.HardIngame, _resultSnapshot.SurvivalSeconds, _resultSnapshot.Round,
                    _battleTicket.Sequence);
            }
            catch (Exception error) { Debug.LogException(error); }
        }
        var accountReceipt = _accountExperience.Finish(isWin);
        _resultSnapshot.AccountExperience = accountReceipt?.Experience ?? 0;
        _resultSnapshot.HasAccountExperience = accountReceipt != null;
        // Gold and essence follow the EXP policy: same reserved run, same boss progress, nothing without a receipt.
        if (accountReceipt != null)
            _resultSnapshot.Rewards = GrantBattleCurrency(accountReceipt.RunId, _accountExperience.Progress);
        if (IsProductionBattle)
        {
            Player.RoundRecords.Record(_recordAccount, _recordMode, _resultSnapshot.Round);
            // Stage every result before one dirty flush; account progression and missions share one row.
            Player.EndBattle();
        }
        _uiManager?.BlockGameplayInput();
        _waveManager.StopRun();
        UnsubscribeGameplay();
        _timerManager.StopTimer();
        if (isWin || _defeat == null || config == null) { FinishResult(isWin); return; }
        _endingCts = CancellationTokenSource.CreateLinkedTokenSource(this.GetCancellationTokenOnDestroy());
        PresentDefeatAsync(_endingCts).Forget();
    }

    private async UniTaskVoid PresentDefeatAsync(CancellationTokenSource cts)
    {
        try { await _defeat.PlayAsync(config, () => FinishResult(false), cts.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            if (_endingCts == cts) _endingCts = null;
            cts.Dispose();
        }
    }

    private void FinishResult(bool isWin)
    {
        // 패배면 결과 화면이 그 보스를 이어받도록 마지막 모습을 찍어 둔다.
        if (!isWin && _resultSnapshot != null && _resolver.TryResolve<BossManager>(out var bosses))
            _resultSnapshot.BossSnapshot = ResultBossSnapshot.Capture(bosses.CurrentBoss, Camera.main);
        // Pause first, then clean up owners/units. No normal-speed frame during the handoff.
        _uiManager.ShowResult(isWin, _resultSnapshot);
        StopAllUnits();
    }

    /// <summary>
    /// 보스 진행량 비례 골드와 정수를 이 판의 실행 ID로 한 번 지급하고, 실제로 늘어난 양(영구 강화 보너스 포함)을 결과 보상으로 돌려준다.
    /// 지급 함수는 저장을 기다리기 전에 잔고를 바꾸므로 호출 직후 잔고 차이가 실제 지급량이다.
    /// </summary>
    private ResultReward[] GrantBattleCurrency(string runId, decimal progress)
    {
        var config = Resources.Load<BattleCurrencyRewardConfig>(BattleCurrencyRewardConfig.ResourcePath);
        var catalog = Resources.Load<RewardCatalog>("RewardCatalog");
        // 계정 경험치(AccountExperienceRun)와 같은 주입 계정에 지급한다.
        if (!_resolver.TryResolve<PlayerDataController>(out var player)) player = Player.PlayerData;
        if (config == null || catalog == null || player?.Data == null)
        {
            Debug.LogError("[GameManager] 전투 골드/정수 지급 설정 누락");
            return Array.Empty<ResultReward>();
        }
        if (EconomyGateway.Enabled) return SettleOnServer(player, config, catalog, progress);
        int gold = config.Gold(progress), essence = config.Essence(progress);
        var amounts = new System.Collections.Generic.List<RewardAmount>(2);
        if (gold > 0) amounts.Add(new RewardAmount { RewardId = catalog.Find(RewardCurrency.Gold).RewardId, Amount = gold });
        if (essence > 0) amounts.Add(new RewardAmount { RewardId = catalog.Find(RewardCurrency.Essence).RewardId, Amount = essence });
        if (amounts.Count == 0) return Array.Empty<ResultReward>();

        const string token = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Token;
        int goldBefore = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, "Gold");
        int essenceBefore = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, token);
        player.GrantBattleRewardAsync(catalog, runId, amounts.ToArray(), _research).Forget();
        int goldGained = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, "Gold") - goldBefore;
        int essenceGained = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, token) - essenceBefore;
        _battleRewardRunId = runId;
        _battleGoldGained = goldGained;
        _battleEssenceGained = essenceGained;
        if (goldGained <= 0 && essenceGained <= 0)
        {
            Debug.LogWarning($"[GameManager] 전투 골드/정수 지급 안 됨 (진행량 {progress:0.##}, 계산 골드 {gold}, 정수 {essence})");
            return Array.Empty<ResultReward>();
        }
        return new[]
        {
            new ResultReward(catalog.Find(RewardCurrency.Gold).Icon, goldGained),
            new ResultReward(catalog.Find(RewardCurrency.Essence).Icon, essenceGained),
        };
    }

    /// <summary>
    /// 서버 경제: 서버가 출격 ID로 한 번 정산한다. 결과 화면은 서버와 같은 식(차트 단가 × 진행량 × (1 + 강화 보너스), 마지막에 한 번 내림)으로
    /// 계산한 값을 보여 주고, 잔고는 서버 응답의 스냅샷으로 바뀐다. 서버는 모드별 상한을 넘는 진행량을 상한까지만 인정한다.
    /// </summary>
    private ResultReward[] SettleOnServer(PlayerDataController player, BattleCurrencyRewardConfig config, RewardCatalog catalog, decimal progress)
    {
        if (string.IsNullOrEmpty(_eventRunKey) || _recordMode == null) return Array.Empty<ResultReward>();
        decimal reported = decimal.Round(Math.Max(0m, progress), 6);
        decimal goldPerBoss = (decimal)GGD.BackendCharts.OutgameBalance.Number(GGD.BackendCharts.OutgameBalance.BattleGoldPerBoss, config.GoldPerBoss);
        decimal essencePerBoss = (decimal)GGD.BackendCharts.OutgameBalance.Number(GGD.BackendCharts.OutgameBalance.BattleEssencePerBoss, config.EssencePerBoss);
        int gold = ServerAmount(goldPerBoss * reported, (decimal)_research.Get(ResearchStat.BattleGoldGain));
        int essence = ServerAmount(essencePerBoss * reported, (decimal)_research.Get(ResearchStat.BattleUpgradeTokenGain));
        // 도달 라운드도 함께 보낸다. 서버가 NORMAL만 판당 상한까지 최고 기록(라운드 보상 판정)에 반영하고, 계정 EXP도 같은 커밋에서 지급한다.
        EconomyGateway.QueueSettlement(player, _eventRunKey, _recordMode, reported, _resultSnapshot?.Round ?? 0);
        _battleRewardRunId = _eventRunKey;
        _battleGoldGained = gold;
        _battleEssenceGained = essence;
        _adBonusQueued = false;
        if (gold <= 0 && essence <= 0) return Array.Empty<ResultReward>();
        return new[]
        {
            new ResultReward(catalog.Find(RewardCurrency.Gold).Icon, gold),
            new ResultReward(catalog.Find(RewardCurrency.Essence).Icon, essence),
        };
    }

    private static int ServerAmount(decimal baseAmount, decimal bonus)
    {
        decimal total = decimal.Floor(baseAmount * (1 + bonus));
        return total <= 0 ? 0 : total >= int.MaxValue ? int.MaxValue : (int)total;
    }

    private string _battleRewardRunId;
    private int _battleGoldGained;
    private int _battleEssenceGained;
    private bool _adBonusQueued;

    /// <summary>Rejects advertisement rewards after logout, account replacement or a later run.</summary>
    public bool CanGrantAdBonusReward => _accountExperience != null && _accountExperience.CanGrantAdBonus;

    /// <summary>
    /// 결과창 보상 더 받기: 광고를 끝까지 본 뒤 이번 판에 실제로 늘어난 골드와 정수를 같은 양만큼 한 번 더 지급한다(보상 2배).
    /// 계정 경험치도 결과창 표시량만큼 한 번 더 준다. 실행 ID당 한 번만 들어간다(지급 영수증 "battle-ad:").
    /// </summary>
    /// <returns>실제로 더 늘어난 골드, 정수, 계정 경험치(결과 보상 순서). 이미 받았거나 지급할 것이 없으면 null.</returns>
    public int[] GrantAdBonusReward()
    {
        if (!CanGrantAdBonusReward || string.IsNullOrEmpty(_battleRewardRunId) || _battleGoldGained <= 0 && _battleEssenceGained <= 0) return null;
        var catalog = Resources.Load<RewardCatalog>("RewardCatalog");
        if (!_resolver.TryResolve<PlayerDataController>(out var player)) player = Player.PlayerData;
        if (catalog == null || player?.Data == null) return null;
        if (EconomyGateway.Enabled)
        {
            // 서버가 정산된 골드·정수를 출격 ID당 한 번 더 지급한다. 계정 경험치는 광고 2배에 넣지 않는다(2026-12-07 결정).
            if (_adBonusQueued) return null;
            _adBonusQueued = true;
            EconomyGateway.QueueAdBonus(player, _battleRewardRunId);
            return new[] { _battleGoldGained, _battleEssenceGained, 0 };
        }
        var amounts = new System.Collections.Generic.List<RewardAmount>(2);
        if (_battleGoldGained > 0) amounts.Add(new RewardAmount { RewardId = catalog.Find(RewardCurrency.Gold).RewardId, Amount = _battleGoldGained });
        if (_battleEssenceGained > 0) amounts.Add(new RewardAmount { RewardId = catalog.Find(RewardCurrency.Essence).RewardId, Amount = _battleEssenceGained });
        const string token = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Token;
        int goldBefore = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, "Gold");
        int essenceBefore = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, token);
        // 결과 지급량에 영구 강화 보너스가 이미 들어 있으므로 보너스 없이 같은 양을 준다. 잔고는 저장을 기다리기 전에 바뀐다.
        int experience = _accountExperience.GrantAdBonus(catalog, amounts.ToArray(), _resultSnapshot?.AccountExperience ?? 0);
        _accountExperience.SaveAsync().Forget();
        int gold = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, "Gold") - goldBefore;
        int essence = GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(player.Data, token) - essenceBefore;
        return gold > 0 || essence > 0 || experience > 0 ? new[] { gold, essence, experience } : null;
    }

    private ResultScreenData CaptureResult()
    {
        _resolver.TryResolve<BossManager>(out var bosses);
        _resolver.TryResolve<LevelUpManager>(out var choices);
        var boss = bosses?.CurrentBoss;
        int round = Mathf.Max(1, _waveManager.CurrentWave + 1);
        int? previousBest = IsProductionBattle && _recordAccount == Player.RoundRecords.Account
            ? Player.RoundRecords.GetBest(_recordMode) : null;
        return new ResultScreenData
        {
            Round = round, BestRound = previousBest ?? round, BossKills = _bossKills, SurvivalSeconds = _survivalSeconds,
            LastBossDamageRatio = boss != null && boss.MaxHp > 0 ? (float)(1m - boss.CurrentHp / boss.MaxHp) : -1f,
            BuildChoices = choices?.GetResultChoices(), Rewards = Array.Empty<ResultReward>(),
            BossProgressStyle = ResultBossProgressStyle.HpSettlement
        };
    }

    /// <summary>
    /// A stopped run grants nothing, but EndGame also stops the run after Finish: keep the finished run's ticket so the
    /// result screen's ad bonus can still prove ownership (scene destruction and failures cancel it explicitly).
    /// </summary>
    private void CancelUnfinishedAccountRun() { if (!IsFinished) _accountExperience?.Cancel(); }

    /// <summary>Scene navigation cancels the pending result before releasing time owners.</summary>
    public void CancelEndPresentation()
    {
        _endingCts?.Cancel();
        if (!IsFinished) _accountExperience?.Cancel();
    }
    private void OnDisable() => CancelEndPresentation();
    private void Update()
    {
        if (!_savingStart && (CurrentState == GameState.Playing || CurrentState == GameState.LevelUp)) _survivalSeconds += Time.deltaTime;
    }

    /// <summary>Stops a failed startup without leaving the scene in the waiting-to-start state.</summary>
    public void FailPreparation(string error) => HandleRunFailed(error);

    private void HandleRunFailed(string error)
    {
        if (IsFinished) return;
        FailureReason = error;
        CurrentState = GameState.Faulted;
        SendBattleEnd("fault");
        _accountExperience?.Cancel();
        if (IsProductionBattle) Player.EndBattle();
        _waveManager?.StopRun();
        UnsubscribeGameplay();
        _timerManager?.StopTimer();
        StopAllUnits();
        _timeScale?.Pause(this);
        Debug.LogError($"[GameManager] Run stopped: {error}");
        OnRunFailed?.Invoke(error);
    }

    private void SendBattleEnd(string result)
    {
        if (!_battleLogged) return;
        _battleLogged = false;
        // quit은 씬 해제 중이라 다른 오브젝트가 먼저 파괴됐을 수 있다. 라운드·선택 이력은 C# 상태만 읽으므로 참조 비교로 확인한다.
        GameLog.Send("battle_end", new Param
        {
            { "run", _eventRunKey }, { "mode", _recordMode }, { "result", result },
            { "round", _waveManager is null ? 0 : Mathf.Max(1, _waveManager.CurrentWave + 1) },
            { "sec", Mathf.RoundToInt(_survivalSeconds) }, { "boss_kills", _bossKills },
            { "picks", _choices is null ? "" : string.Join(",", _choices.ChosenIds) }
        });
    }

    private void UnsubscribeGameplay()
    {
        if (_timerManager != null) _timerManager.OnTimeUp -= HandleTimeUp;
        if (_expManager != null) _expManager.OnLevelUp -= HandleLevelUp;
    }

    private void OnDestroy()
    {
        _accountExperience?.Cancel();
        if (IsProductionBattle) Player.EndBattle();
        if (_run != null) { _run.OnFailed -= HandleRunFailed; _run.Stop(); }
        if (_waveManager != null) _waveManager.OnBossDefeated -= HandleBossKilled;
        if (_waveManager != null) _waveManager.OnRunStopped -= CancelUnfinishedAccountRun;
        CancelEndPresentation();
        UnsubscribeGameplay();
        _timeScale?.Release(this);
        _timeScale?.Release(_applicationPauseOwner);
        // 끝나기 전에 씬을 떠남: 설정의 로비로·다시하기, 세션 교체 등. 앱 강제 종료는 여기 오지 않아 end가 없다.
        // 위 정리는 보낼 값(라운드·생존 시간·선택 이력)을 바꾸지 않는다. 정리를 먼저 끝낸다.
        SendBattleEnd("quit");
    }

    private void StopAllUnits()
    {
        if (_gridManager == null) return;
        foreach (var cell in _gridManager.GetOccupiedCells())
            cell.OccupyingUnit?.OnRemoved();
    }

    private void OnApplicationPause(bool pauseStatus)
    {
        int version = ++_applicationPauseVersion;
        if (pauseStatus) _timeScale?.Pause(_applicationPauseOwner);
        else ResumeCombatAfterPauseAsync(version).Forget();
        if (IsEditorPreview) return;
        Player.SetApplicationPaused(pauseStatus);
    }

    private async UniTask ResumeCombatAfterPauseAsync(int version)
    {
        // Keep every scaled combat clock paused through the first resumed frame.
        await UniTask.NextFrame(cancellationToken: this.GetCancellationTokenOnDestroy());
        if (version == _applicationPauseVersion) _timeScale?.Release(_applicationPauseOwner);
    }

    private void OnApplicationQuit()
    {
        if (IsEditorPreview) return;
        // Best effort only; force-kill cannot guarantee delivery.
        Player.UpdateDirtyDataAsync().Forget();
    }
}
