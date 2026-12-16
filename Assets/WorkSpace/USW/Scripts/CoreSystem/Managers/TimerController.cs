// ════════════════════════════════════════════════════════
// TimerController — InGameSingleton 교체
// ════════════════════════════════════════════════════════
using UnityEngine;
using System;
using VContainer;
using Cysharp.Threading.Tasks;

[DefaultExecutionOrder(-100)]
public class TimerController : MonoBehaviour
{ 
    [VContainer.Inject] private FieldPauseVisuals _fieldPause;
    [VContainer.Inject] private AudioManager _audioManager;
    [VContainer.Inject] private IOverdriveEffectReader _overdrive;
    [VContainer.Inject] private LevelUpRunState _selections;
    [VContainer.Inject] private GameManager _game;
    [VContainer.Inject] private GridManager _grid;
    [VContainer.Inject] private VContainer.IObjectResolver _resolver;
    private readonly System.Collections.Generic.HashSet<UnitBase> _vaultUnits = new();
    private bool _vaultUsed;
    private bool _vaultIntermission;
    private double _vaultRemaining;
    private double _vaultElapsed;
    private bool _applicationPaused, _skipResumeFrame;
    private bool _advancingFrame, _spendingTime;
    private int _expiryVersion;
    private int _encounterResumeFrame = -1;
    /// <summary>런 1회 마지막 유예가 진행 중인지 여부.</summary>
    public bool TimeVaultActive { get; private set; }
    /// <summary>제물의 실제 지출을 +30초 지급과 별도로 표시한다.</summary>
    public event Action<float> OnSacrificePaid;
    /// <summary>비상 전력 시작/종료 시 UI와 공속 효과을 동기화한다.</summary>
    public event Action<bool> OnTimeVaultChanged;
    public void Init()
    {
        
    }

    public event Action        OnTimeUp;
    public event Action<float> OnTimerTick;
    /// <summary>Actual added seconds, after the authoritative countdown has been updated.</summary>
    public event Action<float> OnTimeAdded;
    /// <summary>실제 유닛 시간 변경. 향후 카드 소비 원천도 같은 반응 경로를 사용한다.</summary>
    public event Action<UnitBase, BossBase, double, bool> OnGlitch;
    /// <summary>OnTimeAdded와 같은 순간, 출처와 (있으면) 그 시간을 만든 월드 위치를 함께 — 표시 연출 선택용.</summary>
    public event Action<float, TimeAddSource, Vector3?> OnTimeAddedFrom;

    private readonly CombatCountdown _countdown = new CombatCountdown();
    /// <summary>보스의 도래 효과를 시간초과 전에 처리할 전투 시간 이벤트.</summary>
    public event Action<double> OnCombatTimeAdvanced;
    /// <summary>기존 UI용 남은 시간.</summary>
    public float RemainingTime => (float)(TimeVaultActive ? _vaultRemaining : _countdown.Remaining);
    /// <summary>디버프가 사용하는 실제 누적 전투 시간.</summary>
    public double ElapsedCombatTime => _countdown.Elapsed + _vaultElapsed;
    private void Awake()
    {
        _countdown.OnAdvanced += elapsed =>
        {
            OnCombatTimeAdvanced?.Invoke(elapsed);
            OnTimerTick?.Invoke(RemainingTime);
        };
        _countdown.OnTimeUp += HandleCountdownExpired;
        UnitBase.OnAnyUnitChanged += RefreshVaultAttackSpeed;
    }

    private void Update()
    {
        if (_applicationPaused) return;
        if (_skipResumeFrame) { _skipResumeFrame = false; return; }
        if (TimeVaultActive)
        {
            if (_game?.IsFinished == true) { CancelTimeVault(); return; }
            if (!_vaultIntermission && _encounterResumeFrame != Time.frameCount && _fieldPause?.AttacksHeld != true)
            {
                _advancingFrame = true;
                try { AdvanceTimeVault(Time.deltaTime); }
                finally { _advancingFrame = false; }
            }
            return;
        }
        if (_fieldPause?.AttacksHeld == true) return;
        // WaveManager re-registers the encounter's units in this frame. Like their
        // combat clock, do not charge time that preceded this encounter's placement.
        if (_encounterResumeFrame == Time.frameCount) return;
        _advancingFrame = true;
        try { _countdown.Advance(Time.deltaTime, 1d + (_overdrive?.ExtraTimeDrainRatio ?? 0f)); }
        finally { _advancingFrame = false; }
    }

    public void StartTimer(float seconds)
    {
        _expiryVersion++;
        CancelTimeVault();
        _vaultUsed = false;
        _vaultIntermission = false;
        _vaultElapsed = 0;
        _countdown.Start(seconds);
        OnTimerTick?.Invoke(RemainingTime);
    }

    public void StopTimer() { if (!TimeVaultActive) _expiryVersion++; _countdown.Stop(); }
    /// <summary>다음 보스 등장 전의 대기에서만 유예 시계를 정지한다.</summary>
    public void SetVaultIntermission(bool paused)
    {
        if (TimeVaultActive && _vaultIntermission && !paused)
            _encounterResumeFrame = Time.frameCount;
        _vaultIntermission = paused;
    }

    private void OnApplicationPause(bool paused)
    {
        _applicationPaused = paused;
        if (!paused) _skipResumeFrame = true;
    }

    private void HandleCountdownExpired()
    {
        if (_advancingFrame && !_spendingTime)
        {
            ResolveFrameExpiryAsync(false, ++_expiryVersion).Forget();
            return;
        }
        CompleteCountdownExpiry();
    }

    private void CompleteCountdownExpiry()
    {
        if (!_vaultUsed && (_overdrive?.TimeVaultSeconds ?? 0f) > 0f && _game?.IsFinished != true)
        {
            _vaultUsed = true;
            TimeVaultActive = true;
            _vaultRemaining = _overdrive.TimeVaultSeconds;
            RefreshVaultAttackSpeed();
            OnTimeVaultChanged?.Invoke(true);
            OnTimerTick?.Invoke(RemainingTime);
            return;
        }
        OnTimeUp?.Invoke();
    }

    // Timer Update precedes unit/projectile Update. Give all due damage in this frame
    // the same last-hit priority already granted to OnCombatTimeAdvanced damage.
    private async UniTask ResolveFrameExpiryAsync(bool vault, int version)
    {
        bool cancelled = await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate, this.GetCancellationTokenOnDestroy()).SuppressCancellationThrow();
        if (cancelled || version != _expiryVersion || _game?.IsFinished == true) return;
        if (vault)
        {
            if (!TimeVaultActive || _vaultRemaining > 0) return;
            CancelTimeVault();
            OnTimeUp?.Invoke();
        }
        else if (_countdown.Remaining > 0) _countdown.Resume();
        else CompleteCountdownExpiry();
    }

    /// <summary>유예는 공격과 같은 전투 시계를 쓰며 일반 회복/시간 지출과 분리한다.</summary>
    public void AdvanceTimeVault(double delta)
    {
        if (delta < 0 || double.IsNaN(delta) || double.IsInfinity(delta)) throw new ArgumentOutOfRangeException(nameof(delta));
        if (!TimeVaultActive || _vaultIntermission || _applicationPaused) return;
        double step = Math.Min(delta, _vaultRemaining);
        _vaultRemaining -= step;
        _vaultElapsed += step;
        OnCombatTimeAdvanced?.Invoke(ElapsedCombatTime);
        // A due damage tick can end the run and cancel the vault.
        if (!TimeVaultActive) return;
        OnTimerTick?.Invoke(RemainingTime);
        if (_vaultRemaining > 0) return;
        if (_advancingFrame)
        {
            ResolveFrameExpiryAsync(true, ++_expiryVersion).Forget();
            return;
        }
        CancelTimeVault();
        OnTimeUp?.Invoke();
    }

    /// <summary>런 종료 시 유예와 공속 효과을 정리한다. 사용 횟수는 새 런에서만 복구한다.</summary>
    public void CancelTimeVault()
    {
        if (!TimeVaultActive) return;
        _expiryVersion++;
        TimeVaultActive = false;
        _vaultRemaining = 0;
        RefreshVaultAttackSpeed();
        OnTimeVaultChanged?.Invoke(false);
    }

    private void RefreshVaultAttackSpeed()
    {
        if (!TimeVaultActive)
        {
            foreach (var unit in new System.Collections.Generic.List<UnitBase>(_vaultUnits))
                if (unit != null) unit.SetTimeVaultAttackSpeed(false);
            _vaultUnits.Clear();
            return;
        }
        if (_grid == null) return;
        foreach (var cell in _grid.GetOccupiedCells())
        {
            var unit = cell.OccupyingUnit;
            if (unit == null) continue;
            _vaultUnits.Add(unit);
            unit.SetTimeVaultAttackSpeed(true);
        }
    }

    /// <summary>과열 압축은 일반 잔고에서만 비살상으로 지불한다.</summary>
    public bool TryPayOverheat(float seconds, UnitBase actor, BossBase target, Action commit = null)
    {
        if (TimeVaultActive || !CanSurviveTimeCost(seconds) || _game?.IsFinished == true) return false;
        SpendCountdown(seconds, paid => { commit?.Invoke(); PublishGlitch(actor, target, -paid, false); });
        OnTimerTick?.Invoke(RemainingTime);
        return true;
    }
    /// <summary>표시용 float 반올림 없이, 비용 지불 후 양수 잔고가 남는지 조회한다.</summary>
    public bool CanSurviveTimeCost(float seconds) => seconds > 0f && !float.IsInfinity(seconds)
        && !TimeVaultActive && _countdown.Remaining > seconds;

    /// <summary>합성 비용을 즉시 지불한다. 0초면 결과 생성 없이 종결하며 실제 지출만 글리치로 발행한다.</summary>
    public bool SpendTimeFromMerge(float seconds, UnitBase result, BossBase target)
    {
        if (TimeVaultActive) return false;
        if (!(seconds > 0f) || float.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        double actual = SpendCountdown(seconds, paid => PublishGlitch(result, target, -paid, false));
        OnTimerTick?.Invoke(RemainingTime);
        return actual > 0 && _countdown.Remaining > 0;
    }
    public void ResumeTimer() 
    {
        if (_fieldPause?.AttacksHeld == true) return;
        _countdown.Resume();
    }

    /// <summary>Resume the normal countdown after encounter placement without charging the placement frame.</summary>
    public void ResumeTimerAfterEncounterSpawn()
    {
        bool wasRunning = _countdown.IsRunning;
        ResumeTimer();
        if (!wasRunning && _countdown.IsRunning) _encounterResumeFrame = Time.frameCount;
    }

    /// <summary>남은 시간을 바로 늘린다. source·origin은 표시 연출 선택에만 쓰인다 (기본 = 보스 처치 합체 연출).</summary>
    public void AddTime(float seconds, TimeAddSource source = TimeAddSource.Default, Vector3? origin = null)
        => AddTimeCore(seconds, source, origin, null, null);

    /// <summary>차트에서 정한 실제 보스 처치 보너스를 지급한 뒤 제물을 정산한다.</summary>
    public void AddBossKillTime(float seconds)
        => AddTimeCore(seconds, TimeAddSource.Default, null, null, null, true);

    /// <summary>
    /// 무한모드 보스 처치: 남은 시간을 더하지 않고 <paramref name="seconds"/>로 맞춘 뒤 제물을 정산한다 (2026-11-14 사용자 결정, 60초 초기화).
    /// 남은 시간이 더 많아도 줄인다. 시간 추가 이벤트를 내지 않으므로 보스 처치 합체 연출과 정산음은 나오지 않는다.
    /// </summary>
    public void ResetBossKillTime(float seconds)
    {
        if (TimeVaultActive || _game?.IsFinished == true || seconds <= 0f) return;
        _countdown.SetRemaining(seconds);
        OnTimerTick?.Invoke(RemainingTime);
        Debug.Log($"[TimerController] 보스 처치 초기화 → 남은 시간: {RemainingTime:F1}초");
        PayBossKillSacrifice();
    }

    /// <summary>디시그망 실제 회복을 원인 유닛과 원래 보스에 귀속한다. 0초 회복은 글리치가 아니다.</summary>
    public void AddTimeFromDisigman(float seconds, Disigman actor, BossBase target)
    {
        if (actor == null || target == null || target.IsDead || _countdown.Remaining <= 0) return;
        AddTimeCore(seconds, TimeAddSource.Hack, actor.transform.position, actor, target);
    }

    private void AddTimeCore(float seconds, TimeAddSource source, Vector3? origin, Disigman actor, BossBase target, bool bossKill = false)
    {
        if (TimeVaultActive || _game?.IsFinished == true) return;
        double before = _countdown.Remaining;
        _countdown.AddTime(seconds);
        double actual = _countdown.Remaining - before;
        if (actor != null && actual > 0) PublishGlitch(actor, target, actual, true);
        OnTimerTick?.Invoke(RemainingTime);
        Debug.Log($"[TimerController] +{seconds}초 추가({source}) → 남은 시간: {RemainingTime:F1}초");
        if (seconds <= 0f) return;
        if (source == TimeAddSource.Default) _audioManager?.PlayCue(GameAudioCue.BossTimeSettlement);
        OnTimeAdded?.Invoke(seconds);
        OnTimeAddedFrom?.Invoke(seconds, source, origin);
        // Commit +30 first, then pay -10 as a distinct source/display event.
        if (bossKill) PayBossKillSacrifice();
    }

    private void PayBossKillSacrifice()
    {
        if ((_overdrive?.SacrificeCostSeconds ?? 0f) > 0f)
        {
            float cost = _overdrive.SacrificeCostSeconds;
            SpendCountdown(cost, paid =>
            {
                if (paid == cost) _selections?.RecordSacrifice();
                PublishGlitch(null, null, -paid, false);
                OnSacrificePaid?.Invoke((float)paid);
                if (_resolver != null && _resolver.TryResolve<CenterToast>(out var toast))
                    toast.Show(L10n.GetFormatted("battle_offering_paid", paid));
            });
            OnTimerTick?.Invoke(RemainingTime);
        }
    }

    private void PublishGlitch(UnitBase actor, BossBase target, double seconds, bool recovery)
    {
        if (OnGlitch == null) return;
        foreach (Action<UnitBase, BossBase, double, bool> handler in OnGlitch.GetInvocationList())
            try { handler(actor, target, seconds, recovery); }
            catch (Exception error) { Debug.LogException(error); }
    }

    private double SpendCountdown(double seconds, Action<double> committed)
    {
        bool previous = _spendingTime;
        _spendingTime = true;
        try { return _countdown.Spend(seconds, committed); }
        finally { _spendingTime = previous; }
    }

    private void OnDestroy()
    {
        UnitBase.OnAnyUnitChanged -= RefreshVaultAttackSpeed;
        CancelTimeVault();
    }
}
