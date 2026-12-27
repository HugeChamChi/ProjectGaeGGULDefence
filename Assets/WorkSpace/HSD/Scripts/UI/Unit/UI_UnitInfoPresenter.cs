using System.Text;
using UnityEngine;

namespace GaeGGUL.UI.Unit
{
    /// <summary>SO와 현재 전투 보정을 표시한다. 표시용 난수 추첨이나 시트 조회는 하지 않는다.</summary>
    public class UI_UnitInfoPresenter
    {
        private readonly UI_UnitInfoPanel _view;
        private UnitBase _unit;
        private UnitData _displayedData;
        private Tier _displayedTier;
        private bool _wasPlaced, _trackingUnit, _hasStats;
        private float _attack, _interval, _cooldown;
        private bool _detailed = true;
        private string _firstStat, _secondStat;
        private int _levelProgressLevel = -1;

        /// <summary>기존 정보 패널을 표시 대상으로 사용한다.</summary>
        public UI_UnitInfoPresenter(UI_UnitInfoPanel view) => _view = view;

        /// <summary>추적 유닛을 교체하고 현재 수치를 즉시 표시한다.</summary>
        public void SetUnitData(UnitBase unit)
        {
            Clear();
            _unit = unit;
            _trackingUnit = true;
            _wasPlaced = unit != null && unit.currentCell != null;
            Refresh();
        }

        /// <summary>기존 정적 SO 표시 호출을 지원하며 이전 유닛 추적은 해제한다.</summary>
        public void SetUnitData(UnitData data)
        {
            Clear();
            if (data == null) return;
            data = UnitBalanceRuntime.Resolve(data);
            float attackSpeed = data.attackSpeed.Get(Tier.Normal);
            Show(data, Tier.Normal, data.atk.Get(Tier.Normal),
                attackSpeed > 0f ? 1f / Mathf.Max(attackSpeed, 0.01f) : 0f, data.skillCooldown.Get(Tier.Normal));
        }

        /// <summary>열린 동안 현재 값을 갱신한다. 유닛 소멸/제거 시 false를 반환한다.</summary>
        public bool Refresh()
        {
            if (!_trackingUnit) return _displayedData != null;
            if (_unit == null || _unit.unitData == null || (_wasPlaced && _unit.currentCell == null)) return false;
            Show(_unit.unitData, _unit.currentTier, _unit.GetDisplayAttackDamage(),
                _unit.GetDisplayAttackInterval(), _unit.CanUseSkill ? _unit.GetCurrentSkillInterval() : 0f);
            return true;
        }

        /// <summary>Changes the explanation mode and redraws the current runtime values.</summary>
        public void SetDescriptionMode(bool detailed)
        {
            _detailed = detailed;
            _hasStats = false;
            if (_trackingUnit) Refresh();
            else if (_displayedData != null) Show(_displayedData, _displayedTier, _attack, _interval, _cooldown);
        }
        /// <summary>닫힌 창이 이전 유닛을 계속 참조하지 않도록 정리한다.</summary>
        public void Clear()
        {
            _unit = null; _displayedData = null;
            _hasStats = _wasPlaced = _trackingUnit = false;
            _firstStat = _secondStat = null;
            _levelProgressLevel = -1;
        }

        private string GetAuthoredDescription(UnitData data, Tier tier)
        {
            string brief = data.GetFormattedDescription(tier);
            string detailed = data.SkillDescription;
            return _detailed ? detailed ?? brief : !string.IsNullOrWhiteSpace(brief) ? brief : detailed ?? string.Empty;
        }
        private static float Frequency(float interval) => interval > 0f && !float.IsInfinity(interval) ? 1f / interval : 0f;

        private void UpdateSkillInfo(string name, string description, string cooldown, DebuffBinding binding = default)
        {
            _view.UpdateSkillInfo(name, description, cooldown, binding);
            int level = _unit != null && _unit.UsesTotemLevels ? _unit.CurrentLevel : 0;
            if (_levelProgressLevel == level) return;
            _levelProgressLevel = level;
            if (level == 0)
            {
                _view.UpdateLevelProgress(null);
                return;
            }
            var progression = new StringBuilder("<line-height=30>");
            bool first = true;
            foreach (var milestone in _unit.LevelBonuses.Milestones)
            {
                if (!first) progression.Append('\n');
                first = false;
                string color = level >= milestone.Level ? "#F2F2F2" : "#85858D";
                progression.Append($"<color={color}><b>{milestone.Level}</b><pos=44>{milestone.DisplayDescription}</color>");
            }
            progression.Append("</line-height>");
            _view.UpdateLevelProgress(progression.ToString());
        }

        private static string FormatSplit(float baseline, float total, string suffix = "")
        {
            string value = baseline.ToString("0.##");
            string change = (total - baseline).ToString("+0.##;-0.##;0");
            return change == "0" ? value + suffix : $"{value} <color=#69C875>{change}</color>{suffix}";
        }

        /// <summary>설명 문장 안에서 저작 기본값과 실제 보정으로 늘어난 분량을 "기본 (+추가)"로 표시한다.</summary>
        private static string FormatAddition(float baseline, float total)
        {
            string value = baseline.ToString("0.##");
            string change = (total - baseline).ToString("+0.##;-0.##;0");
            return change == "0" ? value : $"{value} <color=#69C875>({change})</color>";
        }

        private void Show(UnitData data, Tier tier, float attack, float interval, float cooldown)
        {
            bool identityChanged = _displayedData != data || _displayedTier != tier;
            if (_unit != null && _unit.UsesTotemLevels)
            {
                int level = _unit.CurrentLevel;
                int temporary = level - _unit.BaseLevel;
                string levelText = temporary > 0 ? L10n.GetFormatted("unit_info_level_totem", _unit.BaseLevel, temporary) : L10n.GetFormatted("unit_info_level_base", _unit.BaseLevel);
                _view.UpdateBasicInfo(L10n.GetFormatted("unit_info_title", data.DisplayName, level, _unit.LevelBonuses.LastMilestoneLevel, levelText), data.icon, Tier.Normal);
            }
            else if (identityChanged) _view.UpdateBasicInfo(data.DisplayName, data.icon, tier);
            bool betan = _unit is Drone_Betan || data.prefabAddress == "DroneUnit_Betan";
            if (betan)
            {
                var effects = _unit?.DroneEffects;
                bool conversion = effects?.HasBombHacking == true;
                UpdateSkillInfo(data.SkillDisplayName,
                    conversion ? (_detailed
                        ? L10n.GetFormatted("unit_info_betan_hack_detail", effects.HackingStacksPerBomb)
                        : L10n.GetFormatted("unit_info_betan_hack", effects.HackingStacksPerBomb))
                    : GetAuthoredDescription(data, tier)
                        + (_unit is Drone_Betan liveBetan ? L10n.GetFormatted("unit_info_self_destruct_attack", liveBetan.unitData.GetSelfDestructCoefficient(liveBetan.GrowthTier)) : string.Empty),
                    cooldown > 0f ? L10n.GetFormatted("time_seconds_f1", cooldown) : string.Empty);
            }
            else if (_unit is Drone_Zeltan || data.prefabAddress == "DroneUnit_Zeltan")
            {
                var zeltan = _unit as Drone_Zeltan;
                float own = data.foodProduction.Get(tier);
                float perDrone = data.fleetFoodPerDrone.Get(tier);
                string description = !_detailed ? data.GetFormattedDescription(tier)
                    : L10n.GetFormatted("unit_info_zeltan_detail", FormatAddition(own, zeltan != null ? zeltan.GetBaseFoodPerSecond() : own),
                        FormatAddition(perDrone, zeltan != null ? zeltan.FoodPerDronePerSecond : perDrone));
                UpdateSkillInfo(data.SkillDisplayName, description, L10n.Get("unit_info_passive"));
            }
            else if (data.Disigman != null)
            {
                int attacks = _unit is Disigman live ? live.RequiredAttacks
                    : Mathf.Max(1, data.Disigman.GetAttacksToCharge(tier));
                float seconds = _unit is Disigman current ? current.SecondsRecovered
                    : Mathf.Max(0f, data.Disigman.GetSecondsRecovered(tier));
                var damage = data.skillData?.hitEffects?.Find(effect => effect is AtkCoefficientDamage) as AtkCoefficientDamage;
                float coefficient = damage?.coefficient?.Get(tier) ?? 0f;
                UpdateSkillInfo(data.SkillDisplayName,
                    _detailed ? L10n.GetFormatted("unit_info_disigman_detail", attacks, coefficient, seconds)
                    : L10n.GetFormatted("unit_info_disigman", attacks, seconds),
                    L10n.GetFormatted("unit_info_charge_attacks", attacks));
            }
            else if (data.Hacking != null)
            {
                bool producer = _unit is Drone_Deltan || data.prefabAddress == "DroneUnit_Deltan";
                var hacking = data.Hacking;
                var hackTier = _unit != null ? _unit.GrowthTier : tier; // level units grow by level step
                int attacks = _unit is Drone_Deltan delta ? delta.RequiredAttacks : hacking.GetAttacksToCharge(tier);
                int production = _unit is Drone_Deltan liveDelta ? liveDelta.NextProduction : hacking.GetStacksProduced(hackTier);
                float perStack = hacking.GetCoefficientPerStack(hackTier) * (_unit is Drone_Gamman gamma ? gamma.StackDamageMultiplier : 1f);
                string description = !_detailed
                    ? (producer ? L10n.GetFormatted("unit_info_hack_produce", attacks, production)
                        : L10n.GetFormatted("unit_info_hack_consume", _unit is Drone_Gamman consumer ? consumer.MaximumStacksConsumed : hacking.GetMaxStacksConsumed(hackTier)))
                    : producer
                    ? L10n.GetFormatted("unit_info_hack_produce_detail", attacks, production, _unit is HackingDroneSpawner spawner ? spawner.SharedStackCapacity : hacking.Capacity)
                    : L10n.GetFormatted("unit_info_hack_consume_detail", hacking.GetBaseCoefficient(hackTier), perStack, _unit is Drone_Gamman consumerDetail ? consumerDetail.MaximumStacksConsumed : hacking.GetMaxStacksConsumed(hackTier));
                UpdateSkillInfo(producer ? L10n.Get("unit_info_hack_name") : L10n.Get("unit_info_hack_burst_name"), description,
                    producer ? L10n.GetFormatted("unit_info_charge_attacks", attacks) : L10n.GetFormatted("time_seconds_f1", cooldown));
            }
            else if (identityChanged || !_hasStats || _cooldown != cooldown)
                UpdateSkillInfo(data.SkillDisplayName,
                    GetAuthoredDescription(data, tier),
                    cooldown > 0f ? L10n.GetFormatted("time_seconds_f1", cooldown) : string.Empty, data.DebuffBindings.Get(tier));
            bool food = _unit is Drone_Zeltan || data.prefabAddress == "DroneUnit_Zeltan";
            string first, second;
            if (_unit is Drone_Zeltan foodProducer)
            {
                first = L10n.GetFormatted("unit_info_drone_count", foodProducer.FleetDroneCount);
                float own = foodProducer.CurrentFoodProductionPerSecond;
                second = FormatSplit(own + foodProducer.FleetFoodPerSecondBeforeUpgrade,
                    own + foodProducer.FleetFoodPerSecond, L10n.Get("unit_info_per_second"));
            }
            else if (food)
            {
                first = L10n.GetFormatted("unit_info_drone_count", 0);
                second = L10n.GetFormatted("unit_info_food_rate", data.foodProduction.Get(tier));
            }
            else
            {
                float baseAttack = _unit != null ? _unit.GetDisplayAttackDamageBeforeUpgrade() : attack;
                float baseInterval = _unit != null ? _unit.GetDisplayAttackIntervalBeforeUpgrade() : interval;
                first = FormatSplit(baseAttack, attack);
                second = FormatSplit(Frequency(baseInterval), Frequency(interval), L10n.Get("unit_info_per_second"));
            }
            _view.SetFoodStatMode(food);
            if (!_hasStats || _firstStat != first || _secondStat != second)
                _view.UpdateStats(first, second);
            _firstStat = first; _secondStat = second;
            _displayedData = data; _displayedTier = tier;
            _attack = attack; _interval = interval; _cooldown = cooldown; _hasStats = true;
        }
    }
}
