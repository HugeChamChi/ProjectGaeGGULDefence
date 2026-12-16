using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnityEngine;
using VContainer;
using Cysharp.Threading.Tasks;

/// <summary>Sequences endless encounters and forwards tutorial progression to TutorialWaveFlow.</summary>
public class WaveManager : MonoBehaviour
{
    private enum EncounterPhase { Idle, Spawning, Fighting, RewardDelay, AwaitingReward, PresentingPenalty }
    private const int RewardDelayMilliseconds = 1000;

    [Inject] private IObjectResolver _resolver;
    private TutorialWaveFlow _tutorialFlow;
    [Inject] private EndlessRunService _run;
    [Inject] private TimeScaleService _timeScale;
    [Inject] private FieldPauseVisuals _fieldPause;
    [Inject] private EndlessBalanceService _balanceService;
    private EndlessBalanceSnapshot _balanceSnapshot;
    private BossClearPresentation _clearPresentation;

    /// <summary>Uses the scene installer's existing presentation reference, preserving finite/tutorial fallback.</summary>
    public void ConfigureBossClearPresentation(BossClearPresentation presentation)
    {
        _clearPresentation = presentation;
        _tutorialFlow?.Configure(stageData, config, presentation, this.GetCancellationTokenOnDestroy());
    }

    private BossManager _bossManager;
    private GridManager _gridManager;
    private CurrencyManager _currencyManager;
    private GameManager _gameManager;
    private TimerController _timerManager;
    private UIManager _uiManager;
    private ExpManager _expManager;
    private DroneManager _droneManager;
    private readonly EndlessRunLog _log = new EndlessRunLog();

    [SerializeField] private StageData stageData;
    [SerializeField] private GameConfig config;
    [Tooltip("Optional. Unassigned preserves finite/Tutorial play. Linked drafts fail validation.")]
    [SerializeField] private EndlessModeData _endlessMode;
    [SerializeField] private PenaltyRevealFx _penaltyFx;
    private RunPenaltyResult? _pendingPenalty;
    private bool _timerStarted;
    private bool _sealApplied;

    private readonly List<BossEntry> _pendingBosses = new List<BossEntry>();
    private CancellationTokenSource _waveCts;
    private EncounterPhase _phase;
    private int _bossIndex;
    private bool _waveStarted;
    private double _bossFightStartedAt;

    /// <summary>One-based round notification shared by finite and endless HUD.</summary>
    public event Action<int> OnWaveChanged;
    /// <summary>Emitted once after a live encounter's defeat is accepted, before final-result snapshotting.</summary>
    public event Action OnBossDefeated;
    /// <summary>
    /// Emitted after the boss clear presentation with the defeated boss role and its combat seconds
    /// (combat clock from spawn to defeat; choice pauses excluded). Skipped while the time vault ends the run.
    /// </summary>
    public event Action<EndlessBossRole, double> OnBossKillTimed;
    /// <summary>Reward request. The captured completion is safe against duplicate/stale invocations.</summary>
    public event Action<Action> OnTotemSelectionRequested;
    /// <summary>Invalidates scene UI selections whenever this run stops, including faults.</summary>
    public event Action OnRunStopped;
    /// <summary>Zero-based HUD/lesson index from the selected progression owner.</summary>
    public int CurrentWave => _endlessMode == null ? (_tutorialFlow?.CurrentWave ?? 0) : Math.Max(0, _run.CurrentRound - 1);
    /// <summary>Authored finite wave count; zero means no finite endpoint in endless mode.</summary>
    public int TotalWaves => _endlessMode != null ? 0 : (stageData?.waves?.Length ?? 0);
    /// <summary>Selected explicit mode, including invalid drafts that cannot start.</summary>
    public EndlessModeData EndlessMode => _endlessMode;

    /// <summary>Preserves the existing initializer contract.</summary>
    public void Init() { }

    private void Start()
    {
        _bossManager = _resolver.Resolve<BossManager>();
        _gridManager = _resolver.Resolve<GridManager>();
        _currencyManager = _resolver.Resolve<CurrencyManager>();
        _gameManager = _resolver.Resolve<GameManager>();
        _timerManager = _resolver.Resolve<TimerController>();
        _uiManager = _resolver.Resolve<UIManager>();
        _resolver.TryResolve(out _expManager);
        _resolver.TryResolve(out _droneManager);
        _tutorialFlow = _resolver.Resolve<TutorialWaveFlow>();
        _tutorialFlow.Configure(stageData, config, _clearPresentation, this.GetCancellationTokenOnDestroy());
        _tutorialFlow.OnWaveChanged += round => OnWaveChanged?.Invoke(round);
        _tutorialFlow.OnBossDefeated += () => OnBossDefeated?.Invoke();
        _tutorialFlow.OnTotemSelectionRequested += done =>
        {
            if (OnTotemSelectionRequested == null) _run.Fail("TutorialWaveFlow: no totem reward UI is connected.");
            else OnTotemSelectionRequested.Invoke(done);
        };
        _run.OnFailed += HandleRunFailed;
        _run.OnPenaltyReserved += OnPenaltyReserved;
    }

    /// <summary>Entry-point selection of a NORMAL/HARD profile before starting; null selects finite play.</summary>
    public bool TryConfigureMode(EndlessModeData mode)
    {
        if (_run.IsActive || (_gameManager != null && _gameManager.CurrentState != GameManager.GameState.Idle)) return false;
        _endlessMode = mode;
        return true;
    }

    /// <summary>Validates and resets run state before GameManager enters Playing, including delayed tutorial waves.</summary>
    public bool TryPrepareRun(out string error)
    {
        if (_endlessMode == null) return _tutorialFlow.TryPrepareRun(out error);
        if (_endlessMode != null && _endlessMode.RequiresRemoteBalance && _balanceService?.IsRefreshing == true)
        { error = "Balance settings are still loading."; return false; }
        var balance = _endlessMode != null && _endlessMode.RequiresRemoteBalance ? _balanceService?.Current : null;
        if (_endlessMode != null && _endlessMode.RequiresRemoteBalance && balance == null)
        { error = L10n.Get("battle_config_failed"); return false; }
        if (!_run.TryStart(_endlessMode, out error, balance)) return false;
        _balanceSnapshot = balance;
        CancelFlow();
        _waveCts = CancellationTokenSource.CreateLinkedTokenSource(this.GetCancellationTokenOnDestroy());
        _sealApplied = false;
        if (_gridManager != null) foreach (var cell in _gridManager.AllCells()) cell.Model.SetPermanentSeal(false);
        _waveStarted = false;
        _timerStarted = false;
        if (_run.IsEndless)
        {
            _log.BeginRun(_run.RunId, _endlessMode.Key);
            LogBalanceSettings();
        }
        return true;
    }

    /// <summary>Starts the prepared run's first wave once. Tutorials may call this after the first summon.</summary>
    public void StartWave()
    {
        if (_endlessMode == null) { _tutorialFlow.StartWave(); return; }
        if (_waveStarted || !_run.IsActive) return;
        _waveStarted = true;
        SpawnWaveBosses();
    }

    /// <summary>Cancels pending timers/rewards and invalidates callbacks at every run-end boundary.</summary>
    public void StopRun()
    {
        LogRunEnd(_gameManager != null ? _gameManager.CurrentState.ToString() : "Stopped");
        _run?.Stop();
        _balanceSnapshot = null;
        _tutorialFlow?.CancelFlow();
        CancelFlow();
        OnRunStopped?.Invoke();
    }

    private void SpawnWaveBosses()
    {
        if (!_run.IsActive) return;
        _pendingBosses.Clear();
        _pendingBosses.Add(new BossEntry { Data = _run.BossStats.Source });

        _bossIndex = 0;
        OnWaveChanged?.Invoke(_run.CurrentRound);
        if (!_run.IsActive) return;
        if (_pendingBosses.Count == 0)
        {
            if (TryCompleteRound(_run.RunId, _run.CurrentRound)) FinishRound(_run.RunId, _run.CurrentRound);
            return;
        }
        SpawnNextBoss();
    }

    private void SpawnNextBoss()
    {
        _phase = EncounterPhase.Spawning;
        SpawnNextBossAsync(_run.RunId, _run.CurrentRound, _bossIndex, _waveCts.Token).Forget();
    }

    private async UniTaskVoid SpawnNextBossAsync(long runId, int round, int bossIndex, CancellationToken token)
    {
        var gameConfig = config != null ? config : _gameManager.Config;
        if (gameConfig == null) { _run.Fail("WaveManager: GameConfig is missing."); return; }
        if (!_timerStarted)
        {
            _timerManager?.StartTimer(_balanceSnapshot?.StartSeconds ?? gameConfig.countdownSeconds);
            _timerStarted = true;
        }
        _timerManager?.StopTimer();
        double remainingDelay = gameConfig.bossSpawnDelaySeconds;
        _timerManager?.SetVaultIntermission(true);
        while (remainingDelay > 0f)
        {
            _uiManager?.UpdateTimerUI((float)remainingDelay, true);
            if (await UniTask.Yield(PlayerLoopTiming.Update, token).SuppressCancellationThrow()) return;
            remainingDelay -= Time.deltaTime;
        }
        if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.Spawning)) return;
        _timerManager?.SetVaultIntermission(false);
        _phase = EncounterPhase.Fighting;
        BossBase encounterBoss = null;
        Action defeated = () => OnSingleBossDefeated(runId, round, bossIndex,
            encounterBoss != null ? (Vector3?)encounterBoss.transform.position : null);
        if (!_bossManager.TrySpawnSingleBoss(_run.BossStats, defeated, out string error))
        { _run.Fail(error); return; }
        _log.BossSpawned(round, _run.BossStats);

        if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.Fighting)) return;
        _timerManager?.ResumeTimerAfterEncounterSpawn();
        _bossFightStartedAt = _timerManager != null ? _timerManager.ElapsedCombatTime : 0d;
        var mainBoss = _bossManager.CurrentBoss;
        encounterBoss = mainBoss;
        foreach (var cell in _gridManager.GetOccupiedCells())
        {
            if (!_run.Matches(runId, round)) return;
            // The summon continuation owns the first OnPlaced after its arrival effect.
            if (cell.OccupyingUnit == null || !cell.OccupyingUnit.gameObject.activeInHierarchy) continue;
            cell.OccupyingUnit.OnRemoved();
            cell.OccupyingUnit.OnPlaced(_currencyManager, mainBoss, cell);
        }
    }

    private void OnSingleBossDefeated(long runId, int round, int bossIndex, Vector3? bossPosition)
    {
        if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.Fighting)) return;
        _phase = EncounterPhase.RewardDelay;
        double fightSeconds = _timerManager != null ? Math.Max(0d, _timerManager.ElapsedCombatTime - _bossFightStartedAt) : 0d;
        _timerManager?.StopTimer();
        var gameConfig = config != null ? config : _gameManager.Config;

        if (gameConfig == null)
        { _run.Fail("WaveManager: GameConfig is missing at boss defeat."); return; }
        EndlessBossRole role;
        float bonusSeconds;
        if (_balanceSnapshot != null)
        {
            role = _run.BossStats.Role;
            bonusSeconds = role == EndlessBossRole.Hard ? _balanceSnapshot.HardSeconds : _balanceSnapshot.BreatherSeconds;
        }
        else if (!gameConfig.TryGetBossKillBonusSeconds(_run.IsEndless ? _endlessMode : null, round,
            out role, out bonusSeconds, out string rewardError))
        { _run.Fail("WaveManager: " + rewardError); return; }

        OnBossDefeated?.Invoke();
        if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.RewardDelay)) return;
        if (_run.IsEndless) _log.BossDefeated(round, CurrentLevel, _run.AttackMultiplier, _run.AttackFrequencyMultiplier);
        // Reserve at combat completion, activate after the reward when entering the next round.
        if (bossIndex == _pendingBosses.Count - 1 && !TryCompleteRound(runId, round)) return;
        WaitAndShowRewardAsync(runId, round, bossIndex, bossPosition, gameConfig, role, bonusSeconds, fightSeconds, _waveCts.Token).Forget();
    }

    private async UniTaskVoid WaitAndShowRewardAsync(long runId, int round, int bossIndex, Vector3? bossPosition, GameConfig gameConfig, EndlessBossRole role, float bonusSeconds, double fightSeconds, CancellationToken token)
    {
        if (_timerManager?.TimeVaultActive == true)
        {
            if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.RewardDelay)) return;
            _phase = EncounterPhase.AwaitingReward;
            OnRewardDone(runId, round, bossIndex);
            return;
        }
        try
        {
            // Finish an already open choice; don't cover it with the clear presentation.
            while (_gameManager.CurrentState == GameManager.GameState.LevelUp || _fieldPause.AttacksHeld)
                await UniTask.Yield(PlayerLoopTiming.Update, token);
            if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.RewardDelay)) return;
            _fieldPause.HoldAttacks(this);
            try
            {
                // 2026-11-14 user decision: a kill resets the countdown to the start time (60 s) instead of adding
                // the role bonus, and the timer absorption and clear notice presentation are no longer played.
                float before = _timerManager != null ? _timerManager.RemainingTime : 0f;
                float resetSeconds = _balanceSnapshot?.StartSeconds ?? gameConfig.countdownSeconds;
                _timerManager?.ResetBossKillTime(resetSeconds);
                if (EndlessRunLog.Enabled && _run.IsEndless && OwnsEncounter(runId, round, bossIndex, EncounterPhase.RewardDelay))
                    Debug.Log($"[EndlessBalance] run={_log.RunLabel} service_run={runId} round={round} role={role} " +
                        $"reset={resetSeconds} timer_before={before:R} timer_after={_timerManager?.RemainingTime:R}");
            }
            finally { _fieldPause.Exit(this, _run.IsActive && !_gameManager.IsFinished); }
            if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.RewardDelay)) return;
            OnBossKillTimed?.Invoke(role, fightSeconds);
            _expManager?.FlushPendingLevelUp();
            while (_gameManager.CurrentState == GameManager.GameState.LevelUp || _fieldPause.AttacksHeld)
                await UniTask.Yield(PlayerLoopTiming.Update, token);
        }
        catch (OperationCanceledException) { return; }
        // Match the authored delay without float accumulation adding a whole frame.
        // Timed skills can charge in this gap, so the extra frame changes later hit order.
        double rewardRemaining = RewardDelayMilliseconds / 1000d;
        while (rewardRemaining > 0d)
        {
            if (await UniTask.Yield(PlayerLoopTiming.Update, token).SuppressCancellationThrow()) return;
            rewardRemaining -= Time.deltaTime;
        }
        if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.RewardDelay)) return;
        while (_gameManager.CurrentState == GameManager.GameState.LevelUp || _fieldPause.AttacksHeld)
            if (await UniTask.Yield(PlayerLoopTiming.Update, token).SuppressCancellationThrow()) return;
        if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.RewardDelay)) return;
        _phase = EncounterPhase.AwaitingReward;
        if (_timerManager?.TimeVaultActive == true || !GrantsTotemReward(round, bossIndex))
        {
            OnRewardDone(runId, round, bossIndex);
            return;
        }
        if (OnTotemSelectionRequested == null)
        { _run.Fail("WaveManager: no totem reward UI is connected."); return; }
        OnTotemSelectionRequested.Invoke(() => OnRewardDone(runId, round, bossIndex));
    }

    /// <summary>어려운 보스 구간 완료 시 한 번만 토템을 지급한다. 일반 구간도 패널티/다음 웨이브 처리는 유지한다.</summary>
    public bool GrantsTotemReward(int round, int bossIndex)
    {
        if (_endlessMode == null) return _tutorialFlow != null && _tutorialFlow.GrantsTotemReward(round, bossIndex);
        if (round < 1 || bossIndex != _pendingBosses.Count - 1) return false;
        if (_endlessMode != null)
        {
            int position = (round - 1) % _endlessMode.CycleLength + 1;
            foreach (var slot in _endlessMode.Slots)
                if (slot.Position == position) return slot.Role == EndlessBossRole.Hard;
            return false;
        }
        return false;
    }

    private void OnRewardDone(long runId, int round, int bossIndex)
    {
        if (!OwnsEncounter(runId, round, bossIndex, EncounterPhase.AwaitingReward)) return;
        if (_timerManager?.TimeVaultActive == true) _run.SkipPendingPenalty();
        if (_run.AwaitingPenaltyChoice)
        {
            _phase = EncounterPhase.PresentingPenalty;
            PresentPenaltyAsync(runId, round, bossIndex, _waveCts.Token).Forget();
            return;
        }
        ContinueAfterReward(runId, round);
    }

    private void ContinueAfterReward(long runId, int round)
    {
        _phase = EncounterPhase.Idle;
        _bossIndex++;
        if (_bossIndex < _pendingBosses.Count) SpawnNextBoss();
        else FinishRound(runId, round);
    }

    private void OnPenaltyReserved(RunPenaltyResult result)
    {
        if (_run.IsActive && result.RunId == _run.RunId) _pendingPenalty = result;
    }

    private async UniTaskVoid PresentPenaltyAsync(long runId, int round, int bossIndex, CancellationToken token)
    {
        _timeScale.Pause(this);
        _fieldPause.HoldAttacks(this);
        _fieldPause.Enter(this);
        try
        {
            var choiceUI=GetComponent<PenaltyChoiceUI>();
            if(choiceUI==null)choiceUI=gameObject.AddComponent<PenaltyChoiceUI>();
            var chosen=await choiceUI.ChooseAsync(_run.PenaltyChoices,token);
            if(!OwnsEncounter(runId,round,bossIndex,EncounterPhase.PresentingPenalty) || !_run.TryChoosePenalty(runId,round,chosen.Key)) return;
            if (!_pendingPenalty.HasValue || !_run.Matches(runId, round)) return;
            var result=_pendingPenalty.Value;_pendingPenalty=null;
            if(_penaltyFx!=null)
            {
                _penaltyFx.gameObject.SetActive(true);
                _penaltyFx.SetRollCandidates(_endlessMode.PenaltyPool.Entries.Where(entry => entry.Enabled).Select(entry => entry.Penalty.DisplayName).ToArray());
                await _penaltyFx.PlayAsync(chosen,result.StackCount,token);
            }
        }
        catch(OperationCanceledException) { return; }
        finally
        {
            if(_penaltyFx!=null)_penaltyFx.gameObject.SetActive(false);
            _fieldPause.Exit(this,_run.IsActive && !_gameManager.IsFinished);
            _timeScale.Release(this);
        }
        if(OwnsEncounter(runId,round,bossIndex,EncounterPhase.PresentingPenalty)) ContinueAfterReward(runId,round);
    }

    private bool TryCompleteRound(long runId, int round)
    {
        if (!_run.TryCompleteRound(runId, round)) return false;
        _droneManager?.SettleWaveFoodDividend(runId, round);
        return true;
    }

    private void FinishRound(long runId, int round)
    {
        if (!_run.Matches(runId, round)) return;
        if (_run.TryAdvanceRound(runId, round))
        {
            if (_run.HasPermanentSeal && !_sealApplied)
            {
                var cells = new List<GridCell>(_gridManager.AllCells());
                if(cells.Count>0) cells[UnityEngine.Random.Range(0,cells.Count)].Model.SetPermanentSeal(true);
                _sealApplied=true;
            }
            SpawnWaveBosses();
        }
    }

    private bool OwnsEncounter(long runId, int round, int bossIndex, EncounterPhase phase)
        => _run.Matches(runId, round) && _bossIndex == bossIndex && _phase == phase;

    private void HandleRunFailed(string error)
    {
        _tutorialFlow?.CancelFlow();
        LogRunEnd("Faulted: " + error);
        CancelFlow();
    }

    private void LogBalanceSettings()
    {
        var gameConfig = config != null ? config : _gameManager?.Config;
        if (!EndlessRunLog.Enabled || gameConfig == null || _endlessMode == null) return;
        var growth = _endlessMode.Growth;
        float start = _balanceSnapshot?.StartSeconds ?? gameConfig.countdownSeconds;
        float breather = _balanceSnapshot?.BreatherSeconds ?? gameConfig.BreatherBossKillBonusSeconds;
        float hard = _balanceSnapshot?.HardSeconds ?? gameConfig.HardBossKillBonusSeconds;
        double hp = _balanceSnapshot?.HpGrowthPercent ?? growth.HpPercentPerStep;
        string snapshot = FormattableString.Invariant($"balance_version={_balanceSnapshot?.BalanceVersion};config={gameConfig.name};mode={_endlessMode.Key};start={start:R};finite={gameConfig.BossKillBonusSeconds:R};breather={breather:R};hard={hard:R};cycle={_endlessMode.CycleLength};selection={_endlessMode.BossSelection};hp_pct={hp:R}");
        var roleProgression = _run.BossProgression;
        if (roleProgression.HasValue) snapshot += ";" + roleProgression.Value;
        foreach (var slot in _endlessMode.Slots)
            snapshot += FormattableString.Invariant($";slot={slot.Position}:{slot.Role}:{slot.BossKey}");
        Debug.Log($"[EndlessBalance] run={_log.RunLabel} service_run={_run.RunId} version={Application.version} " +
            $"build={Application.buildGUID} mode={_endlessMode.Key} policy={(_balanceSnapshot != null ? "backend" : "SO")} balance_version={_balanceSnapshot?.BalanceVersion} balance_hash={_balanceSnapshot?.ContentHash} config={gameConfig.name} " +
            $"source={(config != null ? "WaveManager.config" : "GameManager.Config")} " +
            $"config_hash={Hash128.Compute(snapshot)} snapshot={snapshot} " +
            $"start_seconds={start} breather_bonus={breather} " +
            $"hard_bonus={hard} first_growth={roleProgression?.FirstGrowthRound ?? growth.FirstGrowthRound} " +
            $"growth_interval={roleProgression?.IntervalRounds ?? growth.IntervalRounds} hp_growth_pct={hp} " +
            $"growth_finalized={roleProgression?.GrowthRateFinalized}");
    }

    private int CurrentLevel => _expManager != null ? _expManager.CurrentLevel : 0;

    // Tuning log only; records before EndlessRunService.Stop resets run modifiers.
    private void LogRunEnd(string result)
        => _log.EndRun(result, CurrentLevel, _run?.AttackMultiplier ?? 1d, _run?.AttackFrequencyMultiplier ?? 1d);

    private void CancelFlow()
    {
        _timerManager?.SetVaultIntermission(false);
        _fieldPause?.Exit(this, false);
        var cts = _waveCts;
        _waveCts = null;
        if (cts != null) { cts.Cancel(); cts.Dispose(); }
        _phase = EncounterPhase.Idle;
        _pendingPenalty = null;
        _timeScale?.Release(this);
    }

    private void OnDestroy()
    {
        if (_run != null) _run.OnFailed -= HandleRunFailed;
        if (_run != null) _run.OnPenaltyReserved -= OnPenaltyReserved;
        StopRun();
    }
}
