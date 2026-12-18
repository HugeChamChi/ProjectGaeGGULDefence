using System.Globalization;
using UnityEngine;

/// <summary>용어 팝업 수치 줄을 SO에서 만든다. 선택지·버프가 적용되기 전의 기본값임을 문구에 드러낸다.</summary>
public static class TermFacts
{
    /// <summary>Uses the same authored source for optional body values and the separate basic-stat line.</summary>
    public static string FormatBody(string template, ScriptableObject source)
    {
        if (source is UnitData unit)
            template = template.Replace("{coefficient}", BombCoefficients(unit));
        if (source is DroneHackingData hacking)
            template = template.Replace("{capacity}", hacking.CurrentCapacity.ToString(CultureInfo.InvariantCulture));
        // A term owned by one card (e.g. overheat, 9137) reads that card's numbers, chart values included.
        if (source is LevelUpData card)
            template = SelectionDescriptionFormatter.FormatCardValues(template, card);
        return template;
    }

    /// <summary>출처 SO가 FactKind와 맞지 않으면 빈 문자열.</summary>
    public static string Build(TermFactKind kind, ScriptableObject source)
    {
        switch (kind)
        {
            case TermFactKind.ChiefSkill when source is AlphanSkillData chief:
                return L10n.GetFormatted("term_fact_rally", Number(chief.CurrentRallyAttackCoefficient), Number(chief.CurrentCooldownSeconds));
            case TermFactKind.SelfDestruct when source is UnitData betan:
                return L10n.GetFormatted("term_fact_bomb", BombCoefficients(betan));
            case TermFactKind.HackStack when source is DroneHackingData hacking:
                return L10n.GetFormatted("term_fact_stack_cap", hacking.CurrentCapacity);
            case TermFactKind.TimeRecovery when source is DisigmanData disigman:
                return L10n.GetFormatted("term_fact_disigman", PerTier(disigman.CurrentSecondsRecovered));
            default:
                return string.Empty;
        }
    }

    // 모든 등급이 같으면 한 값, 다르면 등급별로.
    private static string PerTier(PerTierFloat value)
    {
        if (value == null) return "?";
        if (Mathf.Approximately(value.normal, value.rare) && Mathf.Approximately(value.rare, value.epic) &&
            Mathf.Approximately(value.epic, value.legend))
            return "+" + Number(value.normal);
        return $"+{Number(value.normal)} / {Number(value.rare)} / {Number(value.epic)} / {Number(value.legend)}";
    }

    private static string Number(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    private static string BombCoefficients(UnitData unit) =>
        $"{Number(unit.GetSelfDestructCoefficient(Tier.Normal))} / {Number(unit.GetSelfDestructCoefficient(Tier.Rare))} / {Number(unit.GetSelfDestructCoefficient(Tier.Epic))} / {Number(unit.GetSelfDestructCoefficient(Tier.Legend))}";
}
