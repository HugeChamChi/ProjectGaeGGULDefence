using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

internal sealed class BalanceRow
{
    internal UnitData Data;
    internal int Count = 1;
    internal int AccountLevel = 1;
    internal int UpgradeLevel;
    internal int BaseLevel = 1;
    internal int GridRow = 1;
    internal readonly List<TotemData> Totems = new();
}

internal sealed class BalanceComposition
{
    internal readonly List<BalanceRow> Rows = new();
    internal readonly List<LevelUpData> Cards = new();
}

internal sealed class BalanceRowResult
{
    internal double BasicDps, SkillDps;
    internal int Level;
    internal Tier GrowthTier;
    internal string SkillTimingNote;
    internal readonly BalanceOmissions Omitted = new();
    internal double TotalDps => BasicDps + SkillDps;
}

internal sealed class BalanceResult
{
    internal readonly List<BalanceRowResult> Rows = new();
    internal readonly BalanceOmissions Omitted = new();
    internal bool HasOmittedDamage => Omitted.HasDamage || Rows.Any(row => row.Omitted.HasDamage);
    internal double TotalDps => Rows.Sum(row => row.TotalDps);
    internal double? KillSeconds(RuntimeBossStats? boss) =>
        boss.HasValue && TotalDps > 0d ? (double)boss.Value.MaxHp / TotalDps : null;
}

internal sealed class BalanceOmissions
{
    private readonly HashSet<string> labels = new();
    internal IEnumerable<string> Labels => labels;
    internal bool HasDamage { get; private set; }

    internal void Add(string label, bool affectsDamage = true)
    {
        labels.Add(label);
        HasDamage |= affectsDamage;
    }
}

internal static class BalanceCalculator
{
    internal static bool TryBoss(EndlessModeData mode, int round, out RuntimeBossStats stats, out string error)
    {
        stats = default;
        if (mode == null || round < 1 || mode.CycleLength < 1 || mode.Growth?.IsConfigured != true)
        {
            error = "이 모드의 내장 보스 성장 설정을 사용할 수 없습니다.";
            return false;
        }

        int position = (round - 1) % mode.CycleLength + 1;
        var slot = mode.Slots.FirstOrDefault(entry => entry != null && entry.Position == position);
        if (slot?.Boss != null)
            return RuntimeBossStatsCalculator.TryCalculate(mode, round, out stats, out error);

        var pool = slot?.Role switch
        {
            EndlessBossRole.Breather => mode.BreatherBossPool,
            EndlessBossRole.Hard => mode.HardBossPool,
            _ => null
        };
        var representative = pool?.Entries.FirstOrDefault(entry => entry != null && entry.Enabled && entry.Boss != null)?.Boss;
        if (representative == null || mode.BossProgression == null)
        {
            error = $"슬롯 {position}의 내장 보스 또는 역할 설정을 찾을 수 없습니다.";
            return false;
        }

        return mode.BossProgression.TryCapture(out var progression, out error)
            && RuntimeBossStatsCalculator.TryCalculate(representative, mode.Growth, round, slot.Role, progression, out stats, out error);
    }

    internal static double? Compare(double a, double b) => a > 0d ? b / a - 1d : a == b ? 0d : null;

    internal static BalanceResult Calculate(BalanceCalculatorAssets assets, BalanceComposition composition, RuntimeBossStats? boss)
    {
        BalanceCalculatorAssets.RequireBundled();
        GGD.BackendCharts.UnitTotemLevelBonusChart.Clear();
        var result = new BalanceResult();
        bool betan = composition.Rows.Any(row => assets.Prefab(row.Data) is Drone_Betan);
        var cards = PrepareCards(assets.Combat, composition.Cards, result.Omitted, betan);
        bool capacityChanged = false;
        using var preview = new BalanceCalculatorPreview();
        foreach (var row in composition.Rows)
        {
            var computed = new BalanceRowResult();
            var unit = preview.CreateUnit(assets, row, cards, computed.Omitted);
            CalculateRow(assets, row, preview, computed, unit, cards.Current, boss);
            if (unit is DroneSpawnerBase spawner)
                capacityChanged |= spawner.CombatDroneCapacity != unit.unitData.maxDroneCount.Get(unit.GrowthTier)
                    + (int)unit.LevelStat(UnitBonusStat.DroneCountFlat);

            result.Rows.Add(computed);
        }

        if (!capacityChanged)
            foreach (var card in composition.Cards)
                if (SelectionDefinitionReader.CopyDefinition(card).Effects.Any(effect => effect is CombatDroneCapacityDefinition))
                    result.Omitted.Add($"{card.chooseName} · 전투 드론 추가 · 현재 유닛에 적용되지 않음", false);
        return result;
    }

    internal static void CalculateRow(BalanceCalculatorAssets assets, BalanceRow row, BalanceCalculatorPreview preview,
        BalanceRowResult computed, UnitBase unit, SelectionEffectSnapshot cards, RuntimeBossStats? boss)
    {
        computed.Level = unit.CurrentLevel;
        computed.GrowthTier = unit.GrowthTier;
        double defense = boss?.Defense ?? 0d;
        double defenseScale = boss?.DefenseScale ?? assets.Debuffs.DefenseScale;
        if (unit.TryGetDebuffBinding(out var binding))
        {
            var debuff = assets.Debuffs.FindPresentation(binding.DebuffId);
            string name = debuff?.LocalizedTexts.FirstOrDefault().Source ?? $"디버프 #{binding.DebuffId}";
            computed.Omitted.Add($"{SkillName(unit.unitData)} · {name}");
        }

        var data = unit.unitData;
        var stats = unit.GetComponent<UnitStatsModifier>();
        bool attacks = unit.CanBasicAttack && data.atk.Get(unit.currentTier) > 0f;
        double interval = unit.GetCurrentAttackInterval();
        if (unit is DroneSpawnerBase spawner)
        {
            var drone = preview.CreateDrone(unit);
            float extra = unit is Drone_Deltan deltan ? deltan.LevelBasicDamageCoefficient : 0f;
            float basis = unit.GetUpgradedAtk() * (data.CombatDroneAttackCoefficient + extra);
            double shots = spawner.CombatDroneCapacity;
            if (unit is Drone_Deltan)
                shots *= 1d + unit.LevelStat(UnitBonusStat.ExtraProjectileCount)
                    / Math.Max(1d, unit.LevelStat(UnitBonusStat.ExtraProjectileEvery));
            computed.BasicDps = ExpectedHit(stats.EvaluateDamage(basis, true), assets.Combat, defense, defenseScale)
                * shots / drone.EffectiveAttackInterval;
        }
        else if (attacks)
        {
            float multiplier = UnitStatCalculator.BasicMultiplier(new StatModifierProvider(unit, null).CaptureBasic());
            double basic = data.basicAttackData?.action != null
                ? ActionDamage(unit, stats, data.basicAttackData, multiplier, assets.Combat, defense, defenseScale, computed.Omitted)
                : ExpectedHit(stats.EvaluateDamage(unit.GetUpgradedAtk(), true, damageMultiplier: multiplier), assets.Combat, defense, defenseScale);
            computed.BasicDps = basic / interval;
        }
        else if (unit is Drone_Zeltan)
            computed.Omitted.Add("식량 생산 · 자체·드론당 생산", false);

        bool skillDamage = false;
        if (unit is Drone_Gamman && unit.CanAutoSkill)
        {
            var hacking = data.Hacking;
            var hit = stats.EvaluateDamage(unit.GetUpgradedAtk() * hacking.GetBaseCoefficient(unit.GrowthTier),
                true, damageMultiplier: unit.SkillDamageMultiplier);
            double cooldown = unit.GetCurrentSkillInterval();
            double castDuration = hacking.ConsumerContactSeconds + hacking.ConsumerRecoverySeconds;
            double cycle = Math.Max(cooldown, castDuration);
            computed.SkillDps = ExpectedHit(hit, assets.Combat, defense, defenseScale) / cycle;
            if (castDuration > cooldown)
                computed.SkillTimingNote = $"기폭 복귀 대기 · 주기 {cycle:F2}초";
            skillDamage = true;
            computed.Omitted.Add("해킹 스택 추가 피해");
            if (cards.HasGammanBomb)
                computed.Omitted.Add("해킹 기폭 · 자폭 운반이 끝날 때까지 재시전 대기");
        }
        else if (unit is Drone_Deltan)
            computed.Omitted.Add("해킹 · 중첩 생산·초과 피해");
        else if (unit is Drone_Betan betan && unit.CanAutoSkill)
        {
            if (cards.HasBombHacking)
                computed.Omitted.Add("정규 자폭 · 해킹 자폭으로 대체");
            else
            {
                skillDamage = true;
                computed.SkillDps = BetanDps(assets.Prefab(row.Data), betan, stats, preview, assets.Combat, defense, defenseScale);
            }
            if (data.skillData?.action != null)
                computed.Omitted.Add($"{SkillName(data)} · 자폭 외 스킬 효과");
        }
        else if (unit.CanAutoSkill && data.skillData != null)
        {
            double hitDamage = ActionDamage(unit, stats, data.skillData, 1f, assets.Combat, defense, defenseScale, computed.Omitted);
            if (unit is Disigman disigman)
            {
                computed.Omitted.Add($"{SkillName(data)} · 타이머 회복", false);
                if (attacks)
                    computed.SkillDps = hitDamage / (disigman.RequiredAttacks * interval);
            }
            else if (unit.UsesTimedSkillCharge)
            {
                computed.SkillDps = hitDamage / unit.GetCurrentSkillInterval();
            }
            else
                computed.Omitted.Add($"{SkillName(data)} · 충전 방식");

            if (attacks && assets.Prefab(row.Data).GetComponentInChildren<UnitAnimator>(true) != null)
                computed.Omitted.Add($"{SkillName(data)} · 시전 중 일반 공격 지연");

            skillDamage = computed.SkillDps > 0d;
        }
        else if (data.skillData != null)
            computed.Omitted.Add($"{SkillName(data)} · 자동 시전 없음");

        AddLevelOmissions(unit, skillDamage, computed.Omitted);
        computed.BasicDps *= row.Count;
        computed.SkillDps *= row.Count;
    }

    private static LevelUpRunState PrepareCards(CombatSettings combat, IEnumerable<LevelUpData> cards, BalanceOmissions omitted, bool betan)
    {
        var state = new LevelUpRunState();
        state.ConfigureBaseCombat(combat.BaseCritChance, combat.BaseCritDamageMultiplier);
        state.BeginRun(1);
        foreach (var card in cards)
        {
            var definition = SelectionDefinitionReader.CopyDefinition(card);
            // Only hacking production rolls are resolved by Prepare. Hacking is omitted.
            state.Prepare(card, (min, _) => min);
            if (!state.TryAcquire(card.chooseId))
                throw new ArgumentException($"중복 카드 · {card.chooseName}");
            foreach (var effect in definition.Effects)
            {
                switch (effect)
                {
                    case StatModifierDefinition stat when stat.Stat is SelectionStat.FoodSpeed or SelectionStat.Experience:
                        omitted.Add($"{card.chooseName} · {(stat.Stat == SelectionStat.FoodSpeed ? "식량 생산 속도" : "경험치")}", false);
                        break;
                    case StatModifierDefinition stat when stat.Stat == SelectionStat.ProjectileSize:
                        omitted.Add($"{card.chooseName} · 투사체 크기 자체의 영향", false);
                        break;
                    case AcceleratedDriveDefinition:
                        omitted.Add($"{card.chooseName} · 추가 시간 소모", false);
                        break;
                    // 베탕 자폭이 터질 때 베탕 스킬 타이머만 앞당긴다(DroneManager.NotifySelfDestructExplosion). 재시전 단축은 계산하지 않는다.
                    case ExplosionSkillRecoveryDefinition:
                        omitted.Add($"{card.chooseName} · {EffectName(effect)} · {(betan ? "베탕 재시전 단축" : "현재 유닛에 적용되지 않음")}", betan);
                        break;
                    case StatModifierDefinition stat when stat.Stat == SelectionStat.TotemEfficiency:
                        omitted.Add($"{card.chooseName} · 수치형 토템 효율 · 레벨 토템에 적용되지 않음");
                        break;
                    case StatModifierDefinition or ProjectileAttackScaleDefinition or DroneAttackSpeedDefinition
                        or CombatDroneCapacityDefinition or BasicBombCountDefinition or BetanCycleDefinition
                        or BombWarheadDefinition or BetanAttackPenaltyDefinition:
                        break;
                    default:
                        omitted.Add($"{card.chooseName} · {EffectName(effect)}", AffectsDamage(effect));
                        break;
                }
            }

            foreach (var command in definition.Commands)
                omitted.Add($"{card.chooseName} · {EffectName(command)}", false);
        }
        return state;
    }

    private static double BetanDps(UnitBase prefab, Drone_Betan unit, UnitStatsModifier stats,
        BalanceCalculatorPreview preview, CombatSettings combat, double defense, double defenseScale)
    {
        var levels = unit.LevelBonuses;
        int repeat = Math.Max(1, Mathf.RoundToInt(unit.LevelStat(UnitBonusStat.BombCycleEvery)));
        int extra = Mathf.RoundToInt(unit.LevelStat(UnitBonusStat.ThirdSkillExtraBomb));
        long period = extra > 0 ? repeat : 1;
        foreach (var cycle in levels.Milestones.Where(level => level.Level <= unit.CurrentLevel)
            .SelectMany(level => level.Parts).OfType<EveryNthCycleBonus>())
        {
            if (cycle.CycleId != UnitLevelBonusController.BasicSkillCycle) continue;
            long divisor = cycle.Every;
            long remainder = period;
            while (remainder != 0)
                (divisor, remainder) = (remainder, divisor % remainder);
            period = checked(period / divisor * cycle.Every);
        }

        var drones = preview.CreateBombCalculator(unit.DroneEffects);
        int baseCount = BalanceCalculatorPreview.BasicBombCount(prefab) + unit.DroneEffects.BasicSkillExtraBombs;
        float basis = unit.GetUpgradedAtk() * unit.unitData.GetSelfDestructCoefficient(unit.GrowthTier);
        double seconds = 0d;
        double damage = 0d;
        for (long i = 0; i < period; i++)
        {
            seconds += unit.GetCurrentSkillInterval();
            var cycle = levels.CompleteCycle(UnitLevelBonusController.BasicSkillCycle);
            float multiplier = (1f + unit.LevelStat(UnitBonusStat.BombDamagePercent)) * (cycle.DamageMultiplier * unit.SkillDamageMultiplier);
            var hit = stats.EvaluateDamage(basis, true, damageMultiplier: multiplier);
            int bombs = baseCount + (cycle.Number % repeat == 0 ? extra : 0);
            damage += bombs * ExpectedHit(hit, combat, defense, defenseScale, drones.GetBombImpactDamage(null, 1, false));
        }
        return damage / seconds;
    }

    private static double ActionDamage(UnitBase unit, UnitStatsModifier stats, SkillData data, float multiplier,
        CombatSettings combat, double defense, double defenseScale, BalanceOmissions omitted)
    {
        int shots;
        switch (data.action)
        {
            case MultiShotSkillAction multi:
                shots = multi.shotCount.Get(unit.currentTier);
                break;
            case DisigmanSkillAction:
                shots = 1;
                break;
            default:
                omitted.Add($"{SkillName(data)} · {EffectName(data.action)}");
                return 0d;
        }

        double perShot = 0d;
        foreach (var effect in data.hitEffects ?? Enumerable.Empty<IEffect>())
        {
            if (effect is AtkCoefficientDamage coefficient &&
                (effect.GetType() == typeof(AtkCoefficientDamage) || effect is AtkCoefficientDamageWithPassiveBonus or BossHitReactionDamage))
            {
                float passive = coefficient is AtkCoefficientDamageWithPassiveBonus adjusted ? adjusted.passiveBonusMultiplier : 1f;
                var hit = stats.EvaluateDamage(unit.GetUpgradedAtk() * coefficient.coefficient.Get(unit.currentTier),
                    true, passiveScale: passive, damageMultiplier: unit.GetSkillDamageMultiplier(effect) * multiplier);
                perShot += ExpectedHit(hit, combat, defense, defenseScale);
            }
            else if (effect != null)
                omitted.Add($"{SkillName(data)} · {EffectName(effect)}");
        }
        foreach (var effect in data.additionalEffects ?? Enumerable.Empty<IAdditionalEffect>())
            if (effect != null) omitted.Add($"{SkillName(data)} · {EffectName(effect)}", false);
        return perShot * shots;
    }

    internal static double ExpectedHit(StatEvaluation hit, CombatSettings combat, double defense, double defenseScale,
        decimal impactMultiplier = 1m)
    {
        var snapshot = hit.Modifiers;
        float Read(StatStage stage) => UnitStatCalculator.Value(snapshot, stage);
        float chance = Mathf.Clamp01(Read(StatStage.SelectionCriticalChance) + Read(StatStage.CriticalChance)
            + Read(StatStage.ResearchCriticalChance) + Read(StatStage.LevelCriticalChance));
        float multiplier = Read(StatStage.SelectionCriticalDamage)
            + (Read(StatStage.CriticalDamage) + Read(StatStage.LevelCriticalDamage)) + Read(StatStage.ResearchCriticalDamage);

        // The trace exposes the unrounded hit. This preview has no post-crit attack modifiers.
        float beforeRounding = hit.Steps[hit.Steps.Count - 1].Before;
        float criticalRaw = beforeRounding * multiplier;
        float normal = Math.Max(1f, combat.DamageVariance > 0f ? beforeRounding : hit.Value);
        float critical = Math.Max(1f, combat.DamageVariance > 0f || combat.CritDamageVariance > 0f
            ? criticalRaw : DamageCalculator.ApplyRounding(criticalRaw));
        double AfterDefense(float value) => DamageCalculator.Calculate((decimal)value * impactMultiplier,
            defense, defenseScale, 1d, 1m, long.MaxValue) / (double)CombatHealth.Scale;
        return (1d - chance) * AfterDefense(normal) + chance * AfterDefense(critical);
    }

    private static void AddLevelOmissions(UnitBase unit, bool skillDamage, BalanceOmissions omitted)
    {
        foreach (var milestone in unit.LevelBonuses.Milestones.Where(entry => entry.Level <= unit.CurrentLevel))
        {
            foreach (var effect in milestone.Parts)
            {
                bool applied = effect switch
                {
                    EveryNthCycleBonus cycle => unit is Drone_Betan && skillDamage && cycle.CycleId == UnitLevelBonusController.BasicSkillCycle,
                    StatModifierBonus stat => stat.Stat switch
                    {
                        UnitBonusStat.AttackFlat or UnitBonusStat.AttackPercent or UnitBonusStat.BasicAttackFrequencyPercent
                            or UnitBonusStat.BasicAttackFrequencyFlat or UnitBonusStat.CriticalChancePoints
                            or UnitBonusStat.CriticalDamagePoints => unit.CanBasicAttack || unit is DroneSpawnerBase,
                        UnitBonusStat.BasicDamagePercent => unit.CanBasicAttack,
                        UnitBonusStat.DroneCountFlat => unit is DroneSpawnerBase,
                        UnitBonusStat.SkillCooldownFlat or UnitBonusStat.SkillCooldownPercent => skillDamage && unit.UsesTimedSkillCharge,
                        UnitBonusStat.SkillDamagePercent => skillDamage,
                        UnitBonusStat.BombDamagePercent or UnitBonusStat.ThirdSkillExtraBomb or UnitBonusStat.BombCycleEvery
                            => unit is Drone_Betan && skillDamage,
                        UnitBonusStat.ChargeAttackReductionFlat => unit is Disigman && skillDamage,
                        UnitBonusStat.ExtraProjectileCount or UnitBonusStat.ExtraProjectileEvery => unit is Drone_Deltan,
                        _ => false
                    },
                    _ => false
                };
                if (!applied)
                    omitted.Add($"레벨 {milestone.Level} · {milestone.Description}", unit is not Drone_Zeltan
                        && effect is not StatModifierBonus { Stat: UnitBonusStat.TimeRecoveryPercent });
            }
        }
    }

    private static bool AffectsDamage(SelectionEffectDefinition effect) => effect is not (
        BombSalvageDefinition or FoodPayoutDefinition or FoodProductionDefinition or WaveFoodDividendDefinition
        or UpgradeDiscountDefinition or SummonDiscountDefinition
        or SummonFixedDiscountDefinition or SellFoodBonusDefinition or MergeSupportDefinition or MergeKeepsTribeDefinition
        or TotemOverlapDefinition or OverloadMergeDefinition or SellRandomUnitDefinition);

    internal static string EffectName(object effect) => effect switch
    {
        PeriodicBombDefinition => "정기 자폭",
        FleetBombDefinition => "군단 자폭",
        BombRearmDefinition => "적중 재무장",
        BombStackFuseDefinition => "스택 소비 자폭",
        GammanBombDefinition => "감망 자폭 운반",
        CounterBombDefinition => "차단 보상 자폭",
        BombHackingDefinition => "자폭 해킹",
        BombArmorDefinition => "자폭 아머브레이크",
        BombExecutionDefinition => "낮은 HP 추가 피해",
        BombSalvageDefinition => "자폭 식량 회수",
        ChiefChargeCapacityDefinition => "족장 충전 상한",
        ChiefCooldownDefinition => "족장 재사용 대기시간",
        ChiefHackingDetonationDefinition => "족장 해킹 기폭",
        RallyDamageDefinition => "집결 피해",
        ExplosionSkillRecoveryDefinition => "스킬 타이머 회복",
        BonusManaDefinition or OverflowManaDefinition => "추가 마나",
        HackingCapacityDefinition => "해킹 상한",
        HackingCarryoverDefinition => "해킹 이월",
        HackingCompressionDefinition or OverheatCompressionDefinition => "해킹 압축",
        HackingConsumptionDefinition => "해킹 소비·피해",
        HackingOverflowDamageDefinition => "초과 해킹 피해",
        HackingProductionFlatDefinition or HackingProductionProcDefinition => "해킹 생산",
        RecoveryHackingDefinition => "시간 회복 해킹",
        StackSkillFrequencyDefinition => "드론 수 비례 해킹 피해",
        GlitchAttackDefinition => "글리치 공격력",
        GlitchBombDefinition => "글리치 폭탄",
        FoodPayoutDefinition or FoodProductionDefinition => "식량 생산",
        WaveFoodDividendDefinition => "라운드 식량",
        MergeSupportDefinition or OverloadMergeDefinition => "합성 효과",
        SacrificeDefinition => "시간 제물 공격력",
        TimeVaultDefinition => "시간 보관 공속",
        GuaranteeLegendCommandDefinition => "전설 선택지 보장",
        UpgradeDiscountDefinition => "강화 비용 할인",
        RefundUpgradeCommandDefinition => "강화 비용 환급",
        RerollChoicesCommandDefinition => "선택지 다시 뽑기",
        _ => effect?.GetType().GetCustomAttribute<DisplayNameAttribute>()?.Name ?? effect?.GetType().Name ?? "피해 동작 없음"
    };

    private static string SkillName(UnitData data) => data.skillData != null ? SkillName(data.skillData) : data.SkillDisplayName;
    private static string SkillName(SkillData data) => string.IsNullOrWhiteSpace(data.skillName) ? data.name : data.skillName;
}
