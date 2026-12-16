using System;
using UnityEngine;

/// <summary>인게임 레벨(합성 + 토템)이 1 오를 때마다 더하는 비율. 0.02 = 2%. 0이면 레벨로 오르지 않는다.</summary>
[Serializable]
public sealed class UnitLevelGrowth
{
    [Min(0f)] public float Attack;
    [Min(0f)] public float AttackSpeed;
    [Min(0f)] public float Food;
    [Min(0f)] public float FoodSpeed;
    [Tooltip("이 레벨마다 등급별 표(전투 드론 수, 베탕 팔, 해킹 수치)를 한 칸 올린다. 3이면 Lv3 레어, Lv6 에픽, Lv9 전설 값.")]
    [Min(1)] public int LevelsPerTier = 3;
}
