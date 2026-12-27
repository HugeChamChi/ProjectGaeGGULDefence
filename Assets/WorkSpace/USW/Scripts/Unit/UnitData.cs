using System.Collections.Generic;
using UnityEngine;
using VContainer;

[CreateAssetMenu(fileName = "UnitData", menuName = "Game/UnitData")]
public class UnitData : ScriptableObject, ILoadableAsset, ILocalizedContent
{

    /// <summary>등급별 디버프 FK/발동 설정.</summary>
    public PerTierDebuffBinding DebuffBindings = new PerTierDebuffBinding();
    [Header("Info")]
    [TierTabGroup("등급")] public PerTierInt characterId = new PerTierInt();
    [TierTabGroup("등급")] public PerTierInt unitType = new PerTierInt();
    public string unitName;
    public UnitTribe unitTribe;

    [Header("Addressables")]
    public string iconAddress;
    public string prefabAddress;

    [HideInInspector] public Sprite icon;
    [HideInInspector] public GameObject prefab;
    [TextArea] public string description;

    public bool IsLoaded => icon != null || prefab != null;

    [TierTabGroup("등급")] public PerTierFloat atk = new PerTierFloat();           // 일반 공격력
    [TierTabGroup("등급")] public PerTierFloat attackSpeed = new PerTierFloat();   // 공격 속도 (초)
    [TierTabGroup("등급")] public PerTierFloat skillCooldown = new PerTierFloat(); // 스킬 쿨다운 (초)

    [Header("Attack")]
    [Tooltip("기본 공격 발동 방식을 데이터로 정의(SkillData 재사용). 비워두면 기존 LaunchProjectile(GetAttackDamage()) 1발 고정 방식을 사용한다.")]
    public SkillData basicAttackData;

    [Header("Skill")]
    public SkillData skillData;
    [SerializeField, Tooltip("정보창의 스킬 이름. 비워두면 SkillData의 이름을 사용합니다.")]
    private string _skillDisplayName;
    /// <summary>Authored display name, including skills implemented by lifecycle hooks.</summary>
    public string SkillDisplayName => L10n.GetData(SkillNameText);
    /// <summary>Detailed skill explanation, or null when the skill has no SkillData.</summary>
    public string SkillDescription => L10n.GetData(SkillDescriptionText);
    /// <summary>화면에 보이는 이름. unitName은 한국어 원문이고 같은 유닛인지 비교할 때도 쓴다. 설명은 GetFormattedDescription을 쓴다.</summary>
    public string DisplayName => L10n.GetData(NameText);
    private string TextKey(string part) => $"unit_{characterId.Get(Tier.Normal)}_{part}";
    private (string, string) NameText => (TextKey("name"), unitName);
    private (string, string) DescriptionText => (TextKey("desc"), description);
    private (string, string) SkillNameText => (TextKey("skill"),
        !string.IsNullOrWhiteSpace(_skillDisplayName) ? _skillDisplayName : skillData?.skillName ?? string.Empty);
    private (string, string) SkillDescriptionText => (TextKey("skill_desc"), skillData?.description);
    /// <summary>ID가 없는 시험용 유닛(UD_TestUnit)의 문구는 내놓지 않는다.</summary>
    public IEnumerable<(string Key, string Source)> LocalizedTexts => characterId.Get(Tier.Normal) == 0
        ? System.Array.Empty<(string, string)>() : new[] { NameText, DescriptionText, SkillNameText, SkillDescriptionText };
    /// <summary>델탕·감망 전용 충전/생산/소비 설정. 다른 유닛은 비워 둔다.</summary>
    public DroneHackingData Hacking;
    /// <summary>Disigman's own attack-count charge and immediate time recovery.</summary>
    public DisigmanData Disigman;
    /// <summary>Betan's bomb coefficient, applied to upgraded attack before flat attack bonuses.</summary>
    [Min(0f)] public float SelfDestructAttackCoefficient;
    public PerTierFloat SelfDestructCoefficients = new PerTierFloat();
    [Min(0f)] public float CombatDroneAttackCoefficient = 1f;
    public System.Collections.Generic.List<UnitLevelBonusDefinition> LevelBonuses = new();
    [Tooltip("인게임 레벨을 쓰는 유닛만 적는다.")]
    public UnitLevelGrowth LevelGrowth = new();
    public float GetSelfDestructCoefficient(Tier tier)
    {
        float value = SelfDestructCoefficients.Get(tier);
        return value > 0f ? value : SelfDestructAttackCoefficient;
    }
    /// <summary>발밑 게이지 표시 정책. 패시브만 있는 유닛은 PassiveOnly로 지정할 수 있습니다.</summary>
    [Tooltip("Automatic: 사용 가능한 스킬과 양수 쿨다운이 있을 때 충전 표시. PassiveOnly: 회색 고정 바. 전투 동작은 변경하지 않음.")]
    public SkillGaugeMode SkillGaugeMode;

    [TierTabGroup("등급")] public PerTierFloat foodProduction = new PerTierFloat(); // 초당 식량 생산량
    /// <summary>젤탕 전용. 전장 전투 드론 1기당 초당 식량 계수이며 여러 젤탕의 값은 중첩된다. 다른 유닛은 0.</summary>
    [TierTabGroup("등급")] public PerTierFloat fleetFoodPerDrone = new PerTierFloat();

    [TierTabGroup("등급")] public PerTierInt maxDroneCount = new PerTierInt();

    [Header("패시브")]
    [Tooltip("일반 전투 유닛의 패시브 설정. 족장 선택/독립 액티브와 별개의 파티 리더 효과도 보존한다.")]
    public PassiveData passive;

    [Header("배치 시각 보정")]
    [Tooltip("이 유닛만 스프라이트 여백 등으로 셀 기준 높이가 어긋날 때 보정하는 값. UnitFactory의 공통 spawnOffsetY에 더해진다.")]
    public float spawnOffsetY = 0f;



    /// <summary>description의 {0}~{4} 자리표시자에 현재 등급 수치를 채워 반환한다.
    /// {0}=공격력 {1}=공격속도 {2}=스킬쿨타임 {3}=식량생산량 {4}=최대드론수.
    /// 자리표시자가 없으면(또는 잘못 쓰였으면) description을 그대로 반환한다.</summary>
    public string GetFormattedDescription(Tier tier)
    {
        string description = L10n.GetData(DescriptionText);
        if (string.IsNullOrEmpty(description)) return description;
        try
        {
            return string.Format(description, atk.Get(tier), attackSpeed.Get(tier),
                skillCooldown.Get(tier), foodProduction.Get(tier), maxDroneCount.Get(tier));
        }
        catch (System.FormatException)
        {
            return description;
        }
    }

    public async Cysharp.Threading.Tasks.UniTask LoadAssetsAsync()
    {
        if (!string.IsNullOrEmpty(iconAddress) && icon == null)
            icon = await RM.LoadAsync<Sprite>(iconAddress);
            
        if (!string.IsNullOrEmpty(prefabAddress) && prefab == null)
            prefab = await RM.LoadAsync<GameObject>(prefabAddress);
    }

    public void UnloadAssets()
    {
        if (icon != null)
        {
            RM.Unload(icon);
            icon = null;
        }
        if (prefab != null)
        {
            RM.Unload(prefab);
            prefab = null;
        }
    }
}
