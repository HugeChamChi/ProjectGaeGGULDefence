using UnityEngine;

/// <summary>시트 준비 전/오프라인 정의 에셋. 활성 보스의 상태를 저장하지 않는다.</summary>
[CreateAssetMenu(menuName = "Game/Debuff", fileName = "DebuffData")]
public sealed class DebuffData : ScriptableObject, ILocalizedContent
{
    [SerializeField] private int _id;
    [Header("HUD")]
    [SerializeField] private Sprite _icon;
    [SerializeField] private string _displayName;
    [SerializeField] private int _displayOrder;
    [SerializeField] private string _shortName;
    /// <summary>Compact label when icon artwork is unavailable.</summary>
    public string ShortName => L10n.GetData(string.IsNullOrEmpty(_shortName) ? NameText : ShortText);
    [TextArea(3, 8)] [SerializeField] private string _description;
    [TextArea(3, 8)] [SerializeField] private string _rules;
    [SerializeField] private string[] _termAliases;
    /// <summary>Stable HUD ordering, independent of application order.</summary>
    public int DisplayOrder => _displayOrder;
    /// <summary>SO-authored explanation with definition placeholders.</summary>
    public string Description => L10n.GetData(DescriptionText);
    /// <summary>SO-authored stacking and duration rules.</summary>
    public string Rules => L10n.GetData(RulesText);
    /// <summary>Terms in descriptions that refer to this definition. Built on every call, so read it once per text.</summary>
    public System.Collections.Generic.IReadOnlyList<string> TermAliases => L10n.GetAliases(AliasText);
    /// <summary>HUD lookup ID.</summary>
    public int Id => _id;
    /// <summary>Optional HUD artwork.</summary>
    public Sprite Icon => _icon;
    /// <summary>Label shown when artwork is not assigned.</summary>
    public string DisplayName => L10n.GetData(NameText);
    // The serialized fields keep the Korean source; translations live in Data.csv.
    private (string, string) NameText => ($"debuff_{_id}_name", _displayName);
    private (string, string) ShortText => ($"debuff_{_id}_short", _shortName);
    private (string, string) DescriptionText => ($"debuff_{_id}_desc", _description);
    private (string, string) RulesText => ($"debuff_{_id}_rules", _rules);
    private (string, string) AliasText => ($"debuff_{_id}_aliases", string.Join("|", _termAliases ?? System.Array.Empty<string>()));
    public System.Collections.Generic.IEnumerable<(string Key, string Source)> LocalizedTexts => new[] { NameText, ShortText, DescriptionText, RulesText, AliasText };
    [SerializeField] private string _key;
    [SerializeField] private DebuffKind _kind;
    [SerializeField] private string _stackGroup;
    [SerializeField] private double _duration;
    [SerializeField] private int _maxStacks;
    [SerializeField] private double _tickInterval;
    [SerializeField] private double _snapshotPercent;
    [SerializeField] private double _minTickDamage;
    [SerializeField] private double _armorStrength;
    [SerializeField] private double _damageMultiplier = 1;
    /// <summary>검증된 불변 정의를 생성한다.</summary>
    public DebuffDefinition CreateDefinition() => new DebuffDefinition(_id, _key, _kind, _stackGroup,
        _duration, _maxStacks, _tickInterval, (decimal)_snapshotPercent / 100, (decimal)_minTickDamage,
        _armorStrength, (decimal)_damageMultiplier);
}
