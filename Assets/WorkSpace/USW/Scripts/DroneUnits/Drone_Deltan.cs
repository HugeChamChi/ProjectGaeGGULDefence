using UnityEngine;

/// <summary>소유 드론의 일반공격으로 마나를 충전하고 완충 시 해킹 스택을 생산한다.</summary>
public class Drone_Deltan : HackingDroneSpawner
{
    private int _attackCount;
    private long _levelBasicAttacks;
    public float LevelBasicDamageCoefficient => LevelStat(UnitBonusStat.HackingBasicDamagePerStack)
        * (_droneManager?.Hacking.Ledger.Available ?? 0);
    /// <summary>Only original drone attacks advance this counter; extra projectiles do not charge mana.</summary>
    public int CompleteLevelBasicAttack()
    {
        _levelBasicAttacks++;
        // Count and period come from the level table; both keep the highest unlocked level's value (not summed).
        int count = Mathf.RoundToInt(LevelStat(UnitBonusStat.ExtraProjectileCount));
        if (count <= 0) return 0;
        int every = Mathf.Max(1, Mathf.RoundToInt(LevelStat(UnitBonusStat.ExtraProjectileEvery)));
        return _levelBasicAttacks % every == 0 ? count : 0;
    }
    private float _productionRemainder;
    private double _postHackingRemaining;
    private bool _postHackingExpiryPending;
    public override float LevelAttackSpeedBonus => _postHackingRemaining > 0f ? LevelStat(UnitBonusStat.HackingPostSpeedPercent) : 0f;
    // Preserve the original buff policy: stun/attack hold freeze it, seal/attack disable do not.
    private bool CanAdvancePostHacking => currentCell != null && !IsStunned && Combat?.AttacksHeld != true;
    /// <inheritdoc />
    protected override double NextTimedStateEventIn => _postHackingExpiryPending ? 0
        : CanAdvancePostHacking && _postHackingRemaining > 0 ? _postHackingRemaining : double.PositiveInfinity;
    /// <inheritdoc />
    protected override void AdvanceTimedState(double seconds)
    {
        if (!CanAdvancePostHacking || _postHackingRemaining <= 0) return;
        _postHackingRemaining = System.Math.Max(0, _postHackingRemaining - seconds);
        if (_postHackingRemaining <= DroneCombatClock.BoundaryTolerance)
        {
            _postHackingRemaining = 0;
            _postHackingExpiryPending = true;
        }
    }
    /// <inheritdoc />
    protected override bool ProcessTimedStateEvent()
    {
        if (!_postHackingExpiryPending) return false;
        _postHackingExpiryPending = false;
        return true;
    }
    public int LevelProductionBonus => Mathf.RoundToInt(LevelStat(GrowthTier switch { Tier.Normal => UnitBonusStat.HackingProducedNormal, Tier.Rare => UnitBonusStat.HackingProducedRare, Tier.Epic => UnitBonusStat.HackingProducedEpic, _ => UnitBonusStat.HackingProducedLegend }));
    /// <summary>마나 카드까지 반영한 필요 공격 횟수.</summary>
    public int RequiredAttacks
    {
        get
        {
            int baseline = Mathf.Max(1, unitData?.Hacking != null ? unitData.Hacking.GetAttacksToCharge(currentTier) : 1);
            var effects = DroneEffects;
            if (effects?.HackingCompressionRequiredAttacks > 0) baseline = effects.HackingCompressionRequiredAttacks;
            int selected = effects?.HasManaRequirementReduction != true ? baseline : baseline - Mathf.Max(1, Mathf.RoundToInt(baseline * effects.ManaRequirementReduction));
            return Mathf.Max(1, selected - Mathf.RoundToInt(LevelStat(UnitBonusStat.ChargeAttackReductionFlat)));
        }
    }
    /// <summary>현재 모은 유효 일반공격 수.</summary>
    public int ChargedAttacks => Mathf.Min(_attackCount, RequiredAttacks);
    /// <summary>선택지와 이월 소수량을 포함한 다음 시전의 생산량. 조회는 상태를 바꾸지 않는다.</summary>
    public int NextProduction => Mathf.FloorToInt(ExactProduction);
    private float ExactProduction => ((unitData?.Hacking != null ? unitData.Hacking.GetStacksProduced(GrowthTier) : 0)
        + LevelProductionBonus + (DroneEffects?.HackingProductionFlat ?? 0))
        * (DroneEffects?.HackingCompressionMultiplier ?? 1)
        * (1f + (DroneEffects?.HackingProductionBonus ?? 0f)) + _productionRemainder;
    /// <inheritdoc />
    public override bool UsesTimedSkillCharge => false;
    /// <inheritdoc />
    public override bool HasSkillCooldownGauge => CanUseSkill && unitData?.Hacking != null;
    /// <inheritdoc />
    public override float SkillGaugeProgress => ChargedAttacks / (float)RequiredAttacks;
    /// <inheritdoc />
    public override bool IsSkillChargeReady(float elapsed, float interval) => ChargedAttacks >= RequiredAttacks;
    /// <inheritdoc />
    protected override bool ApplySkillDebuff() => false;
    /// <inheritdoc />
    private void RefreshLevelCapacity()
    {
        if (_droneManager != null && currentCell != null)
            _droneManager.Hacking.SetCapacityBonus(this, Mathf.RoundToInt(LevelStat(UnitBonusStat.HackingCapacityFlat)));
        if (LevelStat(UnitBonusStat.HackingPostSpeedPercent) <= 0f) _postHackingRemaining = 0;
    }
    protected override void OnUnitPlaced()
    {
        if (IsFirstPlacement) { _attackCount = 0; _productionRemainder = 0; _levelBasicAttacks = 0; }
        if (Combat != null) { Combat.OnBasicAttackStarted -= Charge; Combat.OnBasicAttackStarted += Charge; }
        base.OnUnitPlaced();
        OnLevelChanged -= RefreshLevelCapacity;
        OnLevelChanged += RefreshLevelCapacity;
        if (unitData?.Hacking != null && _droneManager != null) { _droneManager.Hacking.Configure(unitData.Hacking); _droneManager.Hacking.SetCapacityBonus(this, Mathf.RoundToInt(LevelStat(UnitBonusStat.HackingCapacityFlat))); }
    }
    protected override void OnDisable() { if (_droneManager != null) _droneManager.Hacking.SetCapacityBonus(this, 0); base.OnDisable(); }
    private void Charge(BasicAttackReplay attack)
    {
        if (isActiveAndEnabled && currentCell != null && unitData?.Hacking != null)
        {
            var effects = DroneEffects;
            int extra=effects != null && effects.BonusManaCount > 0 && Random.value < effects.BonusManaChance ? effects.BonusManaCount : 0;
            AddMana(1+extra);
        }
    }
    private void AddMana(int amount) => _attackCount=Mathf.Min(RequiredAttacks,_attackCount+Mathf.Max(0,amount));
    /// <inheritdoc />
    protected override void OnHackingProduced(int requested,int accepted)
    {
        if (requested > accepted) AddMana(DroneEffects?.OverflowManaPerCast ?? 0);
    }
    /// <inheritdoc />
    protected override void OnHackingOverflow(BossBase target, int overflow)
    {
        float coefficient = DroneEffects?.HackingOverflowAttackCoefficient ?? 0f;
        if (overflow <= 0 || coefficient <= 0f || target == null || !target.IsTargetable
            || _droneManager?.Hacking.Target != target) return;
        int damage = ComputeAttackDamageFrom(GetUpgradedAtk() * overflow * coefficient, 1f, out bool critical);
        target.TakeDamage(damage, target.transform.position, critical ? BossDamageKind.Critical : BossDamageKind.Normal, unitData);
    }
    /// <inheritdoc />
    protected override void OnUnitRemoved()
    {
        OnLevelChanged -= RefreshLevelCapacity;
        if (Combat != null) Combat.OnBasicAttackStarted -= Charge;
        if (_droneManager != null) _droneManager.Hacking.SetCapacityBonus(this, 0);
        base.OnUnitRemoved();
    }
    /// <summary>SkillData 액션에서 호출한다. 수동 호출도 완충을 우회하지 않는다.</summary>
    public void CastHacking()
    {
        if (ChargedAttacks < RequiredAttacks || !TryGetHackingTarget(out var runtime, out var target)) return;
        _attackCount = 0;
        float exact = ExactProduction;
        int produced = Mathf.FloorToInt(exact);
        _productionRemainder = exact - produced;
        // 9108 넹 !: 이 해킹 1회만 확률로 생산량 배수(소수 이월분 포함 정수 생산 뒤 적용).
        var effects = DroneEffects;
        if (effects != null && effects.HackingProductionProcChance > 0f && Random.value < effects.HackingProductionProcChance)
            produced = checked(produced * Mathf.Max(1, effects.HackingProductionProcMultiplier));
        _postHackingRemaining = LevelStat(UnitBonusStat.HackingPostDuration);
        _postHackingExpiryPending = false;
        FlashOwnedDrones();
        StartHacking(runtime, target, produced, null, 0, false);
    }
}
