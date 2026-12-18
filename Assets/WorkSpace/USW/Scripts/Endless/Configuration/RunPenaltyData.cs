using System.Collections.Generic;
using UnityEngine;

/// <summary>한 종류의 패널티 기본 정의. 이번 런의 누적 횟수를 저장하지 않는다.</summary>
[CreateAssetMenu(fileName = "RunPenaltyData", menuName = "Game/Endless/Run Penalty")]
public sealed class RunPenaltyData : ScriptableObject, ILocalizedContent
{
    [SerializeField] private string _key;
    [SerializeField] private string _displayName;
    [SerializeField] private RunPenaltyTarget _target;
    [SerializeField] private RunPenaltyUnit _unit;
    [SerializeField] private double _delta;
    [SerializeField] private bool _isConfigured;

    /// <summary>대소문자를 구분하는 고정 키.</summary>
    public string Key => _key;
    /// <summary>플레이어에게 보여줄 이름.</summary>
    public string DisplayName => L10n.GetData(NameText);
    private (string, string) NameText => ($"penalty_{_key}".ToLowerInvariant(), _displayName);
    public IEnumerable<(string Key, string Source)> LocalizedTexts => new[] { NameText };
    /// <summary>효과 대상.</summary>
    public RunPenaltyTarget Target => _target;
    /// <summary>증감값의 단위.</summary>
    public RunPenaltyUnit Unit => _unit;
    /// <summary>부호를 포함한 1회 증감값. Percent -10은 현재 값의 0.9배. PenaltyBalance 차트에 키가 있으면 차트 값.</summary>
    public double Delta => GGD.BackendCharts.PenaltyBalance.DeltaOf(_key, _delta);
    /// <summary>에셋에 저작된 증감값(차트와 무관). 엑셀 검사와 반영 전용.</summary>
    public double BundledDelta => _delta;
    /// <summary>효과 수치와 단위가 확정되었는지 여부.</summary>
    public bool IsConfigured => _isConfigured;
    /// <summary>규칙형은 선택하여 적용한 뒤 다시 등장하지 않는다.</summary>
    public bool OncePerRun => Target == RunPenaltyTarget.ChoiceReduction || Target == RunPenaltyTarget.PermanentCellSeal || Target == RunPenaltyTarget.ExperienceGain;
}
