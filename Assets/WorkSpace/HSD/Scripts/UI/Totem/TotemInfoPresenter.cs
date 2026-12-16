using UnityEngine;
using System.Text;

public class TotemInfoPresenter
{
    private readonly UI_TotemInfoPanel _view;
    private TotemData _currentData;

    public TotemInfoPresenter(UI_TotemInfoPanel view)
    {
        _view = view;
    }

    public void SetData(TotemData data, bool detailed = true)
    {
        _currentData = data;
        if (data == null)
        {
            _view.UpdateUI(null, string.Empty, string.Empty, Tier.Normal, null);
            return;
        }

        string statString = BuildStatString(data, detailed);
        _view.UpdateUI(data.icon, data.DisplayName, statString, data.tier, data);
    }

    private string BuildStatString(TotemData data, bool detailed)
    {
        if (data == null) return string.Empty;

        // 1. SO에 작성된 description 또는 EffectGroups 설명이 있는 경우 최우선 사용 ([대괄호] 강조 색상 처리 포함)
        string displayDesc = data.GetDisplayDescription(detailed);
        if (!string.IsNullOrWhiteSpace(displayDesc))
        {
            return displayDesc;
        }

        // 2. description이 없는 구버전/레거시 토템에 한해 단순 스탯(StatKind) 수치로 문자열 생성
        StringBuilder sb = new StringBuilder();

        float attack     = data.GetSimpleAmount(StatKind.AttackPercent);
        float speed      = data.GetSimpleAmount(StatKind.Speed);
        float foodSpeed  = data.GetSimpleAmount(StatKind.FoodSpeed);
        float critDamage = data.GetSimpleAmount(StatKind.CritDamage);
        float critChance = data.GetSimpleAmount(StatKind.CritChance);

        if (attack > 0)
            sb.AppendLine(L10n.GetFormatted("totem_info_attack", attack * 100));

        if (speed > 0)
            sb.AppendLine(L10n.GetFormatted("totem_info_attack_speed", speed * 100));

        if (foodSpeed > 0)
            sb.AppendLine(L10n.GetFormatted("totem_info_food_interval", foodSpeed * 100));

        if (critDamage > 0)
            sb.AppendLine(L10n.GetFormatted("totem_info_crit_damage", critDamage * 100));

        if (critChance > 0)
            sb.AppendLine(L10n.GetFormatted("totem_info_crit_chance", critChance * 100));

        return sb.ToString().TrimEnd();
    }
}
