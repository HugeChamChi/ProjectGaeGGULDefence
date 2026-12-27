using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Random = UnityEngine.Random;

public static class BalanceCalculatorChecks
{
    [MenuItem("Tools/Balance/Checks/밸런스 계산기 검사")]
    public static void Run()
    {
        var timer = Stopwatch.StartNew();
        var failures = new List<string>();
        var randomState = Random.state;
        var originalDirty = DirtyAssets();
        int previewScenes = EditorSceneManager.previewSceneCount;
        int passed = 0;

        void Check(string name, Action action)
        {
            try
            {
                action();
                passed++;
                Debug.Log($"[BalanceCalculator] PASS · {name}");
            }
            catch (Exception exception)
            {
                failures.Add(name);
                Debug.LogError($"[BalanceCalculator] FAIL · {name}\n{exception}");
            }
        }

        try
        {
            BalanceCalculatorAssets assets = null;
            Check("앱 내장 에셋", () =>
            {
                assets = new BalanceCalculatorAssets();
                Require(assets.Units.Length >= 5 && assets.Cards.Length > 0 && assets.Totems.Length > 0, "검사 입력이 부족합니다.");
            });
            if (assets != null)
            {
                CheckStats(assets, Check);
                Check("원시 에셋 Lv1 기준 DPS", () => CheckRawBaseline(assets));
                Check("베탕·디시그망 Lv12 충전과 피해", () => CheckLevelTwelve(assets));
                CheckCoverage(assets, Check);
                Check("마리 수·A/B 비교·난수 상태", () => CheckScaling(assets));
                Check("감망·전투 드론 추가·카드 미반영 안내·베탕 유무별 수리 키트", () => CheckOmissions(assets));
            }
        }
        finally
        {
            Random.state = randomState;
            Check("미리보기 씬 정리", () =>
                Require(EditorSceneManager.previewSceneCount == previewScenes, "미리보기 씬이 남아 있습니다."));
            Check("실행 전후 에셋 dirty 상태", () =>
            {
                var currentDirty = DirtyAssets();
                Require(originalDirty.Count == currentDirty.Count &&
                    currentDirty.All(pair => originalDirty.TryGetValue(pair.Key, out int dirtyCount) && dirtyCount == pair.Value),
                    "영구 에셋의 dirty 상태 또는 변경 횟수가 바뀌었습니다.");
            });
            Check("실행 시간 60초 미만", () => Require(timer.Elapsed.TotalSeconds < 60d, $"{timer.Elapsed.TotalSeconds:F2}초"));
        }

        Debug.Log($"[BalanceCalculator] {passed} 통과 / {failures.Count} 실패 / {timer.Elapsed.TotalSeconds:F2}초");
        if (failures.Count > 0)
            throw new InvalidOperationException("밸런스 계산기 검사 실패 · " + string.Join(", ", failures));
    }

    private static void CheckStats(BalanceCalculatorAssets assets, Action<string, Action> check)
    {
        using var preview = new BalanceCalculatorPreview();
        var run = new LevelUpRunState();
        run.ConfigureBaseCombat(assets.Combat.BaseCritChance, assets.Combat.BaseCritDamageMultiplier);
        run.BeginRun(1);
        foreach (var data in assets.Units)
        {
            check($"{data.unitName} 일반 등급 고정·드론 피해와 간격", () =>
            {
                var row = new BalanceRow { Data = data, AccountLevel = 2, UpgradeLevel = 1, BaseLevel = 7 };
                row.Totems.Add(assets.Totems[0]);
                var unit = preview.CreateUnit(assets, row, run, new BalanceOmissions());
                Require(unit.currentTier == Tier.Normal && unit.OriginalTier == Tier.Normal, "기본 등급이 바뀌었습니다.");
                Require(unit.CurrentLevel == 7 + row.Totems[0].LevelIncrease, "레벨 토템 누락");
                if (unit is not DroneSpawnerBase) return;
                var drone = preview.CreateDrone(unit);
                var stats = unit.GetComponent<UnitStatsModifier>();
                int expected = stats.EvaluateDamage(unit.GetUpgradedAtk() * data.CombatDroneAttackCoefficient, true).Value;
                Require(expected == drone.NonCriticalAttackDamage, "전투 드론 비치명 피해 불일치");
                Require(drone.EffectiveAttackInterval == stats.GetCurrentAttackInterval(), "기본 전투 드론 간격 불일치");
            });
        }

        check("고정 시드 100,000회 치명타 기대 피해 ±1%", () =>
        {
            var data = assets.Units.First(item => assets.Prefab(item) is Disigman);
            var unit = preview.CreateUnit(assets, new BalanceRow { Data = data, BaseLevel = 12 }, run, new BalanceOmissions());
            var stats = unit.GetComponent<UnitStatsModifier>();
            float basis = unit.GetUpgradedAtk();
            var hit = stats.EvaluateDamage(basis, true);
            var boss = ReadNormalBoss(assets, 10);
            double scale = boss.DefenseScale ?? assets.Debuffs.DefenseScale;
            double expected = BalanceCalculator.ExpectedHit(hit, assets.Combat, boss.Defense, scale);
            const int samples = 100000;
            long total = 0;
            var state = Random.state;
            try
            {
                Random.InitState(18731);
                for (int i = 0; i < samples; i++)
                {
                    int damage = UnitStatCalculator.Damage(basis, hit.Modifiers, true, true, assets.Combat.DamageVariance,
                        assets.Combat.CritDamageVariance, 1d, false, out _);
                    total += DamageCalculator.Calculate(damage, boss.Defense, scale, 1d, 1m, long.MaxValue);
                }
            }
            finally { Random.state = state; }
            double mean = total / ((double)samples * CombatHealth.Scale);
            Require(expected > 0d && Math.Abs(mean / expected - 1d) <= .01d, $"기대 {expected:F4} / 표본 {mean:F4}");
        });
    }

    private static RuntimeBossStats ReadNormalBoss(BalanceCalculatorAssets assets, int round)
    {
        Require(BalanceCalculator.TryBoss(assets.Modes[0], round, out var boss, out string error), error);
        return boss;
    }

    private static void CheckScaling(BalanceCalculatorAssets assets)
    {
        var composition = new BalanceComposition();
        var row = new BalanceRow { Data = assets.Units.First(data => assets.Prefab(data) is Drone_Betan), BaseLevel = 15 };
        composition.Rows.Add(row);
        var boss = ReadNormalBoss(assets, 1);
        var state = Random.state;
        var single = BalanceCalculator.Calculate(assets, composition, boss);
        row.Count = 2;
        var twice = BalanceCalculator.Calculate(assets, composition, boss);
        Require(single.Rows[0].BasicDps > 0d && single.Rows[0].SkillDps > 0d, "베탕 일반 공격·정규 자폭 DPS가 필요합니다.");
        Require(twice.Rows[0].BasicDps == 2d * single.Rows[0].BasicDps &&
            twice.Rows[0].SkillDps == 2d * single.Rows[0].SkillDps &&
            twice.TotalDps == 2d * single.TotalDps, "DPS가 마리 수에 비례하지 않습니다.");
        Require(BalanceCalculator.Compare(single.TotalDps, single.TotalDps) == 0d, "동일 구성 차이가 0%가 아닙니다.");
        Require(single.KillSeconds(boss) == (double)boss.MaxHp / single.TotalDps, "처치 시간 불일치");
        Require(Random.state.Equals(state), "계산이 Unity 난수 상태를 바꿨습니다.");
    }

    private static BalanceComposition Roster(BalanceCalculatorAssets assets, int level = 1)
    {
        var composition = new BalanceComposition();
        foreach (var data in assets.Units)
            composition.Rows.Add(new BalanceRow { Data = data, BaseLevel = level, GridRow = composition.Rows.Count % 4 });
        return composition;
    }

    private static void CheckRawBaseline(BalanceCalculatorAssets assets)
    {
        var roster = Roster(assets);
        var result = BalanceCalculator.Calculate(assets, roster, null);
        double chance = assets.Config.baseCritChance;
        double multiplier = assets.Config.baseCritDamageMultiplier;
        bool spread = assets.Config.damageVariance > 0;
        double Hit(double raw)
        {
            double normal = spread ? raw : Math.Round(raw);
            double critical = spread || assets.Config.critDamageVariance > 0 ? raw * multiplier : Math.Round(raw * multiplier);
            return (1d - chance) * Math.Max(1d, normal) + chance * Math.Max(1d, critical);
        }

        for (int i = 0; i < roster.Rows.Count; i++)
        {
            var data = roster.Rows[i].Data;
            var resultRow = result.Rows[i];
            double attack = data.atk.normal;
            double hz = data.attackSpeed.normal;
            var prefab = assets.Prefab(data);
            if (prefab is DroneSpawnerBase)
                Near(resultRow.BasicDps, Hit(attack * data.CombatDroneAttackCoefficient) * hz * data.maxDroneCount.normal, data.unitName + " 일반");
            if (prefab is Drone_Betan)
            {
                using var serialized = new SerializedObject(prefab);
                int bombCount = serialized.FindProperty("selfDestructCount").intValue;
                Near(resultRow.SkillDps, Hit(attack * data.SelfDestructCoefficients.normal) * bombCount / data.skillCooldown.normal,
                    data.unitName + " 자폭");
            }
            if (prefab is Drone_Gamman)
                Near(resultRow.SkillDps, Hit(attack * data.Hacking.BaseCoefficient.normal) /
                    Math.Max(data.skillCooldown.normal, data.Hacking.ConsumerContactSeconds + data.Hacking.ConsumerRecoverySeconds),
                    data.unitName + " 기본 기폭");
            if (prefab is Disigman)
            {
                Near(resultRow.BasicDps, Hit(attack * RawCoefficient(data.basicAttackData)) * hz, data.unitName + " 일반");
                Near(resultRow.SkillDps, Hit(attack * RawCoefficient(data.skillData)) * hz / data.Disigman.AttacksToCharge.normal,
                    data.unitName + " 기본 충전");
            }
        }
    }

    private static double RawCoefficient(SkillData skill) =>
        ((SkillBalanceFloat)skill.hitEffects.OfType<AtkCoefficientDamage>().Single().coefficient).normal;

    private static void CheckLevelTwelve(BalanceCalculatorAssets assets)
    {
        using var preview = new BalanceCalculatorPreview();
        var run = EmptyCards(assets);
        var betanRow = new BalanceRow { Data = assets.Units.Single(data => assets.Prefab(data) is Drone_Betan), BaseLevel = 12 };
        var betan = preview.CreateUnit(assets, betanRow, run, new BalanceOmissions());
        int interval = Mathf.RoundToInt(betan.LevelStat(UnitBonusStat.BombCycleEvery));
        int extra = Mathf.RoundToInt(betan.LevelStat(UnitBonusStat.ThirdSkillExtraBomb));
        using var serialized = new SerializedObject(assets.Prefab(betanRow.Data));
        int baseCount = serialized.FindProperty("selfDestructCount").intValue;
        Require(interval == 3 && baseCount + extra == 2, "베탕 세 번째 정규 자폭은 2발이어야 합니다.");
        var baseline = WithoutMilestone(assets, preview, run, betanRow, 12);
        var full = new BalanceRowResult();
        BalanceCalculator.CalculateRow(assets, betanRow, preview, full, betan, run.Current, null);
        Near(full.SkillDps, baseline.SkillDps * (baseCount * 3 + extra) / (baseCount * 3), "베탕 3회차 DPS");

        var disigmanRow = new BalanceRow { Data = assets.Units.Single(data => assets.Prefab(data) is Disigman), BaseLevel = 12 };
        var disigman = (Disigman)preview.CreateUnit(assets, disigmanRow, run, new BalanceOmissions());
        Require(disigman.RequiredAttacks == 8, "디시그망 Lv12 충전은 8회여야 합니다.");
        baseline = WithoutMilestone(assets, preview, run, disigmanRow, 12);
        full = new BalanceRowResult();
        BalanceCalculator.CalculateRow(assets, disigmanRow, preview, full, disigman, run.Current, null);
        Near(full.SkillDps, baseline.SkillDps * 9d / 8d, "디시그망 Lv12 충전 DPS");
    }

    private static LevelUpRunState EmptyCards(BalanceCalculatorAssets assets)
    {
        var run = new LevelUpRunState();
        run.ConfigureBaseCombat(assets.Combat.BaseCritChance, assets.Combat.BaseCritDamageMultiplier);
        run.BeginRun(1);
        return run;
    }

    private static BalanceRowResult WithoutMilestone(BalanceCalculatorAssets assets, BalanceCalculatorPreview preview,
        LevelUpRunState run, BalanceRow row, int level)
    {
        var result = new BalanceRowResult();
        var unit = preview.CreateUnit(assets, row, run, result.Omitted);
        var controller = new UnitLevelBonusController(unit.LevelBonuses.Milestones.Where(item => item.Level != level),
            unit.CurrentLevel);
        typeof(UnitBase).GetProperty(nameof(UnitBase.LevelBonuses), BindingFlags.Public | BindingFlags.Instance)
            .GetSetMethod(true).Invoke(unit, new object[] { controller });
        BalanceCalculator.CalculateRow(assets, row, preview, result, unit, run.Current, null);
        return result;
    }

    private static void CheckCoverage(BalanceCalculatorAssets assets, Action<string, Action> check)
    {
        var roster = Roster(assets, 12);
        var baseline = BalanceCalculator.Calculate(assets, roster, null);
        foreach (var card in assets.Cards)
        {
            check($"카드 · {card.chooseName}", () =>
            {
                roster.Cards.Add(card);
                try
                {
                    var result = BalanceCalculator.Calculate(assets, roster, null);
                    Require(result.Rows.Zip(baseline.Rows, ChangedDps).Any(changed => changed) ||
                        result.Omitted.Labels.Any(label => label.StartsWith(card.chooseName + " · ", StringComparison.Ordinal)),
                        "DPS 변화와 카드 미반영 이름이 모두 없습니다.");
                }
                finally { roster.Cards.Clear(); }
            });
        }

        roster = Roster(assets);
        baseline = BalanceCalculator.Calculate(assets, roster, null);
        foreach (var totem in assets.Totems)
        {
            check($"토템 · {totem.totemName}", () =>
            {
                foreach (var row in roster.Rows) row.Totems.Add(totem);
                try
                {
                    var result = BalanceCalculator.Calculate(assets, roster, null);
                    Require(result.Rows.Zip(baseline.Rows, ChangedDps).Any(changed => changed) ||
                        result.Rows.Any(row => row.Omitted.Labels.Any(label => label.Contains(totem.totemName))),
                        "DPS 변화와 토템 미반영 이름이 모두 없습니다.");
                    Require(result.Rows.All(row => row.Level == 1 + totem.LevelIncrease), "받는 레벨이 에셋과 다릅니다.");
                }
                finally { foreach (var row in roster.Rows) row.Totems.Clear(); }
            });
        }

        var run = EmptyCards(assets);
        foreach (var data in assets.Units)
        foreach (int level in new[] { 3, 6, 9, 12, 15 })
        {
            check($"{data.unitName} 레벨 {level} 해금", () =>
            {
                using var preview = new BalanceCalculatorPreview();
                var row = new BalanceRow { Data = data, BaseLevel = level };
                var full = new BalanceRowResult();
                var unit = preview.CreateUnit(assets, row, run, full.Omitted);
                var entry = unit.LevelBonuses.Milestones.Single(item => item.Level == level);
                BalanceCalculator.CalculateRow(assets, row, preview, full, unit, run.Current, null);
                var without = WithoutMilestone(assets, preview, run, row, level);
                Require(ChangedDps(full, without) || full.Omitted.Labels.Contains($"레벨 {level} · {entry.Description}"),
                    "같은 합성 레벨에서 해금의 DPS 변화와 미반영 이름이 모두 없습니다.");
            });
        }
    }

    private static bool ChangedDps(BalanceRowResult a, BalanceRowResult b) =>
        Math.Abs(a.BasicDps - b.BasicDps) > .0001d || Math.Abs(a.SkillDps - b.SkillDps) > .0001d;

    private static void CheckOmissions(BalanceCalculatorAssets assets)
    {
        var composition = new BalanceComposition();
        composition.Rows.Add(new BalanceRow { Data = assets.Units.Single(data => assets.Prefab(data) is Drone_Gamman) });
        var capacity = assets.Cards.First(data => SelectionDefinitionReader.CopyDefinition(data).Effects.Any(effect => effect is CombatDroneCapacityDefinition));
        var periodic = assets.Cards.First(data => SelectionDefinitionReader.CopyDefinition(data).Effects.Any(effect => effect is PeriodicBombDefinition));
        composition.Cards.Add(capacity);
        composition.Cards.Add(periodic);
        var result = BalanceCalculator.Calculate(assets, composition, null);
        Require(result.Rows[0].Omitted.Labels.Contains("해킹 스택 추가 피해") && result.Rows[0].SkillDps > 0d, "감망 기본·추가 기폭 구분");
        Require(result.Omitted.Labels.Contains(capacity.chooseName + " · 전투 드론 추가 · 현재 유닛에 적용되지 않음"), "드론 상한 카드 안내");
        Require(result.Omitted.Labels.Contains(periodic.chooseName + " · 정기 자폭") && result.HasOmittedDamage, "추가 자폭 안내·배지");
        composition.Cards.Clear();
        composition.Rows[0].Data = assets.Units.Single(data => assets.Prefab(data) is Drone_Zeltan);
        composition.Rows[0].BaseLevel = 15;
        Require(!BalanceCalculator.Calculate(assets, composition, null).HasOmittedDamage, "식량만 미반영인 젤탕에 피해 배지가 붙었습니다.");

        // 수리 키트의 쿨타임 환급은 베탕 자폭이 터질 때 베탕 스킬 타이머만 앞당긴다(DroneManager.NotifySelfDestructExplosion).
        var repair = assets.Cards.First(data => SelectionDefinitionReader.CopyDefinition(data).Effects.Any(effect => effect is ExplosionSkillRecoveryDefinition));
        var zeltan = composition.Rows[0].Data;
        var betan = assets.Units.Single(data => assets.Prefab(data) is Drone_Betan);
        composition.Cards.Add(repair);
        composition.Rows[0].Data = betan;
        var withBetan = BalanceCalculator.Calculate(assets, composition, null);
        Require(withBetan.Omitted.HasDamage, "베탕이 있는데 수리 키트에 피해 미반영 배지가 없습니다.");
        Require(withBetan.Omitted.Labels.Contains(repair.chooseName + " · 스킬 타이머 회복 · 베탕 재시전 단축"), "베탕 수리 키트 안내 문구가 없습니다.");
        composition.Rows[0].Data = zeltan;
        var withoutBetan = BalanceCalculator.Calculate(assets, composition, null);
        Require(!withoutBetan.HasOmittedDamage, "베탕이 없는데 수리 키트가 피해 미반영으로 표시됐습니다.");
        Require(withoutBetan.Omitted.Labels.Contains(repair.chooseName + " · 스킬 타이머 회복 · 현재 유닛에 적용되지 않음"), "베탕 없는 수리 키트 안내 문구가 없습니다.");
        composition.Cards.Clear();
        composition.Rows[0].Data = betan;
        Require(Math.Abs(BalanceCalculator.Calculate(assets, composition, null).Rows[0].SkillDps - withBetan.Rows[0].SkillDps) < .0001d,
            "수리 키트가 베탕 DPS를 바꿨습니다. 미반영 표시를 지운다.");
    }

    private static void Near(double actual, double expected, string label)
    {
        Debug.Log($"[BalanceCalculator] {label} · 계산 {actual:F4} / 기준 {expected:F4}");
        Require(Math.Abs(actual - expected) <= .001d, label + " 불일치");
    }

    private static Dictionary<int, int> DirtyAssets() => Resources.FindObjectsOfTypeAll<UnityEngine.Object>()
        .Where(asset => EditorUtility.IsPersistent(asset) && EditorUtility.IsDirty(asset))
        .ToDictionary(asset => asset.GetInstanceID(), asset => EditorUtility.GetDirtyCount(asset));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
