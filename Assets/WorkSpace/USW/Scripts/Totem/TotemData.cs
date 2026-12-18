using UnityEngine;
using System.Collections.Generic;

// 토템 종류
public enum TotemType
{
    AttackBuff,  // 좌우 1칸 — 공격력 +10%,             장판색: 빨강
    SpeedBuff,   // X자 대각 4칸 — 속도 +30%,           장판색: 주황
    FoodBuff,    // 우 2칸 — 식량 생산 간격 -20%,        장판색: 초록
    AttackTop,   // 최상단 전체 — 공격력 +30%,            장판색: 분홍
    Berserk,     // 상 1칸 — 공격력+10% 속도+10%,        장판색: 빨강+주황
    United,      // 상1+하1칸 — 앞 배치 시 공격력+속도+20%, 장판색: 노랑
    OverWelm,    // 상3칸 공격불가 + 하1칸 공격력+70%,   장판색: 청록+금색
}

[CreateAssetMenu(fileName = "TotemData", menuName = "Game/TotemData")]
public partial class TotemData : ScriptableObject, ILoadableAsset, IDebuffSource, ILocalizedContent
{
    [Header("레벨 토템")]
    [Range(0, 3)] public int LevelIncrease;
    public bool IsLevelTotem => LevelIncrease > 0;
    /// <summary>GenericBuffTotem groups replace shared functions/ranges when populated.</summary>
    [Header("효과별 설명 · 색상 · 기능 · 범위 (GenericBuffTotem)")]
    public List<TotemEffectGroup> EffectGroups = new List<TotemEffectGroup>();
    /// <summary>EffectGroups가 없거나, 대괄호 수가 그룹 수보다 많을 때 나머지 대괄호에 쓰는 색.</summary>
    [Tooltip("description의 [대괄호] 하이라이트 색. EffectGroups가 없는 토템(TD1010처럼 functions/effectRanges만 쓰는 경우)도 이 색으로 대괄호가 칠해집니다.")]
    public Color descriptionHighlightColor = new Color(1f, 0.5f, 0.05f, 1f);
    /// <summary>Whether this data uses independent effect groups.</summary>
    public bool HasEffectGroups => EffectGroups != null && EffectGroups.Exists(group => group != null);
    /// <summary>저작된 간단히/자세히 문구. 기본 호출은 기존 정보창의 자세한 설명을 유지한다.</summary>
    public string GetDisplayDescription(bool detailed = true) => FillNumbers(BuildDisplayDescription(detailed));

    private string BuildDisplayDescription(bool detailed)
    {
        string description = L10n.GetData(DescriptionText);
        if (detailed && !string.IsNullOrWhiteSpace(DetailedDescription))
        {
            string text = L10n.GetData(DetailText).Replace("{GrowthStages}", BuildGrowthStageDescription());
            return GrowthStages != null && GrowthStages.Count > 0
                ? text : ApplyInlineGroupColors(text, EffectGroups);
        }
        if (!detailed || !HasEffectGroups || !string.IsNullOrEmpty(description) && description.Contains('['))
            return string.IsNullOrEmpty(description) ? string.Empty : ApplyInlineGroupColors(description, EffectGroups);
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(description)) lines.Add(description);
        foreach (var group in EffectGroups)
            if (group != null && !string.IsNullOrWhiteSpace(group.Description))
                lines.Add($"<color=#{ColorUtility.ToHtmlStringRGB(group.Color)}>{group.Description}</color>");
        return string.Join("\n", lines);
    }

    private string BuildGrowthStageDescription()
    {
        var current = CurrentGrowthStages;
        if (current == null) return string.Empty;
        var stages = current.FindAll(stage => stage != null);
        stages.Sort((left, right) => left.RequiredSeconds.CompareTo(right.RequiredSeconds));
        var lines = new List<string>();
        TotemGrowthStage previous = null;
        for (int i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            var effects = new List<string>();
            if (previous == null || !Mathf.Approximately(stage.AttackBonus, previous.AttackBonus))
                effects.Add(L10n.GetFormatted("totem_growth_attack", stage.AttackBonus * 100));
            Vector2Int size = GrowthRangeSize(stage);
            if (previous != null && size != GrowthRangeSize(previous))
                effects.Add(L10n.GetFormatted("totem_growth_range", size.x, size.y));
            float harvestSeconds = CurrentGrowthHarvestSeconds, harvestFood = CurrentGrowthHarvestFood;
            if (i == stages.Count - 1 && harvestSeconds > 0 && harvestFood > 0)
                effects.Add(L10n.GetFormatted("totem_growth_food", FormatDuration(harvestSeconds), harvestFood));
            if (effects.Count > 0)
                lines.Add($"{(stage.RequiredSeconds == 0 ? L10n.Get("totem_growth_placed") : FormatDuration(stage.RequiredSeconds))}<pos=3.5em>{string.Join(", ", effects)}");
            previous = stage;
        }
        return string.Join("\n", lines);
    }

    private static string FormatDuration(float seconds)
        => seconds >= 60 && Mathf.Approximately(seconds % 60, 0) ? L10n.GetFormatted("time_minutes", seconds / 60) : L10n.GetFormatted("time_seconds", seconds);

    private static Vector2Int GrowthRangeSize(TotemGrowthStage stage)
    {
        if (stage.Offsets == null || stage.Offsets.Count == 0) return Vector2Int.zero;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var offset in stage.Offsets)
        {
            minX = Mathf.Min(minX, offset.x); minY = Mathf.Min(minY, offset.y);
            maxX = Mathf.Max(maxX, offset.x); maxY = Mathf.Max(maxY, offset.y);
        }
        return new Vector2Int(maxX - minX + 1, maxY - minY + 1);
    }

    /// <summary>텍스트 안의 [대괄호] 구간을 나타난 순서대로 EffectGroups[0], [1]... 색으로 감싼다.
    /// 그룹이 없거나 대괄호 수가 그룹 수보다 많으면 descriptionHighlightColor를 쓴다.
    /// 대괄호 자체는 결과에서 사라지고 안쪽 글자만 남는다.</summary>
    private string ApplyInlineGroupColors(string text, List<TotemEffectGroup> groups)
    {
        var sb = new System.Text.StringBuilder();
        int groupIndex = 0;
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '[')
            {
                int close = text.IndexOf(']', i + 1);
                if (close < 0) { sb.Append(text, i, text.Length - i); break; } // 닫는 대괄호 없으면 나머지는 그대로 출력
                string inner = text.Substring(i + 1, close - i - 1);
                var group = groups != null && groupIndex < groups.Count ? groups[groupIndex] : null;
                var color = group != null ? group.Color : descriptionHighlightColor;
                sb.Append($"<color=#{ColorUtility.ToHtmlStringRGB(color)}>{inner}</color>");
                groupIndex++;
                i = close + 1;
            }
            else { sb.Append(text[i]); i++; }
        }
        return sb.ToString();
    }
    /// <summary>TD1007 일반 공격 그림자 재현 구성.</summary>
    [Header("그림자 공격 (TotemShadowAttack)")]
    public TotemShadowAttackSettings ShadowAttack = new TotemShadowAttackSettings();

    /// <summary>일반 공격 반응 보조 투사체 구성.</summary>
    [Header("보조 투사체 (TotemBonusProjectile)")]
    public TotemBonusProjectileSettings BonusProjectile = new TotemBonusProjectileSettings();

    /// <summary>배치 후 진행 시간별 범위와 공격력 단계.</summary>
    [Header("뿌리내림 (TotemKillRangeGrowth)")]
    public List<TotemGrowthStage> GrowthStages = new List<TotemGrowthStage>();
    /// <summary>만개 이후 식량 수확 간격(진행 초).</summary>
    [Min(0.1f)] public float GrowthHarvestSeconds = 60;
    /// <summary>수확당 식량.</summary>
    [Min(0)] public float GrowthHarvestFood = 60;

    /// <summary>조커 생성 주기/유닛 구성.</summary>
    [Header("조커 소환 (TotemWildcardSpawner)")]
    public TotemWildcardSpawnSettings WildcardSpawn = new TotemWildcardSpawnSettings();

    /// <summary>임시 등급의 전체 UnitData 교체 설정.</summary>
    [Header("임시 등급업 (TotemTemporaryTierBoost)")]
    [Tooltip("기본은 같은 UnitData의 다음 등급 수치. 스킬/패시브까지 바꾸려면 상위 UnitData를 등록합니다.")]
    public List<TotemTierUpgrade> TierUpgrades = new List<TotemTierUpgrade>();

    [Header("디버프 (TD1003 / TD1006)")]
    [SerializeField] private DebuffBinding _debuffBinding;
    [SerializeField] private double _debuffFireInterval;
    [SerializeField] private double _debuffImpactDamage;
    [SerializeField] private ProjectileData _debuffProjectile;
    /// <summary>발사 간격(초). 차트 값이 있으면 차트 값.</summary>
    public double DebuffFireInterval => Number(GGD.BackendCharts.TotemBalance.FireIntervalSeconds);
    /// <summary>화염구 즉발 기본 피해. 차트 값이 있으면 차트 값.</summary>
    public decimal DebuffImpactDamage => (decimal)Number(GGD.BackendCharts.TotemBalance.ImpactDamage);
    /// <summary>발사체 시각/이동 구성.</summary>
    public ProjectileData DebuffProjectile => _debuffProjectile;
    /// <inheritdoc />
    public bool TryGetDebuffBinding(out DebuffBinding binding)
    { binding = _debuffBinding; return binding.IsConfigured; }
    [Header("기본 정보")]
    public TotemType   totemType;
    public Tier        tier;
    public string      totemName;

    [Header("Addressables")]
    public string      iconAddress;
    public string      prefabAddress;
    public string[]    rotationSpriteAddresses = new string[4];

    [HideInInspector] public Sprite      icon;
    [HideInInspector] public GameObject  prefab;
    [HideInInspector] public Sprite[]    rotationSprites = new Sprite[4];
    [TextArea] public string description;
    /// <summary>자세히 문구. 성장 단계 표는 {GrowthStages} 토큰으로 SO 단계에서 생성한다.</summary>
    [TextArea(3, 12)] public string DetailedDescription;
    /// <summary>화면에 보이는 이름. totemName은 한국어 원문이다. 설명은 GetDisplayDescription을 쓴다.</summary>
    public string DisplayName => L10n.GetData(NameText);
    private (string, string) NameText => ($"totem_{totemId}_name", totemName);
    // 레벨 토템의 설명은 올려 주는 레벨이 같으면 같다.
    private (string, string) DescriptionText => ($"totem_level{LevelIncrease}_desc", description);
    private (string, string) DetailText => ($"totem_level{LevelIncrease}_detail", DetailedDescription);
    /// <summary>놓을 수 있는 토템은 레벨 토템뿐이라(TotemSpawner) 이전 토템의 문구는 내놓지 않는다.</summary>
    public IEnumerable<(string Key, string Source)> LocalizedTexts => IsLevelTotem
        ? new[] { NameText, DescriptionText, DetailText } : System.Array.Empty<(string, string)>();

    public bool IsLoaded => icon != null || prefab != null;

    public Sprite DisplaySprite
        => rotationSprites != null && rotationSprites.Length > 0 && rotationSprites[0] != null
            ? rotationSprites[0]
            : icon;

    [Header("기능 / 범위 (SelectableReference)")]
    [SerializeReference, SelectableReference]
    public List<ITotemFunction> functions = new List<ITotemFunction>();
    [SerializeReference, SelectableReference]
    public List<ITotemRange> effectRanges = new List<ITotemRange>();
    [SerializeReference, SelectableReference]
    public List<ITotemRange> attackDisabledRanges = new List<ITotemRange>();

    /// <summary>functions 중 kind가 일치하는 첫 SimpleBuffFunction의 현재 수치(차트 값이 있으면 차트 값). 없으면 0.</summary>
    public float GetSimpleAmount(StatKind kind)
    {
        foreach (var fn in functions)
            if (fn is SimpleBuffFunction simple && simple.kind == kind) return SimpleAmount(kind, simple.amount);
        return 0f;
    }

    /// <summary>functions 중 첫 FoodGeneratorFunction. 없으면 null (끝없는 수확류가 아닌 토템).</summary>
    public FoodGeneratorFunction GetFoodGenerator()
    {
        foreach (var fn in functions)
            if (fn is FoodGeneratorFunction gen) return gen;
        return null;
    }

    public List<GridCell> GetEffectCells(TotemBase totem, GridManager gridManager)
    {
        if (!HasEffectGroups) return CollectCells(effectRanges, totem, gridManager);
        var cells = new List<GridCell>();
        foreach (var group in EffectGroups)
            if (group != null) foreach (var cell in group.GetCells(totem, gridManager))
                if (!cells.Contains(cell)) cells.Add(cell);
        return cells;
    }

    public List<GridCell> GetAttackDisabledCells(TotemBase totem, GridManager gridManager)
        => CollectCells(attackDisabledRanges, totem, gridManager);

    private static List<GridCell> CollectCells(List<ITotemRange> ranges, TotemBase totem, GridManager gridManager)
    {
        var result = new List<GridCell>();
        foreach (var range in ranges)
        {
            if (range == null) continue;
            foreach (var cell in range.GetCells(totem, gridManager))
                if (!result.Contains(cell)) result.Add(cell);
        }
        return result;
    }

    /// <summary>배치 전 UI 미리보기용 오프셋 (GridManager 불필요).</summary>
    public List<Vector2Int> GetEffectPreviewOffsets()
    {
        if(GrowthStages != null)
            foreach(var stage in GrowthStages)
                if(stage != null && stage.RequiredSeconds == 0) return new List<Vector2Int>(stage.Offsets);
        if (!HasEffectGroups) return CollectPreviewOffsets(effectRanges);
        var offsets = new List<Vector2Int>();
        foreach (var group in EffectGroups)
            if (group != null) foreach (var offset in group.GetPreviewOffsets())
                if (!offsets.Contains(offset)) offsets.Add(offset);
        return offsets;
    }

    public List<Vector2Int> GetAttackDisabledPreviewOffsets() => CollectPreviewOffsets(attackDisabledRanges);

    private static List<Vector2Int> CollectPreviewOffsets(List<ITotemRange> ranges)
    {
        var result = new List<Vector2Int>();
        foreach (var range in ranges)
            if (range != null) result.AddRange(range.GetPreviewOffsets());
        return result;
    }

    [Header("시트 연동")]
    [Tooltip("구글 시트 totem_id 컬럼 값. 런타임 시트 데이터 매핑 키.")]
    public int  totemId     = 0;
    [Tooltip("회전 가능 여부.")]
    public bool isRotatable = true;

    /// <summary>Loads authored references; missing addressed assets fail without allowing placement or reward completion.</summary>
    public async Cysharp.Threading.Tasks.UniTask LoadAssetsAsync()
    {
        if (!string.IsNullOrEmpty(iconAddress) && icon == null)
            icon = await LoadRequiredAsync<Sprite>(iconAddress);
            
        if (!string.IsNullOrEmpty(prefabAddress) && prefab == null)
            prefab = await LoadRequiredAsync<GameObject>(prefabAddress);

        if (rotationSprites == null || rotationSprites.Length != 4)
            rotationSprites = new Sprite[4];

        if (rotationSpriteAddresses != null)
        {
            for (int i = 0; i < rotationSpriteAddresses.Length; i++)
            {
                if (!string.IsNullOrEmpty(rotationSpriteAddresses[i]) && i < rotationSprites.Length && rotationSprites[i] == null)
                    rotationSprites[i] = await LoadRequiredAsync<Sprite>(rotationSpriteAddresses[i]);
            }
        }
    }

    private static async Cysharp.Threading.Tasks.UniTask<T> LoadRequiredAsync<T>(string address) where T : UnityEngine.Object
    {
        var asset = await RM.LoadAsync<T>(address);
        if (asset == null) throw new System.InvalidOperationException($"Totem asset load failed: {address}");
        return asset;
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
        if (rotationSprites != null)
        {
            for (int i = 0; i < rotationSprites.Length; i++)
            {
                if (rotationSprites[i] != null)
                {
                    RM.Unload(rotationSprites[i]);
                    rotationSprites[i] = null;
                }
            }
        }
    }
}
