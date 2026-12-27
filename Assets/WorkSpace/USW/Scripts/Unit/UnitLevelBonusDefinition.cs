using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>Authored milestone. Runtime parts contain no account, UI or backend dependencies.</summary>
[Serializable]
public sealed class UnitLevelBonusDefinition : ILocalizedContent
{
    [Min(1)] public int Level = 1;
    public string BonusId;
    public string Description;
    /// <summary>Text shown on screen. Description keeps the Korean source.</summary>
    public string DisplayDescription => string.IsNullOrEmpty(BonusId) ? Description : L10n.GetData(DescriptionText);
    private (string, string) DescriptionText => (BonusId.ToLowerInvariant(), Description);
    public IEnumerable<(string Key, string Source)> LocalizedTexts => new[] { DescriptionText };
    [SerializeReference, SelectableReference] public List<UnitLevelBonusPart> Parts = new();
}

[Serializable]
public abstract class UnitLevelBonusPart { }
