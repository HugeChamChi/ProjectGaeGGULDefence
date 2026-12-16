using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>A direct-fire unit that restores time after charging with its own basic attacks.</summary>
public sealed class Disigman : UnitBase
{
    [SerializeField] private Transform _muzzle;
    private UnitDependencies _dependencies;
    private int _chargedAttacks;
    private int _acceptedCasts;
    private bool _repeatQueued;
    private BossBase _recoveryShotTarget;
    public bool RecoveryShotReady => _recoveryShotTarget != null && !_recoveryShotTarget.IsDead;
    private void ClearLockedRecoveryShot() { if (LevelStat(UnitBonusStat.RecoveryNextBasicPercent) <= 0f) ClearRecoveryShot(); }
    private void ClearRecoveryShot()
    {
        if (_recoveryShotTarget != null) _recoveryShotTarget.OnDeath -= ClearRecoveryShot;
        _recoveryShotTarget = null;
    }
    public float ConsumeRecoveryShot(BossBase target)
    {
        bool ready = RecoveryShotReady && ReferenceEquals(target, _recoveryShotTarget);
        ClearRecoveryShot();
        return ready ? 1f + LevelStat(UnitBonusStat.RecoveryNextBasicPercent) : 1f;
    }
    private void OnDisable() => ClearRecoveryShot();

    /// <summary>Gun-tip transform; it follows the Spine gun bone, so the railgun charge can stay on it.</summary>
    public Transform Muzzle => _muzzle;
    /// <summary>Single authored muzzle follows the gun bone and the body's cell facing.</summary>
    public override Vector3 ProjectileOrigin => _muzzle != null ? _muzzle.position : base.ProjectileOrigin;

    /// <summary>Current tier's authored attack requirement, clamped to at least one.</summary>
    public int RequiredAttacks => Mathf.Max(1, unitData?.Disigman != null
        ? unitData.Disigman.GetAttacksToCharge(currentTier) - Mathf.RoundToInt(LevelStat(UnitBonusStat.ChargeAttackReductionFlat)) : 1);
    /// <summary>Current charge; movement preserves it and a new instance starts empty.</summary>
    public int ChargedAttacks => Mathf.Min(_chargedAttacks, RequiredAttacks);
    /// <summary>Seconds restored immediately on the next accepted cast.</summary>
    public float SecondsRecovered => unitData?.Disigman != null
        ? Mathf.Max(0f, unitData.Disigman.GetSecondsRecovered(currentTier)) * (1f + LevelStat(UnitBonusStat.TimeRecoveryPercent)) : 0f;
    /// <inheritdoc />
    public override bool UsesTimedSkillCharge => false;
    /// <inheritdoc />
    public override bool HasSkillCooldownGauge => CanUseSkill && unitData?.Disigman != null;
    /// <inheritdoc />
    public override float SkillGaugeProgress => ChargedAttacks / (float)RequiredAttacks;
    /// <inheritdoc />
    public override bool IsSkillChargeReady(float elapsed, float interval) =>
        unitData?.Disigman != null && ChargedAttacks >= RequiredAttacks;

    /// <inheritdoc />
    protected override void OnInitialized(UnitDependencies dependencies)
    {
        _dependencies = dependencies;
        OnLevelChanged += ClearLockedRecoveryShot;
        _chargedAttacks = 0;
        _acceptedCasts = 0;
        _repeatQueued = false;
        Subscribe();
    }

    private void Subscribe()
    {
        if (Combat == null) return;
        Combat.OnBasicAttackStarted -= Charge;
        Combat.OnBasicAttackStarted += Charge;
    }

    // The publisher is our own component and has exactly the same lifetime.
    // Keep the subscription across moves so their immediate first attack is counted too.
    private bool CanAct => isActiveAndEnabled && currentCell != null && !IsStunned && !IsCellSealed
        && !currentCell.Model.IsAttackDisabled && !currentCell.Model.TotemAttackDisabled
        && Combat != null && !Combat.AttacksHeld;

    private void Charge(BasicAttackReplay attack)
    {
        // Drone, shadow and bonus attacks must never charge this unit.
        if (!CanAct || unitData?.Disigman == null || attack == null
            || !ReferenceEquals(attack, Combat.CurrentBasicAttack)) return;
        _chargedAttacks = Mathf.Min(RequiredAttacks, _chargedAttacks + 1);
    }

    /// <summary>Accept one fully charged cast and restore time before its visual/projectile starts.</summary>
    public bool TryCast()
    {
        var target = _dependencies?.BossManager?.CurrentBoss ?? Boss;
        if (!CanUseSkill || !CanAct || !IsSkillChargeReady(0f, 0f)
            || target == null || target.IsDead || _dependencies?.Timer == null) return false;
        _chargedAttacks = 0;
        // Commit immediately. The scene presentation follows the skill's actual impact and shard arrival.
        _dependencies.Timer.AddTimeFromDisigman(SecondsRecovered, this, target);
        ClearRecoveryShot();
        if (LevelStat(UnitBonusStat.RecoveryNextBasicPercent) > 0f)
        { _recoveryShotTarget = target; target.OnDeath += ClearRecoveryShot; }
        QueueLevelRepeat();
        return true;
    }

    /// <summary>
    /// Level milestone SkillRepeatEvery: every Nth normal cast refills the charge so the same skill (shot, time
    /// recovery and presentation) runs once more right after. The repeat itself does not count toward the cycle.
    /// </summary>
    private void QueueLevelRepeat()
    {
        if (_repeatQueued) { _repeatQueued = false; return; }
        _acceptedCasts++;
        int every = Mathf.RoundToInt(LevelStat(UnitBonusStat.SkillRepeatEvery));
        if (every <= 0 || _acceptedCasts % every != 0) return;
        _repeatQueued = true;
        RefillForRepeatAsync(this.GetCancellationTokenOnDestroy()).Forget();
    }

    /// <summary>Gap between the cast and its level repeat so the two shots read as two (scaled time, so pauses hold it).</summary>
    private const float RepeatGapSeconds = 0.4f;

    private async Cysharp.Threading.Tasks.UniTaskVoid RefillForRepeatAsync(System.Threading.CancellationToken token)
    {
        if (await Cysharp.Threading.Tasks.UniTask.Delay(System.TimeSpan.FromSeconds(RepeatGapSeconds), cancellationToken: token)
            .SuppressCancellationThrow()) return;
        if (_repeatQueued) _chargedAttacks = RequiredAttacks;
    }
}
